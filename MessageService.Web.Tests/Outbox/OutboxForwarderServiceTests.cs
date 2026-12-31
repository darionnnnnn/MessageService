using MessageService.Options;
using MessageService.Outbox;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MessageService.Tests.Outbox;

public class OutboxForwarderServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly FakeIngestSink _sink = new();
    private readonly FakeContentDownloadQueue _downloadQueue = new();
    private readonly FakeProfileRefreshQueue _profileRefreshQueue = new();

    public OutboxForwarderServiceTests()
    {
        _connection = SqliteTestDatabase.CreateOpenConnection();

        var services = new ServiceCollection();
        services.AddDbContext<OutboxDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<IIngestSink>(_sink);
        _provider = services.BuildServiceProvider();

        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<OutboxDbContext>().Database.EnsureCreated();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private OutboxForwarderService CreateForwarder(
        OutboxOptions? options = null,
        HeartbeatOptions? heartbeatOptions = null,
        Microsoft.Extensions.Options.IOptions<IngestOptions>? ingestOptions = null,
        ILogger<OutboxForwarderService>? logger = null,
        EdgeChannelState? channelState = null,
        IOutboxSignal? signal = null,
        ILogger<SideEntryBacklogMonitor>? monitorLogger = null) =>
        new(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            signal ?? new FakeOutboxSignal(),
            _downloadQueue,
            _profileRefreshQueue,
            channelState != null ? channelState : new EdgeChannelState(
                OptionsFactory.Create(new DeploymentOptions()), ingestOptions != null ? ingestOptions : OptionsFactory.Create(new IngestOptions()),
                TimeProvider.System),
            OptionsFactory.Create(options != null ? options : new OutboxOptions
            {
                BatchSize = 50,
                BaseRetryDelaySeconds = 5,
                MaxRetryDelaySeconds = 300
            }),
            OptionsFactory.Create(heartbeatOptions != null ? heartbeatOptions : new HeartbeatOptions()),
            ingestOptions != null ? ingestOptions : OptionsFactory.Create(new IngestOptions()),
            logger != null ? logger : NullLogger<OutboxForwarderService>.Instance,
            CreateSideForwarder(options, channelState),
            new SideEntryBacklogMonitor(TimeProvider.System, monitorLogger ?? NullLogger<SideEntryBacklogMonitor>.Instance));

    private SideEntryForwarder CreateSideForwarder(
        OutboxOptions? options = null,
        EdgeChannelState? channelState = null,
        TimeProvider? timeProvider = null,
        ILogger<SideEntryForwarder>? logger = null) =>
        new(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            channelState ?? new EdgeChannelState(
                OptionsFactory.Create(new DeploymentOptions()), OptionsFactory.Create(new IngestOptions()),
                TimeProvider.System),
            OptionsFactory.Create(options ?? new OutboxOptions()),
            timeProvider ?? TimeProvider.System,
            logger ?? NullLogger<SideEntryForwarder>.Instance);

    private static IngestEnvelope SampleEnvelope(string webhookEventId = "evt-1") => new(
        WebhookEventId: webhookEventId,
        LineMessageId: "m1",
        GroupId: "G1",
        UserId: "U1",
        MessageType: "text",
        Text: "hello",
        StickerId: null,
        PackageId: null,
        EventTimestamp: DateTimeOffset.FromUnixTimeMilliseconds(1700000000000),
        ReceivedAt: DateTimeOffset.UtcNow,
        HasContent: false,
        ContentFileName: null);

    private async Task<OutboxEntry> SeedEntryAsync(IngestEnvelope? envelope = null, DateTimeOffset? nextAttemptAt = null, int attempts = 0)
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();

        var entry = new OutboxEntry
        {
            WebhookEventId = (envelope ?? SampleEnvelope()).WebhookEventId,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(envelope ?? SampleEnvelope()),
            CreatedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = nextAttemptAt,
            Attempts = attempts
        };
        dbContext.Entries.Add(entry);
        await dbContext.SaveChangesAsync();
        return entry;
    }

    private async Task<List<OutboxEntry>> GetRemainingEntriesAsync()
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        return await dbContext.Entries.ToListAsync();
    }

    [Fact]
    public async Task ProcessBatchAsync_EmptyOutbox_ReturnsFalse()
    {
        var forwarder = CreateForwarder();

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.False(processedAny);
    }

    [Fact]
    public async Task ProcessBatchAsync_DueEntry_SubmitsToSinkAndRemovesFromOutbox()
    {
        await SeedEntryAsync(SampleEnvelope("evt-1"));
        var forwarder = CreateForwarder();

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny);
        var submitted = Assert.Single(_sink.Submitted);
        Assert.Equal("evt-1", submitted.WebhookEventId);
        Assert.Empty(await GetRemainingEntriesAsync());
    }

    [Fact]
    public async Task ProcessBatchAsync_SinkReturnsContentId_EnqueuesLocalDownload()
    {
        // Stage 3：forwarder 拿到 IngestResult 後要用「這台主機自己的」佇列呼叫
        // IngestSideEffects——這是拆機模式下 Line 端知道要下載哪筆媒體的唯一管道
        _sink.NextContentId = 99;
        await SeedEntryAsync(SampleEnvelope("evt-media"));
        var forwarder = CreateForwarder();

        await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(99, Assert.Single(_downloadQueue.Enqueued));
    }

    [Fact]
    public async Task ProcessBatchAsync_TextMessage_DoesNotEnqueueDownloadButEnqueuesProfileRefresh()
    {
        await SeedEntryAsync(SampleEnvelope("evt-text"));
        var forwarder = CreateForwarder();

        await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.Empty(_downloadQueue.Enqueued);
        var task = Assert.Single(_profileRefreshQueue.Enqueued);
        Assert.Equal("G1", task.GroupId); // SampleEnvelope 的預設 GroupId
    }

    [Fact]
    public async Task ProcessBatchAsync_SinkThrows_KeepsEntryAndSchedulesRetry()
    {
        await SeedEntryAsync(SampleEnvelope("evt-1"));
        _sink.ThrowOnNextSubmit = new InvalidOperationException("backend unreachable");
        var forwarder = CreateForwarder(new OutboxOptions { BatchSize = 50, BaseRetryDelaySeconds = 5, MaxRetryDelaySeconds = 300 });

        var before = DateTimeOffset.UtcNow;
        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny); // 有嘗試處理，即使失敗——"processedAny" 代表這輪不是空手而回
        Assert.Empty(_sink.Submitted);
        var remaining = Assert.Single(await GetRemainingEntriesAsync());
        Assert.Equal(1, remaining.Attempts);
        Assert.NotNull(remaining.NextAttemptAt);
        Assert.True(remaining.NextAttemptAt > before, "重試時間應該被排到未來，不是立刻可再處理");
        Assert.Contains("backend unreachable", remaining.LastError);
    }

    [Fact]
    public async Task ProcessBatchAsync_EntryNotYetDue_IsNotPickedUp()
    {
        await SeedEntryAsync(SampleEnvelope("evt-1"), nextAttemptAt: DateTimeOffset.UtcNow.AddMinutes(10));
        var forwarder = CreateForwarder();

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.False(processedAny);
        Assert.Empty(_sink.Submitted);
        Assert.Single(await GetRemainingEntriesAsync());
    }

    [Fact]
    public async Task ProcessBatchAsync_EntryPastDue_IsPickedUp()
    {
        await SeedEntryAsync(SampleEnvelope("evt-1"), nextAttemptAt: DateTimeOffset.UtcNow.AddSeconds(-1), attempts: 2);
        var forwarder = CreateForwarder();

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny);
        Assert.Single(_sink.Submitted);
    }

    [Fact]
    public async Task ProcessBatchAsync_OneEntryThrowsTransiently_EntireBatchRetriedAtBackoff()
    {
        // 問題9：批次改一次 HTTP 請求送整批（見 IIngestSink.SubmitBatchAsync），中途遇到暫時性
        // 失敗（非 PermanentIngestException）視為整批這次沒處理完，不像舊版逐筆各自獨立重試——
        // 已成功的項目重送是安全的（冪等），下次整批重試即可，不需要逐筆記錄處理到哪
        await SeedEntryAsync(SampleEnvelope("evt-fails"));
        await SeedEntryAsync(SampleEnvelope("evt-ok"));
        // Dictionary/List 順序取決於 Id 遞增，Id 較小的（先插入的）先跑到；讓先跑到的那個失敗，
        // 預設的 SubmitBatchAsync 逐筆呼叫在這裡就中止，evt-ok 完全不會被嘗試
        _sink.ThrowOnNextSubmit = new InvalidOperationException("boom");
        var forwarder = CreateForwarder();

        await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.Empty(_sink.Submitted);
        var remaining = await GetRemainingEntriesAsync();
        Assert.Equal(2, remaining.Count);
        Assert.All(remaining, e => Assert.Equal(1, e.Attempts));
        Assert.All(remaining, e => Assert.NotNull(e.NextAttemptAt));
    }

    [Fact]
    public async Task ProcessBatchAsync_EntryMissingFromBatchResponse_GetsBackoff_NotImmediateRerun()
    {
        // 對端行為異常的防禦：批次回應沒提到某個項目時（現有兩套 sink 實作都不會這樣，
        // 走到這裡代表對端有 bug），該項目必須照退避排程——「原樣不動」的話 NextAttemptAt
        // 沒推進，ProcessBatchAsync 又回報有處理到東西，ExecuteAsync 會立刻重跑同一批，
        // 變成無退避的熱迴圈
        await SeedEntryAsync(SampleEnvelope("evt-mentioned"));
        await SeedEntryAsync(SampleEnvelope("evt-forgotten"));
        _sink.BatchResultsOverride = [new IngestBatchItemResult("evt-mentioned", null, false, null)];
        var forwarder = CreateForwarder();

        await forwarder.ProcessBatchAsync(CancellationToken.None);

        var remaining = Assert.Single(await GetRemainingEntriesAsync());
        Assert.Equal("evt-forgotten", remaining.WebhookEventId);
        Assert.Equal(1, remaining.Attempts);
        Assert.NotNull(remaining.NextAttemptAt);
        Assert.True(remaining.NextAttemptAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ProcessBatchAsync_MiddleEntryPermanentlyRejected_OthersInBatchStillProcessed()
    {
        // PermanentIngestException 不會中止整批（跟暫時性失敗不同，見上一個測試）——
        // 中間那筆判定死信，前後兩筆照常落地並從 outbox 移除
        await SeedEntryAsync(SampleEnvelope("evt-before"));
        await SeedEntryAsync(SampleEnvelope("evt-rejected"));
        await SeedEntryAsync(SampleEnvelope("evt-after"));
        _sink.ThrowForWebhookEventId["evt-rejected"] = new PermanentIngestException("malformed payload");
        var forwarder = CreateForwarder();

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny);
        Assert.Equal(["evt-before", "evt-after"], _sink.Submitted.Select(e => e.WebhookEventId));
        var remaining = Assert.Single(await GetRemainingEntriesAsync());
        Assert.Equal("evt-rejected", remaining.WebhookEventId);
        Assert.NotNull(remaining.DeadLetteredAt);
        Assert.Contains("malformed payload", remaining.LastError);
    }

    [Fact]
    public async Task ProcessBatchAsync_RespectsBatchSize()
    {
        for (var i = 0; i < 5; i++)
        {
            await SeedEntryAsync(SampleEnvelope($"evt-{i}"));
        }
        var forwarder = CreateForwarder(new OutboxOptions { BatchSize = 2, BaseRetryDelaySeconds = 5, MaxRetryDelaySeconds = 300 });

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny);
        Assert.Equal(2, _sink.Submitted.Count);
        Assert.Equal(3, (await GetRemainingEntriesAsync()).Count);
    }

    [Fact]
    public async Task ProcessBatchAsync_RetryDelay_IsCappedAtMax()
    {
        // 第 100 次嘗試：BaseRetryDelaySeconds(5) × 2^99 遠超過 MaxRetryDelaySeconds(300)，應該封頂。
        // 暫時性失敗永遠重試（見 OutboxOptions 說明），這裡要測的純粹是退避時間的封頂算法
        await SeedEntryAsync(SampleEnvelope("evt-1"), attempts: 99);
        _sink.ThrowOnNextSubmit = new InvalidOperationException("still down");
        var forwarder = CreateForwarder(new OutboxOptions
        {
            BatchSize = 50, BaseRetryDelaySeconds = 5, MaxRetryDelaySeconds = 300
        });

        var before = DateTimeOffset.UtcNow;
        await forwarder.ProcessBatchAsync(CancellationToken.None);

        var remaining = Assert.Single(await GetRemainingEntriesAsync());
        var delay = remaining.NextAttemptAt!.Value - before;
        Assert.True(delay.TotalSeconds <= 300 + 2, $"延遲應該被封頂在約 300 秒，實際 {delay.TotalSeconds}");
    }

    [Fact]
    public async Task ProcessBatchAsync_RetryDelay_GrowsExponentially()
    {
        // 第 3 次嘗試：BaseRetryDelaySeconds(5) × 2^(3-1) = 20 秒，遠低於封頂值，驗證真的是指數成長
        // 而不是線性成長（線性算法會給 15 秒，指數給 20 秒）
        await SeedEntryAsync(SampleEnvelope("evt-1"), attempts: 2);
        _sink.ThrowOnNextSubmit = new InvalidOperationException("still down");
        var forwarder = CreateForwarder(new OutboxOptions
        {
            BatchSize = 50, BaseRetryDelaySeconds = 5, MaxRetryDelaySeconds = 300
        });

        var before = DateTimeOffset.UtcNow;
        await forwarder.ProcessBatchAsync(CancellationToken.None);

        var remaining = Assert.Single(await GetRemainingEntriesAsync());
        var delay = remaining.NextAttemptAt!.Value - before;
        Assert.InRange(delay.TotalSeconds, 18, 22);
    }

    // ==== 死信：HTTP 帶進了 Stage 1 沒有的永久性失敗（例如 400＝payload 格式不合，
    // 重試一萬次也一樣），這組測試釘住「不再無限重試」與「不能刪除資料」兩個要求 ====

    [Fact]
    public async Task ProcessBatchAsync_SinkThrowsPermanentIngestException_DeadLettersImmediately_RegardlessOfAttemptCount()
    {
        // attempts=0（第一次遇到）就要死信，不等到 MaxAttempts——重試不會讓格式錯誤的 payload 變合法
        await SeedEntryAsync(SampleEnvelope("evt-permanent"));
        _sink.ThrowOnNextSubmit = new PermanentIngestException("malformed payload");
        var forwarder = CreateForwarder();

        var before = DateTimeOffset.UtcNow;
        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny);
        Assert.Empty(_sink.Submitted);
        // 仍在 outbox 裡（不刪除資料），但已標記死信——訊息還在，只是不再自動重試
        var remaining = Assert.Single(await GetRemainingEntriesAsync());
        Assert.NotNull(remaining.DeadLetteredAt);
        Assert.True(remaining.DeadLetteredAt >= before);
        Assert.Null(remaining.NextAttemptAt);
        Assert.Contains("malformed payload", remaining.LastError);
    }

    [Fact]
    public async Task ProcessBatchAsync_TransientFailure_AlwaysSchedulesRetry_NeverDeadLetters()
    {
        // 決策：暫時性失敗永遠重試，不再有 MaxAttempts 門檻——即使已經失敗了很多次
        // （模擬長時間停機後持續重試），也只會排下一次重試，不會被標記死信
        await SeedEntryAsync(SampleEnvelope("evt-persistent"), attempts: 500);
        _sink.ThrowOnNextSubmit = new InvalidOperationException("still down");
        var forwarder = CreateForwarder();

        await forwarder.ProcessBatchAsync(CancellationToken.None);

        var remaining = Assert.Single(await GetRemainingEntriesAsync());
        Assert.Equal(501, remaining.Attempts);
        Assert.Null(remaining.DeadLetteredAt);
        Assert.NotNull(remaining.NextAttemptAt);
    }

    [Fact]
    public async Task ProcessBatchAsync_DeadLetteredEntry_NeverPickedUpAgain()
    {
        var entry = await SeedEntryAsync(SampleEnvelope("evt-dead"), nextAttemptAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            var tracked = await dbContext.Entries.SingleAsync(e => e.Id == entry.Id);
            tracked.DeadLetteredAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await dbContext.SaveChangesAsync();
        }
        var forwarder = CreateForwarder();

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.False(processedAny);
        Assert.Empty(_sink.Submitted);
        Assert.Single(await GetRemainingEntriesAsync()); // 還在（沒被刪），但沒被送去 sink
    }

    // ==== 死信計數檢查：搬進 forwarder 迴圈每小時報一次，不再只在啟動時報一次 ====

    [Fact]
    public async Task LogDeadLetterCountAsync_NoDeadLetters_DoesNotThrow()
    {
        await SeedEntryAsync(SampleEnvelope("evt-1"));
        var forwarder = CreateForwarder();

        var ex = await Record.ExceptionAsync(() => forwarder.LogDeadLetterCountAsync(CancellationToken.None));

        Assert.Null(ex);
    }

    [Fact]
    public async Task LogDeadLetterCountAsync_HasDeadLetters_DoesNotThrow()
    {
        var entry = await SeedEntryAsync(SampleEnvelope("evt-dead"));
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            var tracked = await dbContext.Entries.SingleAsync(e => e.Id == entry.Id);
            tracked.DeadLetteredAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync();
        }
        var forwarder = CreateForwarder();

        var ex = await Record.ExceptionAsync(() => forwarder.LogDeadLetterCountAsync(CancellationToken.None));

        Assert.Null(ex);
    }

    // ==== 積壓年齡告警：P0 那類暫時性失敗永遠不會死信、死信計數看不出排空卡住，
    // 只能靠最舊未死信項目的年齡判斷，見 LogDeadLetterCountAsync 的說明 ====

    /// <summary>單向防火牆拓撲（只開通 core→edge）：Edge 這邊寫退避的同時，Core 可能正透過
    /// outbox/ack 把同一筆刪掉。那是正常現象（被 ack＝Core 已收到），不該讓整批 SaveChanges
    /// 失敗——同批其他項目的退避一起回滾的話，下一輪會立刻重跑，變成無退避的熱迴圈。</summary>
    [Fact]
    public async Task ProcessBatchAsync_EntryAckedByPullMidFlight_KeepsOtherEntriesBackoffAndLogsInformation()
    {
        var taken = await SeedEntryAsync(SampleEnvelope("evt-taken"));
        await SeedEntryAsync(SampleEnvelope("evt-kept"));

        // 送出當下 Core 的輪詢把 evt-taken 給 ack 掉了（另一個 DbContext 直接刪）
        _sink.BeforeSubmitBatch = () =>
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            db.Entries.Where(e => e.Id == taken.Id).ExecuteDelete();
        };
        _sink.ThrowOnNextSubmit = new HttpRequestException("core unreachable");

        var logger = new CapturingLogger();
        var before = DateTimeOffset.UtcNow;
        var forwarder = CreateForwarder(logger: logger);

        // 不得往外拋——舊行為會在這裡炸 DbUpdateConcurrencyException
        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny);
        Assert.Empty(logger.Errors);

        // 被取走的那筆真的不見了；沒被取走的那筆退避照常寫入
        var remaining = Assert.Single(await GetRemainingEntriesAsync());
        Assert.Equal("evt-kept", remaining.WebhookEventId);
        Assert.Equal(1, remaining.Attempts);
        Assert.NotNull(remaining.NextAttemptAt);
        Assert.True(remaining.NextAttemptAt > before, "退避沒推進的話下一輪會立刻重跑");

        Assert.Contains(logger.Infos, m => m.Contains("已被 Core 的輪詢取走"));
    }

    private sealed class CapturingLogger :
        ILogger<OutboxForwarderService>, ILogger<SideEntryForwarder>, ILogger<SideEntryBacklogMonitor>
    {
        public List<string> Errors { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<string> Infos { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
            if (logLevel == LogLevel.Information)
            {
                Infos.Add(formatter(state, exception));
            }
        }
    }

    private async Task AgeEntryAsync(long entryId, TimeSpan age)
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        var tracked = await dbContext.Entries.SingleAsync(e => e.Id == entryId);
        tracked.CreatedAt = DateTimeOffset.UtcNow - age;
        await dbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task LogDeadLetterCountAsync_OldestPendingBeyondThreshold_LogsError()
    {
        var entry = await SeedEntryAsync(SampleEnvelope("evt-stuck"));
        await AgeEntryAsync(entry.Id, TimeSpan.FromMinutes(45));
        var logger = new CapturingLogger();
        var forwarder = CreateForwarder(heartbeatOptions: new HeartbeatOptions { OutboxBacklogAlertMinutes = 30 }, logger: logger);

        await forwarder.LogDeadLetterCountAsync(CancellationToken.None);

        Assert.Single(logger.Errors, e => e.Contains("pending entry"));
    }

    [Fact]
    public async Task LogDeadLetterCountAsync_OldestPendingWithinThreshold_DoesNotLogError()
    {
        var entry = await SeedEntryAsync(SampleEnvelope("evt-fresh"));
        await AgeEntryAsync(entry.Id, TimeSpan.FromMinutes(5));
        var logger = new CapturingLogger();
        var forwarder = CreateForwarder(heartbeatOptions: new HeartbeatOptions { OutboxBacklogAlertMinutes = 30 }, logger: logger);

        await forwarder.LogDeadLetterCountAsync(CancellationToken.None);

        Assert.Empty(logger.Errors);
    }

    [Fact]
    public async Task LogDeadLetterCountAsync_OnlyDeadLetteredEntriesOld_DoesNotLogError()
    {
        // 死信不算積壓——已經不會再被排空，年齡再久也不代表排空卡住
        var entry = await SeedEntryAsync(SampleEnvelope("evt-dead-old"));
        await AgeEntryAsync(entry.Id, TimeSpan.FromMinutes(45));
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            var tracked = await dbContext.Entries.SingleAsync(e => e.Id == entry.Id);
            tracked.DeadLetteredAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync();
        }
        var logger = new CapturingLogger();
        var forwarder = CreateForwarder(heartbeatOptions: new HeartbeatOptions { OutboxBacklogAlertMinutes = 30 }, logger: logger);

        await forwarder.LogDeadLetterCountAsync(CancellationToken.None);

        Assert.Empty(logger.Errors);
    }

    [Fact]
    public async Task ProcessBatchAsync_BatchFailure_WithBaseUrl_LogsWarningWithTargetUrl()
    {
        await SeedEntryAsync(SampleEnvelope("evt-fail"));
        _sink.ThrowOnNextSubmit = new HttpRequestException("core unreachable");
        var logger = new CapturingLogger();
        var ingestOptions = OptionsFactory.Create(new IngestOptions { BaseUrl = "https://core-host.example" });
        var forwarder = CreateForwarder(ingestOptions: ingestOptions, logger: logger);

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny);
        Assert.NotEmpty(logger.Warnings);
        Assert.All(logger.Warnings, msg => Assert.Contains("https://core-host.example/", msg));
    }

    [Fact]
    public async Task ProcessBatchAsync_BatchFailure_WithoutBaseUrl_LogsWarningWithMissingBaseUrlMessage()
    {
        await SeedEntryAsync(SampleEnvelope("evt-fail"));
        _sink.ThrowOnNextSubmit = new HttpRequestException("core unreachable");
        var logger = new CapturingLogger();
        var ingestOptions = OptionsFactory.Create(new IngestOptions { BaseUrl = null });
        var forwarder = CreateForwarder(ingestOptions: ingestOptions, logger: logger);

        var processedAny = await forwarder.ProcessBatchAsync(CancellationToken.None);

        Assert.True(processedAny);
        Assert.NotEmpty(logger.Warnings);
        Assert.All(logger.Warnings, msg => Assert.Contains("未設定 Ingest:BaseUrl", msg));
    }

    // ==== 收回與編輯（SideEntries） ====

    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static SideEvent SampleSideEvent(string webhookEventId) => new(
        SideEvent.UnsendKind, webhookEventId, "G1", "m1", DateTimeOffset.FromUnixTimeMilliseconds(1700000000000), null);

    private async Task SeedSideEntryAsync(string webhookEventId, DateTimeOffset? createdAt = null, string? payload = null)
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        dbContext.SideEntries.Add(new SideEntry
        {
            WebhookEventId = webhookEventId,
            Kind = SideEvent.UnsendKind,
            PayloadJson = payload ?? System.Text.Json.JsonSerializer.Serialize(SampleSideEvent(webhookEventId)),
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow
        });
        await dbContext.SaveChangesAsync();
    }

    private async Task<List<SideEntry>> GetSideEntriesAsync()
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        return await dbContext.SideEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync();
    }

    private async Task CheckBacklogAsync(SideEntryBacklogMonitor monitor)
    {
        using var scope = _provider.CreateScope();
        await monitor.CheckAsync(scope.ServiceProvider.GetRequiredService<OutboxDbContext>(), CancellationToken.None);
    }

    [Fact]
    public async Task SideEntry_Applied_IsDeletedAndReturnsTrue()
    {
        await SeedSideEntryAsync("evt-side");

        Assert.True(await CreateSideForwarder().ProcessBatchAsync(CancellationToken.None));

        Assert.Equal(SampleSideEvent("evt-side"), Assert.Single(_sink.SubmittedSideEvents));
        Assert.Empty(await GetSideEntriesAsync());
    }

    [Fact]
    public async Task SideEntry_Rejected_IsDeadLetteredAndLogsError()
    {
        await SeedSideEntryAsync("evt-bad");
        _sink.SideEventResponder = _ => SideEventOutcome.Rejected;
        var logger = new CapturingLogger();

        Assert.True(await CreateSideForwarder(logger: logger).ProcessBatchAsync(CancellationToken.None));

        var entry = Assert.Single(await GetSideEntriesAsync());
        Assert.NotNull(entry.DeadLetteredAt);
        Assert.Equal(1, entry.Attempts);
        Assert.Single(logger.Errors);
    }

    [Fact]
    public async Task SideEntry_UnreadablePayload_IsDeadLetteredWithoutSubmitting()
    {
        await SeedSideEntryAsync("evt-garbled", payload: "{not json");
        var logger = new CapturingLogger();

        Assert.True(await CreateSideForwarder(logger: logger).ProcessBatchAsync(CancellationToken.None));

        Assert.NotNull(Assert.Single(await GetSideEntriesAsync()).DeadLetteredAt);
        Assert.Empty(_sink.SubmittedSideEvents);
        Assert.Single(logger.Errors);
    }

    [Fact]
    public async Task SideEntry_Unsupported_BacksOffContinuesAndReturnsFalse()
    {
        await SeedSideEntryAsync("evt-1");
        await SeedSideEntryAsync("evt-2");
        _sink.SideEventResponder = _ => SideEventOutcome.Unsupported;
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var forwarder = CreateSideForwarder(timeProvider: time, logger: logger);

        Assert.False(await forwarder.ProcessBatchAsync(CancellationToken.None));

        Assert.Equal(2, _sink.SubmittedSideEvents.Count);
        Assert.Empty(logger.Warnings);
        Assert.All(await GetSideEntriesAsync(), e =>
        {
            Assert.Equal(1, e.Attempts);
            Assert.Null(e.DeadLetteredAt);
            Assert.Contains("Core 版本較舊", e.LastError);
            Assert.Equal(time.Now.AddSeconds(5), e.NextAttemptAt!.Value, TimeSpan.FromMilliseconds(1));
        });
        // 退避期間不重送
        Assert.False(await forwarder.ProcessBatchAsync(CancellationToken.None));
        Assert.Equal(2, _sink.SubmittedSideEvents.Count);
    }

    [Fact]
    public async Task SideEntry_Throws_BacksOffEndsRoundAndDoesNotBlockLaterEntries()
    {
        await SeedSideEntryAsync("evt-poison");
        await SeedSideEntryAsync("evt-next");
        _sink.SideEventResponder = e => e.WebhookEventId == "evt-poison"
            ? throw new InvalidOperationException("boom")
            : SideEventOutcome.Applied;
        var time = new FakeTimeProvider();
        var forwarder = CreateSideForwarder(timeProvider: time);

        Assert.False(await forwarder.ProcessBatchAsync(CancellationToken.None));

        Assert.Single(_sink.SubmittedSideEvents);
        var entries = await GetSideEntriesAsync();
        Assert.Equal(1, entries[0].Attempts);
        Assert.Equal("boom", entries[0].LastError);
        Assert.NotNull(entries[0].NextAttemptAt);
        Assert.Equal(0, entries[1].Attempts);

        // 下一輪：永遠失敗的那筆在退避中，後面的照送
        Assert.True(await forwarder.ProcessBatchAsync(CancellationToken.None));
        Assert.Equal("evt-poison", Assert.Single(await GetSideEntriesAsync()).WebhookEventId);
    }

    [Fact]
    public async Task SideEntry_RespectsBatchSize()
    {
        await SeedSideEntryAsync("evt-1");
        await SeedSideEntryAsync("evt-2");

        await CreateSideForwarder(new OutboxOptions { BatchSize = 1 }).ProcessBatchAsync(CancellationToken.None);

        Assert.Equal("evt-2", Assert.Single(await GetSideEntriesAsync()).WebhookEventId);
    }

    [Fact]
    public async Task SideEntry_DeletedByAckMidFlight_DoesNotThrow()
    {
        await SeedSideEntryAsync("evt-taken");
        _sink.SideEventResponder = _ =>
        {
            using var scope = _provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<OutboxDbContext>().SideEntries.ExecuteDelete();
            return SideEventOutcome.Unsupported;
        };

        Assert.False(await CreateSideForwarder().ProcessBatchAsync(CancellationToken.None));

        Assert.Empty(await GetSideEntriesAsync());
    }

    [Fact]
    public async Task SideEntry_PushPaused_NotSentAndProbeIsNotConsumed()
    {
        var time = new FakeTimeProvider();
        var state = new EdgeChannelState(
            OptionsFactory.Create(new DeploymentOptions { Mode = DeploymentMode.Edge }),
            OptionsFactory.Create(new IngestOptions
            {
                Channel = IngestChannel.Auto, PullActivationSeconds = 1, ChannelProbeIntervalMinutes = 60
            }),
            time);
        state.MarkPushFailed();
        time.Now = time.Now.AddSeconds(2);
        state.MarkPushFailed();
        Assert.True(state.PushPaused);
        await SeedSideEntryAsync("evt-side");
        await SeedEntryAsync(SampleEnvelope("evt-regular"));

        // 探測週期已到：side 這邊仍不送，也不能把這次探測用掉
        time.Now = time.Now.AddMinutes(61);
        Assert.False(await CreateSideForwarder(channelState: state).ProcessBatchAsync(CancellationToken.None));
        Assert.Empty(_sink.SubmittedSideEvents);

        Assert.True(await CreateForwarder(channelState: state).ProcessBatchAsync(CancellationToken.None));
        Assert.Single(_sink.Submitted);
    }

    [Fact]
    public async Task SideEntry_PullChannelEdge_NotSent()
    {
        await SeedSideEntryAsync("evt-side");
        var state = new EdgeChannelState(
            OptionsFactory.Create(new DeploymentOptions { Mode = DeploymentMode.Edge }),
            OptionsFactory.Create(new IngestOptions { Channel = IngestChannel.Pull }),
            TimeProvider.System);

        Assert.False(await CreateSideForwarder(channelState: state).ProcessBatchAsync(CancellationToken.None));
        Assert.Empty(_sink.SubmittedSideEvents);
    }

    [Fact]
    public async Task SideEntry_UnsupportedForAnHour_WarnsOnceAndRegularMessagesStillFlow()
    {
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var monitor = new SideEntryBacklogMonitor(time, logger);
        var side = CreateSideForwarder(timeProvider: time, logger: logger);
        var regular = CreateForwarder();
        _sink.SideEventResponder = _ => SideEventOutcome.Unsupported;
        await SeedSideEntryAsync("evt-side", createdAt: time.Now);
        time.Now = time.Now.AddMinutes(2);

        for (var i = 0; i < 12; i++)
        {
            await SeedEntryAsync(SampleEnvelope($"evt-regular-{i}"));
            await regular.ProcessBatchAsync(CancellationToken.None);
            await side.ProcessBatchAsync(CancellationToken.None);
            await CheckBacklogAsync(monitor);
            time.Now = time.Now.AddMinutes(5);
        }

        Assert.Equal(12, _sink.Submitted.Count);
        Assert.Equal(12, _sink.SubmittedSideEvents.Count);
        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("1 筆", warning);
        Assert.Contains("2 分鐘", warning);

        await CheckBacklogAsync(monitor);
        Assert.Equal(2, logger.Warnings.Count);
        Assert.Contains("Core 版本較舊", logger.Warnings[1]);
    }

    [Fact]
    public async Task BacklogMonitor_UnderOneMinute_Silent()
    {
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var monitor = new SideEntryBacklogMonitor(time, logger);
        await SeedSideEntryAsync("evt-side", createdAt: time.Now);
        time.Now = time.Now.AddSeconds(59);

        await CheckBacklogAsync(monitor);
        await CreateSideForwarder().ProcessBatchAsync(CancellationToken.None);
        await CheckBacklogAsync(monitor);

        Assert.Empty(logger.Warnings);
        Assert.Empty(logger.Infos);
    }

    [Fact]
    public async Task BacklogMonitor_Drained_LogsInformationOnce_AndKeepsHourlyLimit()
    {
        var time = new FakeTimeProvider();
        var logger = new CapturingLogger();
        var monitor = new SideEntryBacklogMonitor(time, logger);
        await SeedSideEntryAsync("evt-1", createdAt: time.Now.AddMinutes(-5));
        await CheckBacklogAsync(monitor);
        await CreateSideForwarder().ProcessBatchAsync(CancellationToken.None);

        await CheckBacklogAsync(monitor);
        await CheckBacklogAsync(monitor);

        Assert.Contains("已全部送出", Assert.Single(logger.Infos));

        await SeedSideEntryAsync("evt-2", createdAt: time.Now.AddMinutes(-5));
        await CheckBacklogAsync(monitor);
        Assert.Single(logger.Warnings);
    }

    private async Task DeadLetterSideEntriesAsync()
    {
        using var scope = _provider.CreateScope();
        DateTimeOffset? now = DateTimeOffset.UtcNow;
        await scope.ServiceProvider.GetRequiredService<OutboxDbContext>().SideEntries
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.DeadLetteredAt, now));
    }

    [Fact]
    public async Task BacklogMonitor_OnlyDeadLetters_Silent()
    {
        var logger = new CapturingLogger();
        await SeedSideEntryAsync("evt-dead", createdAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        await DeadLetterSideEntriesAsync();

        await CheckBacklogAsync(new SideEntryBacklogMonitor(TimeProvider.System, logger));

        Assert.Empty(logger.Warnings);
        Assert.Empty(logger.Infos);
    }

    [Fact]
    public async Task BacklogMonitor_RemainingBecomeDeadLetters_LogsDrainedOnce()
    {
        var logger = new CapturingLogger();
        var monitor = new SideEntryBacklogMonitor(TimeProvider.System, logger);
        await SeedSideEntryAsync("evt-side", createdAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        await CheckBacklogAsync(monitor);
        // 從未送出過的積壓（拉取模式的 Edge）要提示可能的原因
        Assert.Contains("版本支援收回與編輯", Assert.Single(logger.Warnings));
        await DeadLetterSideEntriesAsync();

        await CheckBacklogAsync(monitor);
        await CheckBacklogAsync(monitor);

        Assert.Contains("已全部送出", Assert.Single(logger.Infos));
    }

    [Fact]
    public async Task LogDeadLetterCountAsync_DeadSideEntry_LogsSeparateWarning()
    {
        await SeedSideEntryAsync("evt-bad", payload: "{not json");
        await CreateSideForwarder().ProcessBatchAsync(CancellationToken.None);
        var logger = new CapturingLogger();

        await CreateForwarder(logger: logger).LogDeadLetterCountAsync(CancellationToken.None);

        Assert.Contains("unsend/edit", Assert.Single(logger.Warnings));
    }

    /// <summary>真的跑背景迴圈，直到條件成立或逾時。停止後才讓呼叫端查資料庫（共用同一條連線）。</summary>
    private async Task RunLoopUntilAsync(Func<bool> done, OutboxForwarderService? forwarder = null)
    {
        forwarder ??= CreateForwarder(signal: new OutboxSignal());
        await forwarder.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && !done(); i++)
        {
            await Task.Delay(50);
        }
        await Task.Delay(100);
        await forwarder.StopAsync(CancellationToken.None);
    }

    private async Task DropTableAsync(string table)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"DROP TABLE {table}";
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Loop_PushPaused_StillChecksSideBacklog()
    {
        var time = new FakeTimeProvider();
        var state = new EdgeChannelState(
            OptionsFactory.Create(new DeploymentOptions { Mode = DeploymentMode.Edge }),
            OptionsFactory.Create(new IngestOptions { Channel = IngestChannel.Auto, PullActivationSeconds = 1 }),
            time);
        state.MarkPushFailed();
        time.Now = time.Now.AddSeconds(2);
        state.MarkPushFailed();
        Assert.True(state.PushPaused);
        await SeedSideEntryAsync("evt-side", createdAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        var logger = new CapturingLogger();

        await RunLoopUntilAsync(
            () => logger.Warnings.Count > 0,
            CreateForwarder(channelState: state, signal: new OutboxSignal(), monitorLogger: logger));

        Assert.Contains("尚未送出", Assert.Single(logger.Warnings));
        Assert.Empty(_sink.SubmittedSideEvents);
    }

    [Fact]
    public async Task Loop_MoreThanOneBatchAndNoSideEntries_ContinuesWithoutWaiting()
    {
        for (var i = 0; i < 3; i++)
        {
            await SeedEntryAsync(SampleEnvelope($"evt-{i}"));
        }

        // 沒有人按門鈴、輪詢間隔遠長於等待上限：只有「有處理到就立刻再跑」能送完
        await RunLoopUntilAsync(
            () => _sink.Submitted.Count >= 3,
            CreateForwarder(new OutboxOptions { BatchSize = 1, PollIntervalSeconds = 60 }, signal: new OutboxSignal()));

        Assert.Equal(3, _sink.Submitted.Count);
    }

    [Fact]
    public async Task Loop_NoRegularMessages_StillSendsSideEntries()
    {
        await SeedSideEntryAsync("evt-side");

        await RunLoopUntilAsync(() => _sink.SubmittedSideEvents.Count > 0);

        Assert.Single(_sink.SubmittedSideEvents);
        Assert.Empty(await GetSideEntriesAsync());
    }

    [Fact]
    public async Task Loop_RegularPartThrows_SideEntriesStillSent()
    {
        await SeedSideEntryAsync("evt-side");
        await DropTableAsync("Entries");

        await RunLoopUntilAsync(() => _sink.SubmittedSideEvents.Count > 0);

        Assert.Single(_sink.SubmittedSideEvents);
    }

    [Fact]
    public async Task Loop_SidePartThrows_RegularMessagesStillSent()
    {
        await SeedEntryAsync(SampleEnvelope("evt-regular"));
        await DropTableAsync("SideEntries");

        await RunLoopUntilAsync(() => _sink.Submitted.Count > 0);

        Assert.Single(_sink.Submitted);
    }
}
