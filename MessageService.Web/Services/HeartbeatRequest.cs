namespace MessageService.Services;

/// <summary>Edge（沒有資料庫）打 Core 端 POST /api/ingest/heartbeat 的請求體——Edge 不碰
/// 加密金鑰，沒有指紋可回報，見 HostHeartbeat.EncryptionKeyFingerprint 的說明。
/// ProxyReachable 與 ProxyProcessStartedAt 預設為 null，以相容未帶這兩個欄位的舊版 Edge JSON。</summary>
public record HeartbeatRequest(
    string Role, string MachineName, long? OutboxPending, double? OutboxOldestAgeSeconds,
    bool? ProxyReachable = null, DateTimeOffset? ProxyProcessStartedAt = null);
