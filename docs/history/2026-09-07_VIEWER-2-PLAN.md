# VIEWER-2 規劃：訊息合併／隱藏、規則框架統一、EdgeProxy 存活可觀測

> 狀態：全案完成（2026-09-07）
> 基準：dev@914c564（1366 綠）
> 來源：使用者四項需求（合併 `+1`、隱藏關鍵字／使用者、規則全站／本機、EdgeProxy 心跳評估）
> 實作方式：後端、migration、設定頁 UI 委派 **agy**（模型 `gemini-3.8-flash-high`，整輪不換）；
> `chat.js`、`rules.js` 與其 Node 測試、文件與部署腳本由 **Claude 親做**
> 分支：`feature/viewer-2`（從 dev 開）

## 需求原文

1. 包含指定關鍵字的訊息合併（`OO+1`、`XX +1` 收成一列並顯示累計數；被中斷後重新累計；點選展開成 modal 並排顯示）。
2. 新增隱藏關鍵字與隱藏使用者：命中的訊息隱藏且不提示；使用者的設定方式比照高亮人員。
3. 評估把全部關鍵字功能與人員高亮改成可選「全站共用」或「本機有效」。
4. 評估 EdgeProxy 是否需要心跳以避免 IIS 站台休眠、隨時可即時同步、且不塞爆 log。
5. 群組名稱／頭貼、使用者名稱／頭貼、貼圖在第一次加入時同步很慢，畫面長時間顯示 Id，縮短同步時間。

## 核對結果（全部實際讀過程式碼，`docs/history/` 未讀）

| # | 事實 | 位置 |
|---|---|---|
| V1 | 訊息列由單一工廠建立；append／prepend 各有一套串流游標（日期鍵、上一位發言者），prepend 接縫另有日期分隔線去重 | `chat.js:1297`、`:1385-1392`、`:1421-1437` |
| V2 | 多處以 `.message-row` 逐列處理且只認單一 `data-message-id`：高亮重算、搜尋上色、Pending 更新、ResizeObserver、進場動畫 | `chat.js:460`、`:1082`、`:1449`、`:1372` |
| V3 | 前端零測試；chat.js 約 2900 行、settings.js 約 1100 行 | repo 無 package.json；Node v21 在機上 |
| V4 | 側欄未讀數與最後訊息預覽由後端算，搜尋在後端；純前端隱藏擋不住 badge、預覽與搜尋結果 | `GroupsController.cs:164-217`、`MessagesController.cs:263` |
| V5 | 往前加載只在「有訊息」時才推進游標；`afterId` 回應不帶 `latestId`，前端拿最後一則 id 當 `newestId` | `chat.js:2170-2176`、`:2224`、`:2262` |
| V6 | 訊息視窗以 500 筆上限撈出後在記憶體套遮蔽；加密開啟時 `Text` 是密文，SQL LIKE 不可用 | `MessagesController.cs:107-135`、`ENCRYPTION.md:56` |
| V7 | 檢視端無登入、無 cookie，只有 IP 白名單；「本機」只能是 localStorage，且綁 origin | `IpAllowlistMiddleware.cs` |
| V8 | 高亮關鍵字／人員三張表與遮蔽關鍵字後端 CRUD、前端列表／表單／範圍勾選皆為複製貼上，無共用元件 | `SettingsController.cs:154-220` vs `:352-409`；`settings.js:37-108` vs `:173-240` |
| V9 | 高亮規則表 `AddHighlightRules` migration 只在 dev，master 尚未上線；可安心重整表結構 | `Migrations/Sqlite/20260902024954_AddHighlightRules.cs` |
| V10 | localStorage 常數由 `chat.js` 單一定義，經 `window.messageService*` 出口共享；設定變更以 `settingsDirty` 在 modal 關閉時發事件 | `chat.js:233-251`、`settings.js:1058-1062` |
| V11 | 右鍵／長按選單目前四個項目（高亮／取消，全部或目前群組） | `chat.js:478-523` |
| V12 | `GroupDeletionService` 逐表清理裸 GroupId 規則表並回報計數 | `GroupDeletionService.cs:72-98` |
| V13 | `ENCRYPTION.md` 明列高亮規則以明文存放 | `ENCRYPTION.md:68-70` |
| V14 | `/api/users` 跨群組去重、匿名回代號不指派；`members/resolved?ids=` 解析單群組成員 | `UsersController.cs:22`、`chat.js:2317` |
| E1 | EdgeProxy 在 DI 提早 return，零 HostedService，純被動行程；測試斷言此事 | `MessageServiceCoreServiceCollectionExtensions.cs:129-158`、`DeploymentModeTests.cs:1116-1135` |
| E2 | IIS 閒置逾時只看 request，行程內計時器不算；正解是集區設定，腳本已做但未設 CLR 版本，文件理由只講背景服務、驗證步驟叫人看主機狀態頁而 proxy 不在表上 | `Set-AppPool.ps1:62-75`、`DEPLOYMENT-GUIDE.md:327-330`、`:405-407`、`:429` |
| E3 | NLog、無 request logging、`/healthz` 零 log、轉發成功零 log、失敗 10 分鐘節流 | `nlog.config:29-34`、`appsettings.json:4`、`EdgeProxyForwarderMiddleware.cs:43` |
| E4 | `/proxy-admin/errors` 已回 `ProcessStartTimeUtc`；Edge 只在人工開 `/edge-admin` 時拉一次 | `ProxyAdminEndpoints.cs`、`EdgeAdminEndpoints.cs:201`、`:267-307` |
| E5 | `edge-proxy-errors` 具名 client 只在 Edge 區塊註冊；AllInOne 走 proxy 時不存在 | `MessageServiceCoreServiceCollectionExtensions.cs:379-382` |
| E6 | 心跳鏈路：`HeartbeatReport` → `DbHeartbeatReporter`／`HttpHeartbeatReporter` → `IngestController.ReportHeartbeat` → `DbHeartbeatStore`；拉取拓撲另經 `EdgeController` poll 回應與 `EdgePullService.WriteHeartbeatAsync`；`HostHeartbeats` 無 proxy 欄位 | `HeartbeatRequest.cs`、`IngestController.cs:212-239`、`EdgeController.cs:77`、`EdgePullService.cs:568` |
| E7 | `HeartbeatService` 的失敗節流是私有欄位實作，每 10 分鐘一則 | `HeartbeatService.cs:25-31` |
| E8 | `EdgeProxy:TimeoutSeconds` 為啟動快照，改設定要重啟；文件未寫 | `MessageServiceCoreServiceCollectionExtensions.cs:142` |
| S1 | 成員名稱／頭貼的畫面更新靠 30 秒輪詢，群組名稱／照片靠 10 秒側欄輪詢；分頁失焦兩者都跳過 | `chat.js:9`、`:7`、`:2306`、`:1974` |
| S2 | profile 刷新是單一消費者串行；群組一輪串三段 HTTP（摘要 → 圖檔 → 成員數），成員兩段；首次進群「群組＋N 個成員」全排同一條線 | `ProfileRefreshService.cs:60`、`LineProfileClient.cs:55-68`、`:120-132` |
| S3 | `LineProfile`、`LineProfileImage`、`LineSticker` 三支 HttpClient 都沒設 Timeout（預設 100 秒） | `MessageServiceCoreServiceCollectionExtensions.cs:338-350` |
| S4 | 名稱與圖檔綁同一次 upsert；圖檔慢或失敗，名稱也不落地。既有過期判定 `PictureUrl != PictureFetchedUrl` 天然能表達「圖檔待補」 | `DbProfileStore.cs:62-64`、`:144-187`、`LineProfileClient.cs:66-67` |
| S5 | 打 LINE 失敗冷卻固定 10 分鐘；下一個補救是 15 分鐘一次的背景補刷；沒有中間檔位 | `ProfileCacheOptions.cs:13`、`:19`、`ProfileRefreshService.cs:162` |
| S6 | 成員數 API 排在名稱之後的關鍵路徑；失敗會吞掉但仍佔滿逾時 | `LineProfileClient.cs:68`、`:87-115` |
| S7 | webhook 只處理 `message` 事件；`join`／`memberJoined` 直接丟棄，群組名稱要等第一則訊息才開始抓 | `WebhookEventHandler.cs:27-32` |
| S8 | `BackfillIntervalMinutes`／`BackfillMaxPerScan` 沒寫進 appsettings | `appsettings.json:62-65` |
| S9 | 貼圖：落地即入列、worker 無延遲、並行 3、前端 3 秒輪詢；唯一問題是 S3 | `IngestSideEffects.cs:16`、`ContentDownloadService.cs:46-77`、`chat.js:2272` |
| S10 | 上游對名稱空值與成員數空值已有保護（非空才覆寫）；`GroupSummary`／`MemberProfile` 的圖檔欄位全部可選；`ProfileStaleness` 已回 `PictureFetchedUrl` 與 `HasPicture` 但**沒有** `PictureUrl` | `DbProfileStore.cs:151-158`、`:222`、`GroupSummary.cs`、`ProfileStaleness.cs` |
| S11 | 拉取拓撲：Edge 的 staleness 是 Core 派工時的快照（`EdgeProfileStaging._staleness`），結果經 poll 回應由 Core 套用；`ProfileRefreshTask` 也經 `profiles/stale` API 序列化 | `EdgeProfileStaging.cs:20`、`StagingProfileStore.cs`、`ApiProfileStore.cs:53-72` |
| S12 | 群組清單 DTO 沒有「已解析」旗標；成員有（`profileResolved`，名稱與頭貼都定案才為真） | `GroupDto.cs`、`MemberProfileResolver.cs:44-51` |

