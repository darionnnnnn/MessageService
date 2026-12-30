# SETUP-1 規劃：LINE 規格對齊、設定參數簡化、可增刪分層與 nginx 前端

> 狀態：**第二版，依使用者 2026-12-30 定案改寫**。尚未實作任何程式碼。
> 基準：`master`＝`dev`＝`9d5b508`。工作分支 `feature/setup-1`。
> 合併紀律：本輪**只有使用者明說合併才合併**，完工後停在本分支等指示。
> 附件：[SETUP-1-nginx/](SETUP-1-nginx/)（已在 Windows 實測的 nginx 樣板）。

## 結論摘要

1. **LINE**：現用的端點、網域、token、流量限制都不用改。要補的是「收回」「編輯」兩種事件，以及已經走不通的 channel 建立教學。
2. **設定參數**：樣板從 39 個鍵減到 **16 個**。但**真正要填的值已接近下限**：單機 3 個、兩台 7 個都減不下去，
   因為剩下的全是金鑰、主機位址與白名單。能再省的是較複雜的組合，最多 16 → 13 個。
3. **分層**：nginx、EdgeProxy、Edge、Core、Viewer 都能增減，程式幾乎不用改。要補的是正確的切換步驟，現行步驟照做有機會讓訊息卡住。
4. **nginx**：Windows 版可行，已在 Windows 11 虛擬機實測。每一層是一行開關，預設只收 webhook。
5. **先修的問題**：三個會讓訊息安靜消失或卡住的缺陷（A4～A6），都已在 IIS 上重現。

## 定案紀錄

| 題目 | 定案 |
|---|---|
| nginx 位置 | 放在最前面；維持原設計，每一層都可依需求增減。`EdgeProxy` 保留 |
| nginx 主機 | Windows 版。樣板結構保留日後 Docker／Linux 的可能，本輪不做 |
| 收回的訊息 | 保留原文，改灰字，後面加「(已刪除)」 |
| 簡化範圍 | 部署仍走 IIS 服務，不做安裝指令稿、zip、網頁精靈。重點是設定參數 |
| 測試環境 | UTM 的 Windows 虛擬機 |
| 合併 | `dev` 已先併入 `master` 一版；本輪等使用者指示 |

### 尚待使用者確認

| # | 問題 | 暫定作法 |
|---|---|---|
| P1 | 編輯過的訊息怎麼顯示？ | 覆蓋成新內容，後面加「(已編輯)」。與收回共用同一條管線，不要的話只拿掉一個分支 |
| P2 | 有站台在用 SQL Server 嗎？ | 當作有。測試機是 ARM 版 Windows，SQL Server 不支援，**這條路徑目前無法實測** |

## 批次總覽

| 批次 | 內容 | 規模 | 相依 |
|---|---|---|---|
| A | 必修缺陷（7 項） | 小～中 | 無，可先動工 |
| B | 文件校正 | 小 | 與 C、D 的文件一起定稿 |
| C | 設定參數簡化（6 項） | 中 | A7 先做，否則改好的錯誤訊息在 IIS 上看不到 |
| D | 可增刪分層與 nginx | 中（以設定與文件為主） | A4、A6、C2、C3 |
| E | LINE 收回與編輯 | 大（7 段，含資料庫 migration） | A3 |

順序：**A → C → D → B → E**。E 可以獨立成下一輪。
委派模型：E 與 A4～A6 用 Sonnet；樣板、文件、鍵清單測試用 Haiku。主代理逐段重跑驗收。

---

## 一、LINE 開發者文件核對

| 項目 | 結果 | 說明 | 處置 |
|---|---|---|---|
| 端點、網域、long-lived token、流量限制、驗簽 | ✅ 不用改 | `LineContentClient.cs:28,50`、`LineProfileClient.cs:55,82,113`、`LineWebhookController.cs:21-32` | — |
| 建立 channel 的步驟 | ❌ 走不通 | 2024-09-04 起要先建官方帳號，再到 OA Manager 啟用 | B1 |
| 收回事件 `unsend` | ⚠️ 被丟棄 | `WebhookEventHandler.cs:27` | E |
| 編輯事件 `messageEdited` | ⚠️ 被丟棄 | 2026-08-12 新增，僅群組文字訊息；message ID 與原訊息相同 | E |
| 影音轉檔查詢失敗 | ❌ 卡住 | 回 410 時永遠停在 `Pending`（已實測） | A3 |
| 下載回 202（尚未備妥） | ❌ 誤判成功 | 官方：202 時拿不到內容。`LineContentClient.cs:31` 只看是不是 2xx | A3 |
| LINE 只等 2 秒 | ❌ 會掉訊息 | IIS 冷啟動約 7 秒，期間的訊息會遺失（已實測） | A4 |
| webhook 重送 | ⚠️ 預設關閉 | 2026-10 到 12 月有三次影響 webhook 的平台故障 | B3 |
| 「沒加好友就抓不到名稱」 | ❌ 敘述錯誤 | 群組成員 profile 不需要加好友 | B2 |
| 一個群組只能有一個官方帳號 | ⚠️ 文件缺 | | B2 |

