using System.Data.Common;
using MessageService.Data;
using MessageService.Models;
using MessageService.Options;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MessageService.Tests.Services;

public class RetentionCleanupServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly CommandFailureInterceptor _commands = new();

    public RetentionCleanupServiceTests()
    {
        _connection = SqliteTestDatabase.CreateOpenConnection();

        var services = new ServiceCollection();
        services.AddDbContext<MessageDbContext>(o => o.UseSqlite(_connection).AddInterceptors(_commands));
        AddApplier(services);
        _provider = services.BuildServiceProvider();

        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<MessageDbContext>().Database.EnsureCreated();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private RetentionCleanupService CreateService() => new(
        _provider.GetRequiredService<IServiceScopeFactory>(),
        OptionsFactory.Create(new RetentionOptions()),
        TimeProvider.System,
        NullLogger<RetentionCleanupService>.Instance);

    private async Task SetRetentionDaysAsync(int days)
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var settings = await dbContext.ViewerSettings.SingleAsync(v => v.Id == ViewerSettings.SingletonId);
        settings.RetentionDays = days;
        await dbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task RunCleanupAsync_RemovesMessagesOlderThanRetentionDays_AndCascadesContent()
    {
        await SetRetentionDaysAsync(1095); // 3 年，跟改版前的預設值對齊
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.GroupMessages.AddRange(
                new GroupMessage
                {
                    WebhookEventId = "old",
                    LineMessageId = "m-old",
                    GroupId = "G1",
                    MessageType = "image",
                    EventTimestamp = DateTimeOffset.UtcNow.AddDays(-1096),
                    ReceivedAt = DateTimeOffset.UtcNow.AddDays(-1096),
                    Content = new MessageContent
                    {
                        DownloadStatus = DownloadStatus.Completed,
                        Blob = new MessageContentBlob { Content = [1, 2, 3] },
                        ContentType = "image/jpeg"
                    }
                },
                new GroupMessage
                {
                    WebhookEventId = "recent",
                    LineMessageId = "m-recent",
                    GroupId = "G1",
                    MessageType = "text",
                    Text = "still here",
                    EventTimestamp = DateTimeOffset.UtcNow.AddDays(-1),
                    ReceivedAt = DateTimeOffset.UtcNow.AddDays(-1)
                });
            await dbContext.SaveChangesAsync();
        }

        await CreateService().RunCleanupAsync(CancellationToken.None);

        using var verifyScope = _provider.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var remaining = await verifyContext.GroupMessages.ToListAsync();
        var remainingContents = await verifyContext.MessageContents.ToListAsync();

        var remainingMessage = Assert.Single(remaining);
        Assert.Equal("recent", remainingMessage.WebhookEventId);
        Assert.Empty(remainingContents);
    }

    [Fact]
    public async Task RunCleanupAsync_GroupsLastMessagePointer_RecalculatedAfterItsMessageIsDeleted()
    {
        await SetRetentionDaysAsync(1095);
        GroupMessage oldMessage, recentMessage;
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            oldMessage = new GroupMessage
            {
                WebhookEventId = "old", LineMessageId = "m-old", GroupId = "G1", MessageType = "text", Text = "old",
                EventTimestamp = DateTimeOffset.UtcNow.AddDays(-1096), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-1096)
            };
            recentMessage = new GroupMessage
            {
                WebhookEventId = "recent", LineMessageId = "m-recent", GroupId = "G1", MessageType = "text", Text = "recent",
                EventTimestamp = DateTimeOffset.UtcNow.AddDays(-1), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-1)
            };
            dbContext.GroupMessages.AddRange(oldMessage, recentMessage);
            await dbContext.SaveChangesAsync();

            // 模擬「Groups.LastMessageId 目前指向即將被清除的那則」——側欄快取還沒追上
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1", UpdatedAt = DateTimeOffset.UtcNow,
                LastMessageId = oldMessage.Id, LastMessageAt = oldMessage.EventTimestamp
            });
            await dbContext.SaveChangesAsync();
        }

        await CreateService().RunCleanupAsync(CancellationToken.None);

        using var verifyScope = _provider.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var group = await verifyContext.Groups.AsNoTracking().SingleAsync(g => g.GroupId == "G1");
        Assert.Equal(recentMessage.Id, group.LastMessageId);
        // SQLite 的 DateTimeOffsetToBinaryConverter 來回轉換會有微秒等級的精度損失，
        // 不是這裡要驗證的重點，只比對到毫秒
        Assert.Equal(recentMessage.EventTimestamp, group.LastMessageAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task RunCleanupAsync_GroupWithAllMessagesDeleted_ClearsLastMessagePointer()
    {
        await SetRetentionDaysAsync(1095);
        GroupMessage oldMessage;
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            oldMessage = new GroupMessage
            {
                WebhookEventId = "old", LineMessageId = "m-old", GroupId = "G1", MessageType = "text", Text = "old",
                EventTimestamp = DateTimeOffset.UtcNow.AddDays(-1096), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-1096)
            };
            dbContext.GroupMessages.Add(oldMessage);
            await dbContext.SaveChangesAsync();

            dbContext.Groups.Add(new Group
            {
                GroupId = "G1", UpdatedAt = DateTimeOffset.UtcNow,
                LastMessageId = oldMessage.Id, LastMessageAt = oldMessage.EventTimestamp
            });
            await dbContext.SaveChangesAsync();
        }

        await CreateService().RunCleanupAsync(CancellationToken.None);

        using var verifyScope = _provider.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var group = await verifyContext.Groups.AsNoTracking().SingleAsync(g => g.GroupId == "G1");
        Assert.Null(group.LastMessageId);
        Assert.Null(group.LastMessageAt);
    }

    [Fact]
    public async Task RunCleanupAsync_NoViewerSettingsRow_FallsBackToDefaultRetentionDays()
    {
        // EnsureCreated() 的 HasData 一定會種好單列設定，這裡模擬萬一那筆不存在的防禦性情境
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.ViewerSettings.RemoveRange(dbContext.ViewerSettings);
            await dbContext.SaveChangesAsync();

            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "very-old", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "x",
                EventTimestamp = DateTimeOffset.UtcNow.AddDays(-(ViewerSettings.DefaultRetentionDays + 1)),
                ReceivedAt = DateTimeOffset.UtcNow.AddDays(-(ViewerSettings.DefaultRetentionDays + 1))
            });
            await dbContext.SaveChangesAsync();
        }

        await CreateService().RunCleanupAsync(CancellationToken.None);

        using var verifyScope = _provider.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();
        Assert.Empty(await verifyContext.GroupMessages.ToListAsync());
    }

    [Fact]
    public async Task RunCleanupAsync_UsesConfiguredRetentionDays_ShortWindow()
    {
        await SetRetentionDaysAsync(7);
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.GroupMessages.AddRange(
                new GroupMessage
                {
                    WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "old",
                    EventTimestamp = DateTimeOffset.UtcNow.AddDays(-8), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-8)
                },
                new GroupMessage
                {
                    WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "kept",
                    EventTimestamp = DateTimeOffset.UtcNow.AddDays(-6), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-6)
                });
            await dbContext.SaveChangesAsync();
        }

        await CreateService().RunCleanupAsync(CancellationToken.None);

        using var verifyScope = _provider.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var remaining = Assert.Single(await verifyContext.GroupMessages.ToListAsync());
        Assert.Equal("e2", remaining.WebhookEventId);
    }

    [Fact]
    public async Task RunCleanupAsync_MoreRowsThanBatchSize_DeletesAllAcrossMultipleBatches()
    {
        // BatchSize=1000，塞 1005 筆要被刪的舊訊息，驗證分批迴圈真的會跑到全部清完，
        // 不會在第一批之後就停下來
        await SetRetentionDaysAsync(1);
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            for (var i = 0; i < 1005; i++)
            {
                dbContext.GroupMessages.Add(new GroupMessage
                {
                    WebhookEventId = $"old-{i}", LineMessageId = $"m{i}", GroupId = "G1", MessageType = "text", Text = "x",
                    EventTimestamp = DateTimeOffset.UtcNow.AddDays(-2), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-2)
                });
            }
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "kept", LineMessageId = "m-kept", GroupId = "G1", MessageType = "text", Text = "kept",
                EventTimestamp = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow
            });
            await dbContext.SaveChangesAsync();
        }

        await CreateService().RunCleanupAsync(CancellationToken.None);

        using var verifyScope = _provider.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var remaining = Assert.Single(await verifyContext.GroupMessages.ToListAsync());
        Assert.Equal("kept", remaining.WebhookEventId);
    }

    [Fact]
    public async Task RunCleanupAsync_OrphanBlobWithNoParentMessageContent_IsRemovedByCleanup()
    {
        // 模擬「行程寫 blob 寫到一半被砍掉」或 cascade 失效的情境：
        // MessageContentBlobs 中存在一列，但沒有對應的 MessageContents 父列
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();

            // 先插入一筆完整的訊息（帶 Content 與 Blob），儲存後再直接刪掉 MessageContent 父列，
            // 讓 MessageContentBlob 成為孤兒（模擬 cascade 失效或行程中途中斷的情境）
            var msg = new GroupMessage
            {
                WebhookEventId = "orphan-test",
                LineMessageId = "m-orphan",
                GroupId = "G1",
                MessageType = "image",
                EventTimestamp = DateTimeOffset.UtcNow,
                ReceivedAt = DateTimeOffset.UtcNow,
                Content = new MessageContent
                {
                    DownloadStatus = DownloadStatus.Completed,
                    Blob = new MessageContentBlob { Content = [9, 8, 7] },
                    ContentType = "image/jpeg"
                }
            };
            dbContext.GroupMessages.Add(msg);
            await dbContext.SaveChangesAsync();

            // 直接刪除 MessageContent，讓 MessageContentBlob 成為孤兒
            await dbContext.MessageContents
                .Where(c => c.GroupMessageId == msg.Id)
                .ExecuteDeleteAsync();
        }

        await CreateService().RunCleanupAsync(CancellationToken.None);

        using var verifyScope = _provider.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();

        // 孤兒 blob 應已被清除
        Assert.Empty(await verifyContext.MessageContentBlobs.ToListAsync());
    }

    [Fact]
    public async Task RunCleanupAsync_NoCascadeFailure_OrphanCleanupDeletesZeroAndDoesNotAffectRetainedContent()
    {
        // cascade 正常運作時：到期訊息刪後其 blob 由 cascade 一起清，孤兒回收不應刪任何 blob，
        // 且不影響保留期內訊息的 blob
        await SetRetentionDaysAsync(1095);
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.GroupMessages.AddRange(
                new GroupMessage
                {
                    WebhookEventId = "old-blob",
                    LineMessageId = "m-old",
                    GroupId = "G1",
                    MessageType = "image",
                    EventTimestamp = DateTimeOffset.UtcNow.AddDays(-1096),
                    ReceivedAt = DateTimeOffset.UtcNow.AddDays(-1096),
                    Content = new MessageContent
                    {
                        DownloadStatus = DownloadStatus.Completed,
                        Blob = new MessageContentBlob { Content = [1, 2, 3] },
                        ContentType = "image/jpeg"
                    }
                },
                new GroupMessage
                {
                    WebhookEventId = "recent-blob",
                    LineMessageId = "m-recent",
                    GroupId = "G1",
                    MessageType = "image",
                    EventTimestamp = DateTimeOffset.UtcNow.AddDays(-1),
                    ReceivedAt = DateTimeOffset.UtcNow.AddDays(-1),
                    Content = new MessageContent
                    {
                        DownloadStatus = DownloadStatus.Completed,
                        Blob = new MessageContentBlob { Content = [4, 5, 6] },
                        ContentType = "image/jpeg"
                    }
                });
            await dbContext.SaveChangesAsync();
        }

        await CreateService().RunCleanupAsync(CancellationToken.None);

        using var verifyScope2 = _provider.CreateScope();
        var verifyContext2 = verifyScope2.ServiceProvider.GetRequiredService<MessageDbContext>();

        // 舊訊息（含其 blob）應已由 cascade 清除；保留期內訊息的 blob 應仍存在
        var remainingMessages = await verifyContext2.GroupMessages.ToListAsync();
        var remainingBlobs = await verifyContext2.MessageContentBlobs.ToListAsync();
        var remainingContents = await verifyContext2.MessageContents.ToListAsync();

        var remaining = Assert.Single(remainingMessages);
        Assert.Equal("recent-blob", remaining.WebhookEventId);

        // blob 數量與 content 數量相等——沒有孤兒，也沒有誤刪保留期內的 blob
        Assert.Equal(remainingContents.Count, remainingBlobs.Count);
        Assert.Single(remainingBlobs);
    }

    [Fact]
    public async Task RunCleanupAsync_AcrossMultipleBatches_ExecutesOrphanBlobCleanupOnlyOnceAtEndOfRun()
    {
        using var connection = SqliteTestDatabase.CreateOpenConnection();
        var interceptor = new OrphanBlobCommandCountingInterceptor();

        var services = new ServiceCollection();
        services.AddDbContext<MessageDbContext>(o =>
            o.UseSqlite(connection)
             .AddInterceptors(interceptor));
        AddApplier(services);
        using var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            db.Database.EnsureCreated();

            var settings = await db.ViewerSettings.SingleAsync(v => v.Id == ViewerSettings.SingletonId);
            settings.RetentionDays = 1;
            await db.SaveChangesAsync();

            // 建立 1005 筆過期訊息（BatchSize = 1000，將觸發 2 批刪除）
            for (var i = 0; i < 1005; i++)
            {
                db.GroupMessages.Add(new GroupMessage
                {
                    WebhookEventId = $"old-{i}",
                    LineMessageId = $"m{i}",
                    GroupId = "G1",
                    MessageType = "text",
                    Text = "x",
                    EventTimestamp = DateTimeOffset.UtcNow.AddDays(-2),
                    ReceivedAt = DateTimeOffset.UtcNow.AddDays(-2)
                });
            }

            // 建立 1 筆保留期內的訊息（附帶 Content 與 Blob）
            var keptMsg = new GroupMessage
            {
                WebhookEventId = "kept",
                LineMessageId = "m-kept",
                GroupId = "G1",
                MessageType = "image",
                EventTimestamp = DateTimeOffset.UtcNow,
                ReceivedAt = DateTimeOffset.UtcNow,
                Content = new MessageContent
                {
                    DownloadStatus = DownloadStatus.Completed,
                    Blob = new MessageContentBlob { Content = [1, 2, 3] },
                    ContentType = "image/jpeg"
                }
            };
            db.GroupMessages.Add(keptMsg);
            await db.SaveChangesAsync();

            // 建立 1 筆過期且孤兒 blob 的訊息（模擬 cascade 失效或非預期孤兒）
            var orphanMsg = new GroupMessage
            {
                WebhookEventId = "orphan",
                LineMessageId = "m-orphan",
                GroupId = "G1",
                MessageType = "image",
                EventTimestamp = DateTimeOffset.UtcNow.AddDays(-2),
                ReceivedAt = DateTimeOffset.UtcNow.AddDays(-2),
                Content = new MessageContent
                {
                    DownloadStatus = DownloadStatus.Completed,
                    Blob = new MessageContentBlob { Content = [9, 9, 9] },
                    ContentType = "image/jpeg"
                }
            };
            db.GroupMessages.Add(orphanMsg);
            await db.SaveChangesAsync();

            // 刪除 MessageContent 讓其 Blob 成為孤兒
            await db.MessageContents
                .Where(c => c.GroupMessageId == orphanMsg.Id)
                .ExecuteDeleteAsync();
        }

        interceptor.Reset();

        var service = new RetentionCleanupService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new RetentionOptions()),
            TimeProvider.System,
            NullLogger<RetentionCleanupService>.Instance);

        await service.RunCleanupAsync(CancellationToken.None);

        using (var verifyScope = provider.CreateScope())
        {
            var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();

            // 1005 筆過期訊息已全被刪除，只剩 keptMsg
            var remainingMessages = await verifyContext.GroupMessages.ToListAsync();
            var singleMsg = Assert.Single(remainingMessages);
            Assert.Equal("kept", singleMsg.WebhookEventId);

            // 孤兒 blob 已被清掉，只剩 keptMsg 的 blob
            var remainingBlobs = await verifyContext.MessageContentBlobs.ToListAsync();
            Assert.Single(remainingBlobs);

            // 驗證孤兒清理指令在跨多批次刪除時，整輪只被執行了 1 次（而非每批次一次 + 結尾一次共 3 次）
            Assert.Equal(1, interceptor.OrphanCleanupCommandCount);
        }
    }

    private static void AddApplier(IServiceCollection services)
    {
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<MessageChangeApplier>();
    }

    private static GroupMessage Message(string groupId, string lineMessageId, int ageDays = 0) => new()
    {
        WebhookEventId = $"evt-{groupId}-{lineMessageId}", LineMessageId = lineMessageId, GroupId = groupId,
        MessageType = "text", Text = "x",
        EventTimestamp = DateTimeOffset.UtcNow.AddDays(-ageDays), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-ageDays)
    };

    private static PendingMessageChange PendingUnsend(string groupId, string lineMessageId, int ageDays = 0) => new()
    {
        GroupId = groupId, LineMessageId = lineMessageId, Kind = MessageChangeKind.Unsend,
        EventTimestamp = DateTimeOffset.UtcNow.AddDays(-ageDays), ReceivedAt = DateTimeOffset.UtcNow.AddDays(-ageDays)
    };

    private async Task SeedAsync(Action<MessageDbContext> seed)
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        seed(dbContext);
        await dbContext.SaveChangesAsync();
    }

    private async Task<T> QueryAsync<T>(Func<MessageDbContext, Task<T>> query)
    {
        using var scope = _provider.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<MessageDbContext>());
    }

    [Fact]
    public async Task RunCleanupAsync_AppliesChangeThatFailedWhenMessageArrived()
    {
        await SeedAsync(db => db.PendingMessageChanges.Add(PendingUnsend("G1", "m1")));
        _commands.FailWhen = c => c.CommandText.StartsWith("UPDATE \"GroupMessages\"", StringComparison.Ordinal);
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            var sink = new DirectIngestSink(
                dbContext, scope.ServiceProvider.GetRequiredService<MessageChangeApplier>(),
                NullLogger<DirectIngestSink>.Instance);
            await sink.SubmitAsync(
                new IngestEnvelope("evt-1", "m1", "G1", "U1", "text", "hello", null, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false, null),
                CancellationToken.None);
        }
        Assert.Null(await QueryAsync(db => db.GroupMessages.Select(m => m.UnsentAt).SingleAsync()));

        _commands.FailWhen = null;
        await CreateService().RunCleanupAsync(CancellationToken.None);

        Assert.NotNull(await QueryAsync(db => db.GroupMessages.Select(m => m.UnsentAt).SingleAsync()));
        Assert.Equal(0, await QueryAsync(db => db.PendingMessageChanges.CountAsync()));
    }

    [Fact]
    public async Task RunCleanupAsync_PendingChangeFailingToApply_DoesNotStopOthersNorPurge()
    {
        await SetRetentionDaysAsync(30);
        await SeedAsync(db =>
        {
            db.GroupMessages.AddRange(Message("G-BAD", "m1"), Message("G1", "m1"), Message("G1", "expired", ageDays: 40));
            db.PendingMessageChanges.AddRange(
                PendingUnsend("G-BAD", "m1"),
                PendingUnsend("G1", "m1"),
                PendingUnsend("G1", "orphan", ageDays: 31));
        });
        _commands.FailWhen = c => c.CommandText.StartsWith("UPDATE \"GroupMessages\"", StringComparison.Ordinal)
            && c.Parameters.Cast<DbParameter>().Any(p => "G-BAD".Equals(p.Value));

        await CreateService().RunCleanupAsync(CancellationToken.None);

        _commands.FailWhen = null;
        Assert.Equal(2, await QueryAsync(db => db.GroupMessages.CountAsync()));
        Assert.NotNull(await QueryAsync(db => db.GroupMessages.Where(m => m.GroupId == "G1").Select(m => m.UnsentAt).SingleAsync()));
        Assert.Equal("G-BAD", await QueryAsync(db => db.PendingMessageChanges.Select(p => p.GroupId).SingleAsync()));
    }

    [Fact]
    public async Task RunCleanupAsync_WholeReapplyFails_StillPurgesExpiredData()
    {
        await SetRetentionDaysAsync(30);
        await SeedAsync(db =>
        {
            db.GroupMessages.AddRange(Message("G1", "m1"), Message("G1", "expired", ageDays: 40));
            db.PendingMessageChanges.AddRange(PendingUnsend("G1", "m1"), PendingUnsend("G1", "orphan", ageDays: 31));
        });
        _commands.FailWhen = c => c.CommandText.StartsWith("SELECT", StringComparison.Ordinal)
            && c.CommandText.Contains("\"PendingMessageChanges\"", StringComparison.Ordinal);

        await CreateService().RunCleanupAsync(CancellationToken.None);

        _commands.FailWhen = null;
        Assert.Equal("m1", await QueryAsync(db => db.GroupMessages.Select(m => m.LineMessageId).SingleAsync()));
        Assert.Equal("m1", await QueryAsync(db => db.PendingMessageChanges.Select(p => p.LineMessageId).SingleAsync()));
    }

    [Fact]
    public async Task RunCleanupAsync_PendingTableMissing_StillPurgesExpiredMessages()
    {
        await SetRetentionDaysAsync(30);
        await SeedAsync(db => db.GroupMessages.Add(Message("G1", "expired", ageDays: 40)));
        await QueryAsync(db => db.Database.ExecuteSqlRawAsync("DROP TABLE PendingMessageChanges"));

        await CreateService().RunCleanupAsync(CancellationToken.None);

        Assert.Equal(0, await QueryAsync(db => db.GroupMessages.CountAsync()));
    }

    [Fact]
    public async Task RunCleanupAsync_KeepsPendingChangeAt29Days_RemovesAt31Days()
    {
        var justOver30Days = PendingUnsend("G1", "day30plus");
        justOver30Days.ReceivedAt = DateTimeOffset.UtcNow.AddDays(-30).AddHours(-1);
        await SeedAsync(db => db.PendingMessageChanges.AddRange(
            PendingUnsend("G1", "day29", ageDays: 29), justOver30Days, PendingUnsend("G1", "day31", ageDays: 31)));

        await CreateService().RunCleanupAsync(CancellationToken.None);

        Assert.Equal("day29", await QueryAsync(db => db.PendingMessageChanges.Select(p => p.LineMessageId).SingleAsync()));
    }

    [Fact]
    public async Task RunCleanupAsync_ReappliesBacklogLargerThanOneBatch()
    {
        await SeedAsync(db =>
        {
            for (var i = 0; i < 501; i++)
            {
                db.GroupMessages.Add(Message("G1", $"m{i}"));
                db.PendingMessageChanges.Add(PendingUnsend("G1", $"m{i}"));
            }
        });

        await CreateService().RunCleanupAsync(CancellationToken.None);

        Assert.Equal(501, await QueryAsync(db => db.GroupMessages.CountAsync(m => m.UnsentAt != null)));
        Assert.Equal(0, await QueryAsync(db => db.PendingMessageChanges.CountAsync()));
    }

    private sealed class OrphanBlobCommandCountingInterceptor : DbCommandInterceptor
    {
        private int _orphanCleanupCommandCount;

        public int OrphanCleanupCommandCount => _orphanCleanupCommandCount;

        public void Reset() => _orphanCleanupCommandCount = 0;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("MessageContentBlobs", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _orphanCleanupCommandCount);
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            if (command.CommandText.Contains("MessageContentBlobs", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _orphanCleanupCommandCount);
            }

            return base.NonQueryExecuting(command, eventData, result);
        }
    }
}
