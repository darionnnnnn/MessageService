# SETUP-1 規劃：LINE 規格對齊、設定參數簡化、可增刪分層與 nginx 前端

> 狀態：**實作中**（2026-12-31 開工）。進度見〈執行紀錄〉。
> 基準：`master`＝`dev`＝`9d5b508`。實作分支 `feature/setup-1-impl`（從 `dev` 開，帶入 `feature/setup-1` 的規劃文件）。
> 合併紀律：本輪**只有使用者明說合併才合併**，完工後停在本分支等指示。
> 附件：[deploy/nginx/](../../deploy/nginx/)（nginx 樣板、[Windows 安裝說明](../../deploy/nginx/windows-install.md)、可重跑的檢查），都已在 Windows 實測。

## 結論摘要

1. **全新的 SQL Server 資料庫建不起來**（本次複審新發現，已重現）。獨立的 Viewer、三台架構目前都架不成；單機填了 SQL Server 會安靜地改用本機 SQLite。修法很小，列為第一項（A0）。
2. **LINE**：現用的端點、網域、token、流量限制都不用改。要補的是「收回」「編輯」兩種事件，以及已經走不通的 channel 建立教學。
3. **設定參數**：樣板從 39 個鍵減到 **16 個**。**真正要填的值已接近下限**：單機 3 個、兩台 7 個減不下去，剩下的全是金鑰、主機位址與白名單。能再省的是較複雜的組合，最多 16 → 13 個。
4. **分層**：nginx、EdgeProxy、Edge、Core、Viewer 都能增減，程式幾乎不用改。要補的是雙向的切換步驟（D5，共 11 種）。
5. **nginx**：Windows 版可行。每一層是一行開關，預設只收 webhook。安裝說明已逐段照貼實測過。

## 定案紀錄

| 題目 | 定案 |
|---|---|
| nginx 位置 | 放在最前面；維持原設計，每一層都可依需求增減。`EdgeProxy` 保留 |
| nginx 主機 | Windows 版。樣板結構保留日後 Docker／Linux 的可能，本輪不做 |
| 收回的訊息 | 保留原文，改灰字，後面加「(已刪除)」 |
| 簡化範圍 | 部署仍走 IIS 服務，不做安裝指令稿、zip、網頁精靈。重點是設定參數 |
| 測試環境 | UTM 的 Windows 虛擬機 |
| 合併 | `dev` 已先併入 `master` 一版；本輪等使用者指示 |

### 依建議採用（使用者未提出異議，隨時可改）

| # | 問題 | 作法 |
|---|---|---|
| P1 | 編輯過的訊息怎麼顯示？ | 覆蓋成新內容，後面加「(已編輯)」。與收回共用同一條管線，不要的話只拿掉一個分支 |
| P2 | SQL Server 的實機驗證放在哪裡？ | GitHub Actions 的 Windows 主機，用內建的 LocalDB。測試機是 ARM 版 Windows，裝不了 SQL Server；repo 公開，Actions 免費 |

## 批次總覽

| 批次 | 內容 | 規模 | 相依 |
|---|---|---|---|
| A | 必修缺陷（A0～A7，8 項） | 中 | 無，可先動工。A0 最先 |
| C | 設定參數簡化（C1～C6） | 中 | A7 先做，否則改好的錯誤訊息在 IIS 上看不到 |
| D | 可增刪分層與 nginx（D1～D6） | 中，以設定與文件為主 | A0、A4、A6、C2、C3 |
| B | 文件校正（B1～B8） | 小 | 與 C、D 的文件一起定稿 |
| E | LINE 收回與編輯（S1～S7） | 大，含資料庫 migration | A0、A3 |

順序：**A → C → D → B → E**。E 可以獨立成下一輪。
委派模型：E 與 A0、A4～A6 用 Sonnet；樣板、文件、鍵清單測試用 Haiku。主代理逐段重跑驗收，不採信回報。

### 驗收通則

每一項都有驗收表，寫明「怎麼測」「通過條件」「環境」。環境代號：**Mac**＝開發機；**VM**＝UTM 的 Windows 虛擬機；**CI**＝GitHub Actions 的 Windows 主機，用內建的 LocalDB 當真 SQL Server。

1. **先紅後綠**：標 🔴 的案例，要先在未修改的程式上跑出失敗，再修到通過。跑不出失敗，代表測試沒測到東西。
2. **定向測試要看通過數**：篩選詞打錯時 `dotnet test` 照樣回報成功（已實測）。通過數必須大於 0，而且不少於表列案例數。
3. **全量以 VM 為準**：0 失敗、總數不少於 1496。Mac 有 85 項因為需要 Windows 加密功能而失敗，屬預期；以失敗清單比對，不得新增。
4. Node 測試不少於 27 項、全部通過。
5. 每個段落驗證通過就 commit 並推到本輪分支（使用者 2026-12-31 指示）。標 CI 的案例推上去後看一次結果，**沒過就先修**，不進下一批。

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
含 Viewer 的組合要等 A0 修好才架得起來。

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

### A0. SQL Server 全新資料庫建不起來

**現況（已重現）**：第 4 個 migration `20260729071045_ViewerSettingsFixedSingletonId` 要把 `Id` 從自動編號改成一般欄位，
EF Core 對 SQL Server 直接拒絕執行，後面 18 個都跑不到。這份 migration 從 2026-08-13 加入時就是壞的，
現有測試只比對模型、沒有真的產生指令，所以一直沒發現。

| 組合 | 現在的結果 |
|---|---|
| Core 用 SQL Server、`dotnet ef database update` | 啟動或執行失敗 |
| AllInOne 填了 SQL Server | **安靜地改用本機 SQLite**，只有主機狀態頁顯示救援模式 |
| Viewer | 沒有可連的資料庫 |

**定案**
- 直接改這一份 migration：拿掉主鍵 → 刪掉 `Id` → 加回不自動編號、預設 1 的 `Id` → 加回主鍵。降版的 `Down` 有一樣的問題，一起改。
  可以直接改舊檔，因為沒有任何資料庫曾經成功套用過它。已在暫存副本試過：升級與降版的 22 個都能產生指令，模型沒有落差。
- 加一條守門測試：每一個 SQL Server migration 的升級與降版都要能產生指令，不需要連線。批次 E 的新 migration 也由它把關。
- 加一組連真 SQL Server 的整合測試，連線字串由環境變數提供，沒有就略過。由 GitHub Actions 執行，只在動到資料層時觸發，
  而且只跑這一個測試類別，其餘以 VM 的全量為準。用 GitHub Windows 主機內建的 LocalDB，不需要密碼，也不必下載資料庫映像。
  **所以本文件凡是環境標 CI 的案例，真 SQL Server 的版本一律寫在 `SqlServerIntegrationTests` 裡**，寫在別的類別不會被執行。
- Viewer 的資料庫權限說明改成 `db_datareader` 加 `db_datawriter`。現有清單漏了規則與刪除群組要用的資料表，照著給會在操作時才出錯。

**會受影響的人**：單機填了 SQL Server、實際上一直跑在本機 SQLite 的站台。升級後會切到 SQL Server，**畫面看起來像訊息全部不見**。
訊息還在本機檔案裡，啟動 log 也會警告，但不會自動搬。升級前的檢查寫在〈升級與回退〉。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `MessageDbMigrationsConsistencyTests` 加「每個 SQL Server migration 的升級與降版都能產生指令」 | 現行版只有第 4 個失敗；修正後 22 個全過，模型無落差 | Mac |
| 新增 `SqlServerIntegrationTests`：空資料庫啟動 AllInOne，送一則簽章訊息（先紅後綠由上一列負責） | migration 紀錄的筆數等於程式裡的 migration 數；訊息查得到；主機狀態不是救援模式 | CI |
| 同上，先塞入前 3 個 migration 與一列設定，再升級 | 升級成功，那列設定的 `Id` 為 1、內容不變 | CI |
| 同上，另起一個 Viewer 用只有兩個角色的帳號連同一顆資料庫 | 看得到訊息；能新增規則、能刪群組 | CI |
| `Down` 後再 `Up` | 兩次都成功 | CI |

### A1. 機密設定檔不進版控、不進成品

**現況（已實測）**：`.gitignore:24` 與 `MessageService.Web.csproj:34` 只排除無後綴的 `appsettings.Production.json`。
實際使用的 `appsettings.Production.<模式>.json` 與 `Db/edge-settings.dat` 都沒被 git 忽略，後綴設定檔還會被打包進成品。
版控歷史裡沒有發現填過的真實金鑰。

**定案**
- 忽略 `MessageService.Web/` 底下的 `appsettings.Production*.json` 與 `Db/`；`deploy/` 樣板維持受版控。
- csproj 以萬用字元排除上述檔案，`appsettings.Development.json` 也不進成品，其中的個人絕對路徑改為相對路徑。

**會受影響的人**
- 把後綴檔放在專案目錄、靠 publish 帶到主機的人：全新主機會啟動失敗，原因由 A7 寫進 log。
- 用同步刪除方式發佈的人（robocopy `/MIR` 之類）：成品裡不再有設定檔，**主機上那份會被當成多餘檔案刪掉**。
  指南要寫明先備份，並加上 `/XF appsettings.Production*.json /XD Db logs`。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `git check-ignore -v` 測五種後綴檔與 `edge-settings.dat` | 全部命中；`deploy/` 五份樣板不命中 | Mac |
