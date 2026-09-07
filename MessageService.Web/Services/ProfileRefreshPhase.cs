namespace MessageService.Services;

/// <summary>群組或成員資料的刷新階段：Name 階段（取得並寫入名稱等文字資料）與 Picture 階段（下載並寫入頭貼圖檔）。</summary>
public enum ProfileRefreshPhase
{
    Name = 0,
    Picture = 1
}