## 定案

| 待決 | 定案 |
|---|---|
| 規則表結構 | 統一成 `ViewerRules`＋`ViewerRuleGroups` 兩張表，取代高亮三張表（資料搬移 migration）；`MaskKeywords` 不動 |
| 全站／本機粒度 | 每條規則各自選；全站在 DB、本機在 localStorage；生效集合取聯集 |
| 隱藏規則 | 只做全站（後端強制，前端不可能做到「不提示」） |
| 遮蔽關鍵字 | 維持全站，不支援本機 |
| 合併比對 | 不分大小寫子字串包含；至少兩則才收成一列；只對文字訊息 |
| EdgeProxy | 不做站內心跳。文件與腳本明寫集區設定為必做；Edge 心跳週期順帶探測 proxy 並回報到主機狀態頁 |
| 右鍵選單全站／本機 | 選單只問範圍，儲存位置由設定頁「右鍵新增預設存到」偏好（本機）決定 |
| 規則搬移 | 設定頁每條規則提供「複製到全站」／「複製到本機」 |
| 規則異動稽核 | 新增／修改／刪除各記一則 Information，含種類、值、範圍、來源 IP；遮蔽關鍵字一併補齊 |
| `Set-AppPool.ps1` | 統一設 `managedRuntimeVersion=""`；偵測到 Web-AppInit 時設 `applicationInitialization` 暖機 `/healthz` |
| 側欄預覽被隱藏 | 往前找最近一則可見訊息，找不到留空 |
| 實作方式 | 後端／migration／設定頁 UI 委派 agy；chat.js、rules.js、Node 測試、文件、腳本由 Claude 親做 |
| `join`／`memberJoined` 預熱 | 本輪不做，細節記在 `docs/BACKLOG.md` 第 1 項，下一輪做 |
| 名稱與圖檔兩階段落地（E3） | 做；是 S4 的根因修法，其餘四項治不到它 |
| 群組標頭快速輪詢的資料來源 | 新增 `GET /api/groups/{groupId}` 單群組端點；不動訊息 DTO |

## 作業總覽

| 作業 | 內容 | 規模 | 相依 | 順序 |
|---|---|---|---|---|
| D | EdgeProxy 存活與可觀測：文件與腳本、心跳帶 proxy 狀態、主機狀態頁欄位 | 中 | — | 1 |
| E | 首次同步加速：前端輪詢節奏、HttpClient 逾時、名稱與圖檔兩階段、消費並行、漸進退避 | 大 | — | 2 |
| A | 規則框架統一：通用規則表、通用 API、前端規則模組（含本機規則）、設定頁通用元件 | 大 | — | 3 |
| B | 隱藏關鍵字／使用者：規則快照、訊息視窗與游標契約、側欄與搜尋過濾 | 中 | A | 4 |
| C | 合併訊息：純函式、合併列、展開 modal | 中 | A | 5 |

委派模型：agy `gemini-3.8-flash-high`。Claude 親做的階段標「Claude」。

---

## 作業 D：EdgeProxy 存活與可觀測

### 現況與核對結果

E1～E8。結論：站內心跳無法避免 IIS 回收（E2），問題本質是「集區設定漏做沒有訊號」加「proxy 是否活著沒人知道」。

### 定案

- 不新增任何 HostedService 到 EdgeProxy（維持 E1 的測試斷言）。
- 集區設定是每台主機必做，文件理由補上 EdgeProxy 的版本；腳本補齊 CLR 與暖機。
- 探測方向是 Edge（或 AllInOne）→ proxy，只在 `Line:OutboundVia=EdgeProxy` 時啟用，因為只有這個拓撲保證該方向防火牆已開。探測掛在既有心跳週期上，不另開計時器。
- 每分鐘一次探測零 log（E3）；失敗轉態一則 Warning、持續期間每 10 分鐘一則摘要、恢復一則 Information，與心跳本身的節流同一實作。

### 改動

1. **D1（Claude）文件與腳本**
   - `deploy/Set-AppPool.ps1`：集區設 `managedRuntimeVersion=""`；新增可選參數指定 application 路徑（站台底下的 alias，EdgeProxy 用），省略時作用於站台根；偵測到 Web-AppInit 已安裝時，對該路徑設 `applicationInitialization`（`doAppInitAfterRestart=true`、暖機頁 `/healthz`），未安裝則跳過並維持既有 Warning；不碰 `web.config`（模組未裝時會 500.19）。收尾提示補一句 EdgeProxy 的驗證方式。
   - `docs/DEPLOYMENT-GUIDE.md`：D4 補「EdgeProxy 沒有背景服務但是被動行程，回收後第一個 webhook 得冷啟動、可能吃 502 靠 redelivery」一段；E1c 步驟 2 改成帶 application 路徑的腳本指令；`:429` 改為「主機狀態頁的 EdgeProxy 欄位」；補 `EdgeProxy:TimeoutSeconds` 為啟動快照。
   - `docs/DEPLOYMENT-MODES.md:321-325`「EdgeProxy 不回報心跳」段改寫成新機制。
   - 驗收：PowerShell 語法解析無錯（`[System.Management.Automation.PSParser]::Tokenize`）；文件寫作紀律掃描（CLAUDE.md 列的字眼零命中）。

2. **D2（agy）資料層與儲存**
   - `HostHeartbeat` 新增 `ProxyReachable`（bool?）與 `ProxyProcessStartedAt`（DateTimeOffset?），兩套 migration `AddHostHeartbeatProxyStatus`＋snapshot。
   - `HeartbeatReport` 帶同兩欄；`IHeartbeatStore.UpsertAsync`／`DbHeartbeatStore` 寫入；未探測的主機固定 null。
   - 驗收：`MessageDbMigrationsConsistencyTests` 綠；`DbHeartbeatStoreTests` 新增「兩欄寫入與 null 保留」案例；測試總數 ≥ 1368。

3. **D3（agy）傳輸鏈**
   - `HeartbeatRequest`（Edge→Core）、`EdgeController` poll 回應的心跳欄位、`EdgePullService.WriteHeartbeatAsync` 三條路徑貫穿兩欄；缺欄位視為 null（舊版相容）。
   - 驗收：`HttpHeartbeatReporterTests` 與 EdgePull 相關測試新增「欄位透傳」與「缺欄位為 null」案例；測試總數比 D2 多 ≥ 3。

