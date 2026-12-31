<#
.SYNOPSIS
    把 IIS 應用程式集區設成「一直開著」，避免背景服務（保留期清除／outbox 排空／
    媒體下載／頭貼刷新／主機心跳）被閒置逾時或固定間隔回收殺掉——這幾個是
    BackgroundService，行程被回收時就整個停掉，見 docs/history/CONSOLIDATION-PLAN.md 問題1、
    docs/DEPLOYMENT-GUIDE.md 的驗收清單（「主機狀態燈號是正常」那條——心跳跟其他
    背景服務同生共死，行程被回收時心跳會第一個反映出來）。

    EdgeProxy 主機一樣要跑這支：它一個背景服務都沒有、是純被動的轉發行程，被回收時
    完全沒有徵兆，症狀要等下一則 LINE webhook 進來撞上冷啟動才會出現（可能吃 502、
    靠 redelivery 補送）。它通常部署成既有站台底下的一個 application，用 -ApplicationPath
    指定，見 docs/DEPLOYMENT-GUIDE.md 的 E1c。

    這些是 applicationHost.config 層級的設定，進不了專案裡的 web.config，只能用這支指令稿
    或 IIS 管理員手動設定固化下來；不管理任何機密或部署拓撲設定，那些在
    appsettings.Production.json（見同目錄的樣板）。

.PARAMETER AppPoolName
    要調整的應用程式集區名稱（必要）。

.PARAMETER SiteName
    要開啟 preloadEnabled 的網站名稱。省略則跳過這一步，只調整集區本身
    （AlwaysRunning／閒置逾時／固定間隔回收這三項已經足以避免行程被殺，
    preloadEnabled 是錦上添花——集區重新啟動後不用等第一個真實請求進來才啟動應用程式）。

.PARAMETER ApplicationPath
    站台底下的 application 別名（例如 EdgeProxy 的 "/MSLine"）。省略則所有站台層級的設定
    （preloadEnabled、暖機）作用在站台根目錄。開頭沒有斜線時會自動補上。

.PARAMETER DataDirectory
    只在你要把 ConnectionStrings（Sqlite／Outbox）指到
    站台目錄以外的絕對路徑時才需要——例如 "C:\ProgramData\MessageService"。省略則跳過，
    預設的 Db\ 相對路徑（在站台目錄底下）由應用程式自己在第一次啟動時建立，不需要這一步。
    有給值的話，這裡會建立目錄並授與這個應用程式集區身分（IIS AppPool\<AppPoolName>）
    完整控制權限——Microsoft.Data.Sqlite 不會自動建立不存在的目錄，站台目錄以外的路徑
    也不會自動繼承到集區身分的存取權，兩者都要手動補上。

.EXAMPLE
    .\Set-AppPool.ps1 -AppPoolName "MessageService" -SiteName "MessageService"

