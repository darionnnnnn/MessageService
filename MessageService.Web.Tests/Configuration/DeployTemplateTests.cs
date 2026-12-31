using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageService.Web.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace MessageService.Web.Tests.Configuration;

/// <summary>deploy/ 的五份樣板：只留必填與防呆用的鍵、原樣啟動會說出該填什麼、填好就能用。</summary>
public sealed class DeployTemplateTests : IDisposable
{
    private static readonly JsonDocumentOptions JsonWithComments = new() { CommentHandling = JsonCommentHandling.Skip };

    private readonly string _siteDir = Path.Combine(Path.GetTempPath(), $"messageservice-template-{Guid.NewGuid():N}");

    public DeployTemplateTests()
    {
        Directory.CreateDirectory(_siteDir);
        File.WriteAllText(Path.Combine(_siteDir, "appsettings.json"),
            RepositoryFiles.ReadAllText("MessageService.Web", "appsettings.json"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_siteDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("AllInOne", "Line:ChannelSecret", "Line:ChannelAccessToken", "Viewer:AllowedClientIps")]
    [InlineData("Edge", "Deployment:Mode", "Line:ChannelSecret", "Line:ChannelAccessToken", "Ingest:BaseUrl", "Ingest:ApiKey")]
    [InlineData("Core", "Ingest:ApiKey", "Ingest:AllowedClientIps", "Viewer:AllowedClientIps")]
    [InlineData("Viewer", "Database:Provider", "Database:AutoMigrate", "ConnectionStrings:SqlServer", "Viewer:AllowedClientIps")]
    [InlineData("EdgeProxy", "EdgeProxy:TargetBaseUrl")]
    public void Template_HasExactlyTheseKeys(string mode, params string[] expectedKeys)
    {
        Assert.Equal(expectedKeys, LeafKeys(ReadTemplate(mode)));
    }

    [Theory]
    [InlineData("AllInOne", "Line:ChannelSecret", "Line:ChannelAccessToken")]
    [InlineData("Edge", "Line:ChannelSecret", "Line:ChannelAccessToken", "Ingest:BaseUrl", "Ingest:ApiKey")]
    [InlineData("Core", "Ingest:ApiKey")]
    [InlineData("Viewer", "ConnectionStrings:SqlServer")]
    [InlineData("EdgeProxy", "EdgeProxy:TargetBaseUrl")]
    public void UnfilledTemplate_FailsStartupAndNamesEveryKeyToFill(string mode, params string[] keysToFill)
    {
        WriteSiteSettings(mode, ReadTemplate(mode));
        using var factory = CreateFactory();

        var message = Assert.ThrowsAny<Exception>(() => factory.CreateClient()).ToString();

        Assert.All(keysToFill, key => Assert.Contains(key, message));
    }

    [Theory]
    [InlineData("AllInOne")]
    [InlineData("Edge")]
    [InlineData("Core")]
    [InlineData("Viewer")]
    [InlineData("EdgeProxy")]
    public async Task FilledTemplate_StartsAndIsHealthy(string mode)
    {
        WriteSiteSettings(mode, Fill(ReadTemplate(mode)));
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task CoreTemplate_ViewerAllowlistLeftEmpty_BlocksViewer()
    {
        // 三台拓撲的 Core 只把檢視端白名單留空，不另外寫 Viewer:Enabled=false
        WriteSiteSettings("Core", Fill(ReadTemplate("Core")));
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/groups")).StatusCode);
    }

    private static JsonObject ReadTemplate(string mode) =>
        JsonNode.Parse(RepositoryFiles.ReadAllText("deploy", $"appsettings.Production.{mode}.json"),
            documentOptions: JsonWithComments)!.AsObject();

    private static IEnumerable<string> LeafKeys(JsonObject node, string prefix = "") =>
        node.SelectMany(pair => pair.Value is JsonObject child
            ? LeafKeys(child, $"{prefix}{pair.Key}:")
            : [prefix + pair.Key]);

    /// <summary>空字串的欄位填上測試值；白名單維持空的。</summary>
    private static JsonObject Fill(JsonObject template)
    {
        var values = new Dictionary<string, string>
        {
            ["Line:ChannelSecret"] = "template-secret",
            ["Line:ChannelAccessToken"] = "template-token",
            ["Ingest:BaseUrl"] = "https://core-host.example/",
            ["Ingest:ApiKey"] = "template-key",
            ["ConnectionStrings:SqlServer"] = "Server=sql-host.example;Database=MessageService;Connect Timeout=1",
            ["EdgeProxy:TargetBaseUrl"] = "http://edge-host.example/MSLine",
        };
        foreach (var key in LeafKeys(template).ToList())
        {
            var path = key.Split(':');
            var section = template[path[0]]!.AsObject();
            if (section[path[1]] is JsonValue value && value.TryGetValue<string>(out var text) && text == "")
            {
                section[path[1]] = values[key];
            }
        }
        return template;
    }

    private void WriteSiteSettings(string mode, JsonObject settings) =>
        File.WriteAllText(Path.Combine(_siteDir, $"appsettings.Production.{mode}.json"), settings.ToJsonString());

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseContentRoot(_siteDir);
            // 沒有 Windows 加密功能的主機上，Edge 會先為了別的原因啟動失敗，看起來像有擋到
            builder.UseSetting("EdgeAdmin:AllowPlaintextSettings", "true");
            builder.UseSetting("Heartbeat:Enabled", "false");
        });
}
