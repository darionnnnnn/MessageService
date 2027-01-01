using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using MessageService.Data;
using MessageService.Models;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using MessageService.Web.Dtos;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MessageService.Web.Tests.SqlServer;

/// <summary>真 SQL Server 上的端到端行為。其他測試全部跑在 SQLite 上，provider 差異（migration 指令、
/// 權限、型別）只有這裡抓得到——凡是規劃裡環境標 CI 的案例都要寫在這個類別，CI 只跑這一個。
/// 每個案例用自己的資料庫，結束時刪除。</summary>
public class SqlServerIntegrationTests : IDisposable
{
    private const string ChannelSecret = "sqlserver-integration-secret";
    private const string GroupId = "G-SQLSERVER";

    private readonly string _databaseName = $"MessageServiceTest_{Guid.NewGuid():N}";
    private readonly string _tempDirectory =
        Directory.CreateTempSubdirectory("messageservice-sqlserver-test-").FullName;
    private readonly List<string> _logins = [];

    private string ConnectionString => WithDatabase(_databaseName);

    [SqlServerFact]
    public async Task EmptyDatabase_AllInOne_MigratesAndStoresWebhookMessage()
    {
        using var factory = CreateAllInOne();
        using var client = factory.CreateClient();

        await SendTextMessageAsync(client, "evt-1", "m-1", "第一則訊息");
        await WaitForMessageAsync("evt-1");

        // 救援模式會讓以上全部成功但寫進本機 SQLite，所以這個斷言不能省
        var status = await client.GetFromJsonAsync<DatabaseStatusDto>("/api/settings/database-status");
        Assert.False(status!.SqliteFallbackActive, status.SqliteFallbackReason);
        Assert.Equal("SqlServer", status.EffectiveProvider);

        await using var dbContext = CreateDbContext();
        Assert.Equal(
            dbContext.Database.GetMigrations(),
            await dbContext.Database.GetAppliedMigrationsAsync());
    }

    [SqlServerFact]
    public async Task ExistingSettingsRow_SurvivesIdentityRemoval()
    {
        await using var dbContext = CreateDbContext();
        var migrator = dbContext.GetService<IMigrator>();
        var migrations = dbContext.Database.GetMigrations().ToList();
        var identityRemoval = migrations.FindIndex(m => m.EndsWith("_ViewerSettingsFixedSingletonId", StringComparison.Ordinal));

        await migrator.MigrateAsync(migrations[identityRemoval - 1]);
        // 那一列由前一個 migration 自己種下，這裡改成非預設值，才看得出內容有沒有被保留
        Assert.Equal(1, await dbContext.Database.ExecuteSqlRawAsync(
            "UPDATE ViewerSettings SET NameDisplayMode = N'CustomAlias'"));

        // 停在這一步就檢查：後面的 DefaultNameDisplayModeOriginal 會重設這個欄位，升到最新就看不出來了
        await migrator.MigrateAsync(migrations[identityRemoval]);
        Assert.Equal(
            ["CustomAlias"],
            await dbContext.Database.SqlQueryRaw<string>("SELECT NameDisplayMode AS Value FROM ViewerSettings").ToListAsync());

        await migrator.MigrateAsync();
        var settings = Assert.Single(await dbContext.ViewerSettings.AsNoTracking().ToListAsync());
        Assert.Equal(ViewerSettings.SingletonId, settings.Id);
    }

    [SqlServerFact]
    public async Task MessageChanges_UpgradeFromPreviousVersion_KeepsMessages()
    {
        await using var dbContext = CreateDbContext();
        var migrator = dbContext.GetService<IMigrator>();
        var migrations = dbContext.Database.GetMigrations().ToList();
        var messageChanges = migrations.FindIndex(m => m.EndsWith("_AddMessageChanges", StringComparison.Ordinal));

        await migrator.MigrateAsync(migrations[messageChanges - 1]);
        await dbContext.Database.ExecuteSqlRawAsync("""
            INSERT INTO GroupMessages (WebhookEventId, LineMessageId, GroupId, MessageType, Text, EventTimestamp, ReceivedAt)
            VALUES (N'evt-old', N'line-old', N'G-OLD', N'text', N'升級前的訊息', '2026-08-17T00:00:00+08:00', '2026-08-17T00:00:01+08:00')
            """);
        await migrator.MigrateAsync();

        var message = Assert.Single(await dbContext.GroupMessages.AsNoTracking().ToListAsync());
        Assert.Equal("升級前的訊息", message.Text);
        Assert.Equal(new DateTimeOffset(2026, 8, 17, 0, 0, 0, TimeSpan.FromHours(8)), message.EventTimestamp);
        Assert.Null(message.UnsentAt);
        Assert.Null(message.EditedAt);
        Assert.Null(message.ChangeSeq);
        Assert.Empty(await dbContext.PendingMessageChanges.ToListAsync());
    }

