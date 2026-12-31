# BACKLOG

> 已評估、確定要做、但尚未排進任何一輪的項目。每項寫到「下一輪規劃時不必重新核對」的程度。
> 排進某一輪時把該項搬進該輪 PLAN，這裡刪除。

## 1. 處理 LINE `join`／`memberJoined` 事件，預熱群組與成員的名稱／頭貼

**現況（2026-12-31 核對）**

- webhook 只處理來源為群組的 `message`、`unsend` 與文字的 `messageEdited`，其餘直接丟棄（`WebhookEventHandler.HandleEventAsync`）。
- 收回與編輯已有一條獨立於訊息的通道：`SideEvent`（帶 `Kind`）→ outbox.db 的 `SideEntries` → `POST /api/ingest/side-events` 或 `/api/edge/poll` 的 `SideEvents`。對端不支援的種類會留在佇列；拉取時 Core 以 `SupportedSideEventKinds` 宣告支援哪些。
- 名稱／頭貼刷新的唯一即時入列點是訊息落地（`IngestSideEffects.cs:20`），所以 bot 被加入群組後，群組名稱要等**第一則訊息**才開始抓；新成員也要等他第一次發言。
- 落地鏈是 `IngestEnvelope`（`IngestEnvelope.cs:6`，欄位全是訊息語意：`LineMessageId`、`MessageType`、`Text`…）→ 本機 outbox → `OutboxForwarderService` → `IIngestSink`（`DirectIngestSink` 直寫 DB、`HttpIngestSink` 打 `/api/ingest/events(-batch)`）→ `IngestSideEffects`。
- `Line:OutboundHere=false` 那側的佇列是 `NullProfileRefreshQueue`；拉取拓撲下 Core 端的刷新待辦只由落地訊息播種（`EdgePullService.cs:649-658` 的 `_pendingProfileWork`）。
- 群組清單只列 `Groups.LastMessageId != null` 的群組（`GroupsController.cs` 的 `BuildGroupListAsync`）。

**LINE 事件形狀（Messaging API）**

- `join`：bot 被加入群組。`source.type == "group"`、`source.groupId`；沒有 `userId`。
- `memberJoined`：成員加入。`joined.members[]` 每項有 `type == "user"` 與 `userId`；`source.groupId`。
- `leave`／`memberLeft`：對應離開事件，形狀對稱（`left.members[]`）。
- 這四種都有 `webhookEventId` 與 `timestamp`，也會被 redelivery 重送。

**建議設計**

1. 新增一種信封 `ProfileHintEnvelope`（`WebhookEventId`、`GroupId`、`UserIds[]`、`EventTimestamp`），與 `IngestEnvelope` 並列而不是加欄位——現有信封的必填欄位全是訊息語意，塞 null 會讓每個消費端都得加判斷。
2. `WebhookEventHandler` 對 `join` 產生 `UserIds = []` 的提示、對 `memberJoined` 產生含成員清單的提示；`leave`／`memberLeft` 本輪不處理（可另做「成員已離開、停止解析嘗試」）。
3. 佇列不用改表：`SideEntries` 的 `PayloadJson` 是 JSON、另有 `Kind` 欄，提示可以是新的 `Kind`。但它必須有 `LineMessageId`（`SideEvent.IsValid()`），提示沒有訊息編號，要先決定放寬 `SideEvent` 或另立型別。舊版 Core 不認得的種類會一直留在佇列，提示應在一段時間後丟棄，不可累積。
4. `IIngestSink` 新增 `SubmitProfileHintAsync`：`DirectIngestSink` 不寫任何資料表，只呼叫 `IngestSideEffects` 入列（群組一筆、每個成員各一筆）；`HttpIngestSink` 打新端點 `POST /api/ingest/profile-hints`。舊版 Core 回 404 時 Edge 丟棄該提示並只警告一次（比照 `ApiProfileStore.GetStaleProfilesAsync` 的 404 處理），不可卡住 outbox。
5. 拉取拓撲：Edge 端 `/api/edge/poll` 回應的待送批次要能夾帶提示；Core 端 `EdgePullService` 收到提示時把 `(GroupId, UserId)` 播進 `_pendingProfileWork`，與訊息落地的播種同一路徑。
6. 不建立 `Groups` 列、不改群組清單條件：提示只預熱快取，群組仍在第一則訊息時才出現在側欄。
7. 去重：提示是冪等的（入列多次由抑制窗口吃掉），不需要記 `WebhookEventId`；但簽章驗證與現有流程相同。
8. 若 VIEWER-2 的作業 E 已把刷新拆成名稱與圖檔兩階段，提示入列的是名稱階段任務，圖檔階段由既有機制接續。

**測試面**：`WebhookEventHandlerTests`（四種事件的解析與過濾）、兩個 sink、`IngestController` 新端點的授權與白名單（新端點不走 service 要自帶授權，見 CLAUDE.md 教訓）、`OutboxForwarderService` 對兩種信封的排空順序、`EdgePullService` 播種、`DeploymentModeTests` 各模式路由存在性。

**規模**：中到大，約 6 段；依賴 outbox schema 核對結果。

**價值**：群組名稱／照片在第一則訊息前就備妥；新成員第一次發言時名稱多半已在快取。作業 E 完成後第一則訊息後的延遲已是秒級，本項是錦上添花，不是必要條件。

## 2. 背景服務裡其餘的 `when (ex is not OperationCanceledException)`

**現況（2026-12-31 核對）**

逾時例外也是 `OperationCanceledException` 的子類別，這種寫法會放行逾時（見 `CLAUDE.md` 的開發紀律）。剩下這些位置目前沒有後果，因為內層已把逾時換成別的例外，或只碰資料庫：

- `OutboxForwarderService.cs`：主迴圈、死信檢查、送批次三處。送出端 `HttpIngestSink` 已把逾時轉成 `InvalidOperationException`；日後新增的 `IIngestSink` 實作若沒有轉換，逾時會穿出 `ExecuteAsync` 把整站停掉。
- `RetentionCleanupService.cs`：每日迴圈與孤兒回收兩處，只碰資料庫。
- `StickerContentBackfillService.cs`：一處，只碰資料庫。
- `IngestController.cs`：兩處，在請求範圍內，最多是回應碼不同。

**建議設計**：逐處改成 `catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }` 再接一般 `catch`，`EdgePullService` 是範本。背景迴圈那兩處補「內層丟 `TaskCanceledException` 而 token 沒取消」的測試。

**規模**：小，一段。