| 🔴 副本放入五種後綴檔後 publish，搜尋成品 | 沒有 `appsettings.Production*`、`appsettings.Development.json` | Mac |
| 同上，另放入 `Db/edge-settings.dat` | 成品沒有 `Db/`（現在就不會進成品，保護既有行為） | Mac |
| 搜尋程式與設定檔裡的個人絕對路徑（`Users\` 與 `/Users/`） | 0 筆 | Mac |
| 照指南的 robocopy 參數重佈一次 | 主機上的設定檔與 `Db` 都還在 | VM |

### A2. 有弱點的相依套件

`System.Security.Cryptography.Pkcs 9.0.4` 有 High（GHSA-846f-f764-76mx）與 Moderate（GHSA-2fmv-rv2c-59x7），
由 EF Core SqlServer 10.0.10 間接帶入。先看上游修補版是否已換掉，沒有就直接指定修補版。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `dotnet list package --vulnerable --include-transitive`，改前改後各一次 | 改前列出 2 筆（證明查得到），改後 0 筆 | Mac（要能連 nuget） |
| 全量測試 | 見通則 3 | VM |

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

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `LineContentClientTests`：假伺服器回 202 | 不寫入內容並進入重試 | Mac |
| 🔴 `ContentDownloadServiceTests`：轉檔查詢回 410 | 狀態變成失敗，不再是待下載 | Mac |
| 🔴 同上：下載回 410 | 下載請求**恰好 1 次**（現在 3 次） | Mac |
| 同上：轉檔回 401 後換成正確 token；下載回 404、500 | 前者恢復下載；後者照舊 3 次（保護既有行為） | Mac |
| Edge＋Core 加假代理，推送與拉取各送一則會回 410 的影片 | 兩種模式的 Core 都顯示失敗，重掃 10 次後停止 | Mac |

### A4. LINE 逾時斷線時不掉訊息

**現況（已實測，IIS，對方等 2 秒就斷線）**

| 情境 | 存入 |
|---|---|
| 原版，冷啟動中直連 | **0／5** |
| 原版，前面加 nginx（預設設定） | 0／2 |
| 原版，前面加 nginx 並開 `proxy_ignore_client_abort` | 2／2 |
| 修改後，冷啟動中直連 | **3／3** |
| 修改後，經 `EdgeProxy`，後端停頓 3 秒（macOS） | 5／5 |

`deploy/Set-AppPool.ps1` 已經設定常駐與不閒置，但**回收、更新、重開機後的第一次啟動**仍要約 7 秒。
原因是讀內文、寫入與轉發都用了請求本身的取消訊號，LINE 一斷線就一起取消，而且被當成正常取消吞掉，log 完全沒有痕跡。
LINE 官方只說 2 秒沒回算逾時，沒說會不會同時切斷連線，「會斷線」是推定。

**定案**
- `LineWebhookController`：讀內文與 `HandleAsync` 不使用請求的取消訊號；兩個 `when (ex is not OperationCanceledException)` 一併拿掉。
- `EdgeProxyForwarderMiddleware.cs:70,91`：同樣處理，逾時由既有的 `TimeoutSeconds` 控制。**第 97 行那段取消例外的攔截要刪掉**，
  否則 LINE 斷線後才發生的轉發逾時仍會無聲消失。刪掉後走一般錯誤路徑：回 502 並記 Warning。
- 不改 `CancelledRequestMiddleware`：兩條 webhook 路徑都不會再產生這種取消。`EdgeProxyLineForwarder` 是下載路徑，維持原樣。
- 內文大小上限維持不變。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `Middleware_ClientAborted_…` 改寫：對方已斷線、後端逾時 | 回 502 並記 1 則 Warning（現行版往外拋） | Mac |
| 🔴 `LineWebhookControllerTests`：取消訊號已觸發時送簽章訊息 | 訊息寫入佇列 | Mac |
| 🔴 送訊腳本：回收集區後立刻送簽章訊息，2 秒斷線；直連與經 `EdgeProxy` 各 3 次 | 舊版 0 筆；新版每次都存入。每次都確認當下是冷啟動 | VM |
| 瀏覽器開檢視端後中途取消 | log 沒有新的 Warning（保護既有行為） | Mac |

### A5. 單機誤設拉取模式，訊息安靜地不落地

**現況（已在 IIS 重現）**：AllInOne 設了 `Ingest:Channel=Pull` 之後，webhook 照回 200，訊息停在本機暫存佇列，**永遠不會出現**。
啟動 log 還寫著這個設定「不會有任何效果」。把兩台併回一台時很容易把這個鍵帶過去。

**定案**：佇列轉發服務改成「角色是 Edge **而且**是拉取模式」才不註冊（`MessageServiceCoreServiceCollectionExtensions.cs:425`）。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `DeploymentModeTests`：AllInOne＋Pull 送一則訊息 | 訊息落地 | Mac |
| Edge＋Pull | 沒有轉發服務（保護既有行為） | Mac |
| 先用舊版累積 1 筆，再換新版啟動 | 資料庫 0 筆變 1 筆 | Mac |

### A6. 切換角色後，殘留的訊息沒人送

**現況（已在 IIS 重現）**：AllInOne 改成 Core 時，若佇列裡還有未送出的訊息，Core 不會處理它們。改回 AllInOne 才會送出。

**定案**
- 角色是 Core，**而且佇列檔案存在**，就註冊與收錄端相同的一組佇列元件，抽成一個私有方法由兩處共用。
  只看檔案在不在，不在註冊階段查內容；從來沒收過 webhook 的 Core 沒有這個檔案，行為不變。
- 舊佇列檔的欄位升級條件，改成「有佇列就升級」，不再綁定收錄端。
- 啟動後查一次筆數，大於 0 記一則 Warning。死信由轉發服務既有的 log 提醒。
- 測試用的 Core 站台要把佇列路徑指到暫存資料夾，避免讀到開發機殘留的檔案。

批次 E 的收回佇列放在同一個檔案裡，自動適用，不用另外處理。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 新增 `ResidualOutboxStartupTests`：殘留 1 筆的舊格式佇列檔，以 Core 啟動 | 訊息落地、佇列清空、Warning 含筆數 | Mac |
| 沒有佇列檔 | 沒有轉發服務，也**沒有建立**新的佇列檔 | Mac |
| 只有死信 | 啟動成功，死信還在，log 有提醒 | Mac |
| 殘留 1 筆時依 D5 步驟切換 | 訊息出現在檢視端 | VM |

### A7. 啟動失敗的原因寫進 log 檔

**現況（已在 IIS 實測）**：漏填金鑰時畫面是 500.30，`logs/` 的檔案是 **0 位元組**，原因只在 Windows 事件檢視器。
採用了哪一份設定檔、是什麼角色，也只印在主控台，IIS 上看不到。

**定案**
- 從 `Program.cs` 第一行就包起來，攔到例外先寫入 `logs/` 再原樣拋出。寫 log 本身失敗時不可蓋掉原來的例外。
- `dotnet ef` 刻意中止主機的 `HostAbortedException` 不記。
- 寫完只做 flush，**不可關閉整個 log 系統**：測試會在同一個行程裡跑多個站台。
- 啟動成功時記一行：採用的設定檔名與角色。

已用原型試過五種情況，都符合下表。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 不填金鑰啟動 | log 檔含「需要設定 Line:ChannelSecret」，行程以失敗結束 | Mac＋VM |
| 🔴 設定檔多一個逗號；同時放兩份後綴檔 | log 檔分別含檔名與原因 | Mac |
| `logs/` 設成唯讀再不填金鑰啟動 | 原本的例外仍完整出現在主控台 | Mac |
| 正常啟動 | 沒有「啟動失敗」，有設定檔名與角色 | Mac＋VM |
| 丟出 `HostAbortedException` 的單元測試 | 不寫 log | Mac |

---
## 批次 C：設定參數簡化

鍵名全部沿用，**既有設定檔不用改**。原則：明寫的值永遠優先，只有「完全沒寫」時才推導。

### C1. 樣板只留 16 個鍵
佔位值（`core-host.example` 之類）改成空字串，範例值寫在註解。註解只講「填什麼」，細節連到設定參考文件，不重複寫。
三台組合的 Core 不必再寫 `Viewer:Enabled=false`：白名單留空就是全部擋下。

**測試注意**：Edge 在 Mac 上會先因為沒有 Windows 加密功能而啟動失敗，看起來像「有擋到」，其實沒測到。
測試要注入 `EdgeAdmin:AllowPlaintextSettings=true`，但不寫進樣板。

**Edge 的 `Deployment:Mode` 必須保留（已實測）**：拿掉之後若檔名被改成無後綴，
Edge 會安靜地以 AllInOne 啟動，把訊息存在本機、不送往 Core。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 新增 `DeployTemplateTests`：讀 `deploy/` 五份樣板 | 鍵清單逐字相符，合計 16 個 | Mac |
| 同上：原樣啟動 | 五份都啟動失敗，**訊息含該填的鍵名**，不能只看有沒有失敗 | Mac |
| 同上：填入測試值後啟動 | `/healthz` 回 200；Core 白名單留空時檢視端回 403 | Mac＋VM |

### C2. 只填代理 IP 就啟用轉送標頭

| `UseForwardedHeaders` | 代理清單 | 結果 |
|---|---|---|
| 沒寫 | 有值 | **啟用**，記 Information |
| 沒寫 | 空 | 不啟用（現況） |
| `false` | 有值 | 不啟用，記 Warning |
| `true` | 空 | 啟用，但只信任本機的代理；記 Warning 說明 |

- 要從 `appsettings.json:23` 移除寫死的 `false`，否則分不出「沒寫」。
- 現有的空清單警告永遠不會觸發（`MessageServiceRequestPipelineExtensions.cs:86`，框架預設就含本機），改成直接看設定檔的陣列。
- **防止全開的執行期警告**：標頭處理完之後，請求**仍然帶著 `X-Forwarded-For`**，代表前面有代理但沒被信任，記一則 Warning，每小時最多一次。
  不論沒啟用、啟用但清單空白、代理 IP 填錯，這一個條件都抓得到（三種都已實測）。
  只在檢視端白名單那條路徑檢查，用選項旗標指定，不比對名稱字串；時間注入 `TimeProvider`。只警告不阻擋，因為使用者端的公司代理也會加這個標頭。

**升級時行為會變的站台**：填了代理清單卻沒開開關的站台，會開始採信代理轉來的來源 IP。清單裡有打錯的值時，
以前沒人讀所以沒事，升級後會啟動失敗並指出是哪一個值。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 新增 `ForwardedHeadersInferenceTests`（要載入真的 `appsettings.json`）：只填代理 IP | 經代理、來源在白名單 → 200；同樣標頭但不是從代理來 → 403 | Mac |
| 🔴 上表第三、四列 | 啟用與否相符；各記 1 則 Warning（現在都是 0 則） | Mac |
| 上表第二列 | 不啟用、沒有 Warning（保護既有行為） | Mac |
| 偽造 `X-Forwarded-For` 打檢視端、ingest、webhook 來源限制 | 三種都過不去 | Mac |
| 🔴 沒啟用時帶標頭連打 100 次，再把時間撥快一小時 | 先 1 則 Warning，之後第 2 則；不帶標頭 0 則 | Mac |
| 清單填 `abc` | 啟動失敗，訊息含 `abc` | Mac |

### C3. 只填代理網址就走代理

| `Line:OutboundVia` | 代理網址 | 結果 |
|---|---|---|
| 沒寫 | 有值 | **走代理**，記 Information（只在這台會對外呼叫 LINE 時；`Core`、`Viewer` 用不到，記 Warning 說可以移除） |
| `Direct` | 有值 | 直連，記 Warning「網址被忽略」 |
| `EdgeProxy` | 空 | 啟動失敗（現況） |

- 在 `PostConfigure<LineOptions>` 一處補值，判斷依據是**設定檔原始值是否空白**，不改屬性型別。
- log 只在啟動時記，不放在補值的地方，否則每次熱重載都會重複。
- `EdgeAdminEndpoints.cs:271-275` 直接讀原始設定，要改讀 options，否則錯誤分頁會顯示錯的狀態。

**升級時行為會變的站台**：只填了網址、沒寫 `OutboundVia` 的手寫設定，會從直連變成走代理；
網址若又缺 `http://`，會啟動失敗。照樣板建的站台都有明寫 `Direct`，不受影響。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `LineHttpClientRegistrationTests`：只填網址，送一則圖片訊息，網址指向假代理 | 假代理收到下載請求 | Mac |
| 明寫 `Direct` 加網址 | 假代理 0 個請求，1 則 Warning | Mac |
| `EdgeProxy` 加空網址；網址缺 `http://` | 都啟動失敗，訊息含鍵名 | Mac |
| 🔴 `EdgeAdminEndpointsTests`：只填網址時看錯誤分頁 | 不再顯示「未使用 EdgeProxy」 | Mac |

