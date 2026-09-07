# MessageService

> 本檔只講現行版本的事實；歷次規劃、審查回饋、設計決策理由等修改歷程放在
> [docs/history/](docs/history/)，非必要不需要讀，避免浪費 token。

LINE 群組訊息收錄與檢視系統，單一 ASP.NET Core 專案，依部署模式決定角色：

- **收錄**：LINE bot webhook，收訊息、下載媒體、每日清除逾期資料。
- **檢視**：唯讀網頁，把收錄到的對話用類似 LINE 聊天視窗的介面呈現，並提供關鍵字/名稱遮蔽設定。

兩者可以是同一台主機（單機部署，一次收齊），也可以拆成兩三台各自負責一部分——同一份程式碼、
同一份發佈成品，角色只是設定差異，見 [docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md)。

```
MessageService.sln
├── MessageService.Data/       # 共用：實體、DbContext、EF Core migrations（Sqlite／SqlServer 各一套）
├── MessageService.Web/        # 唯一的可發佈專案：webhook + 背景服務 + MVC + API + 前端
└── MessageService.Web.Tests/  # 唯一的測試專案
```

**其他文件**：[docs/DEPLOYMENT-GUIDE.md](docs/DEPLOYMENT-GUIDE.md)（從零上線的部署操作手冊：IIS、SQL Server／SQLite、LINE 設定，第一次接觸本專案的人從這份開始）、
[docs/LINE-BOT-SETUP.md](docs/LINE-BOT-SETUP.md)（建立 Bot 與串接的逐步操作、疑難排解）、
[docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md)（五種部署角色：架構與能力矩陣）、
[docs/ENCRYPTION.md](docs/ENCRYPTION.md)（應用層欄位加密：範圍、金鑰設定、搜尋限制）。
檢視端歷次改版的設計決策理由與放棄的替代方案是修改歷程，見
[docs/history/WEB-UI-DESIGN-NOTES.md](docs/history/WEB-UI-DESIGN-NOTES.md)。

---

## 收錄

bot 加入群組後，透過 LINE webhook 接收群組內的訊息並寫入資料庫。職責只有三件事：**收 webhook → 落地資料庫 → 每日清除逾期資料**。

支援五種部署角色（`AllInOne`／`Edge`／`Core`／`Viewer`／`EdgeProxy`，由站台設定檔的檔名後綴或
`Deployment:Mode` 決定），因應收
webhook 的主機未必碰得到資料庫的情況；預設 `AllInOne` 就是下面這張圖。前四種角色**功能完全對等**
（訊息收送、媒體下載、頭貼快取皆已用真實雙行程端到端驗證過，差別只在資料流經過幾台機器），
媒體下載與頭貼快取獨立於模式、只看 `Line:OutboundHere` 這台主機要不要對外連 LINE，
詳見 [docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md)。

### 架構（`AllInOne` 模式）

```
LINE Platform ──POST──▶ LineWebhookController
                            │ 1. 驗證 X-Line-Signature（HMAC-SHA256）
                            ▼
                     WebhookEventHandler
                            │ 過濾群組訊息、依型別分流、組成 IngestEnvelope
                            ▼
                  outbox.db（本機 SQLite，立即回 200，跟主資料庫完全獨立）
                            ▼
              OutboxForwarderService（背景排空，失敗按退避重試）
                            ▼
                DirectIngestSink（防重送：WebhookEventId 唯一索引）
                            ▼
                ┌── GroupMessages / MessageContents(Pending) ──┐
                │                                              │
                ▼ 入列                                          │ 入列
     ContentDownloadQueue（Channel）              ProfileRefreshQueue（Channel）
                ▼                                              ▼
     ContentDownloadService（背景下載原檔）          ProfileRefreshService
       影片/語音先等 LINE 轉檔，失敗重試，              （背景快取群組名稱與成員顯示名稱，
        完成後寫回 MessageContents）                    7 天 TTL，呼叫 LINE profile API）

RetentionCleanupService（每日固定時間讀取檢視端設定頁存的保留天數，分批刪除逾期訊息，內容檔案靠 CASCADE 一併刪除）
StickerContentBackfillService（啟動時替既有貼圖訊息補出 Pending 內容列，只在 AllInOne／Core 跑）
```

### 訊息型別處理

| 型別 | Text 欄位 | 內容下載 |
|---|---|---|
| 文字 | 訊息內文 | — |
| 貼圖 | `(貼圖)`（fallback 顯示用） | 原檔，跟圖片走同一條管線存進 `MessageContents`（`StickerId` 保留供下載時組網址，檢視端不直連 CDN） |
| 圖片 | null | 原圖（非縮圖），背景下載 |
| 影片 | null | 原檔，先輪詢 LINE transcoding 完成才下載 |
| 語音 | null | 原檔，同影片先等 transcoding 完成才下載 |
| 檔案 | null（檔名存於內容表） | 原檔，背景下載 |
| 其他（位置等） | 略過不存 | — |

### 設定