---

## 二、設定參數盤點

### 樣板裡的鍵：39 → 16

自訂鍵共 64 個。分成主表 18 個（必填或特定組合才填）與進階 46 個（有合理預設，移到參考文件）。

| 樣板 | 現在 | 本輪後 | 留下的鍵 |
|---|---|---|---|
| AllInOne | 9 | 3 | `Line:ChannelSecret`、`Line:ChannelAccessToken`、`Viewer:AllowedClientIps` |
| Edge | 11 | 5 | `Deployment:Mode`（預填，防呆）、兩把 LINE 金鑰、`Ingest:BaseUrl`、`Ingest:ApiKey` |
| Core | 8 | 3 | `Ingest:ApiKey`、`Ingest:AllowedClientIps`、`Viewer:AllowedClientIps` |
| Viewer | 7 | 4 | `ConnectionStrings:SqlServer`、`Viewer:AllowedClientIps`、`Database:Provider` 與 `AutoMigrate`（預填，防呆） |
| EdgeProxy | 4 | 1 | `EdgeProxy:TargetBaseUrl` |

### 使用者真正要填的值

跨主機重複的各算一次，預填的不算。

| 組合 | 現在 | 本輪後 |
|---|---|---|
| AllInOne | 3 | 3 |
| AllInOne＋EdgeProxy | 4 | 4 |
| AllInOne＋Viewer | 6 | 6（少 `Viewer:Enabled`，多 `Database:SqliteFallback=false`，見 D5） |
| Edge＋Core | 7 | 7 |
| Edge＋Core＋EdgeProxy | 8 | 8 |
| Edge＋Core＋Viewer | 10 | **9** |
| Edge＋Core＋Viewer＋EdgeProxy | 11 | **10** |

| 另外加上 | 現在 | 本輪後 |
|---|---|---|
| LINE 對外請求走 EdgeProxy | ＋3 | **＋2** |
| 檢視端放在 nginx 後面（每台） | ＋2 | **＋1** |
| nginx 只放在 webhook 前面 | 0 | 0 |

最複雜的例子（四個角色全上、對外走代理、檢視端在 nginx 後面）是 16 → 13。

### nginx 自己要填的值

| 開啟的層 | 值 |
|---|---|
| 收 webhook | 2：網域、後端位址 |
| ＋LINE 對外請求（直接連 LINE） | ＋2：Edge 的 IP、DNS 伺服器 |
| ＋LINE 對外請求（經 EdgeProxy） | ＋2：Edge 的 IP、EdgeProxy 位址 |
| ＋檢視端 | ＋2：後端位址、使用者網段 |
| 後端位址填網域名稱而不是 IP | ＋1：DNS 伺服器（前面已填就不用） |

全部集中在 `site.conf` 一個檔案。憑證用固定檔名，照著放就不用改路徑。
經 EdgeProxy 時，那台的 `EdgeProxy:AllowedClientIps` 要填 nginx 的 IP。

### 評估過但不做的簡化

| 作法 | 不做的原因 |
|---|---|
| 白名單給預設值（例如「內網」） | 放寬安全預設；放在代理後面時會變成全開 |
| 從網址推算對方的來源 IP | 遇到 NAT、多網卡就是猜，而且會自動放行 |
| `Ingest:BaseUrl` 留空就當成拉取模式 | 漏填時訊息會安靜地堆在 Edge |
| 有加密金鑰就自動啟用加密 | 只省 1 個值，但金鑰遺失時資料救不回來 |
| Edge 與 Core 用一組「配對字串」 | 只省 1 個值，還需要一個安全產生它的地方 |
| 新增「拓撲」設定區段 | 同一件事兩種寫法，要多一套衝突規則 |
| Viewer 的兩個防呆鍵改由程式判斷 | 要填的值沒有變少，卻會改變既有站台的行為 |

---

## 批次 A：必修缺陷

### A1. 機密設定檔不進版控、不進成品

**現況（已實測）**：`.gitignore:24` 與 `MessageService.Web.csproj:34` 只排除無後綴的 `appsettings.Production.json`。
實際使用的 `appsettings.Production.<模式>.json` 與 `Db/edge-settings.dat` 都沒被 git 忽略，後綴設定檔還會被打包進成品。
版控歷史裡沒有發現填過的真實金鑰。

**定案**
- 忽略 `MessageService.Web/` 底下的 `appsettings.Production*.json` 與 `Db/`；`deploy/` 樣板維持受版控。
- csproj 以萬用字元排除上述檔案，`appsettings.Development.json` 也不進成品，其中的個人絕對路徑改為相對路徑。

**會受影響的人**：把後綴檔放在專案目錄、靠 publish 帶到主機的人。覆蓋式發佈不會刪掉主機上既有的檔案；
全新主機會啟動失敗，原因由 A7 寫進 log。文件要寫明。

**驗收**：`git check-ignore` 對五種後綴檔與 `edge-settings.dat` 命中、對 `deploy/` 樣板不命中；放一份後綴檔再 publish，成品裡找不到。

### A2. 有弱點的相依套件