### C4. 啟動檢查一次講完
- 缺漏一次全部列出，不是修一個才看到下一個。
- `Ingest:BaseUrl`、`EdgeBaseUrl` 補網址格式檢查，**只檢查這個角色實際會用到的**。
- **用不到的網址寫錯不可擋住啟動**。現在會：單機填了 `Ingest:BaseUrl=192.0.2.10/x`（漏了 `http://`），站台就起不來，錯誤訊息也沒說是哪個鍵（已實測）。
  原因是三個背景服務建立時都會解析它，只為了在 log 顯示目標（`HeartbeatService.cs:24`、`OutboxForwarderService.cs:31`、`ProfileRefreshService.cs:26,30`）。
  三處改用同一個「只供顯示、解析不了就原樣印出」的方法。
- 缺 `Ingest:ApiKey` 時說明要與哪一台相同。
- 新增警告：Edge 是拉取模式但白名單空白；AllInOne 卻填了 `Ingest:BaseUrl`（可能是 Edge 設定檔改了名）；
  有加密金鑰但沒啟用加密。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `DeploymentValidatorTests`：AllInOne 全空 | 一則訊息同時含兩把金鑰的鍵名 | Mac |
| 🔴 會用到的網址寫錯 | 啟動失敗，訊息含鍵名 | Mac |
| 🔴 用不到的網址寫錯：AllInOne 填 `Ingest:BaseUrl=192.0.2.10/x`，**背景心跳要開著** | 照樣啟動，`/healthz` 回 200，記 1 則警告 | Mac |
| 🔴 三則新警告各一正一反 | 該出現的出現，不該出現的沒有；依 D5 併回 AllInOne 的設定不觸發 | Mac |

### C5. 被白名單擋下時說明原因
瀏覽器開頁面被擋時，用純文字顯示來源 IP 與該填的鍵，並附一句「若這是路由器或代理主機的位址，不要填入」。API 請求維持現狀。

**必要防護**：與 C2 用同一個判斷。標頭處理後仍帶 `X-Forwarded-For` 時，看到的是代理主機的 IP，照填等於對所有人開放。
這時改顯示「前面有代理，請檢查 `ForwardedHeaders:KnownProxies`」，**不顯示 IP**。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `IpAllowlistMiddlewareTests`：一般被擋 | 內容含來源 IP 與 `Viewer:AllowedClientIps`；IP 是可直接照填的 IPv4 寫法；中文不亂碼 | Mac |
| 🔴 沒啟用、清單空白、代理 IP 填錯三種情況 | 都提示 `KnownProxies`，內容**不含任何 IP** | Mac |
| 檢視端 API、ingest、edge、edge-admin 被擋 | 回應與現況相同 | Mac |

### C6. 設定文件分成主表與進階
README 只留主表 18 個鍵，依「一定要填／加了某一層才填」分組。其餘 46 個移到新文件 `docs/SETTINGS.md`，
並列入 `CLAUDE.md` 的現行文件清單。

**測試怎麼取得「程式裡的設定鍵」**：不手寫清單，否則日後新增的鍵抓不到。從三個來源自動收集：
各個 Options 類別的屬性、程式碼裡直接用字串讀的鍵、四份來源白名單的區段名稱。已試跑，三者合計正好 64 個。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 新增 `SettingsReferenceDocTests`：程式裡的設定鍵對照兩份文件 | 每個鍵恰好出現在一處；主表 18 個；文件沒有程式不存在的鍵 | Mac |
| 從文件刪掉一列再跑；在 Options 類別加一個屬性、在程式裡加一個字串直讀的鍵，各跑一次 | 三次都失敗（證明守得住），之後還原 | Mac |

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

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| webhook 的四種前端各送一則簽章訊息 | 四則都存入 | VM |
| LINE 對外請求的四種路徑各抓一張圖（假 LINE） | 四張都完成下載。直連 LINE 本身無法測，以假上游代替 | VM |

### D2. 樣板 `deploy/nginx/`

`site.conf` 是唯一要改的檔案，每一層是一行 `include`，**預設只開 webhook**。
repo 裡放的是 `site.conf.example`，安裝時複製成 `site.conf`，日後更新樣板就不會蓋掉使用者的設定。

| 檔案 | 層 |
|---|---|
| `ms/webhook.conf` | 收 webhook。只收 POST、512KB、不重試、LINE 斷線仍送完 |
| `ms/line-direct.conf` | LINE 對外請求，nginx 直接連 LINE。網域寫死，驗證 LINE 的憑證 |
| `ms/line-via-proxy.conf` | LINE 對外請求，轉給 `EdgeProxy`（與上一個二選一）。範例位址是 https，因為這段帶著 LINE 的 token |
| `ms/viewer.conf` | 檢視端，限指定網段 |

保留 Docker／Linux 的方式：路由檔不含 Windows 路徑，日後只換 `site.conf` 與常駐方式。

**CA 清單**：只收 webhook、後端走內網 http 時不需要。啟用 LINE 對外請求，或後端填 https 時才要準備。
後端填 https 時，要把 `site.conf` [2] 的驗證開關打開，註解有寫。

**Edge 端的代理網址必須填 `https://<nginx 的對外網域>`**：樣板只聽 443，而且網域不符（包含直接打 IP）一律關閉連線。
Edge 沒有外網時，要讓這個網域在內網解析到 nginx，並確認 nginx 看到的來源就是 `site.conf` 填的 Edge IP。

**與 `EdgeProxy` 不同之處**：非 POST 回 405（原 404）；後端逾時回 504（原 502）；`/healthz` 限 Edge 與檢視端網段；
沒有錯誤清單，要看 nginx 的 `error.log`。

**監控**：nginx 的 `/healthz` 只代表 nginx 活著，後端要直接打後端的 `/healthz` 與 `/healthz/ready`。
設定頁顯示代理「可達」也不代表連得到 LINE，要用設定頁的連線測試確認。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 從 `deploy/nginx` 執行 `test/run.ps1` | 結束碼 0：63 條與預期逐行相同；經 `EdgeProxy` 的 6 條通過；只開 webhook 時不需要 CA 清單 | VM |
| 把 512KB 上限改成 1MB 再跑一次 | 結束碼不是 0，而且指出是哪一條（已試過，抓得到） | VM |

### D3. 需要改的程式：一個欄位
Edge 設定頁靠 `/proxy-admin/errors` 判斷代理是否可用。nginx 直接連 LINE 時，由 `line-direct.conf` 自己回一份狀態，
程式只要把 `ProxyAdminErrorsResponse.ProcessStartTimeUtc` 改成可為空；畫面已支援「未取得啟動時間」。
狀態寫在對外請求那一層的檔案裡，所以沒開那一層時不會誤報可用。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 🔴 `EdgeProxyStatusProbeTests`：回應沒有啟動時間 | 可達，啟動時間為空。現行版會得到西元 1 年 | Mac |
| 同上：完整的 `EdgeProxy` 回應 | 啟動時間等於原值 | Mac |
| 開關 `line-direct.conf` 後看 Edge 的狀態 | 開啟時可達、關閉時不可達；畫面沒有 `0001` | VM |

### D4. 在 Windows 上常駐

完整指令在 [windows-install.md](../../deploy/nginx/windows-install.md)，逐段照貼就能裝好（已實測）。它跟樣板放在一起，部署指南以連結帶過，不重複寫一份。
用 Windows 內建的工作排程器，不需要第三方工具：

| 工作 | 執行帳號 | 用途 |
|---|---|---|
| `ms-nginx` | LOCAL SERVICE | 開機啟動，執行時間不限；每分鐘檢查一次，整個程式不見時重新啟動 |
| `ms-nginx-reload` | **SYSTEM** | 改設定、換憑證後重新載入 |
| `ms-nginx-quit` | **SYSTEM** | 正常停止 |
| `ms-nginx-logs` | **SYSTEM** | 每天清掉 30 天前的 access log；error.log 超過 50MB 時換新檔 |

實測發現、說明裡都已寫明的陷阱：
- **系統管理員直接下 `nginx -s reload` 會被拒絕**，用同一個 LOCAL SERVICE 帳號也一樣，只有 SYSTEM 可以。檢查語法的 `nginx -t` 則沒問題。
- 排程器內建的「失敗時重新啟動」**不會**把被強制結束的 nginx 拉起來，所以改用每分鐘觸發一次；已在執行時不會重複啟動。
- **只有主程序死掉時，殘留的工作行程會用舊設定一直服務**，正常停止也停不掉它。停止步驟的最後一行會清掉它。
- 停止前要先停用 `ms-nginx`，否則一分鐘內會被重新啟動。
- 要開防火牆 443。沒開時從外面連不到，本機測試卻都正常。
- 設定檔寫壞時重新載入會失敗，但舊設定會繼續服務，不會中斷。

因為 SYSTEM 會執行 `nginx.exe`，程式與設定資料夾必須只有系統管理員能改；**放私鑰之前就要先收權限**。

**憑證**：nginx 用 PEM。憑證商通常會直接提供；只有 PFX 時用 OpenSSL 轉兩個檔，指令在安裝說明裡（已在 Mac 驗證）。
自動更新可用 win-acme 輸出 PEM，再觸發 `ms-nginx-reload`，要另外開 80 埠（未實測）。

**與 IIS 同一台**：兩者不能共用 443，nginx 會啟動失敗（已實測）。建議獨立一台。要同機時 IIS 改用別的埠，
而且 `ForwardedHeaders:KnownProxies` 一定要填 `127.0.0.1`、檢視端白名單**不可**含 `127.0.0.1`，否則任何人都進得來（已實測）。

官方把 Windows 版列為 beta，只有一個工作行程實際運作，適合本專案的小規模內部使用。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 用腳本把說明裡的指令原封取出執行 | 0 個錯誤；從 Mac 送沒簽章的請求得到 401 | VM |
| 強制結束整個 nginx | 90 秒內恢復服務，行程數仍是 2 | VM |
| 執行說明的「停止」步驟，先製造一個殘留的工作行程 | 行程 0 個，65 秒後仍是 0；重新啟動後恢復 | VM |
| 設定檔寫壞後重新載入 | 舊設定繼續服務 | VM |
| 放一個 31 天前與一個 29 天前的 access log、把 error.log 撐到 51MB，執行清理工作 | 只刪前者；error.log 換成新檔且服務不中斷 | VM |
| 用一般使用者寫入兩個資料夾 | 被拒絕 | VM |
| 重開機，不手動啟動任何東西 | 3 分鐘內 Mac 連得到。重開機前先徵得使用者同意 | VM |

### D5. 增減一層的步驟（寫進部署指南）

**先講兩個共用規則**

1. **「改 webhook 入口」是指改最靠近的上一層**：沒有前端就改 LINE 的 webhook 網址；前面有 nginx 就改它的 `site.conf` [4]；
   前面有 `EdgeProxy` 就改它的 `EdgeProxy:TargetBaseUrl`。改完都到 LINE Console 按 Verify。
   只有直接面對 LINE 的那台需要公開的 HTTPS 入口。