4. **D4（agy）探測服務**
   - 新增探測服務：GET `{OutboundProxyBaseUrl}/proxy-admin/errors`，成功解析 `processStartTimeUtc` 即 `Reachable=true`；任何非 2xx 或例外為 `Reachable=false`、`StartedAt=null`。用既有 `edge-proxy-errors` 具名 client（5 秒逾時），該 client 的註冊條件改為「`OutboundProxyBaseUrl` 非空」與模式無關（E5），`EdgeAdminEndpoints` 消費端不變。
   - 探測服務是**單例、附快取、按需觸發**：`GetStatusAsync` 在上次結果不到 60 秒（暫定）時直接回快取，否則重新探測；同一時間只允許一次探測在途。註冊條件只看 `OutboundVia == EdgeProxy`，與心跳服務是否註冊無關。
   - 兩個消費端：`HeartbeatService` 每週期回報前呼叫一次；拉取拓撲下 Edge 不跑心跳服務（`Ingest:Channel=Pull` 時不註冊），改由 `EdgeController.Poll` 組心跳欄位時呼叫同一個方法——每秒一次的 poll 命中的是快取，不會每秒探測。未註冊探測服務的主機兩欄固定 null。探測失敗不影響心跳本身送出。
   - 失敗節流：把 `HeartbeatService` 的私有節流抽成共用小型別，心跳與探測各持一個實例；注入 `TimeProvider`。
   - 不得為探測服務加可選相依；不在 EdgeProxy 模式註冊任何 HostedService。
   - 驗收：`HeartbeatServiceTests` 新增「探測成功寫入兩欄」「失敗寫 false／null」「失敗節流：連續失敗 10 分鐘內只一則 Warning」「未設 EdgeProxy 不探測」；`DeploymentModeTests` EdgeProxy 零 HostedService 仍綠；測試總數比 D3 多 ≥ 4。

5. **D5（agy）API 與主機狀態頁**
   - `HostHeartbeatDto` 加兩欄；`SettingsController` 投影；`settings.js` 主機狀態表新增「EdgeProxy」欄：`null` 顯示「—」、`true` 顯示綠色「可達」加 title 為啟動時間、`false` 顯示紅色「不可達」並附提示「檢查 `EdgeProxy:AllowedClientIps` 與 Edge→proxy 防火牆」。
   - 驗收：Settings API 測試新增投影案例；`settings.js` 檔案編碼為 UTF-8（`file` 指令確認）；測試總數比 D4 多 ≥ 1。

### 測試／驗收（作業層級）

- `dotnet test` 全綠，總數 ≥ 1376。
- grep `AddHostedService` 在 EdgeProxy return 之前零命中。
- 文件三份與腳本改動經 Claude 逐行讀過。

---

## 作業 E：首次同步加速（名稱／頭貼／貼圖）

### 現況與核對結果

S1～S12。理想狀況後端一到三秒寫回 DB，但畫面平均再等 15 秒（成員）或 5 秒（群組）；任何一段逾時就是 10 分鐘。貼圖鏈健康，只受 S3 影響。三個根因：前端輪詢節奏（S1）、單消費者串行加無逾時（S2、S3）、名稱被圖檔綁死加失敗無中間檔位（S4、S5）。

### 定案

- 不新增背景服務；所有改動落在既有的 `ProfileRefreshService`、`LineProfileClient`、`IProfileStore` 三者與前端。
- **任務分兩階段**：`ProfileRefreshTask` 增加 `Phase`（`Name`＝預設、`Picture`）與可選的 `PictureUrlHint`。預設值必須讓舊版 Core 經 `profiles/stale` 回傳的任務（沒有這兩欄）行為與現在相同。
- **名稱階段**：只打摘要／profile API，不下載圖檔、不查成員數；upsert 名稱與 `PictureUrl`。成功後立刻把同鍵的圖檔階段任務入列（帶 `PictureUrlHint` 與這次查到的 `PictureFetchedUrl`／`HasPicture`）；群組即使沒有 `PictureUrl` 也要入列圖檔階段，因為成員數在那裡抓。
- **圖檔階段**：不打摘要／profile API；有 `PictureUrl` 且與 `PictureFetchedUrl` 不同才下載；群組另抓成員數。結果沿用既有的 `UpsertGroupAsync`／`UpsertMemberAsync`，名稱欄位傳 null（既有「非空才覆寫」保護，S10）。暫時性下載失敗記失敗、永久性失敗記 `PictureFetchedUrl`（既有語意不變）。
- **過期判定拆開**：`ProfileStaleness` 新增 `GroupPictureUrl`、`MemberPictureUrl` 與名稱／圖檔分開的 stale 旗標；既有 `GroupStale`／`MemberStale` 維持「任一為真」的舊語意供舊版對端使用。訊息觸發的名稱階段任務進來時：名稱過期才跑名稱階段；只有圖檔過期就直接跑圖檔階段，不重打摘要 API。
- **抑制表分命名空間**：名稱與圖檔各自有鍵；名稱成功的 5 分鐘抑制不擋圖檔階段。
- **並行**：消費端 N 個 worker 讀同一個 channel，`ProfileCache:MaxConcurrency` 暫定 3，合法範圍 1～10（LINE API 有限流，設定超界時夾到邊界並記一則 Warning）；在途去重以**鍵**為單位（群組鍵、成員鍵分開，同階段才算同鍵），不是以任務為單位——同一任務裡群組鍵在途、成員鍵不在途時，成員部分照常處理；被丟棄的部分由抑制窗口到期後的下一則訊息或補刷再觸發。
- **log 量**：每次打 LINE 失敗沿用既有一則 Warning；自動重試本身不另記，成功恢復不記。單鍵最壞四則 Warning 後進入 10 分鐘檔。
- **漸進退避**：打 LINE 的暫時性失敗（例外、暫時性圖檔失敗）依同鍵連續失敗次數 10 秒 → 30 秒 → 2 分 → 之後固定 `FailureRetryAfter`；成功歸零。API 回 404（bot 被踢、成員已離開）直接 `FailureRetryAfter`，不走漸進。內部通道失敗維持 30 秒。
- **自動重試**：暫時性失敗在前三檔（10 秒、30 秒、2 分）到期時由服務自己重新入列同一任務，每鍵最多一個待重試；到 `FailureRetryAfter` 檔就不再自動重試，交給訊息觸發與背景補刷。重啟後待重試遺失，背景補刷涵蓋。延遲用 `TimeProvider`。
- **HttpClient 逾時**：`LineProfile` 10 秒、`LineProfileImage` 15 秒、`LineSticker` 15 秒（暫定，執行端可依實測調整並記理由）。
- **前端**：待解析成員改掛在 3 秒訊息輪詢尾巴，前 5 次每 3 秒，之後每 30 秒，總上限沿用 10 次；分頁失焦仍跳過。群組標頭：`GroupDto` 新增 `profileResolved`（名稱非 GroupId、且圖檔已下載或無圖或已判永久不可得）；目前群組未解析時以同一節奏打 `GET /api/groups/{groupId}`，解析或 10 次後停止；10 秒側欄輪詢照舊。
- 設定與文件：`ProfileCache:MaxConcurrency`、`BackfillIntervalMinutes`、`BackfillMaxPerScan` 補進 appsettings 與 README／DEPLOYMENT-MODES 的補刷段。
- 拉取拓撲（S11）：`ProfileStaleness` 與 `ProfileRefreshTask` 的新欄位隨既有 JSON 自然流過；Edge 端圖檔階段的 `PictureUrl` 來自名稱階段的 API 回應（hint），不依賴 Core 重派。

### 改動

1. **E1（agy）HttpClient 逾時**
   - 三支 client 設 Timeout；`LineHttpClientRegistrationTests` 斷言三個值。
   - 驗收：測試總數比作業 D 收尾多 ≥ 3。

2. **E2（agy）`ILineProfileClient` 拆分**
   - 摘要／profile 方法不再下載圖檔、不再抓成員數；圖檔下載與成員數成為介面上的獨立方法；既有的 known-url／hasPicture 短路邏輯保留在下載方法。
   - 驗收：`LineProfileClientTests` 改寫，新增「摘要不觸發圖檔請求」「下載方法的短路」案例；測試總數不減。

