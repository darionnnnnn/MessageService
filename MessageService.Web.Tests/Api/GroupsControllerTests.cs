using System.Net.Http.Json;
using MessageService.Data;
using MessageService.Models;
using MessageService.Web.Dtos;
using MessageService.Web.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MessageService.Web.Tests.Api;

public class GroupsControllerTests : IDisposable
{
    private readonly WebAppFactoryFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task GetGroups_NoData_ReturnsEmptyList()
    {
        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        Assert.NotNull(groups);
        Assert.Empty(groups!);
    }

    [Fact]
    public async Task GetGroups_ReturnsOnlyGroupsWithMessages_UsingCachedNameWithFallback()
    {
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group { GroupId = "G1", GroupName = "工作群組A", UpdatedAt = DateTimeOffset.UtcNow });
            // G2 has messages but no cached Group row (profile fetch failed) -> should fall back to GroupId
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G2", MessageType = "text", Text = "hi",
                EventTimestamp = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        Assert.NotNull(groups);
        Assert.Equal(2, groups!.Count);
        Assert.Contains(groups, g => g.GroupId == "G1" && g.DisplayName == "工作群組A");
        Assert.Contains(groups, g => g.GroupId == "G2" && g.DisplayName == "G2");
    }

    [Fact]
    public async Task GetGroups_OrdersByLastMessageTime_MostRecentFirst()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "old",
                EventTimestamp = now.AddDays(-1), ReceivedAt = now.AddDays(-1)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G2", MessageType = "text", Text = "new",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        Assert.Equal(["G2", "G1"], groups!.Select(g => g.GroupId));
    }

    [Fact]
    public async Task GetGroups_TextPreview_IsMaskedAndTruncated()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.MaskKeywords.Add(new MaskKeyword { Keyword = "密碼", ApplyToAllGroups = true });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text",
                Text = "我的密碼是這一長串超過三十個字元的訊息內容用來驗證預覽文字會被正確截斷不會整段塞進側欄清單裡面顯示出來",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        var preview = Assert.Single(groups!).LastMessagePreview;
        Assert.NotNull(preview);
        Assert.DoesNotContain("密碼", preview);
        Assert.EndsWith("…", preview);
        Assert.True(preview!.Length <= 31);
    }

    [Theory]
    [InlineData("sticker", "[貼圖]")]
    [InlineData("image", "[圖片]")]
    [InlineData("video", "[影片]")]
    [InlineData("audio", "[語音訊息]")]
    [InlineData("file", "[檔案]")]
    public async Task GetGroups_NonTextPreview_UsesTypeLabel(string messageType, string expectedPreview)
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = messageType,
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        Assert.Equal(expectedPreview, Assert.Single(groups!).LastMessagePreview);
    }

    [Fact]
    public async Task GetGroups_ReturnsMemberCount()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMembers.Add(new GroupMember { GroupId = "G1", UserId = "U1", DisplayName = "A", UpdatedAt = now });
            dbContext.GroupMembers.Add(new GroupMember { GroupId = "G1", UserId = "U2", DisplayName = "B", UpdatedAt = now });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        Assert.Equal(2, Assert.Single(groups!).MemberCount);
    }

    [Fact]
    public async Task GetGroups_NoReadParam_ReturnsLastMessageIdAndZeroUnread()
    {
        var now = DateTimeOffset.UtcNow;
        var last = new GroupMessage
        {
            WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "new",
            EventTimestamp = now, ReceivedAt = now
        };
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "old",
                EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
            });
            dbContext.GroupMessages.Add(last);
            await Task.CompletedTask;
        });

        var group = Assert.Single((await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups"))!);

        Assert.Equal(last.Id, group.LastMessageId);
        Assert.Equal(0, group.UnreadCount);
    }

    [Fact]
    public async Task GetGroups_WithReadBaseline_CountsOnlyNewerMessages()
    {
        var now = DateTimeOffset.UtcNow;
        var first = new GroupMessage
        {
            WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "1",
            EventTimestamp = now.AddMinutes(-2), ReceivedAt = now.AddMinutes(-2)
        };
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(first);
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "2",
                EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e3", LineMessageId = "m3", GroupId = "G1", MessageType = "text", Text = "3",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        // baseline = 第一則的 Id，之後兩則算未讀
        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new { read = new Dictionary<string, long> { ["G1"] = first.Id } });
        response.EnsureSuccessStatusCode();
        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();

        Assert.Equal(2, Assert.Single(groups!).UnreadCount);
    }

    [Fact]
    public async Task GetGroups_UnreadCount_CappedAt100()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            for (var i = 0; i < 105; i++)
            {
                dbContext.GroupMessages.Add(new GroupMessage
                {
                    WebhookEventId = $"e{i}", LineMessageId = $"m{i}", GroupId = "G1", MessageType = "text", Text = "x",
                    EventTimestamp = now.AddSeconds(i), ReceivedAt = now.AddSeconds(i)
                });
            }
            await Task.CompletedTask;
        });

        // baseline = 0：全部 105 則都算未讀，但要在 SQL 端截斷成上限 100
        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new { read = new Dictionary<string, long> { ["G1"] = 0 } });
        response.EnsureSuccessStatusCode();
        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();

        Assert.Equal(100, Assert.Single(groups!).UnreadCount);
    }

    [Fact]
    public async Task GetGroups_EmptyBody_ReturnsOkWithZeroUnread()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G2", MessageType = "text", Text = "hello",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        // body 為 {}（沒有 read 欄位）時回 200，且群組清單長度正確、未讀數為 0
        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new { });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);

        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();
        Assert.NotNull(groups);
        Assert.Equal(2, groups!.Count);
        Assert.All(groups, g => Assert.Equal(0, g.UnreadCount));
    }

    [Fact]
    public async Task GetGroups_NonExistentGroupInReadBaseline_ReturnsOkAndDoesNotAffectOtherGroups()
    {
        var now = DateTimeOffset.UtcNow;
        var first = new GroupMessage
        {
            WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "1",
            EventTimestamp = now.AddMinutes(-2), ReceivedAt = now.AddMinutes(-2)
        };
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(first);
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "2",
                EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e3", LineMessageId = "m3", GroupId = "G2", MessageType = "text", Text = "3",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        // 帶了 G1 的基準（有 1 則新訊息）以及不存在的群組 NonExistentGroup
        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new
        {
            read = new Dictionary<string, long>
            {
                ["G1"] = first.Id,
                ["NonExistentGroup"] = 99999L
            }
        });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);

        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();
        Assert.NotNull(groups);
        Assert.Equal(2, groups!.Count);

        var g1 = Assert.Single(groups, g => g.GroupId == "G1");
        Assert.Equal(1, g1.UnreadCount);

        var g2 = Assert.Single(groups, g => g.GroupId == "G2");
        Assert.Equal(0, g2.UnreadCount);
    }

    /// <summary>已讀基準改成 JSON body 之後，「壞掉的輸入」分成兩種行為，這裡把兩種都釘住：
    /// 完全沒有 body（缺漏）當成沒帶基準、回 200；值的型別不對則由 [ApiController] 的模型繫結
    /// 擋在動作方法之前、回 400。舊的 ?read= 字串版是自己解析、壞 pair 一律略過，兩種都回 200，
    /// 這是行為差異，不是退化——唯一的呼叫端是自家前端，送的一定是數字。</summary>
    [Fact]
    public async Task ListGroups_MissingBody_TreatedAsNoBaseline_ButMalformedValueTypeReturns400()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var emptyBody = new StringContent("", System.Text.Encoding.UTF8, "application/json");
        var emptyResponse = await _fixture.Client.PostAsync("/api/groups/list", emptyBody);
        Assert.Equal(System.Net.HttpStatusCode.OK, emptyResponse.StatusCode);
        var groups = await emptyResponse.Content.ReadFromJsonAsync<List<GroupDto>>();
        Assert.Equal(0, Assert.Single(groups!).UnreadCount);

        var malformed = new StringContent(
            "{\"read\":{\"G1\":\"abc\"}}", System.Text.Encoding.UTF8, "application/json");
        var malformedResponse = await _fixture.Client.PostAsync("/api/groups/list", malformed);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, malformedResponse.StatusCode);
    }

    [Fact]
    public async Task GetGroups_GroupsPointerDrifted_FallsBackToActualLastMessageAndFixesPointer()
    {
        // 模擬 Groups.LastMessageId 指向一則已經被刪除的訊息（保留期清除跟這支 API 兩次查詢
        // 之間的空檔）：seed 兩則訊息，讓 Groups 追蹤最新那則，然後直接刪掉那則訊息本身，
        // 不透過任何會順手修正 Groups 的路徑
        var now = DateTimeOffset.UtcNow;
        GroupMessage older = null!, newer = null!;
        await _fixture.SeedAsync(async dbContext =>
        {
            older = new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "older",
                EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
            };
            newer = new GroupMessage
            {
                WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "newer",
                EventTimestamp = now, ReceivedAt = now
            };
            dbContext.GroupMessages.Add(older);
            dbContext.GroupMessages.Add(newer);
            await Task.CompletedTask;
        });

        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            var newestTracked = await dbContext.GroupMessages.SingleAsync(m => m.WebhookEventId == "e2");
            dbContext.GroupMessages.Remove(newestTracked); // Groups.LastMessageId 現在是懸空指標
            await dbContext.SaveChangesAsync();
        }

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        var group = Assert.Single(groups!);
        Assert.Equal(older.Id, group.LastMessageId);
        Assert.Equal("older", group.LastMessagePreview);

        using var verifyScope = _fixture.Factory.Services.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var fixedGroup = await verifyContext.Groups.AsNoTracking().SingleAsync(g => g.GroupId == "G1");
        Assert.Equal(older.Id, fixedGroup.LastMessageId); // 順手修正，下一輪不用再回退
    }

    [Fact]
    public async Task GetGroups_GroupsPointerDrifted_AllMessagesGone_ExcludesGroupAndClearsPointer()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.GroupMessages.RemoveRange(dbContext.GroupMessages);
            await dbContext.SaveChangesAsync();
        }

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        Assert.Empty(groups!);

        using var verifyScope = _fixture.Factory.Services.CreateScope();
        var verifyContext = verifyScope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var group = await verifyContext.Groups.AsNoTracking().SingleAsync(g => g.GroupId == "G1");
        Assert.Null(group.LastMessageId);
        Assert.Null(group.LastMessageAt);
    }
    [Fact]
    public async Task GetGroups_OutputsRelativePictureUrl_WhenPictureExists()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "工作群組A",
                Picture = new GroupPicture { GroupId = "G1", Content = new byte[] { 0x00 } },
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        var group = Assert.Single(groups!);
        Assert.Equal("api/groups/G1/avatar", group.PictureUrl);
    }

    [Fact]
    public async Task GetGroups_WhenMemberCountExists_UsesGroupsMemberCount()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "工作群組A",
                MemberCount = 42,
                UpdatedAt = now
            });
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1",
                UserId = "U1",
                DisplayName = "User 1",
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        var group = Assert.Single(groups!);
        Assert.Equal(42, group.MemberCount);
    }

    [Fact]
    public async Task GetGroups_WhenMemberCountIsNull_FallsBackToCachedGroupMembersCount()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "工作群組A",
                MemberCount = null,
                UpdatedAt = now
            });
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1",
                UserId = "U1",
                DisplayName = "User 1",
                UpdatedAt = now
            });
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1",
                UserId = "U2",
                DisplayName = "User 2",
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        var group = Assert.Single(groups!);
        Assert.Equal(2, group.MemberCount);
    }

    [Fact]
    public async Task GetResolvedMembers_MatchesMessageDtoResolution()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1",
                UserId = "U1",
                DisplayName = "小明",
                PictureUrl = "https://example.com/u1.jpg",
                Picture = new GroupMemberPicture { GroupId = "G1", UserId = "U1", Content = [1, 2, 3] },
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", UserId = "U1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>("/api/groups/G1/messages?days=3");
        var msg = Assert.Single(page!.Messages);

        var resolvedMembers = await _fixture.Client.GetFromJsonAsync<List<ResolvedMemberDto>>("/api/groups/G1/members/resolved?ids=U1");

        Assert.NotNull(resolvedMembers);
        var resolved = Assert.Single(resolvedMembers!);
        Assert.Equal(msg.UserId, resolved.UserId);
        Assert.Equal(msg.DisplayName, resolved.DisplayName);
        Assert.Equal(msg.PictureUrl, resolved.PictureUrl);
        Assert.Equal(msg.AvatarIcon, resolved.AvatarIcon);
        Assert.Equal(msg.ProfileResolved, resolved.ProfileResolved);
    }

    [Fact]
    public async Task GetResolvedMembers_IdsOver200OrEmpty_ReturnsBadRequest()
    {
        // 缺少 ids 參數
        var missingResp = await _fixture.Client.GetAsync("/api/groups/G1/members/resolved");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, missingResp.StatusCode);

        // ids 為空字串
        var emptyResp = await _fixture.Client.GetAsync("/api/groups/G1/members/resolved?ids=");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, emptyResp.StatusCode);

        // ids 只有空白或逗點
        var whitespaceResp = await _fixture.Client.GetAsync("/api/groups/G1/members/resolved?ids=%20,%20");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, whitespaceResp.StatusCode);

        // ids 超過 200 個
        var over200Ids = string.Join(",", Enumerable.Range(1, 201).Select(i => $"U{i}"));
        var over200Resp = await _fixture.Client.GetAsync($"/api/groups/G1/members/resolved?ids={over200Ids}");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, over200Resp.StatusCode);
    }

    [Fact]
    public async Task GetResolvedMembers_AnonymousMode_DoesNotLeakRealName()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.Anonymous;
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1", UserId = "U1", DisplayName = "真實姓名小明", UpdatedAt = now
            });
            await Task.CompletedTask;
        });

        var resolvedMembers = await _fixture.Client.GetFromJsonAsync<List<ResolvedMemberDto>>("/api/groups/G1/members/resolved?ids=U1");

        Assert.NotNull(resolvedMembers);
        var resolved = Assert.Single(resolvedMembers!);
        Assert.NotEqual("真實姓名小明", resolved.DisplayName);
        Assert.DoesNotContain("真實姓名小明", resolved.DisplayName);
        Assert.Null(resolved.PictureUrl);
        Assert.True(resolved.ProfileResolved);
    }

    [Fact]
    public async Task GetResolvedMembers_AnonymousMode_CachedMemberWithoutRealName_IsResolved()
    {
        // 匿名模式顯示的是代號、根本不看真名。若這裡回 false，前端會把這個人
        // 永遠留在待解析集合裡每 30 秒空打一次請求，而畫面上什麼都不會變
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.Anonymous;
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1", UserId = "U1", DisplayName = null, UpdatedAt = now
            });
            await Task.CompletedTask;
        });

        var resolvedMembers = await _fixture.Client.GetFromJsonAsync<List<ResolvedMemberDto>>(
            "/api/groups/G1/members/resolved?ids=U1");

        var resolved = Assert.Single(resolvedMembers!);
        Assert.True(resolved.ProfileResolved);
        Assert.False(string.IsNullOrWhiteSpace(resolved.DisplayName));
    }

    [Fact]
    public async Task GetResolvedMembers_AnonymousMode_UnknownIds_DoNotGetIdentitiesAssigned()
    {
        // ids 是使用者可控的 query 參數。拿它直接去指派代號等於讓外部輸入在
        // AnonymousIdentities 建立永久列，並消耗代號序號把真實成員的代號往後推
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.Anonymous;
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1", UserId = "U1", DisplayName = "成員甲", UpdatedAt = now
            });
            await Task.CompletedTask;
        });

        var resolvedMembers = await _fixture.Client.GetFromJsonAsync<List<ResolvedMemberDto>>(
            "/api/groups/G1/members/resolved?ids=U1,U_NOT_A_MEMBER,U_ALSO_FAKE");

        Assert.Equal(3, resolvedMembers!.Count);
        Assert.True(resolvedMembers.Single(m => m.UserId == "U1").ProfileResolved);
        Assert.False(resolvedMembers.Single(m => m.UserId == "U_NOT_A_MEMBER").ProfileResolved);

        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        var identities = await db.AnonymousIdentities.AsNoTracking()
            .Where(a => a.GroupId == "G1").ToListAsync();
        var identity = Assert.Single(identities);
        Assert.Equal("U1", identity.UserId);
    }

    [Fact]
    public async Task GetResolvedMembers_UncachedUser_ReturnsRecordWithProfileResolvedFalse()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1", UserId = "U1", DisplayName = "已快取成員", UpdatedAt = now
            });
            await Task.CompletedTask;
        });

        // 查詢包含已快取 U1 與未快取 U2
        var resolvedMembers = await _fixture.Client.GetFromJsonAsync<List<ResolvedMemberDto>>("/api/groups/G1/members/resolved?ids=U1,U2");

        Assert.NotNull(resolvedMembers);
        Assert.Equal(2, resolvedMembers!.Count);

        var u1 = resolvedMembers.Single(m => m.UserId == "U1");
        Assert.True(u1.ProfileResolved);
        Assert.Equal("已快取成員", u1.DisplayName);

        var u2 = resolvedMembers.Single(m => m.UserId == "U2");
        Assert.False(u2.ProfileResolved);
        Assert.Equal("U2", u2.DisplayName);
    }

    [Fact]
    public async Task ProfileResolved_True_WhenNameIsSetAndGroupHasPicture()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "測試群組",
                PictureUrl = "https://example.com/pic.jpg",
                Picture = new GroupPicture { GroupId = "G1", Content = [1, 2, 3] },
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");
        var g = Assert.Single(groups!);
        Assert.True(g.ProfileResolved);
        Assert.Equal("測試群組", g.DisplayName);
        Assert.Equal("api/groups/G1/avatar", g.PictureUrl);

        var single = await _fixture.Client.GetFromJsonAsync<GroupDto>("/api/groups/G1");
        Assert.NotNull(single);
        Assert.True(single!.ProfileResolved);
    }

    [Fact]
    public async Task ProfileResolved_True_WhenNameIsSetAndPictureUrlIsEmpty()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "無相片群組",
                PictureUrl = null,
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");
        var g = Assert.Single(groups!);
        Assert.True(g.ProfileResolved);
        Assert.Equal("無相片群組", g.DisplayName);
        Assert.Null(g.PictureUrl);

        var single = await _fixture.Client.GetFromJsonAsync<GroupDto>("/api/groups/G1");
        Assert.NotNull(single);
        Assert.True(single!.ProfileResolved);
    }

    [Fact]
    public async Task ProfileResolved_True_WhenPictureFetchedUrlMatchesPictureUrlWithoutPicture()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "已試抓群組",
                PictureUrl = "https://example.com/failed_pic.jpg",
                PictureFetchedUrl = "https://example.com/failed_pic.jpg",
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");
        var g = Assert.Single(groups!);
        Assert.True(g.ProfileResolved);
        Assert.Null(g.PictureUrl);

        var single = await _fixture.Client.GetFromJsonAsync<GroupDto>("/api/groups/G1");
        Assert.NotNull(single);
        Assert.True(single!.ProfileResolved);
    }

    [Fact]
    public async Task ProfileResolved_False_WhenGroupNameIsNull()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = null,
                PictureUrl = null,
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");
        var g = Assert.Single(groups!);
        Assert.False(g.ProfileResolved);
        Assert.Equal("G1", g.DisplayName);

        var single = await _fixture.Client.GetFromJsonAsync<GroupDto>("/api/groups/G1");
        Assert.NotNull(single);
        Assert.False(single!.ProfileResolved);
        Assert.Equal("G1", single.DisplayName);
    }

    [Fact]
    public async Task ProfileResolved_False_WhenPictureUrlNotFetchedAndNoPicture()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "待抓圖群組",
                PictureUrl = "https://example.com/new.jpg",
                PictureFetchedUrl = "https://example.com/old.jpg",
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");
        var g = Assert.Single(groups!);
        Assert.False(g.ProfileResolved);

        var single = await _fixture.Client.GetFromJsonAsync<GroupDto>("/api/groups/G1");
        Assert.NotNull(single);
        Assert.False(single!.ProfileResolved);
    }

    [Fact]
    public async Task GetGroup_ExistingGroup_ReturnsOkAndFieldsMatchList()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "一致性群組",
                PictureUrl = "https://example.com/pic.jpg",
                Picture = new GroupPicture { GroupId = "G1", Content = [1, 2, 3] },
                MemberCount = 25,
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");
        var listGroup = Assert.Single(groups!);

        var singleResponse = await _fixture.Client.GetAsync("/api/groups/G1");
        Assert.Equal(System.Net.HttpStatusCode.OK, singleResponse.StatusCode);
        var singleGroup = await singleResponse.Content.ReadFromJsonAsync<GroupDto>();
        Assert.NotNull(singleGroup);

        Assert.Equal(listGroup.DisplayName, singleGroup!.DisplayName);
        Assert.Equal(listGroup.PictureUrl, singleGroup.PictureUrl);
        Assert.Equal(listGroup.ProfileResolved, singleGroup.ProfileResolved);
        Assert.Equal(listGroup.MemberCount, singleGroup.MemberCount);
    }

    [Fact]
    public async Task GetGroup_NonExistentGroup_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync("/api/groups/NON_EXISTENT");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetGroup_GroupWithoutMessages_ReturnsOkWithZeroUnreadAndNullPreview()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G_EMPTY",
                GroupName = "無訊息群組",
                PictureUrl = null,
                MemberCount = 5,
                LastMessageId = null,
                LastMessageAt = null,
                UpdatedAt = now
            });
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.GetAsync("/api/groups/G_EMPTY");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);

        var group = await response.Content.ReadFromJsonAsync<GroupDto>();
        Assert.NotNull(group);
        Assert.Equal("G_EMPTY", group!.GroupId);
        Assert.Equal("無訊息群組", group.DisplayName);
        Assert.Equal(0, group.UnreadCount);
        Assert.Null(group.LastMessagePreview);
        Assert.Equal(0, group.LastMessageId);
        Assert.Null(group.LastMessageAt);
        Assert.Equal(5, group.MemberCount);
        Assert.True(group.ProfileResolved);
    }

    /// <summary>單筆端點的成員數回退規則必須跟清單那支一致：前端拿這支的回應就地更新側欄
    /// 那一列，兩支算法不同的話成員數會在輪詢之間來回跳動。</summary>
    [Fact]
    public async Task GetGroup_WhenMemberCountIsNull_FallsBackToCachedGroupMembersCount()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.Groups.Add(new Group
            {
                GroupId = "G1",
                GroupName = "工作群組A",
                MemberCount = null,
                UpdatedAt = now
            });
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1",
                UserId = "U1",
                DisplayName = "User 1",
                UpdatedAt = now
            });
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = "G1",
                UserId = "U2",
                DisplayName = "User 2",
                UpdatedAt = now
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "hi",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var listGroup = Assert.Single(
            (await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups"))!);
        var singleGroup = await _fixture.Client.GetFromJsonAsync<GroupDto>("/api/groups/G1");

        Assert.Equal(2, singleGroup!.MemberCount);
        Assert.Equal(listGroup.MemberCount, singleGroup.MemberCount);
    }

    [Fact]
    public async Task GetGroups_NoHideRules_UnreadCountAndPreviewMatchBaseline()
    {
        // 沒有隱藏規則時，未讀數與現行行為完全一致（回歸保護）
        var now = DateTimeOffset.UtcNow;
        var first = new GroupMessage
        {
            WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "msg1",
            EventTimestamp = now.AddMinutes(-2), ReceivedAt = now.AddMinutes(-2)
        };
        var second = new GroupMessage
        {
            WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "msg2",
            EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
        };
        var third = new GroupMessage
        {
            WebhookEventId = "e3", LineMessageId = "m3", GroupId = "G1", MessageType = "text", Text = "msg3",
            EventTimestamp = now, ReceivedAt = now
        };

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.AddRange(first, second, third);
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new { read = new Dictionary<string, long> { ["G1"] = first.Id } });
        response.EnsureSuccessStatusCode();
        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();

        var group = Assert.Single(groups!);
        Assert.Equal(2, group.UnreadCount);
        Assert.Equal("msg3", group.LastMessagePreview);
        Assert.Equal(third.Id, group.LastMessageId);
    }

    [Fact]
    public async Task GetGroups_HideKeywordRule_MatchesAreExcludedFromUnreadCount()
    {
        // 隱藏關鍵字命中的訊息不計入未讀數
        var now = DateTimeOffset.UtcNow;
        var first = new GroupMessage
        {
            WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "first",
            EventTimestamp = now.AddMinutes(-3), ReceivedAt = now.AddMinutes(-3)
        };

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "機密",
                ApplyToAllGroups = true
            });
            dbContext.GroupMessages.Add(first);
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "正常訊息A",
                EventTimestamp = now.AddMinutes(-2), ReceivedAt = now.AddMinutes(-2)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e3", LineMessageId = "m3", GroupId = "G1", MessageType = "text", Text = "含機密內容不應計入",
                EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e4", LineMessageId = "m4", GroupId = "G1", MessageType = "text", Text = "正常訊息B",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new { read = new Dictionary<string, long> { ["G1"] = first.Id } });
        response.EnsureSuccessStatusCode();
        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();

        var group = Assert.Single(groups!);
        Assert.Equal(2, group.UnreadCount); // 正常訊息A 與 正常訊息B，隱藏的機密不計入
    }

    [Fact]
    public async Task GetGroups_HideUserRule_MatchesAreExcludedFromUnreadCount()
    {
        // 隱藏人員的訊息不計入未讀數
        var now = DateTimeOffset.UtcNow;
        var first = new GroupMessage
        {
            WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", UserId = "U_NORMAL", MessageType = "text", Text = "first",
            EventTimestamp = now.AddMinutes(-3), ReceivedAt = now.AddMinutes(-3)
        };

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideUser,
                UserId = "U_BLOCKED",
                ApplyToAllGroups = true
            });
            dbContext.GroupMessages.Add(first);
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", UserId = "U_NORMAL", MessageType = "text", Text = "正常訊息A",
                EventTimestamp = now.AddMinutes(-2), ReceivedAt = now.AddMinutes(-2)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e3", LineMessageId = "m3", GroupId = "G1", UserId = "U_BLOCKED", MessageType = "text", Text = "被隱藏人員訊息",
                EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e4", LineMessageId = "m4", GroupId = "G1", UserId = "U_NORMAL", MessageType = "text", Text = "正常訊息B",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new { read = new Dictionary<string, long> { ["G1"] = first.Id } });
        response.EnsureSuccessStatusCode();
        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();

        var group = Assert.Single(groups!);
        Assert.Equal(2, group.UnreadCount); // 僅 U_NORMAL 的 2 則計入
    }

    [Fact]
    public async Task GetGroups_UnreadCount_WithHideRules_StillCappedAt100()
    {
        // 未讀上限 100 在有隱藏規則時仍然成立
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "不相干關鍵字",
                ApplyToAllGroups = true
            });
            for (var i = 0; i < 105; i++)
            {
                dbContext.GroupMessages.Add(new GroupMessage
                {
                    WebhookEventId = $"e{i}", LineMessageId = $"m{i}", GroupId = "G1", MessageType = "text", Text = "正常訊息",
                    EventTimestamp = now.AddSeconds(i), ReceivedAt = now.AddSeconds(i)
                });
            }
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new { read = new Dictionary<string, long> { ["G1"] = 0 } });
        response.EnsureSuccessStatusCode();
        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();

        Assert.Equal(100, Assert.Single(groups!).UnreadCount);
    }

    [Fact]
    public async Task GetGroups_LastMessageHidden_PreviewFallsBackToPreviousVisibleMessage()
    {
        // 最後一則被隱藏時，預覽退回前一則可見的
        var now = DateTimeOffset.UtcNow;
        var first = new GroupMessage
        {
            WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "第一則可見訊息",
            EventTimestamp = now.AddMinutes(-2), ReceivedAt = now.AddMinutes(-2)
        };
        var second = new GroupMessage
        {
            WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "前一則可見訊息",
            EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
        };
        var thirdHidden = new GroupMessage
        {
            WebhookEventId = "e3", LineMessageId = "m3", GroupId = "G1", MessageType = "text", Text = "這是機密最後一則",
            EventTimestamp = now, ReceivedAt = now
        };

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "機密",
                ApplyToAllGroups = true
            });
            dbContext.GroupMessages.AddRange(first, second, thirdHidden);
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        var group = Assert.Single(groups!);
        Assert.Equal("前一則可見訊息", group.LastMessagePreview);
        Assert.Equal(thirdHidden.Id, group.LastMessageId);
        Assert.Equal(thirdHidden.EventTimestamp, group.LastMessageAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task GetGroups_AllMessagesHidden_PreviewIsEmptyString_GroupStillListedAndSortUnchanged()
    {
        // 該群組全部訊息都被隱藏時，預覽為空字串、群組仍然列出、LastMessageAt 與排序不變
        var now = DateTimeOffset.UtcNow;
        var g1OlderHidden = new GroupMessage
        {
            WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "機密訊息1",
            EventTimestamp = now.AddMinutes(5), ReceivedAt = now.AddMinutes(5)
        };
        var g1NewerHidden = new GroupMessage
        {
            WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "機密訊息2",
            EventTimestamp = now.AddMinutes(10), ReceivedAt = now.AddMinutes(10)
        };
        var g2Normal = new GroupMessage
        {
            WebhookEventId = "e3", LineMessageId = "m3", GroupId = "G2", MessageType = "text", Text = "G2正常訊息",
            EventTimestamp = now, ReceivedAt = now
        };

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "機密",
                ApplyToAllGroups = true
            });
            dbContext.GroupMessages.AddRange(g1OlderHidden, g1NewerHidden, g2Normal);
            await Task.CompletedTask;
        });

        var groups = await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups");

        Assert.NotNull(groups);
        Assert.Equal(2, groups!.Count);

        // G1 的最後訊息時間 (now + 10m) 較 G2 (now) 新，排序應仍在最前面
        Assert.Equal(["G1", "G2"], groups.Select(g => g.GroupId));

        var g1 = groups[0];
        Assert.Equal("G1", g1.GroupId);
        Assert.Equal(string.Empty, g1.LastMessagePreview);
        Assert.Equal(g1NewerHidden.Id, g1.LastMessageId);
        Assert.Equal(g1NewerHidden.EventTimestamp, g1.LastMessageAt!.Value, TimeSpan.FromMilliseconds(1));

        var g2 = groups[1];
        Assert.Equal("G2", g2.GroupId);
        Assert.Equal("G2正常訊息", g2.LastMessagePreview);
    }

    [Fact]
    public async Task GetGroups_ScopedHideRule_DoesNotAffectOtherGroupsUnreadAndPreview()
    {
        // 單一群組範圍的隱藏規則不影響其他群組的未讀與預覽
        var now = DateTimeOffset.UtcNow;
        var g1First = new GroupMessage
        {
            WebhookEventId = "e1", LineMessageId = "m1", GroupId = "G1", MessageType = "text", Text = "G1-first",
            EventTimestamp = now.AddMinutes(-2), ReceivedAt = now.AddMinutes(-2)
        };
        var g1Second = new GroupMessage
        {
            WebhookEventId = "e2", LineMessageId = "m2", GroupId = "G1", MessageType = "text", Text = "G1-機密訊息",
            EventTimestamp = now.AddMinutes(-1), ReceivedAt = now.AddMinutes(-1)
        };
        var g2First = new GroupMessage
        {
            WebhookEventId = "e3", LineMessageId = "m3", GroupId = "G2", MessageType = "text", Text = "G2-first",
            EventTimestamp = now.AddMinutes(-2), ReceivedAt = now.AddMinutes(-2)
        };
        var g2Second = new GroupMessage
        {
            WebhookEventId = "e4", LineMessageId = "m4", GroupId = "G2", MessageType = "text", Text = "G2-機密訊息",
            EventTimestamp = now, ReceivedAt = now
        };

        await _fixture.SeedAsync(async dbContext =>
        {
            var scopedRule = new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "機密",
                ApplyToAllGroups = false
            };
            scopedRule.Groups.Add(new ViewerRuleGroup { GroupId = "G1" });
            dbContext.ViewerRules.Add(scopedRule);

            dbContext.GroupMessages.AddRange(g1First, g1Second, g2First, g2Second);
            await Task.CompletedTask;
        });

        var response = await _fixture.Client.PostAsJsonAsync("/api/groups/list", new
        {
            read = new Dictionary<string, long>
            {
                ["G1"] = g1First.Id,
                ["G2"] = g2First.Id
            }
        });
        response.EnsureSuccessStatusCode();
        var groups = await response.Content.ReadFromJsonAsync<List<GroupDto>>();

        Assert.NotNull(groups);
        var g1 = Assert.Single(groups!, g => g.GroupId == "G1");
        var g2 = Assert.Single(groups!, g => g.GroupId == "G2");

        // G1 命中範圍隱藏規則：未讀數排除機密訊息 (0)，預覽退回 G1-first
        Assert.Equal(0, g1.UnreadCount);
        Assert.Equal("G1-first", g1.LastMessagePreview);

        // G2 不在規則範圍：未讀數正常計算機密訊息 (1)，預覽維持 G2-機密訊息
        Assert.Equal(1, g2.UnreadCount);
        Assert.Equal("G2-機密訊息", g2.LastMessagePreview);
    }

    private static GroupMessage PreviewMessage(string id, string text, bool unsent) => new()
    {
        WebhookEventId = id, LineMessageId = id, GroupId = "G1", MessageType = "text", Text = text,
        EventTimestamp = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow,
        UnsentAt = unsent ? DateTimeOffset.UtcNow : null
    };

    [Theory]
    [InlineData(false, true, null, "last", true)]
    [InlineData(true, false, null, "last", false)]
    // 最後一則被隱藏而退回前一則：用前一則的狀態
    [InlineData(true, false, "last", "previous", true)]
    [InlineData(false, true, "last", "previous", false)]
    // 沒有預覽
    [InlineData(true, true, "s", "", false)]
    public async Task GetGroups_LastMessageIsUnsent_FollowsPreviewedMessage(
        bool previousUnsent, bool lastUnsent, string? hideKeyword, string expectedPreview, bool expected)
    {
        await _fixture.SeedAsync(dbContext =>
        {
            if (hideKeyword is not null)
            {
                dbContext.ViewerRules.Add(new ViewerRule
                {
                    Kind = ViewerRuleKind.HideKeyword, Keyword = hideKeyword, ApplyToAllGroups = true
                });
            }
            dbContext.GroupMessages.Add(PreviewMessage("e1", "previous", previousUnsent));
            dbContext.GroupMessages.Add(PreviewMessage("e2", "last", lastUnsent));
            return Task.CompletedTask;
        });

        var group = Assert.Single((await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups"))!);

        Assert.Equal(expectedPreview, group.LastMessagePreview);
        Assert.Equal(expected, group.LastMessageIsUnsent);
    }

    [Fact]
    public async Task GetGroups_DriftedLastMessage_RecoveredRowCarriesUnsentState()
    {
        await _fixture.SeedAsync(dbContext =>
        {
            dbContext.GroupMessages.Add(PreviewMessage("e1", "only", unsent: true));
            return Task.CompletedTask;
        });
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.Groups.SingleAsync()).LastMessageId = 999_999;
        });

        var group = Assert.Single((await _fixture.Client.GetFromJsonAsync<List<GroupDto>>("/api/groups"))!);

        Assert.Equal("only", group.LastMessagePreview);
        Assert.True(group.LastMessageIsUnsent);
    }
}
