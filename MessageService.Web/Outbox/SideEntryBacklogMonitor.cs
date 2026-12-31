using Microsoft.EntityFrameworkCore;

namespace MessageService.Outbox;

/// <summary>收回與編輯的積壓只記 log。停用收錄端之前靠「已全部送出」這一行確認。</summary>
public class SideEntryBacklogMonitor(TimeProvider timeProvider, ILogger<SideEntryBacklogMonitor> logger)
{
    private static readonly TimeSpan BacklogThreshold = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan WarningInterval = TimeSpan.FromHours(1);

    private readonly object _syncLock = new();
    private DateTimeOffset? _lastWarnedAt;

    /// <summary>記過積壓、還沒回報清空。跟節流時間分開：清空後馬上再積壓也不可突破每小時一次。</summary>
    private bool _backlogReported;

    public async Task CheckAsync(OutboxDbContext dbContext, CancellationToken cancellationToken)
    {
        var pending = dbContext.SideEntries.WhereDeliverable();
        var oldest = await pending
            .OrderBy(e => e.CreatedAt)
            .Select(e => (DateTimeOffset?)e.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();

        if (oldest is not { } createdAt)
        {
            lock (_syncLock)
            {
                if (!_backlogReported)
                {
                    return;
                }
                _backlogReported = false;
            }
            logger.LogInformation("積壓的收回與編輯事件已全部送出。");
            return;
        }

        var age = now - createdAt;
        if (age <= BacklogThreshold)
        {
            return;
        }

        lock (_syncLock)
        {
            if (now - _lastWarnedAt < WarningInterval)
            {
                return;
            }
            _lastWarnedAt = now;
            _backlogReported = true;
        }

        var count = await pending.CountAsync(cancellationToken);
        // 沒有「最後嘗試時間」欄位，以下次重試排得最晚的那筆近似最近一次失敗
        var lastError = await pending
            .Where(e => e.LastError != null)
            .OrderByDescending(e => e.NextAttemptAt)
            .Select(e => e.LastError)
            .FirstOrDefaultAsync(cancellationToken);
        logger.LogWarning(
            "有 {Count} 筆收回或編輯事件尚未送出，最舊一筆已等待 {AgeMinutes:F0} 分鐘。最近一次錯誤：{LastError}",
            count, age.TotalMinutes, lastError ?? "（還沒有送出紀錄；拉取模式下請確認 Core 有在輪詢，且版本支援收回與編輯）");
    }
}