3. **E3（agy）`ProfileStaleness` 與 `IProfileStore`**
   - 新欄位如定案；`DbProfileStore.GetStalenessAsync` 填入；`GetStaleProfilesAsync` 回傳的任務依「名稱過期或圖檔過期」標上正確 `Phase`。
   - 驗收：`DbProfileStoreTests` 新增名稱過期／圖檔過期／兩者皆過期／皆新鮮四種投影，與補刷任務的 `Phase` 標記；`StagingProfileStoreTests`／`ApiProfileStoreTests` 新增「舊形狀 JSON 缺新欄位仍可反序列化且行為同舊版」；測試總數比 E2 多 ≥ 6。

4. **E4（agy）`ProfileRefreshService` 兩階段**
   - 名稱階段與圖檔階段如定案；抑制鍵分成名稱與圖檔兩組（名稱成功的 5 分鐘抑制不可擋掉圖檔階段）；群組即使無 `PictureUrl` 也入列圖檔階段（成員數在那裡抓）；圖檔階段的下載網址優先用 `PictureUrlHint`、退回 staleness 的 `PictureUrl`。維持單一消費迴圈與現行固定冷卻。
   - 驗收：`ProfileRefreshServiceTests` 新增 ≥ 8：名稱階段不抓圖與成員數、成功後入列帶 hint 的圖檔任務、只有圖檔過期時不打摘要 API、皆不過期時零呼叫、名稱失敗不入列圖檔階段、圖檔階段組出的 upsert 名稱為 null、成員無網址時不下載、名稱抑制不擋圖檔階段。既有斷言不得放寬。

5. **E5（agy）並行、漸進退避、自動重試**
   - `ProfileCache:MaxConcurrency`（暫定 3，合法 1～10，超界夾邊界並記 Warning）；多 worker 讀同一 channel；在途去重以鍵為單位（群組與成員、名稱與圖檔各自獨立）。
   - 漸進退避 10 秒 → 30 秒 → 2 分 → `FailureRetryAfter`，成功歸零；404 直接 `FailureRetryAfter` 不計入連續失敗；內部通道失敗維持 30 秒。前三檔到期自動重新入列，每鍵最多一個待重試，延遲走 `TimeProvider`，服務停止時取消不入列。
   - 驗收：`ProfileRefreshServiceTests` 新增 ≥ 8：退避序列四檔、成功歸零、404 直接最長檔、自動重試在前三檔發生且第四檔不發生、同鍵在途去重、不同鍵可並行、並行度超界夾邊界。

6. **E6（agy）群組單筆端點與 `profileResolved`**
   - `GroupDto` 加 `profileResolved`，清單與新端點都填；判定需要 `Groups.PictureUrl`、`PictureFetchedUrl` 與圖檔存在性，清單投影補這三個純量（不得 Include 圖檔子實體，見 CLAUDE.md 資料層規則）。`GET /api/groups/{groupId}` 回同一 DTO（未讀 0、預覽 null），不存在 404；沒有訊息的群組也回 200（它只是還沒出現在側欄）。
   - 驗收：`GroupsControllerTests` 新增旗標四態與單筆端點案例；測試總數比 E4 多 ≥ 4。

7. **E7（Claude）前端輪詢節奏**
   - 如定案；單群組端點的回應同時就地更新側欄該群組列的名稱與頭貼（不等 10 秒重建）；appsettings 與文件同步在此段做。
   - 驗收：瀏覽器面板實測新群組第一則訊息後名稱在 3 秒內出現、頭貼隨後補上；分頁失焦不輪詢。

### 測試／驗收（作業層級）

- `dotnet test` 全綠，總數 ≥ 作業 D 收尾（1391）+ 31。
- 實機觀察（收尾時）：bot 新進群組第一則訊息後，群組名稱、成員名稱 ≤ 5 秒，頭貼 ≤ 10 秒。

---

## 作業 A：規則框架統一

### 現況與核對結果

V7～V14。根因：三種前端判定規則形狀相同只差種類，再抄三份會讓第四份複製貼上成為常態。

### 定案

- 規則種類（`Kind`）五種：`HighlightKeyword`、`HighlightUser`、`MergeKeyword`、`HideKeyword`、`HideUser`。
- 資料表 `ViewerRules`（Id、Kind、Keyword?、UserId?、ApplyToAllGroups）＋ `ViewerRuleGroups`（RuleId、GroupId，CASCADE）；沒有指向 `Groups` 的外鍵，沿用裸 GroupId 慣例。
- 人員規則的範圍是「全部群組」或「恰好一個群組」；新增同種類、同 userId、同範圍時回既有那列（冪等，沿用高亮人員行為）。
- 關鍵字規則長度上限沿用遮蔽關鍵字既有限制；前後空白修掉；空字串 400。
- 本機規則只存在 localStorage，形狀與 DB 規則一致並多一個用戶端產生的 id；種類只允許 `HighlightKeyword`、`HighlightUser`、`MergeKeyword`。
- 舊路由 `highlight-keywords`／`highlight-users`／`highlight-rules` 不保留，前端是唯一消費者。
- 規則異動記 Information：種類、值（關鍵字或 userId）、範圍、來源 IP；遮蔽關鍵字三個寫入端點一併補。

### 改動

1. **A1（agy）資料層與搬移**
   - 新實體與 DbContext 設定；兩套 migration `AddViewerRules`：建兩張表 → 以 SQL 把 `HighlightKeywords`／`HighlightKeywordGroups`／`HighlightUsers` 搬入（人員規則有 GroupId 者轉成 `ApplyToAllGroups=false` 加一列 join）→ 刪舊三張表；`Down` 反向。
   - `GroupDeletionService`：刪群組時刪該群組的 `ViewerRuleGroups` 列，並刪除「`ApplyToAllGroups=false` 且已無任何 join 列」的規則；結果記錄的 `HighlightScopeCount` 改名為通用計數。
   - 驗收：`MessageDbMigrationsConsistencyTests` 綠；比照 `AnonymousLabelUniqueMigrationTests` 寫 SQLite 搬移測試（先跑到前一版 migration、塞三張舊表資料、升級後斷言筆數與範圍一致、降級後回到原形）；`GroupDeletionTests` 新增「刪群組後單群組規則被清、全站規則保留」；測試總數比作業 D 收尾多 ≥ 3。

2. **A2（agy）通用 API**
   - `GET /api/settings/rules`：回全部規則，人員規則附依當前顯示模式解析的名稱與群組名稱（匿名回代號、不指派）。
   - `POST /api/settings/rules`：`{kind, keyword?, userId?, applyToAllGroups, groupIds}`；種類與值的組合驗證（關鍵字種類必須有 keyword、人員種類必須有 userId）；人員冪等。
   - `PUT /api/settings/rules/{id}`：只允許關鍵字種類改關鍵字與範圍。
   - `DELETE /api/settings/rules/{id}`。
   - 刪除舊三組路由與三個 DTO；`MaskingService` 的快取失效路徑接上規則寫入（B 要用）。
   - 稽核 log 如定案。
   - 驗收：`HighlightSettingsTests` 改寫為 `ViewerRulesTests`，案例數 ≥ 18（含五種種類各一、冪等、驗證 400、匿名名稱解析）；grep `highlight-keywords|highlight-users|highlight-rules|HighlightKeywordDto|HighlightUserDto` 全 repo（含 tests）零命中；測試總數比 A1 多 ≥ 3。

3. **A3（Claude）前端規則模組 `wwwroot/js/rules.js`**
   - 同一檔在瀏覽器掛 `window.messageServiceRules`、在 Node 可 `require`。
   - 內容：localStorage 本機規則存取（鍵 `chat-local-rules`，含 `version`；JSON 損壞視為空並回報；寫入例外回報）、`chat-rule-default-store` 偏好、合併規則提供者（DB 規則加本機規則）、判定函式（關鍵字命中：依關鍵字長度由長到短、範圍檢查；人員命中）。
   - Node 測試放 `MessageService.Web.Tests/ClientScripts/`，`node --test MessageService.Web.Tests/ClientScripts` 執行；CLAUDE.md 開發紀律補這條指令。
   - 驗收：Node 測試 ≥ 8 案（本機 CRUD、損壞 JSON、聯集、長關鍵字優先、範圍、人員全站與單群組）。

