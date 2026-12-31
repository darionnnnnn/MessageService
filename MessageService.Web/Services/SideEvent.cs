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

    /// <summary>這個版本套用得了的種類，拉取時告訴 Edge。跟 <see cref="MessageChangeApplier"/>
    /// 的判斷一致（有測試釘住）：少列會讓變更留在 Edge 不送。</summary>
    public static readonly IReadOnlyList<string> SupportedKinds = [UnsendKind, EditKind];

    private const int MaxIdLength = 64;

    /// <summary>群組與訊息編號非空白且不超過 64 字、有事件時間。空的訊息編號套用下去會誤標
    /// 同群組所有空編號的訊息。刻意用方法而非屬性，不讓它進到序列化的 JSON。</summary>
    public bool IsValid() =>
        !string.IsNullOrWhiteSpace(GroupId) && GroupId.Length <= MaxIdLength
        && !string.IsNullOrWhiteSpace(LineMessageId) && LineMessageId.Length <= MaxIdLength
        && EventTimestamp != default;
}