| 設定鍵 | 說明 |
|---|---|
| `Deployment:Mode` | `AllInOne`（預設）／`Edge`／`Core`／`Viewer`／`EdgeProxy`（舊名 `Full`／`Line`／`Db` 相容）。站台目錄下有一份 `appsettings.<環境>.<模式>.json` 時模式改由檔名後綴決定（兩份或與本鍵不一致都擋啟動），見 [docs/DEPLOYMENT-GUIDE.md](docs/DEPLOYMENT-GUIDE.md) Part C |
| `Database:Provider` | `Sqlite`／`SqlServer`，選填。未設定時依 `ConnectionStrings:SqlServer` 有沒有值推導，顯式設定永遠優先，見 [docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md) |
| `Database:SqliteFallback` | `bool`，預設 `true`，僅 `Deployment:Mode=AllInOne` 有效。有效 provider 為 SqlServer 時，啟動時探測連線／schema 失敗就改用本機 SQLite 撐起服務；設 `false` 改成寧可啟動失敗 |
| `ConnectionStrings:SqlServer` / `Sqlite` | 連線字串，`Sqlite` 預設 `Data Source=Db/messages.db`（相對路徑以 ContentRootPath 為基準，第一次啟動自動建立目錄） |
| `ConnectionStrings:Outbox` | 本機 outbox 的 SQLite 檔，預設 `Data Source=Db/outbox.db` |
| `Database:AutoMigrate` | 啟動時是否自動跑 `Database.Migrate()`，預設 `true` |
| `Line:ChannelSecret` | 簽章驗證用。**勿進版控**，開發用 user-secrets、正式用站台目錄下不進版控的站台設定檔 |
| `Line:ChannelAccessToken` | 內容下載與 profile API 用，同上 |
| `Line:OutboundHere` | `bool?`，這台要不要對外呼叫 LINE API（未設定時依模式推導），見 [docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md) |
| `Viewer:Enabled` | `bool?`，這台要不要開檢視端（未設定時依模式推導），三台拓撲用 |
| `Viewer:AllowedClientIps` | 檢視端頁面／API 的 IP 白名單，空白名單視為全拒 |
| `Ingest:BaseUrl` / `Ingest:ApiKey` | `Edge`／`Core` 拆機用，`AllInOne` 模式不需要 |
| `Line:OutboundVia` | Edge 端對 LINE 的 outbound 走哪裡：`Direct`（預設，Edge 自己連 internet）／`EdgeProxy`（改經 EdgeProxy 出去，Edge 可以完全沒有對外網路）。設 `EdgeProxy` 時要一併設 `Line:OutboundProxyBaseUrl` |
| `Line:OutboundProxyBaseUrl` | `OutboundVia=EdgeProxy` 時必填：EdgeProxy 主機的位址，結尾斜線可省略。設定頁的錯誤排查分頁也用它去拉 proxy 那台的錯誤 |
| `EdgeProxy:AllowedClientIps` | EdgeProxy 上 `/line/*`（LINE outbound 轉發）與 `/proxy-admin/errors`（唯讀錯誤查詢，供 Edge 設定頁拉取；EdgeProxy 不持金鑰，只靠這份白名單保護）的來源白名單，填 Edge 的 IP。**空＝全擋**。webhook 轉發那條路由不吃這份白名單（LINE 來源 IP 不固定） |
| `EdgeAdmin:AllowedClientIps` | Edge 設定頁 `/edge-admin`（設定／連線測試／錯誤排查三個分頁與連線測試端點）的來源白名單。**空＝全擋**，且**只讀 appsettings**——放進設定頁能改的地方等於設錯就自鎖 |
| `WebhookSource:Mode` / `AllowedIps` | Edge 端 webhook 的來源限制：`Any`（預設，不限制）／`AllowlistOnly`（只接受清單內來源，用於「前面有 EdgeProxy」的拓撲）。可在設定頁改、即時生效 |
| `EdgeProxy:TargetBaseUrl` | `Deployment:Mode=EdgeProxy` 必填：Edge 主機的位址（例 `http://192.0.2.10/MSLine`），結尾斜線可省略。見 [docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md) 的「EdgeProxy」 |
| `EdgeProxy:TimeoutSeconds` | 轉發到 Edge 的逾時秒數（預設 10）。逾時回 502，由 LINE redelivery 重送 |
| `Ingest:Channel` | Edge 端的通道方向：`Auto`（預設，推送優先、不通則由 Core 輪詢接手並定期探測）／`Push`／`Pull`，見 [docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md) 的「通道方向」 |
| `Ingest:EdgeBaseUrl` | Core 端指向 Edge 的位址。**空（預設）＝永不輪詢**，行為與沒有這個功能時相同 |
| `Ingest:PullIntervalSeconds` / `PullActivationSeconds` | 輪詢間隔與啟動門檻，預設 1／180 秒。門檻只看**推送**心跳，輪詢拉回的不算 |
| `Ingest:PullFailureMaxBackoffSeconds` | 輪詢連續失敗時的退避上限（預設 60 秒），避免不通時每秒重試刷爆 log |
| `Ingest:PullStagingMaxBytes` | 拉取方向下 Edge 端媒體暫存區的上限（預設 600MB），不得小於 `Ingest:MaxContentBytes`；滿了會拒收派工形成背壓，工作留在 Core 端下一輪重派 |
| `Ingest:ChannelProbeIntervalMinutes` | `Auto` 下推送暫停後、outbox 轉送多久放行一次當保底探測（預設 60 分）。心跳每分鐘照打且成功即恢復推送，這個週期只在心跳也不通時才有意義 |
| `Outbox:PollIntervalSeconds` / `BatchSize` | outbox 排空節奏，預設 5／50 |
| `Outbox:BaseRetryDelaySeconds` / `MaxRetryDelaySeconds` | 指數退避（第 N 次失敗延遲 Base×2^(N-1)，封頂 Max），預設 5／300。暫時性失敗永遠重試、沒有死信門檻——只有 `PermanentIngestException`（如 ingest API 判定 payload 格式不合）第一次遇到就直接死信 |
| `Retention:CleanupTimeOfDay` | 每日清除時間（本地時間，預設 03:00:00）。**保留天數本身不在這裡**，讀檢視端設定頁的 `ViewerSettings.RetentionDays`（預設 1095 天＝3 年），`RetentionCleanupService` 每次執行時讀 DB |
| `ContentDownload:MaxRetries` | 下載重試次數（預設 3） |
| `ContentDownload:RetryDelayMilliseconds` | 重試間隔基數，逐次遞增（預設 2000） |
| `ContentDownload:TranscodingPollSeconds` / `TranscodingMaxPolls` | 影片/語音轉檔輪詢間隔與次數上限（預設 5 秒 × 24 次） |
| `ContentDownload:MaxConcurrency` | 並行下載 worker 數（預設 3）——一支等轉檔的影片不會卡住排在後面的圖片/檔案 |
| `ContentDownload:FailedRetryWindowDays` / `MaxFailedRetries` | Failed 內容只在訊息到達後這麼多天內（預設 7）、且累計失敗次數未達上限（預設 10）才會被重新撿回，避免 LINE 內容過期後每次重啟都無限重跑 |
| `ContentDownload:RequeueIntervalMinutes` | 週期性重掃待下載內容的間隔（預設 15 分鐘，0 表示只在啟動時掃一次，上限 24 天）。撿回其他主機或回填服務補出的 Pending、仍可重試的 Failed，以及**租約已逾期**的 Downloading。重複入列由認領檢查擋掉，不會重複下載 |
| `ContentDownload:ClaimLeaseMinutes` | 下載認領的租約分鐘數（預設 15）。認領時寫入 `MessageContents.ClaimedAt`／`ClaimedBy`（`ClaimedBy` 是**下載端站台**的身分：機器名＋站台目錄雜湊前 8 碼，同一站台跨行程重啟後不變，同機不同站台則不同；Edge 透過 ingest API 的 `ownerId` 參數帶給 Core），只有租約為空或已逾期的 Downloading 才會被回收改回 Pending——別台主機正在下載中的不會被誤收，卡住的下載也不必等重啟。**啟動掃描**額外回收掛在自己這個站台身分名下、且認領時間早於本行程啟動時刻的認領（那一定是上次行程留下的孤兒；同站台兄弟行程正在進行的下載必定晚於，不會被誤收），所以崩潰重啟不必等滿租約。完成／失敗時也會確認認領未被接手才寫結果，被接手後本站台的寫入結果會被放棄並記 Warning |
| `ContentDownload:MaxPendingIdsPerScan` | 單輪掃描最多撈多少待處理內容（預設 5000，Id 小的先處理），其餘留給下一輪。沒有上限時大量積壓會整包進記憶體，SQL Server 端還會撞上 2100 個查詢參數的硬限制。撞到上限時記一筆 log：有週期重掃時是 Information，`RequeueIntervalMinutes` 設 0 時沒有下一輪可等，改記 Warning |
| `Database:SqliteBusyTimeoutMs` | SQLite 寫鎖被別的行程佔用時最多等這麼久（預設 30000 毫秒）。WAL 只讓讀寫不互相阻塞，寫／寫仍是全庫互斥 |
| `ProfileCache:RefreshAfter` | 群組/成員名稱快取的過期時間（預設 7 天） |
| `ProfileCache:FailureRetryAfter` | LINE profile API 連續失敗時的**最長**程序內冷卻時間（預設 10 分鐘）。暫時性失敗走漸進退避 10 秒 → 30 秒 → 2 分鐘 → 這個值，成功即歸零；前三檔到期由服務自己把任務重新入列，不必等下一則訊息。HTTP 404（bot 被踢出群組、成員退群）直接用這個最長值且不計入連續失敗次數。只套用在打 LINE 的失敗；查快取狀態的**內部通道**（Edge 打 Core）失敗固定冷卻 30 秒，錯誤訊息標的是內部通道的目標 |
| `ProfileCache:BackfillIntervalMinutes` | 背景補刷掃描的間隔（預設 15 分鐘，0 表示只在啟動時掃一次）。挑出已過期、或有來源網址但圖檔尚未成功下載的群組／成員丟回刷新佇列，補上「安靜的群組不會被新訊息觸發刷新」的缺口；只挑側欄看得見的群組，群組最多佔一半名額、其餘給成員。只在 `Line:OutboundHere=true` 的主機上跑，拓撲差異見 [docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md) |
| `ProfileCache:BackfillMaxPerScan` | 單輪掃描最多入列的候選筆數（群組與成員合計，預設 50；0 或負數＝停用補刷） |
| `ProfileCache:MaxConcurrency` | 同時處理幾筆名稱／頭貼刷新工作（預設 3，夾在 1～10；LINE API 有限流，不宜調高）。bot 剛加入群組時「群組＋每位發言成員」會同時湧入佇列，並行處理讓第一批人的名字不必排隊等前面全部打完 |
| `Encryption:Enabled` / `Key` / `SearchWindowDays` | 應用層欄位加密開關與金鑰，見 [docs/ENCRYPTION.md](docs/ENCRYPTION.md)。所有直連資料庫的主機 `Key` 必須完全一致 |

開發環境設定機密（在 `MessageService.Web/` 目錄下）：

```bash
dotnet user-secrets init
dotnet user-secrets set "Line:ChannelSecret" "<你的 channel secret>"
dotnet user-secrets set "Line:ChannelAccessToken" "<你的 access token>"
```

### 本機串接 LINE 測試

完整的逐步操作（建立 Bot、取得金鑰、Webhook 設定、測試驗收、疑難排解）見 **[docs/LINE-BOT-SETUP.md](docs/LINE-BOT-SETUP.md)**。快速版：

1. LINE Developers Console 建立 Messaging API channel，**啟用 Allow bot to join group chats**（不開就完全收不到群組訊息）
2. 取得 Channel Secret（Basic settings 分頁）與 Channel Access Token（Messaging API 分頁），用 user-secrets 寫入
3. `dotnet run --project MessageService.Web --urls http://localhost:5072` 啟動（刻意只掛 HTTP；`Http:UseHttpsRedirection` 預設 false，別開它，否則 LINE 的 webhook 會被轉址擋掉）
4. 用 dev tunnel 或 ngrok 將該 port 開成 HTTPS URL
5. 在 LINE console 設定 Webhook URL 為 `https://<tunnel>/api/line/webhook`、啟用 Use webhook，按 Verify 確認
6. 將 bot 拉進測試群組，發文字/貼圖/圖片/影片/語音/檔案各一，確認 SQLite 落地與 `DownloadStatus` 流轉

---

## 檢視

唯讀網頁，值班/維運人員用來瀏覽 LINE 群組對話。除了讀取訊息，**設定會寫入自己的設定資料**（遮蔽規則、名稱顯示模式、別名），這是收錄以外唯一會寫資料庫的地方。

### 頁面與 API

**對話頁（`/`）**：原生 JS 模擬 LINE 的雙欄版面（Bootstrap 只保留 modal/toast/表單控件），所有資料透過 API 取得（不走 MVC Model 傳遞）。