4. **A4（agy）設定頁通用元件**
   - `settings.js`＋`_SettingsModal.cshtml`：一個關鍵字清單／表單元件參數化四種用途（遮蔽含替換字串欄、高亮、合併、隱藏），一個人員清單元件參數化兩種用途（高亮、隱藏）。
   - 頁籤：「關鍵字遮蔽」不變；「訊息高亮」改用元件；新增「訊息合併」；新增「訊息隱藏」，標題註明「全站生效」。
   - 高亮與合併的新增表單有「儲存位置：全站／本機」；清單每列顯示來源 badge，並提供「複製到全站」或「複製到本機」；隱藏無此選項。
   - 「訊息高亮」頁籤加「右鍵新增預設存到：全站／本機」偏好。
   - 本機規則的任何變更都設 `settingsDirty`。
   - 本機人員規則名稱解析：全部群組走 `/api/users`，單群組走 `members/resolved?ids=`。
   - 不得複製既有的 `renderKeywordRow`／`renderHighlightKeywordRow` 兩份，必須收斂成一份。
   - 驗收：grep `renderHighlightKeywordRow|renderHighlightUserRow|handleHighlightKeywordSubmit` 零命中；檔案編碼 UTF-8；Claude 以瀏覽器面板實測四個頁籤的新增／刪除／搬移各一次。

5. **A5（Claude）chat.js 接入**
   - `state.highlightRules` 改為規則提供者；`isHighlighted` 改用 `rules.js` 判定；右鍵選單依偏好把人員規則寫到全站或本機，本機寫入後即時重算高亮。
   - 驗收：瀏覽器面板實測高亮規則全站與本機各一條生效、刪除後消失。

### 測試／驗收（作業層級）

- `dotnet test` 全綠；Node 測試全綠。
- 升級路徑：在含高亮規則的 dev 資料庫上跑 migration，規則原樣出現在新頁籤。

---

## 作業 B：隱藏關鍵字與使用者（後端強制）

### 現況與核對結果

V4～V6。根因：「不提示」的三個出口（未讀 badge、預覽、搜尋）全在後端，隱藏必須在 API 層做。

### 定案

- 隱藏規則進 `IMaskingRuleSet` 快照：每個請求載一次，與遮蔽同生命週期與快取失效。
- 比對用**原文**（遮蔽前）、不分大小寫子字串；關鍵字只對文字型別訊息，人員對所有型別。
- 使用者隱藏下推 SQL；關鍵字隱藏一律在記憶體（與遮蔽、搜尋同語意，不受加密影響）。
- 游標契約：訊息視窗回應新增 `oldestId`，並在 `afterId` 路徑也回 `latestId`；兩者都是**未過濾集合**的最小／最大 Id。前端只用游標推進，不用訊息 id。
- 頁面濾光處理：`beforeId` 路徑可見數為 0 且 `hasMore` 時以 `oldestId` 為新游標續撈；`afterId` 路徑可見數為 0 且撈滿上限時以 `latestId` 續撈；兩者迭代上限暫定 5 次，用盡即回目前結果。`days=` 初載不續撈（前端既有的擴大天數視窗處理）。
- `aroundId` 錨點被隱藏視同不存在回 404。`Truncated` 以未過濾集合判定。
- 未讀計數：沒有任何隱藏規則時走既有 SQL COUNT；有規則時撈最多 100 筆候選（Id、UserId、MessageType、Text，使用者規則已下推）在記憶體過濾後計數。
- 預覽：最後一則可見即用；被隱藏時往前撈最多 20 筆候選取第一則可見；都沒有則預覽為空字串，最後訊息時間與排序不變。群組仍列出。
- 搜尋：文字命中與名稱命中兩組候選各在配額套用**之前**過濾。
- `Monitoring:MessageSilenceWarnHours` 的「最後收到訊息」不受隱藏影響。
- 生效時間：規則快照走既有 `IMemoryCache` 30 秒 TTL，且 `InvalidateCache` 只作用於本機程序（`MaskingService.cs:39-52`）。寫入規則的那台立即生效；Core 與 Viewer 同時提供 UI 的拓撲下，另一台最晚 30 秒後生效。與遮蔽關鍵字現行行為相同，不另做跨機失效。
- 誤設保護：新增隱藏關鍵字與「隱藏此人（全部群組）」都要過確認對話框（沿用刪除確認 modal 的靜態背景樣板與「待補關」旗標）；被隱藏的人訊息已不在畫面上，右鍵選單無處可點，**解除隱藏的唯一入口是設定頁「訊息隱藏」頁籤**，該頁籤必須以解析後名稱列出人員規則並可刪除。

### 改動

1. **B1（agy）規則快照與訊息視窗**
   - `IMaskingRuleSet` 增加隱藏判定與「該群組被隱藏的 userId 集合」；`MaskingService.LoadRulesAsync` 載入兩種隱藏規則。
   - `MessagesController` 三條路徑套用過濾、游標契約、續撈、錨點 404；`MessagesPageDto` 加 `oldestId`。
   - 驗收：`MessagesControllerTests` 新增：關鍵字隱藏、人員隱藏（單群組與全站）、貼圖不受關鍵字規則影響、整頁濾光後 `oldestId` 前進且續撈到可見、續撈 5 次上限、`afterId` 回 `latestId`、錨點隱藏 404、`Truncated` 不受過濾影響；加密開啟下關鍵字隱藏仍生效；測試總數比作業 A 收尾多 ≥ 10。

2. **B2（agy）側欄與搜尋**
   - `GroupsController`：未讀計數兩條路徑、預覽回退；`MessagesController.Search` 兩組候選過濾。
   - 驗收：`GroupsControllerTests` 新增：無規則走 SQL 路徑（未讀數與現行一致）、隱藏後未讀數扣除、上限 100 仍成立、預覽回退到前一則、全部隱藏預覽為空且群組仍列出；`MessageSearchTests` 新增：隱藏訊息不出現且不占配額、隱藏人員的名稱命中不出現；測試總數比 B1 多 ≥ 7。

3. **B3（Claude）chat.js 游標與選單**
   - `renderWindow`、`loadOlder`、`pollNewer`、`loadNewer`、搜尋跳轉五處改用 `oldestId`／`latestId`；右鍵選單新增「隱藏此人（**全部群組**）」與對應取消項，寫全站規則後重新載入視窗。（只做全部群組，與定案段一致：被隱藏的人訊息會從畫面消失、右鍵也跟著消失，逐群組隱藏會讓「我在哪些群組隱藏過誰」無從得知。）
   - 驗收：瀏覽器面板實測：隱藏後側欄未讀不增加、預覽跳到前一則、搜尋搜不到、載入更早在整頁被濾光時仍能前進。

---

## 作業 C：合併訊息（Claude）

### 現況與核對結果

V1～V3。風險最高處是串流游標與 prepend 接縫，且無測試護欄，因此先寫純函式與 Node 測試再接 DOM。

### 定案

- **什麼算一個 run**：畫面順序上連續、同日期鍵、皆為文字型別、皆命中**同一個**合併關鍵字的訊息。一則訊息命中多個合併關鍵字時取最長者。任何不命中的訊息、跨日、命中另一個關鍵字都中斷。
- run 長度 ≥ 2 才收成合併列；長度 1 維持一般列。
- 合併列不掛 `.message-row`，用獨立 class，自帶全部 message id、關鍵字、日期鍵。顯示：關鍵字、累計數、前三位不重複的顯示名稱（超過顯示「等 N 人」）、最後一則時間；任一成員命中高亮則整列高亮；為可聚焦的 button，Enter／Space 開 modal。
- 合併列之後發言者連續性歸零（下一則一般訊息顯示頭貼與名稱）。
- 輪詢接入：尾端是同關鍵字同日的合併列就累加；尾端是命中同關鍵字的一般列且新訊息也命中，就把該一般列升格為合併列。
- prepend 接縫：批次尾端與既有頭端同關鍵字同日（任一側是一般列或合併列）必須併成一列，日期分隔線去重照舊。
- 展開 modal：`modal-xl`、手機全螢幕、CSS grid 自動排欄、卡片依 Id 正序，卡片頭為頭貼、名稱、時間，內文沿用 `buildContentNode`。只由使用者點擊開關，不需「待補關」樣板。
- 搜尋跳轉目標在合併列內：閃爍該合併列，不自動開 modal；開 modal 時該卡片標記。
- 高亮重算與規則變更：合併列一併重算；規則變更走既有 `settings-changed` 重繪。
- 畫面內未讀計數照訊息數算，不變。