`System.Security.Cryptography.Pkcs 9.0.4` 有 High（GHSA-846f-f764-76mx）與 Moderate（GHSA-2fmv-rv2c-59x7），
由 EF Core SqlServer 10.0.10 間接帶入。先看上游修補版是否已換掉，沒有就直接指定修補版。

**驗收**：`dotnet list package --vulnerable --include-transitive` 零命中，測試全綠。

### A3. 失效的媒體不再卡住

**現況**
- 影音要先查轉檔狀態，這一步的錯誤在重試保護之外（`ContentDownloadService.cs:187`）。訊息被收回後 LINE 回 410，
  內容就**永遠停在「下載中」**，每 15 分鐘白查一次（已實測）。
- 下載時 LINE 若回 202（尚未備妥），程式會當成功，把那份回應當成媒體內容存起來（`LineContentClient.cs:31`，讀碼判定）。

**定案**

| 回應 | 查轉檔狀態 | 下載內容 |
|---|---|---|
| 410（官方：已收回） | **標為失敗** | 當輪立刻停止，不再連試 3 次 |
| 202 | 不適用 | **當作還沒拿到**，走既有重試 |
| 其他錯誤（401、404、429、5xx、連線失敗） | **維持現況**：保持待下載，下次重掃再試 | 維持現況：計入失敗次數 |

- 只認 410，因為 nginx 與 `EdgeProxy` 自己不會產生它。404 不算失效：代理網址少寫一段路徑也是回 404。
- 標為失敗後仍照既有上限（10 次）重掃，不新增「永久失敗」狀態。好處是 Edge 與 Core 之間的協定不用改，可以分開升級。
- 查轉檔時的暫時性錯誤不計次，token 或代理修好後能自動恢復。

**驗收**：每格各一例；轉檔查詢 401 後換成正確 token 會恢復下載；拆機的推送與拉取模式各驗一次 410。

### A4. LINE 逾時斷線時不掉訊息

**現況（已實測，IIS，對方等 2 秒就斷線）**

| 情境 | 存入 |
|---|---|
| 原版，冷啟動中直連 | **0／5** |
| 原版，前面加 nginx（預設設定） | 0／2 |
| 原版，前面加 nginx 並開 `proxy_ignore_client_abort` | 2／2 |
| 修改後，冷啟動中直連 | **3／3** |
| 修改後，經 `EdgeProxy`，後端停頓 3 秒（macOS） | 5／5 |

冷啟動是真實情境：集區回收、更新或重開機後的第一個請求要等約 7 秒。
原因是讀內文、寫入與轉發都用了請求本身的取消訊號，LINE 一斷線就一起取消；
`CancelledRequestMiddleware` 又把它當成正常取消吞掉，**log 完全沒有痕跡**。
LINE 官方只說 2 秒沒回算逾時，沒說會不會同時切斷連線，「會斷線」是推定。

**定案**
- `LineWebhookController`：讀內文與 `HandleAsync` 不使用請求的取消訊號。
- `EdgeProxyForwarderMiddleware.cs:70,91`：同樣處理，逾時改由既有的 `TimeoutSeconds` 控制。內文大小上限維持。
- webhook 路徑上的取消記 Warning；其他路徑維持靜默（瀏覽器換頁屬正常）。

**驗收**：IIS 冷啟動加 2 秒斷線，直連與經 `EdgeProxy` 各 3／3；瀏覽器取消請求不產生 Warning。

### A5. 單機誤設拉取模式，訊息安靜地不落地

**現況（已在 IIS 重現）**：AllInOne 設了 `Ingest:Channel=Pull` 之後，webhook 照回 200，訊息停在本機暫存佇列，**永遠不會出現**。
啟動 log 還寫著這個設定「不會有任何效果」。把兩台併回一台時很容易把這個鍵帶過去。

**定案**：佇列轉發服務改成「角色是 Edge **而且** 是拉取模式」才不註冊
（`MessageServiceCoreServiceCollectionExtensions.cs:425`）。

**驗收**：AllInOne＋Pull 訊息會落地；Edge＋Pull 維持不主動推送；既有訊息在升級後自動補送。

### A6. 切換角色後，殘留的訊息沒人送

**現況（已在 IIS 重現）**：AllInOne 改成 Core 時，若佇列裡還有未送出的訊息，Core 不會處理它們。改回 AllInOne 才會送出。
`DEPLOYMENT-GUIDE.md:617` 寫「排空完才停用」，但切換後已經沒有服務會去排空。

**定案**（暫定）：Core 啟動時若發現本機佇列有未送項目，就照常註冊轉發服務把它送完，並記一則 Warning 寫明筆數。
Viewer 不負責寫入資料，只記 Error 並指出處理方式。沒有殘留時行為不變。

批次 E 完成後，「未送項目」要同時計算收回與編輯的佇列（E4）。

**驗收**：殘留 1 筆時切成 Core，訊息會落地；佇列檔不存在、存在但為空、只有死信三種情況都不啟動轉發。

### A7. 啟動失敗的原因寫進 log 檔

