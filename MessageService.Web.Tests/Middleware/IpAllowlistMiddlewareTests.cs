using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MessageService.Tests.TestSupport;
using MessageService.Web.Configuration;
using MessageService.Web.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MessageService.Web.Tests.Middleware;

public class IpAllowlistMiddlewareTests
{
    [Fact]
    public async Task Request_FromAllowedIp_Succeeds()
    {
        using var fixture = new WebAppFactoryFixture(["127.0.0.1", "::1"]);

        var response = await fixture.Client.GetAsync("/api/groups");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Request_FromNonAllowedIp_Returns403()
    {
        using var fixture = new WebAppFactoryFixture(["10.0.0.1"]);

        var response = await fixture.Client.GetAsync("/api/groups");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Request_WithEmptyAllowlist_Returns403()
    {
        using var fixture = new WebAppFactoryFixture([]);

        var response = await fixture.Client.GetAsync("/api/groups");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Request_FromIpInsideAllowedCidrRange_Succeeds()
    {
        // TestServer 的 RemoteIpAddress 固定是 127.0.0.1，用涵蓋它的網段驗證 CIDR 解析有生效
        using var fixture = new WebAppFactoryFixture(["127.0.0.0/8"]);

        var response = await fixture.Client.GetAsync("/api/groups");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Request_WithMalformedCidrMixedWithValidIp_DoesNotThrowAndValidIpSucceeds()
    {
        // 白名單裡混一筆格式錯誤的 CIDR ＋ 一筆正確的 → 不丟例外，正確那筆照常生效（RFC 5737 格式保留）
        using var fixture = new WebAppFactoryFixture(["192.0.2.5/24", "127.0.0.1", "invalid-ip-string"]);

        var response = await fixture.Client.GetAsync("/api/groups");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("::ffff:192.0.2.50", "192.0.2.50")]
    [InlineData("192.0.2.50", "192.0.2.50")]
    [InlineData("2001:db8::5", "2001:db8::5")]
    public async Task BlockedPage_ExplainsSourceIpAndSettingKey(string remoteIp, string shownIp)
    {
        using var host = new Host(remoteIp);

        using var response = await host.Client.GetAsync("/");
        // 嚴格解碼：不是合法 UTF-8 就丟例外
        var body = new UTF8Encoding(false, true).GetString(await response.Content.ReadAsByteArrayAsync());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains($"來源 IP：{shownIp}\n", body);
        Assert.DoesNotContain("::ffff", body);
        Assert.Contains("Viewer:AllowedClientIps", body);
        Assert.Contains("若這是路由器或代理主機的位址，不要填入", body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("UseForwardedHeaders=true")]
    [InlineData("ForwardedHeaders:KnownProxies:0=10.0.0.200")]
    public async Task BlockedPage_BehindUntrustedProxy_MentionsKnownProxiesWithoutAnyIp(string? setting)
    {
        var settings = setting?.Split('=') is [var key, var value] ? new[] { (key, value) } : [];
        using var host = new Host("10.0.0.9", settings);
        host.Client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.10");

        using var response = await host.Client.GetAsync("/");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("ForwardedHeaders:KnownProxies", body);
        Assert.DoesNotMatch(new Regex(@"\d{1,3}(\.\d{1,3}){3}"), body);
        Assert.DoesNotMatch(new Regex("[0-9a-fA-F]*:[0-9a-fA-F]*:"), body);
    }

    private static async Task AssertPlainForbiddenAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(response.Content.Headers.ContentType);
        Assert.Null(response.Headers.CacheControl);
        Assert.Equal("Forbidden", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api/groups")]
    [InlineData("/api/ingest/message")]
    public async Task BlockedApi_ResponseUnchanged(string path)
    {
        using var host = new Host("10.0.0.9");

        await AssertPlainForbiddenAsync(await host.Client.GetAsync(path));
    }

    [Fact]
    public async Task UnderPathBase_PageExplainsAndApiUnchanged()
    {
        using var host = new Host("10.0.0.9");
        // TestServer 的 PathBase 取自 Server.BaseAddress，只改 client 的 BaseAddress 不會生效
        host.Factory.Server.BaseAddress = new Uri("http://localhost/MSLine/");
        using var client = host.Factory.Server.CreateClient();

        using var page = await client.GetAsync("");
        Assert.Contains("Viewer:AllowedClientIps", await page.Content.ReadAsStringAsync());
        await AssertPlainForbiddenAsync(await client.GetAsync("api/groups"));
        var context = await host.Factory.Server.SendAsync(c => c.Request.Path = "/api/groups");
        Assert.Equal("/MSLine", context.Request.PathBase.Value);
    }

    [Theory]
    [InlineData("Edge", "/api/edge/poll")]
    [InlineData("Edge", "/edge-admin")]
    [InlineData("EdgeProxy", "/proxy-admin/errors")]
    [InlineData("EdgeProxy", "/line/v2/bot/info")]
    public async Task BlockedNonViewerAllowlists_ResponseUnchanged(string mode, string path)
    {
        using var host = new Host("10.0.0.9", ("Deployment:Mode", mode));

        await AssertPlainForbiddenAsync(await host.Client.GetAsync(path));
    }

    /// <summary>可指定來源 IP 與部署模式的主機；被擋的請求不會碰到資料庫。</summary>
    private sealed class Host : IDisposable
    {
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"messageservice-allowlist-test-{Guid.NewGuid():N}");

        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }

        public Host(string remoteIp, params (string Key, string Value)[] settings)
        {
            Directory.CreateDirectory(_tempDir);
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("Deployment:Mode", "AllInOne");
                builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={Path.Combine(_tempDir, "messages.db")}");
                builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={Path.Combine(_tempDir, "outbox.db")}");
                builder.UseSetting("Line:ChannelSecret", "allowlist-secret");
                builder.UseSetting("Line:OutboundHere", "false");
                builder.UseSetting("Ingest:BaseUrl", "");
                builder.UseSetting("Ingest:ApiKey", "allowlist-key");
                builder.UseSetting("Heartbeat:Enabled", "false");
                builder.UseSetting("EdgeProxy:TargetBaseUrl", "http://edge-host.example");
                builder.UseSetting("EdgeAdmin:AllowPlaintextSettings", "true");
                foreach (var (key, value) in settings)
                {
                    builder.UseSetting(key, value);
                    if (key == "Deployment:Mode" && value == "Edge")
                    {
                        // Edge 的加密設定檔寫在 content root，不能落在專案目錄
                        builder.UseContentRoot(_tempDir);
                        builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
                    }
                }

                builder.ConfigureServices(services =>
                {
                    services.AddSingleton<ISettingsProtector>(new PlaintextSettingsProtector());
                    services.AddSingleton<IStartupFilter>(new FakeRemoteIpStartupFilter(IPAddress.Parse(remoteIp)));
                });
            });
            Client = Factory.CreateClient();
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
