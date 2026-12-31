using System.Net;
using System.Security.Cryptography;
using System.Text;
using MessageService.Data;
using MessageService.Models;
using MessageService.Outbox;
using MessageService.Tests.TestSupport;
using MessageService.Web.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MessageService.Tests.Controllers;

/// <summary>AllInOne 主機從簽章 webhook 一路跑到資料庫：本機佇列與轉發服務都是真的。</summary>
public class UnsendEditWebhookTests : IDisposable
{
    private const string ChannelSecret = "integration-test-secret";
    private const string GroupId = "Ca56f94637c...";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"messageservice-unsend-{Guid.NewGuid():N}.db");
    private readonly string _outboxDbPath = Path.Combine(Path.GetTempPath(), $"messageservice-unsend-outbox-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public UnsendEditWebhookTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // 理由同 LineWebhookControllerTests
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:Provider", "Sqlite");
            builder.UseSetting("Line:OutboundHere", "false");
            builder.UseSetting("ConnectionStrings:Sqlite", $"Data Source={_dbPath}");
            builder.UseSetting("ConnectionStrings:Outbox", $"Data Source={_outboxDbPath}");
            builder.UseSetting("Line:ChannelSecret", ChannelSecret);
        });
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _dbPath, _outboxDbPath })
        {
            File.Delete(path);
        }
    }

    private async Task PostAsync(string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/line/webhook")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Line-Signature", Convert.ToBase64String(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(ChannelSecret), Encoding.UTF8.GetBytes(body))));
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task PostTextMessageAsync(string messageId) => PostAsync($$"""
        {"destination":"d","events":[{
            "type":"message","webhookEventId":"evt-{{messageId}}","timestamp":1462629000000,
            "source":{"type":"group","groupId":"{{GroupId}}","userId":"U1"},
            "message":{"id":"{{messageId}}","type":"text","text":"original"}
        }]}
        """);

    private async Task<GroupMessage> WaitForMessageAsync(string messageId, Func<GroupMessage, bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            using var scope = _factory.Services.CreateScope();
            var message = await scope.ServiceProvider.GetRequiredService<MessageDbContext>().GroupMessages
                .AsNoTracking()
                .SingleOrDefaultAsync(m => m.LineMessageId == messageId);
            var pending = await scope.ServiceProvider.GetRequiredService<OutboxDbContext>().SideEntries.AnyAsync();
            if (message is not null && !pending && condition(message))
            {
                return message;
            }
            await Task.Delay(50);
        }

        Assert.Fail($"訊息 {messageId} 沒有在時限內達到預期狀態，或本機佇列沒有清空。");
        return null!;
    }

    [Fact]
    public async Task Unsend_SetsUnsentAtAndKeepsOriginalText()
    {
        await PostTextMessageAsync("325708");
        await WaitForMessageAsync("325708", _ => true);

        await PostAsync(LineWebhookSamples.Unsend);

        var message = await WaitForMessageAsync("325708", m => m.UnsentAt != null);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1462629479859), message.UnsentAt);
        Assert.Equal("original", message.Text);
    }

    [Fact]
    public async Task MessageEdited_UpdatesText()
    {
        await PostTextMessageAsync("610830548529053697");
        await WaitForMessageAsync("610830548529053697", _ => true);

        await PostAsync(LineWebhookSamples.MessageEdited);

        var message = await WaitForMessageAsync("610830548529053697", m => m.EditedAt != null);
        Assert.Equal("Edited message", message.Text);
        Assert.Null(message.UnsentAt);
    }
}