- **左側欄**：群組列表（48px 圓角方形頭貼、名稱、最後訊息預覽、時間、未讀數 badge，依最後活動倒序），前端即時搜尋過濾，底部為設定入口（開啟設定 modal）。側欄與聊天面板的所有區塊共用同一份 `--gutter`/`--radius-*` token（chat.css），群組項目與設定入口是內縮圓角卡而非通版直角色塊
- **側欄寬度與收合（桌面版）**：分隔線可拖曳調整寬度（200–480px，Pointer Events + `setPointerCapture`；拖到 <140px 吸附成窄欄、窄欄拖出 >180px 回展開，兩門檻錯開防臨界抖動；雙擊重設 320px；分隔線可 Tab 聚焦，←→/Home/End 鍵盤調整）；標題列「‹」鈕兩段式收合：全寬 → 72px 窄欄（只剩頭貼，原生 title 提示群組名、未讀 badge 疊頭貼右上、點頭貼即切換群組）→ 完全隱藏（聊天標頭出現「☰」展開鈕）。寬度與收合狀態各自記在 localStorage（`chat-sidebar-width`/`chat-sidebar-state`）；手機版（≤768px）一律停用（單欄全螢幕切換，桌面存的狀態不生效）
- **每台裝置各自的偏好（localStorage，刻意不進 DB）**：`chat-highlight-flow`（高亮邊框要不要流動，預設開）與 `chat-highlight-colors`（邊框顏色，`#rrggbb` 陣列，1–8 色，順序即漸層順序，預設四色為 LINE 綠／琥珀黃／珊瑚紅／紫）、`chat-highlight-opacity`（高亮強度，0.1–1.0、步進 0.05、預設 0.5；邊框漸層每個顏色都套這個透明度，光暈固定是它的 0.7 倍）。與字級、全版面同類：影響的是呈現而非資料是否外流
- **側欄未讀數**：每群組的「最後已讀訊息 Id」記在 localStorage（`chat-read-state`，每台裝置各自算，不進 DB），輪詢 `POST /api/groups/list` 用 body 帶上基準由後端計數（上限 99+）。開著的群組視為已讀（切入群組、新訊息接進畫面時都會推進基準）；本裝置第一次看到的群組直接以最後一則為基準（不會初次開啟整排 99+）；已消失的群組基準自動清掉
- **聊天面板**：標頭白底＋細分隔線（`--line-header-bg`/`--line-header-border`，仿 LINE 桌面版，與藍色訊息區明確分界；群組頭貼＋名稱＋成員數＋🔍搜尋＋「Aa」字級下拉）；訊息泡泡首顆帶指向頭貼的小尾巴（左上角、跟著字級用 em 縮放，避免大字級時圓角比尾巴大造成脫節）、時間戳貼泡泡外側；同一人連續訊息間距收緊、換人／換日的首則才拉開（LINE 的節奏）；對話寬度桌面版預設佔版面 2/3、手機版 75%，設定可勾選「全版面」改成滿版（影片／語音另有 30rem 絕對上限，加寬只給文字）；底部仿 LINE 輸入列但唯讀化（圖示灰化不可點、中央膠囊顯示同步狀態）
- **名稱與頭貼的就地更新**：後端尚未快取到的成員，訊息列先顯示 UserId ＋代號圖示，每則訊息帶 `profileResolved` 旗標告訴前端「目前模式下名稱與頭貼是否都已是最終值」（匿名模式看代號是否已指派、別名模式看有無別名、`Original` 模式還要等圖檔下載完成）。畫面上還有未解析的對象時，解析輪詢掛在 3 秒的訊息輪詢尾巴上（不另開計時器）：前 5 輪每次都查，之後每 10 輪查一次（30 秒），全部解析完即歸零、換群組重新從最密的節奏開始。成員走 `api/groups/{groupId}/members/resolved`，回來後就地改名稱文字、補建頭貼節點——不重抓訊息、不重繪視窗、捲動位置不動；同一成員最多試 10 輪就放棄。**目前開著的群組本身**名稱／頭貼未定案時（`GroupDto.profileResolved` 為 false）走同一節奏查 `GET api/groups/{groupId}` 這支單筆端點，不必為了一個群組整份側欄重取；解析完成的那一刻順手刷新一次側欄讓那一列跟上，同樣最多試 10 輪。聊天標頭在此之外也跟著十秒的側欄刷新更新
- **頭貼**：成員頭貼只在 `Original` 模式顯示，走自家 API（`api/groups/.../members/.../avatar`），前端不直連 LINE CDN（載入失敗仍 fallback 代號圖示）；其他模式一律顯示伺服器指派的動植物代號圖示（emoji 渲染，前端 `ICON_EMOJI` 對照表需與後端 `AvatarIconCatalog` 的 IconKey 同步維護）。**群組照片不受名稱顯示模式限制，四種模式都顯示**——它是群組的識別，不是個人資料
- **字級**：設定「字體大小」數值輸入（px）＝聊天頁「中」檔泡泡文字的實際大小，小／大依比例（.87×／1.13×）跟著調整；聊天頁全部文字（不含頭貼/圖示）與設定 modal 本身的文字都吃同一份 `--font-base-px`（localStorage key `chat-font-base-px`，設在 `document.documentElement` 上、透過 inline style 覆寫、不寫死在樣式表裡，才不會被 CSS cascade 蓋掉）。設定 modal 跟聊天頁是同一個頁面，調字級時背後的聊天畫面會即時跟著變。範圍 8–28px、預設 20px；上下限與 localStorage 鍵只在 `chat.js` 的 `window.messageServiceFont` 定義一份，輸入框的 `min`/`max` 由 JS 依它填上。訊息頭貼與訊息列頂端留白跟著字級等比縮放，側欄群組頭貼、標頭頭貼、貼圖與圖片佔位固定不縮。設定 modal 本身另有 12px 下限，聊天頁不受此限
- 預設載入 3 天內對話，「載入更早 7 天」膠囊以最舊訊息 Id 當游標往前翻頁，沒有更早歷史時自動 disable。兩個「按了會沒反應」的空窗情況都有處理：畫面上一則訊息都沒有（沒有游標可用）時改成放大天數視窗重繪；群組沉寂比一個視窗還久時由 API 把視窗錨定到下一則更早訊息，保證每次點擊都會前進。膠囊（可按的「載入更早」與告知用的「沒有更早的訊息」皆同）只在捲到接近最頂部（40px 內）時才顯示
- 「回到最新」浮動按鈕：使用者往上捲動時自動退出跟隨模式並顯示未讀數，點擊或捲回底部即恢復跟隨並自動捲到新訊息
- **跟隨模式下的置底**：跟隨中的訊息列因媒體載入或待下載內容被替換而長高時，會自動重新釘回底部（`ResizeObserver` 與媒體 `load`/`error`/`loadedmetadata` 事件兩條路徑）；「載入更早」往前接進來的舊訊息不在觀察範圍，不會把畫面拉走。程式觸發的平滑捲動期間，跟隨狀態不由中途的捲動位置判定，抵達底部或逾時 1 秒才交還給捲動事件維護
- **訊息搜尋**：標頭 🔍 展開搜尋列（本群組／全部群組切換），比對訊息內容與發言者名稱，結果以 `<mark>` 高亮；點結果用 `aroundId` 跳轉到該訊息的上下文並閃爍定位，同時把視窗內符合的文字也標出來（標記會跳過連結內部，不會把 `<a>` 切開）。跳轉後進入「歷史檢視」，此時 3 秒訊息輪詢**只更新 Pending 內容狀態、不把新訊息接到視窗尾端**（避免時間軸斷層），畫面改顯示「回到最新」常駐按鈕，點擊會呼叫既有的群組選取流程整個重置回即時畫面
- **歷史檢視的「載入更新的訊息」**：底部膠囊（捲到底也會自動觸發）以 `afterId` 往後接續，讓使用者能從搜尋跳轉的位置一路往下讀完整脈絡，不必靠「回到最新」跳離。`afterId` 的回應不帶 `latestId`，所以「是否追上最新」是拿側欄的 `lastMessageId` 比對；追上時自動退出歷史檢視，並把即時輪詢的基準交棒給目前視窗最新一則（不交棒會讓輪詢從舊基準重抓、畫面出現重複訊息）
- **群組右鍵（手機長按 500ms）**：側欄群組項目彈出「刪除歷史訊息」「刪除群組」兩個選項，各自跳確認對話框說明影響範圍與不可復原；執行期間對話框鎖住，完成後以 toast 回報刪除筆數。刪掉目前開啟的群組時聊天面板收斂成未選取狀態。別台裝置開著同一個群組時，靠 10 秒側欄輪詢發現群組已不在清單而收斂
- **檢視端規則**：五種規則共用一組資料表、API 與前端模組（`wwwroot/js/rules.js`，同一份檔案在瀏覽器與 Node 測試都能跑）。關鍵字類的比對一律**不分大小寫、子字串包含**，範圍是全部群組或逐群組勾選。
  - **高亮**（關鍵字／人員）：命中的訊息泡泡套漸層發光邊框。**判定在前端做**（前端拿到的訊息文字已解密，不受加密搜尋視窗限制）。**遮蔽先於高亮**——被遮成 `*` 的詞前端已經比對不到，兩邊關鍵字重疊時高亮不會出現，設定頁有標註此事。命中的關鍵字文字本身另外包成 `<span class="highlight-keyword">`：粗體、比同一顆泡泡的文字大 1px、標出全部出現處、不進入連結內部；多個關鍵字重疊時長的優先且不巢狀（例如同時有「緊急」與「緊急狀況」，只會標出「緊急狀況」）。一則訊息都沒命中時，DOM 與沒有這個功能時完全相同。呈現偏好見上方 localStorage 段；系統設定為減少動態效果時邊框靜止但仍發光
  - **合併**（關鍵字）：畫面順序上相鄰、同一天、都是文字訊息、且命中**同一個**關鍵字的訊息收合成一列，顯示關鍵字、累計數、前三位發言者與最後一則的時間。至少兩則才收合，只有一則維持普通訊息列；中間插進任何不符合的訊息（含貼圖與圖片）就中斷，下一則再命中時重新累計。一則訊息命中多個合併關鍵字時取最長的那個。點擊展開成並排視窗（CSS grid，一次盡量多則），卡片內文沿用一般訊息的組裝，連結與關鍵字上色都繼承。合併列**不掛 `.message-row`**，它自帶 `data-message-ids`——高亮重算、搜尋上色、Pending 內容更新都是以 `.message-row` 逐列處理且只認單一 id 的迴圈。任一成員命中高亮，整列就發光。搜尋跳轉的目標落在合併列裡時閃爍整列，點開後那張卡片會標出來
  - **隱藏**（關鍵字／人員）：命中的訊息**不顯示且不提示**——訊息視窗、側欄未讀數、側欄最後訊息預覽、搜尋結果四個出口全部排除。因為後三者都是後端算的，隱藏一律**在 API 層強制**，所以隱藏規則**只有全站版本、沒有本機版本**。使用者隱藏下推 SQL，關鍵字隱藏在記憶體比對（與遮蔽同一套語意，不受應用層加密影響）。最後一則被隱藏時側欄預覽退回前一則可見的（最多回看 20 筆），全部被隱藏就留空，但**群組仍然列出、`LastMessageAt` 與排序不變**。加入隱藏要過確認對話框；被隱藏的人訊息已不在畫面上、右鍵無處可點，**解除隱藏的唯一入口是設定頁的「訊息隱藏」分頁**
- **全站規則與本機規則**：高亮與合併的每一條規則可選存在資料庫（全站共用，所有瀏覽器都套用）或 `localStorage`（只有這台機器這個網址生效），生效集合取兩者**聯集**。設定頁每一列標示來源並可互相複製（複製而非移動，中途失敗不會弄丟規則）。聊天頁頭貼右鍵新增人員規則時存到哪裡，由設定頁的偏好決定——選單只問範圍，每次右鍵都要多選一次會讓這個快速入口變得不快。本機規則只存 `userId` 不存名稱快照（名稱會隨顯示模式改變），顯示時即時解析。本機規則存在 `chat-local-rules`（含結構版本號，格式不符整批忽略、單筆壞掉只略過那筆），右鍵新增的預設儲存位置存在 `chat-rule-default-store`。檢視端沒有登入機制，所以「本機」只能是 localStorage，這也是隱藏規則不支援本機的原因
- **視窗截斷提示**：單次回應超過 `MessageWindowLimit`（500）時 API 會回 `truncated`，清單頂端插入「此區間訊息過多，僅顯示最近 500 則」。這跟 `hasMore`（還有更早的訊息）語意不同，兩者可同時出現
- 每 3 秒輪詢新訊息與 Pending 內容的下載狀態，每 10 秒輪詢側欄群組列表（新群組/預覽/排序，歷史檢視期間依然照跑）；分頁隱藏（`document.hidden`）時皆暫停輪詢
- 新訊息進場有淡入＋位移動效（`prefers-reduced-motion` 使用者會停用）
- 圖片／影片／語音／檔案依 `DownloadStatus` 顯示 spinner／播放器／下載連結／失敗訊息；圖片點擊開全螢幕燈箱（白框＋右上角 ✕，點空白處或 Esc 皆可關閉），預設縮到剛好符合視窗（不放大本來就比較小的圖），再點一次切換原始尺寸並可捲動查看局部
- 貼圖走自家 API 顯示真實圖片，浮貼在背景上不裝進白色泡泡；下載中顯示既有的「內容抓取中…」狀態並由輪詢自動替換；下載失敗、或訊息本身沒有 `StickerId`（改版前收到的貼圖沒有這個欄位，LINE 不提供舊訊息回溯查詢）一律 fallback 回「(貼圖)」文字
- 文字訊息中的網址會轉成可點連結（`target="_blank"` + `rel="noopener noreferrer"`）；所有訊息內容（含搜尋高亮、關鍵字標記）一律用 DOM 節點組裝（`textContent`／`createElement`），`innerHTML` 只用於清空容器，避免訊息內容造成 XSS
- **頁面內全螢幕**：在對話視窗的空白處按右鍵（手機長按）可切換，訊息泡泡、頭貼、群組項目與各種按鈕輸入框上不觸發，泡泡維持瀏覽器原生選單。全螢幕時側欄與底部唯讀輸入列隱藏，標頭縮矮並換成一條橫向可捲動的群組頭貼列：未讀數疊在頭貼右上角、與側欄共用同一份判定與 99+ 截斷，目前群組有選取樣式，點擊即可切換；重繪時保留橫向捲動位置。按 Esc 也可離開，但會先讓位給快捷選單、設定視窗與搜尋面板。**不使用瀏覽器的 Fullscreen API**，純粹是頁面內的版面模式；狀態不跨重新整理記憶
- **手機版（<768px）**：群組列表與聊天面板全螢幕切換，標頭出現「‹」返回鈕，仿 LINE 手機版導覽

