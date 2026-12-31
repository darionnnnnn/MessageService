using System.Net;
using System.Net.Http.Json;
using MessageService.Controllers;
using MessageService.Data;
using MessageService.Data.Crypto;
using MessageService.Models;
using MessageService.Options;
using MessageService.Outbox;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using MessageService.Web.Services;
using MessageService.Web.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MessageService.Tests.Services;

/// <summary>Edge 下載、Core 記帳的拆機流程：LINE（假代理）對影片回 410 時，推送與拉取兩條通道
/// 都要讓 Core 記為失敗，重掃到失敗次數上限（10 次）後停止。</summary>
public class ExpiredContentFlowTests : IDisposable
{
    private readonly WebAppFactoryFixture _core = new();
    private int _lineRequests;

    public void Dispose() => _core.Dispose();

    [Fact]
    public async Task PushChannel_ExpiredVideo_CoreShowsFailed_AndStopsAfterTenAttempts()
    {
        var contentId = await SeedPendingVideoAsync();
        using var coreHost = _core.Factory.WithWebHostBuilder(
            builder => builder.UseSetting("Ingest:AllowedClientIps:0", "127.0.0.1"));
        var workSource = new ApiContentWorkSource(new CoreHttpClientFactory(() =>
        {
            var client = coreHost.CreateClient();
            client.DefaultRequestHeaders.Add(IngestApiKeyHandler.HeaderName, "webappfactoryfixture-unused-key");
            return client;
        }));
        var queue = new FakeContentDownloadQueue();
        await using var edge = BuildEdgeProvider(workSource);
        var service = CreateDownloadService(queue, edge);

        // 啟動接續一次加上週期重掃；每輪把撈到的項目交給 worker 處理
        for (var scan = 0; scan < 12; scan++)
        {
            queue.Enqueued.Clear();
            await service.RequeuePendingAsync(reclaimDownloading: true, startupAge: null, CancellationToken.None);
            foreach (var id in queue.Enqueued)
            {
                await ProcessLikeWorkerAsync(service, id);
            }
        }

        await AssertFailedAfterTenAttemptsAsync(contentId);
    }

    [Fact]
    public async Task PullChannel_ExpiredVideo_CoreShowsFailed_AndStopsAfterTenAttempts()
    {
        var contentId = await SeedPendingVideoAsync();

        // Edge 端：暫存區＋真正的 poll 端點＋下載服務
        var staging = new EdgeContentStaging(OptionsFactory.Create(new IngestOptions()));
        var edgeQueue = new FakeContentDownloadQueue();
        await using var edge = BuildEdgeProvider(new StagingContentWorkSource(staging));
        var downloadService = CreateDownloadService(edgeQueue, edge);
        using var outboxConnection = SqliteTestDatabase.CreateOpenConnection();
        using var outbox = new OutboxDbContext(
            new DbContextOptionsBuilder<OutboxDbContext>().UseSqlite(outboxConnection).Options);
        outbox.Database.EnsureCreated();
        var controller = new EdgeController(
            outbox,
            DeploymentCapabilities.Derive(DeploymentMode.Edge, new LineOptions(), new ViewerOptions(), new IngestOptions()),
            staging,
            new EdgeProfileStaging(),
            new FakeProfileRefreshQueue(),
            edgeQueue,
            OptionsFactory.Create(new DeploymentOptions { Mode = DeploymentMode.Edge }),
            OptionsFactory.Create(new OutboxOptions()),
            new EdgeProxyStatusProbe(
                new FakeHttpClientFactory(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
                new FakeOptionsMonitor<LineOptions>(new LineOptions()),
                TimeProvider.System,
                NullLogger<EdgeProxyStatusProbe>.Instance),
            new SideEntryBacklogMonitor(TimeProvider.System, NullLogger<SideEntryBacklogMonitor>.Instance),
            NullLogger<EdgeController>.Instance);

        // Core 端：EdgePullService 打到上面的 Edge，資料庫用 Core 自己的
        var coreServices = new ServiceCollection();
        coreServices.AddLogging();
        coreServices.AddDbContext<MessageDbContext>(o => o.UseSqlite(_core.DbConnectionString));
        coreServices.AddScoped<IContentWorkSource, DbContentWorkSource>();
        coreServices.AddSingleton(OptionsFactory.Create(new ContentDownloadOptions()));
        coreServices.AddSingleton(FieldCipher.Disabled);
        coreServices.AddSingleton(ProcessOwnerId.Instance);
        coreServices.AddSingleton(OptionsFactory.Create(new ProfileCacheOptions()));
        coreServices.AddScoped<IProfileStore>(_ => new FakeProfileStore());
        coreServices.AddScoped<IHeartbeatStore>(_ => new FakeHeartbeatStore());
        coreServices.AddScoped<IIngestSink>(_ => new FakeIngestSink());
        coreServices.AddScoped<IContentDownloadQueue>(_ => new FakeContentDownloadQueue());
        coreServices.AddScoped<IProfileRefreshQueue>(_ => new FakeProfileRefreshQueue());
        await using var coreProvider = coreServices.BuildServiceProvider();
        var time = new FakeTimeProvider();
        var edgeHandler = new FakeHttpMessageHandler(request =>
        {
            var pollRequest = request.Content!.ReadFromJsonAsync<EdgePollRequest>().GetAwaiter().GetResult();
            var result = controller.Poll(pollRequest).GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create((EdgePollResponse)((OkObjectResult)result.Result!).Value!),
            };
        });
        var pull = new EdgePullService(
            coreProvider.GetRequiredService<IServiceScopeFactory>(),
            new FakeHttpClientFactory(edgeHandler),
            new PushHeartbeatTracker(time),
            time,
            OptionsFactory.Create(new IngestOptions { EdgeBaseUrl = "https://edge.example/", ApiKey = "k" }),
            OptionsFactory.Create(new ContentDownloadOptions()),
            NullLogger<EdgePullService>.Instance);

        for (var scan = 0; scan < 12; scan++)
        {
            time.Now += TimeSpan.FromMinutes(new ContentDownloadOptions().RequeueIntervalMinutes + 1);
            edgeQueue.Enqueued.Clear();
            await pull.PollOnceAsync(CancellationToken.None); // 派工
            foreach (var id in edgeQueue.Enqueued)
            {
                await ProcessLikeWorkerAsync(downloadService, id);
            }
            await pull.PollOnceAsync(CancellationToken.None); // 取回失敗清單
        }

        await AssertFailedAfterTenAttemptsAsync(contentId);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CoreHttpClientFactory(Func<HttpClient> create) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => create();
    }

