# SETUP-1 規劃：LINE 規格對齊、架設簡化、nginx 可選前端

> 狀態：**第一版，待討論**。尚未實作任何程式碼，待決事項見〈待決事項〉。
> 基準：`dev` @ `9d5b508`（`master` 停在舊架構，落後 `dev` 284 個 commit，本規劃不以它為準）。
> 日期：2026-12-30。
> 來源：使用者三項需求——(1) 檢查 LINE 開發者文件有無異動 (2) 實際盤點架設步驟與設定數並簡化
> (3) 最前端可選擇加一台 nginx 反向代理主機。

## 結論摘要

1. **LINE**：現用的端點、網域、token、流量限制都不用改，2025–2026 年的公告沒有會讓收訊壞掉的變更。
   要補的是三件事：建立 channel 的教學已經走不通、訊息「收回」與「編輯」事件沒有處理、
   LINE 的使用者資料政策對保存訊息有要求而文件沒提。
2. **架設**：單機版實際是 **37 個操作**（文件寫 5 步驟）。設定只需填 3 個值就能收訊息並顯示（已實測），
   設定量不是瓶頸，**瓶頸是 IIS 與 LINE 後台的手動操作**。目標降到約 20 個。
3. **nginx**：收 webhook 與轉發 LINE 對外請求都能只靠 nginx 設定完成，定位為 `EdgeProxy` 的替代選項。
   檢視端放在 nginx 後面時，白名單設錯會變成對所有人開放（已實測），所以要由工具產生設定，不讓人手填。
4. **先修的問題**：機密設定檔會被打包進發佈成品、LINE 逾時斷線時訊息會無聲遺失，兩項都已實測重現。

---

## 待決事項

| # | 問題 | 選項 | 建議與理由 |
|---|---|---|---|
| Q1 | **群組成員知不知道訊息會被保存？** LINE 政策要求保存超過 24 小時須告知使用者並備有隱私權政策；「群組資訊」則不論有無告知都不得保存超過 24 小時 | a. 維持功能，文件補告知範本與風險說明<br>b. 另外縮短群組名稱／圖片的保存時間<br>c. 先向 LINE 或法務確認再動工 | **a**，同時向 LINE 確認「群組資訊」是否包含群組名稱與圖片。政策沒有定義這個詞，本文件不自行解讀 |
| Q2 | **nginx 要放在誰前面？** | a. 只收 webhook<br>b. webhook＋LINE 對外請求（完整替代 `EdgeProxy`）<br>c. b 再加檢視端，限內網<br>d. c 且開放外網瀏覽 | **c**，`EdgeProxy` 保留並存。檢視端沒有登入機制，且有刪除群組的功能，**d 必須先做身分驗證**，不在本輪 |
| Q3 | **nginx 主機的系統與憑證** | 系統：Linux／Docker／Windows<br>憑證：自動申請（ACME）／沿用既有憑證 | **Linux 為主、Docker 為輔**；官方把 Windows 版列為 beta，不支援。憑證兩種都給樣板，預設 ACME |
| Q4 | **收回與編輯的訊息怎麼呈現？** | 收回：a. 刪除內容只留「已收回」 b. 遮蔽但保留原文 c. 不處理<br>編輯：a. 覆蓋並標示「已編輯」 b. 保留歷史版本 c. 不處理 | **都選 a**。LINE 建議收回後讓訊息不可再見並刪除；選 b 或 c 會偏離官方指引 |
| Q5 | **安裝簡化做到哪？** | a. 只修文件與樣板<br>b. 加安裝指令稿與預建 zip<br>c. 再加網頁設定精靈<br>d. 另支援 Docker／Linux 跑主程式 | **b**。省最多步驟；c 要先解決「還沒設定好的站台誰能進設定頁」，d 等 b 完成後再評估 |
| Q6 | **驗收環境**：有沒有已上線的站台？能否提供測試用的 Windows＋IIS？能否在這台 Mac 裝 nginx 測樣板？ | — | 未確認前以「已有上線站台」規劃，所有改動向下相容。**沒有這些環境，批次 C、D 無法結案** |
| Q7 | **`dev` 要不要併回 `master`？** 公開首頁目前顯示的是舊架構說明 | a. 批次 A、B 完成後併<br>b. 整輪完成後併<br>c. 先不併 | **a**，新使用者第一眼看到的就會是能照做的文件 |