**設定**：聊天頁裡的寬版 modal（`modal-xl`，手機自動轉全螢幕）。上方七個頁籤：介面顯示（字體大小 px 數值設定，見上方「字級」；「對話內容使用全版面寬度」勾選框，預設不勾＝桌面 2/3）、隱私與匿名（名稱顯示四模式，含完全匿名動植物代號；別名編輯器可依群組篩選成員；台灣個資自動遮蔽四開關——身分證/手機/市話預設開啟、健保卡預設關閉（12 碼數字跟宅配貨運單號撞格式）；訊息保留天數，異動有確認對話框防手滑）、關鍵字遮蔽規則（新增/刪除，預設等長 `*` 或自訂替換字串，全部群組或指定群組）、訊息高亮（關鍵字與人員規則、儲存位置與搬移、右鍵新增的預設儲存位置、流動開關、顏色色票與強度滑桿）、訊息合併（關鍵字規則，說明比對是子字串包含）、訊息隱藏（關鍵字與人員規則，標題明寫全站生效；新增關鍵字要過確認對話框）、主機狀態（各部署主機的存活燈號／最後回報時間／outbox 積壓／加密金鑰指紋／通道方向／EdgeProxy 可達性，讀 `HostHeartbeats` 表，指紋不一致時顯示警告，見下方資料表說明；另顯示全站「最後收到訊息」的時刻，見 `Monitoring:MessageSilenceWarnHours`）。多數變更即存（字體大小與對話寬度為 localStorage、不進 DB；PII 開關切換即 PUT；其餘 PUT 後顯示 toast），保留天數則需按「儲存」並過確認對話框才會寫入。資料只在**第一次**打開 modal 時才載入（`shown.bs.modal` 才打 API，不會讓聊天頁一開就多打一輪設定用的請求），成功寫入任何變更後關閉 modal 會自動重新整理目前的訊息視窗與側欄，不用手動重新整理頁面。

**API**（都在 `MessageService.Web/Controllers/Api/`）：

| 端點 | 用途 |
|---|---|
| `POST /api/groups/list` | 群組清單（僅列出有訊息的群組，名稱取自快取，無快取則顯示 GroupId；含最後訊息預覽〔已套遮蔽〕、最後訊息時間、成員數〔取自 `Groups.MemberCount`，未取得時回退為已快取的發言成員數〕、最後訊息 Id、`profileResolved`〔名稱有值且頭貼已定案——沒有頭貼網址、已有圖、或該網址試過拿不到三者之一〕，依最後活動倒序）。body `{"read":{"群組Id":最後已讀Id}}`（可省略）帶各群組的已讀基準，回應附每群組未讀數（SQL 端計數並截斷在 100，前端顯示 99+；沒帶基準的群組未讀數為 0）。**基準走 POST body 而不是查詢字串**：長度隨群組數線性成長且沒有上界，`maxQueryString` 只是把門檻推遠、擋不住（換 nginx 等前置代理更是另一套限制）。缺 body 或 `read` 省略＝沒帶基準回 200；`read` 的值型別不對由模型繫結回 400 |
| `GET /api/groups` | 同上但不帶已讀基準（未讀數一律 0） |
| `GET /api/groups/{groupId}` | 單一群組，供前端在名稱／頭貼尚未定案時追查，不必整份重取。未讀固定 0、預覽固定 null，其餘欄位與清單一致（含成員數的同一套回退規則）；群組不存在回 404，已有列但還沒有任何訊息回 200 |
| `GET /api/groups/{groupId}/messages?days=` / `?beforeId=&days=` / `?afterId=` / `?aroundId=&days=` | 初載 / 往前加載 / 輪詢新訊息 / 以指定訊息為錨點開前後視窗（搜尋結果跳轉用），回應已套用遮蔽與隱藏；單次視窗最多回 500 筆並附 `Truncated` 旗標，避免單一沉寂期特長的群組一次撈出過量資料。**游標契約**：`OldestId` 與 `LatestId` 一律是「未過濾集合」的最小／最大 Id，`Truncated` 也依未過濾集合判定——前端拿它們當下一次的游標，用「畫面上第一則／最後一則」的 id 會在整批被隱藏濾光時推不動游標（「載入更早」永遠沒反應、輪詢每三秒重撈同一批）。整頁被濾光而資料庫還有更多時，同一次請求內續撈到至少一則可見或用盡，迭代上限 5 次；`days=` 初載不續撈（前端本來就有擴大天數視窗的處理）。`aroundId` 指向的訊息被隱藏時回 404 |
| `GET /api/groups/{groupId}/members/resolved?ids=` | 就地補齊訊息列的成員名稱與頭貼。`ids` 逗號分隔、上限 200 個（超過或空值回 400），回 `[{userId, displayName, pictureUrl, avatarIcon, profileResolved}]`；解析規則與訊息 DTO 共用同一段邏輯，匿名模式回代號不洩真名，且只對確實在群組裡的成員指派代號（`ids` 是外部輸入，不能拿它建立永久代號列） |
| `DELETE /api/groups/{groupId}/messages` | 刪除該群組的全部歷史訊息（附檔靠 CASCADE 一併刪除）。群組列、名稱／頭貼快取、成員、匿名代號、遮蔽與高亮規則都保留；訊息指標重算後（全刪光即為 null）群組不再出現在清單，直到有新訊息。回 200 帶刪除的訊息筆數（DTO 其餘欄位固定 0），群組不存在回 404 |
| `DELETE /api/groups/{groupId}` | 刪除整個群組：訊息、成員快取、匿名代號，以及三張裸 GroupId 規則表中屬於該群組的列（見下方資料表說明），最後刪 `Groups`（頭貼靠 CASCADE）。**`UserAliases` 與關鍵字本體不動**。bot 仍在該 LINE 群組時，下一則訊息會重建群組列，等同重置而非永久移除 |
| `GET /api/messages/{id}/content` | 內容串流，支援 HTTP Range（見下方實作說明） |
| `GET /api/messages/statuses?ids=` | 查詢多筆內容目前的 `DownloadStatus` |
| `GET /api/messages/search?q=&groupId=` | 訊息搜尋，比對文字訊息內容與解析後的發言者名稱，`groupId` 省略＝搜尋全部群組，文字/名稱各自上限 50 筆獨立配額、新→舊排序（見下方「訊息搜尋」） |
| `GET/PUT /api/settings/display` | 名稱顯示模式 |
| `GET/POST/PUT/DELETE /api/settings/keywords[/{id}]` | 關鍵字遮蔽規則 CRUD |
| `GET/POST/PUT/DELETE /api/settings/rules[/{id}]` | 檢視端規則 CRUD，五種種類共用一組端點：`HighlightKeyword`／`HighlightUser`／`MergeKeyword`／`HideKeyword`／`HideUser`。`Kind` 在 JSON 上是字串。關鍵字類必須帶 `keyword`、人員類必須帶 `userId`，否則 400。範圍是「全部群組」或逐群組勾選。人員類冪等：同種類、同 `userId`、同範圍已存在時回既有那一列（範圍以集合相等比對，「G1、G2」與「G1、G3」是不同規則）。`PUT` 只能改關鍵字與範圍——帶不同 `Kind` 或對人員類呼叫一律 400（改種類等於換一條規則，刪掉重建）。人員類的回應附依名稱顯示模式解析的名稱，匿名模式回代號且不觸發指派。寫入端點記稽核 log（種類、值、範圍、來源 IP） |
| `GET/PUT/DELETE /api/settings/aliases[/{userId}]` | 使用者別名對照 |
| `GET /api/settings/host-heartbeats` | 主機狀態表：角色、機器名、最後回報、燈號（伺服器端算好）、通道方向、outbox 積壓、加密金鑰指紋、EdgeProxy 探測結果 |
| `DELETE /api/settings/host-heartbeats/{role}/{machineName}` | 手動移除退役或改名主機的那一列（前端二次確認；不做自動清除） |
| `GET /api/settings/message-flow` | 全站最後收到訊息的時刻與 `None`／`Ok`／`Silent` 狀態（門檻見 `Monitoring:MessageSilenceWarnHours`） |
| `GET /api/settings/database-status` | 目前資料庫 provider 與 SQLite 救援模式旗標／原因（聊天頁載入時查一次決定要不要顯示全站警示） |
| `GET /api/groups/{groupId}/avatar` | 群組照片，四種名稱顯示模式都提供（群組識別不是個資）；ETag／304 |
| `GET /api/groups/{groupId}/members/{userId}/avatar` | 成員頭貼，非 `Original` 模式一律 404（頭貼與 URL 都是身分線索）；ETag／304 |
| `GET/PUT /api/settings/retention` | 訊息保留天數（1–3650，供 `RetentionCleanupService` 讀取） |
| `GET/PUT /api/settings/pii-masking` | 台灣個資自動遮蔽四開關（身分證/手機/市話/健保卡） |
| `GET /api/users?groupId=` | 別名編輯器用的成員清單（可選群組篩選）。**`Anonymous` 顯示模式下改回傳動植物代號而非真實姓名**（唯讀查代號，不觸發新指派）；其他三種模式仍回傳真實姓名，這是刻意保留的例外——別名編輯器本來就需要看到真實身分才能設定別名，只有完全匿名模式下連編輯器本身都不該外流真名 |

