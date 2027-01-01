using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageService.Controllers;
using MessageService.Data;
using MessageService.Models;
using MessageService.Options;
using MessageService.Outbox;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace MessageService.Tests.Controllers;

// 用真實 host 驗證路由閘門、啟動驗證與 ingest API 的端到端行為——DeploymentModeConventionTests
// 只驗 convention 本身的行為，這裡驗「controller 從 application model 移除後，請求真的會
// 404、host 起得來、金鑰與 IP 白名單真的擋得住」這些依賴 MVC 路由與中介層管線內部行為的
// 最終結果（初版清 Selectors 的做法就是在這裡炸掉的）。
public class DeploymentModeTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"messageservice-mode-test-{Guid.NewGuid():N}.db");
    private readonly string _outboxPath = Path.Combine(Path.GetTempPath(), $"messageservice-mode-test-outbox-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _dbPath, _outboxPath })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private WebApplicationFactory<Program> CreateFactory(Action<IWebHostBuilder> configure, bool allowLocalhost = true)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // 不用預設的 Development 環境：ASP.NET Core 只在 Development 才自動載入 user-secrets，
            // 這台開發機的 user-secrets 存了一把真的 LINE Channel Access Token（供先前手動對真實
            // LINE bot 測試用），會在這裡把 Line:ChannelAccessToken 意外填成非空值，掩蓋掉
            // OutboundHere 驗證規則在「真的沒有設定」時應有的行為——在 CI／乾淨環境是測不出這個
            // 差異的，只有這台機器會因為殘留密鑰而silently通過。比照 MessageService.Web.Tests
            // 的 WebAppFactoryFixture 用同一招：換一個沒有對應 appsettings.*.json、user-secrets
            // 也不會觸發的環境名稱，讓 appsettings.json（值都是空字串／類別預設）成為唯一基底
            builder.UseEnvironment("Testing");
            // 這份檔案的測試關注的是路由閘門／認證／啟動驗證，不是媒體下載——OutboundHere
            // 的驗證規則本身（true 卻沒有 ChannelAccessToken 要擋啟動）已經在
            // DeploymentValidatorTests 單元測試完整覆蓋，這裡關掉它當預設值，
            // 讓不相關的測試不必每個都額外設定；真的要測 OutboundHere 交互作用時
            // 可以在 configure 裡再蓋掉這個設定（同一個 key 後設定的值會贏）
            builder.UseSetting("Line:OutboundHere", "false");
            // appsettings.Development.json 原本把這個覆寫成 Sqlite；換到 Testing 環境後
            // appsettings.json 的預設值（SqlServer，且 ConnectionStrings:SqlServer 是空字串）
            // 會生效——這份檔案的每個測試都用 Sqlite 暫存檔，沒有任何一個真的要測 SqlServer
            builder.UseSetting("Database:Provider", "Sqlite");
            // Core 站台看到佇列檔存在就會把它送完——預設指到暫存位置，避免讀到開發機殘留的 Db/outbox.db
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
            configure(builder);
            if (allowLocalhost)
            {
                builder.UseSetting("Ingest:AllowedClientIps:0", "127.0.0.1");
                builder.ConfigureServices(services =>
                    services.AddSingleton<IStartupFilter>(new FakeRemoteIpStartupFilter(IPAddress.Parse("127.0.0.1"))));
            }
        });
    }

    [Fact]
    public async Task DbMode_WebhookEndpoint_DoesNotExist()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
        });
        using var client = factory.CreateClient();

        var content = new StringContent("{\"destination\":\"d\",\"events\":[]}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/line/webhook", content);

        // 合併後：Db 模式仍掛著檢視端的 MapStaticAssets／.WithStaticAssets() 靜態資源後援
        // （{**path:file}，只接受 GET/HEAD），對任何未註冊路徑的非 GET/HEAD 請求，路由層會先判定
        // 「路徑有東西 match、但方法不對」而回 405，不會再往下探到「完全沒有 match」的 404。
        // 405 跟 404 對這裡真正要驗證的事（webhook controller 沒被路由到、簽章驗證邏輯完全沒被
        // 執行）是等價的——都不是 401，代表請求沒有走到 LineWebhookController 裡面
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"預期 404 或 405（皆代表 webhook controller 未被路由到），實際是 {response.StatusCode}");
    }

    [Fact]
    public void LineMode_WithFullConfig_StartsSuccessfully()
    {
        // Stage 2：HttpIngestSink 與 ingest API 都已實作，給齊設定後 Line 模式應該起得來
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Line");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://db-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
        }, allowLocalhost: false);

        var ex = Record.Exception(() => factory.CreateClient());

        Assert.Null(ex);
    }

    [Fact]
    public async Task LineMode_ViewerRoutes_DoNotExist()
    {
        // 合併後最重要的安全邊界：Line／Edge 主機沒有本機資料庫，檢視端的頁面與 API
        // 必須整組不存在（404），不能因為現在跟檢視端同一個行程就意外暴露出來
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Line");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://db-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
        }, allowLocalhost: false);
        using var client = factory.CreateClient();

        var homeResponse = await client.GetAsync("/");
        var groupsResponse = await client.GetAsync("/api/groups");

        Assert.Equal(HttpStatusCode.NotFound, homeResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, groupsResponse.StatusCode);
    }

    [Fact]
    public async Task AllInOneMode_ChannelPull_WebhookMessageIsStillPersisted()
    {
        // Ingest:Channel 只對 Edge 有意義：單機誤設 Pull（例如兩台併回一台時帶過來）
        // 仍要有轉發服務，否則訊息停在本機佇列、永遠不落地
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "AllInOne");
            builder.UseSetting("Ingest:Channel", "Pull");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Heartbeat:Enabled", "false");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
        });
        using var client = factory.CreateClient();

        const string body =
            "{\"destination\":\"d\",\"events\":[{\"type\":\"message\",\"webhookEventId\":\"evt-pull\"," +
            "\"timestamp\":1700000000000,\"source\":{\"type\":\"group\",\"groupId\":\"g1\",\"userId\":\"u1\"}," +
            "\"message\":{\"id\":\"msg-pull\",\"type\":\"text\",\"text\":\"hi\"}}]}";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/line/webhook")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Line-Signature", Convert.ToBase64String(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), Encoding.UTF8.GetBytes(body))));

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        for (var i = 0; i < 100 && !await dbContext.GroupMessages.AnyAsync(); i++)
        {
            await Task.Delay(100);
        }

        var message = Assert.Single(await dbContext.GroupMessages.AsNoTracking().ToListAsync());
        Assert.Equal("msg-pull", message.LineMessageId);
    }

    [Theory]
    [InlineData("Full")]
    [InlineData("Db")]
    public async Task FullOrDbMode_ViewerRoutes_Work(string mode)
    {
        // Full／Db 模式（有本機資料庫）檢視端要能正常運作；同時驗證檢視端白名單
        // （Viewer:AllowedClientIps）跟 ingest 白名單是分開的兩個設定
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", mode);
            if (mode == "Full")
            {
                builder.UseSetting("Line:ChannelSecret", "secret");
            }
            else
            {
                builder.UseSetting("Ingest:ApiKey", "correct-key");
            }
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
            builder.UseSetting("Viewer:AllowedClientIps:0", "127.0.0.1");
        });
        using var client = factory.CreateClient();

        var homeResponse = await client.GetAsync("/");
        var groupsResponse = await client.GetAsync("/api/groups");

        // 首頁走 Razor View（真的算圖顯示成不成功不是這裡的重點），只確認路由沒被
        // DeploymentModeConvention 移除即可；純 API 的 Groups 端點才嚴格驗證 200
        Assert.NotEqual(HttpStatusCode.NotFound, homeResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, groupsResponse.StatusCode);
    }

    [Fact]
    public async Task ViewerMode_IngestPath_DoesNotExist_AndIsNotGatedByIngestAllowlist()
    {
        // 階段7體檢輪抓到的真 bug：ingest 中介層（白名單＋金鑰）掛載條件原本只看
        // HasDatabaseAccess，Viewer 也在這個能力集合裡，但 Viewer 結構上永遠不會有 ingest
        // 路由（IngestApiEnabled 的推導式排除了 Viewer，不像 AllInOne/Core 是「看有沒有設金鑰」）。
        // 修正前：Viewer 主機會在啟動時印出「Ingest:AllowedClientIps is empty」的誤導性 Warning
        // （ingest 對 Viewer 根本不相關），命中 /api/ingest/* 也是被空白名單擋成 403，而不是
        // 「路由真的不存在」該有的 404/405——這裡刻意不設 Ingest:AllowedClientIps
        // （allowLocalhost:false）也不設 Ingest:ApiKey，確認中介層完全沒有掛載
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Viewer");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
            builder.UseSetting("Viewer:AllowedClientIps:0", "127.0.0.1");
            // 故意只讓「檢視端」看起來是從允許的來源打進來，Ingest:AllowedClientIps 保持完全
            // 沒設定——如果 ingest 中介層還是掛著，空白名單只會把請求擋成 403；要證明它根本
            // 沒掛載，就不能靠 ingest 白名單本身放行
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new FakeRemoteIpStartupFilter(IPAddress.Parse("127.0.0.1"))));
        }, allowLocalhost: false);
        using var client = factory.CreateClient();

        var groupsResponse = await client.GetAsync("/api/groups");
        var ingestResponse = await client.PostAsJsonAsync("/api/ingest/events-batch", new { events = Array.Empty<object>() });

        Assert.Equal(HttpStatusCode.OK, groupsResponse.StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, ingestResponse.StatusCode);
        Assert.True(
            ingestResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"預期 404 或 405（ingest 路由與中介層在 Viewer 模式下都不該存在），實際是 {ingestResponse.StatusCode}");
    }

    [Fact]
    public void LineMode_WithoutIngestConfig_FailsToStart()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Line");
            builder.UseSetting("Line:ChannelSecret", "secret");
        }, allowLocalhost: false);

        var ex = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(ex);
        Assert.Contains("Ingest:BaseUrl", ex.ToString());
    }

    [Theory]
    [InlineData("ingest")]
    [InlineData("ingest-content")]
    public async Task LineModeWithOutboundHere_NamedHttpClients_CarryApiKeyHeader(string clientName)
    {
        // 真的抓過一次的 bug：ApiContentWorkSource／ApiProfileStore 打的請求完全沒帶
        // X-Ingest-Key，全部被 IngestApiKeyMiddleware 擋成 401——起兩個真實行程互打才測出來，
        // 因為其餘測試都是直接呼叫 controller 或用 FakeHttpMessageHandler，沒有一個真的
        // 經過這裡驗證的 HttpClient 具名註冊本身。
        // 改為 DelegatingHandler 後，標頭在 SendAsync 時附加，透過發送請求給自訂 PrimaryHandler 來驗證。
        HttpRequestMessage? sentRequest = null;
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Line");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Line:OutboundHere", "true");
            builder.UseSetting("Line:ChannelAccessToken", "dummy-token");
            builder.UseSetting("Ingest:BaseUrl", "https://db-host.example");
            builder.UseSetting("Ingest:ApiKey", "the-shared-secret");
            builder.ConfigureServices(services =>
            {
                services.Configure<HttpClientFactoryOptions>(clientName, options =>
                {
                    options.HttpMessageHandlerBuilderActions.Add(b =>
                    {
                        b.PrimaryHandler = new FakeHttpMessageHandler(req =>
                        {
                            sentRequest = req;
                            return new HttpResponseMessage(HttpStatusCode.OK);
                        });
                    });
                });
            });
        }, allowLocalhost: false);

        using var scope = factory.Services.CreateScope();
        var httpClientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();
        var client = httpClientFactory.CreateClient(clientName);

        using var request = new HttpRequestMessage(HttpMethod.Get, "test");
        await client.SendAsync(request);

        Assert.NotNull(sentRequest);
        var headerValues = sentRequest!.Headers.GetValues("X-Ingest-Key");
        Assert.Equal("the-shared-secret", Assert.Single(headerValues));
    }

    [Fact]
    public async Task FullMode_WithoutIngestApiKey_IngestEndpointDoesNotExist_ButHostStartsFine()
    {
        // 預設單機部署（AllInOne，沒特別設 Ingest:ApiKey）不該意外多開一個沒人保護的寫入端點——
        // 這是 IngestApiEnabled 同時檢查「金鑰是否配置」的理由（見 DeploymentCapabilities）
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Full");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
        });
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/ingest/events", SampleEnvelope());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DbMode_IngestEvents_MissingKey_ReturnsUnauthorized()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "correct-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
        });
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/ingest/events", SampleEnvelope());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DbMode_IngestEvents_WrongKey_ReturnsUnauthorized()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "correct-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "wrong-key");

        var response = await client.PostAsJsonAsync("/api/ingest/events", SampleEnvelope());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DbMode_IngestEvents_DisallowedIp_ReturnsForbidden()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "correct-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            // 白名單只放一個跟測試用的假來源 IP 不一樣的位址——驗證 IP 檢查先於金鑰檢查生效
            builder.UseSetting("Ingest:AllowedClientIps:0", "10.0.0.1");
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new FakeRemoteIpStartupFilter(IPAddress.Parse("192.168.1.1"))));
        }, allowLocalhost: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        var response = await client.PostAsJsonAsync("/api/ingest/events", SampleEnvelope());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DbMode_IngestEvents_CorrectKeyAndAllowedIp_PersistsMessageAndReturnsOk()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "correct-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");
        var envelope = SampleEnvelope(webhookEventId: "evt-roundtrip");

        var response = await client.PostAsJsonAsync("/api/ingest/events", envelope);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var saved = await dbContext.GroupMessages.SingleAsync(m => m.WebhookEventId == "evt-roundtrip");
        Assert.Equal(envelope.LineMessageId, saved.LineMessageId);
        Assert.Equal(envelope.GroupId, saved.GroupId);
    }

    [Fact]
    public async Task DbMode_IngestEvents_DuplicateWebhookEventId_StillReturnsOk()
    {
        // IIngestSink 的契約：重複也是「成功」——呼叫端（Line 端的 HttpIngestSink）不需要
        // 分辨新寫入還是重複，只要 2xx 都代表可以把 outbox 項目刪掉
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "correct-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");
        var envelope = SampleEnvelope(webhookEventId: "evt-dup");

        var first = await client.PostAsJsonAsync("/api/ingest/events", envelope);
        var second = await client.PostAsJsonAsync("/api/ingest/events", envelope);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        Assert.Equal(1, await dbContext.GroupMessages.CountAsync(m => m.WebhookEventId == "evt-dup"));
    }

    // === POST side-events ===

    private const string SideEventBody =
        """{"kind":"unsend","webhookEventId":"evt-unsend","groupId":"G1","lineMessageId":"m1","eventTimestamp":"2026-08-17T00:00:00Z"}""";

    private WebApplicationFactory<Program> CreateSideEventFactory() =>
        CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "correct-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
        });

    private static Task<HttpResponseMessage> PostSideEventAsync(HttpClient client, string body) =>
        client.PostAsync("/api/ingest/side-events", new StringContent(body, Encoding.UTF8, "application/json"));

    [Fact]
    public async Task DbMode_SideEvents_AppliesChange_AndRedeliveryIsStillApplied()
    {
        using var factory = CreateSideEventFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");
        var submitted = await client.PostAsJsonAsync("/api/ingest/events", SampleEnvelope());
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var applied = new List<GroupMessage>();
        for (var i = 0; i < 2; i++)
        {
            var response = await PostSideEventAsync(client, SideEventBody);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("""{"result":"applied"}""", await response.Content.ReadAsStringAsync());
            applied.Add(await dbContext.GroupMessages.AsNoTracking().SingleAsync());
        }

        Assert.NotNull(applied[0].UnsentAt);
        // 重送不算新的變更，流水號不前進
        Assert.NotNull(applied[0].ChangeSeq);
        Assert.Equal(applied[0].ChangeSeq, applied[1].ChangeSeq);
    }

    [Fact]
    public async Task DbMode_SideEvents_UnknownKind_ReturnsUnsupported()
    {
        using var factory = CreateSideEventFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        var response = await PostSideEventAsync(client, SideEventBody.Replace("\"unsend\"", "\"reaction\""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"result":"unsupported"}""", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("webhookEventId")]
    [InlineData("groupId")]
    [InlineData("lineMessageId")]
    [InlineData("eventTimestamp")]
    public async Task DbMode_SideEvents_MissingField_ReturnsBadRequest(string field)
    {
        using var factory = CreateSideEventFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");
        var body = JsonNode.Parse(SideEventBody)!.AsObject();
        Assert.True(body.Remove(field));

        var response = await PostSideEventAsync(client, body.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-key")]
    public async Task DbMode_SideEvents_MissingOrWrongKey_ReturnsUnauthorized(string? key)
    {
        using var factory = CreateSideEventFactory();
        using var client = factory.CreateClient();
        if (key is not null)
        {
            client.DefaultRequestHeaders.Add("X-Ingest-Key", key);
        }

        var response = await PostSideEventAsync(client, SideEventBody);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DbMode_SideEvents_DisallowedIp_ReturnsForbidden()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "correct-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("Ingest:AllowedClientIps:0", "10.0.0.1");
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new FakeRemoteIpStartupFilter(IPAddress.Parse("192.168.1.1"))));
        }, allowLocalhost: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        var response = await PostSideEventAsync(client, SideEventBody);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ViewerMode_SideEvents_RouteDoesNotExist()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Viewer");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("Viewer:AllowedClientIps:0", "127.0.0.1");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        var response = await PostSideEventAsync(client, SideEventBody);

        Assert.True(
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"預期 404 或 405，實際是 {response.StatusCode}");
    }

    // === Stage 3：content-work／profiles 端點的真實 HTTP 整合測試 ===
    // UploadContent 直接操作 Request.Body／HttpContext.Features，沒辦法乾淨地用直接建構
    // controller 的方式單元測試（IngestControllerTests 已經測了其餘端點），這裡用真實
    // host + 真實 HTTP 往返涵蓋。

    private WebApplicationFactory<Program> CreateDbModeFactoryWithContentWork(string dbPath) =>
        CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Db");
            builder.UseSetting("Ingest:ApiKey", "correct-key");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={dbPath}");
        });

    [Fact]
    public async Task ContentWorkLifecycle_SubmitUploadThenNoLongerPending()
    {
        using var factory = CreateDbModeFactoryWithContentWork(_dbPath);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        // 先送一則帶媒體的事件，取得 ingest API 配的 ContentId（跟真實 Line 端的流程一致）
        var envelope = SampleEnvelope(webhookEventId: "evt-content-lifecycle") with { MessageType = "image", Text = null, HasContent = true };
        var submitResponse = await client.PostAsJsonAsync("/api/ingest/events", envelope);
        var submitBody = await submitResponse.Content.ReadFromJsonAsync<IngestEventResponse>();
        var contentId = submitBody!.ContentId!.Value;

        // 出現在待辦清單
        var pendingIds = await client.GetFromJsonAsync<List<long>>("/api/ingest/content-work");
        Assert.Contains(contentId, pendingIds!);

        // 單筆詳情
        var itemResponse = await client.GetAsync($"/api/ingest/content-work/{contentId}");
        Assert.Equal(HttpStatusCode.OK, itemResponse.StatusCode);
        var item = await itemResponse.Content.ReadFromJsonAsync<ContentWorkItem>();
        Assert.Equal(envelope.LineMessageId, item!.LineMessageId);
        Assert.Equal("image", item.MessageType);

        // 上傳 blob——raw body，Content-Type 標頭即內容型別
        var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0x01, 0x02, 0x03 };
        using var uploadContent = new ByteArrayContent(bytes);
        uploadContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        var uploadResponse = await client.PutAsync($"/api/ingest/content/{contentId}", uploadContent);
        Assert.Equal(HttpStatusCode.NoContent, uploadResponse.StatusCode);

        // 上傳後不再是 Pending：GET 單筆詳情要 404，且從待辦清單消失
        var afterUploadItem = await client.GetAsync($"/api/ingest/content-work/{contentId}");
        Assert.Equal(HttpStatusCode.NotFound, afterUploadItem.StatusCode);
        var pendingAfter = await client.GetFromJsonAsync<List<long>>("/api/ingest/content-work");
        Assert.DoesNotContain(contentId, pendingAfter!);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var saved = await dbContext.MessageContents.Include(c => c.Blob).SingleAsync(c => c.Id == contentId);
        Assert.Equal(DownloadStatus.Completed, saved.DownloadStatus);
        Assert.Equal(bytes, saved.Blob?.Content);
        Assert.Equal("image/jpeg", saved.ContentType);
    }

    [Fact]
    public async Task ContentWork_MarkFailed_SetsFailedStatus()
    {
        using var factory = CreateDbModeFactoryWithContentWork(_dbPath);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        var envelope = SampleEnvelope(webhookEventId: "evt-content-fail") with { MessageType = "video", Text = null, HasContent = true };
        var submitResponse = await client.PostAsJsonAsync("/api/ingest/events", envelope);
        var contentId = (await submitResponse.Content.ReadFromJsonAsync<IngestEventResponse>())!.ContentId!.Value;

        var failResponse = await client.PostAsync($"/api/ingest/content/{contentId}/failed", null);

        Assert.Equal(HttpStatusCode.NoContent, failResponse.StatusCode);
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var saved = await dbContext.MessageContents.SingleAsync(c => c.Id == contentId);
        Assert.Equal(DownloadStatus.Failed, saved.DownloadStatus);
    }

    [Fact]
    public async Task ProfileStalenessAndUpsert_RoundTripsOverRealHttp()
    {
        using var factory = CreateDbModeFactoryWithContentWork(_dbPath);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        // 從沒有任何快取資料開始，理應判定為過期（需要刷新）
        var stalenessResponse = await client.GetAsync(
            $"/api/ingest/profiles/staleness?groupId=Gprof&userId=Uprof&cutoff={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("O"))}");
        var staleness = await stalenessResponse.Content.ReadFromJsonAsync<ProfileStaleness>();
        Assert.True(staleness!.GroupStale);
        Assert.True(staleness.MemberStale);

        // upsert 群組與成員
        var groupResponse = await client.PostAsJsonAsync("/api/ingest/profiles/group",
            new GroupSummary("Gprof", "測試群組", "https://example/g.png", [1, 2, 3]));
        Assert.Equal(HttpStatusCode.NoContent, groupResponse.StatusCode);

        var memberResponse = await client.PostAsJsonAsync("/api/ingest/profiles/member",
            new MemberUpsertRequest("Gprof", new MemberProfile("Uprof", "測試成員", "https://example/u.png", [4, 5, 6])));
        Assert.Equal(HttpStatusCode.NoContent, memberResponse.StatusCode);

        // 剛更新過，用「很久以前」當 cutoff 應該判定為新鮮（不需要刷新）
        var freshResponse = await client.GetAsync(
            $"/api/ingest/profiles/staleness?groupId=Gprof&userId=Uprof&cutoff={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-7).ToString("O"))}");
        var freshStaleness = await freshResponse.Content.ReadFromJsonAsync<ProfileStaleness>();
        Assert.False(freshStaleness!.GroupStale);
        Assert.False(freshStaleness.MemberStale);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var group = await dbContext.Groups.SingleAsync(g => g.GroupId == "Gprof");
        Assert.Equal("測試群組", group.GroupName);
    }

    [Fact]
    public async Task ContentWork_ApiWorkSourceToIngestController_TransfersOwnerId()
    {
        using var factory = CreateDbModeFactoryWithContentWork(_dbPath);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        var envelope = SampleEnvelope(webhookEventId: "evt-owner-propagation") with { MessageType = "image", Text = null, HasContent = true };
        var submitResponse = await client.PostAsJsonAsync("/api/ingest/events", envelope);
        var submitBody = await submitResponse.Content.ReadFromJsonAsync<IngestEventResponse>();
        var contentId = submitBody!.ContentId!.Value;

        const string expectedOwnerId = "edge-custom-owner-42";

        var httpClientFactory = new DelegatingTestHttpClientFactory(client);
        var apiWorkSource = new ApiContentWorkSource(httpClientFactory);

        // 1. 驗證 CompleteAsync 時傳遞 ownerId
        var bytes = new byte[] { 1, 2, 3, 4 };
        await apiWorkSource.CompleteAsync(contentId, new MemoryStream(bytes), bytes.Length, "image/png", expectedOwnerId, CancellationToken.None);

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            var saved = await dbContext.MessageContents.Include(c => c.Blob).SingleAsync(c => c.Id == contentId);
            Assert.Equal(DownloadStatus.Completed, saved.DownloadStatus);
            Assert.Equal(bytes, saved.Blob?.Content);
        }

        // 2. 驗證 isStartup 回收時比對 ownerId
        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            var unexpired = DateTimeOffset.UtcNow.AddMinutes(-5);
            var saved = await dbContext.MessageContents.SingleAsync(c => c.Id == contentId);
            saved.DownloadStatus = DownloadStatus.Downloading;
            saved.ClaimedAt = unexpired;
            saved.ClaimedBy = expectedOwnerId;
            await dbContext.SaveChangesAsync();
        }

        // 用不同的 ownerId 查：不該回收
        var nonMatchingIds = await apiWorkSource.GetPendingIdsAsync(reclaimDownloading: true, startupAge: TimeSpan.FromMinutes(1), "different-owner", CancellationToken.None);
        Assert.DoesNotContain(contentId, nonMatchingIds);

        // 用相同的 ownerId 查：應該回收
        var matchingIds = await apiWorkSource.GetPendingIdsAsync(reclaimDownloading: true, startupAge: TimeSpan.FromMinutes(1), expectedOwnerId, CancellationToken.None);
        Assert.Contains(contentId, matchingIds);
    }

    private sealed class DelegatingTestHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static IngestEnvelope SampleEnvelope(string webhookEventId = "evt-1") => new(
        WebhookEventId: webhookEventId,
        LineMessageId: "m1",
        GroupId: "G1",
        UserId: "U1",
        MessageType: "text",
        Text: "hello",
        StickerId: null,
        PackageId: null,
        EventTimestamp: DateTimeOffset.UtcNow,
        ReceivedAt: DateTimeOffset.UtcNow,
        HasContent: false,
        ContentFileName: null);

    // === 作業A-step1：/api/edge/poll 閘門與端點測試 ===

    [Fact]
    public async Task EdgeMode_ChannelPush_EdgePollEndpoint_ReturnsNotFound()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Ingest:Channel", "Push");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task EdgeMode_LegacyCorePollBody_ReturnsOkWithoutSideEvents()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Ingest:Channel", "Pull");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var response = await client.PostAsync("/api/edge/poll",
            new StringContent("""{"contentWork":[],"profileWork":[]}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("sideEvents").ValueKind);
    }

    [Fact]
    public async Task EdgeMode_ChannelAuto_MissingApiKey_ReturnsNotFound()
    {
        var ingestOptions = new IngestOptions
        {
            Channel = IngestChannel.Auto,
            BaseUrl = "https://core-host.example",
            ApiKey = "temp-key"
        };

        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "temp-key");
            builder.UseSetting("Ingest:Channel", "Auto");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IOptions<IngestOptions>>(new OptionsWrapper<IngestOptions>(ingestOptions));
                services.AddSingleton<IOptionsMonitor<IngestOptions>>(new FakeOptionsMonitor<IngestOptions>(ingestOptions));
            });
        });
        using var client = factory.CreateClient();
        ingestOptions.ApiKey = "";

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task EdgeMode_ChannelAuto_MissingKeyHeader_ReturnsUnauthorized()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Ingest:Channel", "Auto");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
        });
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task EdgeMode_ChannelAuto_WrongKey_ReturnsUnauthorized()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Ingest:Channel", "Auto");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "wrong-key");

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task EdgeMode_ChannelAuto_DisallowedIp_ReturnsForbidden()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Ingest:Channel", "Auto");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
            builder.UseSetting("Ingest:AllowedClientIps:0", "10.0.0.1");
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new FakeRemoteIpStartupFilter(IPAddress.Parse("192.168.1.1"))));
        }, allowLocalhost: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task EdgeMode_ChannelAuto_CorrectKeyAndAllowedIp_ReturnsOkWithHeartbeat()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Ingest:Channel", "Auto");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(body);
        Assert.Equal("Edge", body.Role);
        Assert.Equal(Environment.MachineName, body.MachineName);
    }

    [Fact]
    public async Task EdgeMode_ChannelPull_CorrectKeyAndAllowedIp_ReturnsOkWithHeartbeat()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Ingest:Channel", "Pull");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(body);
        Assert.Equal("Edge", body.Role);
        Assert.Equal(Environment.MachineName, body.MachineName);
    }

    [Theory]
    [InlineData("AllInOne")]
    [InlineData("Core")]
    [InlineData("Viewer")]
    public async Task NonEdgeModes_EdgePollEndpoint_ReturnsNotFound(string mode)
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", mode);
            if (mode == "AllInOne")
            {
                builder.UseSetting("Line:ChannelSecret", "secret");
            }
            else if (mode == "Core")
            {
                builder.UseSetting("Ingest:ApiKey", "correct-key");
            }
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
            builder.UseSetting("Viewer:AllowedClientIps:0", "127.0.0.1");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "correct-key");

        var response = await client.PostAsync("/api/edge/poll", null);

        // AllInOne / Core / Viewer 模式未啟用 EdgePullApi，EdgeController 被 DeploymentModeConvention 移除。
        // 在 Viewer 啟用的模式下，路由層掛有靜態資源後援（只接受 GET/HEAD），未比對到 endpoint 的 POST 請求
        // 會回傳 405（MethodNotAllowed）或 404（NotFound），皆代表 EdgeController 不存在
        Assert.True(
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"預期 404 或 405（EdgeController 在 {mode} 模式下不該存在），實際是 {response.StatusCode}");
    }

    // === 作業A-step2：poll 回傳待送訊息批次與 outbox ack ===

    private WebApplicationFactory<Program> CreateEdgePullFactory(Action<IWebHostBuilder>? configure = null) =>
        CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Ingest:Channel", "Pull");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxPath}");
            builder.UseSetting("Outbox:PollIntervalSeconds", "3600");
            configure?.Invoke(builder);
        });

    private async Task<OutboxEntry> SeedOutboxEntryAsync(
        WebApplicationFactory<Program> factory,
        string webhookEventId,
        string payloadJson,
        DateTimeOffset? nextAttemptAt = null,
        DateTimeOffset? deadLetteredAt = null,
        int attempts = 0)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        var entry = new OutboxEntry
        {
            WebhookEventId = webhookEventId,
            PayloadJson = payloadJson,
            CreatedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = nextAttemptAt,
            DeadLetteredAt = deadLetteredAt,
            Attempts = attempts
        };
        dbContext.Entries.Add(entry);
        await dbContext.SaveChangesAsync();
        return entry;
    }

    [Fact]
    public async Task EdgeMode_Poll_EmptyOutbox_ReturnsEmptyMessagesList()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(body);
        Assert.NotNull(body.Messages);
        Assert.Empty(body.Messages);
    }

    [Fact]
    public async Task EdgeMode_Poll_WithThreeEntries_ReturnsThreeEntriesInIdAscendingOrder()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        await SeedOutboxEntryAsync(factory, "evt-1", "{\"msg\":1}");
        await SeedOutboxEntryAsync(factory, "evt-2", "{\"msg\":2}");
        await SeedOutboxEntryAsync(factory, "evt-3", "{\"msg\":3}");

        var response = await client.PostAsync("/api/edge/poll", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(body);
        Assert.Equal(3, body.Messages.Count);

        Assert.Equal("evt-1", body.Messages[0].WebhookEventId);
        Assert.Equal("{\"msg\":1}", body.Messages[0].PayloadJson);

        Assert.Equal("evt-2", body.Messages[1].WebhookEventId);
        Assert.Equal("{\"msg\":2}", body.Messages[1].PayloadJson);

        Assert.Equal("evt-3", body.Messages[2].WebhookEventId);
        Assert.Equal("{\"msg\":3}", body.Messages[2].PayloadJson);
    }

    [Fact]
    public async Task EdgeMode_Poll_WithoutAck_RepeatedPollReturnsSameBatch()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        await SeedOutboxEntryAsync(factory, "evt-a", "{\"msg\":\"a\"}");
        await SeedOutboxEntryAsync(factory, "evt-b", "{\"msg\":\"b\"}");

        var response1 = await client.PostAsync("/api/edge/poll", null);
        var body1 = await response1.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(body1);
        Assert.Equal(2, body1.Messages.Count);

        var response2 = await client.PostAsync("/api/edge/poll", null);
        var body2 = await response2.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(body2);
        Assert.Equal(2, body2.Messages.Count);

        Assert.Equal(body1.Messages.Select(m => m.WebhookEventId), body2.Messages.Select(m => m.WebhookEventId));
        Assert.Equal(body1.Messages.Select(m => m.PayloadJson), body2.Messages.Select(m => m.PayloadJson));
    }

    [Fact]
    public async Task EdgeMode_Poll_DoesNotModifyAttemptsOrNextAttemptAt()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var pastTime = DateTimeOffset.UtcNow.AddMinutes(-5);
        await SeedOutboxEntryAsync(factory, "evt-readonly", "{\"msg\":\"readonly\"}", nextAttemptAt: pastTime, attempts: 3);

        DateTimeOffset? initialNextAttemptAt;
        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            var initialEntry = await dbContext.Entries.AsNoTracking().SingleAsync(e => e.WebhookEventId == "evt-readonly");
            initialNextAttemptAt = initialEntry.NextAttemptAt;
        }

        var response = await client.PostAsync("/api/edge/poll", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
            var entryAfter = await dbContext.Entries.AsNoTracking().SingleAsync(e => e.WebhookEventId == "evt-readonly");

            Assert.Equal(3, entryAfter.Attempts);
            Assert.Equal(initialNextAttemptAt, entryAfter.NextAttemptAt);
        }
    }

    [Fact]
    public async Task EdgeMode_Ack_OneEntry_SubsequentPollReturnsRemainingTwo()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        await SeedOutboxEntryAsync(factory, "evt-1", "{\"msg\":1}");
        await SeedOutboxEntryAsync(factory, "evt-2", "{\"msg\":2}");
        await SeedOutboxEntryAsync(factory, "evt-3", "{\"msg\":3}");

        var ackResponse = await client.PostAsJsonAsync("/api/edge/outbox/ack", new EdgeOutboxAckRequest(["evt-2"]));
        Assert.Equal(HttpStatusCode.NoContent, ackResponse.StatusCode);

        var pollResponse = await client.PostAsync("/api/edge/poll", null);
        Assert.Equal(HttpStatusCode.OK, pollResponse.StatusCode);
        var pollBody = await pollResponse.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(pollBody);
        Assert.Equal(2, pollBody.Messages.Count);
        Assert.Equal(["evt-1", "evt-3"], pollBody.Messages.Select(m => m.WebhookEventId));
    }

    [Fact]
    public async Task EdgeMode_Ack_DuplicateAck_SecondCallSucceedsWithoutAffectingOthers()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        await SeedOutboxEntryAsync(factory, "evt-1", "{\"msg\":1}");
        await SeedOutboxEntryAsync(factory, "evt-2", "{\"msg\":2}");
        await SeedOutboxEntryAsync(factory, "evt-3", "{\"msg\":3}");

        var ack1 = await client.PostAsJsonAsync("/api/edge/outbox/ack", new EdgeOutboxAckRequest(["evt-1"]));
        Assert.Equal(HttpStatusCode.NoContent, ack1.StatusCode);

        var ack2 = await client.PostAsJsonAsync("/api/edge/outbox/ack", new EdgeOutboxAckRequest(["evt-1"]));
        Assert.Equal(HttpStatusCode.NoContent, ack2.StatusCode);

        var pollResponse = await client.PostAsync("/api/edge/poll", null);
        var pollBody = await pollResponse.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(pollBody);
        Assert.Equal(2, pollBody.Messages.Count);
        Assert.Equal(["evt-2", "evt-3"], pollBody.Messages.Select(m => m.WebhookEventId));
    }

    [Fact]
    public async Task EdgeMode_Ack_NonExistentId_ReturnsNoContent()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var ackResponse = await client.PostAsJsonAsync("/api/edge/outbox/ack", new EdgeOutboxAckRequest(["non-existent-evt"]));
        Assert.Equal(HttpStatusCode.NoContent, ackResponse.StatusCode);
    }

    [Fact]
    public async Task EdgeMode_Ack_EmptyList_ReturnsNoContent()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var ackResponse = await client.PostAsJsonAsync("/api/edge/outbox/ack", new EdgeOutboxAckRequest([]));
        Assert.Equal(HttpStatusCode.NoContent, ackResponse.StatusCode);
    }

    [Fact]
    public async Task EdgeMode_Ack_ExceedingLimit_ReturnsBadRequest()
    {
        using var factory = CreateEdgePullFactory(builder =>
        {
            builder.UseSetting("Outbox:BatchSize", "2");
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        var overLimitIds = Enumerable.Range(1, 21).Select(i => $"evt-{i}").ToList();
        var ackResponse = await client.PostAsJsonAsync("/api/edge/outbox/ack", new EdgeOutboxAckRequest(overLimitIds));

        Assert.Equal(HttpStatusCode.BadRequest, ackResponse.StatusCode);
    }

    [Fact]
    public async Task EdgeMode_Poll_DeadLetteredItem_NotIncludedInResult()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        await SeedOutboxEntryAsync(factory, "evt-normal", "{\"msg\":\"normal\"}");
        await SeedOutboxEntryAsync(factory, "evt-dead", "{\"msg\":\"dead\"}", deadLetteredAt: DateTimeOffset.UtcNow);

        var response = await client.PostAsync("/api/edge/poll", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(body);
        var item = Assert.Single(body.Messages);
        Assert.Equal("evt-normal", item.WebhookEventId);
    }

    [Fact]
    public async Task EdgeMode_Poll_ReturnsItemsRegardlessOfPushBackoff()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        await SeedOutboxEntryAsync(factory, "evt-ready", "{\"msg\":\"ready\"}");
        await SeedOutboxEntryAsync(factory, "evt-future", "{\"msg\":\"future\"}", nextAttemptAt: DateTimeOffset.UtcNow.AddMinutes(10));

        var response = await client.PostAsync("/api/edge/poll", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(body);

        // NextAttemptAt 是推送方向的退避排程。防火牆只開通 core→edge 時推送一直失敗，
        // 退避會把它推到 MaxRetryDelaySeconds（預設 300 秒）之後——拉取端若也照著過濾，
        // Core 就會有好幾分鐘查不到訊息，而訊息其實好端端躺在 outbox 裡
        Assert.Equal(
            ["evt-ready", "evt-future"],
            body.Messages.Select(m => m.WebhookEventId).Order().Reverse().ToArray());
    }

    [Fact]
    public async Task EdgeMode_Ack_MultipleIds_DeletesAllSpecifiedEntries()
    {
        using var factory = CreateEdgePullFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ingest-Key", "test-key");

        await SeedOutboxEntryAsync(factory, "evt-1", "{\"msg\":1}");
        await SeedOutboxEntryAsync(factory, "evt-2", "{\"msg\":2}");
        await SeedOutboxEntryAsync(factory, "evt-3", "{\"msg\":3}");

        var ackResponse = await client.PostAsJsonAsync("/api/edge/outbox/ack", new EdgeOutboxAckRequest(["evt-1", "evt-3"]));
        Assert.Equal(HttpStatusCode.NoContent, ackResponse.StatusCode);

        var pollResponse = await client.PostAsync("/api/edge/poll", null);
        var pollBody = await pollResponse.Content.ReadFromJsonAsync<EdgePollResponse>();
        Assert.NotNull(pollBody);
        var item = Assert.Single(pollBody.Messages);
        Assert.Equal("evt-2", item.WebhookEventId);
    }

    // === EdgeProxy 模式整合測試 ===

    [Fact]
    public async Task EdgeProxyMode_WithTargetBaseUrl_StartsSuccessfully_AndResponds()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "EdgeProxy");
            builder.UseSetting("EdgeProxy:TargetBaseUrl", "http://192.0.2.10/MSLine");
        }, allowLocalhost: false);

        var ex = Record.Exception(() => factory.CreateClient());
        Assert.Null(ex);

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void EdgeProxyMode_EdgeOnlyServices_AreNotRegisteredAtAll()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "EdgeProxy");
            builder.UseSetting("EdgeProxy:TargetBaseUrl", "http://192.0.2.10/MSLine");
        }, allowLocalhost: false);

        // 直接斷言「沒註冊」而不是「解析得到」：EdgeProxy 若掉進為 Edge 寫的註冊分支，
        // 這些服務會被註冊、然後在背景服務第一次用到時才解析失敗（相依的 EdgeChannelState
        // 只在 ReceivesWebhook 時註冊）。那種失敗不會擋啟動、只會每個心跳週期噴一次例外，
        // 「host 起得來」這種斷言完全抓不到，必須從註冊表本身查
        using var scope = factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<IHeartbeatReporter>());
        Assert.Null(scope.ServiceProvider.GetService<IIngestSink>());
        Assert.Null(scope.ServiceProvider.GetService<IContentWorkSource>());
        Assert.Null(scope.ServiceProvider.GetService<IProfileStore>());
        Assert.Null(scope.ServiceProvider.GetService<MessageService.Outbox.OutboxDbContext>());
    }

    [Fact]
    public async Task EdgeProxyMode_Endpoints_ReturnNotFound()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "EdgeProxy");
            builder.UseSetting("EdgeProxy:TargetBaseUrl", "http://192.0.2.10/MSLine");
        }, allowLocalhost: false);

        using var client = factory.CreateClient();

        var ingestResponse = await client.PostAsJsonAsync("/api/ingest/events", SampleEnvelope());
        Assert.Equal(HttpStatusCode.NotFound, ingestResponse.StatusCode);

        var pollResponse = await client.PostAsync("/api/edge/poll", null);
        Assert.Equal(HttpStatusCode.NotFound, pollResponse.StatusCode);

        var homeResponse = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.NotFound, homeResponse.StatusCode);
    }

    [Fact]
    public void EdgeProxyMode_HostedServices_DoNotIncludeBackgroundWorkers()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "EdgeProxy");
            builder.UseSetting("EdgeProxy:TargetBaseUrl", "http://192.0.2.10/MSLine");
        }, allowLocalhost: false);

        using var scope = factory.Services.CreateScope();
        var hostedServices = scope.ServiceProvider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList();
        var hostedServiceTypes = hostedServices.Select(s => s.GetType().Name).ToHashSet();

        Assert.DoesNotContain("HeartbeatService", hostedServiceTypes);
        Assert.DoesNotContain("OutboxForwarderService", hostedServiceTypes);
        Assert.DoesNotContain("EdgePullService", hostedServiceTypes);
        Assert.DoesNotContain("ContentDownloadService", hostedServiceTypes);
        Assert.DoesNotContain("ProfileRefreshService", hostedServiceTypes);
        Assert.DoesNotContain("RetentionCleanupService", hostedServiceTypes);
    }

    [Fact]
    public void EdgeProxyMode_NamedHttpClient_ConfiguredCorrectly()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "EdgeProxy");
            builder.UseSetting("EdgeProxy:TargetBaseUrl", "http://edge-host.example/MSLine");
            builder.UseSetting("EdgeProxy:TimeoutSeconds", "15");
        }, allowLocalhost: false);

        using var scope = factory.Services.CreateScope();
        var httpClientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();
        var client = httpClientFactory.CreateClient(EdgeProxyOptions.HttpClientName);

        Assert.NotNull(client.BaseAddress);
        Assert.Equal("http://edge-host.example/MSLine/", client.BaseAddress.ToString());
        Assert.Equal(TimeSpan.FromSeconds(15), client.Timeout);
    }

    [Fact]
    public void EdgeMode_LineHttpClients_WhenDirect_BaseAddressIsNull()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Line:ChannelAccessToken", "token");
            builder.UseSetting("Line:OutboundHere", "true");
            builder.UseSetting("Line:OutboundVia", "Direct");
        }, allowLocalhost: false);

        using var scope = factory.Services.CreateScope();
        var httpClientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();

        var contentClient = httpClientFactory.CreateClient(LineContentClient.HttpClientName);
        var stickerClient = httpClientFactory.CreateClient(LineContentClient.StickerHttpClientName);
        var profileClient = httpClientFactory.CreateClient(LineProfileClient.HttpClientName);

        Assert.Null(contentClient.BaseAddress);
        Assert.Null(stickerClient.BaseAddress);
        Assert.Null(profileClient.BaseAddress);
    }

    [Fact]
    public void EdgeMode_LineHttpClients_WhenEdgeProxy_BaseAddressPointsToProxy()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Edge");
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Line:ChannelAccessToken", "token");
            builder.UseSetting("Line:OutboundHere", "true");
            builder.UseSetting("Line:OutboundVia", "EdgeProxy");
            builder.UseSetting("Line:OutboundProxyBaseUrl", "http://192.0.2.10/MSLine");
        }, allowLocalhost: false);

        using var scope = factory.Services.CreateScope();
        var httpClientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();

        var contentClient = httpClientFactory.CreateClient(LineContentClient.HttpClientName);
        var stickerClient = httpClientFactory.CreateClient(LineContentClient.StickerHttpClientName);
        var profileClient = httpClientFactory.CreateClient(LineProfileClient.HttpClientName);

        Assert.Equal("http://192.0.2.10/MSLine/line/data/", contentClient.BaseAddress?.ToString());
        Assert.Equal("http://192.0.2.10/MSLine/line/sticker/", stickerClient.BaseAddress?.ToString());
        Assert.Equal("http://192.0.2.10/MSLine/line/api/", profileClient.BaseAddress?.ToString());
    }

    [Theory]
    [InlineData("AllInOne", "Auto", true)]
    [InlineData("Edge", "Auto", true)]
    [InlineData("Edge", "Pull", false)]
    public void SideEntryComponents_FollowOutboxRoles(string mode, string channel, bool hasForwarder)
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", mode);
            builder.UseSetting("Ingest:Channel", channel);
            builder.UseSetting("Ingest:BaseUrl", "https://core-host.example");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Line:ChannelSecret", "secret");
            builder.UseSetting("Heartbeat:Enabled", "false");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("EdgeAdmin:AllowPlaintextSettings", "true");
        });

        Assert.NotNull(factory.Services.GetService<SideEntryBacklogMonitor>());
        Assert.Equal(hasForwarder, factory.Services.GetService<SideEntryForwarder>() is not null);
    }

    [Fact]
    public void SideEntryComponents_CoreWithoutOutboxFile_AreNotRegistered()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Core");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Heartbeat:Enabled", "false");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
        });

        Assert.Null(factory.Services.GetService<SideEntryBacklogMonitor>());
        Assert.Null(factory.Services.GetService<SideEntryForwarder>());
    }
}