**現況（已在 IIS 實測）**：漏填金鑰時畫面是 500.30，`logs/` 的檔案是 **0 位元組**，原因只在 Windows 事件檢視器。

**定案**：啟動流程最外層攔截例外，寫入 `logs/` 後原樣拋出。`dotnet ef` 刻意中止主機的 `HostAbortedException` 不記。

**驗收**：不填金鑰啟動，log 檔含「需要設定 Line:ChannelSecret」，行程仍以失敗結束。

---

## 批次 B：文件校正

| # | 內容 | 位置 |
|---|---|---|
| B1 | 建立 channel 改寫：註冊 Business ID → 建官方帳號 → OA Manager 啟用 Messaging API 並選 Provider（**選定後不能改**）→ 回 Console | `LINE-BOT-SETUP.md:31-50`、`DEPLOYMENT-GUIDE.md:74`、`README.md:141` |
| B2 | 更正好友敘述；補「一個群組只能有一個官方帳號」「多人聊天室不收」 | `README.md:303`、`LINE-BOT-SETUP.md:192,229,280-286,304` |
| B3 | 重送開關移入必做；補「要先開 Error statistics aggregation 才查得到 webhook 錯誤」 | `LINE-BOT-SETUP.md` 步驟 3-3、指南 Part F |
| B4 | 過時處：換 token 不用重啟、log 範例字樣、私訊不會出現在 log、SQL Server 建表敘述前後矛盾、無後綴檔名、失效的頁內連結 | `LINE-BOT-SETUP.md:92,215-216,286,290`、`DEPLOYMENT-GUIDE.md:84,85,101,165,315,808` |
| B5 | 手動更新資料庫的指令補 `--connection`，並寫明要先安裝 `dotnet-ef`。主路徑仍是啟動時自動更新 | 指南 |
| B6 | 指南 E5「拓撲轉換」改寫成 D5 的步驟 | `DEPLOYMENT-GUIDE.md:610-625` |

**驗收**：頁內連結逐一檢查；過時字樣搜尋零命中；B5 的指令在 SQLite 實跑一次。

---

## 批次 C：設定參數簡化

鍵名全部沿用，**既有設定檔不用改**。原則：明寫的值永遠優先，只有「完全沒寫」時才推導。

### C1. 樣板只留 16 個鍵
佔位值（`core-host.example` 之類）改成空字串，範例值寫在註解。五份空白樣板都已實測會被擋下並指出該填哪個鍵。
三台組合的 Core 不必再寫 `Viewer:Enabled=false`：白名單留空就是全部擋下。

**Edge 的 `Deployment:Mode` 必須保留（已實測）**：拿掉之後若檔名被改成無後綴，
Edge 會安靜地以 AllInOne 啟動，把訊息存在本機、不送往 Core。

**驗收**：測試固定每份樣板的鍵清單；填入測試值後能啟動。

### C2. 只填代理 IP 就啟用轉送標頭

| `UseForwardedHeaders` | 代理清單 | 結果 |
|---|---|---|
| 沒寫 | 有值 | **啟用**，記 Information |
| 沒寫 | 空 | 不啟用（現況） |
| `false` | 有值 | 不啟用，記 Warning |
| `true` | 空 | 啟用，但只信任本機的代理；記 Warning 說明 |

- 要從 `appsettings.json:23` 移除寫死的 `false`，否則分不出「沒寫」。
- 現有的空清單警告永遠不會觸發（`MessageServiceRequestPipelineExtensions.cs:86`，框架預設就含 loopback），改成直接看設定檔的陣列。
- **防止全開**：下列兩種情況要警告。啟動時發現檢視端白名單包含代理的 IP；
  執行中收到帶有 `X-Forwarded-For` 的請求，但沒啟用轉送標頭（節流，注入 `TimeProvider`）。只警告不阻擋，
  因為使用者端的公司代理也會加這個標頭。

**升級時行為會變的站台**：填了代理清單卻沒開開關的站台，會開始採信代理轉來的來源 IP。清單裡有打錯的值時，
以前沒人讀所以沒事，升級後會啟動失敗並指出是哪一個值。

**驗收**：上表四列；偽造 `X-Forwarded-For` 不能通過檢視端、ingest、webhook 三種白名單；來源不是信任的代理時標頭無效。

### C3. 只填代理網址就走代理

| `Line:OutboundVia` | 代理網址 | 結果 |
|---|---|---|
| 沒寫 | 有值 | **走代理**，記 Information |
| `Direct` | 有值 | 直連，記 Warning「網址被忽略」 |
| `EdgeProxy` | 空 | 啟動失敗（現況） |

在 `PostConfigure<LineOptions>` 單點補值；`EdgeAdminEndpoints.cs:271-275` 直接讀原始設定，要改讀 options，否則錯誤分頁會顯示錯的狀態。

**升級時行為會變的站台**：只填了網址、沒寫 `OutboundVia` 的手寫設定，會從直連變成走代理；
網址若又缺 `http://`，會啟動失敗。照樣板建的站台都有明寫 `Direct`，不受影響。

**驗收**：上表三列；網址沒寫 `http://` 時啟動失敗並指出鍵名。