**內容串流的技術重點**：
- 影片/語音的 Range 請求（拖拉進度）不能靠 ADO.NET 的 blob stream 做 `Seek`——SQL Server 與 SQLite 的 blob stream 都是 forward-only，不支援真正的隨機存取。因此 Range 切片直接在 SQL 端用 `SUBSTRING`/`substr` 完成（未加密時），每個 Range 請求只讀取實際要傳送的位元組，不會把整個檔案載進應用程式記憶體；沒有帶 Range 的請求（多數圖片/檔案下載）直接單次 SELECT，不繞經 Range 切片邏輯。
- **XSS 白名單**：只有白名單內的圖片/影片/音訊 MIME type 會用原始 `Content-Type` 內嵌顯示，其餘一律強制 `Content-Type: application/octet-stream` 並加 `X-Content-Type-Options: nosniff`，防止惡意檔名/內容偽裝成 `text/html` 造成儲存型 XSS。
- **檔名編碼**：`Content-Disposition` 同時輸出 ASCII fallback（`filename=`）與 RFC 5987 UTF-8 版本（`filename*=UTF-8''...`），中文檔名在新舊瀏覽器都能正確下載存檔。
- **快取**：`ETag` 直接用內容的 Id 推算（`"mc-{id}"`，不必為了算雜湊把整包內容讀出來）——內容一旦 `Completed` 就不會再被改寫，Id 相同即位元組相同，所以這是有效的 strong ETag，也才敢搭配 `Cache-Control: private, max-age=31536000, immutable`。命中 `If-None-Match` 回 304，同一則訊息的媒體重複載入（如捲動回上方）不用整包重傳。
- 應用層加密開啟時（見 [docs/ENCRYPTION.md](docs/ENCRYPTION.md)），blob 以 1MB 為單位分塊加密，Range 請求換算成塊邊界後只解密涵蓋範圍內的塊，一樣不需要整檔載入記憶體。

實作見 `MessageService.Web/Services/ContentStreamService.cs`。

### 遮蔽機制

`IMaskingService.LoadRulesAsync()` 每個請求只呼叫一次，把當下的名稱顯示模式、關鍵字規則、別名對照載成一份 `IMaskingRuleSet` 快照，套用到該次回應的每則訊息時全是同步運算，避免每則訊息各打一次 DB。

- **關鍵字遮蔽**：不分大小寫的純字串比對（不用 regex），可設定全部群組或指定群組套用；預設遮蔽為與關鍵字等長的 `*`，也可設定自訂替換字串
- **台灣個資自動遮蔽**：跟關鍵字規則互補的第二層——不需要事先知道要輸入什麼關鍵字，只要「長得像」就遮。身分證／統一證號、手機、市話、健保卡四種格式各有獨立開關（存 `ViewerSettings`，前三種預設開啟、健保卡預設關閉——12 碼數字跟宅配貨運單號撞格式，設定頁可調），命中的字串一律套用跟名稱遮蔽同一套「首尾保留、中間 `*`」。實作在 `MaskingRuleSet.MaskText`，四組 regex 的邊界處理見下方「設計決策備忘」；搜尋端因為是拿遮蔽後的文字重新驗證，所以個資遮蔽自動也是搜尋的過濾條件，不會變成後門
- **名稱顯示四模式**：
  - `Original`：顯示原始快取的 LINE 顯示名稱，沒有快取則顯示 UserId；唯一會回傳頭貼 URL（自家相對路徑）的模式
  - `MaskMiddle`：首尾字保留、中間 `*`（1 字全遮；2 字只留首字，如「小明」→「小*」；3 字以上首尾各留一字，如「王小明」→「王*明」）
  - `CustomAlias`：依 `UserAliases` 對照表顯示别名；沒設定別名的人 fallback 為 `MaskMiddle`
  - `Anonymous`：名稱與頭貼一律替換為動植物代號（如「小熊」），由 `IAnonymousIdentityService` 依群組+使用者永久指派並存進 `AnonymousIdentities`，翻閱舊訊息時代號不會變、可分辨是否為同一人但認不出真實身分。同群組內代號唯一（`(GroupId, Label)` 唯一索引），同一圖示的第二人起加數字後綴，併發撞名時遞增後綴重試

以上四種模式（`Original` 除外）回應中一律不含 `PictureUrl`，即使前端不渲染也不外流，且**成員頭貼**的 API 會對非 `Original` 模式直接回 404 防止繞過遮蔽，因為頭貼與 URL 本身都是身分線索（群組照片的 API 不設此閘門：保護範圍是「人」，不是群組識別）。真實的 LINE URL 不會外流到前端，只存在資料庫的 `PictureFetchedUrl` 欄位供判斷頭貼是否更新（該欄位同時記錄「這個網址試過但永久拿不到」——圖檔超過上限或 404 時寫入網址但無對應圖檔，讓刷新流程不再重試同一個網址）。

### 訊息搜尋

`GET /api/messages/search`（`MessagesController.Search`）比對文字訊息內容與解析後的發言者名稱，兩者符合其一即算命中；核心設計是不能讓搜尋變成遮蔽機制的後門：