.EXAMPLE
    .\Set-AppPool.ps1 -AppPoolName "MessageService" -SiteName "MessageService" `
        -DataDirectory "C:\ProgramData\MessageService"

.EXAMPLE
    # EdgeProxy：部署在既有站台 "Default Web Site" 底下的 /MSLine application
    .\Set-AppPool.ps1 -AppPoolName "MSLineProxy" -SiteName "Default Web Site" -ApplicationPath "/MSLine"

.NOTES
    在目標 Windows Server 上以系統管理員身分執行；本機開發機不需要跑這支。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$AppPoolName,

    [Parameter(Mandatory = $false)]
    [string]$SiteName,

    [Parameter(Mandatory = $false)]
    [string]$ApplicationPath,

    [Parameter(Mandatory = $false)]
    [string]$DataDirectory
)

$ErrorActionPreference = 'Stop'

Import-Module WebAdministration -ErrorAction Stop

$poolPath = "IIS:\AppPools\$AppPoolName"
if (-not (Test-Path $poolPath)) {
    throw "找不到應用程式集區 '$AppPoolName'——請先在 IIS 管理員建好集區，或確認名稱正確。"
}

Write-Host "設定應用程式集區 '$AppPoolName'..." -ForegroundColor Cyan

# managedRuntimeVersion=""＝IIS 管理員上的「沒有 Managed 程式碼」。ASP.NET Core 走
# in-process 裝載（web.config 的 hostingModel="inprocess"），由 ANCM 直接載入 .NET runtime，
# 不需要也不該載入 .NET Framework CLR。設成 v4.0 只是白白多載一份 CLR 進 worker process
Set-ItemProperty -Path $poolPath -Name "managedRuntimeVersion" -Value ""

# startMode=AlwaysRunning：集區啟動時就把應用程式帶起來，不等第一個請求
Set-ItemProperty -Path $poolPath -Name "startMode" -Value "AlwaysRunning"

# 閒置逾時歸零＝關閉「沒有請求就回收」——BackgroundService 不會產生 HTTP 請求，
# 半夜沒人傳訊息時預設 20 分鐘閒置逾時會把整個行程連同保留期清除、outbox 排空一起殺掉
Set-ItemProperty -Path $poolPath -Name "processModel.idleTimeout" -Value ([TimeSpan]::Zero)

# 固定間隔回收歸零＝關閉「跑滿 N 分鐘就強制回收」——預設 1740 分鐘（29 小時），
# 回收當下如果剛好在下載大檔案或跑保留期清除，會被腰斬重來
Set-ItemProperty -Path $poolPath -Name "recycling.periodicRestart.time" -Value ([TimeSpan]::Zero)

# 關閉重疊回收：即使其他原因觸發回收（設定變更、記憶體上限），IIS 預設仍會在新舊兩個
# worker process 重疊執行的那段期間同時跑兩份 OutboxForwarderService／ContentDownloadService。
# 落地端冪等所以不會產生髒資料，但會重複下載媒體、也會放大 migration mutex 的競爭視窗
Set-ItemProperty -Path $poolPath -Name "recycling.disallowOverlappingRotation" -Value $true

Write-Host "  managedRuntimeVersion = （沒有 Managed 程式碼）" -ForegroundColor Green
Write-Host "  startMode = AlwaysRunning" -ForegroundColor Green
Write-Host "  processModel.idleTimeout = 0（關閉閒置回收）" -ForegroundColor Green
Write-Host "  recycling.periodicRestart.time = 0（關閉固定間隔回收）" -ForegroundColor Green
Write-Host "  recycling.disallowOverlappingRotation = true（關閉重疊回收）" -ForegroundColor Green

# Application Initialization 是 preloadEnabled 真正生效的前提（沒裝這個角色服務，
# preloadEnabled 設了也不會有效果，集區還是要等第一個請求才真正啟動），也是下面
# 暖機設定的前提——沒裝就寫入 applicationInitialization，站台會直接 500.19。
# 用 ServerManager 模組偵測（Windows Server 專用，客戶端 SKU 沒有這個模組屬正常）；
# $null 代表偵測不出來，這時保守跳過暖機設定
$appInitInstalled = $null
try {
    Import-Module ServerManager -ErrorAction Stop
    $feature = Get-WindowsFeature -Name Web-AppInit -ErrorAction Stop
    if ($feature) {
        $appInitInstalled = [bool]$feature.Installed
    }
}
catch {
    Write-Verbose "無法偵測 Application Initialization 角色服務安裝狀態（可能不是 Windows Server，或 ServerManager 模組不可用）——請自行確認。"
}

if ($appInitInstalled -eq $false) {
    # 字串必須先組好再傳給 Write-Warning——PowerShell 5.1 會把「"字串" + "字串"」解析成
    # 多個位置參數而不是字串串接運算，直接傳會丟參數繫結錯誤
    $appInitWarning = "尚未安裝 IIS 的 Application Initialization 角色服務（Web-AppInit）——" +
        "preloadEnabled 不會真正生效，集區仍會等第一個請求才啟動應用程式，暖機設定也一併略過。" +
        "可用「Install-WindowsFeature Web-AppInit」安裝，或透過『新增角色及功能』精靈勾選" +
        "『應用程式初始設定』。"
    Write-Warning $appInitWarning
}

if ($SiteName) {
    $sitePath = "IIS:\Sites\$SiteName"
    if (-not (Test-Path $sitePath)) {
        Write-Warning "找不到網站 '$SiteName'，略過 preloadEnabled 與暖機設定。"
    }
    else {
        # 設定作用的位置：有 -ApplicationPath 就是站台底下那個 application，否則是站台本身
        $normalizedAppPath = $null
        if ($ApplicationPath) {
            $normalizedAppPath = $ApplicationPath.Trim()
            if (-not $normalizedAppPath.StartsWith('/')) {
                $normalizedAppPath = "/$normalizedAppPath"
            }
            $normalizedAppPath = $normalizedAppPath.TrimEnd('/')
        }

        $targetDescription = $SiteName
        $configLocation = $SiteName
        $preloadOk = $true

        if ($normalizedAppPath) {
            $appPsPath = "IIS:\Sites\$SiteName$normalizedAppPath"
            if (-not (Test-Path $appPsPath)) {
                Write-Warning "找不到 application '$SiteName$normalizedAppPath'，略過 preloadEnabled 與暖機設定。"
                $preloadOk = $false
            }
            else {
                # application 自己的 preloadEnabled；站台的 applicationDefaults 只是新 application
                # 的預設值，對已經建好的 application 不會回頭套用
                Set-ItemProperty -Path $appPsPath -Name "preloadEnabled" -Value $true
                $targetDescription = "$SiteName$normalizedAppPath"
                $configLocation = "$SiteName$normalizedAppPath"
                Write-Host "  application '$targetDescription' 的 preloadEnabled = true" -ForegroundColor Green
            }
        }
        else {
            Set-ItemProperty -Path $sitePath -Name "applicationDefaults.preloadEnabled" -Value $true
            Write-Host "  網站 '$SiteName' 的 preloadEnabled = true" -ForegroundColor Green
        }

        if ($preloadOk -and $appInitInstalled -eq $true) {
            # 暖機：集區重新啟動後主動打一次 /healthz 把應用程式帶起來，不等第一個真實請求。
            # /healthz 所有部署模式都有、不受 IP 白名單限制、不碰資料庫，是最合適的暖機目標。
            #
            # 寫進 applicationHost.config 的 <location> 而不是站台的 web.config：專案的 web.config
            # 是發行產物的一部分，每次部署都會被覆蓋；而且 applicationInitialization 區段在
            # 未安裝 Web-AppInit 的機器上會讓整個站台 500.19，留在 applicationHost.config
            # 至少不會跟著發行產物散佈出去
            $appInitFilter = 'system.webServer/applicationInitialization'
            Set-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $configLocation `
                -Filter $appInitFilter -Name 'doAppInitAfterRestart' -Value $true

            # 重跑這支指令稿時不要疊出第二筆一樣的暖機頁——集合類設定沒有 upsert，
            # Add 會無條件追加
            $existingPages = Get-WebConfiguration -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $configLocation `
                -Filter "$appInitFilter/add"
            $alreadyConfigured = $false
            foreach ($page in $existingPages) {
                if ($page.initializationPage -eq '/healthz') {
                    $alreadyConfigured = $true
                    break
                }
            }

            if (-not $alreadyConfigured) {
                Add-WebConfiguration -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $configLocation `
                    -Filter $appInitFilter -Value @{ initializationPage = '/healthz' }
            }

            Write-Host "  '$targetDescription' 的暖機設定 = /healthz（doAppInitAfterRestart）" -ForegroundColor Green
        }
    }
}

