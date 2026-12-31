using System.Text.Json;
using MessageService.Options;
using MessageService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MessageService.Outbox;

/// <summary>把收回與編輯逐筆送出，由 <see cref="OutboxForwarderService"/> 的迴圈呼叫。
/// 不論結果如何都不影響一般訊息：不碰推送通道的探測與成敗狀態。</summary>
public class SideEntryForwarder(
    IServiceScopeFactory scopeFactory,
    EdgeChannelState channelState,
    IOptions<OutboxOptions> options,
    TimeProvider timeProvider,
    ILogger<SideEntryForwarder> logger)
{
    private const string UnsupportedError = "Core 版本較舊，尚不支援收回與編輯；Core 升級後會自動送出。";

    private readonly OutboxOptions _options = options.Value;

    /// <summary>回傳這一輪有沒有至少一筆送達或死信；沒有的話呼叫端要照常等待，否則會空轉。</summary>
    public async Task<bool> ProcessBatchAsync(CancellationToken cancellationToken)
    {
        // 不可用 ShouldAttemptPush()：它每放行一次就用掉一次探測機會，會延後一般訊息恢復推送
        if (!channelState.PushConfigured || channelState.PushPaused)
        {
            return false;
        }

        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OutboxDbContext>();
        var sink = scope.ServiceProvider.GetRequiredService<IIngestSink>();

        var batch = await dbContext.SideEntries
            .AsNoTracking()
            .WherePushDue(timeProvider.GetUtcNow())
            .OrderBy(e => e.Id)
            .Take(_options.BatchSize)
            .ToListAsync(cancellationToken);

        // 每筆處理完立刻直接下 SQL：列可能同時被 Core 的確認刪掉，影響 0 筆即可
        var progressed = false;
        foreach (var entry in batch)
        {
            SideEvent sideEvent;
            try
            {
                sideEvent = JsonSerializer.Deserialize<SideEvent>(entry.PayloadJson)
                    ?? throw new InvalidOperationException("Side entry payload deserialized to null.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Side entry {Id} (WebhookEventId {WebhookEventId}) has an unreadable payload, dead-lettering without retry",
                    entry.Id, entry.WebhookEventId);
                await DeadLetterAsync(dbContext, entry.Id, ex.Message, cancellationToken);
                progressed = true;
                continue;
            }

            SideEventOutcome outcome;
            try
            {
                outcome = await sink.SubmitSideEventAsync(sideEvent, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 對端連不上時逐筆都等逾時會卡住一般訊息，這一輪到此為止
                logger.LogInformation(ex, "Failed to forward side entry {Id} (WebhookEventId {WebhookEventId}), retrying at backoff",
                    entry.Id, entry.WebhookEventId);
                await PostponeAsync(dbContext, entry, ex.Message, cancellationToken);
                break;
            }

            switch (outcome)
            {
                case SideEventOutcome.Applied:
                    await dbContext.SideEntries.Where(e => e.Id == entry.Id).ExecuteDeleteAsync(cancellationToken);
                    progressed = true;
                    break;

                case SideEventOutcome.Rejected:
                    logger.LogError(
                        "Side entry {Id} (WebhookEventId {WebhookEventId}) permanently rejected by sink, dead-lettering without retry",
                        entry.Id, entry.WebhookEventId);
                    await DeadLetterAsync(dbContext, entry.Id, "對端判定內容有誤（400）", cancellationToken);
                    progressed = true;
                    break;

                default:
                    // 不在這裡記 Warning：由 SideEntryBacklogMonitor 節流回報
                    await PostponeAsync(dbContext, entry, UnsupportedError, cancellationToken);
                    break;
            }
        }

        return progressed;
    }

    private async Task DeadLetterAsync(
        OutboxDbContext dbContext, long id, string error, CancellationToken cancellationToken)
    {
        DateTimeOffset? now = timeProvider.GetUtcNow();
        await dbContext.SideEntries.Where(e => e.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Attempts, e => e.Attempts + 1)
            .SetProperty(e => e.LastError, error)
            .SetProperty(e => e.DeadLetteredAt, now),
            cancellationToken);
    }

    private async Task PostponeAsync(
        OutboxDbContext dbContext, SideEntry entry, string error, CancellationToken cancellationToken)
    {
        DateTimeOffset? nextAttemptAt = timeProvider.GetUtcNow() + _options.ComputeBackoff(entry.Attempts + 1);
        await dbContext.SideEntries.Where(e => e.Id == entry.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Attempts, e => e.Attempts + 1)
            .SetProperty(e => e.LastError, error)
            .SetProperty(e => e.NextAttemptAt, nextAttemptAt),
            cancellationToken);
    }
}
