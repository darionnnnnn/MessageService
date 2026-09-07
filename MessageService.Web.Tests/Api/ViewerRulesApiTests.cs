using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using MessageService.Data;
using MessageService.Models;
using MessageService.Web.Dtos;
using MessageService.Web.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MessageService.Web.Tests.Api;

public class ViewerRulesApiTests : IDisposable
{
    private readonly WebAppFactoryFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task CreateRule_HighlightKeyword_SucceedsAndListIncludesIt()
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "VIP", null, true, null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(created);
        Assert.Equal(ViewerRuleKind.HighlightKeyword, created.Kind);
        Assert.Equal("VIP", created.Keyword);
        Assert.Null(created.UserId);
        Assert.True(created.ApplyToAllGroups);
        Assert.Empty(created.GroupIds);
        Assert.Null(created.DisplayName);
        Assert.Null(created.GroupName);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.Equal(created.Id, found.Id);
        Assert.Equal(ViewerRuleKind.HighlightKeyword, found.Kind);
        Assert.Equal("VIP", found.Keyword);
        Assert.True(found.ApplyToAllGroups);
        Assert.Empty(found.GroupIds);
    }

    [Fact]
    public async Task CreateRule_HighlightUser_SucceedsAndListIncludesIt()
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", true, null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(created);
        Assert.Equal(ViewerRuleKind.HighlightUser, created.Kind);
        Assert.Null(created.Keyword);
        Assert.Equal("U1", created.UserId);
        Assert.True(created.ApplyToAllGroups);
        Assert.Empty(created.GroupIds);
        Assert.Equal("U1", created.DisplayName);
        Assert.Null(created.GroupName);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.Equal(created.Id, found.Id);
        Assert.Equal(ViewerRuleKind.HighlightUser, found.Kind);
        Assert.Equal("U1", found.UserId);
        Assert.True(found.ApplyToAllGroups);
        Assert.Equal("U1", found.DisplayName);
    }

    [Fact]
    public async Task CreateRule_MergeKeyword_SucceedsAndListIncludesIt()
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.MergeKeyword, "同主旨", null, true, null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(created);
        Assert.Equal(ViewerRuleKind.MergeKeyword, created.Kind);
        Assert.Equal("同主旨", created.Keyword);
        Assert.Null(created.UserId);
        Assert.True(created.ApplyToAllGroups);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.Equal(created.Id, found.Id);
        Assert.Equal(ViewerRuleKind.MergeKeyword, found.Kind);
        Assert.Equal("同主旨", found.Keyword);
    }

    [Fact]
    public async Task CreateRule_HideKeyword_SucceedsAndListIncludesIt()
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HideKeyword, "廣告", null, true, null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(created);
        Assert.Equal(ViewerRuleKind.HideKeyword, created.Kind);
        Assert.Equal("廣告", created.Keyword);
        Assert.Null(created.UserId);
        Assert.True(created.ApplyToAllGroups);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.Equal(created.Id, found.Id);
        Assert.Equal(ViewerRuleKind.HideKeyword, found.Kind);
        Assert.Equal("廣告", found.Keyword);
    }

    [Fact]
    public async Task CreateRule_HideUser_SucceedsAndListIncludesIt()
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HideUser, null, "U_SPAM", true, null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(created);
        Assert.Equal(ViewerRuleKind.HideUser, created.Kind);
        Assert.Equal("U_SPAM", created.UserId);
        Assert.Null(created.Keyword);
        Assert.True(created.ApplyToAllGroups);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.Equal(created.Id, found.Id);
        Assert.Equal(ViewerRuleKind.HideUser, found.Kind);
        Assert.Equal("U_SPAM", found.UserId);
    }

    [Fact]
    public async Task CreateRule_KeywordWithGroupScope_StoresGroupIds()
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "緊急", null, false, ["G1", "G2"]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(created);
        Assert.False(created.ApplyToAllGroups);
        Assert.Equal(["G1", "G2"], created.GroupIds.OrderBy(g => g));

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.False(found.ApplyToAllGroups);
        Assert.Equal(["G1", "G2"], found.GroupIds.OrderBy(g => g));
    }

    [Fact]
    public async Task CreateRule_UserWithSpecifiedGroupId_ReturnsGroupNameAndDisplayName()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async db =>
        {
            db.Groups.Add(new Group { GroupId = "G_TEST", GroupName = "測試群組", UpdatedAt = now });
            db.GroupMembers.Add(new GroupMember
            {
                GroupId = "G_TEST",
                UserId = "U2",
                DisplayName = "王小明",
                UpdatedAt = now
            });
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U2", false, ["G_TEST"]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(created);
        Assert.Equal("U2", created.UserId);
        Assert.Equal(["G_TEST"], created.GroupIds);
        Assert.Equal("測試群組", created.GroupName);
        Assert.Equal("王小明", created.DisplayName);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.Equal("U2", found.UserId);
        Assert.Equal(["G_TEST"], found.GroupIds);
        Assert.Equal("測試群組", found.GroupName);
        Assert.Equal("王小明", found.DisplayName);
    }

    [Theory]
    [InlineData(ViewerRuleKind.HighlightKeyword)]
    [InlineData(ViewerRuleKind.MergeKeyword)]
    [InlineData(ViewerRuleKind.HideKeyword)]
    public async Task CreateRule_KeywordKind_BlankKeyword_ReturnsBadRequest(ViewerRuleKind kind)
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(kind, "   ", null, true, null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(ViewerRuleKind.HighlightUser)]
    [InlineData(ViewerRuleKind.HideUser)]
    public async Task CreateRule_UserKind_BlankUserId_ReturnsBadRequest(ViewerRuleKind kind)
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(kind, null, "   ", true, null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateRule_InvalidKind_ReturnsBadRequest()
    {
        var jsonContent = new StringContent(
            """{"Kind":"NoSuchKind","Keyword":"test","ApplyToAllGroups":true}""",
            Encoding.UTF8,
            "application/json");

        var response = await _fixture.Client.PostAsync("/api/settings/rules", jsonContent);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateRule_Keyword_TrimsWhitespace()
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "   重要訊息   ", null, true, null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(created);
        Assert.Equal("重要訊息", created.Keyword);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.Equal("重要訊息", found.Keyword);
    }

    [Fact]
    public async Task CreateRule_User_DuplicatePost_IsIdempotent_ReturnsExistingId()
    {
        var res1 = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", true, null));
        Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
        var dto1 = await res1.Content.ReadFromJsonAsync<ViewerRuleDto>();

        var res2 = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", true, null));
        Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
        var dto2 = await res2.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(dto1);
        Assert.NotNull(dto2);
        Assert.Equal(dto1.Id, dto2.Id);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        Assert.Single(rules!);

        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var count = await db.ViewerRules.CountAsync(r => r.Kind == ViewerRuleKind.HighlightUser && r.UserId == "U1");
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task CreateRule_User_SameUserIdDifferentScope_CanCoexist()
    {
        var res1 = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", true, null));
        Assert.Equal(HttpStatusCode.OK, res1.StatusCode);

        var res2 = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", false, ["G1"]));
        Assert.Equal(HttpStatusCode.OK, res2.StatusCode);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        Assert.Equal(2, rules!.Count);

        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var count = await db.ViewerRules.CountAsync(r => r.Kind == ViewerRuleKind.HighlightUser && r.UserId == "U1");
        Assert.Equal(2, count);
    }

    /// <summary>同一個人在兩個不同群組各設一條規則。上面那條測試的兩條規則一條是「全部群組」、
    /// 一條是「指定群組」，走的是冪等判斷的不同分支，所以驗不到「範圍是否相同」那段比對；
    /// 這裡兩條都是「指定群組」，冪等判斷若沒有逐一比對範圍，第二條會被誤判成重複而不新增
    /// （症狀是使用者設好的規則靜默消失）。</summary>
    [Fact]
    public async Task CreateRule_User_SameUserIdTwoDifferentGroups_CreatesTwoRules()
    {
        var res1 = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", false, ["G1"]));
        var first = await res1.Content.ReadFromJsonAsync<ViewerRuleDto>();

        var res2 = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", false, ["G2"]));
        var second = await res2.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotEqual(first!.Id, second!.Id);
        Assert.Equal(["G2"], second.GroupIds);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        Assert.Equal(2, rules!.Count);
    }

    /// <summary>範圍是集合比較，不是筆數比較：「G1、G2」與「G1、G3」筆數相同但內容不同，
    /// 必須算成兩條規則。</summary>
    [Fact]
    public async Task CreateRule_User_SameGroupCountDifferentGroups_CreatesTwoRules()
    {
        await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", false, ["G1", "G2"]));
        var res2 = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", false, ["G1", "G3"]));
        var second = await res2.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.Equal(["G1", "G3"], second!.GroupIds);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        Assert.Equal(2, rules!.Count);
    }

    [Fact]
    public async Task UpdateRule_KeywordRule_UpdatesKeywordAndGroupScope_Succeeds()
    {
        var createResponse = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "重要", null, false, ["G1", "G2", "G3"]));
        var created = await createResponse.Content.ReadFromJsonAsync<ViewerRuleDto>();

        var updateResponse = await _fixture.Client.PutAsJsonAsync(
            $"/api/settings/rules/{created!.Id}",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "重要更新", null, false, ["G1"]));
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updatedDto = await updateResponse.Content.ReadFromJsonAsync<ViewerRuleDto>();

        Assert.NotNull(updatedDto);
        Assert.Equal("重要更新", updatedDto.Keyword);
        Assert.Equal(["G1"], updatedDto.GroupIds);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.Equal("重要更新", found.Keyword);
        Assert.Equal(["G1"], found.GroupIds);

        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var groupRows = await db.ViewerRuleGroups
            .Where(g => g.ViewerRuleId == created.Id)
            .ToListAsync();
        Assert.Single(groupRows);
        Assert.Equal("G1", groupRows[0].GroupId);
    }

    [Fact]
    public async Task UpdateRule_Keyword_BlankKeyword_ReturnsBadRequest()
    {
        var createResponse = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "重要", null, true, null));
        var created = await createResponse.Content.ReadFromJsonAsync<ViewerRuleDto>();

        var updateResponse = await _fixture.Client.PutAsJsonAsync(
            $"/api/settings/rules/{created!.Id}",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "   ", null, true, null));

        Assert.Equal(HttpStatusCode.BadRequest, updateResponse.StatusCode);
    }

    [Fact]
    public async Task UpdateRule_DifferentKind_ReturnsBadRequest()
    {
        var createResponse = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "重要", null, true, null));
        var created = await createResponse.Content.ReadFromJsonAsync<ViewerRuleDto>();

        var updateResponse = await _fixture.Client.PutAsJsonAsync(
            $"/api/settings/rules/{created!.Id}",
            new UpsertViewerRuleDto(ViewerRuleKind.MergeKeyword, "重要", null, true, null));

        Assert.Equal(HttpStatusCode.BadRequest, updateResponse.StatusCode);
    }

    [Fact]
    public async Task UpdateRule_UserRule_ReturnsBadRequest()
    {
        var createResponse = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", true, null));
        var created = await createResponse.Content.ReadFromJsonAsync<ViewerRuleDto>();

        var updateResponse = await _fixture.Client.PutAsJsonAsync(
            $"/api/settings/rules/{created!.Id}",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, "U1", false, ["G1"]));

        Assert.Equal(HttpStatusCode.BadRequest, updateResponse.StatusCode);
    }

    [Fact]
    public async Task UpdateRule_NonExistentId_ReturnsNotFound()
    {
        var response = await _fixture.Client.PutAsJsonAsync(
            "/api/settings/rules/9999",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "xyz", null, true, null));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DeleteRule_NonExistentId_ReturnsNotFound()
    {
        var response = await _fixture.Client.DeleteAsync("/api/settings/rules/9999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DeleteRule_ExistingRule_ReturnsNoContent_AndCascadesGroupRows()
    {
        var createResponse = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "暫存", null, false, ["G1", "G2"]));
        var created = await createResponse.Content.ReadFromJsonAsync<ViewerRuleDto>();

        var deleteResponse = await _fixture.Client.DeleteAsync($"/api/settings/rules/{created!.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        Assert.Empty(rules!);

        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var groupCount = await db.ViewerRuleGroups.CountAsync(g => g.ViewerRuleId == created.Id);
        Assert.Equal(0, groupCount);
    }

    [Fact]
    public async Task Serialization_KindIsSerializedAsStringInJson()
    {
        var postResponse = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "JSON_TEST", null, true, null));
        Assert.Equal(HttpStatusCode.OK, postResponse.StatusCode);

        var getResponse = await _fixture.Client.GetAsync("/api/settings/rules");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var rawJson = await getResponse.Content.ReadAsStringAsync();

        Assert.Contains("\"HighlightKeyword\"", rawJson);
        Assert.DoesNotContain("\"Kind\":0", rawJson);
        Assert.DoesNotContain("\"kind\":0", rawJson);
    }

    [Fact]
    public async Task GetRules_InAnonymousMode_NeverReturnsRealDisplayName_AndDoesNotAddIdentityRow()
    {
        var now = DateTimeOffset.UtcNow;
        const string realName = "真實小明";
        const string userId = "U_ANON_TEST";
        const string groupId = "G_ANON_TEST";

        await _fixture.SeedAsync(async db =>
        {
            var settings = await db.ViewerSettings.FirstOrDefaultAsync(v => v.Id == ViewerSettings.SingletonId);
            if (settings != null)
            {
                settings.NameDisplayMode = NameDisplayMode.Anonymous;
            }
            else
            {
                db.ViewerSettings.Add(new ViewerSettings { NameDisplayMode = NameDisplayMode.Anonymous });
            }

            db.Groups.Add(new Group { GroupId = groupId, GroupName = "匿名群組", UpdatedAt = now });
            db.GroupMembers.Add(new GroupMember
            {
                GroupId = groupId,
                UserId = userId,
                DisplayName = realName,
                UpdatedAt = now
            });
            db.AnonymousIdentities.Add(new AnonymousIdentity
            {
                GroupId = groupId,
                UserId = userId,
                IconKey = "icon_bear",
                Label = "成員 #1",
                AssignedAt = now
            });
            await Task.CompletedTask;
        });

        int identityCountBefore;
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            identityCountBefore = await db.AnonymousIdentities.CountAsync();
        }

        await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightUser, null, userId, false, [groupId]));

        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        var found = Assert.Single(rules!);
        Assert.NotEqual(realName, found.DisplayName);
        Assert.Equal("成員 #1", found.DisplayName);

        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            var identityCountAfter = await db.AnonymousIdentities.CountAsync();
            Assert.Equal(identityCountBefore, identityCountAfter);
        }
    }

    [Fact]
    public async Task CreateRule_WritesAuditLogInformation_WithKindAndValue()
    {
        var logProvider = new CapturingLoggerProvider();
        using var customFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
                services.AddLogging(logging => logging.AddProvider(logProvider)));
        });
        using var client = customFactory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "AUDIT_TEST", null, true, null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var auditLog = Assert.Single(logProvider.Logs, l =>
            l.Level == LogLevel.Information &&
            l.Message.Contains("HighlightKeyword") &&
            l.Message.Contains("AUDIT_TEST"));

        Assert.Contains("127.0.0.1", auditLog.Message);
        Assert.Contains("全部群組", auditLog.Message);
    }

    private sealed class TestLogEntry
    {
        public LogLevel Level { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentBag<TestLogEntry> Logs { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);
        public void Dispose() { }

        private sealed class CapturingLogger(CapturingLoggerProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                provider.Logs.Add(new TestLogEntry
                {
                    Level = logLevel,
                    Message = formatter(state, exception)
                });
            }
        }
    }


    /// <summary>體檢輪迴歸：「非全部群組」卻一個群組都沒選，是永遠不會命中的死規則，
    /// 而且刪群組的清理會把它當成「範圍被清空」一起刪掉——入口就要擋。</summary>
    public static TheoryData<string[]?> EmptyScopes => new() { null, new string[0], new[] { "  " } };

    [Theory]
    [MemberData(nameof(EmptyScopes))]
    public async Task CreateRule_NotAllGroupsButNoGroupIds_Returns400(string[]? groupIds)
    {
        var res = await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "孤兒", null, false, groupIds?.ToList()));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        Assert.Empty(rules!);
    }

    [Fact]
    public async Task UpdateRule_ToNotAllGroupsWithoutGroupIds_Returns400()
    {
        var created = await (await _fixture.Client.PostAsJsonAsync(
            "/api/settings/rules",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "有範圍", null, false, ["G1"])))
            .Content.ReadFromJsonAsync<ViewerRuleDto>();

        var res = await _fixture.Client.PutAsJsonAsync(
            $"/api/settings/rules/{created!.Id}",
            new UpsertViewerRuleDto(ViewerRuleKind.HighlightKeyword, "有範圍", null, false, []));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var rules = await _fixture.Client.GetFromJsonAsync<List<ViewerRuleDto>>("/api/settings/rules");
        Assert.Equal(["G1"], Assert.Single(rules!).GroupIds);
    }
}