2. **有些設定存檔就生效，有些要回收集區**。改 `appsettings` 不會讓 IIS 自動重啟，漏了這步會以為改好了：

| 存檔就生效 | 要回收集區 |
|---|---|
| 三種來源白名單、webhook 來源限制、LINE 金鑰、`Line:OutboundVia` 與代理網址 | `ForwardedHeaders:*`、`UseForwardedHeaders`、`Viewer:Enabled`、`Ingest:ApiKey` 從無到有、`Ingest:BaseUrl`、`Ingest:EdgeBaseUrl`、`Ingest:Channel`、`EdgeProxy:TargetBaseUrl`、資料庫與連線字串 |

**Edge 用設定頁存過的項目，一律到設定頁改**：加密檔優先於 `appsettings`，改後者不會生效。

| # | 動作 | 步驟（依順序） |
|---|---|---|
| T1 | webhook 前加 nginx | 後面那台有開 webhook 來源限制時，先加 nginx 的 IP → 架好並驗證得到 401 → LINE 網址改指 nginx |
| T2 | 拿掉 webhook 的 nginx | 後面那台先有公開的 HTTPS 入口 → 放寬來源限制 → LINE 網址改指它 → 關掉那一行 `include`。不可直接停 nginx，它可能還負責其他層 |
| T3 | 加 `EdgeProxy` | 新機填 1 個值 → 後端的來源限制加上它的 IP → 改 webhook 入口 |
| T4 | 拿掉 `EdgeProxy` | 先把 LINE 對外請求改走別條路（T7）→ 後面那台有開 webhook 來源限制時，上一層是 nginx 就先加它的 IP，直接面對 LINE 就先放寬 → 直接面對 LINE 時備妥公開的 HTTPS 入口 → 改 webhook 入口，指到 `EdgeProxy` 後面那台 → 停用，並從來源限制移除它的 IP |
| T5 | 檢視端前加 nginx | 見下方步驟 |
| T6 | 拿掉檢視端的 nginx | 防火牆放行使用者直連後端 → 通知使用者改網址 → 關掉那一行 `include` 並重新載入 → **最後**才清掉後端的 `KnownProxies`、回收集區 |
| T7 | 切換 LINE 對外請求 | 見下方步驟 |
| T8 | 加 Viewer | 必須先用 SQL Server（A0）→ 原機若是 AllInOne，設 `Database:SqliteFallback=false` → 架新機（2 個值；有啟用加密時另填同一把 `Encryption:Key`）→ 檢視端前有 nginx 時，做表下的「換檢視端主機」→ 原機的檢視端白名單清空 |
| T9 | 拿掉 Viewer | 原機填 `Viewer:AllowedClientIps`，有寫 `Viewer:Enabled=false` 就移除並回收集區 → 沒有 nginx 就通知使用者改網址，有就做表下的「換檢視端主機」→ 停用新機 |
| T10 | AllInOne 拆成 Edge＋Core | 見下方步驟 |
| T11 | Edge＋Core 併回 AllInOne | 見下方步驟 |

**換檢視端主機（檢視端前有 nginx 時，T8、T9 用）**：目標主機先填 `Viewer:AllowedClientIps` 與 `ForwardedHeaders:KnownProxies`，回收集區 → 改 `site.conf` [4] 的檢視端後端，重新載入 → 才清空舊機白名單或停用舊機。使用者的網址不變。

**T5 檢視端前加 nginx**
1. nginx 對外開放時，先確認它看得到真實來源：用手機行動網路打 `https://網域/healthz`（會回 403），看 access log 第一欄。
   是手機的公網 IP 才可以繼續；**是路由器的內網 IP 就不可啟用**，否則外網任何人都進得來。
2. 後端填 `ForwardedHeaders:KnownProxies`＝nginx 的 IP，**回收集區**。白名單維持使用者網段，不要加 nginx 的 IP。
3. 填 `site.conf` [6]，打開 `viewer.conf`，重新載入。
4. 內部使用者用同一個網域開，內網 DNS 指到 nginx 的內網 IP。用 IP 開會被關閉連線。
5. 防火牆不讓使用者網段直連後端，Edge 與監控另外放行。

**T7 切換 LINE 對外請求**
1. 新路徑先開好，並設好允許清單：nginx 是 `site.conf` [5]，`EdgeProxy` 是 `EdgeProxy:AllowedClientIps`。
   填的是**直接連到它的那一層**的 IP。走 nginx 再到 `EdgeProxy` 時，前者填 Edge，後者填 nginx。
2. 改 Edge 的 `Line:OutboundProxyBaseUrl`；改回直連時清空。**設定檔裡明寫的 `Line:OutboundVia` 要一起改或刪掉**：
   舊樣板都明寫 `Direct`，只填網址的話仍然是直連，測試照樣成功，等到防火牆收掉外網才壞。
3. 設定頁做連線測試，再發一張圖片與一段影片，**並確認新路徑那台的 log 有收到請求**。
4. 關掉舊路徑。

**T10、T11 要跟著搬的設定**

| 設定 | 漏了會怎樣 |
|---|---|
| 兩把 LINE 金鑰 | 啟動失敗 |
| `WebhookSource:*`（有開 webhook 來源限制時） | **變成不限制**，沒有任何錯誤 |
| `Line:OutboundVia`、`Line:OutboundProxyBaseUrl`（對外請求走代理時） | 主機沒有外網時，媒體全部下載失敗 |
| 直接收到 Edge 請求的那一層，允許清單改成新主機的 IP（經 nginx 時只改 `site.conf` [5]，不動 `EdgeProxy`） | 同上，回 403 |

Edge 的設定可能存在加密檔裡（用設定頁改過的都是），不會出現在 `appsettings`，要逐項核對設定頁。

**T10 AllInOne 拆成 Edge＋Core**
1. 原機填 `Ingest:ApiKey` 與 `Ingest:AllowedClientIps`（Edge 的 IP），**回收集區**。
2. 架 Edge：搬上表的設定，`Ingest:BaseUrl` 指向原機。
   Edge 連不到原機、要用拉取模式時：原機另填 `Ingest:EdgeBaseUrl` 並回收集區；Edge 填 `Ingest:Channel=Pull` 與 `Ingest:AllowedClientIps`（原機的 IP）。都完成才做下一步。
3. 改 webhook 入口指到 Edge，送一則測試訊息，在檢視端看到才繼續。
4. 等原機佇列歸零 → 原機改成 Core，**保留原本的 `ConnectionStrings:Outbox` 與 `Sqlite`**，移除明寫的 `Line:OutboundHere`。

**T11 Edge＋Core 併回 AllInOne**
1. 沿用原 Core 的設定檔，補上表的設定。用 SQL Server 時加 `Database:SqliteFallback=false`，否則資料庫連不上時會改寫本機。
2. `Ingest:*` 全部保留（拉取模式包含 `EdgeBaseUrl`），移除明寫的 `Line:OutboundHere`，不要帶入 `Ingest:Channel`。
3. 停集區 → 檔名改成 AllInOne、檔內的 `Deployment:Mode` 一起改或刪掉 → 啟動。
4. 改 webhook 入口指到原機，送一則測試訊息。
5. 先等兩分鐘（「主機狀態」每分鐘才更新一次），再等 Edge 佇列歸零（檢視端設定頁「主機狀態」的佇列欄；死信與收回編輯另看 Edge 的 log）→ 停用 Edge。
   批次 E 上線後，那一欄不含收回與編輯，停用前另看 Edge 的 log 確認已清空。

**共同注意**
- **改角色要先停集區，改檔名，同時改掉或刪掉檔案裡的 `Deployment:Mode`，再啟動。** 兩者不一致會啟動失敗。執行中改檔名會立刻失去所有設定：檢視端 403、webhook 401（已在 IIS 實測）。
- 停集區期間的訊息要靠 LINE 重送，動手前先確認 webhook 重送已開。
- LINE 對外請求連續失敗約 2～3 小時後，那些媒體就不會再自動重試，切換後要立刻確認。
- 後端在 nginx 後面時，`Http:UseHttpsRedirection` 要維持關閉，否則 webhook 會收到轉址而失敗。
- 後端 IIS 站台要有一個不限主機名稱的內部繫結，nginx 才連得上。

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| T1～T4、T7、T10、T11 各走一次，**只照指南文字操作**。送訊腳本每秒 1 則貫穿全程，沒得到 200 的用同一個事件編號重送 | 送出的編號全部在資料庫、沒有重複；得到 200 的一則都不能少 | VM |
| T10、T11 在前面有 nginx 的架構再走一次 | 同上；停掉 Edge 後新訊息仍入庫；LINE 網址全程沒改 | VM |
| T10、T11 用拉取模式各走一次 | 同上 | Mac |
| T10、T11 之前先開 webhook 來源限制與對外代理 | 之後從不允許的來源打 webhook 仍得到 403；圖片下載完成，而且代理有收到請求 | VM |
| T5 完成後，用後端白名單內的 IP，以及 nginx 允許但後端白名單沒有的 IP，各開一次檢視端 | 內 200；外 403，而且後端 log 記的是該用戶端的 IP，不是 nginx 的。故意不回收集區時，這一條要失敗 | VM＋Mac |
| 檢視端前有 nginx 時走一次「換檢視端主機」（用兩個單機站台代替，資料庫不同沒關係） | 使用者網址不變；白名單內全程 200，白名單外全程 403 | VM＋Mac |
| T4 在後端有開來源限制時走一次 | 切換後訊息照樣入庫；從不允許的來源打仍得到 403 | VM |
| T5 第 1 步：從 Mac 打 `/healthz` | access log 第一欄是 Mac 的 IP | VM＋Mac |
| T6 完成後從白名單內外各直連一次 | 內 200、外 403；設定裡沒有殘留 `KnownProxies` | VM＋Mac |
| T7 在明寫 `Direct` 的舊設定檔上走一次 | 代理有收到圖片請求 | VM |
| T8、T9 用真 SQL Server，另含啟用加密一次 | Viewer 看得到原機收的訊息，不是亂碼；拿掉後原機看得到全部 | CI |

T8、T9 在 CI 只驗程式行為，IIS 上的操作步驟沒有環境可走，列入〈未實測〉。

### D6. 整體驗收
1. D1～D5 各表全部通過。
2. nginx → `EdgeProxy` → 後端，簽章訊息存入資料庫。
3. 檢視端安全性：Mac 用網段內 IP 開得到，換成網段外 IP 得到 403，而且後端沒有收到請求。
4. 部署指南定稿後，用全新的站台資料夾從頭照做一次，不需要指南以外的指令。

---

## 批次 B：文件校正

