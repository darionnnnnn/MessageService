namespace MessageService.Models;

/// <summary>對既有訊息的變更種類。數值會存進資料庫，不可重排。</summary>
public enum MessageChangeKind
{
    Unsend = 1,
    Edit = 2,
}
