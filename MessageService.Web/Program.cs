using MessageService.Options;
using MessageService.Services;
using MessageService.Web.Configuration;
using MessageService.Web.Diagnostics;
using MessageService.Web.Startup;
using NLog.Web;

// 從第一行就包起來：任何啟動失敗都要先寫進 log 檔，再原樣拋出
try
{
    var builder = WebApplication.CreateBuilder(args);

    var suffixResult = DeploymentModeFileLocator.Locate(
        builder.Environment.ContentRootPath,
        builder.Environment.EnvironmentName);

    if (suffixResult.Status == DeploymentModeFileLocatorStatus.Conflict)
    {
        throw new InvalidOperationException(
            $"偵測到多個後綴設定檔（{string.Join(", ", suffixResult.ConflictingFiles)}），同一環境只能存在一份後綴設定檔。");
    }

    if (suffixResult.Status == DeploymentModeFileLocatorStatus.Found)
    {
        builder.Configuration.AddJsonFile(suffixResult.FilePath!, optional: false, reloadOnChange: true);
        DeploymentModeFileLocator.ValidateModeConsistency(
            suffixResult.Mode!.Value,
            suffixResult.FileName!,
            DeploymentModeFileLocator.ReadDeclaredMode(suffixResult.FilePath!));

        // 後綴模式要寫回設定鏈，不能只改下面那個區域變數：Configure<DeploymentOptions> 綁的是
        // 設定鏈，後綴檔沒寫 Deployment:Mode（本機制的正常用法）時，所有透過 IOptions 讀模式的
        // 元件（EdgeChannelState、心跳回報、EdgeController）會讀到基底 appsettings.json 的舊值
        builder.Configuration.AddInMemoryCollection(
            [new KeyValuePair<string, string?>("Deployment:Mode", suffixResult.Mode!.Value.ToString())]);

        Console.WriteLine($"採用後綴檔 {suffixResult.FileName}，模式 = {suffixResult.Mode}");
    }
    else
    {
        Console.WriteLine("未找到後綴設定檔，模式來自 Deployment:Mode");

        // 放了後綴檔卻拼錯模式名（或用了舊名）時最難查：現象是「明明放了 Edge 設定檔卻起成
        // AllInOne」。靜默退回舊制之前先把看到的檔案與合法後綴記下來。用 NLog 直接寫（會進主控台與
        // log 檔）：這裡還沒有 ILogger，而後面任何一步啟動失敗時都需要這行線索
        foreach (var ignored in suffixResult.IgnoredFiles)
        {
            NLog.LogManager.GetLogger("Startup").Warn(
                "忽略 {0}：模式後綴必須是 AllInOne／Edge／Core／Viewer／EdgeProxy 其中之一" +
                "（舊名 Full／Line／Db 只能寫在 Deployment:Mode，不能當檔名後綴）。",
                ignored);
        }
    }

    // 合併前 AllowedClientIps 是檢視端與 ingest API 各自一份 appsettings.json 裡的同名 key，
    // 互不影響；合併成單一 appsettings.json 後，這個舊 key 一旦還有值，會被誤以為同時套用到
    // 兩邊——寧可直接擋啟動，也不要讓拆機部署的白名單被悄悄共用（見 docs/history/CONSOLIDATION-PLAN.md）
    var legacyAllowedClientIps = builder.Configuration.GetSection("AllowedClientIps").Get<string[]>();
    if (legacyAllowedClientIps is { Length: > 0 })
    {
        throw new InvalidOperationException(
            "偵測到舊版設定鍵 AllowedClientIps（合併前檢視端與 ingest API 各自的白名單）。這個 key 已拆成 " +
            "Viewer:AllowedClientIps（檢視端）與 Ingest:AllowedClientIps（ingest API），請把原本的值搬到" +
            "對應的新 key 並移除舊 key。");
    }

    builder.Logging.ClearProviders();
    builder.Host.UseNLog();

    // 部署角色：見 Options/DeploymentOptions.cs 與 docs/DEPLOYMENT-MODES.md。原始讀取（不透過
    // DI）是因為 AddMessageServiceCore 內的 AddControllers 需要在容器建好之前就知道要不要掛路由
    // convention。
    var deploymentOptions = builder.Configuration.GetSection(DeploymentOptions.SectionName).Get<DeploymentOptions>()
        ?? new DeploymentOptions();
    if (suffixResult.Status == DeploymentModeFileLocatorStatus.Found)
    {
        deploymentOptions.Mode = suffixResult.Mode!.Value;
    }
    var deploymentMode = deploymentOptions.Mode;

    // 記憶體環形緩衝：僅 Edge 與 EdgeProxy 模式註冊，保留最近的警告與錯誤記錄供日後檢視
    if (deploymentMode is DeploymentMode.Edge or DeploymentMode.EdgeProxy)
    {
        var logRingBuffer = new LogRingBuffer();
        builder.Services.AddSingleton(logRingBuffer);
        builder.Logging.AddProvider(new RingBufferLoggerProvider(logRingBuffer));
    }

    // DeploymentMode.Full/Line/Db 是舊名，跟新名稱共用底層數值——.NET 設定綁定本身就能接受舊名
    // （Enum.TryParse 認名稱、不認底層值），這裡另外偵測「用的是舊名」純粹是為了記一行提醒用的
    // Warning（見 ValidateMessageServiceStartup），不影響任何實際行為
    var rawModeValue = builder.Configuration["Deployment:Mode"];
    // 後綴檔生效時模式來源是檔名，設定鏈上殘留的舊名不是實際來源，記 Warning 只會誤導排查
    var usedLegacyModeName = suffixResult.Status != DeploymentModeFileLocatorStatus.Found
        && rawModeValue is not null
        && new[] { "Full", "Line", "Db" }.Contains(rawModeValue.Trim(), StringComparer.OrdinalIgnoreCase);

    // 加密設定檔（Edge 專屬）：疊在 appsettings 之上，支援熱生效。
    // 僅在 Deployment:Mode=Edge 時加入設定來源鏈最後面（優先權最高），並註冊 EdgeSettingsStore 單例供管理設定。
    if (deploymentMode is DeploymentMode.Edge)
    {
        var encryptedSettingsPath = EncryptedSettingsFile.ResolvePath(builder.Environment.ContentRootPath);
        // 這裡不掃 builder.Services 找已註冊的 ISettingsProtector——測試是在 WithWebHostBuilder
        // 的 callback 裡註冊的，那比這裡晚跑，掃了永遠命中不到。測試改用 EdgeSettingsStore
        // 建構時的 SetProtector 覆寫（見 EncryptedSettingsSource）。
        //
        // 非 Windows 沒有 DPAPI：這條路徑上機密會以明文落地，所以不靜默降級——
        // 除非顯式設定 EdgeAdmin:AllowPlaintextSettings=true，否則直接擋啟動
        ISettingsProtector encryptedSettingsProtector;
        if (OperatingSystem.IsWindows())
        {
            encryptedSettingsProtector = new DpapiSettingsProtector();
        }
        else if (builder.Configuration.GetValue("EdgeAdmin:AllowPlaintextSettings", false))
        {
            encryptedSettingsProtector = new PlaintextSettingsProtector();
        }
        else
        {
            throw new InvalidOperationException(
                "Deployment:Mode=Edge 的加密設定檔需要 Windows DPAPI，這個作業系統不支援。" +
                "若確定要讓設定以明文落地（僅限測試環境），請設定 EdgeAdmin:AllowPlaintextSettings=true。");
        }

        var encryptedSource = new EncryptedSettingsConfigurationSource(encryptedSettingsPath, encryptedSettingsProtector);
        ((IConfigurationBuilder)builder.Configuration).Add(encryptedSource);

        builder.Services.AddSingleton(encryptedSettingsProtector);
        builder.Services.AddSingleton(sp => new EdgeSettingsStore(
            encryptedSettingsPath,
            sp.GetRequiredService<ISettingsProtector>(),
            encryptedSource.Provider,
            sp.GetRequiredService<ILogger<EdgeSettingsStore>>()));
    }

    // 同樣是「容器建好之前就要知道」的原始讀取——各能力是否開啟只取決於模式與這些 override 設定，
    // 不需要等 DI 容器建好；DeploymentCapabilities.Derive 是全站唯一的推導點（見該類別說明）
    var ingestOptionsRaw = builder.Configuration.GetSection(IngestOptions.SectionName).Get<IngestOptions>()
        ?? new IngestOptions();
    var lineOptionsRaw = builder.Configuration.GetSection(LineOptions.SectionName).Get<LineOptions>()
        ?? new LineOptions();
    var viewerOptionsRaw = builder.Configuration.GetSection(ViewerOptions.SectionName).Get<ViewerOptions>()
        ?? new ViewerOptions();
    var capabilities = DeploymentCapabilities.Derive(deploymentMode, lineOptionsRaw, viewerOptionsRaw, ingestOptionsRaw);

    // DI 註冊矩陣（含資料庫 provider 推導與 SQLite 救場探測）全部收斂在這個 extension method，
    // 見 MessageServiceCoreServiceCollectionExtensions 的說明
    var registration = builder.AddMessageServiceCore(capabilities, deploymentMode, ingestOptionsRaw);

    var app = builder.Build();

    app.ValidateMessageServiceStartup(deploymentOptions, deploymentMode, usedLegacyModeName, rawModeValue, registration);
    app.MigrateMessageServiceDatabase(capabilities, registration);
    app.UseMessageServicePipeline(capabilities, deploymentMode);

    // 沒有後綴檔時，appsettings.{環境名}.json 存在就是它疊在最上面
    var environmentSettingsFile = $"appsettings.{builder.Environment.EnvironmentName}.json";
    var settingsFile = suffixResult.FileName
        ?? (File.Exists(Path.Combine(builder.Environment.ContentRootPath, environmentSettingsFile))
            ? environmentSettingsFile
            : "appsettings.json");

    // IIS 上看不到主控台，採用的設定檔與角色要進 log 檔。掛在 ApplicationStarted：
    // 埠被占用之類在 Run 裡才發生的失敗，不可以先記成啟動完成
    app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogInformation(
        "啟動完成：設定檔 {SettingsFile}，角色 {Mode}",
        settingsFile, deploymentMode));

    app.Run();
}
catch (Exception ex)
{
    StartupFailureLog.Write(ex, NLog.LogManager.LogFactory);
    throw;
}

public partial class Program;