    [SqlServerFact]
    public async Task MessageChanges_UnsendBeforeOrAfterMessage_SameResultAndChangeSeqIncreases()
    {
        await using var dbContext = CreateDbContext();
        await dbContext.Database.MigrateAsync();
        var applier = CreateApplier(dbContext);
        var sink = new DirectIngestSink(dbContext, applier, NullLogger<DirectIngestSink>.Instance);
        var unsentAt = new DateTimeOffset(2026, 8, 17, 1, 0, 0, TimeSpan.Zero);
        SideEvent Unsend(string lineMessageId) =>
            new(SideEvent.UnsendKind, $"unsend-{lineMessageId}", GroupId, lineMessageId, unsentAt, null);

        // 原訊息先到
        await sink.SubmitAsync(Envelope("m-message-first"), CancellationToken.None);
        await applier.SubmitAsync(Unsend("m-message-first"), CancellationToken.None);
        // 收回先到
        await applier.SubmitAsync(Unsend("m-unsend-first"), CancellationToken.None);
        Assert.Equal(1, await dbContext.PendingMessageChanges.CountAsync());
        await sink.SubmitAsync(Envelope("m-unsend-first"), CancellationToken.None);

        var messages = await dbContext.GroupMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(2, messages.Count);
        Assert.All(messages, m =>
        {
            Assert.Equal(unsentAt, m.UnsentAt);
            Assert.Equal("原本的文字", m.Text);
        });
        Assert.True(messages[0].ChangeSeq > 0 && messages[1].ChangeSeq > messages[0].ChangeSeq);
        Assert.Empty(await dbContext.PendingMessageChanges.ToListAsync());
    }

    [SqlServerFact]
    public async Task MessageChanges_Edit_UpdatesTextAndSkipsOlderEdit()
    {
        await using var dbContext = CreateDbContext();
        await dbContext.Database.MigrateAsync();
        var applier = CreateApplier(dbContext);
        var sink = new DirectIngestSink(dbContext, applier, NullLogger<DirectIngestSink>.Instance);
        var editedAt = new DateTimeOffset(2026, 8, 17, 1, 0, 0, TimeSpan.Zero);
        SideEvent Edit(string text, DateTimeOffset timestamp) =>
            new(SideEvent.EditKind, $"edit-{timestamp:O}", GroupId, "m-edit", timestamp, text);

        await sink.SubmitAsync(Envelope("m-edit"), CancellationToken.None);
        await applier.SubmitAsync(Edit("編輯後的文字", editedAt), CancellationToken.None);
        await applier.SubmitAsync(Edit("較舊的文字", editedAt.AddMinutes(-1)), CancellationToken.None);

        var message = Assert.Single(await dbContext.GroupMessages.AsNoTracking().ToListAsync());
        Assert.Equal("編輯後的文字", message.Text);
        Assert.Equal(editedAt, message.EditedAt);
        Assert.NotNull(message.ChangeSeq);
        Assert.Empty(await dbContext.PendingMessageChanges.ToListAsync());
    }

