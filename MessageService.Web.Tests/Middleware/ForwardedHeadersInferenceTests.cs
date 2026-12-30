using System.Collections.Concurrent;
using System.Net;
using System.Text;
using MessageService.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MessageService.Web.Tests.Middleware;

/// <summary>環境名稱用沒有對應設定檔的 Testing，content root 維持 Web 專案——
/// 載入的是真的 appsettings.json，裡面若寫死 UseForwardedHeaders 這組測試就會失敗。</summary>
public class ForwardedHeadersInferenceTests : IDisposable
{
    private const string ProxyIp = "10.0.0.9";
    private const string ClientIp = "192.0.2.10";
    private const string StrangerIp = "203.0.113.5";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"messageservice-forwarded-test-{Guid.NewGuid():N}");
    private readonly CapturingLoggerProvider _logs = new();
    private readonly FakeTimeProvider _time = new();

    public ForwardedHeadersInferenceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> CreateFactory(string remoteIp, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Deployment:Mode", "AllInOne");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={Path.Combine(_tempDir, "messages.db")}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={Path.Combine(_tempDir, "outbox.db")}");
            builder.UseSetting("Line:ChannelSecret", "forwarded-secret");
            builder.UseSetting("Line:OutboundHere", "false");
            builder.UseSetting("Ingest:ApiKey", "forwarded-key");
            builder.UseSetting("Heartbeat:Enabled", "false");
            builder.UseSetting("Viewer:AllowedClientIps:0", ClientIp);
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new FakeRemoteIpStartupFilter(IPAddress.Parse(remoteIp)));
                services.AddSingleton<ILoggerProvider>(_logs);
                services.AddSingleton<TimeProvider>(_time);
            });
        });

    private static async Task<HttpStatusCode> GetAsync(HttpClient client, string path, string? forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private int StartupWarnings => _logs.Count(LogLevel.Warning, "UseForwardedHeaders");
    private int RuntimeWarnings => _logs.Count(LogLevel.Warning, "仍帶著 X-Forwarded-For");

    [Theory]
    [InlineData("ForwardedHeaders:KnownProxies:0", ProxyIp)]
    [InlineData("ForwardedHeaders:KnownNetworks:0", "10.0.0.0/24")]
    public async Task OnlyProxyListSet_EnablesForwardedHeaders(string key, string value)
    {
        using var factory = CreateFactory(ProxyIp, (key, value));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/groups", ClientIp));
        Assert.Equal(1, _logs.Count(LogLevel.Information, "UseForwardedHeaders"));
        Assert.Equal(0, StartupWarnings);
        Assert.Equal(0, RuntimeWarnings);
    }

    [Fact]
    public async Task OnlyProxyListSet_SameHeaderNotFromProxy_Returns403()
    {
        using var factory = CreateFactory(StrangerIp, ("ForwardedHeaders:KnownProxies:0", ProxyIp));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, "/api/groups", ClientIp));
    }

    [Fact]
    public async Task ExplicitFalseWithProxyList_StaysDisabledAndWarnsOnce()
    {
        using var factory = CreateFactory(ProxyIp,
            ("UseForwardedHeaders", "false"), ("ForwardedHeaders:KnownProxies:0", ProxyIp));
        using var client = factory.CreateClient();

        Assert.Equal(1, StartupWarnings);
        Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, "/api/groups", ClientIp));
    }

    [Fact]
    public async Task ExplicitTrueWithoutProxyList_TrustsOnlyLoopbackAndWarnsOnce()
    {
        using var factory = CreateFactory("127.0.0.1", ("UseForwardedHeaders", "true"));
        using var client = factory.CreateClient();

        Assert.Equal(1, StartupWarnings);
        Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/groups", ClientIp));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task NothingSet_OrBlankValues_StaysDisabledWithoutWarning(string? blank)
    {
        using var factory = blank is null
            ? CreateFactory("127.0.0.1")
            : CreateFactory("127.0.0.1", ("UseForwardedHeaders", blank), ("ForwardedHeaders:KnownProxies:0", blank));
        using var client = factory.CreateClient();

        Assert.Equal(0, StartupWarnings);
        Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, "/api/groups", ClientIp));
    }

    [Fact]
    public async Task BlankEntriesMixedWithRealOnes_AreSkipped()
    {
        using var factory = CreateFactory(ProxyIp,
            ("UseForwardedHeaders", "true"),
            ("ForwardedHeaders:KnownProxies:0", ""),
            ("ForwardedHeaders:KnownProxies:1", ProxyIp),
            ("ForwardedHeaders:KnownNetworks:0", " "));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/groups", ClientIp));
        Assert.Equal(0, StartupWarnings);
    }

    [Theory]
    [InlineData("ForwardedHeaders:KnownProxies:0")]
    [InlineData("ForwardedHeaders:KnownNetworks:0")]
    public void InferredEnable_InvalidEntry_BlocksStartupAndNamesIt(string key)
    {
        using var factory = CreateFactory(ProxyIp, (key, "abc"));

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("\"abc\"", ex.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForgedForwardedFor_CannotPassAnyAllowlist(bool proxyConfigured)
    {
        var settings = new List<(string, string)>
        {
            ("Ingest:AllowedClientIps:0", ClientIp),
            ("WebhookSource:Mode", "AllowlistOnly"),
            ("WebhookSource:AllowedIps:0", ClientIp),
        };
        if (proxyConfigured)
        {
            settings.Add(("ForwardedHeaders:KnownProxies:0", ProxyIp));
        }
        using var factory = CreateFactory(StrangerIp, [.. settings]);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", ClientIp);
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "forwarded-key");

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/groups")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/ingest/message", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/line/webhook", null)).StatusCode);
    }

    [Theory]
    [InlineData(null)]                              // 沒啟用
    [InlineData("UseForwardedHeaders=true")]        // 啟用但清單空白
    [InlineData("ForwardedHeaders:KnownProxies:0=10.0.0.200")] // 代理 IP 填錯
    public async Task HeaderStillPresent_WarnsAtMostOncePerHour(string? setting)
    {
        var settings = setting?.Split('=') is [var key, var value] ? new[] { (key, value) } : [];
        using var factory = CreateFactory(ProxyIp, settings);
        using var client = factory.CreateClient();

        await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => GetAsync(client, "/api/groups", ClientIp)));
        Assert.Equal(1, RuntimeWarnings);

        _time.Now += TimeSpan.FromMinutes(59);
        await GetAsync(client, "/api/groups", ClientIp);
        Assert.Equal(1, RuntimeWarnings);

        _time.Now += TimeSpan.FromMinutes(1);
        await GetAsync(client, "/api/groups", ClientIp);
        Assert.Equal(2, RuntimeWarnings);
    }

    [Fact]
    public async Task HeaderStillPresent_OnAllowedRequest_WarnsButDoesNotBlock()
    {
        using var factory = CreateFactory(ClientIp);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/groups", StrangerIp));
        Assert.Equal(1, RuntimeWarnings);
    }

    [Fact]
    public async Task NoHeader_OrNonViewerPath_DoesNotWarn()
    {
        using var factory = CreateFactory(ProxyIp, ("Ingest:AllowedClientIps:0", ClientIp));
        using var client = factory.CreateClient();

        for (var i = 0; i < 100; i++)
        {
            await GetAsync(client, "/api/groups", null);
        }
        await GetAsync(client, "/api/ingest/message", ClientIp);
        await GetAsync(client, "/healthz", ClientIp);

        Assert.Equal(0, RuntimeWarnings);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentBag<(LogLevel Level, string Message)> _entries = [];

        public int Count(LogLevel level, string fragment) =>
            _entries.Count(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);
        public void Dispose() { }

        private sealed class CapturingLogger(CapturingLoggerProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                provider._entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