### C4. 啟動檢查一次講完
- 缺漏一次全部列出，不是修一個才看到下一個。
- `Ingest:BaseUrl`、`EdgeBaseUrl` 補網址格式檢查，**只檢查這個角色實際會用到的**，避免擋下現在能跑的站台。
- 缺 `Ingest:ApiKey` 時說明要與哪一台相同。
- 新增警告：Edge 是拉取模式但白名單空白；AllInOne 卻填了 `Ingest:BaseUrl`（可能是 Edge 設定檔改了名）；
  有加密金鑰但沒啟用加密。

**驗收**：每則各一個該出現、一個不該出現；AllInOne 全空時訊息同時包含兩把金鑰的鍵名。

### C5. 被白名單擋下時說明原因
瀏覽器開頁面被擋時，純文字回應顯示來源 IP 與該填的鍵。API 請求維持現狀。

**必要防護**：請求帶有 `X-Forwarded-For` 但沒啟用轉送標頭時，看到的是代理主機的 IP，照填等於對所有人開放。
這時改顯示「前面有代理，請先填 `ForwardedHeaders:KnownProxies`」，**不顯示 IP**。

**驗收**：上述兩種情況各一例；ingest、edge、edge-admin 路徑不顯示任何提示。

### C6. 設定文件分成主表與進階
README 只留主表 18 個鍵，依「一定要填／加了某一層才填」分組。其餘 46 個移到一份新的設定參考文件。

---

## 批次 D：可增刪分層與 nginx

### D1. 分層

```
LINE ──▶ [nginx] ──▶ [EdgeProxy] ──▶ AllInOne
                                 或  Edge ──▶ Core ──▶ [Viewer]
內網使用者 ──▶ [nginx] ──▶ 檢視端（AllInOne／Core／Viewer）
```

中括號都是可省略的層。由四個互相獨立的選擇組成：

| 選擇 | 選項 |
|---|---|
| 後端 | AllInOne；AllInOne＋Viewer；Edge＋Core；Edge＋Core＋Viewer |
| webhook 前端 | 不加；EdgeProxy；nginx；nginx＋EdgeProxy |
| LINE 對外請求 | 直連；經 EdgeProxy；經 nginx；經 nginx＋EdgeProxy |
| 檢視端 | 直連；經 nginx |

不成立的組合：沒有 AllInOne 也沒有 Edge（沒人收 webhook）；`EdgeProxy` 放在檢視端前面（它不轉檢視端）；
獨立 Viewer 搭配 SQLite（不能跨機共用）。**Edge 與 Core 之間一律直連**，不經任何代理。

| 你的情況 | 建議 |
|---|---|
| 主機本身有網域與憑證 | 不加前端 |
| 公司已有對外的 IIS 與憑證 | 加 `EdgeProxy` |
| 想要獨立的對外入口主機 | 加 nginx |
| 已有 `EdgeProxy`，要再往前擋一層 | nginx＋`EdgeProxy` |

nginx 不是新的 `Deployment:Mode`，它不跑本專案的程式。

### D2. 樣板 `deploy/nginx/`

由附件搬入。`site.conf` 是唯一要改的檔案，每一層是一行 `include`，**預設只開 webhook**。

| 檔案 | 層 |
|---|---|
| `ms/webhook.conf` | 收 webhook。只收 POST、512KB、不重試、LINE 斷線仍送完 |
| `ms/line-direct.conf` | LINE 對外請求，nginx 直接連 LINE。網域寫死，驗證 LINE 的憑證 |
| `ms/line-via-proxy.conf` | LINE 對外請求，轉給 `EdgeProxy`（與上一個二選一） |
| `ms/viewer.conf` | 檢視端，限指定網段 |

保留 Docker／Linux 的方式：路由檔不含 Windows 路徑，日後只換 `site.conf` 與常駐方式。

**Edge 端的代理網址必須填 `https://<nginx 的對外網域>`**：樣板只聽 443，而且網域不符（包含直接打 IP）一律關閉連線。
Edge 沒有外網時，要讓這個網域在內網解析到 nginx，並確認 nginx 看到的來源就是 `site.conf` 填的 Edge IP。

**與 `EdgeProxy` 不同之處**：非 POST 回 405（原 404）；後端逾時回 504（原 502）；`/healthz` 限 Edge 與檢視端網段；
沒有錯誤清單，要看 nginx 的 `error.log`。

### D3. 需要改的程式：一個欄位
Edge 設定頁靠 `/proxy-admin/errors` 判斷代理是否可用。nginx 直接連 LINE 時，由 `line-direct.conf` 自己回一份狀態，
程式只要把 `ProxyAdminErrorsResponse.ProcessStartTimeUtc` 改成可為空；畫面已支援「未取得啟動時間」。
狀態寫在對外請求那一層的檔案裡，所以沒開那一層時不會誤報可用。

**驗收**：開啟該層顯示可達；沒開時顯示不可達。

### D4. 在 Windows 上常駐

nginx 不是 Windows 服務，用內建的工作排程器執行，不需要第三方工具（已實測）：