if ($DataDirectory) {
    Write-Host "設定資料目錄 '$DataDirectory'..." -ForegroundColor Cyan

    if (-not (Test-Path $DataDirectory)) {
        New-Item -ItemType Directory -Path $DataDirectory -Force | Out-Null
        Write-Host "  已建立目錄" -ForegroundColor Green
    }

    # ApplicationPoolIdentity 這種虛擬帳戶只在 IIS AppPool\<名稱> 這個寫法下可解析——
    # 不是真的 Windows 帳戶，用一般的 Get-Acl 帳戶查詢方式找不到它
    $identity = "IIS AppPool\$AppPoolName"
    $acl = Get-Acl -Path $DataDirectory
    $accessRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        $identity, "Modify", "ContainerInherit,ObjectInherit", "None", "Allow")
    $acl.AddAccessRule($accessRule)
    Set-Acl -Path $DataDirectory -AclObject $acl

    Write-Host "  已授與 '$identity' 完整控制權限" -ForegroundColor Green
    # JSON 字串裡的反斜線要寫兩個，印出可以直接貼進設定檔的樣子
    $jsonDirectory = $DataDirectory.TrimEnd('\').Replace('\', '\\')
    Write-Host "  請在站台設定檔（appsettings.Production.<模式>.json）加上這個區段：" -ForegroundColor Yellow
    Write-Host "  `"ConnectionStrings`": {" -ForegroundColor Yellow
    Write-Host "    `"Sqlite`": `"Data Source=$jsonDirectory\\messages.db`"," -ForegroundColor Yellow
    Write-Host "    `"Outbox`": `"Data Source=$jsonDirectory\\outbox.db`"" -ForegroundColor Yellow
    Write-Host "  }" -ForegroundColor Yellow
}

Write-Host "完成。" -ForegroundColor Cyan
Write-Host "驗證（收 webhook／有資料庫的主機）：打開檢視端設定頁的「主機狀態」分頁，確認這台主機的" -ForegroundColor Cyan
Write-Host "狀態燈是「正常」且最後回報在一分鐘內——心跳跟保留期清除等背景服務同生共死，" -ForegroundColor Cyan
Write-Host "行程被回收時心跳會第一個停。" -ForegroundColor Cyan
Write-Host "驗證（EdgeProxy 主機）：它不回報心跳，改在主機狀態分頁看 EdgeProxy 欄位是「可達」；" -ForegroundColor Cyan
Write-Host "該欄位的提示會顯示 proxy 的行程啟動時間，那個時間往前跳就代表它被回收或重啟過。" -ForegroundColor Cyan
