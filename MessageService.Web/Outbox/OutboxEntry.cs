namespace MessageService.Outbox;

/// <summary>webhook 收進來、尚未成功落地到後端的一則訊息（PayloadJson 是 IngestEnvelope）。
/// 存在收錄端本機獨立的 SQLite 檔（跟主資料庫完全分開，即使主資料庫／ingest API 打不通，
/// 這裡也還寫得進去）。</summary>
public class OutboxEntry : OutboxRecord
{
}
