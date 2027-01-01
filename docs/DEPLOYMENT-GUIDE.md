# 部署指南

> 本檔只講現行版本的操作步驟；歷次規劃與審查回饋的修改歷程見 [docs/history/](history/)，
> 非必要不需要讀，避免浪費 token。

從零把 MessageService 部署上線的操作手冊，面向沒碰過這個專案的人。只講「怎麼做」；
「為什麼這樣設計」查 [README.md](../README.md)、[DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md)、
[ENCRYPTION.md](ENCRYPTION.md)。

**只有一個可發佈專案（`MessageService.Web`），只需要 `dotnet publish` 一次**——不管部署成
一台還是拆成兩三台，成品完全一樣，差別只在每台主機的站台設定檔內容（檔名帶部署角色後綴，
見 [Part C](#part-c設定站台目錄下的站台設定檔)）。

---

## 最快路徑：單機部署（AllInOne）

多數情況（單一 Windows Server、SQLite 就夠、不需要跨主機拆機）走這條路就好，不用讀完整份
文件：

1. 先完成 [Part A](#part-aline-bot-建立與金鑰)：建立 Bot、取得兩把金鑰，並**允許 Bot 加入群組**
2. 伺服器先裝好 IIS 與 .NET 10 Hosting Bundle（[D1](#d1-安裝-iis-與-net-hosting-bundle)）。在裝有
   .NET 10 SDK 的電腦（可以不是伺服器）取得原始碼，執行
   `dotnet publish MessageService.Web -c Release -o C:\Deploy\MessageService`，把成品與 `deploy\` 資料夾帶到伺服器
3. 複製 `deploy/appsettings.Production.AllInOne.json` 到站台目錄，**檔名原樣保留**
   （檔名後綴就是這台的部署角色）
4. 填三個值：`Line:ChannelSecret`、`Line:ChannelAccessToken`、`Viewer:AllowedClientIps`
5. IIS 建站台（應用程式集區選「沒有 Managed Code」）指到該目錄，跑
   `deploy\Set-AppPool.ps1 -AppPoolName "你的集區名稱" -SiteName "你的網站名稱"`
6. LINE Developers Console 的 Webhook URL 填 `https://你的網域/api/line/webhook`，按
   **Verify**，成功後開啟 **Use webhook** 與 **Webhook redelivery**
7. 把 Bot 邀進群組，在群組發一則文字，開 `https://你的網域/` 確認看得到

資料庫、資料表、索引都會在第一次啟動時自動建好，不用先做任何準備；SQLite 資料庫檔案預設
放在站台目錄下的 `Db\` 資料夾，也是自動建立。

拆機（兩台／三台）、SQL Server、加密請繼續往下讀完整流程；上面的步驟只是把 Part A～F
的預設路徑濃縮起來，遇到問題或想確認細節時對應章節都還在。

---

## 部署前要決定的事

1. **一台包辦（AllInOne）還是拆機？**
   - 收 webhook 的主機碰得到資料庫、單機就夠 → **AllInOne** 一台（多數情況選這個）
   - 收 webhook 的主機碰得到資料庫，但想把網頁流量隔開成獨立一台 → **AllInOne
     （檢視端白名單留空）＋獨立 `Viewer`** 兩台（硬前提：要用 SQL Server，見下一點）
   - webhook 要對外曝露在 DMZ、資料庫在內網連不到 → **Edge + Core** 兩台拆機
   - 想讓檢視端獨立一台、Core 專職資料庫與 ingest → **Edge + Core + Viewer** 三台（同樣要用 SQL Server）
   - 五種角色的能力矩陣、兩台拓撲兩種切法的完整比較見 [DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md)
2. **SQL Server 還是 SQLite？**
   - 正式環境、多人同時查詢 → SQL Server：填 `ConnectionStrings:SqlServer` 就好，不用另外設
     `Database:Provider`——沒填就自動用 SQLite、填了就自動用 SQL Server
   - 單機小規模、省成本 → SQLite（單一檔案，什麼都不用填，本文件預設值）
   - 單機部署（AllInOne）額外多一層保護：填了 SQL Server 連線字串但啟動時連不上／schema
     不對，會自動改用本機 SQLite 撐起服務（`Database:SqliteFallback`，預設開啟），不會直接
     打不開站台。拆機模式沒有這層：Core 連不上會啟動失敗；Viewer 只在漏填連線字串時擋下，
     填錯時站台照常啟動，要用 `GET /healthz/ready` 確認（連不上回 503）
   - SQL Server 沒有安裝受信任的憑證時，連線字串要加 `TrustServerCertificate=True`，否則加密連線會失敗
3. **要不要開應用層加密？**（選用，跳到 [Part G](#part-g選用開啟應用層加密)）

## 需要準備的東西

| 項目 | 說明 |
|---|---|
| .NET 10 SDK 與本專案原始碼 | 發佈程式的那台電腦要有，可以不是伺服器 |
| .NET 10 Hosting Bundle | IIS 主機要裝，讓 IIS 認得 ASP.NET Core Module |
| Windows Server + IIS | 或任何能跑 Kestrel 的主機 |
| SQL Server 執行個體 | 選 SQL Server 才需要 |
| LINE 官方帳號 | 用來建立 Messaging API channel |
| 對外 HTTPS 網域 + 有效憑證 | webhook 用，LINE 只接受公開可連的 HTTPS，正式環境不能用 dev tunnel |

---

## Part A：LINE Bot 建立與金鑰

不管哪種拓撲都要做，先做這步。完整教學（含疑難排解）見
[LINE-BOT-SETUP.md](LINE-BOT-SETUP.md)，這裡只列必要動作：

1. 建立 LINE 官方帳號 → 在 [OA Manager](https://manager.line.biz/) 啟用 Messaging API 並選 Provider
   （**選定後不能改**）→ 到 [LINE Developers Console](https://developers.line.biz/console/) 就會看到 channel
2. Console 的 **Messaging API** 分頁開啟 **Allow bot to join group chats**（**必做**，不開完全收不到群組訊息）
3. （建議）**LINE Official Account features** → 停用自動回覆、停用加好友歡迎訊息
4. 取得兩把金鑰，**分別在不同分頁**：
   - **Basic settings** 分頁 → Channel secret
   - **Messaging API** 分頁 → Channel access token (long-lived) → 按 Issue

先把兩把金鑰記下來，**不要填進 repo 內的 `appsettings.json`**（會進版控）——正式環境的值
填在 [Part C](#part-c設定站台目錄下的站台設定檔) 的站台設定檔，那個檔案不進版控。

---

## Part B：發布程式

只需要發佈一次，成品同時服務所有拓撲：

```bash
dotnet publish MessageService.Web -c Release -o C:\Deploy\MessageService
```

每台主機都用**同一份成品**，差別只在站台目錄下各自的站台設定檔。

> **重佈方式注意**：成品不含任何站台設定檔與 `Db\`，這些只存在於各主機的站台目錄。
> 上面這種 `dotnet publish -o` 覆蓋式重佈只覆蓋程式檔、不刪多餘檔案，兩者都安全。
> 「讓目標跟成品一模一樣」的同步方式會把它們當成多餘檔案**刪掉**，用之前先備份站台目錄，並且：
> - robocopy `/MIR` 要加排除：
>   ```powershell
>   robocopy C:\Deploy\MessageService <站台目錄> /MIR /XF appsettings.Production*.json /XD Db logs
>   ```
> - Web Deploy 同步刪除、砍資料夾重解壓沒有等效的保護，請改用覆蓋式重佈；
>   要堅持使用，就先照 [D3](#d3-資料夾權限) 把資料庫搬到站台目錄以外，設定檔重佈後自行放回。

### 升級既有站台

除了下面寫到的，設定檔不用改。照這個順序做：

1. 到 LINE Console 確認 **Webhook redelivery** 已開。停機期間的訊息要靠 LINE 重送
2. 開檢視端設定頁的「主機狀態」。**顯示救援模式**時，代表填了 SQL Server 但實際在用本機 SQLite：
   升級後若連得上 SQL Server，就會改用那邊的（可能是空的）資料庫。要繼續用現有資料，先移除
   `ConnectionStrings:SqlServer` 再升級
3. 檢查站台設定檔有沒有下面兩種寫法，有的話先確認結果是你要的：

   | 寫法 | 結果 |
   |---|---|
   | 填了 `ForwardedHeaders:KnownProxies` 或 `KnownNetworks`，沒寫 `UseForwardedHeaders` | 採信那些代理送來的來源位址 |
   | 填了 `Line:OutboundProxyBaseUrl`，沒寫 `Line:OutboundVia` | 對 LINE 的請求走那個代理 |

4. 停應用程式集區，備份整個站台目錄（含設定檔與 `Db\`）。資料庫不在站台目錄裡的另外備份。
   用 SQL Server 的 `AllInOne` 在設定檔加上 `Database:SqliteFallback=false`：資料表更新失敗時站台會起不來，
   原因寫在 log；不加的話會改用本機 SQLite 照常啟動，下一步的檢查一樣回 200
5. 用覆蓋式重佈放上新的程式檔 → 啟動 → `GET /healthz/ready` 回 200。第 4 步加的那一行，
   沒有搭配 Viewer 時拿掉並回收集區

多台時逐台做：先升負責更新資料表的那台（`AllInOne` 或 `Core`），再升 `Viewer`，最後 `Edge`。

**回退**：停集區 → 用備份還原**程式檔**，`Db\` 不還原 → 啟動。設定檔若用了上面兩種省略的寫法，
要先補上 `UseForwardedHeaders: true` 與 `Line:OutboundVia: EdgeProxy`，舊的程式檔不會自動判斷。
還沒送出的收回與編輯會留在 `outbox.db`，舊的程式檔不會處理。

---

## Part C：設定站台目錄下的站台設定檔

本文所稱**站台設定檔**，是站台目錄下那份 `appsettings.Production.<模式>.json`
（升級前的舊部署則是無後綴的 `appsettings.Production.json`，仍然支援，見下方對照表）。

`deploy/` 目錄下有五份樣板，對應五種角色：

| 樣板 | 角色 | 用在哪台主機 |
|---|---|---|
| `deploy/appsettings.Production.AllInOne.json` | 單機部署 | 一台主機收 webhook＋直連資料庫＋檢視端全包 |
| `deploy/appsettings.Production.Edge.json` | 拆機：Edge | 只收 webhook，透過 ingest API 轉送給 Core |
| `deploy/appsettings.Production.Core.json` | 拆機：Core | 直連資料庫＋ingest API＋檢視端（兩台拆機時） |
| `deploy/appsettings.Production.Viewer.json` | 三台拓撲、或兩台拓撲切法 A：Viewer | 純檢視端，不收 webhook、不開 ingest API（見 [DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md) 的兩台拓撲兩種切法） |
| `deploy/appsettings.Production.EdgeProxy.json` | Edge 沒有合法 HTTPS 憑證時 | 借用既有憑證的對外伺服器，只把 webhook 原封轉發給 Edge（見下方 Part E1c） |

部署到某台主機時：

1. 把對應的樣板**複製**到該主機的站台目錄，**檔名原樣保留**（例如
   `appsettings.Production.Edge.json`）——啟動時會依檔名後綴判別這台主機的角色
2. 填樣板裡的空白值。已經有值的（Edge 的 `Deployment:Mode`、Viewer 的 `Database:*`）是防呆用的，不要刪

| 樣板 | 要填 |
|---|---|
| AllInOne | `Line:ChannelSecret`、`Line:ChannelAccessToken`、`Viewer:AllowedClientIps` |
| Edge | `Line:ChannelSecret`、`Line:ChannelAccessToken`、`Ingest:BaseUrl`、`Ingest:ApiKey` |
| Core | `Ingest:ApiKey`（與 Edge 相同）、`Ingest:AllowedClientIps`（Edge 的 IP）、`Viewer:AllowedClientIps` |
| Viewer | `ConnectionStrings:SqlServer`、`Viewer:AllowedClientIps` |
| EdgeProxy | `EdgeProxy:TargetBaseUrl` |

- `Viewer:AllowedClientIps` 是**開檢視端的人**的網段，`Ingest:AllowedClientIps` 是**另一台主機**的 IP，不要填反。
- **有獨立的 Viewer 主機時**，Core 或 AllInOne 要自己加上 `ConnectionStrings:SqlServer`，與 Viewer 填同一個
  資料庫；AllInOne 另外加 `Database:SqliteFallback=false`。漏了的話兩台都會啟動，但訊息存在本機 SQLite，
  Viewer 看不到。這台的 `Viewer:AllowedClientIps` 留空，就會擋下所有人。
- 金鑰、網址與連線字串漏掉時站台起不來，`logs/` 會一次列出全部缺少的設定。**白名單漏填不會擋**：
  站台照常啟動，但拒絕所有來源（403）。
- 樣板沒有的設定都有預設值。加了某一層才要填的見 [README.md](../README.md#設定)，其餘見 [SETTINGS.md](SETTINGS.md)。

### 加上樣板沒有的設定

文件裡的 `A:B` 代表 `A` 區段裡的 `B`。以 `Line:OutboundProxyBaseUrl` 為例，加好的 `Line` 區段是：

```json
"Line": {
  "ChannelSecret": "...",
  "ChannelAccessToken": "...",
  "OutboundProxyBaseUrl": "https://既有網域/MSLine"
},
```

- **先停應用程式集區再改。** 站台執行中存到格式錯誤的檔案，檢視端會立刻對所有人回 403，
  下次重啟則整站起不來。
- 前一行的行尾要補逗號。
- 同一個鍵只能出現一次。檔案裡已經有就改它的值，再貼一份會啟動失敗。
- 值裡的反斜線要寫兩個，例如 `Server=SQLHOST\\SQLEXPRESS`、`C:\\ProgramData\\MessageService`。
- 格式錯誤時站台起不來，`logs/` 會寫出是哪個檔案的第幾行。

`ASPNETCORE_ENVIRONMENT=Production`（已內建在 `web.config`）會讓 ASP.NET Core 自動載入
`appsettings.Production.json`；帶模式後綴的那份（`appsettings.Production.<模式>.json`）由程式
自己找出來載入，疊在它與成品裡 `appsettings.json` 之上。這些檔案**不在發佈成品裡**，重新部署
解壓新版本時不會被覆蓋——設定天然存活於重佈之間，不需要每次重新填一次。

### 角色從哪裡來：檔名後綴與 `Deployment:Mode`

站台目錄下**恰好一份** `appsettings.Production.<模式>.json` 時，模式取自檔名後綴，設定檔內
不需要再寫 `Deployment:Mode`。規則：

| 站台目錄的情況 | 結果 |
|---|---|
| 恰好一份後綴檔 | 載入它（優先權高於 `appsettings.json` 與 `appsettings.Production.json`），模式＝後綴 |
| 後綴檔內另外寫了 `Deployment:Mode` 且與後綴不一致 | **擋啟動**，錯誤訊息列出兩個值 |
| 兩份以上後綴檔 | **擋啟動**，錯誤訊息列出找到的檔名 |
| 一份都沒有 | 走 `appsettings.Production.json` ＋ `Deployment:Mode`（既有部署不受影響） |

後綴檔位於設定鏈最上層，**也高於環境變數與命令列參數**——同時設了 `Deployment__Mode`
之類環境變數的部署，以後綴檔為準、環境變數不生效。唯一比後綴檔優先權更高的是
Edge 的加密設定檔 `Db\edge-settings.dat`。

合法後綴是 `AllInOne`／`Edge`／`Core`／`Viewer`／`EdgeProxy` 五個（不分大小寫）。舊名
`Full`／`Line`／`Db` 只在 `Deployment:Mode` 鍵上相容，**不能當檔名後綴**；後綴位置寫其他字串
（例如 `appsettings.Production.Backup.json`）會被當成一般檔案忽略，不擋啟動也不會被載入。

> `Deployment:Mode` 的合法值是 `AllInOne`／`Edge`／`Core`／`Viewer`／`EdgeProxy`；升級前的舊部署若還在用
> `Full`／`Line`／`Db`，不用急著改，程式會自動接受並在 log 記一則提醒，但新部署一律用新名稱。

### 資料表：啟動時自動建立

兩種資料庫都由程式啟動時自動建表與升級（`Database:AutoMigrate`，預設開啟），不用手動做任何事。

SQL Server 要先備妥：一個空的資料庫，以及對它有 `db_owner` 權限的登入。
獨立的 `Viewer` 不更新資料表，登入只需要 `db_datareader` 與 `db_datawriter`（存設定、刪除訊息要寫入）。

**環境規定不能讓程式改資料表時**，把 `Database:AutoMigrate` 設成 `false`，由有權限的人在裝了 .NET SDK 的機器上執行
（先裝一次工具：`dotnet tool install --global dotnet-ef`）：

```bash
dotnet ef database update --project MessageService.Data --startup-project MessageService.Web --context SqlServerMessageDbContext --connection "<正式資料庫的連線字串>"
```

SQLite 把 `--context` 換成 `SqliteMessageDbContext`、連線字串用 `Data Source=<檔案的完整路徑>`。
`--connection` 一定要給：沒給時會連到設計工具用的假資料庫，正式資料不會被更新。

> 之後每次改動資料庫結構都要對兩個 provider（`SqliteMessageDbContext`／
> `SqlServerMessageDbContext`）各自跑一次 `dotnet ef migrations add`——這是給熟悉 EF 的維護者
> 看的，一般部署不需要碰這個。

> **多台直連同一顆資料庫時**（三台拓撲的 Core 與 Viewer、或同機兩站台）：兩台都會在啟動時
> 跑 migration，而那把具名 mutex **只跨行程、不跨機器**。請只讓 **Core 開
> `Database:AutoMigrate`，Viewer 設成 `false`**，由 Core 單獨負責升級 schema。
> 同機兩站台若應用程式集區身分不同，第二個站台連建立那把鎖都會被拒絕；這種情況下它會
> **跳過 migration**（不做無鎖硬跑），schema 交給拿得到鎖的那一台升級。跳過之後若資料庫
> 沒有待套用的 migration，只記一筆 Warning「本次啟動未執行 schema migration」照常啟動；
> **若真的有待套用的 migration，站台會直接啟動失敗**（例外訊息會說明落後幾個 migration）——
> 帶著舊 schema 服務只會產生一連串缺欄位錯誤，Warning 早被淹沒，寧可讓它起不來。
> 唯一例外是 SQLite 救場觸發時（那顆救場檔沒有第二個升級者），照常啟動只記 Warning。

### 既有 SQL Server 環境升級注意事項

**這一節只適用於「已經在跑正式資料的既有 SQL Server 環境」升級到新版本**——全新部署、
或還在用 SQLite 的環境不用管這段。

> **外部工具寫入 `GroupMessages` 要注意 SET 選項**：這張表從 `FilterMessageTypeIndex` 起有了
> 篩選索引（`MessageContents` 一直都有），SQL Server 要求對帶篩選索引的資料表做 DML 的連線
> 必須 `ANSI_NULLS`／`QUOTED_IDENTIFIER`／`ANSI_PADDING`／`ANSI_WARNINGS`／
> `CONCAT_NULL_YIELDS_NULL`／`ARITHABORT` 為 ON、`NUMERIC_ROUNDABORT` 為 OFF，否則寫入會拿到
> Msg 1934。應用程式自己（SqlClient）預設就對；會踩到的是外部 ETL、`sqlcmd -I` 沒開、
> 或舊的 OLEDB 工具直接往這張表寫資料的情況。

某幾次改版（例如 `SchemaHardeningRound1` 那次）的 migration 對既有欄位做了
`ALTER COLUMN`（把幾個 `nvarchar(max)` 欄位收斂成有限長度，好建索引）。SQL Server 執行
`ALTER COLUMN` 時會**整張表重寫**並持 **Sch-M（結構性）鎖**，鎖持有期間這張表完全無法讀寫；
裝著所有訊息附檔 blob 的 `MessageContentBlobs` 是全庫體積最大的一張表。既有環境的
`GroupMessages`／`MessageContents`／`MessageContentBlobs` 若已經累積相當資料量，升級前務必：

1. **先估列數**：`SELECT COUNT(*) FROM GroupMessages; SELECT COUNT(*) FROM MessageContents;`——
   幾萬列通常幾秒內完成，數百萬列以上就要認真排時段
2. **安排維護時段**：升級期間服務會整個停擺（webhook 收不到、檢視端打不開），不是背景
   悄悄進行；時段長度抓「表重寫」的量，用 blob 的
   `SELECT SUM(DATALENGTH(Content)) FROM MessageContentBlobs` 概估比列數
   準——大量媒體檔案會讓重寫時間遠超單純列數估出來的直覺
3. **確認交易紀錄檔（transaction log）空間**：`ALTER COLUMN` 整張表重寫是單一大交易，
   交易紀錄檔空間不夠會直接失敗並回滾（回滾同樣要花跟正向操作差不多的時間），升級前
   檢查可用空間、必要時先擴充或先做一次紀錄檔備份釋放空間
4. **先備份**：完整備份（見下方 Part I）加上升級前的還原點，確認備份確實可還原再開始
5. 換上新版啟動，或先手動執行上方的 `dotnet ef database update`，確認新版 log 沒有錯誤後才恢復對外服務

`ALTER COLUMN` 鎖表這件事 SQLite 環境不受影響——既有檔案由 `LegacySqliteBaseliner` 一次性
橋接到 baseline，之後跟全新 SQLite migrations 走同一條路。**但下一節的 `SplitBlobTables`
兩種資料庫都適用，SQLite 環境務必看。**

### 升級到 `SplitBlobTables`：兩種資料庫都適用

**這一節 SQLite 環境也必須看**——而且 SQLite 反而是風險比較高的那一種，因為它預設是站台一
啟動就自動跑 migration，沒有人工步驟可以把關。

這個 migration 把三個 blob 欄位（`MessageContents.Content`、`Groups.PictureContent`、
`GroupMembers.PictureContent`）搬到 `MessageContentBlobs`／`GroupPictures`／`GroupMemberPictures`
三張新表，做法是「建表 → `INSERT … SELECT` 整批複製 → 刪掉舊欄位」。資料量大的環境**這是
一個很長的操作**。

共通注意事項：

- **升級當下需要約兩倍的 blob 空間**（舊欄位刪除前，同一份內容在新舊兩處各存一份），
  交易紀錄檔的用量也對應放大。空間估算在升級**前**查舊欄位：
  `SELECT SUM(DATALENGTH(Content)) FROM MessageContents`（頭貼兩張表通常小到可以忽略；
  SQLite 用 `SELECT SUM(LENGTH(Content)) FROM MessageContents`）。
- **升級完成後空間不會自己回收**：刪掉的舊欄位留下的是可重用的空頁。要真的把檔案縮小，
  SQL Server 端在確認服務正常後另外安排 `DBCC SHRINKFILE`（會造成索引碎片，記得之後重建），
  SQLite 端跑一次 `VACUUM`。兩者都建議排在維護時段而不是升級當下。
- 搬遷 SQL 三段都寫成 `NOT EXISTS`，中斷後重跑不會撞主鍵。
- 全新部署不受影響：新表從一開始就是空的，migration 的搬遷步驟不搬任何列。

#### SQLite 環境的升級步驟（照做，不要只是換 build 就重啟）

站台啟動時是**同步**跑 `Database.Migrate()` 才開始接請求的。IIS 的 ANCM 預設只給 120 秒，
超過就判定啟動失敗、回收行程，下一個請求又從頭再跑一次 migration——結果是站台永久 500.3x
的無限迴圈。本專案的 `web.config` 已經把 `startupTimeLimit` 拉到 3600 秒，但幾十 GB 的資料庫
仍然應該離線升級：

1. **停掉站台**（IIS 管理員停止站台與應用程式集區）。
2. **備份 `messages.db`**，並確認磁碟可用空間 ≥ 目前檔案大小（升級中途需要約兩倍）。
3. **離線跑 migration**（在有 SDK 與 `dotnet-ef` 的機器上，`--connection` 指到那顆檔案）：
   ```bash
   dotnet ef database update --project MessageService.Data --startup-project MessageService.Web --context SqliteMessageDbContext --connection "Data Source=<messages.db 的完整路徑>"
   ```
4. 部署新版 build 並啟動站台——此時自動 migration 只是一次冪等的空操作。
5. 確認服務正常後，另外安排一次 `VACUUM` 回收空間。

**升級期間建議把 `web.config` 的 `stdoutLogEnabled` 暫時改成 `true`**，讓啟動階段（NLog 還沒
接手之前）的錯誤有地方落地；確認升級成功後再改回 `false`。

**怎麼確認 migration 是「正在跑」而不是「卡死」**：站台會把過程記在
`logs/messageservice-{日期}.log`——有待套用時記兩則（開始前的「共 N 個待套用：<名稱清單>」
與完成後的耗時），已是最新時只記一則「不需套用」。看到開始那則、還沒看到完成那則，
就是還在搬資料。EF 自己的 `Applying migration` 屬 `Microsoft.*` 類別，已被 `nlog.config`
濾掉，不要找它。

### 既有 SQLite 環境升級到新的預設資料庫路徑

**這一節只適用於「按舊版樣板部署過」的既有環境**——那份設定把 `messages.db`／`outbox.db`
直接指到站台目錄本身（跟 `dotnet publish -o` 的輸出目錄同一個路徑），預設位置則是站台目錄下
的 `Db\` 子資料夾。全新部署不用管這段。

**可做可不做**：設定檔維持原樣，就會繼續使用舊位置的檔案。要搬的話，下面第 3、4 步必須一起做，
只做其中一步會開到全新的空資料庫（舊資料還在原來的檔案裡，只是沒有讀它）。

1. 停掉站台
2. 在站台目錄下建立 `Db\` 子資料夾
3. 把既有的 `messages.db`／`messages.db-wal`／`messages.db-shm`（若存在）與
   `outbox.db`／`outbox.db-wal`／`outbox.db-shm`（若存在）搬進 `Db\`
4. 刪掉站台設定檔裡的 `ConnectionStrings:Sqlite` 與 `ConnectionStrings:Outbox`（預設就是 `Db\` 底下的檔案）
5. 啟動站台，確認 log 沒有錯誤、資料照舊完整

---

## Part D：建立 IIS 站台（每台主機都要做一次）

### D1. 安裝 IIS 與 .NET Hosting Bundle

1. Windows Server「新增角色及功能」→ 開啟 **Web 伺服器 (IIS)**，順便勾選
   **應用程式初始設定**（Application Initialization，D4 的常駐設定需要它才會真正生效）
2. 下載安裝 [.NET 10 Hosting Bundle](https://dotnet.microsoft.com/download/dotnet/10.0)
3. 安裝完重啟 IIS：`net stop was /y && net start w3svc`（重載才吃得到新模組）
4. 準備好對外網域的 SSL 憑證，之後綁在 IIS 網站上（LINE 只認可信任的憑證，自簽的不行；
   純內網的 Core／Viewer 主機視情況可以只用內部憑證或純 HTTP）

### D2. 建立站台

1. IIS 管理員 → **應用程式集區** → 新增：
   - **.NET CLR 版本**：沒有 Managed Code
   - **受控管線模式**：整合式
2. IIS 管理員 → **網站** → 新增網站：
   - 實體路徑指到 `C:\Deploy\MessageService`（同一份成品，每台主機都指到這裡或各自的副本）
   - 繫結：HTTPS，port 443（或自訂），選好剛才準備的憑證
   - 套用剛建立的應用程式集區
3. 確認站台目錄下已經放好這台主機專屬的站台設定檔（見 Part C）

### D3. 資料夾權限

站台設定檔所在資料夾、`logs/` 資料夾都要給 IIS 應用程式集區的執行帳號
（預設 `ApplicationPoolIdentity`）完整讀寫權限——一般情況下站台目錄整層開好這個權限就夠，
SQLite 檔案（`messages.db`／`outbox.db`）預設就放在站台目錄下的 `Db\` 子資料夾，自動涵蓋
在內，不用另外設定；程式第一次啟動時會自動建立這個子資料夾。

只有把 `ConnectionStrings` 改指到站台目錄以外的絕對路徑時（例如
`"Sqlite": "Data Source=C:\\ProgramData\\MessageService\\messages.db"`，
通常是因為重佈方式會清空整個站台目錄），才需要額外對那個路徑授權，可以用
`Set-AppPool.ps1 -DataDirectory` 一次做掉（見 D4）。

### D4. 設定應用程式集區常駐執行（重要，容易漏掉）

IIS 應用程式集區預設**閒置 20 分鐘沒有請求就回收**、**固定跑滿 1740 分鐘就強制回收**——
這台主機上跑的背景服務（保留期清除、貼圖內容回填、outbox 排空、媒體下載、頭貼刷新）都不是靠 HTTP 請求
觸發的 `BackgroundService`，行程被回收就整個停掉，且不會有任何錯誤訊息，只是「該做的事
安靜地沒有發生」。

**`EdgeProxy` 主機一樣要做這一步**，理由不同：它一個背景服務都沒有，是只在收到請求時才
做事的被動轉發行程，所以閒置回收一定會發生。回收本身不會掉資料，代價是下一則 LINE webhook
撞上冷啟動——那則請求可能逾時回 502，要靠 LINE 的 redelivery 補送（沒開 redelivery 就是直接
掉那則訊息）。而且回收沒有任何徵兆：proxy 不回報心跳，漏做這一步在畫面上看不出來。

用 `deploy/Set-AppPool.ps1`（系統管理員身分執行）固化這幾項設定：

```powershell
.\Set-AppPool.ps1 -AppPoolName "你的集區名稱" -SiteName "你的網站名稱"
```

站台底下的 application（`EdgeProxy` 通常是這種）要多帶 `-ApplicationPath`，設定才會落在
那個 application 上，而不是站台根目錄：

```powershell
.\Set-AppPool.ps1 -AppPoolName "MSLineProxy" -SiteName "Default Web Site" -ApplicationPath "/MSLine"
```

這支指令稿會把集區設成 `startMode=AlwaysRunning`、閒置逾時與固定間隔回收都歸零，並開啟
站台的 `preloadEnabled`。若把 SQLite 資料庫檔案搬到站台目錄以外（見 D3），加上
`-DataDirectory` 一次把目錄建立與授權都做掉：

```powershell
.\Set-AppPool.ps1 -AppPoolName "你的集區名稱" -SiteName "你的網站名稱" `
    -DataDirectory "C:\ProgramData\MessageService"
```

### D5. 啟動站台

啟動後看 `logs/messageservice-{日期}.log` 確認沒有錯誤——SQLite 環境會在這時自動跑
migrations（含既有舊檔案的一次性橋接，見 [README.md](../README.md) 的 schema 管理段）。

> log 的等級與保留天數由站台目錄下的 `nlog.config` 決定（預設保留 30 天）。程式啟動時會
> `ClearProviders()` 再掛上 NLog，所以 `appsettings.json` 的 `Logging:LogLevel` 對檔案 log
> **不生效**，要調等級請改 `nlog.config` 的 rules。行程在 NLog 初始化之前就炸掉時，唯一的
> 線索是 `logs/nlog-internal.log` 與（若有開啟）`stdoutLogEnabled` 的輸出。

三台拓撲或兩台拆機時，**建議先啟動 Core，再啟動 Edge**——Edge 的 outbox 排空會打
Core 的 ingest API，Core 沒起來的話 Edge 只是把事件暫存在本機 outbox 等待重試，不會遺失，
但先啟動 Core 可以避免一開始就看到一堆重試的 Warning log。

---

## Part E：拆機模式（Edge＋Core）的額外設定

適用情境：webhook 要對外曝露（DMZ），資料庫在內網連不到對外主機——也就是
[DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md) 兩台拓撲裡的切法 B。如果選的是切法 A
（`AllInOne`＋獨立 `Viewer`），不需要這個 Part：沒有 ingest API、沒有 outbox 跨主機轉送、
沒有 `Ingest:ApiKey` 要對齊，照 Part C 填完就好（含「有獨立的 Viewer 主機時」那一條）。除了 Part D 的一般步驟，
拆機模式（Edge＋Core）還要注意：

### E1. Edge ↔ Core 的共用設定

- `Ingest:ApiKey`：**兩端必須逐字相同**，這是收發雙方的共用密鑰
- `Ingest:BaseUrl`（只有 Edge 要設）：指向 Core 主機的網域，例如 `https://core-host.example/`
- `Ingest:AllowedClientIps`（Core 要設）：Edge 連過來時 **Core 看到的來源 IP**，通常是 Edge 的內網或 DMZ 位址，
  不是公網 IP，也不是辦公室網段。由 Core 主動輪詢時 Edge 也要設，見 E1b

### E1b. 防火牆只開通 core→edge 時

預設（`Ingest:Channel=Auto`）不需要任何額外設定：Edge 先試推送，不通就自動改由 Core
輪詢接手；防火牆哪天開通，心跳（每分鐘一次）一送成功就自動升級回推送。要讓它運作，兩端各補一項：

- Core 端加 `Ingest:EdgeBaseUrl`，指向 Edge 主機，例如 `https://edge-host.example/`。
  站台裝在 IIS 子應用程式底下時要把那段路徑寫進來（`http://edge-host/MSLine`），
  結尾有沒有斜線都可以，程式會補齊
- **Edge 端也要設 `Ingest:AllowedClientIps`**，填 Core 主機的內網 IP。這個白名單空清單
  等於全部拒絕，沒設的話 Core 的輪詢一律吃 403

確定 edge→core 這個方向永遠不會開通時，Edge 端可以再加 `Ingest:Channel=Pull`：
不做任何主動連線與探測，`Ingest:BaseUrl` 也可以留空。反過來確定只走推送的環境設 `Push`，
Edge 就不會開放 `/api/edge` 這組端點。

設定完成後，在設定頁的「主機狀態」區塊可以看到每台主機目前走的是「推送」還是「輪詢」。
機制與完整的資料流見 [DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md) 的「通道方向」。

### E1c. Edge 沒有合法憑證時：借用既有的 HTTPS 入口

LINE 要求 webhook URL 是合法憑證的 HTTPS。Edge 主機在內網、沒有憑證時，不需要為它另外
申請——在公司已有合法憑證的對外伺服器上多跑一個轉發站台即可。

`EdgeProxy:TargetBaseUrl` 指向誰不限於 Edge：單機的 `AllInOne` 主機在內網、同樣沒有憑證時，
把它指向那台 `AllInOne` 即可，本節其餘步驟完全相同。

1. **在對外伺服器建立 application**：先在 IIS 管理員新增一個應用程式集區（例如 `MSLineProxy`），
   再到既有站台上按右鍵→「加入應用程式」，別名填 `MSLine`（對外 URL 就是 `https://既有網域/MSLine`），
   **應用程式集區選剛才新增的那個**，實體路徑指向新的發行目錄。
   沿用既有站台的 443 繫結與憑證，不必新增網域或憑證。
2. **集區常駐**：跑 `deploy/Set-AppPool.ps1` 把設定固化下來——
   **這一步不能省**，理由見 D4（proxy 是被動行程，閒置回收必定發生，且沒有任何徵兆）：

   ```powershell
   .\Set-AppPool.ps1 -AppPoolName "MSLineProxy" -SiteName "既有站台名稱" -ApplicationPath "/MSLine"
   ```

   指令稿會一併把 .NET CLR 版本設成「沒有 Managed 程式碼」（ASP.NET Core 走 in-process 裝載，
   不需要 CLR），不必再到 IIS 管理員手動選。
   那台若還沒跑過 ASP.NET Core 站台，需要先裝一次 .NET 10 Hosting Bundle。
3. **發行**：用**同一份** MessageService.Web 發行產物，站台設定檔直接用
   `deploy/appsettings.Production.EdgeProxy.json` 樣板（檔名原樣保留），只要填一個值：
   `EdgeProxy:TargetBaseUrl` 指向 Edge（例 `http://192.0.2.10/MSLine`）。
4. **防火牆**：只需開通 proxy→Edge 單向。Edge 端的 `Ingest:AllowedClientIps`
   **不用為此加東西**——那份白名單保護的是 `/api/edge/*`，webhook 端點靠簽章驗證。
5. **LINE Console**：Webhook URL 改成 `https://既有網域/MSLine/api/line/webhook`，
   按 Verify 應回成功；並確認「Use webhook」開啟、建議一併開啟 redelivery
   （轉發鏈多一個節點，它短暫停機時靠 redelivery 補送）。

驗證順序（在對外伺服器上跑）：

```powershell
curl.exe -i -X POST https://既有網域/MSLine/api/line/webhook -H "Content-Type: application/json" -d "{}"
```

回 **401** 就是整條鏈都通了——proxy 轉發成功、Edge 收到並執行簽章驗證後拒絕這個沒簽章的
假請求。回 502 表示 proxy 連不到 Edge（查防火牆與 `EdgeProxy:TargetBaseUrl`）；
回 404 表示路徑沒對上：查 application 別名與 URL，以及 `EdgeProxy:TargetBaseUrl` 有沒有漏掉 Edge 的
子應用程式路徑（Edge 的 404 會原樣傳回）。

之後發一則真訊息，Edge 的 log 應出現 `Queued ... to outbox`。

「主機狀態」分頁上沒有 proxy 自己的那一列，改看 Edge 那一列的 **EdgeProxy 欄位**
（探測機制與欄位語意見 [DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md) 的「已知限制」）。
顯示「不可達」時檢查 Edge→proxy 的防火牆，以及 proxy 的 `EdgeProxy:AllowedClientIps`
有沒有含 Edge 的 IP；欄位提示的行程啟動時間往前跳，就代表 proxy 被回收過（集區設定漏做的典型症狀）。

### E1d. 讓 Edge 完全不需要對外網路（LINE outbound 也走 proxy）

E1c 只把 webhook「進來」的方向搬到 proxy；Edge 對 LINE 的 outbound（下載媒體、貼圖、
查群組／成員名稱、下載頭貼）預設仍是自己直連 internet。Edge 那台完全沒有對外網路時，
再加這三步：

1. **Edge 端**在站台設定檔的 `Line` 區段填這個鍵（已經有就改它的值），填了就會走代理。
   寫法見[加上樣板沒有的設定](#加上樣板沒有的設定)：

   ```json
   "OutboundProxyBaseUrl": "https://既有網域/MSLine"
   ```

   設定檔裡有寫 `"OutboundVia": "Direct"` 的話要整行刪掉，否則仍然是直連（log 會有一則 Warning）。

2. **EdgeProxy 端**設定 `EdgeProxy:AllowedClientIps`，填 Edge 主機的 IP
   （**空清單＝全擋**，不填的話 Edge 的每個 outbound 都會吃 403）。

3. **防火牆要開通 `Edge → proxy` 這個方向**——注意它與 E1c 的 `proxy → Edge` **相反**，
   只開了 E1c 那個方向的環境要另外開通這一條。

驗證（在 Edge 主機上跑，`<KEY>` 換成 `Line:ChannelAccessToken`）：

```powershell
curl.exe -i -H "Authorization: Bearer <KEY>" https://既有網域/MSLine/line/api/v2/bot/info
```

回 200 並帶 bot 資訊就是整條鏈通了。回 403 表示 `EdgeProxy:AllowedClientIps` 沒把 Edge 的 IP
放進去；回 502 表示 proxy 連不到 LINE。

### E1e. Edge 設定頁（免重啟改設定、連線測試、錯誤排查）

Edge 提供一個極簡設定頁 `/edge-admin`，分三個分頁：**設定**、**連線測試**、**錯誤排查**。

**設定**分頁可以在不重啟站台的情況下改幾個常動的設定，存檔後**立即生效**。設定值以
DPAPI（機器層級）加密後存在 `Db\edge-settings.dat`，優先權高於站台設定檔。

**開啟方式**：在站台設定檔（`appsettings.Production.Edge.json`）加白名單（**這個鍵只能放在這裡**）：

```json
"EdgeAdmin": { "AllowedClientIps": [ "192.0.2.50/32" ] }
```

空清單或未設定＝全擋（頁面回 403）。這個鍵刻意不能從設定頁自己改——
設錯一次就把自己鎖在門外，只能回頭改檔案救。

**能改的設定**：LINE Channel Secret／Channel Access Token、Ingest 共用金鑰、
Ingest 允許來源 IP、Webhook 來源限制（模式與允許 IP）。
其餘設定（部署模式、各種逾時）仍在站台設定檔——它們決定啟動時要註冊哪些服務，
本來就不可能熱生效。例外是 `Line:OutboundVia`／`Line:OutboundProxyBaseUrl`：改檔案即對
outbound client 生效，不需重啟。

**機密的顯示**：頁面永遠不會回傳明文，已設定的只顯示遮罩與末四碼；
要改就直接填新值，**留空表示維持原值**（不會被清成空字串）。

**設定的兩處來源**：第一次啟動前，機密必須放在站台設定檔
（啟動驗證要求 `Line:ChannelSecret` 等鍵非空，站台起不來就進不了設定頁）。
之後改由設定頁接管，加密檔的值優先生效，`appsettings` 的那份就不再是實際生效的值。

**不要把 `appsettings` 裡的機密清空**——它是站台的開機備援。加密檔讀不出來時
（見下一段）設定值會退回 `appsettings`，若那裡是空的，啟動驗證會擋下整個站台，
`/edge-admin` 也就連不上，只能改檔案救。留著舊值則站台照常啟動、設定頁可以進，
用新值存一次檔就復原了。

也因此，`appsettings` 裡的機密值與目前實際生效的值不一致是正常狀態：
盤點設定時以設定頁顯示的末四碼為準，不要以 `appsettings` 的內容為準。

#### 連線測試分頁

一次 POST 對 LINE outbound 用到的**四個網域**各發一個請求，回一張四列表格
（用途／目標／請求網址／IP／結果／說明／經由）。「請求網址」是這次實際送出的絕對網址，
「IP」是目標 host 解析到的位址（IPv4 排前、解析不到顯示「解析失敗」）——這兩欄不論成功
失敗都顯示，拿去跟網管核對防火牆規則用。測試失敗同時寫入 log（Warning，含網址與 IP），
沒開著頁面事後也查得到：

| 用途 | 網域 | 判準 |
|---|---|---|
| 名稱查詢 | `api.line.me`（`GET v2/bot/info`，帶 token） | 2xx 才算成功——這列同時驗 token |
| 媒體內容 | `api-data.line.me` | 收到任何 HTTP 回應＝可達（404 也算通，重點是 TCP/TLS 到得了） |
| 貼圖 | `stickershop.line-scdn.net` | 同上 |
| 頭貼 CDN | `profile.line-scdn.net` | 同上 |

後三列若回 403／502／503／504 會標成失敗——那代表鏈路被擋（proxy 白名單、或 proxy 連不到
LINE），不是「可達」。防火牆要開的就是這四個網域的 443 出站。

兩個按鈕：

- **測試目前生效的 Token**：用這台主機現在生效的 `Line:ChannelAccessToken`。
- **用這個 Token 測試（不儲存）**：填一把候選 token 先驗證再決定要不要存；這條路徑
  **不會寫入加密檔**，且**只影響「名稱查詢」那一列**（其餘三列不吃 token）。

每列標明「經由」：`Direct`（這台自己連 LINE）或 `EdgeProxy(<BaseUrl>)`。走 EdgeProxy 時
目標欄與請求網址顯示的是 **proxy 的 host 與網址**（實際連的就是它，IP 也是 proxy 的）；此時後三列只證明「這台到 proxy 通」，
proxy 到 LINE 的四個洞要在 proxy 那台驗證。`Line:OutboundHere` 推導為 false 的主機沒有
LINE outbound，這個分頁只顯示說明、沒有按鈕。

排查小抄（log 位於 `logs\messageservice-*.log`，錯誤排查分頁也看得到 Warning 以上）：
`Line:ChannelAccessToken 為空` ＝ token 沒填；`401` ＝ token 無效；`網路無法到達`／
`連線逾時`／`連線被拒`／`DNS 解析失敗` ＝ 網路或防火牆，訊息會附實際打向的 host；
`此主機不做 LINE outbound`／`工作正被丟棄` ＝ `Line:OutboundHere` 設定問題，與網路無關。

#### 錯誤排查分頁

三個區塊，開啟頁面當下取得，不會自動更新（重新整理即重取）：

1. **本機最近錯誤**：這個行程記憶體裡最近 200 則 Warning 以上的記錄（時間／等級／分類／
   訊息／例外摘要）。重啟站台即清空。
2. **今日 log 檔尾**：`logs\messageservice-<今天>.log` 的最後 100 行。要翻更早的記錄仍是
   直接看該目錄下的檔案（保留 30 天）。
3. **EdgeProxy 端錯誤**：`Line:OutboundVia=EdgeProxy` 時，向 proxy 的
   `GET /proxy-admin/errors` 取它那台的同一份緩衝（受 `EdgeProxy:AllowedClientIps`
   保護，不需要金鑰）。proxy 連不上時這裡只會顯示連不上的原因——那種情況表示問題可能
   出在 proxy 站台本身，直接去該主機的 `logs\` 目錄看。

**多工作處理程序**：設定檔有檔案監看，同一台上的其他 worker process 寫入後也會熱生效
（IIS 重疊回收期間新舊行程並存時同樣適用）。Edge 的負載很輕，仍建議把應用程式集區的
「工作處理程序最大數目」保持在 1。

**加密檔讀不出來時**：加密檔綁這台機器，複製到別台、或還原映像到不同硬體後就解不開。
這種情況下設定值退回站台設定檔，設定頁頂端會出現一則紅色警示說明目前的狀況
（log 也會記一則 Error）。只要站台設定檔裡還留著機密（見上一段），站台照常啟動、
設定頁進得去，重新填一次並存檔就會覆寫成這台機器解得開的新檔。
退回的舊值多半已經不是 LINE 那邊現在用的那把，這段期間 webhook 會驗簽失敗回 401——
站台起得來的意義是讓設定頁有得進，不是讓服務照常運作，所以看到警示要儘快處理。
重佈站台時 `Db\` 目錄要一併保留
（與 `outbox.db` 同一個目錄，見上方對 `Db\` 的說明）。

### E1f. 只接受來自 EdgeProxy 的 webhook

用了 EdgeProxy 之後，Edge 的 webhook 端點仍然接受任何來源（靠簽章驗證把關）。
要再加一層縱深，可在設定頁把「Webhook 來源限制」改成 `AllowlistOnly` 並填入
EdgeProxy 的 IP——之後直接打 Edge 的 webhook 請求會被回 403，不會進到簽章驗證。

預設是 `Any`：不檢查來源，webhook 端點對任何來源開放。

### E2. IIS 上傳大小限制（容易漏掉的一步）

Core 端會接收 Edge 端轉來的媒體檔案上傳（最大到 `Ingest:MaxContentBytes`，預設 300MB），
但 IIS 的 `requestFiltering` 預設只放行約 28.6MB，程式碼裡調高 Kestrel 的限制擋不住 IIS
這一層。`MessageService.Web/web.config`（已進版控）已經把 `maxAllowedContentLength` 設成
`314572800`（300MB）——如果改了 `Ingest:MaxContentBytes`，記得同步改 `web.config` 這個值，
兩處要對齊。

### E3. Webhook URL 指向 Edge

LINE Console 設定的 Webhook URL 要指向**對外的 Edge 主機**，不是 Core。

### E4. 升級順序：先升 Core 再升 Edge

Edge 端的 outbox 排空預設會打 Core 的批次 ingest 端點（`POST /api/ingest/events-batch`）一次
送整批；如果 Core 還沒升級到有這支端點，Edge 會收到 404 並自動退回逐筆模式（功能不受影響，
只是吞吐量變低），同時記一則警告 log。升級順序遵照這個原則就不會踩到：先升 Core，
確認正常後再升 Edge。

### E5. 加減主機或換角色

見 [Part J](#part-j增減一層)。

---

## Part F：設定 Webhook（所有拓撲都要做）

1. 決定 URL：AllInOne 指向那台主機、拆機模式指向 Edge 主機。固定路徑：
   ```
   https://你的網域/api/line/webhook
   ```
2. LINE Console → channel → **Messaging API** 分頁 → **Webhook settings** →
   Webhook URL 貼上 → **Update**
3. 按 **Verify**，顯示 **Success** 代表網址通、Channel Secret 也對
4. **Use webhook** 切成啟用
5. **Webhook redelivery** 切成啟用（預設關閉）：主機短暫停機、逾時或寫入失敗時，由 LINE 重送補回；沒開就直接掉訊息
6. **Error statistics aggregation** 切成啟用（預設關閉）：開啟後才能在 **Webhook errors** 分頁查到送不進來的時間與原因
7. 用 Bot 的 Basic ID 或 QR code，把 Bot 加入要收錄的正式 LINE 群組

---

## Part G：（選用）開啟應用層加密

要加密訊息內容與媒體檔案的話，**每一台直連資料庫的主機**（AllInOne／Core／Viewer）都要設定
`Encryption:Key`，金鑰產生指令、格式、注意事項見 [ENCRYPTION.md](ENCRYPTION.md)，這裡不重複。
核心規則只有一條：**所有直連資料庫的主機，`Encryption:Key` 必須逐字相同**，不一致的話
文字會顯示成 `ENC2:` 亂碼、媒體會整個 404（Edge 主機不直連資料庫，不需要設這個值）。
可以到設定頁「主機狀態」區塊比對各主機的金鑰指紋，不用等看到亂碼才發現設定沒對齊，
見 [ENCRYPTION.md](ENCRYPTION.md) 的「金鑰指紋」一節。

---

## Part H：部署後驗收清單

- [ ] 站台啟動無錯誤（看 `logs/messageservice-{日期}.log`）
- [ ] `GET /healthz` 與 `GET /healthz/ready` 都回 200（見下方「健康檢查端點」）
- [ ] LINE Console 的 Webhook **Verify** 顯示 Success
- [ ] Bot 加入測試群組後發一則文字，收訊主機（AllInOne／Edge）的 log 出現
      `Queued text message`，能直連資料庫的主機（AllInOne／Core）出現 `DirectIngestSink|Saved text message`
- [ ] 檢視端網頁看得到剛才那則訊息
- [ ] 發一張圖片，幾秒內從 Pending 變成能點開看
- [ ] 用白名單外的 IP 連檢視端，應該被拒絕（驗證 `Viewer:AllowedClientIps` 真的生效）
- [ ] （拆機模式）暫時關掉 Core 端，Edge 端連續發幾則訊息，確認 webhook 仍回 200
      且沒有出現簽章錯誤；重新啟動 Core 端後，觀察 Edge 端的 outbox 自動排空、
      訊息補齊且不重複
- [ ] （拆機模式）檢查 Edge／Core 兩端的 `Line:OutboundHere` 組合：預設值（Edge=true、
      Core=false）不用動；若把媒體下載搬到 Core（Core 顯式設 true），Edge 必須同步顯式
      設 false，否則兩台會重複下載同一批媒體（Core 端啟動 log 會有一則提醒 Warning）
- [ ] **應用程式集區常駐設定已套用**（`Set-AppPool.ps1` 跑過）——打開檢視端設定頁的
      「主機狀態」區塊，確認這台主機的狀態燈是「正常」且「最後回報」在一分鐘內
      （心跳服務跟保留期清除、outbox 排空同樣是 `BackgroundService`，行程被 IIS 回收的話
      心跳會第一個停）
- [ ] 站台目錄的存取權限只開放應用程式集區帳號與管理者——站台設定檔
      含明文機密，不該讓其他人（或其他應用程式集區）讀得到
- [ ] 重佈演練：用你實際會用的重佈方式（不是隨便解壓一份到別的資料夾）跑一次，確認
      站台設定檔還在、內容沒被覆蓋，**且 `Db\messages.db`／
      `Db\outbox.db`（或你改指到的絕對路徑）也還在、資料沒有遺失**——「先清空目錄再放
      新版」的重佈方式（robocopy `/MIR`、Web Deploy 同步刪除、砍資料夾重解壓）預設會把
      `Db\` 與設定檔一起清掉，排除參數見 [Part B](#part-b發布程式) 的「重佈方式注意」
- [ ] （拆機模式）設定頁「主機狀態」區塊看得到 Edge 主機那一列（由 Core 代寫，見
      `POST /api/ingest/heartbeat`），且 outbox 積壓數是 0 或很快歸零
- [ ] （多台直連資料庫）設定頁「主機狀態」區塊裡各主機的「加密金鑰指紋」欄位一致
      （或都是 `—`）——不一致的話代表某台的 `Encryption:Key` 設定跟其他台不同，
      見 [ENCRYPTION.md](ENCRYPTION.md) 的「金鑰指紋」一節

---

## 健康檢查端點

給 IIS、負載平衡器與監控系統用的兩支端點。**所有部署模式都有**（包含沒有 UI 的 `Edge`），
而且**不受 `Viewer:AllowedClientIps` 白名單限制**——監控來源的 IP 通常不在辦公室 LAN 的
白名單裡。回應一律是空 body，不帶版本、主機名或任何設定值。

| 端點 | 語意 | 回應 |
|---|---|---|
| `GET /healthz` | 存活探針。只證明行程還在跑、還能接請求，不碰資料庫 | 恆 200 |
| `GET /healthz/ready` | 就緒探針。有資料庫的模式會 ping 一次資料庫，結果快取 5 秒 | 可連線 200；連不上 503 |

探測結果快取 5 秒（成功與失敗都快取），監控輪詢間隔低於 5 秒也不會增加資料庫連線。
會做這個快取，是因為健康檢查端點刻意排除在 IP 白名單之外，`/healthz/ready` 因此是全站
唯一一個不需任何憑證就能觸發資料庫動作的入口——對 SQL Server 每次都是一次真實連線。
失敗結果同樣快取：資料庫掛掉時若每次探測仍照打，這個保護就白做了。代價是資料庫恢復後
最多晚 5 秒才回報就緒，對監控輪詢的時間尺度無感。

`Edge` 模式沒有本機資料庫，`/healthz/ready` 直接回 200——那台主機的「就緒」本來就不依賴
資料庫，統一回 200 才能讓監控用同一份設定涵蓋所有模式。

監控設定建議：用 `/healthz` 判斷行程存活（失敗就重啟站台），用 `/healthz/ready` 判斷是否
能承接流量（失敗通常是資料庫或連線字串的問題，重啟站台無濟於事）。

---

## Part I：備份與還原

### I1. SQL Server

標準 SQL Server 備份即可（完整備份＋日誌備份，依 RPO 需求排程），沒有這個專案特有的
額外步驟。還原後直接啟動站台，`Database:AutoMigrate`（若開著）會自動確認 schema 版本
一致；若還原到的備份版本落後於目前部署的程式版本，啟動時會自動補跑缺的 migrations
（SQLite／SQL Server 都是同一套機制）。

### I2. SQLite

`messages.db`／`outbox.db` 預設放在站台目錄下的 `Db\` 資料夾（或你改指到的絕對路徑，見 D3）。
各自是**單一檔案**，但啟用 WAL 模式後（本專案預設開啟，見
[README.md](../README.md)）實際上是三個檔案一組：`messages.db`、`messages.db-wal`、
`messages.db-shm`（`outbox.db` 同理）。**只複製主檔案而漏了 `-wal`，還原出來的資料庫會
遺失最近尚未 checkpoint 的異動**——WAL 模式下最新的寫入可能還停留在 `-wal` 檔案裡，
沒有合併回主檔案。

安全備份 SQLite 的兩種做法：

1. **停機備份**：停掉站台（或至少確保沒有寫入行為）後，三個檔案（主檔＋`-wal`＋`-shm`，
   若後兩者存在）一起複製。最簡單可靠，代價是備份當下服務中斷。
2. **線上備份**（不想停機）：先執行一次 checkpoint 把 `-wal` 的內容合併回主檔案，
   再單獨複製主檔案即可（此時 `-wal`/`-shm` 即使還在也只是空殼，不複製也沒關係）：
   ```sql
   PRAGMA wal_checkpoint(TRUNCATE);
   ```
   可以透過 `sqlite3` CLI、或任何能對這個資料庫下 SQL 的工具執行；執行期間會短暫要求
   獨佔存取，跟正常讀寫爭用的機率很低但非零，避開尖峰時段執行。

還原時把備份出來的檔案放回 `ConnectionStrings` 指定的路徑，啟動站台即可。

### I3. 加密金鑰的備份（僅開啟加密時適用）

`Encryption:Key` **必須跟資料庫備份分開保管，但兩者要能同時取得**——這是這個專案備份
策略裡最容易被忽略、後果也最嚴重的一點：

- 只備份資料庫、弄丟金鑰＝**所有已加密的訊息與媒體永久無法讀取**，沒有任何復原機制
  （AES-256-GCM 沒有後門，這是設計目的）
- 只備份金鑰、弄丟資料庫備份＝金鑰本身沒有意義，但至少沒有訊息被鎖死的風險
- 兩者放在同一個地方備份（例如金鑰寫在跟資料庫備份同一個檔案伺服器上）＝**等於沒有分開
  保管的意義**，那個位置一旦外洩，資料庫備份與金鑰一起被拿走，加密形同虛設

建議：金鑰另外存進密碼管理器或密鑰保管服務，不要跟著資料庫備份的例行排程一起處理；
一次金鑰輪替或人員異動後，記得同步更新保管處的副本。

### I4. 建議的還原演練頻率

備份沒有實際還原驗證過，等同沒有備份。建議至少：

- 新環境上線時做一次「從備份完整還原」的演練，確認流程本身可行、耗時多久
- 之後每半年到一年重複一次，尤其是資料量成長之後——還原耗時會隨資料量增加，
  過時的耗時估計會讓真正需要還原時的 RTO（復原時間目標）評估失準

---

## 保留期清除與磁碟空間（SQLite）

`RetentionCleanupService` 每天依 `ViewerSettings.RetentionDays`（預設 3 年）刪除逾期訊息，
連帶 CASCADE 帶走媒體內容。**SQLite 刪資料只會把 page 標成 free，資料庫檔案不會縮小**——
釋出的空間會被之後寫入的資料重複使用，但磁碟上看到的檔案大小維持不變。三年保留期到期、
清掉數十 GB 影片之後，磁碟可用空間一個 byte 都不會回來。

清除完成且真的刪到資料時，log 會記一則 Warning 說明這件事並附上目前的資料庫檔案大小，
不會讓人以為「清過了空間就會回來」。

> 另一則要注意的 Warning：`Deleted N orphaned MessageContentBlob(s)`。刪訊息之後 blob 子列
> 是靠 `GroupMessages → MessageContents → MessageContentBlobs` 兩層 FK cascade 一起消失的，
> 清除流程每輪結束會補一句孤兒回收當安全網。**正常情況這裡永遠刪 0 列、不會有 log**；
> 出現非 0 表示 cascade 沒有作用（例如資料庫是用不建外鍵的工具還原的），要去查，
> 否則「刪了訊息但空間沒還回來」會一路靜默到硬碟滿。

要實際回收空間只能人工執行 `VACUUM`：

```bash
sqlite3 messages.db "VACUUM;"
```

執行前必須知道的三件事：

- **要停站台**。`VACUUM` 會整個重建資料庫檔案並持有寫入鎖，執行期間任何寫入都會失敗。
- **需要暫存空間**。重建過程中磁碟上會同時存在新舊兩份，至少要準備等同目前資料庫大小的
  可用空間。
- **耗時隨檔案大小成長**。數十 GB 的資料庫可能要跑很久，排在維護時段。

`PRAGMA incremental_vacuum` 不適用：它要求資料庫**建立時**就設定 `auto_vacuum=INCREMENTAL`，
既有的資料庫改不了這個屬性。

SQL Server 沒有這個問題，不需要對應的步驟。

---

## Part J：增減一層

每一層都可以隨需求加上或拿掉，同一份發行產物不必重新編譯。各層的組合與選擇見
[DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md#前端與後端的分層)，nginx 主機的安裝見
[deploy/nginx/windows-install.md](../deploy/nginx/windows-install.md)。

### J1. 動手前

- **先確認 LINE Console 的 Webhook redelivery 已開**。停集區期間的訊息要靠 LINE 重送。
- **「改 webhook 入口」是指改最靠近的上一層**，改完都到 LINE Console 按 Verify：

  | 收 webhook 的主機前面是 | 改哪裡 |
  |---|---|
  | 沒有前端 | LINE Console 的 Webhook URL |
  | nginx | nginx 的 `site.conf` [4]，改完重新載入 |
  | `EdgeProxy` | 它的 `EdgeProxy:TargetBaseUrl`，改完回收集區 |

  只有直接面對 LINE 的那台需要公開的 HTTPS 入口。
- **有些設定存檔就生效，有些要回收集區。** 改設定檔不會讓 IIS 自動重啟，漏了這步會以為改好了：

  | 存檔就生效 | 要回收集區 |
  |---|---|
  | 所有 `AllowedClientIps` 白名單、`WebhookSource:*`、兩把 LINE 金鑰、`Line:OutboundVia`、`Line:OutboundProxyBaseUrl`、更換 `Ingest:ApiKey` | `ForwardedHeaders:*`、`Viewer:Enabled`、`Ingest:ApiKey`（從無到有）、`Ingest:BaseUrl`、`Ingest:EdgeBaseUrl`、`Ingest:Channel`、`EdgeProxy:TargetBaseUrl`、`Database:*`、`ConnectionStrings:*` |

- **Edge 只要在設定頁按過儲存，頁面上的項目就一律到設定頁改**，包含當時沒動過的 webhook 來源限制。
  加密檔優先於設定檔，改後者可能沒有作用，IP 清單還可能兩邊混在一起。
- **換角色要先停集區**，改檔名後綴，同時改掉或刪掉檔案裡的 `Deployment:Mode`，再啟動。兩者不一致會啟動失敗；
  執行中改檔名會立刻失去所有設定，檢視端回 403、webhook 回 401。
- 後端在 nginx 後面時，`Http:UseHttpsRedirection` 維持關閉，否則 webhook 會收到轉址而失敗；
  後端 IIS 站台要有一個不限主機名稱的內部繫結，nginx 才連得上。

### J2. 步驟總表

依順序做，前一步確認成功才做下一步。

| 動作 | 步驟 |
|---|---|
| webhook 前加 nginx | 後面那台有開 webhook 來源限制時，先加 nginx 的 IP → 架好 nginx，驗證得到 401 → LINE 網址改指 nginx |
| 拿掉 webhook 的 nginx | 後面那台先備妥公開的 HTTPS 入口 → 放寬來源限制 → LINE 網址改指它 → 關掉 `site.conf` [8] 的 `webhook.conf` 那一行並重新載入。**不可直接停掉 nginx**，它可能還負責其他層 |
| 加 `EdgeProxy` | 新機用 `EdgeProxy` 樣板填 `EdgeProxy:TargetBaseUrl` → 後端的 webhook 來源限制加上它的 IP → 改 webhook 入口 |
| 拿掉 `EdgeProxy` | 先把 LINE 對外請求改走別條路（[J4](#j4-切換-line-對外請求)）→ 後面那台有開 webhook 來源限制時：上一層是 nginx 就加它的 IP，直接面對 LINE 就放寬 → 直接面對 LINE 時備妥公開的 HTTPS 入口 → 改 webhook 入口，指到 `EdgeProxy` 後面那台 → 停用，並從來源限制移除它的 IP |
| 檢視端前加 nginx | 見 [J3](#j3-檢視端前加-nginx) |
| 拿掉檢視端的 nginx | 防火牆放行使用者直連後端 → 通知使用者改網址 → 關掉 `site.conf` [8] 的 `viewer.conf` 那一行並重新載入 → **最後**才清掉後端的 `ForwardedHeaders:KnownProxies`、回收集區 |
| 加 Viewer | 資料庫必須是 SQL Server（SQLite 不能跨機共用）→ 原機若是 `AllInOne`，設 `Database:SqliteFallback=false` 並回收集區 → 新機用 Viewer 樣板填連線字串與 `Viewer:AllowedClientIps`，有啟用加密時另填同一把 `Encryption:Key` → 檢視端前有 nginx 時照下方「換檢視端主機」，沒有就通知使用者改網址 → 清空原機的 `Viewer:AllowedClientIps` |
| 拿掉 Viewer | 原機填 `Viewer:AllowedClientIps`；有寫 `Viewer:Enabled=false` 就移除並回收集區 → 檢視端前有 nginx 時照下方「換檢視端主機」，沒有就通知使用者改網址 → 停用新機 |
| `AllInOne` 拆成 `Edge`＋`Core` | 見 [J6](#j6-allinone-拆成-edgecore) |
| `Edge`＋`Core` 併回 `AllInOne` | 見 [J7](#j7-edgecore-併回-allinone) |

**換檢視端主機**（檢視端前有 nginx 時，使用者的網址不變）：目標主機先填 `Viewer:AllowedClientIps` 與
`ForwardedHeaders:KnownProxies`，回收集區 → 改 `site.conf` [4] 的檢視端後端，重新載入 → 確認開得到 →
才清空舊機的白名單或停用舊機。

### J3. 檢視端前加 nginx

1. nginx 對外開放時，先確認它看得到真實來源：用手機行動網路開 `https://網域/healthz`（會回 403），再看 nginx 主機上
   `C:\ms-nginx\logs\access-日期.log` 的第一欄。是手機的公網 IP 才可以繼續；**是路由器的內網 IP 就不可啟用**，否則外網任何人都進得來。
2. 後端填 `ForwardedHeaders:KnownProxies`＝nginx 的 IP，**回收集區**。`Viewer:AllowedClientIps` 維持使用者的網段，
   **不要加 nginx 的 IP**。
3. 填 `site.conf` [6]，打開 [8] 的 `viewer.conf` 那一行，重新載入。
4. 內部使用者用同一個網域開，內網 DNS 指到 nginx 的內網 IP。用 IP 開會被關閉連線。
5. 防火牆不讓使用者網段直連後端；Edge 與監控另外放行。

確認方式：從白名單內的電腦開得到，而且後端 log 沒有「前面的代理沒有被信任」的警告；
從白名單外的電腦開回 403，這是 nginx 擋下的，只出現在 nginx 的 access log。
白名單內也得到 403、頁面寫著「前面有代理伺服器」，或 log 有上面那則警告時，代表第 2 步沒有生效，多半是忘了回收集區。

### J4. 切換 LINE 對外請求

下載媒體、查名稱與頭貼可以由收 webhook 的主機直連 LINE，或經由 nginx、`EdgeProxy`。

1. 新路徑先開好，並設好允許清單：nginx 是 `site.conf` [5]，`EdgeProxy` 是 `EdgeProxy:AllowedClientIps`。
   填的是**直接連到它的那一層**的 IP：走 nginx 再到 `EdgeProxy` 時，前者填 Edge，後者填 nginx。
2. 改 `Line:OutboundProxyBaseUrl`；要改回直連就清空。**設定檔裡有寫 `Line:OutboundVia` 時整行刪掉**
   （留空字串會啟動失敗）：寫著 `Direct` 又填網址的話仍然是直連，測試照樣成功，等到防火牆收掉外網才會壞。
3. 用設定頁做連線測試，再發一張圖片與一段影片，**並確認新路徑那台有收到 `/line/` 開頭的請求**：nginx 看
   `C:\ms-nginx\logs\access-日期.log`；`EdgeProxy` 看 IIS 記錄（預設在 `C:\inetpub\logs\LogFiles`，約一分鐘後才寫入），
   它自己的 `logs\` 只記失敗的轉發。檢視端「主機狀態」裡 Edge 那一列的 EdgeProxy 欄最多晚一分鐘更新，要重新整理才看得到。
4. 關掉舊路徑。

切換後要立刻確認：連續失敗約 2～3 小時後，那段期間的媒體就不會再自動重試。

### J5. 換角色時要跟著搬的設定

| 設定 | 漏了會怎樣 |
|---|---|
| `Line:ChannelSecret`、`Line:ChannelAccessToken` | 啟動失敗 |
| `WebhookSource:*`（有開 webhook 來源限制時） | **變成不限制來源**，沒有任何錯誤 |
| `Line:OutboundProxyBaseUrl`，以及有寫的 `Line:OutboundVia`（對外請求走代理時） | 主機沒有外網時，媒體全部下載失敗 |
| 直接收到這台請求的那一層，允許清單改成新主機的 IP（經 nginx 時只改 `site.conf` [5]，不動 `EdgeProxy`） | 同上，代理回 403 |

Edge 用設定頁改過的值存在加密檔裡，不會出現在設定檔，要逐項核對設定頁。

### J6. AllInOne 拆成 Edge＋Core

1. 原機填 `Ingest:ApiKey` 與 `Ingest:AllowedClientIps`（Edge 的 IP），回收集區。
2. 架 Edge：搬 [J5](#j5-換角色時要跟著搬的設定) 的設定，`Ingest:ApiKey` 填同一把，`Ingest:BaseUrl` 指向原機。
   Edge 連不到原機、要用拉取模式時：原機另填 `Ingest:EdgeBaseUrl` 並回收集區；Edge 填 `Ingest:Channel=Pull` 與
   `Ingest:AllowedClientIps`（原機的 IP）。
3. 改 webhook 入口指到 Edge，發一則測試訊息，在檢視端看到才繼續。
4. 等原機的佇列歸零（檢視端設定頁「主機狀態」的「Outbox 積壓」欄）→ 停原機集區 → 換成 `Core` 角色，**保留原本的
   `ConnectionStrings`**，移除設定檔裡寫的 `Line:OutboundHere` → 啟動。佇列裡還有殘留時，`Core` 會在啟動後把它送完。

### J7. Edge＋Core 併回 AllInOne

1. 沿用原 `Core` 的設定檔，補上 [J5](#j5-換角色時要跟著搬的設定) 的設定。用 SQL Server 時加
   `Database:SqliteFallback=false`，否則啟動時資料庫連不上會寫進本機的 SQLite。
2. `Ingest:*` 全部保留（拉取模式包含 `Ingest:EdgeBaseUrl`），移除設定檔裡寫的 `Line:OutboundHere`，
   不要帶入 `Ingest:Channel`。
3. 停集區 → 換成 `AllInOne` 角色 → 啟動。
4. 改 webhook 入口指到這台，發一則測試訊息。
5. 先等兩分鐘，再確認下面兩項，都符合才停用 Edge。「主機狀態」每分鐘才更新一次，剛切換時看到的 0 可能是切換前的數字。
   - 「主機狀態」裡 Edge 那一列在線上，而且「Outbox 積壓」是 0。
   - Edge 的 log 沒有死信（dead-lettered）提醒，也沒有「收回或編輯事件尚未送出」；有的話要等到之後出現
     「積壓的收回與編輯事件已全部送出」。「Outbox 積壓」不含收回與編輯。

   太早停用時，沒送完的訊息留在 Edge 的 `outbox.db`，重新啟動 Edge 就會補送。
6. 確定不會再啟動舊的 Edge 之後，把 `Ingest:EdgeBaseUrl`、`Ingest:ApiKey`、`Ingest:AllowedClientIps` 一起移除並回收集區，
   再到「主機狀態」移除舊 Edge 那一列。留著 `Ingest:EdgeBaseUrl` 會一直輪詢，log 每 10 分鐘一則警告。

---

## 常見部署錯誤

| 症狀 | 原因 |
|---|---|
| 網頁全部 500 | 資料表沒有建立成功（看 log）。SQLite：資料夾權限不夠。SQL Server：登入沒有建表權限，或 `Database:AutoMigrate=false` 卻沒有手動更新 |
| 檢視端連不進去 | `Viewer:AllowedClientIps` 沒設或 IP 不在名單內（空陣列＝全拒，是刻意設計） |
| Webhook Verify 失敗 | Channel Secret 錯、防火牆沒開對外 port、或憑證無效；完整排查見 [LINE-BOT-SETUP.md](LINE-BOT-SETUP.md#疑難排解) |
| 群組訊息完全收不到 | 沒開 Allow bot to join group chats、沒開 Use webhook，或群組裡已經有別的官方帳號 |
| 訊息卡在 Pending 不會變 Completed | Channel Access Token 錯誤／過期；拆機模式檢查 `Ingest:ApiKey` 兩端是否一致 |
| SQLite 寫入失敗（EACCES 之類） | IIS 應用程式集區帳號沒有資料夾寫入權限 |
| 拆機模式大檔案上傳失敗 | `web.config` 的 `maxAllowedContentLength` 跟 `Ingest:MaxContentBytes` 沒對齊（見 [Part E2](#e2-iis-上傳大小限制容易漏掉的一步)） |
| 加密後訊息變亂碼／媒體全部消失 | 各主機的 `Encryption:Key` 不一致 |
| 半夜的保留期清除／outbox 排空沒有動靜 | 應用程式集區被閒置逾時或固定間隔回收殺掉——確認 [Part D4](#d4-設定應用程式集區常駐執行重要容易漏掉) 的常駐設定有套用 |
| Edge 端 log 出現找不到 events-batch（404）的警告 | Core 端還沒升級到支援批次端點，功能仍正常（自動退回逐筆模式），升級 Core 後警告會自動消失 |
| 明明填了 SQL Server 連線字串，AllInOne 站台卻在用本機 SQLite | 啟動時 SQL Server 探測失敗，觸發了救場（`Database:SqliteFallback`，預設開啟）——看 log 裡的 Error 訊息找失敗原因，或打開檢視端設定頁「主機狀態」分頁看救援模式警告；修好 SQL Server 後重啟即可切回，見 [部署前要決定的事](#部署前要決定的事) |

---

## 參考文件

- [LINE-BOT-SETUP.md](LINE-BOT-SETUP.md) — LINE Bot 建立與本機測試的完整逐步教學（含疑難排解）
- [DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md) — AllInOne／Edge／Core／Viewer／EdgeProxy 五種角色的架構與設計理由
- [ENCRYPTION.md](ENCRYPTION.md) — 應用層加密設定
- [README.md](../README.md) — 要填的設定、資料表結構、API
- [SETTINGS.md](SETTINGS.md) — 有預設值、一般不用填的進階設定
