using System.Net.Http.Json;
using MessageService.Models;
using MessageService.Web.Controllers.Api;
using MessageService.Web.Dtos;
using MessageService.Web.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace MessageService.Web.Tests.Api;

public class MessagesControllerTests : IDisposable
{
    private const string GroupId = "G1";
    private readonly WebAppFactoryFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private static GroupMessage TextMessage(string webhookEventId, string userId, DateTimeOffset timestamp, string text) => new()
    {
        WebhookEventId = webhookEventId,
        LineMessageId = webhookEventId,
        GroupId = GroupId,
        UserId = userId,
        MessageType = "text",
        Text = text,
        EventTimestamp = timestamp,
        ReceivedAt = timestamp
    };

    [Fact]
    public async Task GetMessages_InitialLoad_ReturnsOnlyWithinDaysWindow_OldestFirst()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            // Id 遞增順序要跟 EventTimestamp 一致才符合真實情境（訊息依 LINE 送達順序寫入）
            dbContext.GroupMessages.Add(TextMessage("e3", "U1", now.AddDays(-10), "too-old"));
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now.AddDays(-1), "recent-1"));
            dbContext.GroupMessages.Add(TextMessage("e2", "U1", now.AddHours(-1), "recent-2"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        Assert.Equal(2, page!.Messages.Count);
        Assert.Equal("recent-1", page.Messages[0].Text);
        Assert.Equal("recent-2", page.Messages[1].Text);
        Assert.True(page.HasMore);
        Assert.Equal(page.Messages[1].Id, page.LatestId);
    }

    [Fact]
    public async Task GetMessages_InitialLoad_EmptyWindowButOlderHistoryExists_StillReturnsLatestId()
    {
        // 群組在顯示視窗內剛好沒有訊息時，前端輪詢仍需要一個基準 id 才能偵測後續新訊息
        var now = DateTimeOffset.UtcNow;
        long oldMessageId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            var oldMessage = TextMessage("e1", "U1", now.AddDays(-10), "too-old-to-show");
            dbContext.GroupMessages.Add(oldMessage);
            await dbContext.SaveChangesAsync();
            oldMessageId = oldMessage.Id;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.Empty(page!.Messages);
        Assert.Equal(oldMessageId, page.LatestId);
    }

    [Fact]
    public async Task GetMessages_BeforeIdOrAfterId_LatestIdIsNull()
    {
        var now = DateTimeOffset.UtcNow;
        long messageId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            var message = TextMessage("e1", "U1", now, "hi");
            dbContext.GroupMessages.Add(message);
            await dbContext.SaveChangesAsync();
            messageId = message.Id;
        });

        var afterPage = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?afterId={messageId}");
        Assert.Null(afterPage!.LatestId);

        var beforePage = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?beforeId={messageId}&days=3");
        Assert.Null(beforePage!.LatestId);
    }

    [Fact]
    public async Task GetMessages_NoOlderHistory_HasMoreIsFalse()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "only-message"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.False(page!.HasMore);
    }

    [Fact]
    public async Task GetMessages_BeforeId_ReturnsOlderMessagesWithinWindow()
    {
        var now = DateTimeOffset.UtcNow;
        long cursorId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            // Id 遞增順序要跟 EventTimestamp 一致才符合真實情境（訊息依 LINE 送達順序寫入）
            var tooOld = TextMessage("e3", "U1", now.AddDays(-20), "too-old-for-window");
            var older = TextMessage("e1", "U1", now.AddDays(-5), "older");
            var cursor = TextMessage("e2", "U1", now.AddDays(-1), "cursor");
            dbContext.GroupMessages.AddRange(tooOld, older, cursor);
            await dbContext.SaveChangesAsync();
            cursorId = cursor.Id;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?beforeId={cursorId}&days=7");

        var message = Assert.Single(page!.Messages);
        Assert.Equal("older", message.Text);
        Assert.True(page.HasMore); // too-old-for-window still exists further back
    }

    [Fact]
    public async Task GetMessages_BeforeId_GapLongerThanWindow_StillReturnsNextOlderMessage()
    {
        // 群組沉寂比一個視窗還久時，若死守「游標時間往前 days 天」會永遠回空、游標不前進，
        // 使用者按「載入更早」就會毫無反應
        var now = DateTimeOffset.UtcNow;
        long cursorId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            var ancient = TextMessage("e1", "U1", now.AddDays(-90), "90 天前");
            var cursor = TextMessage("e2", "U1", now.AddDays(-1), "昨天");
            dbContext.GroupMessages.AddRange(ancient, cursor);
            await dbContext.SaveChangesAsync();
            cursorId = cursor.Id;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?beforeId={cursorId}&days=7");

        var message = Assert.Single(page!.Messages);
        Assert.Equal("90 天前", message.Text);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task GetMessages_AfterId_ReturnsOnlyNewerMessages()
    {
        var now = DateTimeOffset.UtcNow;
        long firstId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            var first = TextMessage("e1", "U1", now.AddMinutes(-2), "first");
            var second = TextMessage("e2", "U1", now.AddMinutes(-1), "second");
            dbContext.GroupMessages.AddRange(first, second);
            await dbContext.SaveChangesAsync();
            firstId = first.Id;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?afterId={firstId}");

        var message = Assert.Single(page!.Messages);
        Assert.Equal("second", message.Text);
    }

    [Fact]
    public async Task GetMessages_DisplayName_ShowsRealNameByDefault_AndFallsBackToUserIdWhenNoCachedProfile()
    {
        // 預設 ViewerSettings.NameDisplayMode = Original（migration 種子值）
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMembers.Add(new GroupMember { GroupId = GroupId, UserId = "U1", DisplayName = "小明", UpdatedAt = now });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "hi"));
            dbContext.GroupMessages.Add(TextMessage("e2", "U2", now, "hi2"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.Equal("小明", page!.Messages.Single(m => m.UserId == "U1").DisplayName);
        // 還沒快取到 profile 的成員只能顯示 LINE UserId 本身——這正是預設不再用 MaskMiddle 的理由：
        // 遮蔽這串 ID 只會得到看起來像故障的 U****…，見 ViewerSettings.NameDisplayMode
        Assert.Equal("U2", page.Messages.Single(m => m.UserId == "U2").DisplayName);
    }

    [Fact]
    public async Task GetMessages_DisplayName_IsMasked_WhenMaskMiddleSelected()
    {
        // 驗證 MaskingService 真的有接進這支 API，不是只有預設值那條路走得通
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            var settings = await dbContext.ViewerSettings.SingleAsync();
            settings.NameDisplayMode = NameDisplayMode.MaskMiddle;
            dbContext.GroupMembers.Add(new GroupMember { GroupId = GroupId, UserId = "U1", DisplayName = "小明", UpdatedAt = now });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "hi"));
            dbContext.GroupMessages.Add(TextMessage("e2", "U2", now, "hi2"));
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.Equal("小*", page!.Messages.Single(m => m.UserId == "U1").DisplayName);
        Assert.Equal("U*", page.Messages.Single(m => m.UserId == "U2").DisplayName);
    }

    [Fact]
    public async Task GetMessages_Text_IsMaskedByActiveKeywordRules()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.MaskKeywords.Add(new MaskKeyword { Keyword = "密碼", ApplyToAllGroups = true });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "我的密碼是1234"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.Equal("我的**是1234", Assert.Single(page!.Messages).Text);
    }

    [Fact]
    public async Task GetMessages_ImageMessage_IncludesContentInfo()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = GroupId, MessageType = "image",
                EventTimestamp = now, ReceivedAt = now,
                Content = new MessageContent { DownloadStatus = DownloadStatus.Pending }
            });
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        var message = Assert.Single(page!.Messages);
        Assert.NotNull(message.Content);
        Assert.Equal("Pending", message.Content!.DownloadStatus);
    }

    [Fact]
    public async Task GetMessages_StickerMessage_IncludesStickerId()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = GroupId, MessageType = "sticker",
                Text = "(貼圖)", StickerId = "52002734", PackageId = "11537",
                EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        var message = Assert.Single(page!.Messages);
        Assert.Equal("52002734", message.StickerId);
    }

    [Fact]
    public async Task GetMessages_HistoricalStickerWithoutId_StickerIdIsNull()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = GroupId, MessageType = "sticker",
                Text = "(貼圖)", EventTimestamp = now, ReceivedAt = now
            });
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        var message = Assert.Single(page!.Messages);
        Assert.Null(message.StickerId);
        Assert.Equal("(貼圖)", message.Text);
    }

    [Fact]
    public async Task GetStatuses_ReturnsCurrentStatusForRequestedIds()
    {
        long contentId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            var groupMessage = new GroupMessage
            {
                WebhookEventId = "e1", LineMessageId = "m1", GroupId = GroupId, MessageType = "image",
                EventTimestamp = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow,
                Content = new MessageContent { DownloadStatus = DownloadStatus.Completed, ContentType = "image/png" }
            };
            dbContext.GroupMessages.Add(groupMessage);
            await dbContext.SaveChangesAsync();
            contentId = groupMessage.Content.Id;
        });

        var statuses = await _fixture.Client.GetFromJsonAsync<List<MessageStatusDto>>($"/api/messages/statuses?ids={contentId}");

        var status = Assert.Single(statuses!);
        Assert.Equal("Completed", status.DownloadStatus);
        Assert.Equal("image/png", status.ContentType);
    }

    [Fact]
    public async Task GetStatuses_EmptyIds_ReturnsEmptyList()
    {
        var statuses = await _fixture.Client.GetFromJsonAsync<List<MessageStatusDto>>("/api/messages/statuses?ids=");

        Assert.NotNull(statuses);
        Assert.Empty(statuses!);
    }

    [Fact]
    public async Task GetStatuses_UpToMaxStatusIds_ReturnsSuccess()
    {
        var ids = string.Join(",", Enumerable.Range(1, MessagesController.MaxStatusIds));
        var response = await _fixture.Client.GetAsync($"/api/messages/statuses?ids={ids}");

        Assert.True(response.IsSuccessStatusCode);
        var statuses = await response.Content.ReadFromJsonAsync<List<MessageStatusDto>>();
        Assert.NotNull(statuses);
    }

    [Fact]
    public async Task GetStatuses_ExceedsMaxStatusIds_ReturnsBadRequest()
    {
        var ids = string.Join(",", Enumerable.Range(1, MessagesController.MaxStatusIds + 1));
        var response = await _fixture.Client.GetAsync($"/api/messages/statuses?ids={ids}");

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetMessages_OriginalMode_RevealsRealPictureUrlAndFallbackIcon()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.Original;
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U1", DisplayName = "小明", PictureUrl = "https://example.com/u1.jpg", Picture = new GroupMemberPicture { GroupId = GroupId, UserId = "U1", Content = new byte[] { 0x00 } }, UpdatedAt = now
            });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "hi"));
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        var message = Assert.Single(page!.Messages);
        Assert.Equal("小明", message.DisplayName);
        Assert.Equal($"api/groups/{GroupId}/members/U1/avatar", message.PictureUrl);
        Assert.False(string.IsNullOrEmpty(message.AvatarIcon)); // fallback key for onerror
    }

    [Theory]
    [InlineData("MaskMiddle")]
    [InlineData("CustomAlias")]
    public async Task GetMessages_NonOriginalMaskingModes_NeverExposeRealPictureUrl(string mode)
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = Enum.Parse<NameDisplayMode>(mode);
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U1", DisplayName = "小明", PictureUrl = "https://example.com/u1.jpg", UpdatedAt = now
            });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "hi"));
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        var message = Assert.Single(page!.Messages);
        Assert.Null(message.PictureUrl);
        Assert.False(string.IsNullOrEmpty(message.AvatarIcon));
    }

    [Fact]
    public async Task GetMessages_AnonymousMode_DisplayNameIsAnimalLabel_AndPictureUrlIsNull()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.Anonymous;
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U1", DisplayName = "小明", PictureUrl = "https://example.com/u1.jpg", UpdatedAt = now
            });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "hi"));
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        var message = Assert.Single(page!.Messages);
        Assert.NotEqual("小明", message.DisplayName);
        Assert.DoesNotContain("U1", message.DisplayName);
        Assert.Null(message.PictureUrl);
        Assert.False(string.IsNullOrEmpty(message.AvatarIcon));
    }

    [Fact]
    public async Task GetMessages_AnonymousMode_SameUserAcrossTwoRequests_KeepsSameLabelAndIcon()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.Anonymous;
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "first"));
        });

        var firstPage = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");
        var firstMessage = firstPage!.Messages.Single();

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(TextMessage("e2", "U1", now.AddMinutes(1), "second"));
        });

        var secondPage = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");
        var secondMessage = secondPage!.Messages.Single(m => m.Text == "second");

        Assert.Equal(firstMessage.DisplayName, secondMessage.DisplayName);
        Assert.Equal(firstMessage.AvatarIcon, secondMessage.AvatarIcon);
    }

    // === MessageWindowLimit 硬上限：忙碌群組單次回應不該無上限膨脹，見 MessagesController ===

    [Fact]
    public async Task GetMessages_InitialLoad_WithinWindowLimit_TruncatedIsFalse()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now, "hi"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.False(page!.Truncated);
    }

    [Fact]
    public async Task GetMessages_InitialLoad_ExceedsWindowLimit_ReturnsMostRecentAndSetsTruncated()
    {
        var now = DateTimeOffset.UtcNow;
        const int total = MessagesController.MessageWindowLimit + 2;
        await _fixture.SeedAsync(async dbContext =>
        {
            // Id 遞增＝時間遞增：i 越大越晚到達（越新）
            for (var i = 0; i < total; i++)
            {
                dbContext.GroupMessages.Add(TextMessage($"e{i}", "U1", now.AddSeconds(-(total - i)), $"msg-{i}"));
            }
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.Equal(MessagesController.MessageWindowLimit, page!.Messages.Count);
        Assert.True(page.Truncated);
        // 截斷保留的是「最近」那批：最舊的兩則（msg-0/msg-1）被丟棄
        Assert.Equal($"msg-{total - MessagesController.MessageWindowLimit}", page.Messages[0].Text);
        Assert.Equal($"msg-{total - 1}", page.Messages[^1].Text);
        // 被丟棄的兩則比目前顯示範圍更舊，hasMore 要能偵測到
        Assert.True(page.HasMore);
    }

    [Fact]
    public async Task GetMessages_BeforeId_ExceedsWindowLimit_KeepsMessagesClosestToCursor()
    {
        var now = DateTimeOffset.UtcNow;
        const int total = MessagesController.MessageWindowLimit + 2;
        long cursorId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            for (var i = 0; i < total; i++)
            {
                dbContext.GroupMessages.Add(TextMessage($"e{i}", "U1", now.AddSeconds(-(total + 1 - i)), $"msg-{i}"));
            }
            var cursor = TextMessage("cursor", "U1", now, "cursor-message");
            dbContext.GroupMessages.Add(cursor);
            await dbContext.SaveChangesAsync();
            cursorId = cursor.Id;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?beforeId={cursorId}&days={MessagesController.MaxDays}");

        Assert.Equal(MessagesController.MessageWindowLimit, page!.Messages.Count);
        Assert.True(page.Truncated);
        // 離游標最近的保留：最舊的兩則（msg-0/msg-1）被丟棄，不是離游標最遠的那批
        Assert.Equal($"msg-{total - MessagesController.MessageWindowLimit}", page.Messages[0].Text);
        Assert.Equal($"msg-{total - 1}", page.Messages[^1].Text);
    }

    [Fact]
    public async Task GetMessages_AfterId_ExceedsWindowLimit_KeepsOldestFirstAndSetsTruncated()
    {
        var now = DateTimeOffset.UtcNow;
        const int total = MessagesController.MessageWindowLimit + 2;
        long baselineId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            var baseline = TextMessage("baseline", "U1", now.AddSeconds(-(total + 1)), "baseline");
            dbContext.GroupMessages.Add(baseline);
            await dbContext.SaveChangesAsync();
            baselineId = baseline.Id;

            for (var i = 0; i < total; i++)
            {
                dbContext.GroupMessages.Add(TextMessage($"e{i}", "U1", now.AddSeconds(-(total - i)), $"msg-{i}"));
            }
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?afterId={baselineId}");

        Assert.Equal(MessagesController.MessageWindowLimit, page!.Messages.Count);
        Assert.True(page.Truncated);
        // afterId 保留離游標最近、時間最早的那批，讓輪詢下一輪能從這裡接續，不會跳過中間的訊息
        Assert.Equal("msg-0", page.Messages[0].Text);
        Assert.Equal($"msg-{MessagesController.MessageWindowLimit - 1}", page.Messages[^1].Text);
    }

    [Fact]
    public async Task GetMessages_AroundId_ExceedsWindowLimit_KeepsMessagesClosestToAnchorAndSetsTruncated()
    {
        var now = DateTimeOffset.UtcNow;
        const int perSide = MessagesController.MessageWindowLimit;
        long anchorId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            for (var i = 0; i < perSide; i++)
            {
                dbContext.GroupMessages.Add(TextMessage($"before-{i}", "U1", now.AddSeconds(-(perSide - i)), $"before-{i}"));
            }
            var anchor = TextMessage("anchor", "U1", now, "anchor");
            dbContext.GroupMessages.Add(anchor);
            await dbContext.SaveChangesAsync();
            anchorId = anchor.Id;

            for (var i = 0; i < perSide; i++)
            {
                dbContext.GroupMessages.Add(TextMessage($"after-{i}", "U1", now.AddSeconds(i + 1), $"after-{i}"));
            }
            await dbContext.SaveChangesAsync();
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?aroundId={anchorId}&days={MessagesController.MaxDays}");

        Assert.Equal(MessagesController.MessageWindowLimit, page!.Messages.Count);
        Assert.True(page.Truncated);
        Assert.Contains(page.Messages, m => m.Text == "anchor");
    }

    [Fact]
    public async Task GetMessages_AroundId_AnchorAtOldestMessage_OtherSideDoesNotBorrowUnusedQuota()
    {
        // 錨點在群組最早的訊息：older 側只有錨點本身（1 則），newer 側即使有超過半窗
        // 額度的訊息可撈，也只能拿到自己那一半（MessageWindowLimit/2），不會把 older 側沒用完
        // 的額度借過來——這是問題6兩段式查詢刻意的語意差異，見 GetMessagesAroundAnchorAsync 註解
        var now = DateTimeOffset.UtcNow;
        const int halfWindow = MessagesController.MessageWindowLimit / 2;
        long anchorId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            var anchor = TextMessage("anchor", "U1", now, "anchor");
            dbContext.GroupMessages.Add(anchor);
            await dbContext.SaveChangesAsync();
            anchorId = anchor.Id;

            for (var i = 0; i < halfWindow + 50; i++)
            {
                dbContext.GroupMessages.Add(TextMessage($"after-{i}", "U1", now.AddSeconds(i + 1), $"after-{i}"));
            }
            await dbContext.SaveChangesAsync();
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?aroundId={anchorId}");

        // older 側：只有錨點本身 1 則。newer 側：截斷到半窗，不因為 older 側只用了 1 則
        // 就多給 newer 側 (halfWindow - 1) 則的補償額度
        Assert.Equal(1 + halfWindow, page!.Messages.Count);
        Assert.True(page.Truncated);
        Assert.Equal("anchor", page.Messages[0].Text);
    }

    [Fact]
    public async Task GetMessages_AroundId_FewMessagesOnBothSides_ReturnsAllWithoutTruncation()
    {
        var now = DateTimeOffset.UtcNow;
        long anchorId = 0;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMessages.Add(TextMessage("before-1", "U1", now.AddMinutes(-2), "before-1"));
            dbContext.GroupMessages.Add(TextMessage("before-2", "U1", now.AddMinutes(-1), "before-2"));
            var anchor = TextMessage("anchor", "U1", now, "anchor");
            dbContext.GroupMessages.Add(anchor);
            dbContext.GroupMessages.Add(TextMessage("after-1", "U1", now.AddMinutes(1), "after-1"));
            await dbContext.SaveChangesAsync();
            anchorId = anchor.Id;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?aroundId={anchorId}");

        Assert.Equal(["before-1", "before-2", "anchor", "after-1"], page!.Messages.Select(m => m.Text));
        Assert.False(page.Truncated);
    }

    [Fact]
    public async Task GetMessages_MemberCached_ProfileResolvedIsTrue_AndUncached_IsFalse()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U1", DisplayName = "小明", UpdatedAt = now
            });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now.AddMinutes(1), "msg-u1"));
            dbContext.GroupMessages.Add(TextMessage("e2", "U2", now.AddMinutes(2), "msg-u2"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        var msgU1 = page!.Messages.Single(m => m.UserId == "U1");
        var msgU2 = page.Messages.Single(m => m.UserId == "U2");

        Assert.True(msgU1.ProfileResolved);
        Assert.False(msgU2.ProfileResolved);
    }

    [Fact]
    public async Task GetMessages_OriginalMode_ProfileResolvedWaitsForPictureDownload()
    {
        // 名稱先到、圖檔還沒下載成功的人不能算已解析——前端一旦停止輪詢，之後補齊的頭貼
        // 就要重新整理才看得到。LINE 端沒有頭貼（PictureUrl 空）的人沒東西可等，直接算已解析
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.Original;
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U_PENDING", DisplayName = "圖還沒好", UpdatedAt = now,
                PictureUrl = "https://example.com/p.png"
            });
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U_NO_PIC", DisplayName = "沒頭貼", UpdatedAt = now,
                PictureUrl = null
            });
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U_DONE", DisplayName = "圖好了", UpdatedAt = now,
                PictureUrl = "https://example.com/p.png",
                Picture = new GroupMemberPicture { GroupId = GroupId, UserId = "U_DONE", Content = [1, 2, 3] }
            });
            dbContext.GroupMessages.Add(TextMessage("e1", "U_PENDING", now.AddMinutes(1), "a"));
            dbContext.GroupMessages.Add(TextMessage("e2", "U_NO_PIC", now.AddMinutes(2), "b"));
            dbContext.GroupMessages.Add(TextMessage("e3", "U_DONE", now.AddMinutes(3), "c"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.False(page!.Messages.Single(m => m.UserId == "U_PENDING").ProfileResolved);
        Assert.True(page.Messages.Single(m => m.UserId == "U_NO_PIC").ProfileResolved);
        Assert.True(page.Messages.Single(m => m.UserId == "U_DONE").ProfileResolved);
    }

    [Fact]
    public async Task GetMessages_MaskMiddleMode_PendingPictureDoesNotBlockResolution()
    {
        // 非 Original 模式不顯示真實頭貼，圖檔有沒有下載完與畫面無關，名稱到了就是最終值
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.MaskMiddle;
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U1", DisplayName = "王小明", UpdatedAt = now,
                PictureUrl = "https://example.com/p.png"
            });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now.AddMinutes(1), "a"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.True(page!.Messages.Single(m => m.UserId == "U1").ProfileResolved);
    }

    [Fact]
    public async Task GetMessages_AnonymousMode_AssignedIdentityCountsAsResolved()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            (await dbContext.ViewerSettings.SingleAsync()).NameDisplayMode = NameDisplayMode.Anonymous;
            dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = GroupId, UserId = "U1", DisplayName = "小明", UpdatedAt = now
            });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now.AddMinutes(1), "msg-u1"));
            dbContext.GroupMessages.Add(TextMessage("e2", "U2", now.AddMinutes(2), "msg-u2"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        var msgU1 = page!.Messages.Single(m => m.UserId == "U1");
        var msgU2 = page.Messages.Single(m => m.UserId == "U2");

        // 匿名模式顯示的是代號、根本不看真名，所以只要代號已指派就是最終顯示值——
        // 兩個人都算已解析，包含 profile 還沒快取的 U2。若這裡回 false，
        // 前端會把他永遠留在待解析集合裡每 30 秒空打一次請求，而畫面上什麼都不會變
        Assert.True(msgU1.ProfileResolved);
        Assert.True(msgU2.ProfileResolved);
    }

    // ==========================================
    // B1: 隱藏規則與游標契約
    // ==========================================

    [Fact]
    public async Task GetMessages_HideKeyword_MatchesSubstring_ExcludesMatchingMessages()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "機密",
                ApplyToAllGroups = true
            });
            dbContext.GroupMessages.Add(TextMessage("e1", "U1", now.AddMinutes(1), "這是公開訊息"));
            dbContext.GroupMessages.Add(TextMessage("e2", "U1", now.AddMinutes(2), "含有機密內容不要看"));
            dbContext.GroupMessages.Add(TextMessage("e3", "U1", now.AddMinutes(3), "另一則普通訊息"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        Assert.Equal(2, page!.Messages.Count);
        Assert.DoesNotContain(page.Messages, m => m.Text != null && m.Text.Contains("機密"));
        Assert.Contains(page.Messages, m => m.Text == "這是公開訊息");
        Assert.Contains(page.Messages, m => m.Text == "另一則普通訊息");
    }

    [Fact]
    public async Task GetMessages_HideUser_GlobalAndScoped_ExcludesUserMessages()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideUser,
                UserId = "U_GLOBAL",
                ApplyToAllGroups = true
            });
            var scopedRule = new ViewerRule
            {
                Kind = ViewerRuleKind.HideUser,
                UserId = "U_LOCAL",
                ApplyToAllGroups = false
            };
            scopedRule.Groups.Add(new ViewerRuleGroup { GroupId = GroupId });
            dbContext.ViewerRules.Add(scopedRule);

            dbContext.GroupMessages.Add(TextMessage("e1", "U_NORMAL", now.AddMinutes(1), "正常發言"));
            dbContext.GroupMessages.Add(TextMessage("e2", "U_GLOBAL", now.AddMinutes(2), "全域隱藏人員的訊息"));
            dbContext.GroupMessages.Add(TextMessage("e3", "U_LOCAL", now.AddMinutes(3), "單一群組隱藏人員的訊息"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        var msg = Assert.Single(page!.Messages);
        Assert.Equal("U_NORMAL", msg.UserId);
        Assert.Equal("正常發言", msg.Text);
    }

    [Fact]
    public async Task GetMessages_GroupScopedHideRule_DoesNotAffectOtherGroups()
    {
        var now = DateTimeOffset.UtcNow;
        const string otherGroupId = "G_OTHER";
        await _fixture.SeedAsync(async dbContext =>
        {
            var userRule = new ViewerRule
            {
                Kind = ViewerRuleKind.HideUser,
                UserId = "U_LOCAL",
                ApplyToAllGroups = false
            };
            userRule.Groups.Add(new ViewerRuleGroup { GroupId = GroupId });
            dbContext.ViewerRules.Add(userRule);

            var keywordRule = new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "群組限定關鍵字",
                ApplyToAllGroups = false
            };
            keywordRule.Groups.Add(new ViewerRuleGroup { GroupId = GroupId });
            dbContext.ViewerRules.Add(keywordRule);

            // 在 G_OTHER 群組發訊息（包含相同人員與相同關鍵字）
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1",
                LineMessageId = "m1",
                GroupId = otherGroupId,
                UserId = "U_LOCAL",
                MessageType = "text",
                Text = "包含群組限定關鍵字但在其他群組",
                EventTimestamp = now.AddMinutes(1),
                ReceivedAt = now.AddMinutes(1)
            });
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{otherGroupId}/messages?days=3");

        Assert.NotNull(page);
        var msg = Assert.Single(page!.Messages);
        Assert.Equal("U_LOCAL", msg.UserId);
        Assert.Equal("包含群組限定關鍵字但在其他群組", msg.Text);
    }

    [Fact]
    public async Task GetMessages_NonTextMessages_NotAffectedByKeywordRules_ButAffectedByUserRules()
    {
        var now = DateTimeOffset.UtcNow;
        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "keyword",
                ApplyToAllGroups = true
            });
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideUser,
                UserId = "U_HIDDEN",
                ApplyToAllGroups = true
            });

            // 貼圖訊息（Text 為 null）
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1",
                LineMessageId = "m1",
                GroupId = GroupId,
                UserId = "U_NORMAL",
                MessageType = "sticker",
                StickerId = "stk-1",
                EventTimestamp = now.AddMinutes(1),
                ReceivedAt = now.AddMinutes(1)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2",
                LineMessageId = "m2",
                GroupId = GroupId,
                UserId = "U_HIDDEN",
                MessageType = "sticker",
                StickerId = "stk-2",
                EventTimestamp = now.AddMinutes(2),
                ReceivedAt = now.AddMinutes(2)
            });
            dbContext.GroupMessages.Add(TextMessage("e3", "U_NORMAL", now.AddMinutes(3), "text with keyword"));
            await Task.CompletedTask;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        var msg = Assert.Single(page!.Messages);
        Assert.Equal("sticker", msg.MessageType);
        Assert.Equal("stk-1", msg.StickerId);
        Assert.Equal("U_NORMAL", msg.UserId);
    }

    [Fact]
    public async Task GetMessages_EncryptionEnabled_KeywordHideStillEffective()
    {
        const string key = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
        using var encFixture = new WebAppFactoryFixture(encryptionKey: key);
        var now = DateTimeOffset.UtcNow;

        await encFixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "密碼",
                ApplyToAllGroups = true
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e1",
                LineMessageId = "m1",
                GroupId = GroupId,
                UserId = "U1",
                MessageType = "text",
                Text = "我的密碼是1234",
                EventTimestamp = now.AddMinutes(1),
                ReceivedAt = now.AddMinutes(1)
            });
            dbContext.GroupMessages.Add(new GroupMessage
            {
                WebhookEventId = "e2",
                LineMessageId = "m2",
                GroupId = GroupId,
                UserId = "U1",
                MessageType = "text",
                Text = "公開的問候訊息",
                EventTimestamp = now.AddMinutes(2),
                ReceivedAt = now.AddMinutes(2)
            });
            await Task.CompletedTask;
        });

        var page = await encFixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        var msg = Assert.Single(page!.Messages);
        Assert.Equal("公開的問候訊息", msg.Text);
    }

    [Fact]
    public async Task GetMessages_AfterId_ReturnsLatestId()
    {
        var now = DateTimeOffset.UtcNow;
        long firstId = 0;
        long secondId = 0;
        long thirdId = 0;

        await _fixture.SeedAsync(async dbContext =>
        {
            var msg1 = TextMessage("e1", "U1", now.AddMinutes(1), "msg-1");
            var msg2 = TextMessage("e2", "U1", now.AddMinutes(2), "msg-2");
            var msg3 = TextMessage("e3", "U1", now.AddMinutes(3), "msg-3");
            dbContext.GroupMessages.AddRange(msg1, msg2, msg3);
            await dbContext.SaveChangesAsync();
            firstId = msg1.Id;
            secondId = msg2.Id;
            thirdId = msg3.Id;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?afterId={firstId}");

        Assert.NotNull(page);
        Assert.Equal(2, page!.Messages.Count);
        Assert.Equal(thirdId, page.LatestId);
        Assert.Equal(secondId, page.OldestId);
    }

    [Fact]
    public async Task GetMessages_OldestId_ReflectsUnfilteredSetMinimumId()
    {
        var now = DateTimeOffset.UtcNow;
        long oldestHiddenId = 0;
        long visibleId = 0;

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "hide-me",
                ApplyToAllGroups = true
            });

            var msg1 = TextMessage("e1", "U1", now.AddMinutes(1), "hide-me-1");
            var msg2 = TextMessage("e2", "U1", now.AddMinutes(2), "hide-me-2");
            var msg3 = TextMessage("e3", "U1", now.AddMinutes(3), "visible-message");
            dbContext.GroupMessages.AddRange(msg1, msg2, msg3);
            await dbContext.SaveChangesAsync();
            oldestHiddenId = msg1.Id;
            visibleId = msg3.Id;
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        var visibleMsg = Assert.Single(page!.Messages);
        Assert.Equal(visibleId, visibleMsg.Id);
        // OldestId 必須是未過濾集合的最小 Id（即被隱藏的 msg1），而非第一則可見訊息的 Id
        Assert.Equal(oldestHiddenId, page.OldestId);
        Assert.Equal(visibleId, page.LatestId);
    }

    [Fact]
    public async Task GetMessages_BeforeId_AllMessagesInPageFiltered_RefetchesUntilVisible()
    {
        var now = DateTimeOffset.UtcNow;
        long cursorId = 0;
        long visibleOlderId = 0;

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "filter-me",
                ApplyToAllGroups = true
            });

            // 很久以前的明文可見訊息
            var visibleOlder = TextMessage("e1", "U1", now.AddDays(-10), "visible-older");
            // 緊鄰游標的兩則訊息（全部命中隱藏關鍵字）
            var hidden1 = TextMessage("e2", "U1", now.AddDays(-2), "filter-me-1");
            var hidden2 = TextMessage("e3", "U1", now.AddDays(-1), "filter-me-2");
            var cursor = TextMessage("e4", "U1", now, "cursor");

            dbContext.GroupMessages.AddRange(visibleOlder, hidden1, hidden2, cursor);
            await dbContext.SaveChangesAsync();
            cursorId = cursor.Id;
            visibleOlderId = visibleOlder.Id;
        });

        // 查詢 beforeId={cursorId}，第一頁（hidden1, hidden2）全部被隱藏，但還有更早的 visibleOlder，
        // 應自動續撈並在同一次請求內回傳 visibleOlder
        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?beforeId={cursorId}&days=3");

        Assert.NotNull(page);
        var msg = Assert.Single(page!.Messages);
        Assert.Equal(visibleOlderId, msg.Id);
        Assert.Equal("visible-older", msg.Text);
        Assert.Equal(visibleOlderId, page.OldestId);
    }

    [Fact]
    public async Task GetMessages_RefetchLimit_EntireGroupHidden_StopsAfter5IterationsAndReturnsEmpty()
    {
        var now = DateTimeOffset.UtcNow;
        long cursorId = 0;

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "hidden-content",
                ApplyToAllGroups = true
            });

            // 建立 7 個不同時間點的訊息（彼此間隔超過天數視窗，觸發 nextOlder 跨窗），全部含隱藏關鍵字
            for (var i = 7; i >= 1; i--)
            {
                dbContext.GroupMessages.Add(TextMessage($"e{i}", "U1", now.AddDays(-i * 5), $"hidden-content-{i}"));
            }

            var cursor = TextMessage("e-cursor", "U1", now, "cursor");
            dbContext.GroupMessages.Add(cursor);
            await dbContext.SaveChangesAsync();
            cursorId = cursor.Id;
        });

        // 當群組訊息全部被隱藏時，續撈最多 5 次後停止，正常回傳空訊息而不超時
        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>(
            $"/api/groups/{GroupId}/messages?beforeId={cursorId}&days=3");

        Assert.NotNull(page);
        Assert.Empty(page!.Messages);
        Assert.NotNull(page.OldestId);
    }

    [Fact]
    public async Task GetMessages_Truncated_DeterminedByUnfilteredSet()
    {
        var now = DateTimeOffset.UtcNow;

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "hide-batch",
                ApplyToAllGroups = true
            });

            // 產生 501 則訊息（超過 MessageWindowLimit = 500）
            // 其中前 50 筆含隱藏關鍵字
            var messages = Enumerable.Range(1, 501)
                .Select(i => TextMessage(
                    $"trunc-{i}",
                    "U1",
                    now.AddMinutes(i),
                    i <= 50 ? $"hide-batch-{i}" : $"normal-{i}"))
                .ToList();

            dbContext.GroupMessages.AddRange(messages);
            await dbContext.SaveChangesAsync();
        });

        var page = await _fixture.Client.GetFromJsonAsync<MessagesPageDto>($"/api/groups/{GroupId}/messages?days=3");

        Assert.NotNull(page);
        // Truncated 依未過濾集合判定：DB 撈出超過 500 筆即為 true
        Assert.True(page!.Truncated);
    }

    [Fact]
    public async Task GetMessages_AroundId_AnchorMessageHidden_Returns404()
    {
        var now = DateTimeOffset.UtcNow;
        long hiddenByKeywordId = 0;
        long hiddenByUserId = 0;

        await _fixture.SeedAsync(async dbContext =>
        {
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideKeyword,
                Keyword = "secret-anchor",
                ApplyToAllGroups = true
            });
            dbContext.ViewerRules.Add(new ViewerRule
            {
                Kind = ViewerRuleKind.HideUser,
                UserId = "U_HIDDEN_ANCHOR",
                ApplyToAllGroups = true
            });

            var msgKeyword = TextMessage("e1", "U1", now.AddMinutes(1), "secret-anchor-msg");
            var msgUser = TextMessage("e2", "U_HIDDEN_ANCHOR", now.AddMinutes(2), "msg-by-hidden-user");
            dbContext.GroupMessages.AddRange(msgKeyword, msgUser);
            await dbContext.SaveChangesAsync();
            hiddenByKeywordId = msgKeyword.Id;
            hiddenByUserId = msgUser.Id;
        });

        var keywordResp = await _fixture.Client.GetAsync($"/api/groups/{GroupId}/messages?aroundId={hiddenByKeywordId}");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, keywordResp.StatusCode);

        var userResp = await _fixture.Client.GetAsync($"/api/groups/{GroupId}/messages?aroundId={hiddenByUserId}");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, userResp.StatusCode);
    }
}
