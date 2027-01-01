namespace MessageService.Models;

public class GroupMessage
{
    public long Id { get; set; }
    public required string WebhookEventId { get; set; }
    public required string LineMessageId { get; set; }
    public required string GroupId { get; set; }
    public string? UserId { get; set; }
    public required string MessageType { get; set; }
    public string? Text { get; set; }

    /// <summary>MessageType=sticker 時的貼圖識別碼；改版前收到的貼圖沒有這兩個欄位（LINE 不提供舊訊息回溯查詢），
    /// 前端顯示時要對 null 做 fallback。</summary>
    public string? StickerId { get; set; }
    public string? PackageId { get; set; }

    public DateTimeOffset EventTimestamp { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }

    /// <summary>LINE 收回事件的時間。有值代表已被收回，原內容仍保留。</summary>
    public DateTimeOffset? UnsentAt { get; set; }

    /// <summary>最近一次已套用的編輯事件時間，用來略過較晚到的舊編輯。</summary>
    public DateTimeOffset? EditedAt { get; set; }

    /// <summary>這則訊息最近一次變更在該群組內的流水號，讓開著的頁面只取變更過的訊息。
    /// 只增不減：以變更當下的毫秒時間為底，不大於群組現有最大值時用最大值加一，
    /// 主機時鐘被往回校正也不會倒退。</summary>
    public long? ChangeSeq { get; set; }

    public MessageContent? Content { get; set; }
}
