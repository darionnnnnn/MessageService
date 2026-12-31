namespace MessageService.Services;

/// <summary>收回或編輯事件。本機佇列內容、推送 body 與拉取回應共用這個形狀。
/// <see cref="Kind"/> 用字串：遇到看不懂的種類，整個 JSON 仍解析得出來。</summary>
public sealed record SideEvent(
    string Kind,
    string WebhookEventId,
    string GroupId,
    string LineMessageId,
    DateTimeOffset EventTimestamp,
    string? Text)
{
    public const string UnsendKind = "unsend";
    public const string EditKind = "edit";
}
