# BACKLOG

> 已評估、確定要做、但尚未排進任何一輪的項目。每項寫到「下一輪規劃時不必重新核對」的程度。
> 排進某一輪時把該項搬進該輪 PLAN，這裡刪除。

## 1. 處理 LINE `join`／`memberJoined` 事件，預熱群組與成員的名稱／頭貼

**現況（2026-09-03 核對）**

- webhook 只處理 `type == "message"` 且來源為群組的事件，其餘直接丟棄（`WebhookEventHandler.cs:27-32`）。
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
3. outbox 要能存兩種信封：確認 outbox 表的 payload 是否為 JSON 字串加型別欄位（**待核對** `Outbox*` 的 schema）；若只存 `IngestEnvelope` 的欄位，就要加 `Kind` 欄位與一次 outbox migration（outbox 是本機 SQLite，migration 走既有機制）。
4. `IIngestSink` 新增 `SubmitProfileHintAsync`：`DirectIngestSink` 不寫任何資料表，只呼叫 `IngestSideEffects` 入列（群組一筆、每個成員各一筆）；`HttpIngestSink` 打新端點 `POST /api/ingest/profile-hints`。舊版 Core 回 404 時 Edge 丟棄該提示並只警告一次（比照 `ApiProfileStore.GetStaleProfilesAsync` 的 404 處理），不可卡住 outbox。
5. 拉取拓撲：Edge 端 `/api/edge/poll` 回應的待送批次要能夾帶提示；Core 端 `EdgePullService` 收到提示時把 `(GroupId, UserId)` 播進 `_pendingProfileWork`，與訊息落地的播種同一路徑。
6. 不建立 `Groups` 列、不改群組清單條件：提示只預熱快取，群組仍在第一則訊息時才出現在側欄。
7. 去重：提示是冪等的（入列多次由抑制窗口吃掉），不需要記 `WebhookEventId`；但簽章驗證與現有流程相同。
8. 若 VIEWER-2 的作業 E 已把刷新拆成名稱與圖檔兩階段，提示入列的是名稱階段任務，圖檔階段由既有機制接續。

**測試面**：`WebhookEventHandlerTests`（四種事件的解析與過濾）、兩個 sink、`IngestController` 新端點的授權與白名單（新端點不走 service 要自帶授權，見 CLAUDE.md 教訓）、`OutboxForwarderService` 對兩種信封的排空順序、`EdgePullService` 播種、`DeploymentModeTests` 各模式路由存在性。

**規模**：中到大，約 6 段；依賴 outbox schema 核對結果。

**價值**：群組名稱／照片在第一則訊息前就備妥；新成員第一次發言時名稱多半已在快取。作業 E 完成後第一則訊息後的延遲已是秒級，本項是錦上添花，不是必要條件。
