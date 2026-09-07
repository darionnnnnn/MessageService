namespace MessageService.Services;

/// <summary>頭貼下載結果。暫時性與永久性失敗要分開：staleness 把「有網址卻沒有圖」
/// 判定為過期，永久性失敗若也走重試路徑，同一張拿不到的圖會被無限期地每 10 分鐘重抓一次。</summary>
public readonly record struct ProfilePictureFetch(
    byte[]? Bytes, string? ContentType, bool TransientFailure, bool PermanentlyUnavailable)
{
    public static readonly ProfilePictureFetch NotAttempted = new(null, null, false, false);
    public static ProfilePictureFetch Downloaded(byte[] bytes, string? contentType) => new(bytes, contentType, false, false);
    public static readonly ProfilePictureFetch Transient = new(null, null, true, false);
    public static readonly ProfilePictureFetch Permanent = new(null, null, false, true);
}