| # | 內容 | 位置 | 通過條件（以搜尋腳本檢查，Mac） |
|---|---|---|---|
| B1 | 建立 channel 改寫：註冊 Business ID → 建官方帳號 → OA Manager 啟用 Messaging API 並選 Provider（**選定後不能改**）→ 回 Console | `LINE-BOT-SETUP.md:31-50`、`DEPLOYMENT-GUIDE.md:74`、`README.md:141` | 三處都提到 OA Manager 與「選定後不能改」；`Create a Messaging API channel` 0 筆 |
| B2 | 更正好友敘述；補「一個群組只能有一個官方帳號」「多人聊天室不收」 | `README.md:303`、`LINE-BOT-SETUP.md:192,229,280-286,304` | 兩句都在；`沒把 Bot 加為好友`、`未加 Bot 好友`、`未加 bot 好友` 0 筆 |
| B3 | 重送開關移入必做；補「要先開 Error statistics aggregation 才查得到 webhook 錯誤」 | `LINE-BOT-SETUP.md` 步驟 3-3、指南 Part F | 必做段落含 `Webhook redelivery` 與 `Error statistics aggregation` |
| B4 | 過時敘述：換 token 不用重啟、log 範例、SQL Server 建表、無後綴檔名 | `LINE-BOT-SETUP.md:92,215-216,286,290`、`DEPLOYMENT-GUIDE.md:84,85,101,165,315,658,808` | `只有 SQL Server 需要手動建表`、`WebhookEventHandler|Saved`、`設定是啟動時讀取的`、`是在啟動時把 token 讀進` 都是 0 筆；文件裡的 log 範例在原始碼找得到 |
| B5 | 手動更新資料庫的指令補 `--connection`，並寫明要先安裝 `dotnet-ef`。主路徑仍是啟動時自動更新 | 指南 | 對舊版 SQLite 副本照指令執行：更新的是指定的檔案，舊資料筆數不變。需先徵得同意安裝 `dotnet-ef` 到暫存資料夾 |
| B6 | 指南 E5「拓撲轉換」改寫成 D5 的步驟 | `DEPLOYMENT-GUIDE.md:610-625` | 由 D5 的實走驗收 |
| B7 | **最快路徑補兩步**：最前面加「先完成 Part A（含允許 Bot 加入群組）」；Verify 之後加「開 Use webhook 與重送、把 Bot 邀進群組、發一則並在檢視端看到」。現在照 5 步做完，Verify 會成功但一則訊息都收不到 | `DEPLOYMENT-GUIDE.md:18-36` | 從全新資料夾照做，簽章訊息出現在檢視端（VM） |
| B8 | 受本輪影響的敘述：Core「沒有佇列」改為有殘留時會送完（A6）；`deploy/README.md` 提到的 `Viewer:Enabled=false`（C1）；`UseForwardedHeaders` 三處說明（C2）；`CLAUDE.md` 的文件清單與測試基線 | `DEPLOYMENT-MODES.md` 角色表、`deploy/README.md`、`README.md:263,274,286`、`LINE-BOT-SETUP.md:310`、`CLAUDE.md` | 逐條對照實作；`CLAUDE.md` 的基線等於 VM 全量的實際數字 |

**共同驗收**：所有頁內連結對得到標題（目前壞 2 個：`DEPLOYMENT-GUIDE.md:12,84`）；`CLAUDE.md` 列的過程用語在現行文件 0 筆新增。

---
## 批次 E：LINE 收回與編輯

### E1. 顯示規則

| 情況 | 顯示 |
|---|---|
| 文字被收回 | 原文變灰，後面加「(已刪除)」；內文連結也變灰 |
| 圖片、影片、語音、貼圖、檔案被收回 | 內容保留可開，只有媒體本身變淡，旁邊加「(已刪除)」 |
| 媒體還沒下載完就被收回 | 灰字「[圖片] (已刪除)」，不轉圈、不顯示紅色失敗 |
| 側欄預覽、搜尋結果 | 保留並在後面加「(已刪除)」。原文太長時只截斷原文，標記一定看得到 |
| 合併顯示的訊息 | 則數後加灰字「（N 則已刪除）」（暫定） |
| 編輯（P1 暫定） | 新內容，後面加「(已編輯)」。側欄與搜尋不標示 |

- 狀態用文字表達，不只靠顏色。灰字暫定 `#666666`，標記自帶白底（白底對比 5.74:1；直接放在藍色聊天底色上只有約 2.4:1，看不清）。
- 標記是獨立元素，不放在訊息文字裡，也不當成內文的一層，否則搜尋上色會誤抓。
- 側欄與搜尋的回應加一個布林欄位 `isUnsent`，前端依欄位顯示，不從文字判斷。
- 這是畫面改動，**實作前先問是否套用 `ui-ux-pro-max`**。

### E2. 資料

- `GroupMessages` 加三個可為空的欄位：`UnsentAt`、`EditedAt`、`ChangeSeq`，索引 `(GroupId, ChangeSeq)`。不回填。
- `ChangeSeq` 是**每個群組自己的流水號**，只增不減：套用變更時，在同一個指令裡以目前的毫秒時間為底，
  群組現有最大值不小於它時改用最大值加一。
  只用時間的話，主機時鐘被往回校正時新變更會比舊的還小；只用最大值加一的話，流水號最大的訊息被保留期清除後號碼會倒退重用。
  兩種情況開著的頁面都會漏收。已試過：SQLite 結果正確，SQL Server 也能翻成單一指令。
- **不改 `LineMessageId` 的型別、不加索引**：用既有的 `(GroupId, Id)` 由新往舊找。
  SQLite 實測單一群組 30 萬則，最差 54 毫秒。這樣就避開整張表改寫的升級風險。
- 新表 `PendingMessageChanges`：暫存還沒套用的變更，30 天後清除。文字比照訊息加密。
  唯一鍵是**群組＋訊息編號＋種類**，同一種重複到達時保留事件時間較新的。種類要在鍵裡，否則先編輯後收回時，收回會蓋掉編輯的內容。
- 所有要比較大小的時間欄位，在 SQLite 都要掛專案既有的時間轉換器，否則範圍查詢會失敗。

### E3. 套用規則

**只有一條路徑**：收到變更一律先寫進暫存表，再呼叫同一個「套用」方法。一般訊息落地後（包含判定為重複的那條路徑）也呼叫它。
兩邊都是先寫自己的、再查對方，所以不論誰先到都會套用。只刪除剛才套用的那一版。

| 情境 | 結果 |
|---|---|
| 收回重送 | 無變化 |
| 較舊的編輯晚到 | 略過 |
| 先編輯後收回 | 灰字顯示最後的內容 |
| 事件比原訊息先到 | 先存著，原訊息落地後立刻套用 |
| 訊息編號是空字串 | 收到 webhook 時就丟棄並記 log，否則會誤標同群組所有空編號的訊息 |
| 編輯內容是空值 | 不覆寫原文 |
| 其他群組有相同編號 | 不受影響 |

**套用失敗時怎麼補**
- 由變更觸發的：回報失敗，佇列照退避重試。
- 由一般訊息觸發的：不可擋住一般訊息，只記 log，暫存留著。每天的清理工作（`RetentionCleanupService`）在清除前，先把「原訊息已經存在」的暫存再套用一次，最遲隔天補上。
  補套用要逐筆攔截例外，整段失敗也只記 log，**不可中斷後面的清除**，否則過期訊息會從此不再被清掉（比照既有的 `DeleteOrphanBlobsAsync`）。
  不另開背景服務，因為要同時遇到「變更先到」和「資料庫當下出錯」才會走到這裡。

媒體不做特別處理：LINE 收回後回 410，由 A3 標為失敗，畫面只看收回狀態。

### E4. 傳遞

收回與編輯走**獨立的佇列表與端點**，不混進現有訊息通道。混進去的話，舊版 Core 會退回整批，連正常訊息一起卡住。

**內容**：`Kind`（收回／編輯）、`WebhookEventId`、`GroupId`、`LineMessageId`、`EventTimestamp`、`Text`（編輯才有）。

| Core 的回應 | Edge 怎麼處理 |
|---|---|
| `applied`（含已暫存、重複、較舊略過） | 刪除該筆 |
| `unsupported`、404、405（舊版 Core） | 保留，拉長間隔再試，每小時最多警告一次 |
| 400 | 進死信 |
| 其他錯誤 | 拉長間隔再試 |

任何回應都不影響一般訊息，也不觸發推送暫停。沒有成功送出時不可跳過等待，否則會空轉。

**推送暫停期間不送**：只看 `PushConfigured` 且不在 `PushPaused`，**不可呼叫 `ShouldAttemptPush()`**。
那個方法每放行一次就用掉一次探測機會（預設一小時一次），被收回事件用掉的話，一般訊息恢復推送就會晚一小時。
暫停期間的變更由 Core 的輪詢取走，恢復則靠既有的心跳與一般訊息。

| 環節 | 作法 |
|---|---|
| 本機佇列（AllInOne、Edge） | 新表 `SideEntries`，重試次數、下次時間、死信欄位與退避公式都沿用現有佇列。舊檔自動補建 |
| AllInOne | 用同一張表，由本機的轉發服務直接套用，不經過 HTTP |
| 推送 | `POST /api/ingest/side-events`，一次一筆。**沒有一般訊息待送時也要送** |
| 拉取 | 沿用現有的輪詢與確認：請求加一個可省略的「看得懂的種類」，回應加變更清單；確認時同時刪兩張表。Core 逐筆套用並各自攔截例外，失敗的只是不列入確認，一般訊息照常確認，否則整批會一直重送、新訊息進不來 |
| 積壓監控 | 只記 log，不進心跳、不加畫面。拉取模式的 Edge 沒有轉發服務，改在輪詢時記，每小時最多一次。由有積壓變成清空時也記一行，停用 Edge 前靠它確認（T11） |

`BACKLOG.md` 第 1 項（加入群組事件）日後可共用這條通道，本輪不做。

### E5. 已開啟的頁面即時變灰

- 新增 `GET api/groups/{groupId}/messages/changes`，掛在現有 3 秒輪詢上，看歷史訊息時也照常輪詢。
- 回應三個欄位：`messages`（看得到的完整內容）、`removedIds`（編輯後命中隱藏規則、應移除的編號，不含文字）、`changeCursor`（下一輪的起點）。
- **起點**：訊息清單的回應也帶 `changeCursor`，由伺服器在查訊息**之前**先讀該群組最大的 `ChangeSeq`，沒有就是 0。
  整頁重畫時採用它；往前或往後載入時不動目前的起點。
- **前進**：每一輪都改用伺服器回的 `changeCursor`，否則開了一整天的頁面，每 3 秒都會把開頁以來的變更全部重抓一次。
  伺服器先讀最大值再查列；有查到列就回最後一列的流水號，沒有就回剛才讀到的最大值。
- 用「大於等於」比對，依流水號排序，一次最多 200 筆。重複套用沒有副作用，所以每輪重送最後一筆沒關係。
- **移除 `removedIds` 時，不能只刪畫面上那一列**：同一則也要從快取與尾端合併的暫存（`chat.js` 的 `appendTail`、`trailingPendingCount`）拿掉，再重畫所在的列。
  否則下一則訊息進來時，會刪到前一則正常訊息，還會把該隱藏的內容畫回來。