| 工作 | 執行帳號 | 用途 |
|---|---|---|
| `ms-nginx` | LOCAL SERVICE | 開機啟動，執行時間設為不限（預設 72 小時會被停掉） |
| `ms-nginx-reload` | **SYSTEM** | 改設定、換憑證後重新載入 |
| `ms-nginx-quit` | **SYSTEM** | 正常停止 |

實測發現的三個陷阱，文件必須寫明：
- **系統管理員直接下 `nginx -s reload` 會被拒絕**，用同一個 LOCAL SERVICE 帳號也一樣，只有 SYSTEM 可以。
- **在工作排程器按「結束」只會停掉主程序**，殘留的行程會繼續用舊設定服務。要用 `ms-nginx-quit`。
- 設定檔寫壞時重新載入會失敗，但舊設定會繼續服務，不會中斷。

因為 SYSTEM 會執行 `nginx.exe`，程式與設定資料夾必須只有系統管理員能改；**放私鑰之前就要先收權限**。

**憑證**：nginx 用 PEM。憑證商通常會直接提供；只有 PFX 時用 OpenSSL 轉兩個檔（指令已在 Mac 驗證）。
自動更新可用 win-acme 輸出 PEM，再觸發 `ms-nginx-reload`，要另外開 80 埠（未實測）。
nginx 直接連 LINE 時，另需一份公開 CA 清單，從 curl.se 下載。

**與 IIS 同一台**：兩者不能共用 443，nginx 會啟動失敗（已實測）。建議獨立一台。要同機時 IIS 改用別的埠，
而且 `ForwardedHeaders:KnownProxies` 一定要填 `127.0.0.1`、檢視端白名單**不可**含 `127.0.0.1`，否則任何人都進得來（已實測）。

官方把 Windows 版列為 beta，只有一個工作行程實際運作，適合本專案的小規模內部使用。

### D5. 增減一層的步驟（寫進部署指南）

| 動作 | 本專案主機要改的 | 順序重點 |
|---|---|---|
| webhook 前加 nginx | 0 個值；有開 webhook 來源限制時先加 nginx 的 IP | 架好 → 驗證 → 改 LINE 網址 |
| 拿掉 webhook 的 nginx | 來源限制先放寬 | 改 LINE 網址 → 關掉那一行 `include`。**不可直接停 nginx**，它可能還負責其他層 |
| 加 `EdgeProxy` | 新機 1 個 | 同第一列 |
| 拿掉 `EdgeProxy` | 對外請求改回直連或 nginx | **先改對外請求，最後才改 webhook** |
| 檢視端前加 nginx | 1 個：nginx 的 IP | 白名單維持使用者網段，不要加 nginx 的 IP |
| 加 Viewer | 新機 2 個，原機 1～2 個 | 必須先用 SQL Server；AllInOne 要設 `Database:SqliteFallback=false`，否則資料庫連不上時會改寫本機，Viewer 看不到 |
| AllInOne 拆成 Edge＋Core | 見右 | 原機先開放 ingest → 架 Edge → 改 LINE 網址 → **等佇列歸零** → 原機改成 Core |
| Edge＋Core 併回 AllInOne | 補兩把金鑰；有開 webhook 來源限制時，連同允許清單一起補 | 這些值原本存在 Edge 的加密檔，不會跟著過來，**漏補來源限制會變成不限制**。移除 `Line:OutboundHere=false`，不要帶入 `Ingest:Channel`；等 Edge 佇列歸零才停 |

共同注意：
- **改角色要先停集區，改檔名，同時改掉或刪掉檔案裡的 `Deployment:Mode`，再啟動。** 兩者不一致會啟動失敗。執行中改檔名會立刻失去所有設定：檢視端 403、webhook 401（已在 IIS 實測）。
- 切換 LINE 對外請求後，立刻發一張圖片與一段影片確認。連續失敗約 2～3 小時後，那些媒體就不會再自動重試。
- 後端在 nginx 後面時，`Http:UseHttpsRedirection` 要維持關閉，否則 webhook 會收到轉址而失敗。
- 後端 IIS 站台要有一個不限主機名稱的內部繫結，nginx 才連得上。
- 防火牆不讓使用者網段繞過 nginx 直連後端，但 Edge 與監控要另外放行。

### D6. 驗收（虛擬機）
1. 附件 `test/` 的 63 條請求與 `expected.txt` 逐行相同。經 `EdgeProxy` 的對外請求不在其中，另外驗：
   Edge 放行、其他來源 403、非允許網域 403。
2. nginx → `EdgeProxy` → 後端，簽章訊息存入資料庫。
3. D5 每一列實際走一次，過程中持續送測試訊息，存入數等於送出數。需要 SQL Server 的列除外（P2）。
4. 重開機後 nginx 自動啟動。
5. 上線後由使用者從外網開一次檢視端，確認被擋。

---

## 批次 E：LINE 收回與編輯

### E1. 顯示規則