    [SqlServerFact]
    public async Task MessageChanges_ChangesEndpoint_ReturnsInChangeSeqOrderWithCursor()
    {
        using var factory = CreateAllInOne();
        using var client = factory.CreateClient();
        await SendTextMessageAsync(client, "evt-c1", "m-c1", "第一則");
        await SendTextMessageAsync(client, "evt-c2", "m-c2", "第二則");
        await WaitForMessageAsync("evt-c1");
        await WaitForMessageAsync("evt-c2");

        await using var dbContext = CreateDbContext();
        var applier = CreateApplier(dbContext);
        var now = DateTimeOffset.UtcNow;
        // 先收回後面那則、再編輯前面那則：順序要跟著流水號，不是訊息編號
        await applier.SubmitAsync(
            new(SideEvent.UnsendKind, "change-1", GroupId, "m-c2", now, null), CancellationToken.None);
        await applier.SubmitAsync(
            new(SideEvent.EditKind, "change-2", GroupId, "m-c1", now, "編輯後"), CancellationToken.None);

        var url = $"/api/groups/{GroupId}/messages/changes";
        var changes = await client.GetFromJsonAsync<MessageChangesDto>($"{url}?since=0");
        Assert.Equal(["第二則", "編輯後"], changes!.Messages.Select(m => m.Text));
        Assert.Equal([(true, false), (false, true)], changes.Messages.Select(m => (m.IsUnsent, m.IsEdited)));
        var latest = await dbContext.GroupMessages
            .Where(m => m.LineMessageId == "m-c1").Select(m => m.ChangeSeq).SingleAsync();
        Assert.NotNull(latest);
        Assert.Equal(latest, changes.ChangeCursor);

        var next = await client.GetFromJsonAsync<MessageChangesDto>($"{url}?since={changes.ChangeCursor}");
        Assert.Equal("編輯後", Assert.Single(next!.Messages).Text);
        Assert.Equal(latest, next.ChangeCursor);

        var page = await client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages");
        Assert.Equal(latest, page!.ChangeCursor);
    }

    private static MessageChangeApplier CreateApplier(MessageDbContext dbContext) =>
        new(dbContext, TimeProvider.System, NullLogger<MessageChangeApplier>.Instance);

    private static IngestEnvelope Envelope(string lineMessageId) =>
        new($"evt-{lineMessageId}", lineMessageId, GroupId, "U-SQLSERVER", "text", "原本的文字", null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false, null);

    [SqlServerFact]
    public async Task MigrateDownThenUp_BothSucceed()
    {
        await using var dbContext = CreateDbContext();
        var migrator = dbContext.GetService<IMigrator>();

        await migrator.MigrateAsync();
        await migrator.MigrateAsync(Migration.InitialDatabase);
        Assert.Empty(await dbContext.Database.GetAppliedMigrationsAsync());

        await migrator.MigrateAsync();
        Assert.Empty(await dbContext.Database.GetPendingMigrationsAsync());
    }

    [SqlServerFact]
    public Task SeparateViewer_WithReaderWriterRolesOnly_CanReadAndManage() =>
        VerifySeparateViewerAsync(encryptionKey: null);

