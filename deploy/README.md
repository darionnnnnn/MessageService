# deploy/

> 修改歷程見 [../docs/history/](../docs/history/)，非必要不需要讀，避免浪費 token。

部署用的樣板與指令稿，不參與編譯。完整部署流程見 `docs/DEPLOYMENT-GUIDE.md`；這裡只列這個
目錄底下每個檔案的用途。

## appsettings.Production.*.json

五個拓撲各一份樣板，對應 `Deployment:Mode` 的五個值：

| 檔案 | 拓撲 | 用在哪台主機 |
|---|---|---|
| `appsettings.Production.AllInOne.json` | 單機部署 | 一台主機收 webhook＋直連資料庫＋檢視端全包 |
| `appsettings.Production.Edge.json` | 拆機：Edge | 只收 webhook，透過 ingest API 轉送給 Core |
| `appsettings.Production.Core.json` | 拆機：Core | 直連資料庫＋ingest API＋檢視端（兩台拆機時） |
| `appsettings.Production.Viewer.json` | 三台拓撲、或兩台拓撲切法 A：Viewer | 純檢視端，不收 webhook、不開 ingest API（見 `docs/DEPLOYMENT-MODES.md` 的兩台拓撲兩種切法） |
| `appsettings.Production.EdgeProxy.json` | Edge 沒有合法 HTTPS 憑證時 | 借用既有憑證的對外伺服器，只把 webhook 原封轉發給 Edge（見 `docs/DEPLOYMENT-GUIDE.md` 的 Part E1c） |

複製樣板時**檔名原樣保留**：啟動時依 `appsettings.Production.<模式>.json` 的後綴判別角色，
站台目錄下只能有一份。填機密的完整步驟（含三台拓撲時 Core 端要加的 `Viewer:Enabled=false`
override）與後綴／`Deployment:Mode` 的共存規則見 `docs/DEPLOYMENT-GUIDE.md` 的 Part C，
這裡不重複寫一份——兩處各寫一份日後會失同步。

這些檔案帶 `//` 註解是刻意的——.NET 的設定載入器（`JsonCommentHandling.Skip`）支援帶註解的
JSON，不是格式錯誤。編輯器或 JSON 驗證工具可能會標紅，請忽略，不要「順手清乾淨」。

## Set-AppPool.ps1

在目標 Windows Server 上（系統管理員身分）設定 IIS 應用程式集區常駐執行，避免閒置逾時／
固定間隔回收把背景服務（保留期清除、貼圖內容回填、outbox 排空、媒體下載、頭貼刷新、主機心跳）殺掉。
用法見指令稿內的 `.EXAMPLE`。`EdgeProxy` 通常部署成既有站台底下的一個 application，要多帶 `-ApplicationPath "/別名"` 讓設定落在該 application 上（見 `docs/DEPLOYMENT-GUIDE.md` 的 D4／E1c）。這是 applicationHost.config 層級的設定，進不了專案裡的 `web.config`，
只能用這支指令稿或 IIS 管理員手動設定固化下來。

## nginx/

選用的對外前端主機，可以放在 webhook、LINE 對外請求與檢視端前面，每一層都能單獨開關。

| 項目 | 用途 |
|---|---|
| `windows-install.md` | 在 Windows 安裝、常駐與日常操作的完整指令 |
| `conf/` | 設定檔。複製到主機後只需要改 `conf/ms/site.conf`（由 `site.conf.example` 複製而來） |
| `test/` | 改過 `conf/` 之後的檢查：`run.ps1` 在 Windows 測試機一次跑完，全部通過時結束碼 0 |
