using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageService.Services;
using MessageService.Tests.TestSupport;

namespace MessageService.Tests.Services;

// 同 ApiContentWorkSourceTests 的定位：釘住這個類別自己發出的請求形狀——
// 特別是 staleness 的 query string 組裝（cutoff 的 "O" 格式含 '+' 與 ':'，沒有正確
// escape 的話 '+' 會被伺服器解成空白、時間值直接壞掉）。
public class ApiProfileStoreTests
{
    private static (ApiProfileStore store, FakeHttpMessageHandler handler) Create(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new FakeHttpMessageHandler(responder);
        return (new ApiProfileStore(new FakeHttpClientFactory(handler), NullLogger<ApiProfileStore>.Instance), handler);
    }

    [Fact]
    public async Task GetStalenessAsync_BuildsQueryWithEscapedCutoff_AndParsesResponse()
    {
        var (store, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new ProfileStaleness(true, false))
        });
        var cutoff = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);

        var staleness = await store.GetStalenessAsync("G1", "U1", cutoff, CancellationToken.None);

        Assert.True(staleness.GroupStale);
        Assert.False(staleness.MemberStale);
        var uri = handler.LastRequest!.RequestUri!;
        Assert.Equal("/api/ingest/profiles/staleness", uri.AbsolutePath);
        // '+00:00' 的 '+' 必須是 %2B——沒 escape 的話 ASP.NET Core 綁定時會把它還原成空白
        Assert.Contains("cutoff=2026-08-12T10%3A00%3A00.0000000%2B00%3A00", uri.Query);
        Assert.Contains("groupId=G1", uri.Query);
        Assert.Contains("userId=U1", uri.Query);
    }

    [Fact]
    public async Task GetStalenessAsync_NullUserId_OmitsUserIdFromQuery()
    {
        var (store, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new ProfileStaleness(false, false))
        });

        await store.GetStalenessAsync("G1", userId: null, DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.DoesNotContain("userId", handler.LastRequest!.RequestUri!.Query);
    }

    [Fact]
    public async Task UpsertGroupAsync_PostsSummaryToGroupPath()
    {
        GroupSummary? sent = null;
        var (store, handler) = Create(request =>
        {
            sent = request.Content!.ReadFromJsonAsync<GroupSummary>().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var summary = new GroupSummary("G1", "群組名", "https://example/g.png");

        await store.UpsertGroupAsync("G1", summary, CancellationToken.None);

        Assert.Equal("https://db-host.example/api/ingest/profiles/group", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal(summary, sent);
    }

    [Fact]
    public async Task UpsertMemberAsync_WrapsGroupIdAndProfileInRequestBody()
    {
        MemberUpsertRequest? sent = null;
        var (store, handler) = Create(request =>
        {
            sent = request.Content!.ReadFromJsonAsync<MemberUpsertRequest>().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var profile = new MemberProfile("U1", "顯示名", null);

        await store.UpsertMemberAsync("G1", "U1", profile, CancellationToken.None);

        Assert.Equal("https://db-host.example/api/ingest/profiles/member", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal(new MemberUpsertRequest("G1", profile), sent);
    }

    [Fact]
    public async Task UpsertFailure_Throws_SoProfileRefreshLogsAndMovesOn()
    {
        // 頭貼快取是非關鍵資料：例外交給 ProfileRefreshService 既有的「記 log、不重試」，
        // 下一則該群組的訊息會重新入列（見 IProfileStore 介面說明）
        var (store, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => store.UpsertGroupAsync("G1", new GroupSummary("G1", null, null), CancellationToken.None));
    }

    [Fact]
    public async Task GetStaleProfilesAsync_OldCoreWithoutEndpoint_ReturnsEmptyInsteadOfThrowing()
    {
        // 升級過渡期（先升 Edge 再升 Core 的錯誤順序）舊版 Core 回 404：當作沒有候選，
        // 不能拋例外讓 ProfileBackfillService 每輪都記一筆 error
        var (store, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var tasks = await store.GetStaleProfilesAsync(50, DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Empty(tasks);
    }

    [Fact]
    public async Task GetStaleProfilesAsync_ServerError_StillThrows()
    {
        // 404 以外的失敗維持往外拋，交給 ProfileBackfillService 記 log 下一輪再試
        var (store, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => store.GetStaleProfilesAsync(50, DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task GetStaleProfilesAsync_BuildsQueryWithEscapedCutoff_AndParsesResponse()
    {
        var expectedTasks = new List<ProfileRefreshTask>
        {
            new("G1", null),
            new("G1", "U1")
        };
        var (store, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(expectedTasks)
        });
        var cutoff = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);

        var tasks = await store.GetStaleProfilesAsync(50, cutoff, CancellationToken.None);

        Assert.Equal(2, tasks.Count);
        Assert.Equal("G1", tasks[0].GroupId);
        Assert.Null(tasks[0].UserId);
        Assert.Equal("G1", tasks[1].GroupId);
        Assert.Equal("U1", tasks[1].UserId);

        var uri = handler.LastRequest!.RequestUri!;
        Assert.Equal("/api/ingest/profiles/stale", uri.AbsolutePath);
        Assert.Contains("max=50", uri.Query);
        Assert.Contains("cutoff=2026-08-12T10%3A00%3A00.0000000%2B00%3A00", uri.Query);
    }

    [Fact]
    public void ProfileStaleness_DeserializeOldJsonWithoutGranularFlags_EffectiveFlagsFallbackToGroupStale()
    {
        // 舊版 Core 回傳的 JSON 沒有新欄位
        var json = """
            {
                "groupStale": true,
                "memberStale": false,
                "groupPictureFetchedUrl": "https://example.com/g.png",
                "memberPictureFetchedUrl": null,
                "hasGroupPicture": true,
                "hasMemberPicture": false
            }
            """;
        var staleness = JsonSerializer.Deserialize<ProfileStaleness>(
            json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(staleness);
        Assert.True(staleness.GroupStale);
        Assert.False(staleness.MemberStale);
        Assert.Null(staleness.GroupNameStale);
        Assert.Null(staleness.MemberNameStale);
        Assert.Null(staleness.GroupPictureStale);
        Assert.Null(staleness.MemberPictureStale);
        Assert.Null(staleness.GroupPictureUrl);
        Assert.Null(staleness.MemberPictureUrl);

        // Effective 計算屬性應退回 GroupStale / MemberStale
        Assert.Equal(staleness.GroupStale, staleness.EffectiveGroupNameStale);
        Assert.Equal(staleness.GroupStale, staleness.EffectiveGroupPictureStale);
        Assert.True(staleness.EffectiveGroupNameStale);
        Assert.True(staleness.EffectiveGroupPictureStale);
        Assert.False(staleness.EffectiveMemberNameStale);
        Assert.False(staleness.EffectiveMemberPictureStale);
    }

    [Fact]
    public void ProfileRefreshTask_DeserializeOldJsonWithoutPhaseAndPictureUrlHint_PhaseDefaultsToNameAndPictureUrlHintIsNull()
    {
        // 舊版 Core 回傳的 JSON 沒有 Phase 與 PictureUrlHint
        var json = """
            {
                "groupId": "G1",
                "userId": "U1"
            }
            """;
        var task = JsonSerializer.Deserialize<ProfileRefreshTask>(
            json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(task);
        Assert.Equal("G1", task.GroupId);
        Assert.Equal("U1", task.UserId);
        Assert.Equal(ProfileRefreshPhase.Name, task.Phase);
        Assert.Null(task.PictureUrlHint);
    }

    [Fact]
    public async Task GetStalenessAsync_OldCoreResponseWithoutGranularFlags_EffectiveFlagsFallbackToGroupStale()
    {
        var (store, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"groupStale":true,"memberStale":false}""",
                System.Text.Encoding.UTF8,
                "application/json")
        });

        var staleness = await store.GetStalenessAsync("G1", "U1", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.True(staleness.GroupStale);
        Assert.Null(staleness.GroupNameStale);
        Assert.Null(staleness.GroupPictureStale);
        Assert.True(staleness.EffectiveGroupNameStale);
        Assert.True(staleness.EffectiveGroupPictureStale);
    }

    [Fact]
    public async Task GetStaleProfilesAsync_OldCoreResponseWithoutPhaseAndHint_PhaseDefaultsToName()
    {
        var (store, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """[{"groupId":"G1","userId":null}]""",
                System.Text.Encoding.UTF8,
                "application/json")
        });

        var tasks = await store.GetStaleProfilesAsync(10, DateTimeOffset.UtcNow, CancellationToken.None);

        var task = Assert.Single(tasks);
        Assert.Equal("G1", task.GroupId);
        Assert.Equal(ProfileRefreshPhase.Name, task.Phase);
        Assert.Null(task.PictureUrlHint);
    }
}