    [SqlServerFact]
    public Task SeparateViewer_WithEncryption_ReadsPlaintext() =>
        VerifySeparateViewerAsync(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

    private async Task VerifySeparateViewerAsync(string? encryptionKey)
    {
        using var allInOne = CreateAllInOne(encryptionKey);
        using var allInOneClient = allInOne.CreateClient();
        await SendTextMessageAsync(allInOneClient, "evt-viewer", "m-viewer", "給檢視端看的訊息");
        await WaitForMessageAsync("evt-viewer");

        // 先確認加密真的有作用，否則「檢視端看到明文」證明不了金鑰有對上
        await using (var raw = CreateDbContext())
        {
            var storedText = await raw.Database.SqlQueryRaw<string>("SELECT Text AS Value FROM GroupMessages").SingleAsync();
            Assert.Equal(encryptionKey is not null, storedText != "給檢視端看的訊息");
        }

        // 跟 deploy/appsettings.Production.Viewer.json 註解寫的一樣：只給讀寫兩個角色，沒有 DDL 權限
        var viewerConnectionString = await CreateReaderWriterLoginAsync();
        using var viewer = CreateHost(builder =>
        {
            builder.UseSetting("Deployment:Mode", "Viewer");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("ConnectionStrings:SqlServer", viewerConnectionString);
            UseEncryption(builder, encryptionKey);
        });
        using var viewerClient = viewer.CreateClient();

        var page = await viewerClient.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages");
        Assert.Equal("給檢視端看的訊息", Assert.Single(page!.Messages).Text);

        var created = await viewerClient.PostAsJsonAsync(
            "/api/settings/rules",
            new { Kind = "HighlightKeyword", Keyword = "訊息", ApplyToAllGroups = false, GroupIds = new[] { GroupId } });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        // 拿掉 Viewer 時改由原機檢視：原機一直看得到同一份資料
        var pageOnAllInOne = await allInOneClient.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages");
        Assert.Equal("給檢視端看的訊息", Assert.Single(pageOnAllInOne!.Messages).Text);

        var deleted = await viewerClient.DeleteAsync($"/api/groups/{GroupId}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        await using var dbContext = CreateDbContext();
        Assert.Empty(await dbContext.GroupMessages.ToListAsync());
    }

    private WebApplicationFactory<Program> CreateAllInOne(string? encryptionKey = null) =>
        CreateHost(builder =>
        {
            builder.UseSetting("Deployment:Mode", "AllInOne");
            builder.UseSetting("Line:ChannelSecret", ChannelSecret);
            builder.UseSetting("Line:OutboundHere", "false");
            builder.UseSetting("ConnectionStrings:SqlServer", ConnectionString);
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={Path.Combine(_tempDirectory, "fallback.db")}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={Path.Combine(_tempDirectory, "outbox.db")}");
            UseEncryption(builder, encryptionKey);
        });

    private static WebApplicationFactory<Program> CreateHost(Action<IWebHostBuilder> configure) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "SqlServer");
            builder.UseSetting("Heartbeat:Enabled", "false");
            builder.UseSetting("Viewer:AllowedClientIps:0", "127.0.0.1");
            configure(builder);
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new FakeRemoteIpStartupFilter(IPAddress.Loopback)));
        });

    private static void UseEncryption(IWebHostBuilder builder, string? key)
    {
        if (key is null)
        {
            return;
        }

        builder.UseSetting("Encryption:Enabled", "true");
        builder.UseSetting("Encryption:Key", key);
    }

    private static async Task SendTextMessageAsync(HttpClient client, string webhookEventId, string messageId, string text)
    {
        var body = $$"""
            {"destination":"d","events":[{
                "type":"message",
                "webhookEventId":"{{webhookEventId}}",
                "timestamp":{{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}},
                "source":{"type":"group","groupId":"{{GroupId}}","userId":"U-SQLSERVER"},
                "message":{"id":"{{messageId}}","type":"text","text":"{{text}}"}
            }]}
            """;
        var signature = Convert.ToBase64String(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(ChannelSecret), Encoding.UTF8.GetBytes(body)));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/line/webhook")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Line-Signature", signature);

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task WaitForMessageAsync(string webhookEventId)
    {
        await using var dbContext = CreateDbContext();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await dbContext.GroupMessages.AnyAsync(m => m.WebhookEventId == webhookEventId))
        {
            Assert.True(DateTime.UtcNow < deadline, $"等不到 {webhookEventId} 寫入 SQL Server。");
            await Task.Delay(100);
        }
    }

    private async Task<string> CreateReaderWriterLoginAsync()
    {
        var login = $"viewer_{Guid.NewGuid():N}";
        var password = $"Aa1!{Guid.NewGuid():N}";
        await ExecuteAsync(WithDatabase("master"), $"CREATE LOGIN [{login}] WITH PASSWORD = '{password}'");
        _logins.Add(login);
        await ExecuteAsync(ConnectionString,
            $"CREATE USER [{login}] FOR LOGIN [{login}]; " +
            $"ALTER ROLE db_datareader ADD MEMBER [{login}]; ALTER ROLE db_datawriter ADD MEMBER [{login}];");

        return new SqlConnectionStringBuilder(ConnectionString)
        {
            IntegratedSecurity = false,
            UserID = login,
            Password = password
        }.ConnectionString;
    }

    private SqlServerMessageDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<SqlServerMessageDbContext>().UseSqlServer(ConnectionString).Options);

    private static string WithDatabase(string database) =>
        new SqlConnectionStringBuilder(SqlServerFactAttribute.ServerConnectionString) { InitialCatalog = database }
            .ConnectionString;

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        // 案例被略過時 xunit 仍會建立並釋放這個類別，沒有連線字串就只清暫存資料夾
        if (SqlServerFactAttribute.ServerConnectionString is not null)
        {
            SqlConnection.ClearAllPools();
            using (var dbContext = CreateDbContext())
            {
                dbContext.Database.EnsureDeleted();
            }

            foreach (var login in _logins)
            {
                ExecuteAsync(WithDatabase("master"), $"DROP LOGIN [{login}]").GetAwaiter().GetResult();
            }
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(_tempDirectory, recursive: true);
    }
}
