using MessageService.Data;
using MessageService.Models;
using MessageService.Options;
using MessageService.Services;
using MessageService.Web.Dtos;
using MessageService.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MessageService.Web.Controllers.Api;

// 只在檢視端能力開啟時才存在（見 DeploymentCapabilities.ViewerEnabled／DeploymentModeConvention）
[ApiController]
[Route("api/settings")]
[RequiresCapability(Capability.Viewer)]
public class SettingsController(
    MessageDbContext dbContext,
    IMaskingService maskingService,
    IOptions<HeartbeatOptions> heartbeatOptions,
    IOptions<MonitoringOptions> monitoringOptions,
    DatabaseStartupDecision databaseStartupDecision,
    ILogger<SettingsController> logger)
    : ControllerBase
{
    // 只有本機這台主機的救場狀態（見 DatabaseStartupDecision 的單例說明：只在啟動時決定一次，
    // 行程存續期間不變）——不是跨主機彙整，AllInOne 以外的模式一律回報「沒有觸發」
    [HttpGet("database-status")]
    public ActionResult<DatabaseStatusDto> GetDatabaseStatus() =>
        Ok(new DatabaseStatusDto(
            databaseStartupDecision.EffectiveProvider,
            databaseStartupDecision.SqliteFallbackTriggered,
            databaseStartupDecision.SqliteFallbackReason));


    [HttpGet("display")]
    public async Task<ActionResult<DisplaySettingsDto>> GetDisplaySettings(CancellationToken cancellationToken)
    {
        var settings = await dbContext.ViewerSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == ViewerSettings.SingletonId, cancellationToken);

        return Ok(new DisplaySettingsDto((settings?.NameDisplayMode ?? NameDisplayMode.MaskMiddle).ToString()));
    }

    [HttpPut("display")]
    public async Task<IActionResult> UpdateDisplaySettings(
        [FromBody] DisplaySettingsDto dto, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<NameDisplayMode>(dto.NameDisplayMode, out var mode))
        {
            return BadRequest($"Unknown NameDisplayMode: {dto.NameDisplayMode}");
        }

        var settings = await dbContext.ViewerSettings
            .FirstOrDefaultAsync(v => v.Id == ViewerSettings.SingletonId, cancellationToken);

        if (settings is null)
        {
            dbContext.ViewerSettings.Add(new ViewerSettings { NameDisplayMode = mode });
        }
        else
        {
            settings.NameDisplayMode = mode;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        return NoContent();
    }

    [HttpGet("retention")]
    public async Task<ActionResult<RetentionSettingsDto>> GetRetentionSettings(CancellationToken cancellationToken)
    {
        var settings = await dbContext.ViewerSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == ViewerSettings.SingletonId, cancellationToken);

        return Ok(new RetentionSettingsDto(settings?.RetentionDays ?? ViewerSettings.DefaultRetentionDays));
    }

    /// <summary>不可逆：改小這個值之後，下次每日清除排程一到就會永久刪除超過這個天數的訊息，
    /// 沒有復原機制。前端要在送出前跟使用者二次確認，見 settings.js。</summary>
    [HttpPut("retention")]
    public async Task<IActionResult> UpdateRetentionSettings(
        [FromBody] RetentionSettingsDto dto, CancellationToken cancellationToken)
    {
        // 用 ViewerSettings.MaxRetentionDays 而不是借 MessagesController.MaxDays——後者的語意是
        // 「查詢視窗最大天數」，跟保留期上限只是剛好同值，將來要能各自調整
        if (dto.RetentionDays is < 1 or > ViewerSettings.MaxRetentionDays)
        {
            return BadRequest($"RetentionDays must be between 1 and {ViewerSettings.MaxRetentionDays}.");
        }

        var settings = await dbContext.ViewerSettings
            .FirstOrDefaultAsync(v => v.Id == ViewerSettings.SingletonId, cancellationToken);

        if (settings is null)
        {
            dbContext.ViewerSettings.Add(new ViewerSettings { RetentionDays = dto.RetentionDays });
        }
        else
        {
            settings.RetentionDays = dto.RetentionDays;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("pii-masking")]
    public async Task<ActionResult<PiiMaskingSettingsDto>> GetPiiMaskingSettings(CancellationToken cancellationToken)
    {
        var settings = await dbContext.ViewerSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == ViewerSettings.SingletonId, cancellationToken);

        // singleton 列不存在時退回類別預設（跟 migration 種子同一個來源），不要在這裡另外硬寫
        // 一份布林值——健保卡預設改關那次，這裡硬寫的 (true,true,true,true) 就跟真正的預設漂移了
        var effective = settings ?? new ViewerSettings();
        return Ok(new PiiMaskingSettingsDto(
            effective.MaskNationalId, effective.MaskMobilePhone, effective.MaskLandline, effective.MaskNhiCard));
    }

    [HttpPut("pii-masking")]
    public async Task<IActionResult> UpdatePiiMaskingSettings(
        [FromBody] PiiMaskingSettingsDto dto, CancellationToken cancellationToken)
    {
        var settings = await dbContext.ViewerSettings
            .FirstOrDefaultAsync(v => v.Id == ViewerSettings.SingletonId, cancellationToken);

        if (settings is null)
        {
            dbContext.ViewerSettings.Add(new ViewerSettings
            {
                MaskNationalId = dto.MaskNationalId,
                MaskMobilePhone = dto.MaskMobilePhone,
                MaskLandline = dto.MaskLandline,
                MaskNhiCard = dto.MaskNhiCard
            });
        }
        else
        {
            settings.MaskNationalId = dto.MaskNationalId;
            settings.MaskMobilePhone = dto.MaskMobilePhone;
            settings.MaskLandline = dto.MaskLandline;
            settings.MaskNhiCard = dto.MaskNhiCard;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        return NoContent();
    }

    [HttpGet("keywords")]
    public async Task<ActionResult<IReadOnlyList<MaskKeywordDto>>> GetKeywords(CancellationToken cancellationToken)
    {
        var keywords = await dbContext.MaskKeywords
            .AsNoTracking()
            .Include(k => k.Groups)
            .OrderBy(k => k.Id)
            .ToListAsync(cancellationToken);

        return Ok(keywords.Select(ToDto).ToList());
    }

    [HttpPost("keywords")]
    public async Task<ActionResult<MaskKeywordDto>> CreateKeyword(
        [FromBody] UpsertMaskKeywordDto dto, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dto.Keyword))
        {
            return BadRequest("Keyword is required.");
        }

        var keyword = new MaskKeyword
        {
            Keyword = dto.Keyword,
            Replacement = string.IsNullOrWhiteSpace(dto.Replacement) ? null : dto.Replacement,
            ApplyToAllGroups = dto.ApplyToAllGroups
        };
        ApplyGroupSelection(keyword, dto);

        dbContext.MaskKeywords.Add(keyword);
        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        LogAudit("新增", nameof(MaskKeyword), keyword.Keyword, keyword.ApplyToAllGroups, keyword.Groups.Count);

        return Ok(ToDto(keyword));
    }

    [HttpPut("keywords/{id:int}")]
    public async Task<IActionResult> UpdateKeyword(
        int id, [FromBody] UpsertMaskKeywordDto dto, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dto.Keyword))
        {
            return BadRequest("Keyword is required.");
        }

        var keyword = await dbContext.MaskKeywords
            .Include(k => k.Groups)
            .FirstOrDefaultAsync(k => k.Id == id, cancellationToken);

        if (keyword is null)
        {
            return NotFound();
        }

        keyword.Keyword = dto.Keyword;
        keyword.Replacement = string.IsNullOrWhiteSpace(dto.Replacement) ? null : dto.Replacement;
        keyword.ApplyToAllGroups = dto.ApplyToAllGroups;
        dbContext.MaskKeywordGroups.RemoveRange(keyword.Groups);
        keyword.Groups.Clear();
        ApplyGroupSelection(keyword, dto);

        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        LogAudit("更新", nameof(MaskKeyword), keyword.Keyword, keyword.ApplyToAllGroups, keyword.Groups.Count);
        return NoContent();
    }

    [HttpDelete("keywords/{id:int}")]
    public async Task<IActionResult> DeleteKeyword(int id, CancellationToken cancellationToken)
    {
        var keyword = await dbContext.MaskKeywords
            .Include(k => k.Groups)
            .FirstOrDefaultAsync(k => k.Id == id, cancellationToken);
        if (keyword is null)
        {
            return NotFound();
        }

        dbContext.MaskKeywords.Remove(keyword);
        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        LogAudit("刪除", nameof(MaskKeyword), keyword.Keyword, keyword.ApplyToAllGroups, keyword.Groups.Count);
        return NoContent();
    }

    [HttpGet("aliases")]
    public async Task<ActionResult<IReadOnlyList<UserAliasDto>>> GetAliases(CancellationToken cancellationToken)
    {
        var aliases = await dbContext.UserAliases
            .OrderBy(a => a.UserId)
            .Select(a => new UserAliasDto(a.UserId, a.Alias))
            .ToListAsync(cancellationToken);

        return Ok(aliases);
    }

    [HttpPut("aliases/{userId}")]
    public async Task<IActionResult> UpsertAlias(
        string userId, [FromBody] UpsertUserAliasDto dto, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dto.Alias))
        {
            return BadRequest("Alias is required.");
        }

        var existing = await dbContext.UserAliases.FirstOrDefaultAsync(a => a.UserId == userId, cancellationToken);
        if (existing is null)
        {
            dbContext.UserAliases.Add(new UserAlias { UserId = userId, Alias = dto.Alias });
        }
        else
        {
            existing.Alias = dto.Alias;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        return NoContent();
    }

    [HttpDelete("aliases/{userId}")]
    public async Task<IActionResult> DeleteAlias(string userId, CancellationToken cancellationToken)
    {
        var existing = await dbContext.UserAliases.FirstOrDefaultAsync(a => a.UserId == userId, cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        dbContext.UserAliases.Remove(existing);
        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        return NoContent();
    }

    // === 主機狀態（需求4：Web 端要能看到另外幾台服務是否正常運作，見
    // docs/POST-CONSOLIDATION-REVIEW-PLAN.md 批次D）===

    [HttpGet("host-heartbeats")]
    public async Task<ActionResult<IReadOnlyList<HostHeartbeatDto>>> GetHostHeartbeats(CancellationToken cancellationToken)
    {
        var rows = await dbContext.HostHeartbeats
            .AsNoTracking()
            .OrderBy(h => h.Role).ThenBy(h => h.MachineName)
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var interval = TimeSpan.FromSeconds(Math.Max(1, heartbeatOptions.Value.IntervalSeconds));

        return Ok(rows.Select(h => new HostHeartbeatDto(
            h.Role, h.MachineName, h.LastSeenAt, ComputeStatus(now - h.LastSeenAt, interval),
            h.OutboxPending, h.OutboxOldestAgeSeconds, h.EncryptionKeyFingerprint, h.Channel,
            h.ProxyReachable, h.ProxyProcessStartedAt)).ToList());
    }

    [HttpGet("message-flow")]
    public async Task<ActionResult<MessageFlowDto>> GetMessageFlow(CancellationToken cancellationToken)
    {
        var maxLastMessageAt = await dbContext.Groups
            .AsNoTracking()
            .Select(g => g.LastMessageAt)
            .MaxAsync(cancellationToken);

        string status;
        if (maxLastMessageAt is null)
        {
            status = "None";
        }
        else
        {
            var warnHours = monitoringOptions.Value.MessageSilenceWarnHours;
            if (warnHours <= 0 || DateTimeOffset.UtcNow - maxLastMessageAt.Value <= TimeSpan.FromHours(warnHours))
            {
                status = "Ok";
            }
            else
            {
                status = "Silent";
            }
        }

        return Ok(new MessageFlowDto(maxLastMessageAt, status));
    }

    // 主機更名、角色改了、或那台機器退役時，舊列會永遠留著顯示 Offline，而且原本沒有任何
    // 刪除入口——不做自動清除（自動清除會在真的離線時把「離線的主機」從畫面上抹掉，剛好抹掉
    // 使用者要看的那件事），改成手動移除，前端二次確認
    [HttpDelete("host-heartbeats/{role}/{machineName}")]
    public async Task<IActionResult> DeleteHostHeartbeat(string role, string machineName, CancellationToken cancellationToken)
    {
        var existing = await dbContext.HostHeartbeats.FindAsync([role, machineName], cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        dbContext.HostHeartbeats.Remove(existing);
        await dbContext.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    // === 檢視端規則（作業 A-2）===

    [HttpGet("rules")]
    public async Task<ActionResult<List<ViewerRuleDto>>> GetRules(CancellationToken cancellationToken)
    {
        var rules = await LoadViewerRuleDtosAsync(cancellationToken);
        return Ok(rules);
    }

    [HttpPost("rules")]
    public async Task<ActionResult<ViewerRuleDto>> CreateRule(
        [FromBody] UpsertViewerRuleDto dto, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(dto.Kind))
        {
            return BadRequest("Invalid rule kind.");
        }

        var isUser = IsUserRule(dto.Kind);
        if (isUser)
        {
            if (string.IsNullOrWhiteSpace(dto.UserId))
            {
                return BadRequest("UserId is required.");
            }

            var userId = dto.UserId.Trim();
            var query = dbContext.ViewerRules
                .Include(r => r.Groups)
                .Where(r => r.Kind == dto.Kind && r.UserId == userId);

            ViewerRule? existing;
            if (dto.ApplyToAllGroups)
            {
                existing = await query.FirstOrDefaultAsync(r => r.ApplyToAllGroups, cancellationToken);
            }
            else
            {
                var targetGroupIds = (dto.GroupIds ?? []).Distinct().ToHashSet();
                var candidates = await query.Where(r => !r.ApplyToAllGroups).ToListAsync(cancellationToken);
                existing = candidates.FirstOrDefault(r => r.Groups.Select(g => g.GroupId).ToHashSet().SetEquals(targetGroupIds));
            }

            // 人員類維持冪等：同 Kind + 同 UserId + 同範圍（ApplyToAllGroups 與 GroupIds 完全相同）已存在時，回既有那一列、不新增
            if (existing is not null)
            {
                var existingDtos = await LoadViewerRuleDtosAsync(cancellationToken);
                return Ok(existingDtos.First(r => r.Id == existing.Id));
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(dto.Keyword))
            {
                return BadRequest("Keyword is required.");
            }
        }

        if (!HasUsableScope(dto))
        {
            return BadRequest("ApplyToAllGroups is false but no GroupIds were provided.");
        }

        var rule = new ViewerRule
        {
            Kind = dto.Kind,
            Keyword = isUser ? null : dto.Keyword!.Trim(),
            UserId = isUser ? dto.UserId!.Trim() : null,
            ApplyToAllGroups = dto.ApplyToAllGroups
        };
        ApplyRuleGroupSelection(rule, dto);

        dbContext.ViewerRules.Add(rule);
        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        LogAudit("新增", rule.Kind.ToString(), (rule.Keyword ?? rule.UserId)!, rule.ApplyToAllGroups, rule.Groups.Count);

        var all = await LoadViewerRuleDtosAsync(cancellationToken);
        return Ok(all.First(r => r.Id == rule.Id));
    }

    [HttpPut("rules/{id:int}")]
    public async Task<ActionResult<ViewerRuleDto>> UpdateRule(
        int id, [FromBody] UpsertViewerRuleDto dto, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(dto.Kind))
        {
            return BadRequest("Invalid rule kind.");
        }

        var rule = await dbContext.ViewerRules
            .Include(r => r.Groups)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

        if (rule is null)
        {
            return NotFound();
        }

        if (rule.Kind != dto.Kind)
        {
            return BadRequest("Kind cannot be changed.");
        }

        if (IsUserRule(rule.Kind))
        {
            return BadRequest("User rules cannot be updated via PUT.");
        }

        if (string.IsNullOrWhiteSpace(dto.Keyword))
        {
            return BadRequest("Keyword is required.");
        }

        if (!HasUsableScope(dto))
        {
            return BadRequest("ApplyToAllGroups is false but no GroupIds were provided.");
        }

        rule.Keyword = dto.Keyword.Trim();
        rule.ApplyToAllGroups = dto.ApplyToAllGroups;
        dbContext.ViewerRuleGroups.RemoveRange(rule.Groups);
        rule.Groups.Clear();
        ApplyRuleGroupSelection(rule, dto);

        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        LogAudit("更新", rule.Kind.ToString(), rule.Keyword, rule.ApplyToAllGroups, rule.Groups.Count);

        var all = await LoadViewerRuleDtosAsync(cancellationToken);
        return Ok(all.First(r => r.Id == rule.Id));
    }

    [HttpDelete("rules/{id:int}")]
    public async Task<IActionResult> DeleteRule(int id, CancellationToken cancellationToken)
    {
        var rule = await dbContext.ViewerRules
            .Include(r => r.Groups)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

        if (rule is null)
        {
            return NotFound();
        }

        dbContext.ViewerRules.Remove(rule);
        await dbContext.SaveChangesAsync(cancellationToken);
        maskingService.InvalidateCache();
        LogAudit("刪除", rule.Kind.ToString(), (rule.Keyword ?? rule.UserId)!, rule.ApplyToAllGroups, rule.Groups.Count);

        return NoContent();
    }

    private static string ComputeStatus(TimeSpan age, TimeSpan interval)
    {
        if (age < interval * 2)
        {
            return "Online";
        }
        return age < interval * 5 ? "Delayed" : "Offline";
    }

    private static void ApplyGroupSelection(MaskKeyword keyword, UpsertMaskKeywordDto dto)
    {
        if (dto.ApplyToAllGroups || dto.GroupIds is null)
        {
            return;
        }

        foreach (var groupId in dto.GroupIds.Distinct())
        {
            keyword.Groups.Add(new MaskKeywordGroup { GroupId = groupId });
        }
    }

    private static MaskKeywordDto ToDto(MaskKeyword keyword) => new(
        keyword.Id, keyword.Keyword, keyword.Replacement, keyword.ApplyToAllGroups,
        keyword.Groups.Select(g => g.GroupId).ToList());

    private static bool IsUserRule(ViewerRuleKind kind) =>
        kind is ViewerRuleKind.HighlightUser or ViewerRuleKind.HideUser;

    // 「非全部群組」卻一個群組都沒選的規則永遠不會命中任何訊息——是死規則，
    // 而且刪群組時的清理會把它當成「範圍被清空」一起刪掉。在入口就擋下，不讓它被建出來
    private static bool HasUsableScope(UpsertViewerRuleDto dto) =>
        dto.ApplyToAllGroups || (dto.GroupIds is { } ids && ids.Any(id => !string.IsNullOrWhiteSpace(id)));

    private static void ApplyRuleGroupSelection(ViewerRule rule, UpsertViewerRuleDto dto)
    {
        if (dto.ApplyToAllGroups || dto.GroupIds is null)
        {
            return;
        }

        foreach (var groupId in dto.GroupIds.Distinct())
        {
            rule.Groups.Add(new ViewerRuleGroup { GroupId = groupId });
        }
    }

    /// <summary>
    /// 載入所有檢視端規則並組裝 DTO。依 Kind 再依 Id 排序。
    /// 人員類規則的名稱與群組名稱解析在此批次完成，不每列各查一次資料庫；
    /// 匿名模式回代號、不觸發新的代號指派。
    /// ViewerRules 是使用者手動維護的小表，整批載入的成本遠低於維護多份會漂移的解析邏輯。
    /// </summary>
    private async Task<List<ViewerRuleDto>> LoadViewerRuleDtosAsync(CancellationToken cancellationToken)
    {
        var rules = await dbContext.ViewerRules
            .AsNoTracking()
            .Include(r => r.Groups)
            .OrderBy(r => r.Kind)
            .ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);

        if (rules.Count == 0)
        {
            return [];
        }

        var userRules = rules.Where(r => IsUserRule(r.Kind)).ToList();
        if (userRules.Count == 0)
        {
            return rules.Select(r => new ViewerRuleDto(
                r.Id,
                r.Kind,
                r.Keyword,
                null,
                r.ApplyToAllGroups,
                r.Groups.Select(g => g.GroupId).ToList(),
                null,
                null)).ToList();
        }

        var users = userRules.Select(r => new
        {
            r.Id,
            UserId = r.UserId ?? string.Empty,
            GroupId = r.ApplyToAllGroups ? null : r.Groups.FirstOrDefault()?.GroupId
        }).ToList();

        var userIds = users.Select(u => u.UserId).Distinct().ToList();
        var groupIds = users.Where(u => u.GroupId != null).Select(u => u.GroupId!).Distinct().ToList();

        Dictionary<string, string> groupNames = [];
        if (groupIds.Count > 0)
        {
            groupNames = await dbContext.Groups
                .AsNoTracking()
                .Where(g => groupIds.Contains(g.GroupId))
                .ToDictionaryAsync(g => g.GroupId, g => g.GroupName ?? g.GroupId, cancellationToken);
        }

        var members = await dbContext.GroupMembers
            .AsNoTracking()
            .Where(m => userIds.Contains(m.UserId))
            .Select(m => new
            {
                m.GroupId,
                m.UserId,
                m.DisplayName,
                m.UpdatedAt
            })
            .ToListAsync(cancellationToken);

        var maskingRules = await maskingService.LoadRulesAsync(cancellationToken);

        Dictionary<(string GroupId, string UserId), string> identities = [];
        if (maskingRules.RequiresAnonymousIdentity)
        {
            var relevantGroupIds = members.Select(m => m.GroupId).Distinct().ToList();
            if (relevantGroupIds.Count > 0)
            {
                identities = await dbContext.AnonymousIdentities
                    .AsNoTracking()
                    .Where(a => relevantGroupIds.Contains(a.GroupId) && userIds.Contains(a.UserId))
                    .ToDictionaryAsync(a => (a.GroupId, a.UserId), a => a.Label, cancellationToken);
            }
        }

        var userResolved = new Dictionary<int, (string DisplayName, string? GroupName)>(users.Count);
        foreach (var user in users)
        {
            string? groupName = null;
            if (user.GroupId != null)
            {
                groupName = groupNames.TryGetValue(user.GroupId, out var name) ? name : user.GroupId;
            }

            var userMembers = members.Where(m => m.UserId == user.UserId).ToList();
            var targetMember = user.GroupId != null
                ? (userMembers.FirstOrDefault(m => m.GroupId == user.GroupId)
                   ?? userMembers.OrderByDescending(m => m.UpdatedAt).FirstOrDefault())
                : userMembers.OrderByDescending(m => m.UpdatedAt).FirstOrDefault();

            string displayName;
            if (maskingRules.RequiresAnonymousIdentity)
            {
                if (targetMember != null && identities.TryGetValue((targetMember.GroupId, user.UserId), out var label))
                {
                    displayName = label;
                }
                else
                {
                    displayName = user.UserId;
                }
            }
            else
            {
                displayName = targetMember?.DisplayName ?? user.UserId;
            }

            userResolved[user.Id] = (displayName, groupName);
        }

        var result = new List<ViewerRuleDto>(rules.Count);
        foreach (var rule in rules)
        {
            if (IsUserRule(rule.Kind))
            {
                var (displayName, groupName) = userResolved[rule.Id];
                result.Add(new ViewerRuleDto(
                    rule.Id,
                    rule.Kind,
                    null,
                    rule.UserId,
                    rule.ApplyToAllGroups,
                    rule.Groups.Select(g => g.GroupId).ToList(),
                    displayName,
                    groupName));
            }
            else
            {
                result.Add(new ViewerRuleDto(
                    rule.Id,
                    rule.Kind,
                    rule.Keyword,
                    null,
                    rule.ApplyToAllGroups,
                    rule.Groups.Select(g => g.GroupId).ToList(),
                    null,
                    null));
            }
        }

        return result;
    }

    /// <summary>刪除或變更是敏感操作，而且這個站台沒有登入機制（守衛只有 IP 白名單），
    /// 所以稽核記錄只剩來源 IP 這一項可用。取不到時記 unknown，不要讓記 log 失敗連累操作。</summary>
    private string DescribeClient()
        => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private void LogAudit(string action, string kind, string value, bool applyToAllGroups, int groupCount)
    {
        var scope = applyToAllGroups ? "全部群組" : $"{groupCount} 個群組";
        logger.LogInformation(
            "設定變更 [{Action}] 種類: {Kind}, 值: {Value}, 範圍: {Scope}, 來源 IP: {ClientIp}",
            action, kind, value, scope, DescribeClient());
    }
}
