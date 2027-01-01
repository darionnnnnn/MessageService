using System.Linq.Expressions;
using MessageService.Data;
using MessageService.Models;
using Microsoft.EntityFrameworkCore;

namespace MessageService.Services;

/// <summary>收回與編輯的唯一套用路徑：變更一律先寫進 PendingMessageChanges，再套用到原訊息。
/// 一般訊息落地後也呼叫 <see cref="ApplyAsync"/>——兩邊都是先寫自己的、再查對方，誰先到都套得上。
///
/// 套用過程不追蹤任何實體（DirectIngestSink 同一批訊息共用同一個 DbContext）。</summary>
public class MessageChangeApplier(
    MessageDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<MessageChangeApplier> logger)
{
    private const int SweepBatchSize = 500;
    private const int MaxStageAttempts = 3;

    /// <summary>回傳 false 代表看不懂的種類，沒有寫入任何資料。失敗往外拋，由呼叫端重試。</summary>
    public async Task<bool> SubmitAsync(SideEvent sideEvent, CancellationToken cancellationToken)
    {
        MessageChangeKind? kind = sideEvent.Kind switch
        {
            SideEvent.UnsendKind => MessageChangeKind.Unsend,
            SideEvent.EditKind => MessageChangeKind.Edit,
            _ => null,
        };
        if (kind is null)
        {
            return false;
        }

        // 空內容的編輯不可進暫存：否則會蓋掉還沒套用的有效編輯，結果隨到達順序而不同
        if (kind == MessageChangeKind.Edit && string.IsNullOrEmpty(sideEvent.Text))
        {
            return true;
        }

        await StageAsync(sideEvent, kind.Value, cancellationToken);
        await ApplyAsync(sideEvent.GroupId, sideEvent.LineMessageId, cancellationToken);
        return true;
    }

    /// <summary>把暫存的變更套到原訊息上；原訊息還沒到就留著暫存。</summary>
    public async Task ApplyAsync(string groupId, string lineMessageId, CancellationToken cancellationToken)
    {
        var changes = await dbContext.PendingMessageChanges
            .AsNoTracking()
            .Where(p => p.GroupId == groupId && p.LineMessageId == lineMessageId)
            .ToListAsync(cancellationToken);
        if (changes.Count == 0)
        {
            return;
        }

        var messageId = await dbContext.GroupMessages
            .Where(m => m.GroupId == groupId && m.LineMessageId == lineMessageId)
            .OrderByDescending(m => m.Id)
            .Select(m => (long?)m.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (messageId is null)
        {
            return;
        }

        // 以目前時間墊底：只取現存最大值加一的話，流水號最大的訊息被清除後號碼會倒退重用，
        // 手上還拿著舊起點的頁面就漏掉變更。時鐘被往回校正時，則靠最大值加一繼續前進
        var floor = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        Expression<Func<GroupMessage, long?>> nextChangeSeq = _ =>
            dbContext.GroupMessages
                .Where(x => x.GroupId == groupId && x.ChangeSeq >= floor)
                .Max(x => x.ChangeSeq) + 1 ?? floor;

        foreach (var change in changes)
        {
            var message = dbContext.GroupMessages.Where(m => m.Id == messageId);
            DateTimeOffset? timestamp = change.EventTimestamp;

            if (change.Kind == MessageChangeKind.Unsend)
            {
                await message
                    .Where(m => m.UnsentAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.UnsentAt, timestamp)
                        .SetProperty(m => m.ChangeSeq, nextChangeSeq),
                        cancellationToken);
            }
            else
            {
                await message
                    .Where(m => m.EditedAt == null || m.EditedAt < timestamp)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.Text, change.Text)
                        .SetProperty(m => m.EditedAt, timestamp)
                        .SetProperty(m => m.ChangeSeq, nextChangeSeq),
                        cancellationToken);
            }

            // 只刪剛才套用的那一版：期間可能已被更新的版本覆寫
            await dbContext.PendingMessageChanges
                .Where(p => p.Id == change.Id && p.EventTimestamp == change.EventTimestamp)
                .ExecuteDeleteAsync(cancellationToken);
        }
    }

    /// <summary>補套用「原訊息已經存在」的暫存（原訊息落地時的套用失敗才會留下）。
    /// 單筆失敗只記 log，不影響其他筆。</summary>
    public async Task ApplyArrivedAsync(CancellationToken cancellationToken)
    {
        long lastId = 0;
        while (true)
        {
            var batch = await dbContext.PendingMessageChanges
                .Where(p => p.Id > lastId
                    && dbContext.GroupMessages.Any(m => m.GroupId == p.GroupId && m.LineMessageId == p.LineMessageId))
                .OrderBy(p => p.Id)
                .Take(SweepBatchSize)
                .Select(p => new { p.Id, p.GroupId, p.LineMessageId })
                .ToListAsync(cancellationToken);
            if (batch.Count == 0)
            {
                return;
            }

            foreach (var pending in batch)
            {
                try
                {
                    await ApplyAsync(pending.GroupId, pending.LineMessageId, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to apply pending change for message {LineMessageId} in group {GroupId}",
                        pending.LineMessageId, pending.GroupId);
                }
            }

            lastId = batch[^1].Id;
        }
    }

    /// <summary>同一則訊息的同一種變更只留一列，事件時間較新的覆寫較舊的。</summary>
    private async Task StageAsync(SideEvent sideEvent, MessageChangeKind kind, CancellationToken cancellationToken)
    {
        // SQLite 的時間轉換器連 offset 一起編碼，統一成 UTC 才能正確比大小
        var timestamp = sideEvent.EventTimestamp.ToUniversalTime();
        var text = kind == MessageChangeKind.Edit ? sideEvent.Text : null;
        var receivedAt = timeProvider.GetUtcNow();
        var sameKey = dbContext.PendingMessageChanges.Where(p =>
            p.GroupId == sideEvent.GroupId && p.LineMessageId == sideEvent.LineMessageId && p.Kind == kind);

        for (var attempt = 1; ; attempt++)
        {
            var overwritten = await sameKey
                .Where(p => p.EventTimestamp < timestamp)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.EventTimestamp, timestamp)
                    .SetProperty(p => p.Text, text)
                    .SetProperty(p => p.ReceivedAt, receivedAt),
                    cancellationToken);
            // 較舊的列可能在 UPDATE 之後才插進來：只有對方不比這次舊才能放棄，否則往下撞鍵重試
            if (overwritten > 0 || await sameKey.AnyAsync(p => p.EventTimestamp >= timestamp, cancellationToken))
            {
                return;
            }

            var entry = dbContext.PendingMessageChanges.Add(new PendingMessageChange
            {
                GroupId = sideEvent.GroupId,
                LineMessageId = sideEvent.LineMessageId,
                Kind = kind,
                EventTimestamp = timestamp,
                Text = text,
                ReceivedAt = receivedAt,
            });
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException) when (attempt < MaxStageAttempts)
            {
                // 多半是併發插入撞唯一鍵：回頭跟對方那一列比新舊。不解析 provider 錯誤碼，
                // 暫時性儲存失敗會在重試用完後往外拋
            }
            finally
            {
                entry.State = EntityState.Detached;
            }
        }
    }
}
