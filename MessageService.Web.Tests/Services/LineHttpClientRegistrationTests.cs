using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MessageService.Options;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MessageService.Tests.Services;

/// <summary>
/// 驗證不同拓撲（EdgeProxy vs Direct）下四個 LINE 具名 HttpClient 的 BaseAddress 註冊行為。
/// </summary>
public class LineHttpClientRegistrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"line-httpclient-reg-{Guid.NewGuid():N}.db");

    private WebApplicationFactory<Program> CreateFactory(Action<IWebHostBuilder> configure) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Line:ChannelAccessToken", "token");
            builder.UseSetting("Line:OutboundHere", "true");
            builder.UseSetting("Ingest:BaseUrl", "https://core.example/");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Heartbeat:Enabled", "false");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_dbPath}");
            configure(builder);
        });

    [Fact]
    public void EdgeProxy_ConfiguresExpectedBaseAddresses()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Line:OutboundVia", "EdgeProxy");
            builder.UseSetting("Line:OutboundProxyBaseUrl", "https://proxy.example/MSLine/");
        });

        var factoryService = factory.Services.GetRequiredService<IHttpClientFactory>();

        var contentClient = factoryService.CreateClient(LineContentClient.HttpClientName);
        var stickerClient = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var profileClient = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var imageClient = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);

        Assert.Equal(new Uri("https://proxy.example/MSLine/line/data/"), contentClient.BaseAddress);
        Assert.Equal(new Uri("https://proxy.example/MSLine/line/sticker/"), stickerClient.BaseAddress);
        Assert.Equal(new Uri("https://proxy.example/MSLine/line/api/"), profileClient.BaseAddress);
        Assert.Null(imageClient.BaseAddress);
    }

    [Fact]
    public void Direct_LeavesAllBaseAddressesNull()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Line:OutboundVia", "Direct");
        });

        var factoryService = factory.Services.GetRequiredService<IHttpClientFactory>();

        var contentClient = factoryService.CreateClient(LineContentClient.HttpClientName);
        var stickerClient = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var profileClient = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var imageClient = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);

        Assert.Null(contentClient.BaseAddress);
        Assert.Null(stickerClient.BaseAddress);
        Assert.Null(profileClient.BaseAddress);
        Assert.Null(imageClient.BaseAddress);
    }

    [Fact]
    public void HotReload_DirectToEdgeProxy_BaseAddressesUpdateDynamically()
    {
        var monitor = new FakeOptionsMonitor<LineOptions>(new LineOptions
        {
            OutboundVia = LineOutboundVia.Direct
        });

        using var factory = CreateFactory(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IOptionsMonitor<LineOptions>>(monitor);
            });
        });

        var factoryService = factory.Services.GetRequiredService<IHttpClientFactory>();

        // 1. Direct 設定下建立 client，BaseAddress 應為 null
        var content1 = factoryService.CreateClient(LineContentClient.HttpClientName);
        var sticker1 = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var profile1 = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var image1 = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);

        Assert.Null(content1.BaseAddress);
        Assert.Null(sticker1.BaseAddress);
        Assert.Null(profile1.BaseAddress);
        Assert.Null(image1.BaseAddress);

        // 2. 切換為 EdgeProxy 設定
        monitor.CurrentValue = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "https://proxy.example/MSLine/"
        };

        var content2 = factoryService.CreateClient(LineContentClient.HttpClientName);
        var sticker2 = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var profile2 = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var image2 = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);

        Assert.Equal(new Uri("https://proxy.example/MSLine/line/data/"), content2.BaseAddress);
        Assert.Equal(new Uri("https://proxy.example/MSLine/line/sticker/"), sticker2.BaseAddress);
        Assert.Equal(new Uri("https://proxy.example/MSLine/line/api/"), profile2.BaseAddress);
        Assert.Null(image2.BaseAddress);
    }

    [Fact]
    public void HotReload_EdgeProxyToDirect_BaseAddressesUpdateDynamically()
    {
        var monitor = new FakeOptionsMonitor<LineOptions>(new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "https://proxy.example/MSLine/"
        });

        using var factory = CreateFactory(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IOptionsMonitor<LineOptions>>(monitor);
            });
        });

        var factoryService = factory.Services.GetRequiredService<IHttpClientFactory>();

        // 1. EdgeProxy 設定下建立 client，BaseAddress 應為 proxy 位址
        var content1 = factoryService.CreateClient(LineContentClient.HttpClientName);
        var sticker1 = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var profile1 = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var image1 = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);

        Assert.Equal(new Uri("https://proxy.example/MSLine/line/data/"), content1.BaseAddress);
        Assert.Equal(new Uri("https://proxy.example/MSLine/line/sticker/"), sticker1.BaseAddress);
        Assert.Equal(new Uri("https://proxy.example/MSLine/line/api/"), profile1.BaseAddress);
        Assert.Null(image1.BaseAddress);

        // 2. 切換為 Direct 設定
        monitor.CurrentValue = new LineOptions
        {
            OutboundVia = LineOutboundVia.Direct
        };

        var content2 = factoryService.CreateClient(LineContentClient.HttpClientName);
        var sticker2 = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var profile2 = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var image2 = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);

        Assert.Null(content2.BaseAddress);
        Assert.Null(sticker2.BaseAddress);
        Assert.Null(profile2.BaseAddress);
        Assert.Null(image2.BaseAddress);
    }

    [Fact]
    public void EdgeProxy_WithEmptyOrWhitespaceBaseUrl_LeavesBaseAddressesNull()
    {
        var monitor = new FakeOptionsMonitor<LineOptions>(new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "   "
        });

        using var factory = CreateFactory(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IOptionsMonitor<LineOptions>>(monitor);
            });
        });

        var factoryService = factory.Services.GetRequiredService<IHttpClientFactory>();

        var content = factoryService.CreateClient(LineContentClient.HttpClientName);
        var sticker = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var profile = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var image = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);

        Assert.Null(content.BaseAddress);
        Assert.Null(sticker.BaseAddress);
        Assert.Null(profile.BaseAddress);
        Assert.Null(image.BaseAddress);
    }

    [Fact]
    public void EdgeProxy_SubApplicationPath_PreservesTrailingSlashAndSubPath()
    {
        var monitor = new FakeOptionsMonitor<LineOptions>(new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://proxy.corp.local:8080/SubApp"
        });

        using var factory = CreateFactory(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IOptionsMonitor<LineOptions>>(monitor);
            });
        });

        var factoryService = factory.Services.GetRequiredService<IHttpClientFactory>();

        var content = factoryService.CreateClient(LineContentClient.HttpClientName);
        var sticker = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var profile = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var image = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);

        Assert.Equal(new Uri("http://proxy.corp.local:8080/SubApp/line/data/"), content.BaseAddress);
        Assert.Equal(new Uri("http://proxy.corp.local:8080/SubApp/line/sticker/"), sticker.BaseAddress);
        Assert.Equal(new Uri("http://proxy.corp.local:8080/SubApp/line/api/"), profile.BaseAddress);
        Assert.Null(image.BaseAddress);
    }

    [Fact]
    public void LineHttpClients_HaveExpectedTimeouts()
    {
        using var factory = CreateFactory(_ => { });

        var factoryService = factory.Services.GetRequiredService<IHttpClientFactory>();

        var profileClient = factoryService.CreateClient(LineProfileClient.HttpClientName);
        var imageClient = factoryService.CreateClient(LineProfileClient.ImageHttpClientName);
        var stickerClient = factoryService.CreateClient(LineContentClient.StickerHttpClientName);
        var contentClient = factoryService.CreateClient(LineContentClient.HttpClientName);

        Assert.Equal(TimeSpan.FromSeconds(10), profileClient.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(15), imageClient.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(15), stickerClient.Timeout);
        Assert.Equal(TimeSpan.FromMinutes(10), contentClient.Timeout);
    }

    // ---- C3：只填代理網址就走代理 ----

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(Entries);
        public void Dispose() { }

        private sealed class Logger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>AllInOne 收一則圖片訊息，回傳媒體下載實際打出去的位址與啟動後的 log。</summary>
    private async Task<(List<Uri> Requests, CapturingLoggerProvider Log)> SendImageMessageAsync(string? outboundVia)
    {
        var requests = new ConcurrentQueue<Uri>();
        var log = new CapturingLoggerProvider();
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "AllInOne");
            builder.UseSetting("Ingest:BaseUrl", "");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}.main");
            builder.UseSetting("Line:OutboundProxyBaseUrl", "https://proxy.example/MSLine");
            if (outboundVia is not null)
            {
                builder.UseSetting("Line:OutboundVia", outboundVia);
            }

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILoggerProvider>(log);
                foreach (var name in new[]
                {
                    LineContentClient.HttpClientName, LineContentClient.StickerHttpClientName,
                    LineProfileClient.HttpClientName, LineProfileClient.ImageHttpClientName,
                })
                {
                    services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new FakeHttpMessageHandler(request =>
                    {
                        requests.Enqueue(request.RequestUri!);
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
                    }));
                }
            });
        });

        using var client = factory.CreateClient();
        var body = Encoding.UTF8.GetBytes(
            """
            {"destination":"U0","events":[{"type":"message","mode":"active","timestamp":1700000000000,
            "webhookEventId":"evt-c3","deliveryContext":{"isRedelivery":false},
            "source":{"type":"group","groupId":"G1","userId":"U1"},
            "message":{"id":"msg-c3","type":"image","contentProvider":{"type":"line"}}}]}
            """);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/line/webhook")
        {
            Content = new ByteArrayContent(body),
        };
        request.Headers.Add("X-Line-Signature",
            Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), body)));
        (await client.SendAsync(request)).EnsureSuccessStatusCode();

        for (var i = 0; i < 200 && !requests.Any(u => u.AbsolutePath.Contains("msg-c3")); i++)
        {
            await Task.Delay(50);
        }

        return (requests.ToList(), log);
    }

    [Fact]
    public async Task OnlyProxyUrl_ContentDownloadGoesThroughProxy()
    {
        var (requests, log) = await SendImageMessageAsync(outboundVia: null);

        var download = Assert.Single(requests, u => u.AbsolutePath.Contains("msg-c3"));
        Assert.Equal("proxy.example", download.Host);
        Assert.StartsWith("/MSLine/line/data/", download.AbsolutePath);
        Assert.Single(log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Line:OutboundVia 未設定"));
    }

    [Fact]
    public async Task ExplicitDirectWithProxyUrl_SendsNothingToProxy_AndWarnsOnce()
    {
        var (requests, log) = await SendImageMessageAsync("Direct");

        Assert.Single(requests, u => u.AbsolutePath.Contains("msg-c3"));
        Assert.DoesNotContain(requests, u => u.Host == "proxy.example");
        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("網址被忽略"));
    }

    [Theory]
    [InlineData("EdgeProxy", "")]
    [InlineData("EdgeProxy", "proxy.example/MSLine")]
    [InlineData(null, "proxy.example/MSLine")]
    public void UnusableProxyUrl_FailsStartupWithKeyName(string? outboundVia, string url)
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Line:OutboundProxyBaseUrl", url);
            if (outboundVia is not null)
            {
                builder.UseSetting("Line:OutboundVia", outboundVia);
            }
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.Services);

        Assert.Contains("Line:OutboundProxyBaseUrl", ex.ToString());
    }

    [Theory]
    [InlineData("Core", "proxy.example/MSLine")]
    [InlineData("Viewer", "proxy.example/MSLine")]
    [InlineData("Core", "https://proxy.example/MSLine")]
    [InlineData("Viewer", "https://proxy.example/MSLine")]
    public void NotOutbound_OnlyProxyUrl_StartsWithoutInferringEdgeProxy(string mode, string url)
    {
        var log = new CapturingLoggerProvider();
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", mode);
            builder.UseSetting("Line:OutboundHere", "");
            builder.UseSetting("Ingest:BaseUrl", "");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}.main");
            builder.UseSetting("Line:OutboundProxyBaseUrl", url);
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(log));
        });

        var line = factory.Services.GetRequiredService<IOptionsMonitor<LineOptions>>().CurrentValue;

        Assert.Equal(LineOutboundVia.Direct, line.OutboundVia);
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("Line:OutboundVia 未設定"));
        // 這台用不到代理，不可以叫人改成 EdgeProxy
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("改成 EdgeProxy"));
    }

    [Fact]
    public void Core_OutboundHereTrue_OnlyProxyUrl_InfersEdgeProxy()
    {
        var log = new CapturingLoggerProvider();
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Core");
            builder.UseSetting("Ingest:BaseUrl", "");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}.main");
            builder.UseSetting("Line:OutboundProxyBaseUrl", "https://proxy.example/MSLine");
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(log));
        });

        var line = factory.Services.GetRequiredService<IOptionsMonitor<LineOptions>>().CurrentValue;

        Assert.Equal(LineOutboundVia.EdgeProxy, line.OutboundVia);
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("不會有任何效果"));
    }

    // ---- C4：用不到的網址寫錯不擋啟動 ----

    [Fact]
    public async Task AllInOne_UnusedMalformedIngestBaseUrl_StartsWithHeartbeatAndWarnsOnce()
    {
        var log = new CapturingLoggerProvider();
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "AllInOne");
            builder.UseSetting("Ingest:BaseUrl", "192.0.2.10/x");
            builder.UseSetting("Heartbeat:Enabled", "true");
            builder.UseSetting("Viewer:AllowedClientIps:0", "127.0.0.1");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}.main");
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(log));
        });

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(factory.Services.GetServices<IHostedService>(), s => s is HeartbeatService);
        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Ingest:BaseUrl"));
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        foreach (var path in new[] { _dbPath, _dbPath + ".main" })
        {
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch (IOException) { }
            }
        }
    }
}