| 情況 | 顯示 |
|---|---|
| 文字被收回 | 原文變灰，後面加「(已刪除)」 |
| 圖片、影片、語音、貼圖、檔案被收回 | 內容保留可開，變淡並加灰字「(已刪除)」 |
| 媒體還沒下載完就被收回 | 灰字「[圖片] (已刪除)」，不轉圈、不顯示紅色失敗 |
| 側欄預覽、搜尋結果 | 保留並加「(已刪除)」 |
| 合併顯示的訊息 | 則數後加灰字「（N 則已刪除）」（暫定） |
| 編輯（P1 暫定） | 新內容，後面加「(已編輯)」 |

狀態用文字表達，不只靠顏色。灰字暫定 `#666666`（白底對比 5.74:1）。這是畫面改動，**實作前先問是否套用 `ui-ux-pro-max`**。

### E2. 資料

- `GroupMessages` 加三個可為空的欄位：`UnsentAt`、`EditedAt`、`ChangedAt`，索引 `(GroupId, ChangedAt)`。不回填。
- **不改 `LineMessageId` 的型別、不加索引**：用既有的 `(GroupId, Id)` 由新往舊找。
  SQLite 實測單一群組 30 萬則，最差 54 毫秒。這樣就避開整張表改寫的升級風險。SQL Server 未實測。
- 新表 `PendingMessageChanges`：只放「事件比原訊息先到」的情況，30 天後清除。文字比照訊息加密。
  同一則重複到達時，保留事件時間較新的。
- 升級時若 SQL Server 的資料庫更新失敗，AllInOne 會安靜地改用本機 SQLite。
  升級步驟要先設 `Database:SqliteFallback=false`，讓失敗看得見。

### E3. 套用規則

| 情境 | 結果 |
|---|---|
| 收回重送 | 無變化 |
| 較舊的編輯晚到 | 略過 |
| 先編輯後收回 | 灰字顯示最後的內容 |
| 事件比原訊息先到 | 先存著，原訊息落地後立刻套用 |
| 訊息 ID 是空字串 | 拒絕，否則會誤標同群組所有空 ID 的訊息 |
| 編輯內容是空值 | 不覆寫原文 |
| 其他群組有相同 ID | 不受影響 |

套用失敗不可擋住一般訊息，要獨立處理例外。媒體不做特別處理：LINE 收回後回 410，由 A3 標為失敗，畫面只看收回狀態。

### E4. 傳遞

收回與編輯走**獨立的佇列表與端點**，不混進現有訊息通道。混進去的話，舊版 Core 會退回整批，連正常訊息一起卡住。

| 環節 | 作法 |
|---|---|
| 本機佇列（AllInOne、Edge） | 新表 `SideEntries`。舊檔自動補建，含唯一索引 |
| AllInOne | 用同一張表，由本機的轉發服務直接套用，不經過 HTTP |
| 推送 | `POST /api/ingest/side-events`，一次一筆。**沒有一般訊息待送時也要送** |
| 拉取 | 輪詢時 Core 宣告看得懂的種類，Edge 只給看得懂的 |
| 舊版 Core（404／405） | 事件留在 Edge，每小時最多警告一次。**不影響一般訊息，也不觸發推送暫停** |
| 回應 | 只有明確回 `applied` 才刪除該筆 |
| 積壓監控 | 與一般訊息分開計算，避免蓋掉真正的積壓 |

`BACKLOG.md` 第 1 項（加入群組事件）日後可共用這條通道，本輪不做。

### E5. 已開啟的頁面即時變灰

- 新增 `GET api/groups/{groupId}/messages/changes`，掛在現有 3 秒輪詢上。
- 游標取自資料庫裡的 `ChangedAt`，**不用檢視端主機的時鐘**，避免兩台時間不同步時漏掉。
- 先套用變更，再更新下載狀態，否則會先閃一下紅色失敗。
- 只改變動的文字節點，播放中的影片不中斷。
- 回傳內容與一般訊息走同一條組裝路徑，遮蔽、匿名、隱藏規則才會一致。

### E6. 分段

| 段 | 內容 | 相依 | 關鍵驗收 |
|---|---|---|---|
| S1 | 欄位、索引、新表、兩種資料庫的 migration | 無 | 舊庫升級後資料不變；加密開啟時暫存文字是密文 |
| S2 | 套用規則、清除、群組刪除 | S1 | E3 逐列 |
| S3 | Core 接收端點 | S2 | 未知種類回 `unsupported` 而不是 400；Viewer 沒有此路由 |
| S4 | webhook 解析、本機佇列、AllInOne 套用、推送、A6 的殘留計算 | S3 | AllInOne 從 webhook 到資料庫全程；只有收回事件時也會送；Core 回 404 時一般訊息照送 |
| S5 | 拉取通道 | S4 | 舊 Core 不受影響；收回事件失敗不擋一般訊息 |
| S6 | 查詢端點、側欄、搜尋 | S2 | 編輯後仍受遮蔽；其他群組的變更不外漏 |
| S7 | 前端顯示 | S6 | 兩個分頁實測即時變灰；切換群組不串資料；播放不中斷 |

S3 先於 S4：接收端就緒後才開始產生事件。S4 完成後要用真實 LINE 群組各收回、編輯一次。

---

## 升級與回退

