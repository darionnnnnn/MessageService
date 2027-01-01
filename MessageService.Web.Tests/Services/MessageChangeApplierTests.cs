using MessageService.Data;
using MessageService.Data.Crypto;
using MessageService.Models;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MessageService.Tests.Services;

public class MessageChangeApplierTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000);

    private readonly SqliteConnection _connection;
    private readonly MessageDbContext _dbContext;
    private readonly MessageChangeApplier _applier;
    private readonly FakeTimeProvider _clock = new() { Now = T0 };

    public MessageChangeApplierTests()
    {
        _connection = SqliteTestDatabase.CreateOpenConnection();
        _dbContext = CreateContext();
        _dbContext.Database.EnsureCreated();
        _applier = CreateApplier(_dbContext);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _connection.Dispose();
    }

    private MessageDbContext CreateContext(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<MessageDbContext>().UseSqlite(_connection).AddInterceptors(interceptors).Options);

    private MessageChangeApplier CreateApplier(MessageDbContext dbContext) =>
        new(dbContext, _clock, NullLogger<MessageChangeApplier>.Instance);

    private DirectIngestSink CreateSink(MessageDbContext dbContext) =>
        new(dbContext, CreateApplier(dbContext), NullLogger<DirectIngestSink>.Instance);

    /// <summary>測試時鐘停在 T0 時，群組內第 n 次變更的流水號。</summary>
    private static long Seq(int n) => T0.ToUnixTimeMilliseconds() + n - 1;

    private static SideEvent Unsend(int seconds = 10, string groupId = "G1", string lineMessageId = "m1") =>
        new(SideEvent.UnsendKind, $"unsend-{seconds}", groupId, lineMessageId, T0.AddSeconds(seconds), null);

    private static SideEvent Edit(string? text, int seconds = 10, string groupId = "G1", string lineMessageId = "m1") =>
        new(SideEvent.EditKind, $"edit-{seconds}", groupId, lineMessageId, T0.AddSeconds(seconds), text);

    private static IngestEnvelope Envelope(string webhookEventId = "evt-1", string lineMessageId = "m1", string groupId = "G1") =>
        new(webhookEventId, lineMessageId, groupId, "U1", "text", "original", null, null, T0, DateTimeOffset.UtcNow, false, null);

    private async Task AddMessageAsync(string groupId = "G1", string lineMessageId = "m1")
    {
        await CreateSink(_dbContext).SubmitAsync(
            Envelope($"evt-{groupId}-{lineMessageId}", lineMessageId, groupId), CancellationToken.None);
    }

    private Task<GroupMessage> MessageAsync(string groupId = "G1", string lineMessageId = "m1") =>
        _dbContext.GroupMessages.AsNoTracking().SingleAsync(m => m.GroupId == groupId && m.LineMessageId == lineMessageId);

    private Task<List<PendingMessageChange>> PendingAsync() =>
        _dbContext.PendingMessageChanges.AsNoTracking().ToListAsync();

    private Task SubmitAsync(SideEvent sideEvent) => _applier.SubmitAsync(sideEvent, CancellationToken.None);

    /// <summary>拉取時告訴 Edge 的種類清單要跟套用端的判斷一致。</summary>
    [Fact]
    public async Task SupportedKinds_MatchesWhatApplierHandles()
    {
        foreach (var kind in SideEvent.SupportedKinds)
        {
            Assert.True(await _applier.SubmitAsync(Unsend() with { Kind = kind }, CancellationToken.None), kind);
        }

        Assert.Equal(Enum.GetValues<MessageChangeKind>().Length, SideEvent.SupportedKinds.Distinct().Count());
    }

    [Fact]
    public async Task Unsend_SetsUnsentAtAndChangeSeq_KeepsText()
    {
        await AddMessageAsync();

        Assert.True(await _applier.SubmitAsync(Unsend(), CancellationToken.None));

        var message = await MessageAsync();
        Assert.Equal(T0.AddSeconds(10), message.UnsentAt);
        Assert.Equal(Seq(1), message.ChangeSeq);
        Assert.Equal("original", message.Text);
        Assert.Null(message.EditedAt);
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task Unsend_Redelivered_ChangesNothing()
    {
        await AddMessageAsync();
        await SubmitAsync(Unsend(10));

        await SubmitAsync(Unsend(10));
        await SubmitAsync(Unsend(20));

        var message = await MessageAsync();
        Assert.Equal(T0.AddSeconds(10), message.UnsentAt);
        Assert.Equal(Seq(1), message.ChangeSeq);
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task Edit_Newer_ReplacesTextAndAdvancesChangeSeq()
    {
        await AddMessageAsync();
        await SubmitAsync(Edit("first", 10));

        await SubmitAsync(Edit("second", 20));

        var message = await MessageAsync();
        Assert.Equal("second", message.Text);
        Assert.Equal(T0.AddSeconds(20), message.EditedAt);
        Assert.Equal(Seq(2), message.ChangeSeq);
    }

    [Fact]
    public async Task Edit_OlderArrivingLate_IsSkipped()
    {
        await AddMessageAsync();
        await SubmitAsync(Edit("newer", 20));

        await SubmitAsync(Edit("older", 10));

        var message = await MessageAsync();
        Assert.Equal("newer", message.Text);
        Assert.Equal(T0.AddSeconds(20), message.EditedAt);
        Assert.Equal(Seq(1), message.ChangeSeq);
        Assert.Empty(await PendingAsync());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task EditAndUnsend_AnyOrder_KeepLastContentAndUnsent(bool editFirst, bool originalArrivesLast)
    {
        if (!originalArrivesLast)
        {
            await AddMessageAsync();
        }

        SideEvent[] events = [Edit("edited", 10), Unsend(20)];
        foreach (var sideEvent in editFirst ? events : events.Reverse())
        {
            await SubmitAsync(sideEvent);
        }

        if (originalArrivesLast)
        {
            Assert.Equal(2, (await PendingAsync()).Count);
            await AddMessageAsync();
        }

        var message = await MessageAsync();
        Assert.Equal("edited", message.Text);
        Assert.Equal(T0.AddSeconds(10), message.EditedAt);
        Assert.Equal(T0.AddSeconds(20), message.UnsentAt);
        Assert.Equal(Seq(2), message.ChangeSeq);
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task EditWithoutUnsend_IsNotMarkedUnsent()
    {
        await AddMessageAsync();

        await SubmitAsync(Edit("edited"));

        Assert.Null((await MessageAsync()).UnsentAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unsend_BeforeOrAfterOriginal_SameResult(bool unsendFirst)
    {
        if (!unsendFirst)
        {
            await AddMessageAsync();
        }

        await SubmitAsync(Unsend());

        if (unsendFirst)
        {
            var pending = Assert.Single(await PendingAsync());
            Assert.Equal(MessageChangeKind.Unsend, pending.Kind);
            await AddMessageAsync();
        }

        var message = await MessageAsync();
        Assert.Equal(T0.AddSeconds(10), message.UnsentAt);
        Assert.Equal("original", message.Text);
        Assert.Equal(Seq(1), message.ChangeSeq);
        Assert.Empty(await PendingAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Edit_WithoutContent_DoesNotOverwriteText(string? text)
    {
        await AddMessageAsync();

        await SubmitAsync(Edit(text));

        var message = await MessageAsync();
        Assert.Equal("original", message.Text);
        Assert.Null(message.EditedAt);
        Assert.Null(message.ChangeSeq);
        Assert.Empty(await PendingAsync());
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, "")]
    [InlineData(true, false, "")]
    [InlineData(true, true, null)]
    public async Task Edit_WithoutContent_DoesNotDisplaceValidEdit(bool originalArrivesLast, bool emptyFirst, string? empty)
    {
        if (!originalArrivesLast)
        {
            await AddMessageAsync();
        }

        SideEvent[] events = [Edit("v2", 5), Edit(empty, 10)];
        foreach (var sideEvent in emptyFirst ? events.Reverse() : events)
        {
            await SubmitAsync(sideEvent);
        }

        if (originalArrivesLast)
        {
            await AddMessageAsync();
        }

        var message = await MessageAsync();
        Assert.Equal("v2", message.Text);
        Assert.Equal(T0.AddSeconds(5), message.EditedAt);
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task Changes_AffectOnlyTheirOwnGroup_AndChangeSeqIsPerGroup()
    {
        await AddMessageAsync("G1");
        await AddMessageAsync("G2");
        await AddMessageAsync("G2", "m2");

        await SubmitAsync(Unsend(groupId: "G2"));
        await SubmitAsync(Unsend(groupId: "G2", lineMessageId: "m2"));
        await SubmitAsync(Edit("edited", groupId: "G1"));

        Assert.Null((await MessageAsync("G1")).UnsentAt);
        Assert.Equal("original", (await MessageAsync("G2")).Text);
        Assert.Equal(Seq(1), (await MessageAsync("G1")).ChangeSeq);
        Assert.Equal(Seq(1), (await MessageAsync("G2")).ChangeSeq);
        Assert.Equal(Seq(2), (await MessageAsync("G2", "m2")).ChangeSeq);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ChangeSeq_AfterNewestChangesAreDeleted_IsNotReused(int newChanges)
    {
        // 保留期清除或刪除歷史訊息會帶走流水號最大的那幾則。號碼若因此倒退，
        // 手上還拿著舊起點的頁面就會漏掉之後的變更
        for (var i = 1; i <= 3; i++)
        {
            await AddMessageAsync(lineMessageId: $"old{i}");
            await SubmitAsync(Unsend(lineMessageId: $"old{i}"));
        }
        var cursor = (await MessageAsync(lineMessageId: "old3")).ChangeSeq;
        await _dbContext.GroupMessages.ExecuteDeleteAsync();

        _clock.Now = T0.AddHours(1);
        for (var i = 1; i <= newChanges; i++)
        {
            await AddMessageAsync(lineMessageId: $"new{i}");
            await SubmitAsync(Unsend(lineMessageId: $"new{i}"));
        }

        var sequences = await _dbContext.GroupMessages.OrderBy(m => m.Id).Select(m => m.ChangeSeq).ToListAsync();
        Assert.Equal(newChanges, sequences.Distinct().Count());
        Assert.All(sequences, seq => Assert.True(seq > cursor, $"{seq} 應大於 {cursor}"));
    }

    [Fact]
    public async Task ChangeSeq_ClockMovedBack_StillIncreases()
    {
        await AddMessageAsync();
        await AddMessageAsync(lineMessageId: "m2");
        await SubmitAsync(Unsend());

        _clock.Now = T0.AddDays(-1);
        await SubmitAsync(Unsend(lineMessageId: "m2"));

        Assert.Equal(Seq(2), (await MessageAsync(lineMessageId: "m2")).ChangeSeq);
    }

    [Fact]
    public async Task UnknownKind_ReturnsFalseAndWritesNothing()
    {
        await AddMessageAsync();

        Assert.False(await _applier.SubmitAsync(Unsend() with { Kind = "reaction" }, CancellationToken.None));

        Assert.Empty(await PendingAsync());
        Assert.Null((await MessageAsync()).ChangeSeq);
    }

    [Theory]
    [InlineData(10, 20, "second")]
    [InlineData(20, 10, "first")]
    public async Task Staging_KeepsOnlyTheNewerEventOfSameKind(int firstSeconds, int secondSeconds, string expected)
    {
        await SubmitAsync(Edit("first", firstSeconds));
        await SubmitAsync(Edit("second", secondSeconds));

        var pending = Assert.Single(await PendingAsync());
        Assert.Equal(expected, pending.Text);
        Assert.Equal(T0.AddSeconds(20), pending.EventTimestamp);
    }

    [Theory]
    [InlineData(5, "mine")]
    [InlineData(20, "theirs")]
    public async Task Staging_ConcurrentInsertOnSameKey_KeepsTheNewerVersion(int theirSeconds, string expected)
    {
        var interceptor = new SaveFailureInterceptor
        {
            BeforeSaveOnce = async () =>
            {
                using var other = CreateContext();
                await CreateApplier(other).SubmitAsync(Edit("theirs", theirSeconds), CancellationToken.None);
            }
        };
        using var dbContext = CreateContext(interceptor);

        await CreateApplier(dbContext).SubmitAsync(Edit("mine", 10), CancellationToken.None);

        Assert.Equal(expected, Assert.Single(await PendingAsync()).Text);
        Assert.Empty(dbContext.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Staging_OlderInsertedAfterUpdateMissed_KeepsTheNewerVersion()
    {
        await AddMessageAsync();
        var interceptor = new CommandFailureInterceptor();
        using var dbContext = CreateContext(interceptor);
        interceptor.BeforeExecute = command =>
        {
            if (!command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal))
            {
                return;
            }

            // UPDATE 已經找不到列、還沒查是否存在之前，較舊的版本插了進來
            interceptor.BeforeExecute = null;
            using var other = CreateContext();
            other.PendingMessageChanges.Add(new PendingMessageChange
            {
                GroupId = "G1", LineMessageId = "m1", Kind = MessageChangeKind.Edit,
                EventTimestamp = T0.AddSeconds(5), Text = "older", ReceivedAt = T0
            });
            other.SaveChanges();
        };

        await CreateApplier(dbContext).SubmitAsync(Edit("newer", 10), CancellationToken.None);

        Assert.Null(interceptor.BeforeExecute);
        Assert.Equal("newer", (await MessageAsync()).Text);
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task Staging_ComparesInstants_NotOffsetLocalTime()
    {
        await SubmitAsync(Edit("newer", 20));
        var older = Edit("older", 10);

        await SubmitAsync(older with { EventTimestamp = older.EventTimestamp.ToOffset(TimeSpan.FromHours(8)) });

        Assert.Equal("newer", Assert.Single(await PendingAsync()).Text);
    }

    [Fact]
    public async Task Staging_Overwrite_RefreshesReceivedAt()
    {
        var time = new FakeTimeProvider { Now = T0 };
        var applier = new MessageChangeApplier(_dbContext, time, NullLogger<MessageChangeApplier>.Instance);
        await applier.SubmitAsync(Edit("first", 10), CancellationToken.None);
        time.Now = T0.AddDays(5);

        await applier.SubmitAsync(Edit("second", 20), CancellationToken.None);

        Assert.Equal(T0.AddDays(5), Assert.Single(await PendingAsync()).ReceivedAt);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Submit_WhenDatabaseFails_Throws()
    {
        await _dbContext.Database.ExecuteSqlRawAsync("DROP TABLE PendingMessageChanges");

        await Assert.ThrowsAnyAsync<Exception>(() => SubmitAsync(Unsend()));
    }

    [Fact]
    public async Task Apply_DoesNotDeleteVersionOverwrittenMeanwhile()
    {
        await AddMessageAsync();
        var interceptor = new CommandFailureInterceptor();
        using var dbContext = CreateContext(interceptor);
        interceptor.BeforeExecute = command =>
        {
            if (!command.CommandText.StartsWith("UPDATE \"GroupMessages\"", StringComparison.Ordinal))
            {
                return;
            }

            // 套用舊版的當下，另一邊把暫存覆寫成較新的版本
            interceptor.BeforeExecute = null;
            using var other = CreateContext();
            var newer = T0.AddSeconds(30);
            other.PendingMessageChanges.ExecuteUpdate(s => s
                .SetProperty(p => p.EventTimestamp, newer)
                .SetProperty(p => p.Text, "newer"));
        };

        await CreateApplier(dbContext).SubmitAsync(Edit("older", 10), CancellationToken.None);

        Assert.Equal("newer", Assert.Single(await PendingAsync()).Text);
    }

    [Fact]
    public async Task Edit_WithEncryption_StoresCiphertext()
    {
        var cipher = new FieldCipher(
            OptionsFactory.Create(new EncryptionOptions { Enabled = true, Key = Convert.ToBase64String(new byte[32]) }),
            NullLogger<FieldCipher>.Instance);
        using var dbContext = new MessageDbContext(
            new DbContextOptionsBuilder<MessageDbContext>().UseSqlite(_connection).Options, cipher);
        var applier = CreateApplier(dbContext);

        // 暫存（新增與覆寫兩條寫入路徑）
        await applier.SubmitAsync(Edit("secret-1", 10), CancellationToken.None);
        Assert.StartsWith("ENC2:", await RawTextAsync("SELECT Text AS Value FROM PendingMessageChanges"));
        await applier.SubmitAsync(Edit("secret-2", 20), CancellationToken.None);
        Assert.StartsWith("ENC2:", await RawTextAsync("SELECT Text AS Value FROM PendingMessageChanges"));

        // 套用到原訊息
        await CreateSink(dbContext).SubmitAsync(Envelope(), CancellationToken.None);
        var raw = await RawTextAsync("SELECT Text AS Value FROM GroupMessages");
        Assert.StartsWith("ENC2:", raw);
        Assert.Equal("secret-2", (await dbContext.GroupMessages.AsNoTracking().SingleAsync()).Text);
    }

    private Task<string> RawTextAsync(string sql) =>
        _dbContext.Database.SqlQueryRaw<string>(sql).SingleAsync();

    // === 一般訊息落地觸發的套用 ===

    [Fact]
    public async Task DuplicateMessage_FoundByPrecheck_AppliesPendingChange()
    {
        await AddMessageAsync();
        await StagePendingUnsendAsync();

        await CreateSink(_dbContext).SubmitAsync(Envelope("evt-G1-m1"), CancellationToken.None);

        Assert.NotNull((await MessageAsync()).UnsentAt);
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task DuplicateMessage_FoundAfterSaveConflict_AppliesPendingChange()
    {
        await StagePendingUnsendAsync();
        var interceptor = new SaveFailureInterceptor
        {
            BeforeSaveOnce = async () =>
            {
                using var other = CreateContext();
                other.GroupMessages.Add(new GroupMessage
                {
                    WebhookEventId = "evt-1", LineMessageId = "m1", GroupId = "G1", MessageType = "text",
                    Text = "original", EventTimestamp = T0, ReceivedAt = T0
                });
                await other.SaveChangesAsync();
            }
        };
        using var dbContext = CreateContext(interceptor);

        await CreateSink(dbContext).SubmitAsync(Envelope(), CancellationToken.None);

        Assert.NotNull((await MessageAsync()).UnsentAt);
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task ApplyFailure_DoesNotFailMessageNorPoisonSharedContext()
    {
        await StagePendingUnsendAsync();
        var interceptor = new CommandFailureInterceptor
        {
            FailWhen = c => c.CommandText.StartsWith("UPDATE \"GroupMessages\"", StringComparison.Ordinal)
        };
        using var dbContext = CreateContext(interceptor);
        var sink = CreateSink(dbContext);

        await sink.SubmitAsync(Envelope(), CancellationToken.None);
        await sink.SubmitAsync(Envelope("evt-2", "m2"), CancellationToken.None);

        Assert.Equal(2, await _dbContext.GroupMessages.CountAsync());
        Assert.Null((await MessageAsync()).UnsentAt);
        Assert.Single(await PendingAsync());
    }

    [Fact]
    public async Task PendingTableMissing_MessageIsStillSaved()
    {
        await _dbContext.Database.ExecuteSqlRawAsync("DROP TABLE PendingMessageChanges");

        await CreateSink(_dbContext).SubmitAsync(Envelope(), CancellationToken.None);

        Assert.Equal("original", (await MessageAsync()).Text);
    }

    private async Task StagePendingUnsendAsync()
    {
        _dbContext.PendingMessageChanges.Add(new PendingMessageChange
        {
            GroupId = "G1", LineMessageId = "m1", Kind = MessageChangeKind.Unsend,
            EventTimestamp = T0.AddSeconds(10), ReceivedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }
}
