using MessageService.Models;

namespace MessageService.Web.Services;

public static class GroupMessageQueryExtensions
{
    /// <summary>把「被隱藏的使用者」排除在 SQL 端。隱藏人員的判定可以下推資料庫（UserId 是明文欄位），
    /// 關鍵字隱藏則只能在記憶體比對（Text 可能是密文）——所以這裡只處理人員這一半。
    /// 訊息視窗、續撈、搜尋、側欄未讀與預覽共用同一份，任何一處語意要變（例如 UserId 為 null 的
    /// 系統訊息要不要跟著藏）改這裡就好，不會有某條路徑漏出被隱藏的人。
    /// 集合為空時原樣回傳，不多套一層 WHERE。</summary>
    public static IQueryable<GroupMessage> ExcludeHiddenUsers(
        this IQueryable<GroupMessage> query, IReadOnlySet<string> hiddenUserIds) =>
        hiddenUserIds.Count == 0
            ? query
            : query.Where(m => m.UserId == null || !hiddenUserIds.Contains(m.UserId));
}