### 改動

1. **C1（Claude）純函式與測試**
   - `rules.js` 增加合併運算：輸入「尾端狀態（最後一個元素的種類、關鍵字、日期鍵、id 清單）與新批次」，輸出操作序列（新增一般列、新增合併列、累加到尾端合併列、升格尾端一般列、日期分隔線）；prepend 用同一函式對批次計算後再對接縫做一次。
   - Node 測試 ≥ 8 案：連續三則、單則不合併、被不命中訊息中斷後重新累計、跨日中斷、不同關鍵字各自成列、最長關鍵字優先、輪詢累加與升格、接縫合併。

2. **C2（Claude）DOM 與 modal**
   - `chat.js` 的 append／prepend 改為消費操作序列；合併列工廠；`Index.cshtml` 新增 modal；樣式。
   - 驗收：瀏覽器面板實測八個 Node 案例對應的畫面行為，另加：高亮成員讓合併列發光、搜尋跳轉閃爍合併列、字級調整合併列同步、手機版 modal 全螢幕。

---

## 升級與部署注意（收尾時抄進 DEPLOYMENT-GUIDE 的升級段）

- 兩份資料庫 migration：`AddHostHeartbeatProxyStatus`（加兩欄）、`AddViewerRules`（建兩表、搬移高亮規則、刪三舊表）。SQL Server 與 SQLite 各一套；升級前備份照既有慣例。
- 升級順序維持**先 Core 再 Edge**：`ProfileStaleness`／`ProfileRefreshTask`／`HeartbeatRequest` 的新欄位對舊版對端都是可省略，但新版 Edge 對舊版 Core 會退回兩階段合併跑、且主機狀態頁沒有 proxy 欄位。
- EdgeProxy 主機要**重跑一次** `Set-AppPool.ps1`（帶 application 路徑參數），並確認 `EdgeProxy:AllowedClientIps` 含所有會探測它的主機（Edge，或走 proxy 的 AllInOne）。
- 新設定鍵全部有預設值，不改設定即維持現行行為：`ProfileCache:MaxConcurrency`（3）、`BackfillIntervalMinutes`（15）、`BackfillMaxPerScan`（50）；三支 LINE HttpClient 逾時是程式常數。
- Node 只在開發機跑前端測試，執行環境不需要。
- 現行文件同步清單：README（檢視段、API 表、資料表段、`ProfileCache` 段）、DEPLOYMENT-MODES（EdgeProxy 心跳段、補刷段）、DEPLOYMENT-GUIDE（D4、E1c、升級段）、ENCRYPTION（規則表列）、CLAUDE.md（基線數、Node 測試指令、文件地圖加 `docs/BACKLOG.md`）。

## 明確不做（本輪定案）

- EdgeProxy 站內自打 `/healthz` 保活：行程被回收後自己也消失，且不知道自己的對外 URL。
- EdgeProxy 直接向 Core 回報心跳：違反「proxy 不持有任何金鑰」的設計。
- 隱藏規則的本機版本：後端不知道 localStorage，做不到「不提示」。
- 遮蔽關鍵字的本機版本：文字已到瀏覽器才遮，對隱私沒有意義。
- 合併關鍵字的全字比對：中文無法分詞；子字串的副作用（`+1` 併入 `+10`）在設定頁註記。
- 側欄「已隱藏 N 則」提示：需求是不提示。
- 本機規則跨分頁即時同步（`storage` 事件）：重新整理即可。
- 搜尋跳轉上色與高亮規則上色兩份平行實作的收斂（`chat.js:964` vs `:1052`）：與本輪無關，記入 BACKLOG。
- 前端 Node 測試整合進 `dotnet test`：會讓 .NET 測試套件依賴 Node，先以獨立指令執行。
- 處理 `join`／`memberJoined` 事件預熱名稱／頭貼：規模中到大，且作業 E 完成後第一則訊息後已是秒級。細節已寫在 `docs/BACKLOG.md` 第 1 項，下一輪做。
- `ContentDownloadService` 改注入 `TimeProvider`：與本輪症狀無關（貼圖鏈健康），記入 BACKLOG 待順手處理。

## 複檢（規劃完成後）

- 與既有設計衝突：README「訊息高亮」段落的 API 表與資料表段落會因作業 A 改寫，收尾時同步；`DEPLOYMENT-MODES.md` 的「EdgeProxy 不回報心跳」與 `DEPLOYMENT-GUIDE.md:429` 由 D1 改寫；`ENCRYPTION.md:68-70` 的表列改為 `ViewerRules` 並註明隱藏關鍵字同屬敏感字典（收尾）。
- 批次之間：A2 刪舊路由後 A5 才接前端，中間 chat.js 高亮會暫時失效，A2 與 A5 在同一分支連續完成再實測；B1 依賴 A1 的表與 A2 的快取失效；C1 依賴 A3 的 `rules.js` 骨架。D 完全獨立，先做。
- 四個坑：計數條件（run 何時算一個、≥2 才合併、分母為零的未讀計數走既有路徑）、破壞性判準（搬移 migration 有 Down 與測試；刪群組時只刪「已無 join 列」的非全站規則，全站規則不受影響）、單向閘門（續撈上限 5 次用盡即回目前結果，不會空轉）、移除類依賴（舊三組路由與三個 DTO 的呼叫點只有 `settings.js` 與 `chat.js` 9 處、測試 35 處，全在 A2／A4／A5 白名單內）。
- 補充發現：`edge-proxy-errors` client 註冊條件要移出 Edge 區塊（E5），已納入 D4。
- 作業 E 與 PROFILE-1 的設計：過期判定 `PictureUrl != PictureFetchedUrl` 的語意不變，只是拆成分開的旗標；名稱保護、成員數保護、永久不可得圖檔的 `PictureFetchedUrl` 記法全部沿用；PROFILE-1 的「同鍵主鍵競態重試」在並行下仍是後盾。與作業 D 無交集（心跳服務不碰 profile）；與作業 A／B／C 無交集。
- 作業 E 的相容性：`ProfileStaleness`／`ProfileRefreshTask` 新欄位都有預設值，舊版 Core 對新版 Edge（缺欄位）退回舊行為（兩階段合併跑）；新版 Core 對舊版 Edge 多出的欄位被忽略。升級順序仍是先 Core 再 Edge，與現行文件一致。
- 作業 E 的單向閘門：自動重試只在前三檔，每鍵最多一個待重試，重啟遺失由背景補刷涵蓋；in-flight 去重丟棄的任務由抑制窗口到期後的下一則訊息或補刷重新觸發，不會永久遺失。
- 作業 E 的計數條件：「連續失敗次數」以同鍵同階段計，成功歸零；404 不計入連續失敗。
- 第二次複檢（四角度）新增：作業 D 探測改為單例快取按需觸發，補上拉取拓撲（Edge 不跑心跳服務）的消費端；作業 B 補生效時間（快取 30 秒、本機失效）與誤設保護（確認對話框、解除入口只在設定頁）；作業 E 補在途去重以鍵為單位、並行度合法範圍、log 量、群組清單投影不得 Include 圖檔、側欄就地更新；新增「升級與部署注意」節。`MessagesPageDto` 與 `GroupDto` 為 positional record，改欄位會連帶所有建構它們的測試，白名單含 tests。
- 複檢完成，無其他新增事項。

## 併回前終檢

以獨立 Explore 把 PLAN 每個作業的「改動」與「定案」條目逐條對照實作（34 條可驗證契約
＋「明確不做」5 項）。結果：

- **30 條有做且與規劃一致**；「明確不做」5 項確認皆未被做。
- **1 條實質漏做，已修**：`loadNewer`（歷史檢視的「載入更新」）沒跟著改用回應的
  `latestId` 推游標，仍取畫面上最後一則的 id，而且旁邊留著「afterId 的回應不帶 latestId」
  這句已經過時的註解。後果是那條路徑在整批被關鍵字隱藏濾光時會 latch 住不前進——
  正是游標契約要防的情境。順手把搜尋跳轉路徑的 `oldestId` 也對齊成取自回應。
