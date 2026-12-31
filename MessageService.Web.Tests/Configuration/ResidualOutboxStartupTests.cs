using System.Collections.Concurrent;
using System.Text.Json;
using MessageService.Data;
using MessageService.Outbox;
using MessageService.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MessageService.Tests.Configuration;

// 角色從 AllInOne／Edge 切換成 Core 之後，本機佇列裡尚未送出的訊息要由 Core 送完；
// 這裡起真實 host 驗證註冊、舊格式佇列檔升級與啟動提醒。
public class ResidualOutboxStartupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"residual-outbox-{Guid.NewGuid():N}");
    private readonly CapturingLoggerProvider _logs = new();

    public ResidualOutboxStartupTests() => Directory.CreateDirectory(_dir);

    private string DbPath => Path.Combine(_dir, "messages.db");
    private string OutboxPath => Path.Combine(_dir, "queue", "outbox.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private WebApplicationFactory<Program> CreateFactory(string mode = "Core") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Deployment:Mode", mode);
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={DbPath}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={OutboxPath}");
            builder.UseSetting("Ingest:ApiKey", "test-key");
            builder.UseSetting("Line:OutboundHere", "false");
            builder.UseSetting("Heartbeat:Enabled", "false");
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(_logs));
        });

    /// <summary>建立舊格式（沒有 DeadLetteredAt 欄位、沒有唯一索引）的佇列檔並放一筆訊息。</summary>
    private void CreateLegacyOutboxWithOneMessage()
    {
        var envelope = new IngestEnvelope(
            "evt-residual", "msg-residual", "group-1", "user-1", "text", "殘留訊息", null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false, null);
        var createdAt = new DateTimeOffsetToBinaryConverter().ConvertToProvider(DateTimeOffset.UtcNow);

        Directory.CreateDirectory(Path.GetDirectoryName(OutboxPath)!);
        using var connection = new SqliteConnection($"Data Source={OutboxPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Entries (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                WebhookEventId TEXT NOT NULL,
                PayloadJson TEXT NOT NULL,
                CreatedAt INTEGER NOT NULL,
                Attempts INTEGER NOT NULL,
                NextAttemptAt INTEGER NULL,
                LastError TEXT NULL
            );
            INSERT INTO Entries (WebhookEventId, PayloadJson, CreatedAt, Attempts)
            VALUES ('evt-residual', $payload, $createdAt, 0);
            """;
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(envelope));
        command.Parameters.AddWithValue("$createdAt", createdAt);
        command.ExecuteNonQuery();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100 && !await condition(); i++)
        {
            await Task.Delay(100);
        }
    }

    private static bool HasForwarder(WebApplicationFactory<Program> factory) =>
        factory.Services.GetServices<IHostedService>().Any(s => s is OutboxForwarderService);

    private IEnumerable<string> Warnings =>
        _logs.Logs.Where(l => l.Level == LogLevel.Warning).Select(l => l.Message);

    [Fact]
    public async Task CoreMode_WithLegacyResidualOutbox_DeliversMessageAndWarnsWithCount()
    {
        CreateLegacyOutboxWithOneMessage();

        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        using var scope = factory.Services.CreateScope();
        var messages = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        await WaitUntilAsync(() => messages.GroupMessages.AnyAsync());

        var message = Assert.Single(await messages.GroupMessages.AsNoTracking().ToListAsync());
        Assert.Equal("msg-residual", message.LineMessageId);

        var outbox = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        await WaitUntilAsync(async () => !await outbox.Entries.AnyAsync());
        Assert.Empty(await outbox.Entries.AsNoTracking().ToListAsync());

        // 舊佇列檔沒有 SideEntries，要靠啟動升級步驟補建（EnsureCreated 不會動既有檔案）
        Assert.Empty(await outbox.SideEntries.AsNoTracking().ToListAsync());

        Assert.Single(Warnings, m => m.Contains("殘留") && m.Contains("1 筆"));
    }

    [Fact]
    public void CoreMode_WithoutOutboxFile_RegistersNoForwarderAndCreatesNothing()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        Assert.False(HasForwarder(factory));
        using var scope = factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<OutboxDbContext>());
        Assert.False(File.Exists(OutboxPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(OutboxPath)));
    }

    [Fact]
    public async Task CoreMode_WithOnlyDeadLetters_StartsKeepsEntryAndLogsReminder()
    {
        CreateLegacyOutboxWithOneMessage();
        OutboxSchemaUpgrader.EnsureDeadLetterColumn(
            $"Data Source={OutboxPath}", SqliteBusyTimeoutInterceptor.DefaultBusyTimeoutMs);
        using (var connection = new SqliteConnection($"Data Source={OutboxPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Entries SET DeadLetteredAt = CreatedAt";
            command.ExecuteNonQuery();
        }

        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        await WaitUntilAsync(() => Task.FromResult(Warnings.Any(m => m.Contains("dead-lettered"))));

        Assert.Contains(Warnings, m => m.Contains("1 dead-lettered"));
        Assert.DoesNotContain(Warnings, m => m.Contains("殘留"));
        using var scope = factory.Services.CreateScope();
        var outbox = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        Assert.Single(await outbox.Entries.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ViewerMode_WithResidualOutbox_LeavesItAlone()
    {
        CreateLegacyOutboxWithOneMessage();

        using var factory = CreateFactory("Viewer");
        using var client = factory.CreateClient();

        Assert.False(HasForwarder(factory));
        using var scope = factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<OutboxDbContext>());
        Assert.False(await scope.ServiceProvider.GetRequiredService<MessageDbContext>().GroupMessages.AnyAsync());
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Logs { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Logs);

        public void Dispose() { }

        private sealed class CapturingLogger(ConcurrentQueue<(LogLevel, string)> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => logs.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
