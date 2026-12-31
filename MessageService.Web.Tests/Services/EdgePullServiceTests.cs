using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageService.Controllers;
using MessageService.Data;
using MessageService.Outbox;
using MessageService.Options;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MessageService.Tests.Services;

public class EdgePullServiceTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>只記錄有沒有寫過 log 與寫了什麼等級，用來驗證「正常輪詢不留 log」。</summary>
    private sealed class RecordingLogger : ILogger<EdgePullService>
    {
        public List<(LogLevel Level, string Message)> Records { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Records.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://edge.example/") };
    }

    private sealed record Harness(
        EdgePullService Service,
        FakeTimeProvider Time,
        PushHeartbeatTracker Tracker,
        FakeHeartbeatStore HeartbeatStore,
        FakeIngestSink Sink,
        FakeContentDownloadQueue DownloadQueue,
        FakeContentWorkSource WorkSource,
        FakeProfileStore ProfileStore,
        List<HttpRequestMessage> Requests,
        List<string> RequestBodies,
        RecordingLogger Logger);

    private static readonly IngestEnvelope SampleEnvelope = new(
        WebhookEventId: "evt-1",
        LineMessageId: "msg-1",
        GroupId: "G1",
        UserId: "U1",
        MessageType: "text",
        Text: "hello",
        StickerId: null,
        PackageId: null,
        EventTimestamp: DateTimeOffset.UnixEpoch,
        ReceivedAt: DateTimeOffset.UnixEpoch,
        HasContent: false,
        ContentFileName: null);

    private static Harness CreateHarness(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        IngestOptions? options = null,
        FakeIngestSink? sink = null,
        FakeContentWorkSource? workSource = null,
        FakeProfileStore? profileStore = null,
        Func<IIngestSink>? sinkFactory = null)
    {
        var requests = new List<HttpRequestMessage>();
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(request =>
        {
            requests.Add(request);
            bodies.Add(request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "");
            return responder(request);
        });

        var time = new FakeTimeProvider();
        var tracker = new PushHeartbeatTracker(time);
        var heartbeatStore = new FakeHeartbeatStore();
        var actualSink = sink ?? new FakeIngestSink();
        var downloadQueue = new FakeContentDownloadQueue();
        var actualWorkSource = workSource ?? new FakeContentWorkSource();
        var actualProfileStore = profileStore ?? new FakeProfileStore();

        var services = new ServiceCollection();
        services.AddSingleton(ProcessOwnerId.Instance);
        services.AddSingleton(OptionsFactory.Create(new ProfileCacheOptions()));
        services.AddScoped<IContentWorkSource>(_ => actualWorkSource);
        services.AddScoped<IProfileStore>(_ => actualProfileStore);
        services.AddScoped<IHeartbeatStore>(_ => heartbeatStore);
        services.AddScoped<IIngestSink>(_ => sinkFactory?.Invoke() ?? actualSink);
        services.AddScoped<IContentDownloadQueue>(_ => downloadQueue);
        services.AddScoped<IProfileRefreshQueue>(_ => new FakeProfileRefreshQueue());
        var provider = services.BuildServiceProvider();

        var logger = new RecordingLogger();
        var service = new EdgePullService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StubHttpClientFactory(handler),
            tracker,
            time,
            OptionsFactory.Create(options ?? new IngestOptions
            {
                EdgeBaseUrl = "https://edge.example/",
                ApiKey = "k",
            }),
            OptionsFactory.Create(new ContentDownloadOptions()),
            logger);

        return new Harness(
            service, time, tracker, heartbeatStore, actualSink, downloadQueue, actualWorkSource, actualProfileStore,
            requests, bodies, logger);
    }

    private static HttpResponseMessage PollResponse(
        string role = "Edge", string machineName = "EDGE01",
        long? outboxPending = 0, double? oldestAge = null,
        IReadOnlyList<EdgeOutboxItem>? messages = null,
        IReadOnlyList<long>? readyContentIds = null,
        IReadOnlyList<long>? failedContentIds = null,
        IReadOnlyList<long>? acceptedContentWork = null,
        IReadOnlyList<EdgeProfileResult>? profileResults = null,
        bool? proxyReachable = null,
        DateTimeOffset? proxyProcessStartedAt = null) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new EdgePollResponse(
                role, machineName, outboxPending, oldestAge, messages ?? [],
                acceptedContentWork ?? [], readyContentIds ?? [], failedContentIds ?? [],
                profileResults ?? [], proxyReachable, proxyProcessStartedAt)),
        };

    // === 啟停判斷 ===

    [Fact]
    public void ShouldPull_NeverReceivedPushHeartbeat_ReturnsTrue()
    {
        var harness = CreateHarness(_ => PollResponse());

        // 從未收過推送心跳＝edge→core 從一開始就不通，不必等門檻
        Assert.True(harness.Service.ShouldPull());
    }

    [Fact]
    public void ShouldPull_PushHeartbeatWithinThreshold_ReturnsFalse()
    {
        var harness = CreateHarness(_ => PollResponse());
        harness.Tracker.MarkReceived();
        harness.Time.Now = harness.Time.Now.AddSeconds(179);

        Assert.False(harness.Service.ShouldPull());
    }

    [Fact]
    public void ShouldPull_PushHeartbeatOlderThanThreshold_ReturnsTrue()
    {
        var harness = CreateHarness(_ => PollResponse());
        harness.Tracker.MarkReceived();
        harness.Time.Now = harness.Time.Now.AddSeconds(181);

        Assert.True(harness.Service.ShouldPull());
    }

    [Fact]
    public async Task PollOnceAsync_PushHeartbeatAlive_DoesNotSendRequest()
    {
        var harness = CreateHarness(_ => PollResponse());
        harness.Tracker.MarkReceived();

        var polled = await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.False(polled);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task PollOnceAsync_PulledHeartbeatDoesNotStopSubsequentPolling()
    {
        // 自我震盪防護：輪詢拉回來的心跳寫進 HostHeartbeats，但不得刷新 PushHeartbeatTracker，
        // 否則第二輪會誤判推送已恢復而停止輪詢
        var harness = CreateHarness(_ => PollResponse());

        Assert.True(await harness.Service.PollOnceAsync(CancellationToken.None));
        Assert.True(await harness.Service.PollOnceAsync(CancellationToken.None));

        Assert.Null(harness.Tracker.LastReceivedAt);
        Assert.Equal(2, harness.Requests.Count);
    }

    // === 心跳落地 ===

    [Fact]
    public async Task PollOnceAsync_WritesHeartbeatWithNullFingerprint()
    {
        var harness = CreateHarness(_ => PollResponse(outboxPending: 7, oldestAge: 12.5));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        var record = Assert.Single(harness.HeartbeatStore.Upserted);
        Assert.Equal("Edge", record.Role);
        Assert.Equal("EDGE01", record.MachineName);
        Assert.Equal(7, record.Report.OutboxPending);
        Assert.Equal(12.5, record.Report.OutboxOldestAgeSeconds);
        Assert.Null(record.EncryptionKeyFingerprint);
    }

    [Fact]
    public async Task PollOnceAsync_WithProxyFields_UpsertsHeartbeatWithProxyFields()
    {
        var startedAt = new DateTimeOffset(2026, 9, 4, 8, 30, 0, TimeSpan.Zero);
        var harness = CreateHarness(_ => PollResponse(
            outboxPending: 7,
            oldestAge: 12.5,
            proxyReachable: true,
            proxyProcessStartedAt: startedAt));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        var record = Assert.Single(harness.HeartbeatStore.Upserted);
        Assert.True(record.Report.ProxyReachable);
        Assert.Equal(startedAt, record.Report.ProxyProcessStartedAt);
    }

    [Fact]
    public async Task PollOnceAsync_WithoutProxyFields_UpsertsHeartbeatWithNullProxyFields()
    {
        var harness = CreateHarness(_ => PollResponse(outboxPending: 7, oldestAge: 12.5));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        var record = Assert.Single(harness.HeartbeatStore.Upserted);
        Assert.Null(record.Report.ProxyReachable);
        Assert.Null(record.Report.ProxyProcessStartedAt);
    }

    [Fact]
    public void EdgePollResponse_DeserializeWithoutProxyFields_SetsProxyFieldsToNull()
    {
        const string legacyJson = """
            {
                "role": "Edge",
                "machineName": "EDGE01",
                "outboxPending": 1,
                "outboxOldestAgeSeconds": 2.5,
                "messages": [],
                "acceptedContentWork": [],
                "readyContentIds": [],
                "failedContentIds": [],
                "profileResults": []
            }
            """;

        var response = JsonSerializer.Deserialize<EdgePollResponse>(
            legacyJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(response);
        Assert.Equal("Edge", response.Role);
        Assert.Equal("EDGE01", response.MachineName);
        Assert.Null(response.ProxyReachable);
        Assert.Null(response.ProxyProcessStartedAt);
    }

    [Theory]
    [InlineData("99")]
    [InlineData("Bogus")]
    [InlineData("")]
    public async Task PollOnceAsync_InvalidRole_SkipsHeartbeatWithoutThrowing(string role)
    {
        var harness = CreateHarness(_ => PollResponse(role: role));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Empty(harness.HeartbeatStore.Upserted);
    }

    [Fact]
    public async Task PollOnceAsync_MachineNameTooLong_SkipsHeartbeat()
    {
        var harness = CreateHarness(_ => PollResponse(machineName: new string('x', 129)));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Empty(harness.HeartbeatStore.Upserted);
    }

    // === 訊息落地與 ack ===

    [Fact]
    public async Task PollOnceAsync_LandsMessagesAndAcksThem()
    {
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Equal("evt-1", Assert.Single(harness.Sink.Submitted).WebhookEventId);

        var ackBody = harness.RequestBodies[^1];
        Assert.Contains("evt-1", ackBody);
        Assert.EndsWith("/api/edge/outbox/ack", harness.Requests[^1].RequestUri!.AbsolutePath);
    }

    /// <summary>Edge 可能在冷卻窗口內把派工靜默丟棄（通道還沒切到拉取模式時 staleness 查詢會失敗）。
    /// 派出即清空的話那筆就永遠丟了，要等該群組下一則新訊息——實測「名稱／頭貼一直出不來」就是這個。</summary>
    [Fact]
    public async Task PollOnceAsync_ProfileStillStale_RedispatchesAfterInterval()
    {
        var profileStore = new FakeProfileStore { StalenessToReturn = new ProfileStaleness(true, true) };
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var landed = false;
        var harness = CreateHarness(
            request => request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: landed ? [] : [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent),
            profileStore: profileStore);

        // 第一輪：訊息落地，把 (G1, U1) 記進待辦
        await harness.Service.PollOnceAsync(CancellationToken.None);
        landed = true;

        // 第二輪：派出，查一次 staleness
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, profileStore.GetStalenessCalls.Count);
        Assert.Contains("G1", harness.RequestBodies[^1]);

        // 間隔未到：不重派、也不重查（每秒查一次會壓垮每秒一次的輪詢節奏）
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, profileStore.GetStalenessCalls.Count);

        // 間隔到了：仍然過期就再派一次
        harness.Time.Now = harness.Time.Now.AddSeconds(31);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, profileStore.GetStalenessCalls.Count);
    }

    [Fact]
    public async Task PollOnceAsync_ProfileNoLongerStale_StopsRedispatching()
    {
        var profileStore = new FakeProfileStore { StalenessToReturn = new ProfileStaleness(true, true) };
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var landed = false;
        var harness = CreateHarness(
            request => request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: landed ? [] : [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent),
            profileStore: profileStore);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        landed = true;
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, profileStore.GetStalenessCalls.Count);

        // Edge 回報的結果落地後就不再過期——這筆到此為止，待辦要清掉
        profileStore.StalenessToReturn = new ProfileStaleness(false, false);
        harness.Time.Now = harness.Time.Now.AddSeconds(31);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, profileStore.GetStalenessCalls.Count);

        // 已移除：之後不論過多久都不再查、不再派
        harness.Time.Now = harness.Time.Now.AddSeconds(120);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, profileStore.GetStalenessCalls.Count);
    }

    [Fact]
    public async Task PollOnceAsync_PollRequestFails_KeepsProfileWorkPending()
    {
        var profileStore = new FakeProfileStore { StalenessToReturn = new ProfileStaleness(true, true) };
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var landed = false;
        var failPoll = false;
        var harness = CreateHarness(
            request =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/poll"))
                {
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                return failPoll
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : PollResponse(messages: landed ? [] : [item]);
            },
            profileStore: profileStore);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        landed = true;

        // 這一輪派工組好了但請求失敗——待辦不能因此消失
        failPoll = true;
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, profileStore.GetStalenessCalls.Count);

        failPoll = false;
        harness.Time.Now = harness.Time.Now.AddSeconds(31);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, profileStore.GetStalenessCalls.Count);
        Assert.Contains("G1", harness.RequestBodies[^1]);
    }

    /// <summary>bot 被踢出群組（LINE 404）這類永久失敗不會有結果落地、staleness 永遠過期——
    /// 沒有上限會每個重派間隔查一次資料庫直到 Core 重啟。放棄後該群組的下一則訊息會重新排入。</summary>
    [Fact]
    public async Task PollOnceAsync_ProfileNeverSettles_GivesUpAfterMaxDispatches_AndReentersOnNewMessage()
    {
        var profileStore = new FakeProfileStore { StalenessToReturn = new ProfileStaleness(true, true) };
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var landed = false;
        var harness = CreateHarness(
            request => request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: landed ? [] : [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent),
            profileStore: profileStore);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        landed = true;

        for (var i = 0; i < 40; i++)
        {
            await harness.Service.PollOnceAsync(CancellationToken.None);
            harness.Time.Now = harness.Time.Now.AddSeconds(31);
        }
        Assert.Equal(40, profileStore.GetStalenessCalls.Count);

        // 第 41 輪起不再查、不再派
        await harness.Service.PollOnceAsync(CancellationToken.None);
        harness.Time.Now = harness.Time.Now.AddSeconds(31);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(40, profileStore.GetStalenessCalls.Count);

        // 同群組再來一則訊息 → 重新進待辦、立刻可派
        landed = false;
        await harness.Service.PollOnceAsync(CancellationToken.None);
        landed = true;
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(41, profileStore.GetStalenessCalls.Count);
    }

    [Fact]
    public async Task PollOnceAsync_SameGroupSendsMoreMessages_DoesNotPushBackRedispatchClock()
    {
        // 同一個群組連發訊息時，若每次落地都重設時戳，重派會被一直往後推——熱門群組反而最慢補上
        var profileStore = new FakeProfileStore { StalenessToReturn = new ProfileStaleness(true, true) };
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var harness = CreateHarness(
            request => request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent),
            profileStore: profileStore);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, profileStore.GetStalenessCalls.Count);

        // 期間持續有新訊息落地
        harness.Time.Now = harness.Time.Now.AddSeconds(31);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Equal(2, profileStore.GetStalenessCalls.Count);
    }

    [Fact]
    public async Task PollOnceAsync_NoMessages_DoesNotSendAck()
    {
        var harness = CreateHarness(_ => PollResponse());

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Single(harness.Requests);
        Assert.EndsWith("/api/edge/poll", harness.Requests[0].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task PollOnceAsync_UnreadablePayload_SkippedAndNotAcked()
    {
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: [new EdgeOutboxItem("evt-bad", "{ not json")])
                : new HttpResponseMessage(HttpStatusCode.NoContent));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Sink.Submitted);
        // 只有 poll，沒有 ack——壞掉的 payload 留在 Edge 讓人工處理
        Assert.Single(harness.Requests);
    }

    [Fact]
    public async Task PollOnceAsync_PermanentlyRejected_IsStillAcked()
    {
        var sink = new FakeIngestSink();
        sink.ThrowForWebhookEventId["evt-1"] = new PermanentIngestException("payload 不合法");
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent), sink: sink);

        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 永久拒絕的留在 Edge 只會無限重送，一樣要 ack
        Assert.Contains("evt-1", harness.RequestBodies[^1]);
        // 但不套用副作用（不入列下載）
        Assert.Empty(harness.DownloadQueue.Enqueued);
    }

    [Fact]
    public async Task PollOnceAsync_RepeatedDelivery_AcksBothTimes()
    {
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent));

        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 落地端靠 WebhookEventId 唯一索引去重，重複投遞安全，兩次都要 ack
        Assert.Equal(2, harness.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/outbox/ack")));
    }

    // === 失敗退避與日誌紀律 ===

    [Fact]
    public async Task PollOnceAsync_Failure_BacksOffExponentiallyUpToCap()
    {
        var harness = CreateHarness(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        Assert.Equal(TimeSpan.FromSeconds(1), harness.Service.CurrentDelay());

        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(1), harness.Service.CurrentDelay());

        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(2), harness.Service.CurrentDelay());

        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(4), harness.Service.CurrentDelay());

        for (var i = 0; i < 10; i++)
        {
            await harness.Service.PollOnceAsync(CancellationToken.None);
        }

        Assert.Equal(TimeSpan.FromSeconds(60), harness.Service.CurrentDelay());
    }

    [Fact]
    public async Task PollOnceAsync_RecoversAfterFailure_ReturnsToNormalInterval()
    {
        var fail = true;
        var harness = CreateHarness(_ => fail
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : PollResponse());

        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.True(harness.Service.CurrentDelay() > TimeSpan.FromSeconds(1));

        fail = false;
        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(1), harness.Service.CurrentDelay());
    }

    [Fact]
    public async Task PollOnceAsync_ContinuousFailures_DoNotLogEveryTime()
    {
        var harness = CreateHarness(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        for (var i = 0; i < 20; i++)
        {
            await harness.Service.PollOnceAsync(CancellationToken.None);
        }

        // 1 秒一次的失敗如果每次都記，一天會多出 8 萬行——只允許「開始輪詢」與「進入退避」兩則
        Assert.Equal(1, harness.Logger.Records.Count(r => r.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task PollOnceAsync_ContinuousFailures_LogsSummaryEveryTenMinutes()
    {
        var harness = CreateHarness(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await harness.Service.PollOnceAsync(CancellationToken.None);
        harness.Time.Now = harness.Time.Now.AddMinutes(11);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Equal(2, harness.Logger.Records.Count(r => r.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task PollOnceAsync_SuccessfulPolls_ProduceNoLogsBeyondStartTransition()
    {
        var harness = CreateHarness(_ => PollResponse());

        for (var i = 0; i < 5; i++)
        {
            await harness.Service.PollOnceAsync(CancellationToken.None);
        }

        // 只有第一次的「開始輪詢」狀態轉換，之後每次成功都不得留下 log
        Assert.Single(harness.Logger.Records);
        Assert.Equal(LogLevel.Information, harness.Logger.Records[0].Level);
    }

    [Fact]
    public async Task PollOnceAsync_PushResumes_LogsStopTransitionOnce()
    {
        var harness = CreateHarness(_ => PollResponse());

        await harness.Service.PollOnceAsync(CancellationToken.None);
        harness.Tracker.MarkReceived();
        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 開始輪詢 1 則 + 停止輪詢 1 則，第三次不再重複記
        Assert.Equal(2, harness.Logger.Records.Count);
    }

    // === 媒體 blob 取回（作業C） ===

    private static HttpResponseMessage ContentResponse(byte[] bytes, string contentType = "image/png")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes),
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        response.Content.Headers.ContentLength = bytes.LongLength;
        return response;
    }

    [Fact]
    public async Task PollOnceAsync_DispatchesPendingContentWork()
    {
        var workSource = new FakeContentWorkSource { PendingIds = [7L] };
        workSource.Items[7L] = new ContentWorkItem(7L, "msg-7", "image");
        var harness = CreateHarness(_ => PollResponse(), workSource: workSource);

        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 派工隨 poll request 一起送出，Core 端的認領／租約仍由既有 work source 負責
        Assert.Contains("\"contentId\":7", harness.RequestBodies[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(true, workSource.ReclaimDownloadingCalls);
    }

    [Fact]
    public async Task PollOnceAsync_ReadyContent_IsFetchedLandedAndAcked()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5 };
        var workSource = new FakeContentWorkSource();
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath switch
            {
                var p when p.EndsWith("/poll") => PollResponse(readyContentIds: [9L]),
                var p when p.EndsWith("/content/9") => ContentResponse(payload),
                _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            }, workSource: workSource);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        // poll 只把 Id 排進取回佇列，實際取回在獨立迴圈——大檔不能卡住每秒一次的心跳與訊息
        Assert.Empty(workSource.Completed);
        Assert.True(await harness.Service.ProcessContentQueueOnceAsync(CancellationToken.None));

        var completed = Assert.Single(workSource.Completed);
        Assert.Equal(9L, completed.ContentId);
        Assert.Equal(payload, completed.Content);
        Assert.Equal("image/png", completed.ContentType);

        // 完整落地之後才 ack，Edge 這時才釋放暫存
        Assert.EndsWith("/api/edge/content/9/ack", harness.Requests[^1].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task PollOnceAsync_TruncatedContent_IsNotLandedAndNotAcked()
    {
        var workSource = new FakeContentWorkSource();
        var harness = CreateHarness(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/poll"))
            {
                return PollResponse(readyContentIds: [9L]);
            }

            // 宣告 100 位元組卻只給 5 個：模擬傳輸被截斷
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[5]),
            };
            response.Content.Headers.ContentLength = 100;
            return response;
        }, workSource: workSource);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.ProcessContentQueueOnceAsync(CancellationToken.None);

        Assert.Empty(workSource.Completed);
        Assert.DoesNotContain(harness.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/ack"));
    }

    [Fact]
    public async Task PollOnceAsync_ContentFetchFails_RetriesOnNextRound()
    {
        var fail = true;
        var workSource = new FakeContentWorkSource();
        var harness = CreateHarness(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/poll"))
            {
                return PollResponse(readyContentIds: [9L]);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/content/9"))
            {
                return fail
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    : ContentResponse([1, 2, 3]);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }, workSource: workSource);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.ProcessContentQueueOnceAsync(CancellationToken.None);
        Assert.Empty(workSource.Completed);

        // 取回失敗不 ack，Edge 保留暫存，下一輪 poll 會再把它列進 ReadyContentIds 重取
        fail = false;
        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.ProcessContentQueueOnceAsync(CancellationToken.None);
        Assert.Single(workSource.Completed);
    }

    [Theory]
    [InlineData("/content/9")]
    [InlineData("/content/9/ack")]
    public async Task ProcessContentQueueOnceAsync_HttpClientTimeout_DoesNotEscape(string timedOutPath)
    {
        // HttpClient 逾時丟的 TaskCanceledException 是 OperationCanceledException 的子類別。穿出這裡的話
        // 取回迴圈就此結束，之後的媒體都不再取回，而且沒有任何記錄
        var timeout = true;
        var workSource = new FakeContentWorkSource();
        var harness = CreateHarness(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (timeout && path.EndsWith(timedOutPath))
            {
                throw new TaskCanceledException("timeout", new TimeoutException());
            }
            return path.EndsWith("/poll") ? PollResponse(readyContentIds: [9L])
                : path.EndsWith("/content/9") ? ContentResponse([1, 2, 3])
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        }, workSource: workSource);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.True(await harness.Service.ProcessContentQueueOnceAsync(CancellationToken.None));

        timeout = false;
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.True(await harness.Service.ProcessContentQueueOnceAsync(CancellationToken.None));
        Assert.EndsWith("/content/9/ack", harness.Requests[^1].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task PollOnceAsync_HttpClientTimeout_RestoresDispatchForNextRound()
    {
        var timeout = true;
        var workSource = new FakeContentWorkSource { PendingIds = [7L] };
        workSource.Items[7L] = new ContentWorkItem(7L, "msg-7", "image");
        var harness = CreateHarness(
            _ => timeout ? throw new TaskCanceledException("timeout", new TimeoutException()) : PollResponse(),
            workSource: workSource);

        Assert.True(await harness.Service.PollOnceAsync(CancellationToken.None));

        // 第一輪逾時沒送到：第二輪不必等全表重掃就要再派一次
        timeout = false;
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Contains("\"contentId\":7", harness.RequestBodies[^1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PollOnceAsync_ContentStillInFlight_IsNotQueuedAgain()
    {
        var workSource = new FakeContentWorkSource();
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(readyContentIds: [9L])
                : new HttpResponseMessage(HttpStatusCode.NoContent), workSource: workSource);

        // 大檔傳到一半時，接下來每一輪 poll 都還會把它列在 ReadyContentIds 裡——
        // 不能因此重複排隊，否則同一份內容會被傳好幾次
        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.True(await harness.Service.ProcessContentQueueOnceAsync(CancellationToken.None));
        Assert.False(await harness.Service.ProcessContentQueueOnceAsync(CancellationToken.None));
        Assert.Equal(1, harness.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/content/9")));
    }

    [Fact]
    public async Task PollOnceAsync_ContentInFlight_IsNotDispatchedAgain()
    {
        var workSource = new FakeContentWorkSource { PendingIds = [9L] };
        workSource.Items[9L] = new ContentWorkItem(9L, "msg-9", "image");
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(readyContentIds: [9L])
                : new HttpResponseMessage(HttpStatusCode.NoContent), workSource: workSource);

        // 第一輪把 9 排進取回佇列（尚未處理），第二輪不該再把它當成待下載派出去——
        // 內容 Edge 已經下載好了，正在傳回來的路上
        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        var pollBodies = harness.RequestBodies
            .Where(b => b.Contains("contentWork", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.DoesNotContain("\"contentId\":9", pollBodies[^1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PollOnceAsync_FailedContentIds_GoThroughExistingRetryStateMachine()
    {
        var workSource = new FakeContentWorkSource();
        var harness = CreateHarness(_ => PollResponse(failedContentIds: [5L]), workSource: workSource);

        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 不疊第二套死信：交回既有的 MaxRetries／Failed 狀態機
        Assert.Equal(5L, Assert.Single(workSource.Failed).ContentId);
    }


    // === 名稱／頭貼反向化（作業D） ===

    [Fact]
    public async Task PollOnceAsync_DispatchesStaleProfilesOnlyAfterLandingMessages()
    {
        var profileStore = new FakeProfileStore { StalenessToReturn = new ProfileStaleness(true, true) };
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent),
            profileStore: profileStore);

        // 第一輪落地訊息，累積刷新對象；第二輪才把過期的派出去
        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        var secondPoll = harness.RequestBodies.Where(b => b.Contains("profileWork", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Contains(secondPoll, b => b.Contains("G1") && b.Contains("U1"));
    }

    [Fact]
    public async Task PollOnceAsync_FreshProfiles_AreNotDispatched()
    {
        var profileStore = new FakeProfileStore { StalenessToReturn = new ProfileStaleness(false, false) };
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var harness = CreateHarness(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent),
            profileStore: profileStore);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        // TTL 內的不派出去，Edge 就不會白打 LINE API
        var polls = harness.RequestBodies.Where(b => b.Contains("profileWork", StringComparison.OrdinalIgnoreCase));
        Assert.All(polls, b => Assert.Contains("\"profileWork\":[]", b.Replace(" ", "")));
    }

    [Fact]
    public async Task PollOnceAsync_ProfileResults_AreLandedThroughProfileStore()
    {
        var profileStore = new FakeProfileStore();
        var results = new List<EdgeProfileResult>
        {
            new("G1", null, new GroupSummary("G1", "研發群組", "https://g/pic", [1, 2], "image/png"), null),
            new("G1", "U1", null, new MemberProfile("U1", "小明", "https://m/pic", [3, 4], "image/jpeg")),
        };
        var harness = CreateHarness(_ => PollResponse(profileResults: results), profileStore: profileStore);

        await harness.Service.PollOnceAsync(CancellationToken.None);

        var group = Assert.Single(profileStore.UpsertedGroups);
        Assert.Equal("研發群組", group.Summary.GroupName);
        Assert.Equal([1, 2], group.Summary.PictureBytes);

        var member = Assert.Single(profileStore.UpsertedMembers);
        Assert.Equal("小明", member.Profile.DisplayName);
        Assert.Equal([3, 4], member.Profile.PictureBytes);
    }

    [Fact]
    public async Task PollOnceAsync_ProfileLandingFailure_DoesNotBreakThePoll()
    {
        var profileStore = new ThrowingProfileStore();
        var harness = CreateHarness(
            _ => PollResponse(profileResults: [new("G1", null, new GroupSummary("G1", "名稱", null), null)]),
            profileStore: profileStore);

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.True(profileStore.WasCalled);
        // 頭貼是非關鍵資料：落地失敗不得讓整輪算成失敗而觸發退避
        Assert.Equal(TimeSpan.FromSeconds(1), harness.Service.CurrentDelay());
    }

    private sealed class ThrowingProfileStore : FakeProfileStore, IProfileStore
    {
        public bool WasCalled { get; private set; }

        Task IProfileStore.UpsertGroupAsync(string groupId, GroupSummary summary, CancellationToken cancellationToken)
        {
            WasCalled = true;
            throw new InvalidOperationException("資料庫寫入失敗");
        }
    }

    // === 通道可觀測性（作業E） ===

    [Fact]
    public async Task PollOnceAsync_MarksHeartbeatAsPullChannel()
    {
        var harness = CreateHarness(_ => PollResponse());

        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 拉回來的心跳要標成 Pull，設定頁才看得出目前走哪個方向
        Assert.Equal(HeartbeatChannel.Pull, Assert.Single(harness.HeartbeatStore.Upserted).Channel);
    }

    [Fact]
    public async Task PollOnceAsync_StagingFull_LogsBackpressureOncePerTenMinutes()
    {
        var workSource = new FakeContentWorkSource { PendingIds = [1L, 2L] };
        workSource.Items[1L] = new ContentWorkItem(1L, "msg-1", "image");
        workSource.Items[2L] = new ContentWorkItem(2L, "msg-2", "image");
        // Edge 只收下一筆，另一筆被暫存上限擋下
        var harness = CreateHarness(_ => PollResponse(acceptedContentWork: [1L]), workSource: workSource);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 背壓不是錯誤但不能靜默，也不能每秒刷一次
        Assert.Equal(1, harness.Logger.Records.Count(r => r.Level == LogLevel.Warning && r.Message.Contains("暫存區已滿")));

        // 跨過全表掃描的節流間隔（ContentDownload:RequeueIntervalMinutes，預設 15 分）
        // 才會再派一次工，那時告警的十分鐘節流也已經過了
        harness.Time.Now = harness.Time.Now.AddMinutes(16);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, harness.Logger.Records.Count(r => r.Level == LogLevel.Warning && r.Message.Contains("暫存區已滿")));
    }

    [Fact]
    public async Task PollOnceAsync_AllWorkAccepted_LogsNoBackpressureWarning()
    {
        var workSource = new FakeContentWorkSource { PendingIds = [1L] };
        workSource.Items[1L] = new ContentWorkItem(1L, "msg-1", "image");
        var harness = CreateHarness(_ => PollResponse(acceptedContentWork: [1L]), workSource: workSource);

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.DoesNotContain(harness.Logger.Records, r => r.Message.Contains("暫存區已滿"));
    }

    [Fact]
    public async Task PollOnceAsync_PollFails_FreshContentDispatchIsRestored()
    {
        var fail = false;
        var workSource = new FakeContentWorkSource();
        workSource.Items[42L] = new ContentWorkItem(42L, "msg-42", "image");
        var sink = new FakeIngestSink { NextContentId = 42L };
        var item = new EdgeOutboxItem("evt-1", JsonSerializer.Serialize(SampleEnvelope));
        var harness = CreateHarness(request =>
        {
            if (fail)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return request.RequestUri!.AbsolutePath.EndsWith("/poll")
                ? PollResponse(messages: [item])
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        }, workSource: workSource, sink: sink);

        // 第一輪落地一筆帶媒體的訊息（ContentId=42 進了待派集合）
        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 第二輪 poll 失敗：42 已在組請求時被取走，必須放回，否則要等最長
        // RequeueIntervalMinutes 的全表掃描才會被撿回
        fail = true;
        await harness.Service.PollOnceAsync(CancellationToken.None);

        // 第三輪恢復：42 要再次出現在派工裡
        fail = false;
        await harness.Service.PollOnceAsync(CancellationToken.None);
        var lastPoll = harness.RequestBodies.Last(b => b.Contains("contentWork", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("\"contentId\":42", lastPoll, StringComparison.OrdinalIgnoreCase);
    }

    // === 收回與編輯 ===

    private static SideEvent Unsend(string webhookEventId, string lineMessageId = "msg-1") =>
        new(SideEvent.UnsendKind, webhookEventId, "G1", lineMessageId, DateTimeOffset.UnixEpoch.AddSeconds(10), null);

    private static EdgeOutboxItem SideItem(SideEvent sideEvent) =>
        new(sideEvent.WebhookEventId, JsonSerializer.Serialize(sideEvent));

    private static Func<HttpRequestMessage, HttpResponseMessage> RespondWith(
        Func<IReadOnlyList<EdgeOutboxItem>> messages, params EdgeOutboxItem[] sideEvents) =>
        request => request.RequestUri!.AbsolutePath.EndsWith("/poll")
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new EdgePollResponse(
                    "Edge", "EDGE01", 0, null, messages(), [], [], [], [], SideEvents: sideEvents)),
            }
            : new HttpResponseMessage(HttpStatusCode.NoContent);

    private static IReadOnlyList<string> AckedIds(Harness harness, int requestIndex) =>
        JsonSerializer.Deserialize<EdgeOutboxAckRequest>(
            harness.RequestBodies[requestIndex], new JsonSerializerOptions(JsonSerializerDefaults.Web))!.WebhookEventIds;

    [Fact]
    public async Task PollOnceAsync_SendsSupportedSideEventKinds()
    {
        var harness = CreateHarness(_ => PollResponse());

        await harness.Service.PollOnceAsync(CancellationToken.None);

        var request = JsonSerializer.Deserialize<EdgePollRequest>(
            harness.RequestBodies[0], new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(SideEvent.SupportedKinds, request.SupportedSideEventKinds);
    }

    /// <summary>新 Core 對新 Edge：真的 EdgeController、真的 DirectIngestSink，
    /// 同一批的原訊息、收回、編輯一輪就套上，兩張表都清空。</summary>
    [Fact]
    public async Task PollOnceAsync_AgainstRealEdge_AppliesAndAcks_BothTablesEmptied()
    {
        using var outboxConnection = SqliteTestDatabase.CreateOpenConnection();
        using var outbox = new OutboxDbContext(
            new DbContextOptionsBuilder<OutboxDbContext>().UseSqlite(outboxConnection).Options);
        outbox.Database.EnsureCreated();
        await using var writerProvider = new ServiceCollection()
            .AddDbContext<OutboxDbContext>(o => o.UseSqlite(outboxConnection))
            .BuildServiceProvider();
        var writer = new SqliteOutboxWriter(
            writerProvider.GetRequiredService<IServiceScopeFactory>(), new OutboxSignal(), TimeProvider.System);
        await writer.EnqueueAsync(SampleEnvelope, CancellationToken.None);
        await writer.EnqueueSideEventAsync(Unsend("side-unsend"), CancellationToken.None);
        await writer.EnqueueSideEventAsync(
            Unsend("side-edit") with { Kind = SideEvent.EditKind, Text = "edited" }, CancellationToken.None);

        using var dbConnection = SqliteTestDatabase.CreateOpenConnection();
        var dbOptions = new DbContextOptionsBuilder<MessageDbContext>().UseSqlite(dbConnection).Options;
        using var db = new MessageDbContext(dbOptions);
        db.Database.EnsureCreated();

        var controller = new EdgeController(
            outbox,
            DeploymentCapabilities.Derive(DeploymentMode.Edge, new LineOptions(), new ViewerOptions(), new IngestOptions()),
            new EdgeContentStaging(OptionsFactory.Create(new IngestOptions())),
            new EdgeProfileStaging(),
            new FakeProfileRefreshQueue(),
            new FakeContentDownloadQueue(),
            OptionsFactory.Create(new DeploymentOptions { Mode = DeploymentMode.Edge }),
            OptionsFactory.Create(new OutboxOptions()),
            new EdgeProxyStatusProbe(
                new StubHttpClientFactory(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
                new FakeOptionsMonitor<LineOptions>(new LineOptions()),
                TimeProvider.System,
                NullLogger<EdgeProxyStatusProbe>.Instance),
            new SideEntryBacklogMonitor(TimeProvider.System, NullLogger<SideEntryBacklogMonitor>.Instance),
            NullLogger<EdgeController>.Instance);

        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var harness = CreateHarness(
            request =>
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (request.RequestUri!.AbsolutePath.EndsWith("/poll"))
                {
                    var result = controller.Poll(JsonSerializer.Deserialize<EdgePollRequest>(body, web))
                        .GetAwaiter().GetResult();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create((EdgePollResponse)((OkObjectResult)result.Result!).Value!),
                    };
                }

                controller.AckOutbox(JsonSerializer.Deserialize<EdgeOutboxAckRequest>(body, web)!, CancellationToken.None)
                    .GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            },
            sinkFactory: () =>
            {
                var context = new MessageDbContext(dbOptions);
                return new DirectIngestSink(
                    context,
                    new MessageChangeApplier(context, TimeProvider.System, NullLogger<MessageChangeApplier>.Instance),
                    NullLogger<DirectIngestSink>.Instance);
            });

        await harness.Service.PollOnceAsync(CancellationToken.None);

        var message = await db.GroupMessages.AsNoTracking().SingleAsync();
        Assert.NotNull(message.UnsentAt);
        Assert.NotNull(message.EditedAt);
        Assert.Equal("edited", message.Text);
        Assert.Equal(0, await db.PendingMessageChanges.CountAsync());
        Assert.Equal(0, await outbox.Entries.CountAsync());
        Assert.Equal(0, await outbox.SideEntries.CountAsync());
    }

    [Fact]
    public async Task PollOnceAsync_SideEventThrows_MessagesStillAcked_AndNextRoundGetsNewMessage()
    {
        var sink = new FakeIngestSink { SideEventResponder = _ => throw new InvalidOperationException("boom") };
        var next = SampleEnvelope;
        var harness = CreateHarness(
            RespondWith(
                () => [new EdgeOutboxItem(next.WebhookEventId, JsonSerializer.Serialize(next))],
                SideItem(Unsend("side-1"))),
            sink: sink);

        await harness.Service.PollOnceAsync(CancellationToken.None);
        next = SampleEnvelope with { WebhookEventId = "evt-2", LineMessageId = "msg-2" };
        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Equal(["evt-1", "evt-2"], sink.Submitted.Select(e => e.WebhookEventId));
        Assert.Equal(["evt-1"], AckedIds(harness, 1));
        Assert.Equal(["evt-2"], AckedIds(harness, 3));
        Assert.Equal(TimeSpan.FromSeconds(1), harness.Service.CurrentDelay());
        Assert.Equal(2, harness.HeartbeatStore.Upserted.Count);
        // 兩輪都失敗，但 10 分鐘內只記一次
        Assert.Single(harness.Logger.Records, r => r.Level == LogLevel.Warning);

        harness.Time.Now = harness.Time.Now.AddMinutes(10);
        await harness.Service.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, harness.Logger.Records.Count(r => r.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task PollOnceAsync_FirstSideEventFails_SecondStillAppliedAndAcked()
    {
        var sink = new FakeIngestSink
        {
            SideEventResponder = e => e.WebhookEventId == "side-1"
                ? throw new InvalidOperationException("boom")
                : SideEventOutcome.Applied,
        };
        var harness = CreateHarness(
            RespondWith(
                () => [],
                new EdgeOutboxItem("side-bad", "{ not json"),
                SideItem(Unsend("side-1")),
                SideItem(Unsend("side-2"))),
            sink: sink);

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Equal(["side-1", "side-2"], sink.SubmittedSideEvents.Select(e => e.WebhookEventId));
        Assert.Equal(["side-2"], AckedIds(harness, 1));
        Assert.Equal(TimeSpan.FromSeconds(1), harness.Service.CurrentDelay());
    }

    [Theory]
    [InlineData(SideEventOutcome.Applied, true)]
    [InlineData(SideEventOutcome.Rejected, true)]
    [InlineData(SideEventOutcome.Unsupported, false)]
    public async Task PollOnceAsync_SideEventOutcome_DecidesAck(SideEventOutcome outcome, bool acked)
    {
        var sink = new FakeIngestSink { SideEventResponder = _ => outcome };
        var harness = CreateHarness(RespondWith(() => [], SideItem(Unsend("side-1"))), sink: sink);

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Equal(acked, harness.Requests.Count == 2);
        if (acked)
        {
            Assert.Equal(["side-1"], AckedIds(harness, 1));
        }
    }

    [Fact]
    public async Task PollOnceAsync_InvalidSideEvent_IsAckedWithoutApplying()
    {
        var harness = CreateHarness(RespondWith(() => [], SideItem(Unsend("side-1", lineMessageId: ""))));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Sink.SubmittedSideEvents);
        Assert.Equal(["side-1"], AckedIds(harness, 1));
    }

    [Fact]
    public async Task PollOnceAsync_LegacyEdgeResponseWithoutSideEvents_ProcessesNormally()
    {
        var payload = JsonSerializer.Serialize(JsonSerializer.Serialize(SampleEnvelope));
        var legacyJson = $$"""
            {"role":"Edge","machineName":"EDGE01","outboxPending":1,"outboxOldestAgeSeconds":2.5,
             "messages":[{"webhookEventId":"evt-1","payloadJson":{{payload}}}],
             "acceptedContentWork":[],"readyContentIds":[],"failedContentIds":[],"profileResults":[]}
            """;
        var harness = CreateHarness(request => request.RequestUri!.AbsolutePath.EndsWith("/poll")
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(legacyJson, System.Text.Encoding.UTF8, "application/json"),
            }
            : new HttpResponseMessage(HttpStatusCode.NoContent));

        await harness.Service.PollOnceAsync(CancellationToken.None);

        Assert.Equal("evt-1", Assert.Single(harness.Sink.Submitted).WebhookEventId);
        Assert.Equal(["evt-1"], AckedIds(harness, 1));
        Assert.Empty(harness.Sink.SubmittedSideEvents);
        Assert.Single(harness.HeartbeatStore.Upserted);
        Assert.DoesNotContain(harness.Logger.Records, r => r.Level >= LogLevel.Warning);
    }
}
