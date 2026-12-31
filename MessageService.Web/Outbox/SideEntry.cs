namespace MessageService.Outbox;

/// <summary>尚未送出的收回或編輯（PayloadJson 是 SideEvent）。跟訊息分表：舊版 Core 不認得
/// 這類事件，混在一起會連正常訊息一起卡住。</summary>
public class SideEntry : OutboxRecord
{
    /// <summary>SideEvent.Kind，另存一欄供查詢篩選。</summary>
    public required string Kind { get; set; }
}