    /// <summary>Edge 端的相依：真正的 LineContentClient，打到一律回 410 的假代理。</summary>
    private ServiceProvider BuildEdgeProvider(IContentWorkSource workSource)
    {
        var proxy = new FakeHttpMessageHandler(_ =>
        {
            _lineRequests++;
            return new HttpResponseMessage(HttpStatusCode.Gone);
        });
        var services = new ServiceCollection();
        services.AddSingleton(workSource);
        services.AddSingleton<ILineContentClient>(new LineContentClient(new FakeHttpClientFactory(proxy)));
        return services.BuildServiceProvider();
    }

    private static ContentDownloadService CreateDownloadService(IContentDownloadQueue queue, ServiceProvider provider) =>
        new(
            queue,
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ContentDownloadOptions()),
            NullLogger<ContentDownloadService>.Instance);

    /// <summary>比照 worker 迴圈：單筆失敗的例外不往外拋。</summary>
    private static async Task ProcessLikeWorkerAsync(ContentDownloadService service, long contentId)
    {
        try
        {
            await service.ProcessAsync(contentId, CancellationToken.None);
        }
        catch (HttpRequestException)
        {
        }
    }

    private async Task<long> SeedPendingVideoAsync()
    {
        var message = new GroupMessage
        {
            WebhookEventId = "evt-expired",
            LineMessageId = "line-expired",
            GroupId = "G1",
            MessageType = "video",
            EventTimestamp = DateTimeOffset.UtcNow,
            ReceivedAt = DateTimeOffset.UtcNow,
            Content = new MessageContent { DownloadStatus = DownloadStatus.Pending }
        };
        await _core.SeedAsync(db =>
        {
            db.GroupMessages.Add(message);
            return Task.CompletedTask;
        });
        return message.Content!.Id;
    }

    private async Task AssertFailedAfterTenAttemptsAsync(long contentId)
    {
        using var scope = _core.Factory.Services.CreateScope();
        var content = await scope.ServiceProvider.GetRequiredService<MessageDbContext>()
            .MessageContents.AsNoTracking().SingleAsync(c => c.Id == contentId);

        Assert.Equal(DownloadStatus.Failed, content.DownloadStatus);
        Assert.Equal(10, content.FailedAttempts);
        Assert.Equal(10, _lineRequests); // 12 輪重掃只打了 10 次，第 11 輪起不再撿回
    }
}