- **1 條條件放寬**：`edge-proxy-errors` client 與 `EdgeProxyStatusProbe` 是無條件註冊，
  不是規劃寫的「`OutboundProxyBaseUrl` 非空才註冊」。行為無害（探測服務進來就回
  `NotApplicable` 且不發請求），保留。
- **1 條 PLAN 自身前後不一**：B3 改動段寫「全部群組／目前群組」，定案段寫「全部群組」。
  實作選了定案版，已把改動段對齊。
- **1 條規格未寫的正確補強**（E5 前三檔取 `min(檔位, FailureRetryAfter)`）已於執行紀錄申報。

## 執行紀錄

| 作業-階段 | 執行者 | 結果 | 驗收 | 落差與處置 |
|---|---|---|---|---|
| D1 | Claude | 完成 | PowerShell 語法解析 723 token 通過、BOM 與 NUL 檢查過、寫作紀律掃描零命中 | 無 |
| D2 | agy | 完成 | 1366 → 1368 綠；突變 DbHeartbeatStore 寫入行 → 測試紅，斷言有效 | 無 |
| D3 | agy | 完成 | 1368 → 1373 綠；突變拉取路徑透傳 → 測試紅 | HeartbeatRequest.cs 尾端多一空行，Claude 自行修掉 |
| D4 | agy | 完成 | 1373 → 1388 綠；突變快取時間與心跳接線 → 各自測試紅 | 節流抽出時刪掉了「為什麼需要節流」的既有註解，Claude 補回並補上 EdgeProxy 情境 |
| D5 | agy | 完成 | 1388 → 1391 綠；突變 DTO 投影 → 兩條測試紅；五檔案皆 VALID-UTF8 無 BOM 變動 | 無 |
| E1 | agy | 完成 | 1391 → 1392 綠；突變移除 profile 逾時 → 測試紅 | 無 |
| E2 | agy | 完成 | 1392 → 1396 綠；突變移除群組圖檔下載 → 「下載失敗仍寫名稱並進冷卻」測試紅；舊簽章全 repo 零殘留 | 無 |
| E3 | agy | 完成 | 1396 → 1410 綠；突變破壞等價性 → 5 條紅（含既有測試）；突變移除空網址守衛 → 3 條紅 | 無（等價性另以布林代數驗證：舊 `u \|\| (p && d)` 與新 `u \|\| (p && (u \|\| d))` 相同） |
| E4 | agy | 完成（2 輪） | 1410 → 1418 綠；突變移除圖檔失敗冷卻 → 2 條紅；突變讓名稱與圖檔共用抑制鍵 → 3 條紅 | 第 1 輪違反規格去跑基準測試後在等待中收工、零 diff，重派時明寫禁令；改了 2 條既有測試但未依規格先申報（經逐行檢查與突變確認未放寬斷言）；成員入列條件補了規格漏寫的「API 回傳網址與已抓取網址不同」，屬正確補強 |
| E5 | agy | 完成 | 1418 → 1428 綠；突變關閉漸進退避 → 5 條紅；突變關閉在途去重 → 測試掛住（去重失效的真實症狀） | 前三檔另取 min(檔位, FailureRetryAfter)，規格未寫但正確，保留 |
| E6 | agy | 完成 | 1428 → 1437 綠（含 Claude 補的 1 條）；突變還原成員數回退 → 新測試紅 | **Claude 修一處委派未發現的缺陷**：單筆端點的成員數沒有比照清單做回退，前端就地更新側欄會讓數字在輪詢間跳動。規格雖有「兩支端點欄位一致」的驗收，但測試取樣剛好有設成員數而走不到回退路徑 |
| E7 | Claude | 完成 | 節奏以 Node 驗算（3/6/9/12/15 秒後轉 30 秒，首次提前 27 秒）；單筆端點 200/404/欄位與 UI 以瀏覽器實測；1437 綠 | 自行補 `hasHeaderChanged` 的 `profileResolved` 比較（頭貼轉為「試過拿不到」時前三欄不動，旗標會過時）。**輪詢的實際計時行為未能實測**：預覽面板分頁被判定為隱藏，輪詢本來就會跳過，需真實瀏覽器確認 |
| A1 | agy | 完成 | 1437 → 1444 綠；突變拿掉人員規則的 Id 位移量製造撞號 → 4 條紅（含範圍對應與降級還原） | 無 |
| A2 | agy | 完成 | 1444 → 1458 綠；突變拿掉冪等的範圍集合比對 → 一開始 26 條全綠（測試沒守住） | **Claude 補兩條測試**：既有的「不同範圍可並存」用全部群組＋單一群組，走冪等判斷的不同分支，驗不到範圍比對本身。新增「兩條都指定群組」與「群組數相同內容不同」後突變才紅 |
| A3 | Claude | 完成 | Node 測試 15 綠（本專案首次有前端測試）；.NET 1458 綠不變 | 我自己的測試預期值算錯（把 6 字元的 URGENT 當成比 4 字元的「緊急狀況」短），實作是對的，已修正並註明排序依字元數 |
| A4 | agy | 完成 | 零重複（5 個舊函式消失）、7 頁籤、UTF-8 無 NUL、canStoreLocally 8 處正確、modal 樣板正確；Node 15 綠、.NET 1458 綠不變 | 無 |
| A5 | Claude | 完成 | **瀏覽器完整實測**：規則合併、種類隔離、7 頁籤、隱藏頁籤警語與解除入口、複製到本機、確認對話框（含關閉不卡住）、右鍵加入與取消（全站與本機兩路徑）；1458 綠 | 無 |
| B1 | agy | 完成 | 1458 → 1476 綠；突變讓游標改取自過濾後集合 → 2 條紅（含專驗游標的那條） | 無 |
| B2 | agy | 完成 | 1476 → 1488 綠；突變讓未讀數永遠走快速路徑（忽略隱藏） → 3 條紅 | 無 |
| B3 | Claude | 完成 | **瀏覽器實測「不提示」完整成立**：隱藏一人後視窗 23 則全消失、側欄未讀 0、預覽留空但群組仍列出、搜尋文字與姓名皆 0 筆、確認對話框關閉不卡住。游標契約以「隱藏最舊那則的文字」精確驗證——第一則可見變 id 8，回應 oldestId 仍是 7 | 釐清：使用者隱藏下推 SQL，未過濾集合本身就不含那些訊息；游標契約真正保護的是關鍵字隱藏那條記憶體過濾路徑 |
| C1 | Claude | 完成 | Node 15 → 27 綠 | **突變測試逼出一條缺失測試**：「至少兩則才收成一列」改壞後 26 條全綠，因為原測試走尾端結算路徑、中途結算那條分支沒人守。補「單則命中後被中斷」才抓到 |
| C2 | Claude | 完成 | **瀏覽器實測**：連續三則收成一列、第四則不含關鍵字正確中斷、展開視窗三張卡片 grid 並排、合併列裡一則命中高亮則整列發光、搜尋跳轉焦點卡片正確標記；1488 綠、Node 27 綠 | 無 |

## 體檢輪修正

體檢方 Fable 5.1 對 `dev..feature/viewer-2` 全部 29 個 commit 的 diff 做三路平行稽核（全量測試重跑、
程式碼、現行文件），逐項結果如下。體檢只修體檢抓到的問題，不擴功能。

### 程式碼

