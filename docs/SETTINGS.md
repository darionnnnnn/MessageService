# 進階設定參考

> 本檔列出**有合理預設值、一般不用填**的設定。一定要填的，以及加了某一層才要填的，見
> [README.md](../README.md#設定) 的設定表。每個設定只列在其中一份。

設定寫在各主機的站台設定檔（`appsettings.Production.<模式>.json`）。`A:B` 代表 JSON 裡 `A` 區段底下的 `B`。

- 本檔的設定**要回收應用程式集區才生效**，IIS 不會因為改了設定檔就自動重啟。例外是來源白名單、`WebhookSource:*` 與
  `Line:OutboundVia`，存檔就生效。其他設定見 [DEPLOYMENT-GUIDE.md](DEPLOYMENT-GUIDE.md#j1-動手前) 的對照表。
- 角色欄是這個設定有作用的主機。**「對外主機」**指對外呼叫 LINE 的那台：預設是 AllInOne 與 Edge，或是把
  `Line:OutboundHere` 設成 `true` 的那台。
- 怎麼把設定加進檔案，見 [DEPLOYMENT-GUIDE.md](DEPLOYMENT-GUIDE.md#加上樣板沒有的設定)。

## 資料庫

| 設定鍵 | 預設 | 角色 | 說明 |
|---|---|---|---|
| `ConnectionStrings:Sqlite` | `Data Source=Db/messages.db` | AllInOne、Core | 訊息資料庫的位置。相對路徑以站台目錄為準，資料夾會自動建立。重佈方式會清空站台目錄時，改成站台目錄以外的絕對路徑，見 [DEPLOYMENT-GUIDE.md](DEPLOYMENT-GUIDE.md#d3-資料夾權限) |
| `ConnectionStrings:Outbox` | `Data Source=Db/outbox.db` | AllInOne、Edge | 本機佇列的位置，說明同上。`Core` 只在這個檔案存在時把殘留的訊息送完 |
| `Database:SqliteBusyTimeoutMs` | `30000` | 用到 SQLite 的主機 | 寫入鎖被別的行程占用時最多等幾毫秒。SQLite 同一時間只容許一個寫入者 |

## 收 webhook 與對外呼叫 LINE

| 設定鍵 | 預設 | 角色 | 說明 |
|---|---|---|---|
| `Line:OutboundHere` | 依角色 | EdgeProxy 以外 | 這台要不要對外呼叫 LINE（下載媒體、查名稱與頭貼）。`AllInOne`、`Edge` 為 `true`，其他為 `false`。Edge 與 Core 只能有一台是 `true`，否則會重複下載 |
| `Line:OutboundVia` | 依網址 | 對外主機 | `Direct` 直連 LINE；`EdgeProxy` 走 `Line:OutboundProxyBaseUrl` 指定的代理（nginx 或 `EdgeProxy`）。沒寫時，有填代理網址就走代理。寫了 `Direct` 又填網址時，網址不生效。不用時整行刪掉，留空字串會啟動失敗 |
| `WebhookSource:Mode` | `Any` | AllInOne、Edge | `Any` 不限制來源，只靠簽章把關；`AllowlistOnly` 只接受 `WebhookSource:AllowedIps` 的來源。只適合前面有 nginx 或 `EdgeProxy` 的架構，LINE 沒有公布固定的來源 IP。Edge 可以在設定頁改 |
| `WebhookSource:AllowedIps` | 空 | AllInOne、Edge | `AllowlistOnly` 時允許的來源，填前一層主機的 IP。空清單等於全部拒絕 |
| `EdgeProxy:TimeoutSeconds` | `10` | EdgeProxy | 轉發給收訊主機的逾時秒數。逾時回 502，由 LINE 重送 |
| `EdgeAdmin:AllowedClientIps` | 空 | Edge | 可以開設定頁 `/edge-admin` 的來源，空清單等於全部拒絕。只能寫在設定檔，不能在設定頁改，見 [DEPLOYMENT-GUIDE.md](DEPLOYMENT-GUIDE.md#e1e-edge-設定頁免重啟改設定連線測試錯誤排查) |
| `EdgeAdmin:AllowPlaintextSettings` | `false` | Edge | 只給沒有 Windows 加密功能的測試環境用：設定頁存的金鑰會以明文落地。正式環境不要開 |

## 主機之間的傳輸

通道方向的機制見 [DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md#通道方向edgecore-只需要開通單向防火牆)。

| 設定鍵 | 預設 | 角色 | 說明 |
|---|---|---|---|
| `Ingest:Channel` | `Auto` | Edge | `Auto` 推送優先，不通就由 Core 輪詢接手，恢復後自動切回；`Pull` 完全不主動連 Core；`Push` 只推送，不開放給 Core 輪詢 |
| `Ingest:ChannelProbeIntervalMinutes` | `60` | Edge | `Auto` 下推送暫停後，隔多久放行一次當保底探測。心跳每分鐘照送，成功就恢復推送 |
| `Ingest:MaxContentBytes` | `314572800`（300 MB） | AllInOne、Core、Edge | Edge 推送過來的單一媒體檔上限，填在接收端（AllInOne、Core）。Edge 上只用來決定暫存區至少要多大。調高時接收端要一起改 `web.config` 的 `maxAllowedContentLength`，見 [DEPLOYMENT-GUIDE.md](DEPLOYMENT-GUIDE.md#e2-iis-上傳大小限制容易漏掉的一步) |
| `Ingest:PullActivationSeconds` | `180` | AllInOne、Core、Edge | 接收端：多久沒收到 Edge 的推送心跳就開始輪詢。Edge：推送連續失敗多久就暫停推送。兩邊要填一樣 |
| `Ingest:PullIntervalSeconds` | `1` | AllInOne、Core | 輪詢間隔秒數 |
| `Ingest:PullFailureMaxBackoffSeconds` | `60` | AllInOne、Core | 輪詢連續失敗時，間隔最多拉長到幾秒 |
| `Ingest:PullStagingMaxBytes` | `629145600`（600 MB） | Edge | 輪詢時媒體暫存區的上限，小於 `Ingest:MaxContentBytes` 時以後者為準。滿了會先拒收，留給下一輪 |
| `Outbox:PollIntervalSeconds` | `5` | AllInOne、Edge（`Pull` 除外） | 佇列多久檢查一次。有新訊息時會立刻處理，不必等 |
| `Outbox:BatchSize` | `50` | AllInOne、Edge | 每批最多送幾則 |
| `Outbox:BaseRetryDelaySeconds` | `5` | AllInOne、Edge（`Pull` 除外） | 送失敗後第一次重試的等待秒數，之後每次加倍 |
| `Outbox:MaxRetryDelaySeconds` | `300` | AllInOne、Edge（`Pull` 除外） | 重試等待的上限。暫時性失敗會一直重試；內容本身不合格的才會停止並標記為死信 |

`Core` 的本機佇列檔還在時（從別的角色切換過來），`Outbox:*` 在 Core 上也有作用，直到殘留的訊息送完。

## 檢視端與來源位址

| 設定鍵 | 預設 | 角色 | 說明 |
|---|---|---|---|
| `Viewer:Enabled` | 依角色 | AllInOne、Core、Viewer | 設 `false` 時這台完全不提供檢視端（404）。Edge 不可設 `true`，會啟動失敗。白名單留空也擋得住所有人（403），所以檢視端交給別台時不一定要設 |
| `UseForwardedHeaders` | 依清單 | 全部 | 是否採信代理送來的來源位址。沒寫時，`ForwardedHeaders:KnownProxies` 或 `KnownNetworks` 有值就啟用。明寫 `false` 時清單不生效；明寫 `true` 但清單是空的，只信任本機的代理 |
| `ForwardedHeaders:KnownNetworks` | 空 | 全部 | 以網段（例如 `10.0.0.0/24`）指定信任的代理。只有一台代理時用 `ForwardedHeaders:KnownProxies` 填單一 IP 就好 |
| `Http:UseHttpsRedirection` | `false` | 全部 | 把 HTTP 轉到 HTTPS。收 webhook 的主機不要開：LINE 不跟隨轉址，會直接判定失敗 |

## 媒體下載

下載方式填在對外主機；認領、失敗重試與掃描上限填在有資料庫的主機，拆機時是 Core。

| 設定鍵 | 預設 | 角色 | 說明 |
|---|---|---|---|
| `ContentDownload:MaxConcurrency` | `3` | 對外主機 | 同時下載幾個檔案。等轉檔的影片不會卡住後面的圖片 |
| `ContentDownload:MaxRetries` | `3` | 對外主機 | 單次處理最多嘗試幾次，含第一次。`1` 代表不重試；不可填 `0`，會直接標成失敗 |
| `ContentDownload:RetryDelayMilliseconds` | `2000` | 對外主機 | 重試間隔的基數，逐次遞增 |
| `ContentDownload:TranscodingPollSeconds` | `5` | 對外主機 | 影片與語音要先等 LINE 轉檔，每隔幾秒問一次 |
| `ContentDownload:TranscodingMaxPolls` | `24` | 對外主機 | 轉檔最多問幾次。預設合計 2 分鐘 |
| `ContentDownload:RequeueIntervalMinutes` | `15` | 對外主機；Core（由它輪詢時） | 多久重新掃描一次待下載與可重試的內容。對外主機填 `0` 代表只在啟動時掃一次；Core 輪詢時最短 1 分鐘，填 `0` 等於 `1` |
| `ContentDownload:FailedRetryWindowDays` | `7` | AllInOne、Core | 失敗的內容在訊息到達後幾天內還會再試 |
| `ContentDownload:MaxFailedRetries` | `10` | AllInOne、Core | 累計失敗幾次就不再試。連續失敗約 2～3 小時會用完 |
| `ContentDownload:ClaimLeaseMinutes` | `15` | AllInOne、Core | 一台主機認領下載後，超過這個時間沒完成就讓別台接手 |
| `ContentDownload:MaxPendingIdsPerScan` | `5000` | AllInOne、Core | 每次掃描最多處理幾筆，其餘留給下一次 |

## 名稱與頭貼

| 設定鍵 | 預設 | 角色 | 說明 |
|---|---|---|---|
| `ProfileCache:RefreshAfter` | `7.00:00:00` | 對外主機；Core（由它輪詢時） | 名稱與頭貼幾天後重新向 LINE 查詢 |
| `ProfileCache:FailureRetryAfter` | `00:10:00` | 對外主機 | 連續查詢失敗時的最長等待時間。前三次依序是 10 秒、30 秒、2 分鐘；LINE 回 404 時直接用這個值 |
| `ProfileCache:BackfillIntervalMinutes` | `15` | 對外主機 | 多久掃描一次過期或缺圖的群組與成員。`0` 代表只在啟動時掃一次 |
| `ProfileCache:BackfillMaxPerScan` | `50` | 對外主機 | 每次掃描最多補幾筆。`0` 代表停用 |
| `ProfileCache:MaxConcurrency` | `3` | 對外主機 | 同時查詢幾筆，範圍 1～10。LINE 有流量限制，不宜調高 |

## 加密、清除與監控

| 設定鍵 | 預設 | 角色 | 說明 |
|---|---|---|---|
| `Encryption:SearchWindowDays` | `14` | AllInOne、Core、Viewer | 啟用加密後，訊息內容只能搜尋最近幾天，上限 90，見 [ENCRYPTION.md](ENCRYPTION.md) |
| `Retention:CleanupTimeOfDay` | `03:00:00` | AllInOne、Core | 每天幾點清除過期訊息（主機本地時間）。保留天數在檢視端的設定頁改，不在設定檔 |
| `Heartbeat:Enabled` | `true` | EdgeProxy 以外 | 是否回報主機狀態。只有自動測試會關 |
| `Heartbeat:IntervalSeconds` | `60` | EdgeProxy 以外 | 回報間隔。所有主機要設成一樣，狀態燈以檢視端那台的值判斷是否逾時。Edge 用 `Pull` 時由 Core 的輪詢代替回報 |
| `Heartbeat:OutboxBacklogAlertMinutes` | `30` | AllInOne、Edge（`Pull` 除外） | 每小時檢查一次，佇列裡最舊的訊息停留超過這個分鐘數就記一則 Error |
| `Monitoring:MessageSilenceWarnHours` | `0` | AllInOne、Core、Viewer | 多少小時沒收到任何訊息就在「主機狀態」標示警示。`0` 代表只顯示最後收到的時間，不警示 |
