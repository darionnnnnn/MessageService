namespace MessageService.Web.Dtos;

/// <param name="Messages">收回或編輯過、目前看得到的訊息完整內容。</param>
/// <param name="RemovedIds">變更後命中隱藏規則、畫面上應移除的訊息編號。</param>
/// <param name="ChangeCursor">下一輪查詢的起點。</param>
public record MessageChangesDto(IReadOnlyList<MessageDto> Messages, IReadOnlyList<long> RemovedIds, long ChangeCursor);