- **前端只留一份訊息物件**：快取直接存原物件，變更時就地修改，再重畫該列。否則合併列會在下一則訊息進來時變回舊內容。
- 套用收回時，同時移除下載中的標記，否則下一步會閃出紅色失敗。內容仍留在待查清單：LINE 可能還是把它傳完，這時占位文字要換成媒體。
- 只改變動的文字節點，播放中的影片不中斷。
- 回傳內容與一般訊息走同一條組裝路徑，遮蔽、匿名、隱藏規則才會一致。
- 不即時處理、重新整理後才生效：合併分組重排、原本隱藏而編輯後該出現的訊息、已經打開的合併對話框。

### E6. 分段與驗收

S1 → S2 → S3 → S4 → S5；S6 接在 S2 後；S7 接在 S6 後。接收端（S3）先於產生端（S4）。
標 CI 的段落，要在 `SqlServerIntegrationTests` 加這些案例：由前一版升級、收回與原訊息兩種到達順序的套用（`ChangeSeq` 遞增）、從 `changes` 端點取回。
動工 S4 前，先把 LINE 官方文件的 `unsend` 與 `messageEdited` 範例 JSON（附網址與日期）存成測試資料，欄位名稱以它為準。

| 段 | 內容 | 怎麼測 | 通過條件 | 環境 |
|---|---|---|---|---|
| S1 | 欄位、索引、新表、兩種 migration | 新增 `MessageChangesMigrationTests`：由前一版升級；產生 SQL Server 指令；30 萬則查找 | 舊資料逐欄不變、三欄為空；指令有三個新欄位與索引，**沒有 `ALTER COLUMN`**；加密開啟時暫存文字是密文；時間範圍查詢可用；最差不超過 200 毫秒 | Mac＋CI |
| S2 | 套用規則、清除、群組刪除 | 新增 `MessageChangeApplierTests`、擴充 `GroupDeletionTests` | E3 七列各一正一反；一般訊息觸發的套用丟例外時，訊息仍落地，跑一次每日清理後補上；補套用本身一直丟例外時，過期訊息與逾 30 天的暫存仍照常清除；收回與原訊息兩種到達順序結果相同；只刪暫存表時一般訊息仍落地；29 天保留、31 天清除；刪群組後暫存 0 列、別的群組不動 | Mac＋CI |
| S3 | Core 接收端點 | 擴充 `IngestControllerTests`、`DeploymentModeTests` | 合法請求回 `applied` 且有變更；重送仍回 `applied`；沒金鑰或來源不符被擋；未知種類回 200 加 `unsupported`；Viewer 沒有此路由 | Mac |
| S4 | webhook 解析、本機佇列、AllInOne 套用、推送 | 新增 `UnsendEditWebhookTests`（官方範例加測試簽章）、擴充 `OutboxForwarderServiceTests` | 收回後 `UnsentAt` 有值、原文還在；編輯後文字更新；四種回應各照表處理；404 一小時只 1 則警告、一般訊息照送；沒有一般訊息時也會送；失敗時不空轉；推送暫停中不送，而且不用掉探測機會（暫停期滿後，一般訊息第一次就能探測） | Mac |
| S5 | 拉取通道 | 擴充 `EdgePullServiceTests`；用 `9d5b508` 建置的舊 Core 對新 Edge 實跑 | 舊 Core 拿到全部一般訊息、log 沒有解析錯誤，變更留在 Edge；換新 Core 後套用並清空；變更套用丟例外時，一般訊息仍被確認，下一輪拿得到新訊息 | Mac |
| S6 | 查詢端點、側欄、搜尋 | 擴充 `MessagesControllerTests`、`MessageSearchTests`、`GroupsControllerTests` | 編輯後仍受遮蔽；匿名不露真名；隱藏的只出現在 `removedIds`；流水號相同的兩筆不漏；250 筆變更分兩輪拿完、不漏；沒有新變更時，下一輪最多重送 1 筆；主機時間往回撥一天後再收回一則，仍然拿得到；別的群組不外漏 | Mac＋CI |
| S7 | 前端顯示 | `rules.test.js` 加判定案例；瀏覽器開兩個**都看得見的視窗**，以頁面元素斷言（切到背景的分頁本來就不輪詢，見 `chat.js:2545`） | E1 六列各一正一反；6 秒內兩個視窗都出現「(已刪除)」；背景分頁切回來後 6 秒內出現；再來一則訊息後不會變回原樣；影片是同一個元素且繼續播放；切換群組不串資料；沒有紅色失敗；尾端合併列的訊息被移除後再來一則，前一列還在、被移除的不再出現；375px 寬時標記完整可見 | Mac |

真實 LINE 群組的收回與編輯，需要使用者的帳號才能試，不列為完工條件，記在〈體檢交接〉。

---

## 整體影響檢查

| 改動 | 會牽動什麼 | 處置 |
|---|---|---|
| A0 修好 SQL Server | 一直跑在救援 SQLite 的單機，升級後會切到空的 SQL Server | 升級前檢查主機狀態頁；啟動 log 已有殘留警告 |
| A0 修好 SQL Server | 含 Viewer 的組合第一次真的能用，以前沒人走過這條路 | T8、T9 與 Viewer 權限放進 CI 測 |
| A1 成品不含設定檔 | 同步刪除式發佈會刪掉主機上的設定檔 | A1 驗收與指南 |
| A4 webhook 不隨斷線取消 | 斷線的請求會做完，每個請求多佔用一點時間 | 內文上限 512KB、`EdgeProxy` 有逾時，影響有限 |
| A6 Core 可能有轉發服務 | 角色表寫「Core 沒有佇列」 | B8 |
| C1 樣板拿掉 `SqliteFallback: true` | 程式預設就是啟用，行為不變 | 無 |
| C2 自動啟用轉送標頭 | 影響檢視端、ingest、webhook 來源限制三份白名單 | C2 驗收三種都測偽造 |
| C2、C5 | 同一個判斷用在兩處 | 只寫一次 |
| C3 自動走代理 | Edge 的 `/edge-admin` 狀態顯示 | C3 驗收 |
| C6 新增文件 | `CLAUDE.md` 的現行文件清單 | B8 |
| D nginx 在最前面 | 來源 IP、逾時、內文上限、轉址都多一層 | D2、D5 的共同注意；`run.ps1` |
| E 新欄位與新表 | 刪群組、保留期清除、加密、遮蔽、匿名、合併顯示 | S2、S6、S7 都有案例 |
| E 新的佇列表 | Edge 與 Core 可以不同版本 | S5 用舊版 Core 實跑 |

批次之間沒有互相衝突的契約。會先後改到同一個檔案的有：服務註冊（A5、A6、C3、E）、請求管線（C2、C5）、佇列轉發服務（A6、C4、E）、`appsettings` 樣板（A1、C1）。
依批次順序做，不並行。

## 設計原則

不新增框架或抽象層，能沿用的都沿用：

- **單一職責**：收回與編輯走自己的表與端點，不塞進一般訊息的信封。套用規則集中在一個類別。
- **不重複**：「代理沒被信任」的判斷只寫一次（C2、C5）；佇列元件註冊抽成一個方法（A6）；E 的退避、死信、輪詢都沿用現有的；設定說明只在一份文件寫完整版。
- **保持簡單**：A6 只看檔案在不在；C3 不改型別；E3 只有一條套用路徑；nginx 用內建排程器。
- **對擴充開放**：nginx 每一層是一行 `include`；變更事件以種類區分，日後加新事件不用改通道。
- 介面只在有兩個以上實作時才加：變更的送出端有直接寫入與 HTTP 兩種，其餘用具體類別。

---

## 升級與回退

**每次升級的通用步驟**
1. LINE Console 先確認 webhook 重送已開。
2. 看檢視端設定頁的「主機狀態」。**若顯示救援模式**，代表設定了 SQL Server 但實際在用本機 SQLite。
   要繼續用原本的資料，就先拿掉 `ConnectionStrings:SqlServer` 再升級；否則升級後會從空的 SQL Server 開始。
3. 停集區，整份備份站台目錄，包含設定檔與 `Db`。**資料庫不在站台目錄裡的要另外備份**：連線字串指到別處的 SQLite 檔，或 SQL Server 做一次資料庫備份。
4. 覆蓋程式檔（不要用同步刪除）→ 啟動 → `/healthz/ready` 回 200。

**回退**：停集區 → 用備份還原**程式檔**，`Db` 不還原 → 啟動。

| 項目 | 升級時另外注意 | 回退時另外注意 |
|---|---|---|
| A、C | 任一台可單獨升級，設定檔不用改。先檢查兩種例外：手寫設定只填了代理清單（C2）或只填了代理網址（C3） | **若已改用精簡寫法，要先補回 `UseForwardedHeaders=true` 與 `OutboundVia=EdgeProxy`**，否則檢視端全部 403、對外變直連 |
| D | nginx 先架好驗過，才改 LINE 網址 | 開了哪幾層，就用 D5 的 T2、T4、T6、T7 拿掉，順序照各項步驟：新路徑通了才關舊路徑 |
| E | 用 SQL Server 的 AllInOne 先設 `Database:SqliteFallback=false`，讓資料庫更新失敗看得見 → AllInOne 或 Core → Viewer → Edge | 新欄位可為空，舊版會略過；尚未送出的收回與編輯不會處理 |

| 怎麼測 | 通過條件 | 環境 |
|---|---|---|
| 以 `9d5b508` 建立有資料的站台，照步驟升級 | 舊訊息數不變、設定檔原封不動、新訊息存入 | VM |
| 升級並產生收回與編輯後，換回 `9d5b508` 的程式檔 | 能啟動、收訊、查得到新舊訊息 | Mac |
| 精簡寫法的站台回退：不補鍵、補鍵各一次 | 不補時檢視端 403；補回後 200 | Mac |

**推送時機**：每段驗證過就推到本輪分支，不合併。A0 的真 SQL Server 測試在推上去之後由 GitHub Actions 執行。

## 明確不做（本輪）

| 項目 | 理由 |
|---|---|
| 使用者資料政策相關內容 | 使用者定案略過 |
| 安裝指令稿、zip 發行、網頁精靈、LINE webhook 設定 API | 使用者定案部署不是瓶頸。nginx 的指令是可直接貼上的文件，不是安裝程式 |
| Docker／Linux 版 nginx | 只保留結構，日後再做 |
| 檢視端開放外網、登入機制 | 需要獨立設計。目前沒有登入，而且能刪除群組 |
| Edge 與 Core 之間經過 nginx | 媒體可達 300MB，要另調上限與逾時；內網直連即可 |
| 自動換發短效 token、外部來源媒體、引用與多圖分組等新欄位 | 不影響收錄正確性 |
| SQLite 搬到 SQL Server 的工具 | 沒有既有工具，加 Viewer 時需自行搬移，文件寫明 |
| 背景服務裡其他 `when (ex is not OperationCanceledException)` | 完工核對時發現 `EdgePullService` 的四處有實際後果，已在本輪修正（見〈執行紀錄〉）。其餘沒有後果的記在 `BACKLOG.md` |
| 在檢視端顯示收回與編輯的積壓 | 要改心跳協定與資料表，只為少見狀況不划算，記 log 即可 |

---

## 自查紀錄