---

## 批次總覽

| 批次 | 內容 | 規模 | 相依 | 需先決定 |
|---|---|---|---|---|
| A | 安全與必修缺陷 | 小（7 項） | 無 | 無，可先動工 |
| B | 文件校正與完整快速清單 | 小 | 無 | Q1（只影響告知範本） |
| C | 架設簡化：樣板、驗證、403 引導、安裝指令稿、zip | 中 | A1、A6 | Q5、Q6 |
| D | nginx 可選前端 | 中 | A4、A5；與 C5 共用問答 | Q2、Q3、Q6 |
| E | LINE 收回／編輯事件 | 大（含資料庫 migration） | A7 | Q4 |

建議順序：**A → B → C → D → E**。E 會動資料表、兩條通道與前端，若想縮短本輪可獨立成下一輪。

---

## 一、LINE 開發者文件核對

| 項目 | 結果 | 證據 | 處置 |
|---|---|---|---|
| 端點、網域、long-lived token、流量限制 | ✅ 不用改 | Messaging API reference；`LineContentClient.cs:28,50`、`LineProfileClient.cs:55,82,113` | — |
| webhook 驗簽（以原始位元組計算） | ✅ 符合 | `LineWebhookController.cs:21-32` | — |
| 建立 channel 的步驟 | ❌ 走不通 | 2024-09-04 起不能從 Console 直接建立，要先建官方帳號再到 OA Manager 啟用。舊寫法在 `LINE-BOT-SETUP.md:31-50`、`DEPLOYMENT-GUIDE.md:74`、`README.md:141` | B1 |
| 訊息編輯事件 `messageEdited` | ⚠️ 未處理 | 2026-08-12 新增，僅群組文字訊息；`WebhookEventHandler.cs:27` 直接丟棄 | E |
| 訊息收回事件 `unsend` | ⚠️ 未處理 | 官方建議刪除該訊息；同上，直接丟棄 | E |
| 使用者資料政策 | ⚠️ 文件未提 | [LINE User Data Policy](https://terms2.line.me/LINE_Developers_user_data_policy) 2.2、3.2.3、3.2.9、3.5.3；本專案預設保存 3 年 | Q1、B5 |
| 影音轉檔查詢失敗 | ❌ 卡住 | 已實測：回 410 時永遠停在 `Pending`、失敗次數 0，重啟再查一次。`ContentDownloadService.cs:187` 在重試保護之外 | A3 |
| 檔案已失效（404／410） | ⚠️ 白重試 | 已實測：410 仍重試 3 次，重啟後再 3 次 | A3 |
| LINE 只等 2 秒 | ⚠️ 會掉訊息 | 官方：2 秒內沒回即記 `request_timeout`；實測見 A4 | A4、B3 |
| webhook 重送 | ⚠️ 預設關閉 | 官方預設關閉；2026-10-06、11-26、12-02 都有影響 webhook 的平台故障 | B3 |
| 「沒加好友就抓不到名稱」 | ❌ 敘述錯誤 | 群組成員 profile 端點不論是否加好友都可取得。`README.md:303`、`LINE-BOT-SETUP.md:192,229,304` | B2 |
| 一個群組只能有一個官方帳號 | ⚠️ 文件缺 | 官方 group chats 頁 | B2 |
| webhook 網址設定與測試可用 API 完成 | ➕ 可利用 | `PUT`／`GET /v2/bot/channel/webhook/endpoint`、`POST /v2/bot/channel/webhook/test`（每小時 60 次） | C6 |
| 外部來源媒體 `contentProvider=external` | ⚠️ 未處理 | 這類檔案不能用取內容 API 下載；目前一律當可下載 | E4 |

---

## 二、架設步驟與設定數盤點

### 操作數

一個「操作」＝一次獨立動作（開一個頁面設定一件事、跑一道指令、填一個值）。
依文件與程式逐項計算，**未在 Windows／IIS 實際走過**。

| 架構 | 目前 | 說明 |
|---|---|---|
| AllInOne | **37**（必做 31） | LINE 14、建置 3、IIS 環境 3、網路與憑證 3、站台與填值 11、驗證 3 |
| AllInOne＋EdgeProxy | 46 | |
| AllInOne＋Viewer | 54 | 必須改用 SQL Server |
| Edge＋Core | 54 | |
| Edge＋Core＋EdgeProxy | 63 | |
| Edge＋Core＋Viewer | 71 | |
| Edge＋Core＋Viewer＋EdgeProxy | 80 | |

每多一台 IIS 主機固定多 11 個操作，除了安裝 Hosting Bundle，其餘都能用指令稿完成。

「最快路徑 5 步驟」拆開是 10 個操作，沒有列出 Use webhook 開關、Allow bot to join group chats、
邀 Bot 入群、SDK、Hosting Bundle、防火牆與資料夾權限。

### 目標操作數（AllInOne，暫定，待實機驗證）

| 區段 | 目前 | 目標 | 怎麼省 |
|---|---|---|---|
| LINE 後台 | 14 | 12 | 填網址、按 Verify 由指令稿代做；其餘 LINE 沒有提供 API |
| 取得成品 | 3 | 1 | 下載預建 zip，不必裝 SDK |
| IIS 環境 | 3 | 1 | 只剩 Hosting Bundle 要自己裝，其餘由指令稿啟用 |
| 網路與憑證 | 3 | 3 | DNS、防火牆、憑證無法代勞 |
| 站台與填值 | 11 | 1 | 跑一次安裝指令稿並回答問題 |
| 驗證 | 3 | 2 | 健康檢查由指令稿做，剩發訊息與開網頁 |
| **合計** | **37** | **20** | 必做 31 → 16（B3 把重送開關改列必做，已計入） |

加前端主機的增量：`EdgeProxy` +9；nginx 手動約 +10（官方套件安裝 6、套樣板與重載 2、防火牆 1、驗證 1），
用 D3 的指令稿約 +4。憑證原本就要做，不另計。

### 設定鍵數

專案自訂鍵共 64 個，但樣板只需留 16 個：

| 樣板 | 目前 | 精簡後 | 留下的鍵 |
|---|---|---|---|
| AllInOne | 9 | 3 | `Line:ChannelSecret`、`Line:ChannelAccessToken`、`Viewer:AllowedClientIps` |
| Edge | 11 | 5 | `Deployment:Mode`（防呆，見 C1）、`Line:ChannelSecret`、`Line:ChannelAccessToken`、`Ingest:BaseUrl`、`Ingest:ApiKey` |
| Core | 8 | 3 | `Ingest:ApiKey`、`Ingest:AllowedClientIps`、`Viewer:AllowedClientIps` |
| Viewer | 7 | 4 | `ConnectionStrings:SqlServer`、`Viewer:AllowedClientIps`、`Database:Provider`、`Database:AutoMigrate`（後兩個是防呆，不可拿掉） |
| EdgeProxy | 4 | 1 | `EdgeProxy:TargetBaseUrl` |
| **合計** | **39** | **16** | 啟用加密時，每台直連資料庫的主機另加 2 個 |

AllInOne、Edge、Core、EdgeProxy 的精簡組合已實測可用（含三台串接）；Viewer 需要 SQL Server，未實測。

nginx 帶來的設定增量：只放在 webhook 前面 **0 個**；放在檢視端前面 **2 個**
（`UseForwardedHeaders`、`ForwardedHeaders:KnownProxies`）。

### 讓人卡住的地方

| 問題 | 影響 | 處置 |
|---|---|---|
| 漏填金鑰時站台起不來，原因只印在主控台，`logs/` 裡沒有（已實測） | IIS 上預期只看到 500.30 錯誤頁（未實測） | A6 |
| 白名單預設全擋，畫面只有 `Forbidden`（已實測） | 裝好第一眼就被擋，不知道要填什麼 IP | C3 |
| 樣板佔位值（`core-host.example`、`192.0.2.10`、`Server=...`）能通過啟動驗證 | 站台看似正常，訊息送不出去 | C2 |
| `dotnet ef database update` 指令沒帶連線字串，會連到寫死的假位址 | 照做不會更新到正式資料庫 | A7 |
| 指南同時寫「SQL Server 要手動建表」與「會自動建立」 | 不知道該信哪個 | B4 |
| 成品不含 `deploy/` 樣板與指令稿 | 每台都要另外複製 | C4 |

---

## 批次 A：安全與必修缺陷

### A1. 機密設定檔不進版控、不進成品

**現況（已實測）**：`.gitignore:24` 與 `MessageService.Web.csproj:34` 只排除無後綴的 `appsettings.Production.json`。
現行樣板用的 `appsettings.Production.<模式>.json` 與 `Db/edge-settings.dat` 都沒被 git 忽略，
後綴設定檔還會被 `dotnet publish` 打包。版控歷史的設定檔中沒有發現填過的真實金鑰。

**定案**
- 忽略 `MessageService.Web/` 底下的 `appsettings.Production*.json` 與 `Db/`；`deploy/` 樣板維持受版控。
- csproj 以萬用字元排除 `appsettings.Production*.json`，`appsettings.Development.json` 也不進成品。
- `appsettings.Development.json` 內的個人絕對路徑改為相對路徑（在 Mac 上會產生檔名含 `C:\` 的檔案，已實測）。

**被擋下的情境**：把後綴檔放在專案目錄、靠 publish 帶到主機的人，更新後成品不再含設定檔。
覆蓋式發佈不會刪主機上既有的檔案；全新主機則會啟動失敗，原因由 A6 寫進 log。文件要寫明。

**驗收**：`git check-ignore` 對五種後綴檔與 `edge-settings.dat` 都命中、對 `deploy/` 樣板不命中；
放一份後綴檔再 publish，成品裡找不到它。

### A2. 有弱點的相依套件

**現況**：`System.Security.Cryptography.Pkcs 9.0.4` 有 High（GHSA-846f-f764-76mx）與 Moderate
（GHSA-2fmv-rv2c-59x7），由 EF Core SqlServer 10.0.10 間接帶入。

**定案**：先看 EF Core／SqlClient 的修補版是否已換掉；沒有就直接指定修補版。
**驗收**：`dotnet list package --vulnerable --include-transitive` 零命中，測試全綠。

### A3. 失效的媒體不再卡住或白重試

**定案**

| LINE 回應 | 處置 |
|---|---|
| 404、410 | 直接標為失敗，不再自動重試（訊息已收回或已過期） |
| 202 | 視為尚未備妥，照既有輪詢 |
| 401、403、429、5xx、連線失敗 | 計入失敗次數，走既有重試。**不可**當永久失敗——修好 token 後要能自己恢復 |

轉檔查詢與下載內容都套用同一張表。「不再自動重試」以把失敗次數設到 `ContentDownload:MaxFailedRetries`
（預設 10）表示，不新增欄位（暫定）。

**驗收**：每列各一例；另加「401 後換成正確 token 會恢復下載」。

### A4. LINE 逾時斷線時不掉訊息

**現況（已實測，暫存副本，macOS＋Kestrel）**

| 情境 | 原版寫入 | 改 `EdgeProxy` 後 |
|---|---|---|
| 經 `EdgeProxy`，後端停頓 3 秒、對方 2 秒斷線 | 0／5 | **5／5** |
| 直連，同樣情境 | 0／5 | 0／5（程式無法補救） |
| 資料庫被鎖 5 秒、對方 2 秒斷線（直連與經 proxy） | 5／5 | 未重測 |
| 送完立刻斷線（極端情況，LINE 會等 2 秒） | 0／40 | 0／40 |

官方文件只說 2 秒內沒回應算逾時，**沒有說是否同時切斷連線**；「逾時就斷線」是推定。

原因是轉發用了請求本身的取消訊號（`EdgeProxyForwarderMiddleware.cs:70,91`），LINE 一斷線就連帶取消送往後端的請求。
`CancelledRequestMiddleware` 又把它當成正常取消吞掉，**兩台的 log 都沒有任何痕跡**。

**定案**
- `EdgeProxy` 收完內文後，轉發改由既有的 `TimeoutSeconds` 控制，不受 LINE 斷線影響。
- webhook 路徑上的取消要記 Warning；其他路徑維持靜默（瀏覽器換頁屬正常）。
  直連時請求可能還沒進到程式就斷了，那種情況留不下紀錄。
- 直連情境只能靠 LINE 重送，所以 B3 把重送開關列為必做。重送不保證送達，這是剩餘風險。

**驗收**：經 `EdgeProxy` 的停頓情境寫入 5／5，且 `EdgeProxy` 的 log 有 Warning；瀏覽器取消請求不產生 Warning。

### A5. 反向代理設定漏填時的警告

**現況（已實測）**：開了 `UseForwardedHeaders` 但沒填信任的代理時應該要警告，實際永遠不會觸發
（`MessageServiceRequestPipelineExtensions.cs:86`，預設集合本來就含 loopback）。

**定案**：改看設定檔裡兩個陣列是否都是空的。另加一則警告：檢視端白名單包含了信任代理的 IP。
**驗收**：兩種警告各有「該出現」與「不該出現」的測試。

### A6. 啟動失敗的原因寫進 log 檔

**定案**：啟動流程最外層攔截例外，寫入 `logs/` 後原樣拋出，行程仍以失敗結束。
`dotnet ef` 會刻意中止主機（`HostAbortedException`），這種不記錄。
**驗收**：不填金鑰啟動，結束碼非 0，且 log 檔含「需要設定 Line:ChannelSecret」。

### A7. 資料庫更新指令

**定案**：文件以「啟動時自動更新」為主路徑；需要手動時的指令加上 `--connection`，並寫明要先安裝 `dotnet-ef`。
早期未帶 migration 紀錄的 SQLite 檔只有站台啟動時會處理，文件註明不可用手動指令升級。
**驗收**：SQLite 與 SQL Server 各實跑一次（目前只依程式碼與微軟文件判定，**未實測**）。

---

## 批次 B：文件校正

| # | 內容 | 位置 |
|---|---|---|
| B1 | 建立 channel 改寫為：註冊 Business ID → 填表建官方帳號 → OA Manager 啟用 Messaging API 並選 Provider（**選定後不能改**）→ 回 Console | `LINE-BOT-SETUP.md:31-50`、`DEPLOYMENT-GUIDE.md:74`、`README.md:141` |
| B2 | 更正好友敘述；補「一個群組只能有一個官方帳號」「多人聊天室不收」 | `README.md:303`、`LINE-BOT-SETUP.md:192,229,304,280-286` |
| B3 | 重送開關移入必做步驟；補「Error statistics aggregation 要先開，才查得到 webhook 錯誤」 | `LINE-BOT-SETUP.md` 步驟 3-3、指南 Part F |
| B4 | 過時處：換 token／secret 不用重啟、log 範例字樣、私訊不會出現在 log、建議的 token 類型、SQL Server 建表矛盾、無後綴檔名、失效的頁內連結 | `LINE-BOT-SETUP.md:92,215-216,286,290`、`DEPLOYMENT-GUIDE.md:84,85,101,165,315,808` |
| B5 | 新增「保存訊息前要告知成員」一節與公告範本；註明備份檔也含訊息 | 新段落，內容依 Q1 |
| B6 | 「最快路徑」改為完整清單，依「LINE 後台／網路／主機／驗證」分組，標示必做與選用；C5 完成後主機段改以指令稿為主 | `DEPLOYMENT-GUIDE.md:16-31` |
| B7 | 設定表補 `Ingest:AllowedClientIps`、`EdgeAdmin:AllowPlaintextSettings`；憑證要求補「完整中繼憑證」與 TLS 1.2／1.3 | `README.md`、指南 |

**驗收**：請一位沒架過的人照 B6 清單走完 LINE 後台段落；頁內連結逐一檢查；過時字樣搜尋零命中。

---

## 批次 C：架設簡化

### C1. 精簡樣板
只留上表 16 個鍵，說明移到一份設定參考文件，常用選項以註解附連結。
既有站台的設定檔不受影響。

**Edge 必須保留 `Deployment:Mode`（已實測）**：角色平常由檔名後綴決定。拿掉這個鍵之後，
檔名若被改成無後綴，Edge 會安靜地以 AllInOne 啟動，把訊息存在本機、不送往 Core，也沒有警告。
其他三種拆機角色遇到同樣情況會因為缺 LINE 金鑰而啟動失敗，看得出來（依程式判斷，未逐一實測）。
**驗收**：測試固定每份樣板的鍵清單；每份樣板填入測試值後能啟動。

### C2. 擋下沒改的佔位值
樣板佔位值若**實際會被用到**就擋下啟動，並指出是哪個鍵；用不到的不擋
（例：Edge 設為 `Pull` 時 `Ingest:BaseUrl` 可以留著佔位值）。
**驗收**：會用到、用不到各一例；只比對樣板實際使用的佔位值，不猜測其他網址。

### C3. 被白名單擋下時給出指引
瀏覽器開頁面被擋時，顯示來源 IP 與該填的設定鍵；API 請求維持現狀。

**必要防護**：請求帶有 `X-Forwarded-For`、但沒開啟轉送標頭時，畫面上的 IP 會是代理主機的 IP，
照填就等於對所有人開放。這時要改顯示「前面有代理，請先設定信任的代理」，**不顯示可照填的 IP**。

這是新畫面，實作前依規則先詢問是否套用 `ui-ux-pro-max`。

### C4. 成品自帶樣板與指令稿，並提供 zip
發佈成品包含 `deploy/`（A1 的排除規則只針對專案根目錄，不可濾掉這裡的樣板），另提供打包好的 zip 放 GitHub Releases。目前 repo 沒有 tag、Release 與自動建置。
**驗收**：解壓後不需要 SDK 與原始碼即可完成安裝；zip 內沒有任何 `appsettings.Production*.json` 實際設定檔。

### C5. 安裝指令稿 `Install-MessageService.ps1`

- **問答**：角色（預設 AllInOne）、網域與憑證、兩把 LINE 金鑰（輸入不顯示、不留在指令歷史）、
  可瀏覽的網段、前面有沒有代理主機及其 IP。
- **代做**：啟用 IIS 功能、建集區與站台、繫結憑證、複製檔案、寫設定檔、設權限、
  呼叫既有的 `Set-AppPool.ps1`、啟動、檢查 `/healthz/ready`、執行 C6。
- **不代做**：不自動下載軟體。缺 Hosting Bundle 時停下並給官方連結。
- **重跑等於升級**：不覆寫既有設定檔與 `Db\`，換檔前先備份；提供 `-WhatIf` 預覽。
- **拆機**：在 Core 產生 `Ingest:ApiKey`，由使用者自行帶到 Edge。
- 前面有代理時一併寫好 `UseForwardedHeaders` 與 `KnownProxies`，並**拒絕**白名單包含代理 IP。

**驗收（需 Windows＋IIS）**：全新安裝、重跑升級、中途失敗後重跑三種情境；升級後設定與資料庫不變。

### C6. 設定並檢查 webhook
順序是**先測試、再寫入、再確認**：先用測試 API 打指定網址，成功才寫進 LINE，最後讀回並確認 Use webhook 已開。
Use webhook 開關、重送、允許加入群組沒有 API，由指令稿停下提示使用者操作。

- 放在安裝指令稿與 Edge 的 `/edge-admin`；**不放檢視端設定頁**——那裡沒有登入，任何看得到訊息的人都能把 webhook 改走。
- LINE 對外請求走代理時，現行代理只轉 GET，這個功能會停用並提示改到 Console 手動設定。

---

## 批次 D：nginx 可選前端

### D1. 定位

```
不加前端      LINE ──▶ AllInOne／Edge
EdgeProxy     LINE ──▶ 既有 IIS 伺服器（EdgeProxy）──▶ AllInOne／Edge
nginx（新增）  LINE ──▶ nginx 主機 ──▶ AllInOne／Edge
              內網使用者 ──▶ nginx 主機 ──▶ 檢視端（選用）
```

| 你的情況 | 建議 |
|---|---|
| 主機本身有網域與憑證 | 不加前端 |
| 公司已有對外的 IIS 與憑證 | `EdgeProxy` |
| 想用獨立的 Linux 主機擋在最前面，或要自動更新憑證 | nginx |

nginx **不是**第六種 `Deployment:Mode`，它不跑本專案程式，只提供樣板與指令稿。

### D2. 樣板 `deploy/nginx/`

| 路由 | `EdgeProxy` 現況 | nginx 作法 |
|---|---|---|
| `POST /api/line/webhook`（含尾斜線） | 只轉 POST、512KB、10 秒、失敗回 502 | 兩個精確比對的 location，只允許 POST，同樣上限 |
| `GET /line/api`、`/line/data`、`/line/sticker` | 只允許 Edge 的 IP，只帶 Authorization | 同等限制，另需明確開啟上游憑證驗證與 SNI |
| `GET /line/image/{host}` | 三道網域檢查，不符 403 | 正規式比對允許的網域，其餘 403 |
| `GET /proxy-admin/errors` | 最近 200 則錯誤 | 沒有對應功能，改看 nginx 的 error.log（D4） |
| `GET /healthz` | 公開 | 只開放 Edge 與監控 IP |
| 其他 | 404 | 404；`/edge-admin`、`/api/edge`、`/api/ingest` 一律不轉 |

提供三份：`webhook`、`webhook＋LINE 對外請求`、`檢視端（內網）`。
webhook 樣板的核心（**未實測**，本機沒有 nginx）：

```nginx
server {
    listen 443 ssl;
    server_name ${DOMAIN};
    ssl_certificate     ${CERT_FULLCHAIN};   # 必須含中繼憑證
    ssl_certificate_key ${CERT_KEY};
    ssl_protocols TLSv1.2 TLSv1.3;

    location = /api/line/webhook {
        limit_except POST { deny all; }
        client_max_body_size 512k;
        proxy_connect_timeout 2s;
        proxy_read_timeout 10s;
        proxy_ignore_client_abort on;        # LINE 2 秒斷線時仍把訊息送完，理由見 A4
        proxy_set_header X-Forwarded-For ""; # 不把外部自稱的來源帶進內網
        proxy_pass ${BACKEND}/api/line/webhook;
    }
    location / { return 404; }
}
```

**固定規則**
- 不改寫內文、不轉址、不用 IP 限制 webhook 來源（LINE 不公布來源 IP）。
- Edge 到 nginx 這段必須走 HTTPS：請求帶著 LINE 的 access token。Edge 若經 NAT 出去，
  允許清單要填 nginx 實際看到的 IP。
- 未知網域的連線直接拒絕；官方沒寫 LINE 是否一定帶網域資訊（SNI），啟用前先用 Console 的 Verify 確認。
- access log 不記查詢字串，避免搜尋關鍵字留在前端主機。
- 媒體下載關閉緩衝，不讓解密後的檔案暫存在前端主機。
- 樣板只支援 nginx 用自己的網域、掛在根路徑。實測去掉子路徑前綴時網頁資源會失效。
- 從 `EdgeProxy` 換過來時，若開了「只接受指定來源的 webhook」，要**先加 nginx 的 IP，再切換網址**。

### D3. 指令稿 `setup-nginx.sh`
詢問網域、後端位址、憑證方式、是否含檢視端，從同一份樣板產生設定，通過 `nginx -t` 才重載。
安裝套件前先詢問；既有設定檔先備份。

### D4. 需要改的程式
除了批次 A 的 A4、A5，只有一處：Edge 探測代理狀態時，`/proxy-admin/errors` 回 404 就改查 `/healthz`，200 即視為可連線，
錯誤分頁顯示「此代理不提供錯誤清單，請看 nginx 的 error.log」。403 仍判為不可達（代表白名單漏填）。
只影響「LINE 對外請求也走代理」的架構。

### D5. 檢視端白名單的正確組合（已實測，本機模擬代理）

| 後端設定 | 結果 |
|---|---|
| 沒開轉送標頭，白名單填使用者網段 | 全部被擋（403） |
| **沒開轉送標頭，白名單填 nginx 的 IP** | **任何人都能進（200）** |
| 開轉送標頭＋信任 nginx，白名單填使用者網段 | 正確放行；偽造來源被擋（403） |

樣板與兩支指令稿只會產生第三種，並讓後端的 `Http:UseHttpsRedirection` 維持關閉，避免轉址迴圈。後端主機的防火牆也要限制使用者網段不能繞過 nginx 直連，
但 Edge、監控等來源要另外放行，否則訊息會斷。

**驗收（需 nginx）**
1. 簽章正確 200、無簽章 401、GET 被拒、其他路徑 404、超過 512KB 413。
2. A4 的停頓情境寫入 5／5。
3. `/line/image/` 用 `%23`、`%2F`、`@`、`:port`、`..` 嘗試繞過，全部 403。
4. 偽造 `X-Forwarded-For` 進檢視端回 403。
5. 影片可拖曳播放；LINE Console 的 Verify 成功。

---

## 批次 E：LINE 收回與編輯事件

以下為方向，Q4 決定後再拆細。

- **E1 收回**：刪除文字與媒體，保留一列「訊息已收回」；未下載的取消下載，Edge 的暫存檔一併刪除。
  收回比原訊息先到時要留下記號，避免原訊息晚到又被存進來。
- **E2 編輯**：以事件時間判斷新舊，較舊的編輯不可蓋掉較新的內容；已收回的訊息不可被編輯復原。
- **E3 傳遞與顯示**：推送與輪詢兩條通道都要支援。舊版 Core 沒有新端點時，事件**留在佇列並警告**，不可丟棄。
  已開啟的聊天頁目前只抓新訊息（`chat.js:2543`），要新增「已變動訊息」的更新機制；
  側欄預覽、搜尋、遮蔽、加密一併檢查。
- **E4 外部來源媒體**：直接標為無法下載。不由伺服器去抓外部網址，避免被利用來存取內網。
- **併案**：`BACKLOG.md` 第 1 項（加入群組事件）也要改同一條傳遞管線，格式一次設計；
  是否實作取決於 Q1 對群組資訊的結論。

---

## 升級與回退

| 項目 | 順序 | 回退 |
|---|---|---|
| A～C | 任一台可單獨升級，設定檔不用改（唯一例外：仍在使用樣板佔位值的站台會被 C2 擋下，那種站台原本就送不出訊息） | 換回舊成品 |
| D | nginx 先架好並用 `curl` 驗過 → 補來源清單 → 才改 LINE 的網址 | 把 LINE 網址改回原位址 |
| E | 先備份資料庫 → 先升 Core 再升 Edge | 還原備份。備份含收回前的內容，還原後要重新刪除 |

## 明確不做（本輪）

| 項目 | 理由 |
|---|---|
| 自動換發短效 token | 只省一個後台操作，卻要改代理、啟動驗證、設定頁；經代理時 secret 也會多一段傳輸 |
| 檢視端開放外網、登入機制 | 需要獨立設計，見 Q2 |
| 檢視端掛在 nginx 子路徑 | 要改程式；用獨立網域即可避開 |
| Windows 版 nginx | 官方列為 beta |
| `/api/ingest` 經過 nginx | 內網流量直連即可，經過要另調 300MB 上限與逾時 |
| 更換貼圖來源 | 目前用的圖檔網址不是官方支援的用法，但沒有官方替代；失效時只影響貼圖顯示 |
| 引用回覆、多圖分組、提及等新欄位 | 不影響收錄正確性；完成 E 後再評估 |

---

## 自查紀錄

### 基準測試（2026-12-30，macOS）
- .NET：1496 項中 1411 通過、85 失敗。失敗全是 Edge 需要 Windows 的加密功能；
  改用明文測試設定重跑相關 7 個類別，136／136 通過。**Windows 上的全量結果未驗證。**
- Node：27／27 通過。
- `dotnet publish`：成功，69MB。

### 已實測
在暫存副本以假金鑰執行，環境 macOS＋Kestrel，未連 LINE：最小設定可用、三台串接、白名單三種組合、
子路徑失效、設定檔被打包、轉檔卡住（假 LINE 伺服器）、警告不觸發、斷線掉訊息與 `EdgeProxy` 修法、
Edge 設定檔改名後以 AllInOne 啟動。

### 未實測
- 所有 nginx 設定與指令稿。
- 所有 Windows／IIS 步驟，包含 500.30 的實際畫面，以及 IIS 上斷線時的行為。
- `dotnet ef` 指令、SQL Server 路徑、Viewer 精簡樣板。
- LINE 的 webhook 設定 API（依官方文件，未實際呼叫）。
- 目標操作數 20 是推算值。

### 外部資料
LINE Developers 官方文件與公告、LINE User Data Policy（2023-10-01 版）、nginx.org、Microsoft Learn，
2026-12-30 讀取。nginx 當時穩定版 1.30.9、主線版 1.31.11。

### 複檢

複檢完成，修正五項：
1. 初稿把 Edge 的 `Deployment:Mode` 也列為可拿掉，實測會安靜地跑成錯誤角色，改為保留（C1）。
2. 初稿把「LINE 逾時就斷線」寫成事實，官方沒有明說，改標推定（A4）。
3. A1 的排除規則與 C4 的「成品自帶樣板」會互相抵觸，寫明各自範圍。
4. B6 的清單會被 C5 改變，寫明先後關係。
5. 批次 E 的回退寫反：還原備份會把已收回的內容帶回來，已更正。

盤點結果另由獨立代理逐項反向驗證；被推翻或證據不足的說法沒有寫進本文件。

## 體檢交接

（實作完成後填寫：全量測試結果、與基準的差異、未驗證項目。）
