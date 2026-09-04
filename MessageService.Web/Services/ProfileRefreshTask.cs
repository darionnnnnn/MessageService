namespace MessageService.Services;

/// <summary>群組快取摘要或成員資料的刷新任務。</summary>
/// <param name="GroupId">群組識別碼。</param>
/// <param name="UserId">成員識別碼（若為群組層級任務則為 null）。</param>
/// <param name="Phase">刷新階段（Name 階段或 Picture 階段）。預設值為 Name（0），使舊版 Core 回傳的 JSON 反序列化後落在 Name 階段以維持相容。</param>
/// <param name="PictureUrlHint">圖檔階段要下載的頭貼網址。名稱階段固定為 null。用途是讓圖檔階段不必為了取得網址而重複呼叫 LINE profile API（在拉取拓撲下，Edge 拿不到 Core 的資料表，此提示更為關鍵）。</param>
public record ProfileRefreshTask(
    string GroupId,
    string? UserId,
    ProfileRefreshPhase Phase = ProfileRefreshPhase.Name,
    string? PictureUrlHint = null);