| 項目 | 升級 | 回退 |
|---|---|---|
| A、C | 任一台可單獨升級，設定檔不用改。**先檢查兩種例外**：手寫設定只填了代理清單（C2）或只填了代理網址（C3） | 換回舊成品。**若已改用精簡寫法，要先補回 `UseForwardedHeaders=true` 與 `OutboundVia=EdgeProxy`**，否則檢視端全部 403、對外變直連 |
| D | nginx 先架好驗過，才改 LINE 網址 | 改回 LINE 網址 |
| E | 備份資料庫 → 用 SQL Server 的 AllInOne 先設 `Database:SqliteFallback=false` → Core → Viewer → Edge | 換回舊成品即可，新欄位可為空、舊版不會讀新的佇列表（未實測） |

## 明確不做（本輪）

| 項目 | 理由 |
|---|---|
| 使用者資料政策相關內容 | 使用者定案略過 |
| 安裝指令稿、zip 發行、網頁精靈、LINE webhook 設定 API | 使用者定案部署不是瓶頸 |
| Docker／Linux 版 nginx | 只保留結構，日後再做 |
| 檢視端開放外網、登入機制 | 需要獨立設計。目前沒有登入，而且能刪除群組 |
| Edge 與 Core 之間經過 nginx | 媒體可達 300MB，要另調上限與逾時；內網直連即可 |
| 自動換發短效 token、外部來源媒體、引用與多圖分組等新欄位 | 不影響收錄正確性 |
| SQLite 搬到 SQL Server 的工具 | 沒有既有工具，加 Viewer 時需自行搬移，文件寫明 |

---

## 自查紀錄

### 測試基準
- .NET：Windows 虛擬機 **1496／1496 通過**（2 分 26 秒）。macOS 有 85 項因為需要 Windows 加密功能而失敗，屬預期。
- Node：27／27 通過。

### 本版在 Windows 11 ARM＋IIS＋nginx 1.31.11 實測
| 項目 | 結果 |
|---|---|
| 冷啟動掉訊息、程式修法、nginx 修法 | 見 A4 |
| 單機誤設拉取模式；切換角色後佇列殘留；執行中改設定檔名 | 三項都重現（A5、A6、D5） |
| nginx 攻擊測試 63 條：偽造網域、換行字元、路徑跳脫、偽造來源、大小上限、Range | 符合預期。15 種偽造網域都沒有連出去 |
| LINE 憑證驗證：錯的 CA、名稱不符 | 都拒絕連線（502） |
| nginx → `EdgeProxy` → 後端 | 訊息存入，檢視端白名單正確，偽造來源被擋 |
| 後端在 IIS 子路徑 `/MSLine` | 兩邊前綴相同時網頁資源全部正常 |
| 常駐、重新載入、停止、收緊權限 | 見 D4 |

LINE 上游用本機假伺服器代替，沒有連到真正的 LINE。測試內容已從虛擬機清除。

**實測中修掉的樣板缺陷**
1. 缺 `html` 資料夾時 access log 完全不會寫。安裝步驟要建立它。
2. 檢視端的封鎖規則可用 `/api/ingest//../events` 繞過，IIS 確實會解析到內部路徑。改成拒絕這類網址。
3. 後端在子路徑時封鎖規則比對不到。
4. 後端位址結尾多一個斜線時，webhook 送不到、檢視端每頁都變首頁。改成自動去除。

### 未實測
- SQL Server 的所有路徑，包含三台組合與 Viewer 樣板。
- 樣板最後一次修改後，經 `EdgeProxy` 的對外請求只做過語法檢查；修改前的版本有實際跑通。
- win-acme 自動更新憑證、重開機自動啟動、https 後端、nginx 的負載能力。
- 真正的 LINE 連線，包含收回與編輯事件的實際內容。
- 批次 C、E 的設計，只有讀碼與上述小實驗。

### 複檢
設計由獨立代理提出，再由另一組代理逐條反駁。第二版據此推翻或修正：
1. 第一版說直連時程式救不了斷線的訊息，那是 macOS 的結果；IIS 上可以修好（A4）。
2. 第一版把 404 當永久失敗，與「代理設錯也回 404」衝突；「不再重試」還得改四段 Edge／Core 協定。改成只認 410、沿用既有上限（A3）。
3. 收回時改寫媒體下載狀態的設計會讓部分媒體卡在下載中，已刪除該設計，改由 A3 處理。
4. 變更 `LineMessageId` 型別的設計風險過高，改用既有索引。
5. Viewer 防呆鍵改由程式判斷的設計會讓既有站台安靜地使用舊資料結構，不採用。

定稿後再由未參與設計的代理複檢一次，提出 11 項，逐項對過程式碼後全部採納：改角色漏改檔內的 `Deployment:Mode`、
A3 的協定與 202 缺口、AllInOne 的收回套用路徑、C2 與 C3 的升級例外、Edge 端代理網址的限制、併回單機時漏掉來源限制、
AllInOne＋Viewer 要填的值少算一個，以及附件缺預期結果等。

## 體檢交接

（實作完成後填寫：全量測試結果、與基準的差異、未驗證項目。）