- **內容比對**：SQL 端先用原文 `LIKE`（`EF.Functions.Like` 帶 `ESCAPE`，`%`/`_`/`\` 會被跳脫成字面）撈候選，於記憶體用 `MaskingRuleSet.MaskText` 套用後的文字**重新驗證**仍含關鍵字才算命中——被關鍵字規則遮掉的詞（如「密碼」）搜不到，摘要也只顯示遮蔽後的文字，不會洩漏原文。
- **名稱比對**：走當下顯示模式**解析後**的名稱（`Original` 比對原名、`MaskMiddle`/`CustomAlias` 比對遮蔽後名稱或別名、`Anonymous` 比對動植物代號），符合的成員底下所有訊息都算命中（不限訊息內容本身有沒有關鍵字）。`Anonymous` 模式下只讀 `AnonymousIdentities`、**不觸發指派**——沒被指派過代號的成員姓名比對就是找不到，指派只應該發生在使用者實際開啟訊息視窗時。
- **範圍與限制**：`groupId` 省略即搜尋全部群組；只搜文字訊息的 `Text` 欄（媒體訊息無文字可搜，檔名未經遮蔽管線、不搜）；文字命中與姓名命中**各有 50 筆獨立配額**（合併後上限 100 筆），依 `EventTimestamp` 新到舊排序，不做分頁。命中隱藏規則的訊息與被隱藏使用者的訊息不出現在結果中，且**在配額套用之前就被濾掉**，不佔用那 50 筆額度。回應是 `MessageSearchResponseDto`（`results` ＋ `limit`），不是裸陣列。
- **`Text` 欄無索引、全表掃描，是已知限制**：前綴萬用字元的 `LIKE '%q%'` 用不到索引，而全文檢索索引在中文情境下取代不了它。SQLite FTS5 的預設 tokenizer（`unicode61`）把連續中日韓字元當成單一 token，中文查詢一律零命中；`trigram` tokenizer 可用，但只索引 3 字元序列，**查詢字串少於 3 個字就用不到索引**，而中文最常見的正是 2 字詞與單字姓氏。SQL Server 的 `CONTAINS` 是詞彙比對而非子字串比對，有同樣的問題。要覆蓋 2 字查詢只能自建 n-gram 索引表，代價是資料庫明顯膨脹。實測數據見 [docs/history/REVIEW-FEEDBACK-3-PLAN.md](docs/history/REVIEW-FEEDBACK-3-PLAN.md)。
- **應用層加密啟用時，內容搜尋走另一條路**：密文沒辦法用 `LIKE` 做子字串比對，改成只在最近 `Encryption:SearchWindowDays`（預設 14、上限 90）天內的文字訊息解密後於記憶體比對，更早的訊息內容搜不到（姓名搜尋不受影響，因為姓名是另外從 `GroupMembers` 解出來比對的）。這條路徑同樣受候選筆數上限保護——少了上限的話，「撈回來逐筆解密」會變成任何人都能觸發的記憶體／CPU 消耗管道。因為候選上限套在關鍵字比對之前，實際可搜範圍是**最新 300 則文字訊息**。回應帶 `limit`（加密未啟用時為 `null`）：`windowDays` 是恆常生效的天數視窗、`candidateCapped` 只在這次真的撞到 300 則上限時才為 `true`——分成兩個欄位是因為單一布林旗標等同「只要開加密就常態顯示」，使用者兩天就學會忽略，真的被截斷時反而沒有訊號。見 [docs/ENCRYPTION.md](docs/ENCRYPTION.md)。
- **跳轉上下文**：搜尋結果可用 `GET /api/groups/{groupId}/messages?aroundId={messageId}&days=` 取得以該訊息為錨點、前後各 `days` 天的視窗（含該訊息本身），供前端捲動並高亮；此模式回應不含 `latestId`（跳轉後屬歷史檢視，前端會暫停新訊息輪詢，不需要輪詢基準）。

### 健康檢查端點

`GET /healthz`（存活，不碰資料庫，恆 200）與 `GET /healthz/ready`（就緒，有資料庫的模式會 ping 一次，連不上回 503；探測結果快取 5 秒，成功與失敗都快取）。兩支在**所有部署模式**都存在，回應空 body，且**排除在 `Viewer:AllowedClientIps` 白名單之外**——監控系統與負載平衡器的來源 IP 通常不在辦公室 LAN 的白名單裡。監控設定建議見 [docs/DEPLOYMENT-GUIDE.md](docs/DEPLOYMENT-GUIDE.md)。

### IP 白名單（沒有登入機制）

`IpAllowlistMiddleware` 掛在管線最前面，擋下所有請求（`/api/line`、`/api/ingest`、`/healthz` 各有自己的處理，見該中介層的掛載條件）。**空白名單視為全拒**（寧嚴勿鬆）。

```jsonc
// appsettings.json
"Viewer": {
  "AllowedClientIps": [ "127.0.0.1", "::1", "10.1.0.0/24" ]  // 支援單一 IP 與 CIDR 網段
},
"UseForwardedHeaders": false,  // 部署在反向代理（IIS/nginx）後面時才需要開啟
"ForwardedHeaders": {
  "KnownProxies": [ "10.0.0.5" ],       // 反向代理本身的 IP（單一位址）
  "KnownNetworks": [ "10.0.0.0/24" ]    // 或反向代理所在的網段（CIDR，主機位元須全為 0）
}
```

放行與拒絕的來源 IP 都會記 NLog。若部署在反向代理後面卻沒開 `UseForwardedHeaders`，中介層看到的會是代理的 IP 而非真實來源，白名單會失效——這是最容易忘記的坑。

**部署預設值**：檢視端預設部署在 **IIS in-process 託管模式**，此模式下 ASP.NET Core Module 直接跑在 IIS 工作處理序內、沒有經過 Kestrel 反向代理這一層，`Connection.RemoteIpAddress` 拿到的就是真實來源 IP，**不需要開 `UseForwardedHeaders`**（也不應該開，開了反而會信任錯誤的標頭來源）。

只有在 IIS 前面又疊了一層獨立反向代理（例如 nginx、雲端負載平衡器，或改用 out-of-process 託管模式）時才需要開 `UseForwardedHeaders`；此時**務必同時設定 `ForwardedHeaders:KnownProxies` 或 `ForwardedHeaders:KnownNetworks` 其中一項**——ASP.NET Core 預設只信任 loopback，不設定的話中介層會直接忽略上游代理送來的 `X-Forwarded-For`，等同白開關（開啟卻兩者皆空時啟動會記一則警告提醒這件事）。`KnownProxies` 填反向代理本身的單一 IP；`KnownNetworks` 填反向代理所在的 CIDR 網段（跟 `Viewer:AllowedClientIps` 一樣要求主機位元全為 0，解析失敗會直接擋啟動）。

### 資料庫存取

`MessageDbContext` 不設全域 `NoTracking`：查詢型端點（對話、群組、遮蔽規則載入）各自在查詢上加 `.AsNoTracking()`，設定的「讀取實體→改屬性→存檔」寫入流程才能正常被 change tracker 偵測到——若改回全域 `NoTracking`，`UpdateKeyword`/`UpsertAlias` 這類更新會靜默失敗（改了值但沒真的寫進 DB）。

### 設定

| 設定鍵 | 說明 |
|---|---|
| `Database:Provider` / `ConnectionStrings:*` | 與其他直連資料庫的主機指向同一顆資料庫 |
| `Viewer:AllowedClientIps` | IP 白名單，見上 |
| `UseForwardedHeaders` / `ForwardedHeaders:KnownProxies` / `KnownNetworks` | 反向代理後方時開啟並設定其中一項；IIS in-process（預設部署方式）不要開，見上 |
| `Encryption:Enabled` / `Key` / `SearchWindowDays` | **所有直連資料庫的主機必須完全一致**，否則訊息會顯示成 `ENC2:` 密文、媒體一律回 404，見 [docs/ENCRYPTION.md](docs/ENCRYPTION.md) |
| `Heartbeat:Enabled` / `IntervalSeconds` / `OutboxBacklogAlertMinutes` | 所有部署模式都跑的存活回報，供設定頁「主機狀態」區塊顯示；`Enabled` 預設 `true`，只有測試主機會關掉；`IntervalSeconds` 預設 60，**所有主機要設成一致**（狀態燈的 Online/Delayed/Offline 門檻是以檢視端這台的設定為基準判斷，見 `SettingsController.ComputeStatus`）；`OutboxBacklogAlertMinutes`（預設 30）是 outbox 最舊未死信項目滯留幾分鐘就記一則 Error |
| `Monitoring:MessageSilenceWarnHours` | 設定頁「主機狀態」的訊息流靜默告警門檻（小時，預設 `0`）。該區塊一律顯示「最後收到訊息」的時刻（取自 `Groups.LastMessageAt` 的最大值）；**設 0 表示只顯示、永不告警**，超過門檻才標示警示。多久沒訊息算異常取決於各群組的活躍度，所以預設不猜。這條訊號補的是「轉發鏈中斷時心跳全綠、outbox 積壓是 0，畫面看不出訊息正在流失」的盲區——與各主機的 outbox 積壓交叉即可判斷斷點在收 webhook 那台的上游還是 Edge→Core |

---

## 共用資料表（`MessageService.Data`）

**GroupMessages**

| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | bigint PK | |
| WebhookEventId | nvarchar(450) | LINE 事件 ID，唯一索引（防 redelivery 重複寫入） |
| LineMessageId | nvarchar(max) | LINE 的 message id |
| GroupId | nvarchar(64) | 來源群組；`(GroupId, Id)` 與 `(GroupId, EventTimestamp)` 各有複合索引，支撐依群組翻頁/搜尋的主要查詢路徑 |
| UserId | nvarchar(64), null | 發言者（未加 bot 好友時可能為 null） |
| MessageType | nvarchar(20) | text / sticker / image / video / audio / file |
| Text | nvarchar(max), null | 文字內容或 `(貼圖)`（顯示時會套遮蔽規則；應用層加密開啟時此欄位以 `ENC2:` 前綴整值加密存放，見 [docs/ENCRYPTION.md](docs/ENCRYPTION.md)） |
| StickerId | nvarchar(max), null | 貼圖識別碼（僅 sticker 型別；此欄位加入前收到的貼圖為 null，檢視端 fallback 顯示文字） |
| PackageId | nvarchar(max), null | 貼圖包識別碼（同上；渲染現已改走 `MessageContents`，`StickerId` 只在下載時用來組 CDN 網址，一併保存供未來使用） |
| EventTimestamp | datetimeoffset | LINE 事件時間 |
| ReceivedAt | datetimeoffset | 收錄端收到時間 |

**MessageContents**（1:1 對 GroupMessages，ON DELETE CASCADE）

| 欄位 | 型別 | 說明 |
|---|---|---|
| Id | bigint PK | |
| GroupMessageId | bigint FK | |
| FileName | nvarchar(max), null | 檔案訊息的原始檔名（加密開啟時同 Text 走 `ENC2:` 整值加密） |
| ContentType | nvarchar(max), null | 下載完成後的 MIME type |
| DownloadStatus | nvarchar(20) | Pending / Downloading / Completed / Failed |
| CompletedAt | datetimeoffset, null | 下載完成時間 |
| ClaimedAt | datetimeoffset, null | 下載認領時間，租約逾期判斷用（`ContentDownload:ClaimLeaseMinutes`） |
| ClaimedBy | nvarchar(128), null | 認領的下載端站台身分（機器名＋站台目錄雜湊前 8 碼；舊版 Edge 沒帶時為 `legacy-edge`）；完成／失敗寫回時校驗認領未被接手；啟動時回收自己名下、認領時間早於本行程啟動時刻的孤兒（詳見設定表 `ContentDownload:ClaimLeaseMinutes`） |
| FailedAttempts | int | 累計下載失敗次數，`ContentDownload:MaxFailedRetries` 用它判斷是否放棄重試 |
| LastAttemptAt | datetimeoffset, null | 最後一次嘗試下載的時間 |

**MessageContentBlobs**（1:1 對 MessageContents，ON DELETE CASCADE）

| 欄位 | 型別 | 說明 |
|---|---|---|
| MessageContentId | bigint PK/FK | 主鍵同時是外鍵。SQLite 上必須是 rowid 別名（`INTEGER`），`SqliteBlob` 靠 rowid 開啟 blob 做增量串流 |
| Content | varbinary(max) | 原始檔案內容；加密開啟時以 1MB 為單位分塊加密存放（保留 Range 續傳能力，見 [docs/ENCRYPTION.md](docs/ENCRYPTION.md)） |

尚未下載完成的內容**沒有這一列**（不是 `Content` 為 null）；下載失敗時
`DbContentWorkSource.FailAsync` 會把列刪掉，不留殘骸。blob 獨立一表的理由見「設計決策備忘」。

**Groups** / **GroupMembers**：收錄端背景快取的群組名稱、成員顯示名稱與頭貼（7 天 TTL，來源是 LINE 的 group summary / member profile API），檢視端用來把 GroupId/UserId 轉成人看得懂的名稱。快取失敗時 fallback 顯示原始 ID；`ProfileCache:FailureRetryAfter`（預設 10 分鐘）冷卻期內失敗不會重複呼叫 LINE API。刷新寫入時名稱為空不覆寫既有值、`PictureUrl` 為空則刪掉圖檔並清中繼欄位；「有來源網址但圖檔尚未成功下載」視為過期（不看舊圖還在不在），由背景補刷（`ProfileCache:BackfillIntervalMinutes`）週期性撿回。`Groups.MemberCount`（`int`, null）存 LINE group members count API 回傳的群組真實人數，與 group summary 同一次刷新取得；為 null（尚未抓取或抓取失敗）時側欄改用已快取的發言成員數。加密開啟時群組名稱/顯示名稱/頭貼 URL 同樣走 `ENC2:` 整值加密。檢視端也會寫這張表：`Groups.LastMessageId` 指向的訊息若被保留期清除刪掉，`GroupsController.RecoverDriftedLastMessageAsync` 會即時查回目前真正的最後一則並修正這一列（見 `docs/DEPLOYMENT-GUIDE.md` 的 Viewer 帳號權限說明）。

兩張表的頭貼快取欄位相同（來源 URL 與圖檔本體都存，理由見「設計決策備忘」）：

| 欄位 | 型別 | 說明 |
|---|---|---|
| PictureUrl | nvarchar(max), null | LINE 端的來源位址，不會直接送給前端 |
| PictureContentType | nvarchar(max), null | MIME 型別（例如 image/jpeg） |
| PictureFetchedUrl | nvarchar(max), null | 下載當時的來源 URL（用於判斷 LINE 頭貼是否更新）。圖檔永久拿不到（超過 2MB 上限、404）時也會寫入網址但沒有對應圖檔，代表「試過了，別再重試」 |
| PictureUpdatedAt | datetimeoffset, null | 圖檔下載完成時間 |

圖檔本體各自存在 **GroupPictures**（`GroupId` PK/FK）與 **GroupMemberPictures**（`GroupId`+`UserId` PK/FK）
兩張子表的 `Content` 欄位，皆 ON DELETE CASCADE，加密開啟時走 `ChunkedBlobCipher` 分塊加密。
沒有頭貼時是**沒有子列**，不是 `Content` 為 null。

**ViewerSettings**（單列，Id 固定為 1）：除既有的名稱顯示模式外，新增 `RetentionDays`（保留天數，預設 1095＝3 年，`RetentionCleanupService` 每次執行讀取）與 `MaskNationalId`/`MaskMobilePhone`/`MaskLandline`（預設全開）/`MaskNhiCard`（台灣個資自動遮蔽四開關；`MaskNhiCard` 預設關閉——12 碼純數字的偵測規則跟宅配貨運單號格式相同，開啟前請先確認群組內容性質）。

**ViewerRules** + **ViewerRuleGroups**：檢視端的五種規則共用這兩張表，`Kind` 欄位（`ViewerRuleKind`）決定種類。關鍵字類用 `Keyword`、人員類用 `UserId`，另一個為 null；`ApplyToAllGroups=false` 時由 `ViewerRuleGroups` 決定適用範圍（CASCADE 於 `ViewerRules`，並有 `Kind` 索引）。與 `MaskKeywordGroups` 一樣**只有裸 GroupId、沒有指向 `Groups` 的外鍵**，所以刪除群組時由 `GroupDeletionService` 清理：先刪該群組的範圍列，再刪掉「非全部群組且範圍已空」的規則（那種規則已經不會命中任何東西），全站規則不受影響。

**MaskKeywords** + **MaskKeywordGroups**／**UserAliases**／**AnonymousIdentities**：檢視端寫入的顯示設定（含上面的 ViewerSettings）。`AnonymousIdentities`（GroupId+UserId 複合主鍵）是 `NameDisplayMode.Anonymous` 的代號永久指派表，跟其他幾張不同的地方是使用者不直接編輯——由 `GET /api/groups/{groupId}/messages` 第一次遇到某成員時自動指派並寫入。Web 專案實際會寫入的表不只這幾張，下面兩段的 `HostHeartbeats`（所有模式都跑）與上面的 `Groups`（保留期清除後的自癒路徑）也是。

**HostHeartbeats**（`Role`+`MachineName` 複合主鍵，每台主機一列，`upsert` 不成長）：`HeartbeatService` 每 `Heartbeat:IntervalSeconds` 秒更新自己那列，記錄 `LastSeenAt`、`OutboxPending`／`OutboxOldestAgeSeconds`（只有收 webhook 的主機才有值，其餘固定 `null`）、`EncryptionKeyFingerprint`（`FieldCipher.KeyId`，未啟用加密固定 `null`）、`Channel`（這一列是 `Push` 還是 `Pull` 進來的，舊資料為 `null` 顯示未知）、`ProxyReachable`／`ProxyProcessStartedAt`（`Line:OutboundVia=EdgeProxy` 的主機每次心跳順帶探測 proxy 的可達性與其行程啟動時間，探測結果快取 60 秒；沒用 EdgeProxy 的主機固定 `null`）。Edge 沒有本機資料庫，靠 `POST /api/ingest/heartbeat` 端點請 Core 代寫（見 `IHeartbeatReporter` 的兩種實作）。設定頁「主機狀態」區塊讀這張表，並提供手動移除退役主機那一列的入口（不做自動清除）。

這些表的欄位是各部署角色的主機間（以及未來其他消費端）的共用契約，異動需評估相容性。

## 資料庫初始化

Migrations 放在 `MessageService.Data`，**每個 provider 一套獨立的 migrations 集合**
（`Data/Migrations/Sqlite/`、`Data/Migrations/SqlServer/`）——`MessageDbContext` 有兩個空殼
衍生類別 `SqliteMessageDbContext`／`SqlServerMessageDbContext`，純粹讓 EF 的 migrations 工具
能區分兩套集合，模型建構邏輯完全共用不重複。

程式啟動時（`Database:AutoMigrate` 預設 `true`）自動呼叫 `Database.Migrate()`，兩個 provider
都適用，不需要手動跑指令：

- **既有的 SQLite 檔案**（`EnsureCreated()` 時代建立、沒有 migrations 歷史的舊 `messages.db`）：
  `LegacySqliteBaseliner` 會偵測到「有資料表但沒有 `__EFMigrationsHistory`」，一次性補齊
  幾批分屬不同時期新增、只跑過部分手動 schema 升級的欄位／表（含 `StickerId`／`PackageId`／
  `AnonymousIdentities`），再標記為已套用到 baseline，之後 `Database.Migrate()`
  接手處理更新的 migrations——**既有部署升級不需要手動刪檔重建**。
- **全新的 SQLite 檔案**：`Database.Migrate()` 直接從頭建表。
- **SQL Server**：正式環境若不想在伺服器上安裝 SDK 執行 `dotnet ef`，把 `AutoMigrate` 留
  預設值 `true` 讓應用程式自己跑；想手動控制的話：

  ```bash
  ASPNETCORE_ENVIRONMENT=Production dotnet ef database update --project MessageService.Data --context SqlServerMessageDbContext --startup-project MessageService.Web
  ```

多實例（同機多站台，或未來多 worker）同時啟動時，`Database.Migrate()` 前會取一個具名
mutex，避免兩邊同時建 `__EFMigrationsHistory` 互相打架。**這把鎖只跨行程、不跨機器**：
多台主機直連同一顆資料庫時（三台拓撲），請只讓 Core 開 `Database:AutoMigrate`、Viewer 設
`false`。同機兩站台若集區身分不同而拿不到鎖，該站台會跳過 migration（不做無鎖硬跑）；
若此時真有待套用的 migration 會直接啟動失敗，而不是帶著舊 schema 服務——詳見
[docs/DEPLOYMENT-GUIDE.md](docs/DEPLOYMENT-GUIDE.md)。

> 改了 `MessageDbContext` 的模型之後，要對**兩個 provider 都**跑
> `dotnet ef migrations add <Name> --context SqliteMessageDbContext` 與
> `--context SqlServerMessageDbContext`——`MessageDbMigrationsConsistencyTests` 會在只改了
> 一邊時紅燈提醒，不用等到真的部署到某個 provider 才發現漏了一邊。

## 設計決策備忘

- **外部圖檔一律由連得到外網的主機下載後存 DB，前端只走自家 API**：拆機拓撲下檢視端可能完全沒有對外網路；這也讓去識別化模式能真正生效，因為圖檔不由瀏覽器直接向 LINE 索取。
- **圖片/影片/語音/檔案存 DB（varbinary）而非磁碟**：檢視端只要連 DB 就能讀到；保留期清除靠 CASCADE 一次帶走，不會產生孤兒檔案。代價是 DB 容量成長快，若量大屆時再評估 FILESTREAM 或磁碟存放（內容獨立一表已為搬遷留好最小改動面）
- **blob 各自獨立一表（`MessageContentBlobs`／`GroupPictures`／`GroupMemberPictures`），不掛在父實體上**：父表預設就是輕的，任何查詢忘記投影都不會把幾百 MB 的檔案拖進記憶體；要 blob 的路徑必須明確查子表。查詢與寫入規則見 [CLAUDE.md](CLAUDE.md) 的「資料層規則」，取捨過程見 [docs/history/2026-08-16_REVIEW-FEEDBACK-6-PLAN.md](docs/history/2026-08-16_REVIEW-FEEDBACK-6-PLAN.md)
- **webhook 除了「outbox 寫不進去」以外一律回 200**（簽章合法後）：回非 2xx 會讓 LINE 重送並可能判定 webhook 失效，所以 JSON 解析失敗、個別事件處理失敗都只記 log 並回 200（畸形 payload 重送也不會變好）。唯一的例外是寫本機 outbox 本身失敗（磁碟滿、檔案鎖住、DB 損毀）——那是唯一會真的把訊息弄丟的情況，改回 500 讓 LINE 的 redelivery 接手，重送造成的重複由 `WebhookEventId` 唯一索引擋掉。**前提是 LINE Developers Console 要開啟 webhook redelivery**（預設關閉，見 [docs/LINE-BOT-SETUP.md](docs/LINE-BOT-SETUP.md)）；沒開的話回 500 等於直接放棄那則事件
- **webhook 收進來後只寫本機 outbox，不直接碰資料庫**：落地（含防重送）延後到背景排空時才做，webhook 回應時間因此跟資料庫是否可用完全脫鉤，短暫斷線不會掉訊息；這也是收錄端支援網段分離部署（`Deployment:Mode`）的基礎，詳見 [docs/DEPLOYMENT-MODES.md](docs/DEPLOYMENT-MODES.md)
- **下載走背景佇列**：影片/語音要等 LINE 轉檔、檔案可達數百 MB，不能在 webhook 請求內同步處理；服務重啟會自動撈回殘留的 Pending 接續下載
- **群組/成員名稱背景快取**：同樣不在 webhook 請求內同步呼叫 LINE profile API，避免拖慢 webhook 回應
- **SQLite 的 DateTimeOffset 限制**：SQLite 只支援相等比較，`<`/`>` 無法轉譯。`MessageDbContext` 在 SQLite 環境對需要範圍比較的 `DateTimeOffset` 欄位（`EventTimestamp`、`Groups`/`GroupMembers` 的 `UpdatedAt`）套 `DateTimeOffsetToBinaryConverter`；SQL Server 維持原生 `datetimeoffset`（保持型別對其他工具可讀）
- **BackgroundService 例外一律就地捕捉**：.NET 6+ 預設未捕捉例外會停掉整個 host，清除或下載失敗只能記 log 等下輪，不能讓服務跟著死
- **檢視端沒有登入機制**：IP 白名單是最低防護，空白名單視為全拒。檢視端含**不可逆的刪除端點**（刪群組／刪歷史訊息），白名單失守的後果不只是資料被讀走，還可能被刪除；刪除操作會記一則含來源 IP 的 Warning log，那是唯一的稽核線索
- **檢視端 DbContext 不設全域 NoTracking**：設定需要寫入，只在真正唯讀的查詢路徑個別加 `.AsNoTracking()`（見上方「資料庫存取」）
- **`ViewerSettings.Id` 是固定值而非資料庫產生**（`ValueGeneratedNever`）：這是單列設定，Id 恆為 1。留成 SQL Server identity 的話，程式碼補建這列時帶著 Id=1 會撞上 `IDENTITY_INSERT` 關閉而失敗
- **往前翻頁一定要能前進**：純粹「以游標時間往前 N 天」開窗，遇到比視窗還長的沉寂期會永遠回空、游標不動，按鈕看起來可按卻沒反應。API 因此會在視窗落空時把視窗錨定到下一則更早訊息
- **outbox 暫時性失敗永遠重試，不設死信門檻**：webhook 落地失敗如果重試幾次就放棄，等於默默掉訊息且不易察覺；改成指數退避（`BaseRetryDelaySeconds`×2^(N-1)，封頂 `MaxRetryDelaySeconds`）無限重試，只有 `PermanentIngestException`（payload 本身格式不合、重試也不會成功的情況）才第一次遇到就死信。`OutboxForwarderService` 每小時記一次目前死信筆數，供人工排查
- **加密的 EF 模型快取鍵含 `EncryptionEnabled`**：EF Core 預設的 `IModelCacheKeyFactory` 只用 DbContext 的 CLR 型別當快取鍵，不看建構子帶進來的 `FieldCipher` 狀態，會讓同一支程式裡第一個建立的 `MessageDbContext` 實例決定「加密轉換器要不要套用」給後續所有實例。`MessageDbContext` 自訂了 `IModelCacheKeyFactory`，把 `EncryptionEnabled` 一併納入快取鍵
- **PII 正規表示式用環視斷言取代 `\b`**：四組個資 regex 用 `(?<!\d)`/`(?<![A-Za-z0-9])`/`(?!\d)`，不用 `\b`——.NET regex 的 `\b` 以 `\w` 邊界判斷，中日韓文字本身算 `\w`，會導致「身分證字號A123456789」這種中文緊貼英數字元的情況比對失敗
- **內容端點只信任白名單 MIME type 內嵌顯示**：只有白名單內的圖片/影片/音訊型別才用原始 `Content-Type` 顯示，其餘一律 `application/octet-stream` + `nosniff`，防止偽裝檔案觸發儲存型 XSS

## 日誌（NLog）

NLog 輸出到 Console 與**執行檔目錄下的 `logs/messageservice-{日期}.log`**（每日一檔，保留 30 天）。`Microsoft.*` 的雜訊只留 Warning 以上。日誌路徑用 NLog 的 `${basedir}` 變數錨定在執行檔目錄，不是行程當下的工作目錄——用 IIS/Windows 服務等非互動方式啟動時，工作目錄未必等於執行檔所在目錄，寫死相對路徑會讓 log 檔案憑空跑到別的地方（甚至因為沒有寫入權限而整個 NLog 靜默失敗）。

- **收錄端**：收到並存檔的每則訊息（型別/群組/是否排入下載）、內容下載完成（大小/MIME）、下載重試與最終失敗、影片/語音轉檔失敗、重掃補跑與租約逾期回收的數量、保留期清除筆數與下次排程時間、貼圖內容回填筆數、簽章驗證拒絕
  - 保留期清除若印出 `Deleted N orphaned MessageContentBlob(s)` 的 Warning，代表有 blob 子列
    失去父列——正常情況（兩層 FK cascade 有作用）這裡永遠是 0，出現非 0 要查 cascade 是否失效
- **檢視端**：IP 白名單放行/拒絕的來源

## 測試

```bash
dotnet test
node --test MessageService.Web.Tests/ClientScripts/rules.test.js
```

`wwwroot/js/rules.js`（五種檢視規則的比對與合併邏輯，瀏覽器與 Node 共用同一份）另有 Node 測試，
改動它必須同時跑；注意事項見 [CLAUDE.md](CLAUDE.md)。

只有一個測試專案 `MessageService.Web.Tests`，依收錄／檢視兩塊職責分兩段列：

- **收錄相關**：webhook 事件解析（五種型別分流含 audio、過濾規則）、outbox 落地（`DirectIngestSink` 的防重送——`WebhookEventId` 唯一索引、撞鍵與暫時性儲存失敗以回查分辨〔前者當重複成功、後者拋回 outbox 重試不掉訊息〕、change tracker 不污染同批後續、各型別存檔行為、重複情境也正確回傳既有 ContentId、側欄 Groups.LastMessageId／LastMessageAt 追蹤）、outbox 批次排空（到期判斷、批次上限、指數退避與封頂、批次中途暫時性失敗整批重試、僅 `PermanentIngestException` 那一筆立即死信其餘照常、成功後依 IngestSideEffects 決定要不要入列本機佇列、每小時死信計數記錄）、outbox schema 升級（既有 outbox.db 補欄位不動既有資料、啟用 WAL、新舊 schema 皆冪等）、部署角色（能力推導單元測試＋真實 host 整合驗證：四種角色的路由閘門、Edge／Core 啟動驗證缺漏擋下、OutboundHere 與 ChannelAccessToken 的啟動驗證、ingest API 認證〔缺金鑰 404／錯金鑰 401／IP 不在白名單 403／正確金鑰經真實 DirectIngestSink 寫入並確認去重〕、content-work 與 profiles 端點的真實 HTTP 生命週期、批次端點）、`HttpIngestSink`（狀態碼分流：2xx 成功並解析回應帶出 ContentId、400 永久失敗、其餘與連線層錯誤皆可重試；批次端點 404 時自動退回逐筆模式）、`IContentWorkSource`／`IProfileStore` 兩套實作、Null 佇列（入列後 ReadAllAsync 永不產出）、`IngestSideEffects`（依 ContentId 有無決定要不要入列、Null 佇列搭配無錯誤）、**兩套 IIngestSink 落地路徑的等價性測試**（同一批 envelope 分別走 DirectIngestSink 與 HttpIngestSink→真實 Core 模式 host，斷言產生的 GroupMessages／MessageContents 完全相同，含重複送出時兩邊都回傳同一個 ContentId、批次落地路徑也逐欄位比對）、背景下載（成功/轉檔延遲重排/轉檔輪詢上限/重試耗盡/啟動接續/**週期重掃**〔間隔到期再查、間隔 0 只查一次、某輪例外不中斷〕/**多 worker 並行下載**〔gate 機制證明同時有多筆在下載〕/**轉檔中的影片不擋住排在後面的圖片**〔並發回歸測試〕/**Failed 重試視窗**〔超過 `FailedRetryWindowDays` 或 `MaxFailedRetries` 不再撿回〕）、`LineContentClient`（狀態碼分流、失敗時不洩漏連線）、`DbContentWorkSource`（SQLite 的 `zeroblob`/`SqliteBlob` 分塊寫入路徑、寫入長度與宣稱長度不符時拒絕標成 Completed）、群組/成員名稱快取（新增/過期更新/API 失敗 fallback/失敗冷卻期內不重複呼叫/缺圖判定為過期與永久失敗分流/名稱為空不覆寫/移除頭貼刪圖/背景補刷候選挑選〔群組配額、略過看不見的群組、換頭貼但舊圖仍在〕/Edge 推送失敗記冷卻/舊版 Core 缺 `profiles/stale` 端點時退為無候選/過大圖片歸永久失敗與 HttpClient 逾時歸暫時失敗/成員數抓取與回退）、保留期清除（DB 讀取保留天數、分批刪除、含 CASCADE 驗證、清除後重算 Groups 側欄指標）、`LegacySqliteBaseliner`（既有 SQLite 檔案橋接到 migrations baseline，含「橋接後 Migrate() 跟全新 Migrate() 逐欄位等價」的關鍵測試）、兩個 provider 的 migrations 一致性守門測試、Controller 整合測試（401/200/畸形 body 仍 200 但 outbox 寫入失敗回 500、webhook 經真實 outbox＋背景排空落地資料庫）、加密（`FieldCipher` 整值加解密/`ENC2:` 前綴帶 key id、keyId 不符時原樣回傳/`ENC1:` 舊格式與舊明文混讀、`ChunkedBlobCipher`/`ChunkedEncryptingStream` 分塊格式與邊界情況、`MessageDbContext` 不同 `FieldCipher` 狀態間的模型快取隔離）
- **部署與診斷**：部署模式後綴檔判別（恰一份/衝突/與鍵不一致擋啟動/未知後綴忽略）、記憶體環形緩衝與 `/proxy-admin/errors`、`/edge-admin` 三分頁（設定表單行為不變、錯誤排查三區塊、四網域連線測試含 EdgeProxy 拓撲的 host 標示、每列的實際請求網址與解析 IP、失敗寫 log、表單 action 與轉址帶 `PathBase` 前綴）、outbound 失敗分類器（401/403/DNS/路由不可達/逾時/取消逐類）、outbound 目標 DNS 解析（TTL 快取、失敗也快取、IPv4 排前）、outbound 失敗 log 帶目標（webhook 轉發/心跳/outbox 推送帶網址，LINE 轉發另帶 IP）、空 token 守門與節流、Null 佇列首次丟棄警告、proxy 設定熱讀
- **檢視相關**：Groups/Messages API（分頁游標、hasMore、空視窗仍回 latestId、沉寂期長於視窗仍能翻頁、遮蔽套用、視窗上限 500 筆與 `Truncated` 旗標、`aroundId` 雙段查詢〔錨點在群組最舊訊息時另一側不借用未用完額度、兩側都不足半窗不截斷〕、側欄未讀數〔依 POST body 基準計數、上限 100、缺 body 視為 0、值型別錯誤回 400〕、側欄 Groups 指標漂移回退並順手修正、`profileResolved` 旗標在四種顯示模式與圖檔待下載時的語意、成員解析端點〔形狀、上限 200、與訊息 DTO 解析一致、匿名不洩真名、未知 id 不指派代號〕、群組照片不受顯示模式閘門而成員頭貼受限、空圖檔 404、304 帶 ETag）、訊息搜尋（文字/名稱各自 50 筆配額獨立生效）、內容串流（200/206/304/416/malformed Range、無 Range 直讀、XSS 白名單 MIME 判定、RFC5987 檔名編碼、ETag 產生與 `If-None-Match` 命中）、Settings API（CRUD、群組範圍替換、單列設定被刪後補建、保留天數驗證範圍、PII 遮蔽開關讀寫）、`/api/users`（Anonymous 模式回代號不觸發新指派、其他模式回真實姓名）、`MaskingService`/`MaskingRuleSet`（含名稱遮蔽邊界情況、四種台灣個資 regex 含 CJK 緊鄰英數字元的真實場景）、IP 白名單 middleware（允許/拒絕/空白名單/CIDR，檢視端與 ingest 端各自獨立設定）、加密端到端（開啟加密後整個請求生命週期的文字與 blob 加解密、Range 請求跨分塊邊界）

測試都使用 SQLite（in-memory 或暫存檔），Web 端整合測試用 `IStartupFilter` 在 TestServer 補一個固定來源 IP（TestServer 的請求沒有真正 TCP 連線，`Connection.RemoteIpAddress` 預設是 null）。
