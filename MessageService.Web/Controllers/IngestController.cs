using MessageService.Options;
using MessageService.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace MessageService.Controllers;

/// <summary>Core／AllInOne 模式的接收端點——Edge 模式的 outbox 把資料轉送到這裡（見
/// HttpIngestSink），媒體下載與頭貼快取（見 ApiContentWorkSource／ApiProfileStore）也走
/// 這裡。只在設定了 Ingest:ApiKey 時存在（見 DeploymentCapabilities.IngestApiEnabled 與
/// DeploymentModeConvention 的套用），並且只受理帶正確 X-Ingest-Key 標頭、來源在
/// Ingest:AllowedClientIps 白名單內的請求（見 Program.cs 掛在 /api/ingest 路徑群組的兩個中介層）。</summary>
[ApiController]
[Route("api/ingest")]
[RequiresCapability(Capability.IngestApi)]
public class IngestController(
    IIngestSink sink,
    MessageChangeApplier changeApplier,
    IContentWorkSource contentWorkSource,
    IProfileStore profileStore,
    IContentDownloadQueue downloadQueue,
    IProfileRefreshQueue profileRefreshQueue,
    IHeartbeatStore heartbeatStore,
    IOptions<IngestOptions> ingestOptions,
    PushHeartbeatTracker pushHeartbeatTracker,
    ILogger<IngestController> logger) : ControllerBase
{
    [HttpPost("events")]
    public async Task<IActionResult> SubmitEvent([FromBody] IngestEnvelope envelope, CancellationToken cancellationToken)
    {
        // IIngestSink 的契約（見介面說明）：成功（含判定為重複而略過）就正常回傳，不特別區分
        // 「新寫入」與「重複」——兩者對呼叫端（Line 端的 HttpIngestSink）而言都是「這筆已經在
        // 後端了，outbox 項目可以刪掉」，沒有必要為了純觀察用途改動這個已被測試釘住的既有契約。
        // 但 ContentId 兩種情況都要回傳（見 IngestResult 說明）——這是拆機模式的媒體下載
        // 唯一知道要下載哪一筆的管道，跟「重複判定」不是同一類問題，不適用同一套「不值得
        // 打破契約」的理由。
        // 拋出例外＝暫時性失敗，跟本機直連時 DirectIngestSink 往外拋例外讓 forwarder 重試是
        // 同一種語意，只是隔了一層 HTTP：這裡一律回 500 讓客戶端照它自己的退避排程重試。
        IngestResult result;
        try
        {
            result = await sink.SubmitAsync(envelope, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to ingest webhook event {WebhookEventId}", envelope.WebhookEventId);
            return Problem(statusCode: StatusCodes.Status500InternalServerError);
        }

        // 這台主機自己要不要接手後續處理，取決於它自己的 IContentDownloadQueue／
        // IProfileRefreshQueue 是真的還是 Null（見 IngestSideEffects 說明）——
        // 這支端點通常在 Db:OutboundHere=false 的部署上是無操作，媒體交給 Line 端處理
        IngestSideEffects.Apply(envelope, result, downloadQueue, profileRefreshQueue);

        return Ok(new IngestEventResponse(result.ContentId));
    }

    /// <summary>問題9：Edge 端的 OutboxForwarderService 排空時改打這支端點，一次 HTTP 請求送
    /// 整批，取代逐筆各自一次 RTT。落地邏輯完全委派給 IIngestSink.SubmitBatchAsync（Core／
    /// AllInOne 用介面的預設實作，順序處理、單筆 PermanentIngestException 只影響那一筆）——
    /// 這裡只負責把每筆成功結果轉交給 IngestSideEffects（介面本身不知道 downloadQueue／
    /// profileRefreshQueue 這些呼叫端才有的東西，見該類別說明）。</summary>
    [HttpPost("events-batch")]
    public async Task<IActionResult> SubmitEventsBatch(
        [FromBody] List<IngestEnvelope> envelopes, CancellationToken cancellationToken)
    {
        if (envelopes.Count == 0)
        {
            return Ok(new List<IngestBatchItemResult>());
        }

        IReadOnlyList<IngestBatchItemResult> results;
        try
        {
            results = await sink.SubmitBatchAsync(envelopes, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to ingest webhook event batch of {Count} events", envelopes.Count);
            return Problem(statusCode: StatusCodes.Status500InternalServerError);
        }

        // LINE redelivery 會用同一個 WebhookEventId 重送整包，同一批裡出現重複鍵是預期會發生的
        // （見 docs/DEPLOYMENT-GUIDE.md 對 Webhook redelivery 的建議）——重複鍵的內容永遠相同
        // （同一事件），取哪一筆都一樣，用 ToDictionary 直接丟例外會讓整批回 500
        var envelopesByWebhookEventId = envelopes
            .GroupBy(e => e.WebhookEventId)
            .ToDictionary(g => g.Key, g => g.First());
        foreach (var item in results)
        {
            if (item.PermanentlyRejected)
            {
                continue;
            }
            if (envelopesByWebhookEventId.TryGetValue(item.WebhookEventId, out var envelope))
            {
                IngestSideEffects.Apply(envelope, new IngestResult(item.ContentId), downloadQueue, profileRefreshQueue);
            }
        }

        return Ok(results);
    }

    private const int MaxIdLength = 64;

    /// <summary>收回與編輯走獨立端點：混進訊息批次的話，舊版 Core 會退回整批。</summary>
    [HttpPost("side-events")]
    public async Task<IActionResult> SubmitSideEvent([FromBody] SideEvent sideEvent, CancellationToken cancellationToken)
    {
        // 缺字串欄位由 [ApiController] 的模型驗證回 400；時間是實值型別，缺了只會是預設值
        if (string.IsNullOrWhiteSpace(sideEvent.GroupId) || sideEvent.GroupId.Length > MaxIdLength
            || string.IsNullOrWhiteSpace(sideEvent.LineMessageId) || sideEvent.LineMessageId.Length > MaxIdLength
            || sideEvent.EventTimestamp == default)
        {
            return BadRequest("GroupId and LineMessageId must be 1-64 characters and EventTimestamp is required.");
        }

        try
        {
            var supported = await changeApplier.SubmitAsync(sideEvent, cancellationToken);
            return Ok(new SideEventResponse(supported ? "applied" : "unsupported"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to ingest side event {WebhookEventId}", sideEvent.WebhookEventId);
            return Problem(statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private const string LegacyEdgeOwnerId = "legacy-edge";
    private const double MaxStartupAgeSeconds = 365 * 24 * 60 * 60;

    private static string ResolveOwnerId(string? ownerId) =>
        string.IsNullOrWhiteSpace(ownerId) ? LegacyEdgeOwnerId : ownerId;

    // === 媒體下載（Line:OutboundHere=true 時，Line 端的 ApiContentWorkSource 打這幾支） ===

    // reclaimDownloading 預設 true 是為了相容還沒帶這個參數的舊版 Edge（舊版只在啟動時呼叫）。
    // 現況下無論啟動或週期重掃，reclaimDownloading 都傳 true 以回收逾期租約；
    // startupAgeSeconds 僅在啟動時傳送（代表呼叫端行程已啟動多久，用以回收啟動前建立的孤兒認領），週期重掃不傳。
    // 舊版 Edge 僅傳遞 isStartup=true 但未傳 startupAgeSeconds 時，一律不觸發啟動回收（安全側，由租約逾期機制保障）。
    // 舊版 Edge 未傳遞 ownerId 時，以 "legacy-edge" 固定字串代入，避免誤觸發任何回收。
    [HttpGet("content-work")]
    public async Task<ActionResult<IReadOnlyList<long>>> GetContentWork(
        [FromQuery] bool reclaimDownloading = true,
        [FromQuery] bool isStartup = false,
        [FromQuery] double? startupAgeSeconds = null,
        [FromQuery] string? ownerId = null,
        CancellationToken cancellationToken = default)
    {
        // 0 或負值代表「才剛啟動」，沒有可回收的孤兒；超過上界（一年）的值不可能是真實的
        // 行程存活時間，且會讓 TimeSpan／DateTimeOffset 運算溢位成 500——一律視同沒送
        TimeSpan? startupAge = null;
        if (startupAgeSeconds is { } seconds && double.IsFinite(seconds) && seconds > 0 && seconds <= MaxStartupAgeSeconds)
        {
            startupAge = TimeSpan.FromSeconds(seconds);
        }
        return Ok(await contentWorkSource.GetPendingIdsAsync(reclaimDownloading, startupAge, ResolveOwnerId(ownerId), cancellationToken));
    }

    [HttpGet("content-work/{id:long}")]
    public async Task<ActionResult<ContentWorkItem>> GetContentWorkItem(long id, CancellationToken cancellationToken)
    {
        var item = await contentWorkSource.GetAsync(id, cancellationToken);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPut("content/{id:long}")]
    [RequestSizeLimit(long.MaxValue)] // 真正的上限用 IHttpMaxRequestBodySizeFeature 動態套 Ingest:MaxContentBytes（見下）
    public async Task<IActionResult> UploadContent(
        long id,
        [FromQuery] string? ownerId = null,
        CancellationToken cancellationToken = default)
    {
        // Kestrel 預設請求主體上限 30MB 擋得住 LINE 的大型影片／檔案；Ingest:MaxContentBytes
        // 是設定值不是編譯期常數，沒辦法用 [RequestSizeLimit] 套，必須在讀取 body 之前
        // 透過這個 feature 動態調整。IsReadOnly 在某些代管環境（例如 IIS in-process）下可能
        // 是 true，那種情況就沿用伺服器層級的預設值，不讓這裡例外中斷請求
        var sizeFeature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = ingestOptions.Value.MaxContentBytes;
        }

        // 直接把 Request.Body 交給 work source 串流寫入，不再整份讀進記憶體組 byte[]；
        // 呼叫端（ApiContentWorkSource）一律會帶 Content-Length，見該類別的說明
        if (Request.ContentLength is not { } contentLength)
        {
            return BadRequest("Content-Length header is required.");
        }

        await contentWorkSource.CompleteAsync(id, Request.Body, contentLength, Request.ContentType, ResolveOwnerId(ownerId), cancellationToken);
        return NoContent();
    }

    [HttpPost("content/{id:long}/failed")]
    public async Task<IActionResult> MarkContentFailed(
        long id,
        [FromQuery] string? ownerId = null,
        CancellationToken cancellationToken = default)
    {
        await contentWorkSource.FailAsync(id, ResolveOwnerId(ownerId), cancellationToken);
        return NoContent();
    }

    // === 頭貼快取（Line:OutboundHere=true 時，Line 端的 ApiProfileStore 打這幾支） ===

    [HttpGet("profiles/staleness")]
    public async Task<ActionResult<ProfileStaleness>> GetProfileStaleness(
        [FromQuery] string groupId, [FromQuery] string? userId, [FromQuery] DateTimeOffset cutoff, CancellationToken cancellationToken) =>
        Ok(await profileStore.GetStalenessAsync(groupId, userId, cutoff, cancellationToken));

    [HttpGet("profiles/stale")]
    public async Task<ActionResult<IReadOnlyList<ProfileRefreshTask>>> GetStaleProfiles(
        [FromQuery] int max, [FromQuery] DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var clampedMax = Math.Clamp(max, 1, 500);
        return Ok(await profileStore.GetStaleProfilesAsync(clampedMax, cutoff, cancellationToken));
    }

    [HttpPost("profiles/group")]
    public async Task<IActionResult> UpsertGroupProfile([FromBody] GroupSummary summary, CancellationToken cancellationToken)
    {
        await profileStore.UpsertGroupAsync(summary.GroupId, summary, cancellationToken);
        return NoContent();
    }

    [HttpPost("profiles/member")]
    public async Task<IActionResult> UpsertMemberProfile([FromBody] MemberUpsertRequest request, CancellationToken cancellationToken)
    {
        await profileStore.UpsertMemberAsync(request.GroupId, request.Profile.UserId, request.Profile, cancellationToken);
        return NoContent();
    }

    // === 心跳（Line:OutboundHere 與加密都無關——Edge 沒有本機資料庫，靠這支端點代寫自己的
    // 存活狀態，見 HttpHeartbeatReporter／HostHeartbeat 說明） ===

    [HttpPost("heartbeat")]
    public async Task<IActionResult> ReportHeartbeat([FromBody] HeartbeatRequest request, CancellationToken cancellationToken)
    {
        // ApiKey＋IP 白名單擋著大部分亂來的呼叫，但設定錯誤的 Edge（例如 MachineName 被塞了
        // 非預期的值）不該有辦法無上限長列——Role／MachineName 直接寫進主鍵欄位，這裡補上
        // 跟欄位定義（HostHeartbeat.MachineName 的 HasMaxLength(128)）一致的驗證，SQLite 不會
        // 實際擋長度所以只能在這裡擋。刻意不用 Enum.TryParse（會把 "99"／"-1" 這類沒有對應具名
        // 成員、只是恰好能轉成底層 int 的數字字串也判定為合法——這是 Enum.TryParse 廣為人知的
        // 陷阱），改成直接比對宣告的成員名稱本身
        if (!HeartbeatIdentity.IsValidRole(request.Role))
        {
            return BadRequest($"Unknown Role: {request.Role}");
        }
        if (!HeartbeatIdentity.IsValidMachineName(request.MachineName))
        {
            return BadRequest("MachineName must be non-empty and at most 128 characters.");
        }

        // Edge 不碰加密金鑰，代寫時指紋固定 null——不能拿這台（Core）自己的指紋去填 Edge 那列，
        // 那樣「金鑰指紋不一致」的比對就永遠測不出來
        await heartbeatStore.UpsertAsync(
            request.Role, request.MachineName,
            new HeartbeatReport(request.OutboxPending, request.OutboxOldestAgeSeconds, request.ProxyReachable, request.ProxyProcessStartedAt),
            encryptionKeyFingerprint: null, channel: HeartbeatChannel.Push, cancellationToken);

        // 標記「推送通道還活著」——EdgePullService 靠這個決定要不要接手輪詢。
        // 只有這條推送路徑可以呼叫；輪詢自己拉回來的心跳呼叫它會把輪詢停掉（自我震盪）
        pushHeartbeatTracker.MarkReceived();
        return NoContent();
    }
}