| # | 哪裡 | 症狀 | 修法 | 迴歸測試 |
|---|---|---|---|---|
| 1 | `GroupDeletionService.DeleteAsync` | 刪群組後的第二段清理「非全部群組且範圍為空的規則」沒有限縮在範圍原本含該群組的規則——任何一條範圍留白的規則（例如 API 允許建出的 `ApplyToAllGroups=false` 且 `GroupIds=[]`）會被連帶刪掉 | 先收集 `affectedRuleIds`，第二段只刪這些 id 裡範圍被清空的規則；`SettingsController` POST／PUT 加 `HasUsableScope`，「非全部群組」卻沒有任何非空白 GroupId 直接 400，從入口杜絕死規則 | `GroupDeletionTests.DeleteGroup_RuleScopedOnlyToAnotherGroup_IsUntouched`；`ViewerRulesApiTests.CreateRule_NotAllGroupsButNoGroupIds_Returns400`（null／空／空白三組）、`UpdateRule_ToNotAllGroupsWithoutGroupIds_Returns400` |
| 2 | `DbProfileStore.ApplyGroupUpsertAsync`／`ApplyMemberUpsertAsync` | 兩階段刷新後，圖檔階段的 upsert 只帶圖不帶名稱；名稱階段之後使用者刪了群組，圖檔階段會把 `Groups`／`GroupMembers` 列建回來，變成沒有名字的殭屍列 | 列不存在且名稱為空時直接 return，不建列；下一則訊息落地會重新走完整名稱階段 | `DbProfileStoreTests.UpsertGroupAsync_PictureOnlyForMissingGroup_DoesNotCreateRow`、`UpsertMemberAsync_PictureOnlyForMissingMember_DoesNotCreateRow`，反例 `UpsertGroupAsync_NameOnlyForMissingGroup_CreatesRow` |
| 3 | `EdgeProxyStatusProbe` | `HttpResponseMessage` 沒有 dispose | `using var response` | 既有 `EdgeProxyStatusProbeTests` 覆蓋路徑，無需新測試 |
| 4 | `MessagesController`（8 處）、`GroupsController`（2 處） | 同一段「排除隱藏使用者」的 `Where` 子句複製了 10 份 | 收斂成 `GroupMessageQueryExtensions.ExcludeHiddenUsers`，空集合原樣回傳 | 既有 B1／B2 測試（游標契約、未讀數、預覽、搜尋）全數覆蓋 |
| 5 | `ProfileRefreshService.CleanupExpiredEntries` | 第二個迴圈把「沒有對應抑制」的 `_consecutiveFailures` 清掉；`RecordFailure` 是「先加計數、再寫抑制」兩步，多 worker 下另一條 worker 的清理落在兩步之間會把剛加的計數移除，退避檔位被打回 10 秒——而清理只在大量限流時才跑，正是最不該退回 10 秒的時候 | 刪掉該迴圈，計數只在成功時歸零；上限是曾失敗過的群組＋成員數，與抑制表同量級。原因寫成註解 | 競態無法穩定重現，以推理為準；既有 `ProfileRefreshServiceTests` 退避檔位測試仍綠 |
| 6 | `GroupsController` 側欄預覽回退 | 最新一則被隱藏時預覽改用前一則可見訊息，但 `LastMessageAt` 與排序仍看被隱藏那則 | **維持定案，不改**：PLAN「定案」明寫隱藏不影響群組排序與時間，避免側欄因隱藏規則跳動 | — |
| 7 | 兩個 `AddViewerRules` migration 的 `Down` | 人員規則多群組降級為單群組時取 `MIN(GroupId)`，其餘丟失，沒有說明 | 只補註解說明這是有損還原、僅供回退舊版程式碼用 | — |

突變確認：暫時還原 #1／#2 的修法，六條新測試全紅、反例綠，修回後全綠。

### 文件

- README：部署角色數 4→5；`Retention:CleanupTimeOfDay` 一列去除歷程敘事；本機規則補 `chat-local-rules`／
  `chat-rule-default-store` 兩個 localStorage 鍵；搜尋補「隱藏在配額前就濾掉」；`HostHeartbeats` 補
  `Channel`／`ProxyReachable`／`ProxyProcessStartedAt` 與手動移除入口；主機狀態頁籤補通道方向與 EdgeProxy
  可達性；成員解析上限 400→200（與程式一致）；API 表補 host-heartbeats GET／DELETE、message-flow、
  database-status、群組與成員頭貼六列；測試節補 Node 指令。
- `docs/BACKLOG.md`：`GroupsController.cs:152-156` 行號引用改為方法名，避免下次改檔就失準。
- `deploy/README.md`：`Set-AppPool.ps1` 補 EdgeProxy 部署成子 application 時要帶 `-ApplicationPath`。
- `DEPLOYMENT-GUIDE`：三處「原本／改用後／不用像過去那樣」敘事改為現在式；E1c 的探測說明縮成一行連結指到
  DEPLOYMENT-MODES「已知限制」，不重複解釋。
- `DEPLOYMENT-MODES`：兩處「取代逐筆／從逐筆改成整批」改為「不是逐筆／以整批為單位」。
- `ENCRYPTION`：「因此改成：只在」→「因此只在」。
- `CLAUDE.md`：測試基線 1458→1488+ 並加 Node 27。
- 定案不做：README 幾條超過 600 字的長 bullet 不拆段——拆段是排版偏好、不是錯誤，且會讓 diff 淹沒本輪實質改動。

### 測試

`dotnet test` **1496 綠**（體檢前 1488，淨增 8：#1 五條、#2 三條）；Node **27 綠**。

## 終檢輪

併回 dev（merge commit `4aab4c0`）後對體檢修正 commit `d8e383c` 再掃一次：

- 規劃比對：作業 D／E／A／B／C 21 段的「改動」逐條在 diff 中有對應；「明確不做」清單無混入；
  體檢新增的 `GroupMessageQueryExtensions` 與 `HasUsableScope` 屬計畫外，均為修正體檢缺陷、已記在體檢輪。
- 體檢 commit 本身：`HasUsableScope` 在 POST 位於人員規則冪等查找之後、建列之前，空範圍請求不會誤命中既有規則；
  `ExcludeHiddenUsers` 10 處替換前後語意等價（`UserId == null` 的系統訊息仍保留）；`affectedRuleIds` 為空時跳過第二段刪除，
  與原本無規則時的行為一致。
- 文件：現行文件敘事字眼掃描，剩餘命中皆為現在式指令語（「改成 `true`」「互補而非取代」），非歷程敘事。
- 全量測試：`dotnet test` 1496 綠、Node 27 綠。

終檢無新發現。

## 體檢交接

- **實作模型**：Claude Opus 5（全部 29 個實作 commit 的 Co-Authored-By 可查）。
- **體檢模型**：Claude Fable 5.1（使用者以 `/model` 切換後下收尾指令）。
- **實作方最沒把握的地方**（體檢方優先看，但不可只看這幾處）：
  1. `chat.js` 的合併列接續（`appendTail`／`trailingPendingCount`／`removeTrailingPendingGroup`）——尾端那組先畫再撤掉重畫，撤掉時用 `lastElementChild.remove()` 數 N 個節點，跨日或跨批次的邊界最容易錯。
  2. `ProfileRefreshService` 多 worker 後的共用狀態（抑制表、in-flight、失敗計數、待重試）與 fire-and-forget 重試 Task。
  3. 最後一個手改 commit `aed67a2`（`loadNewer` 游標）沒有任何獨立驗收看過。
  4. 前端輪詢節奏（E7）只以 Node 驗算，實際計時在預覽面板驗不到。

- **全量測試**：`dotnet test` **1488 綠**（基線 1366，淨增 122），零失敗零略過。
- **前端測試**：`node --test MessageService.Web.Tests/ClientScripts/rules.test.js` **27 綠**
  （本輪新建，專案首次有前端測試）。
- **分支**：`feature/viewer-2`，21 段全部完成並各自 commit，工作樹乾淨。
- **每段驗收**：除靜態檢查與全量測試外，每段都做過突變測試（故意改壞關鍵行，確認對應
  測試會紅）。共有兩次突變存活，各補一條測試後才抓得到，已記在執行紀錄。
- **委派落差**：agy 共 14 段，一次零 diff 需重派（E4），一次未依規格先申報就改既有測試
  （E4，經逐行檢查與突變確認未放寬），一次交出的實作有缺陷由 Claude 修補（E6 成員數回退）。
  其餘均一次通過且檔案清單未越界。
- **尚未驗證**：前端輪詢的實際計時行為（E7）——預覽面板分頁被判定為隱藏，輪詢本來就會
  跳過，需真實瀏覽器確認。其餘功能均已在瀏覽器實測。
- **收尾未做**：現行文件同步（README／DEPLOYMENT-GUIDE／DEPLOYMENT-MODES／ENCRYPTION／
  CLAUDE.md 文件地圖加 `docs/BACKLOG.md`）、PLAN 歸檔、併回 dev。見「升級與部署注意」節。