### 測試基準
- .NET：Windows 虛擬機 **1496／1496 通過**（2 分 26 秒）。macOS 有 85 項因為需要 Windows 加密功能而失敗，屬預期。
- Node：27／27 通過。

### 在 Windows 11 ARM＋IIS＋nginx 1.31.11 實測
| 項目 | 結果 |
|---|---|
| 冷啟動掉訊息、程式修法、nginx 修法 | 見 A4 |
| 單機誤設拉取模式；切換角色後佇列殘留；執行中改設定檔名 | 三項都重現（A5、A6、D5） |
| nginx 攻擊測試 63 條：偽造網域、換行字元、路徑跳脫、偽造來源、大小上限、Range | 符合預期。15 種偽造網域都沒有連出去。樣板最後一次修改後已重跑 |
| 經 `EdgeProxy` 的對外請求 6 條，後端是 https 且憑證有兩層中繼 | 全部通過 |
| 憑證驗證：錯的 CA、名稱不符、中繼層數不足 | 都拒絕連線（502） |
| nginx → `EdgeProxy` → 後端 | 訊息存入，檢視端白名單正確，偽造來源被擋 |
| 後端在 IIS 子路徑 `/MSLine` | 兩邊前綴相同時網頁資源全部正常 |
| 安裝說明逐段照貼：權限、四個工作、防火牆、重新載入、清理、停止、重啟 | 0 個錯誤，從 Mac 連得到 |
| 整個 nginx 被強制結束 | 兩次分別在 36 秒與約 60 秒後自動恢復 |

LINE 上游用本機假伺服器代替，沒有連到真正的 LINE。測試內容已從虛擬機清除。

### 在 Mac 實測（暫存副本，未改 repo）
| 項目 | 結果 |
|---|---|
| 對假的 SQL Server 連線執行真正的 `Database.Migrate()` | 現行版在第 4 個失敗；修正後 22 個走完 |
| A7 原型：漏金鑰、設定檔語法錯、舊設定鍵、`logs/` 唯讀、正常啟動 | 前三種都寫進 log；唯讀時原例外完整；正常啟動不受影響。相關測試的失敗清單與修改前相同 |
| C2／C5 的判斷條件：沒啟用、清單空白、代理 IP 填錯、填對、沒有標頭 | 前三種標頭都還在，後兩種沒有 |
| 單機填了用不到、而且漏掉 `http://` 的網址 | 啟動失敗，關掉心跳也一樣（C4） |
| `ChangeSeq` 以單一指令設成群組最大值加一 | SQLite 結果正確；SQL Server 只確認能產生指令 |
| 從程式碼自動收集設定鍵 | 64 個，與盤點相同（C6） |

**實測中修掉的樣板缺陷**
1. 缺 `html` 資料夾時 access log 完全不會寫。安裝步驟會建立它。
2. 檢視端的封鎖規則可用 `/api/ingest//../events` 繞過，IIS 確實會解析到內部路徑。改成拒絕這類網址。
3. 後端在子路徑時封鎖規則比對不到。
4. 後端位址結尾多一個斜線時，webhook 送不到、檢視端每頁都變首頁。改成自動去除。
5. `EdgeProxy` 的憑證有兩層中繼時，對外請求一律 502。改成統一設定驗證層數。

### 未實測

規劃時列出的項目，SQL Server 指令（CI）、批次 C 與 E 的設計、對 LINE 公開圖片的真實連線都已在實作時驗證，見〈執行紀錄〉。完工時仍未實測的：

- nginx 重開機自動啟動。工作排程的啟動、停止、異常重啟都測過，只差實際重開虛擬機。
- `dotnet ef` 指令外殼本身沒有跑（安裝工具尚未得到同意）。它最後呼叫的更新入口已用相同參數實跑，見 B5。
- 真實 LINE 群組的收回與編輯。事件格式以 LINE 官方文件的範例驗證。
- 加減 Viewer（T8、T9）在 IIS 上的操作步驟。測試機裝不了 SQL Server，CI 只驗程式行為。
- win-acme 自動更新憑證、nginx 的負載能力。

### 複檢
**第二版**：設計由獨立代理提出，再由另一組逐條反駁，推翻了五個原設計，主要是：直連也救得了斷線的訊息（A4）、只認 410（A3）、
收回時不改媒體下載狀態、不改 `LineMessageId` 型別、Viewer 防呆鍵不改由程式判斷。

**第三版**：由四種角色分頭檢查：架站的使用者（照字面操作、專挑毛病）、日常管理者、程式與架構、驗收能不能測。
提出 34 項問題，另一組代理逐項對程式碼反駁，成立或部分成立的都已寫進上文。影響最大的：
1. 實作前先產生一次 SQL Server 指令，發現根本建不起來（A0）。
2. 切換步驟只有「加」沒有「拿掉」，併回單機的步驟漏了改 LINE 網址（D5）。
3. nginx 沒有防火牆、權限、自動恢復、清理 log 的做法（D4）。
4. A6 原設計要在啟動前查佇列內容，改成只看檔案在不在。
5. A4 原設計漏了一段會繼續吞掉逾時的攔截。
6. 收回與編輯先後到達時會互相蓋掉、合併列會變回原樣（E2、E5）。
7. 多項驗收在不改程式時也會通過，全部改寫，並標出必須先失敗的案例。

**定稿前**再由兩個沒參與撰寫的代理各看一半，提出 18 項，逐項對程式碼確認後全部採納。影響最大的：
1. 分層步驟沒考慮「前面已經有 nginx」，照字面做會改錯地方（D5 共用規則 1）。
2. 沒寫哪些設定要回收集區才生效，會以為改好了，其實白名單沒作用（D5 共用規則 2）。
3. 拆分與併回時漏搬 webhook 來源限制，新主機會變成不限制，而且沒有錯誤訊息（D5）。
4. 開著的頁面會越抓越多，而且時鐘校正後收不到變更（E2、E5）。
5. 收回事件會用掉推送的探測機會（E4）。
6. 批次 A 的「先不推送」與「要用 CI 驗收」互相卡住（驗收通則 5）。

改完後再複查一次，四個面向各由一個代理找問題、另一個代理反駁，12 項成立或部分成立，沒有一項被完全推翻，都已補上。主要是：
1. 拿掉 `EdgeProxy` 時沒處理後端的來源限制，LINE 會全部被擋（T4）。
2. 檢視端前有 nginx 時，加減 Viewer 沒寫怎麼換後端（T8、T9）。
3. 標了 CI 的案例放在 CI 不會跑的測試類別，會誤以為驗過（A0、E6）。
4. 變更套用一直失敗時，會連帶卡住拉取與每日清理（E3、E4）。

**實作完成後**由四個代理各看一面（後端、前端、文件、完整性），另四個代理逐條反駁。規劃的每一項都找得到實作，
7 處突變全部轉紅，沒有高嚴重度的問題。成立的都已修正：
1. 流水號最大的訊息被保留期清除後號碼會倒退，長時間沒切回來的頁面會漏收變更（E2）。改前新增的 4 個案例都失敗。
2. 下載途中被收回、後來仍傳完的圖片，開著的頁面停在占位文字（E5）。
3. 手機寬度下中文的合併關鍵字被擠成一字一行；貼圖載入失敗的灰字落在藍底上看不清。
4. 每日清理的 30 天期限改用可注入的時鐘。
5. 指南的升級步驟漏了 `Database:SqliteFallback=false`、J3 的確認方式做不到、J7 沒寫停用 Edge 之後要清掉哪些設定，
   以及幾處畫面名稱、欄位表、文件分工與現況不符。

完整性那一路另外補跑三項先前沒記錄的驗收，都通過：檢視端中途取消連線 600 次沒有新的警告；`logs` 唯讀時主控台仍有完整例外；
設定文件刪一列、程式多一個設定鍵，守門測試都會轉紅。

## 執行紀錄

