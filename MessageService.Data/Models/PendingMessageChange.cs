namespace MessageService.Models;

/// <summary>已收到但還沒套用到原訊息的收回或編輯（原訊息可能比較晚到）。套用成功後刪除，
/// 等不到原訊息的由每日清理在 <see cref="KeepDays"/> 天後清掉。
/// 同一則訊息的收回與編輯各佔一列，否則先編輯後收回時，收回會蓋掉編輯後的內容。</summary>
public class PendingMessageChange
{
    public const int KeepDays = 30;

    public long Id { get; set; }
    public required string GroupId { get; set; }
    public required string LineMessageId { get; set; }
    public MessageChangeKind Kind { get; set; }

    /// <summary>LINE 事件的時間。同一種變更重複到達時，只留時間較新的那一版。</summary>
    public DateTimeOffset EventTimestamp { get; set; }

    /// <summary>編輯後的內容，收回時為 null。</summary>
    public string? Text { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }
}