| 段落 | 執行者 | 驗收 | 落差與處置 |
|---|---|---|---|
| A0 | 主代理 | 守門測試：修正前 24 項只有第 4 個 migration 失敗，修正後 24／24。真 SQL Server 的 5 個案例在 CI 全數通過 | CI 從 Linux 容器改用 Windows 主機內建的 LocalDB：不需要密碼，也不必接受容器的授權條款 |
| A1 | 主代理 | 改前五種後綴檔與 `edge-settings.dat` 都沒被忽略，改後全部命中、`deploy/` 樣板不受影響；副本放入六份設定檔與 `Db/` 後 publish，成品只有 `appsettings.json` | 開發用設定檔的資料庫路徑改成 `../messages.db`，與原本指到的位置相同。VM 上照指南的 robocopy 參數重佈，設定檔、`Db`、`logs` 都在，多餘的程式檔有清掉；不加排除參數的對照組，設定檔會被刪 |
| A2 | 主代理 | 改前列出 2 筆弱點，改後整個方案 0 筆 | 上游 EF Core 10.0.16 已換掉有弱點的版本，所以升 EF Core，沒有另外釘版本；`SQLitePCLRaw` 的舊釘選擋住升級，一併移除（由 EF Core 帶入 2.1.14） |
| A3 | sonnet 實作、opus 審查 | 改前 7 項紅（影片 410 丟例外、下載打 3 次、202 被存成內容、推送與拉取都不會標失敗），改後相關 160 項全過；突變拿掉「貼圖例外」會轉紅 | 推送與拉取的流程用行程內整合測試，沒有起兩個實體行程。EdgeProxy 原樣轉送狀態碼為讀碼確認 |
| A4、A7 | sonnet 實作、opus 審查 | 改前取消訊號一觸發訊息就不寫入、啟動失敗的 log 是空的；改後相關 145 項全過。突變把兩處取消訊號加回去會轉紅 | 多做一項：後綴檔名拼錯時，「忽略哪個檔」也寫進 log，否則只看得到「缺金鑰」。VM 上冷啟動時斷線：改版前 3 則全掉，新版直連與經 `EdgeProxy` 各 3 則全部存入。站台現在約 1 秒就起來，2 秒斷線不會發生，所以改在 0.3 秒斷線重現。漏金鑰時 log 一次列出兩把，正常啟動 log 有設定檔名與角色 |
| A5、A6 | sonnet 實作、opus 審查 | 改前單機誤設拉取模式與改成 Core 後，訊息都不落地（3 項紅）；改後相關 353 項全過。舊版累積 1 筆再換新版：資料庫 0 筆變 1 筆（實際行程）。突變拿掉「檔案存在」條件會轉紅 | 心跳不回報 Core 的殘留筆數：該欄位只代表收 webhook 的主機，殘留看 log。佇列檔損毀或唯讀時 Core 會啟動失敗（實測），B8 補進文件。D5 步驟切換於批次 A 收尾時在 VM 驗 |
| B1～B4、B7（文字） | 主代理 | 搜尋腳本全數符合；壞掉的頁內連結 2 個變 0；文件裡的 log 範例 14 則都對得到原始碼 | B4 的 `Saved text message` 原定 0 筆是規劃寫錯：程式實際就是印這句，錯的是類別名稱與寫在哪台主機，通過條件已更正。B5 的指令與工具安裝說明已寫入，實跑要先徵得同意安裝 `dotnet-ef`。B7 的照做驗收在 VM 進行 |
| C2、C5 | sonnet 實作、opus 審查（無問題） | 改前只填代理 IP 不生效、被擋只看到 `Forbidden`；改後相關 206 項全過。突變讓「沒寫開關」不看清單，4 項轉紅 | 內建 `appsettings.json` 的 `"UseForwardedHeaders": false` 要移除，否則永遠算「明寫 false」。來源位址還帶著標頭時的警告，放行的請求也會檢查：白名單填成代理 IP 時人人都通過，只看被擋的請求抓不到 |
| C3、C4 | sonnet 實作、opus 審查 | 改前只填代理網址仍直連、單機填錯用不到的網址就起不來、缺漏一次只報一個；改後相關 656 項全過。突變拿掉「這台會對外」條件，4 項轉紅 | 審查抓到並修正：`Core`、`Viewer` 留著寫錯的代理網址會擋住啟動；`Encryption:Key` 沒列進一次列完；Edge 不該提示啟用加密。`Line:OutboundVia` 寫成空字串會啟動失敗，是既有行為，文件寫明要整行刪掉 |
| C1、C6 | 主代理，文件由 sonnet 逐鍵查證、opus 照字面走六種架設情境 | 五份樣板合計 16 個鍵；守門測試 18 項全過，把樣板鍵名打錯會有 2 項轉紅；`README.md` 主表 18 鍵、`docs/SETTINGS.md` 46 鍵與程式讀取的鍵一致；壞連結 0。VM 上照樣板只填三個值就啟動、訊息看得到 | 查證找到 33 處文件問題（角色欄、漏寫的步驟、照貼會壞的片段），逐條對過程式後修正。新增〈加上樣板沒有的設定〉一節：少一個逗號時，執行中的站台檢視端會全部回 403、webhook 照收，重啟後起不來（VM 實測）。`Set-AppPool.ps1` 印出的連線字串範例少了一層反斜線，照貼會壞，已修正 |
| D3 | 主代理（提前做，與批次 A 的檔案不重疊） | 改前「回應沒有啟動時間」得到西元 1 年，改後為空；相關 33 項全過 | 「開關 `line-direct.conf` 後看狀態」於批次 D 在 VM 驗 |
| D2（搬移） | 主代理 | 樣板與檢查指令稿搬到 `deploy/nginx/`，用的是規劃階段在 VM 跑過 63 條檢查的同一份 | 換成 C2 之後的設定再跑一次檢查，於批次 D 在 VM 進行 |
| D2、D4（VM） | 主代理 | 63 條檢查逐行相同、經 `EdgeProxy` 6 條通過；把 512KB 上限改成 1MB 會失敗並指出 `512KB+1` 那一條。安裝說明逐段照貼 0 個錯誤，從 Mac 得到 401。強制結束後 9 秒恢復；停止步驟清掉殘留行程，65 秒後仍是 0，重新啟動正常；設定寫壞時舊設定繼續服務；31 天前的 log 被刪、29 天前的保留、51MB 的 error.log 換新檔且服務不中斷；一般權限帳號寫入程式、設定、憑證資料夾與讀取私鑰都被拒 | 重開機後自動啟動要先徵得同意才能測 |
| D1、D5、D3（VM 實走） | 主代理 | 送訊腳本每秒 1 則貫穿全程，只照指南文字操作。webhook 前端的加減（T1～T4）74 則、檢視端前加減 nginx 與換檢視端主機（T5、T6）、拆機再併回（T10、T11）在「前面有 nginx」「沒有前端」與「拉取模式」各走一次（78、79、21 則）：全部入庫、沒有重複、圖片全數下載完成；過程中的收回與編輯都套用；切換後從不允許的來源打 webhook 仍是 403；LINE 網址全程沒改。檢視端切換全程白名單內 207 次都是 200、白名單外 68 次都是 403；網段外的請求只到 nginx，後端 IIS 記錄沒有。LINE 對外四種路徑（直連、`EdgeProxy`、nginx、nginx＋`EdgeProxy`）都抓到圖，其中三種連的是真正的 LINE 公開貼圖；明寫 `Direct` 又填網址的對照組確實仍走直連而失敗。開關 `line-direct.conf` 後 Edge 顯示可達／不可達，啟動時間為空 | 實走抓到兩個文件問題，都已補進指南：① 併回後太早停用 Edge——「主機狀態」每分鐘才更新，剛切換時的 0 是舊數字，實測有 2 則留在 Edge 的佇列，重新啟動 Edge 後補送到位；② 要人去看 `EdgeProxy` 的 log 確認收到請求，但它只記失敗，改成看 IIS 記錄。`EdgeProxy` 連真正的 LINE 是在 Mac 上跑，IIS 上只驗到 webhook 轉發 |
| 升級與回退（VM、Mac） | 主代理 | VM：`9d5b508` 累積 40 則後照步驟升級，舊訊息逐欄相同、設定檔位元組相同、新訊息與圖片存入、舊訊息可以收回與編輯。Mac：新版產生收回與編輯後換回 `9d5b508`，能啟動、收訊、查得到新舊訊息，再升回新版筆數不變；精簡寫法不補鍵時檢視端 403，補回後 200 | 無 |
| D6-4、B7（VM） | 主代理 | 全新資料夾照〈最快路徑〉做一次，只填三個值：健康檢查、Verify、收訊、檢視端、log 兩行、白名單外 403、主機狀態都符合 Part H | 虛擬機是 Windows 11，沒裝 IIS 的「應用程式初始設定」，集區啟動後要等第一個請求才會醒。`Set-AppPool.ps1` 在 Windows Server 會偵測並警告，不用改 |
| B5 | 主代理 | 指令與說明已寫進指南。對舊版（`9d5b508`）產生的 SQLite 副本，用專案已引用的 `EntityFrameworkCore.Design` 更新入口、與指南相同的 context 與連線字串實跑：只更新指定的檔案，既有資料表逐列相同（12 則訊息、3 張圖），另一顆資料庫的位元組不變，再跑一次回報已是最新 | 沒有安裝 `dotnet-ef`（尚未得到同意），所以指令外殼本身沒有跑 |
| 規劃外：拉取端逾時 | 主代理 | 3 個案例在改前都失敗、改後 `EdgePullServiceTests` 等 184 項全過；改回舊寫法 3 項轉紅 | 規劃原本判斷同型例外寫法「沒有造成問題」，核對後不成立：拉取模式取回圖片時只要一次逾時，取回迴圈就結束，之後所有圖片都不再取回，也沒有任何記錄，要重啟才恢復；輪詢逾時則會讓剛派出的下載工作延後到下次全表掃描。四處都改成看取消訊號 |
| D1、D5、B6（文件） | 主代理 | 分層總覽進 `DEPLOYMENT-MODES.md`，增減一層的步驟進 `DEPLOYMENT-GUIDE.md` Part J；連結檢查 0 筆壞掉 | 步驟照字面實走於批次 D 在 VM 進行。J7 已補「積壓欄不含收回與編輯」 |
| E-S1 | 主代理（提前做，只動資料層；CI 通過） | 新增 4 項測試：升級與降版後舊資料逐欄不變、三欄為空、SQL Server 指令沒有 `ALTER COLUMN`、加密時暫存文字是密文、時間範圍查詢可用。相關測試全過 | 30 萬則查找改為一次性量測，沒有寫成計時測試（容易受主機負載影響）：最差 48 毫秒，走既有 `(GroupId, Id)` 索引。更新檔用專案內建的 EF Design 套件產生，沒有安裝 `dotnet-ef` |
| E-S2、S3 | sonnet 實作與修正、opus 審查 | 相關測試 358 項全過（8 項需 SQL Server，由 CI 執行）；26 個突變中 21 個轉紅，2 個等價，3 個補測試；主代理另做「不比編輯時間」突變轉紅 | 審查抓到兩個問題並修好：兩次編輯同時從不同通道送到時，較新的可能遺失；空內容的編輯會蓋掉還沒套用的有效編輯，所以空內容不寫入暫存表 |
| E-S4、S5 | sonnet 實作與修正、opus 審查 | 相關測試 486 項全過；審查 12 個突變 8 個轉紅、4 個補測試；主代理另做兩個突變（不看 Core 支援的種類、405 不當成舊版 Core）都轉紅。用 `9d5b508` 的舊 Core 對新 Edge 實跑，推送與拉取都做：舊 Core 收到全部 11 則一般訊息、變更留在 Edge，換成新 Core 後自動套用並清空。既有單機的 `outbox.db` 原地升級會補出新表 | 欄位檢查（空白或超過 64 字的編號）由 webhook、接收端點與拉取端共用一份。拉取模式的積壓警告改寫成提醒檢查 Core 版本與輪詢 |
| E-S6 | sonnet 實作與修正、opus 審查 | 相關測試 331 項全過（9 項需 SQL Server，由 CI 執行）；審查 16 個突變 14 個轉紅、2 個補測試；主代理另做「游標只看沒被隱藏的列」突變轉紅。單一群組 30 萬則時，沒有變更的一輪查詢 0.01 毫秒內，走 `(GroupId, ChangeSeq)` 索引 | 側欄欄位命名為 `lastMessageIsUnsent`（規劃寫 `isUnsent`），因為它跟著預覽顯示的那一則，不一定是最後一則。`changes` 依流水號排序，不是依訊息編號，前端套用時要留意 |
| E-S7 | sonnet 實作與修正、opus 審查、主代理定樣式與瀏覽器驗收 | Node 測試 36 項全過（原 27 項）；審查 8 個突變全部轉紅，主代理另做一個也轉紅；720 組隨機交錯操作後畫面與資料一致。接真實站台與簽章 webhook，用兩個都看得見的 Chrome 視窗走完 E6 的 S7 列：標記 1.5 秒與 2.3 秒出現、背景分頁切回 1.5 秒內出現、影片是同一個元素且沒有中斷、沒有執行期錯誤 | 審查抓到並修正五項：移除帶頭貼的訊息後補上舊名稱、尾端單則編輯後被併進別的合併列、載入更早時閃出紅色失敗、空的日期分隔線、貼圖占位字看不清。主代理再修三項：標記原本掉到下一行、標記規則會蓋掉檔案訊息的排版、合併列在 375px 水平超出 45px（既有寫法沒扣掉左邊距，新標記讓它更容易發生）。外觀照 E1 的規格做，沒有套用 `ui-ux-pro-max`（問過，尚未答覆） |
| 終檢修正 | 主代理 | 改前新案例 4 項失敗；改後相關 168 項全過、Node 36 項全過；突變「最大值不加一」9 項轉紅。瀏覽器驗收整份重跑 0 失敗，含新增的四項：兩個視窗都把收回後才傳完的圖片換上、375px 的中文合併關鍵字維持一行、貼圖灰字有白底 | 號碼從 1、2、3 變成毫秒時間，寫死號碼的 15 處斷言改成跟資料庫的值比對 |

## 體檢交接

（實作完成後填寫：全量測試結果、與基準的差異、CI 結果、未驗證項目。已知要列入：真實 LINE 群組的收回與編輯。）
