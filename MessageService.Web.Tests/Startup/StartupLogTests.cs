using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MessageService.Web.Tests.Startup;

/// <summary>實際啟動一個行程，驗證啟動結果有寫進 log 檔。整份建置產物複製到暫存資料夾再跑，
/// log（位置是執行檔旁的 logs/）才不會跟其他測試混在一起。</summary>
public sealed class StartupLogTests : IDisposable
{
    private const string ValidSettings = """
        {
          "Deployment": { "Mode": "AllInOne" },
          "Database": { "Provider": "Sqlite" },
          "ConnectionStrings": { "Sqlite": "Data Source=Db/messages.db", "Outbox": "Data Source=Db/outbox.db" },
          "Line": { "ChannelSecret": "startup-test-secret", "OutboundHere": false }
        }
        """;

    private readonly string _siteDir = Path.Combine(Path.GetTempPath(), $"messageservice-startup-{Guid.NewGuid():N}");

    public StartupLogTests()
    {
        var source = AppContext.BaseDirectory;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var top = relative.Split(Path.DirectorySeparatorChar)[0];
            if (top is "logs" or "Db" || Path.GetFileName(relative).StartsWith("appsettings", StringComparison.Ordinal))
            {
                continue;
            }

            var target = Path.Combine(_siteDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    public void Dispose() => Directory.Delete(_siteDir, recursive: true);

    [Fact]
    public async Task MissingChannelSecret_WritesReasonToLogFileAndFails()
    {
        WriteSettings("appsettings.json", ValidSettings.Replace("startup-test-secret", ""));

        var exitCode = await RunUntilExitAsync();

        Assert.NotEqual(0, exitCode);
        Assert.Contains("需要設定 Line:ChannelSecret", ReadLog());
    }

    [Fact]
    public async Task MisspelledSuffixSettingsFile_WritesIgnoredFileNameToLogFile()
    {
        // 金鑰填在模式名拼錯的檔案裡：log 只寫「缺金鑰」的話，看不出是檔案被忽略
        WriteSettings("appsettings.json", ValidSettings.Replace("startup-test-secret", ""));
        WriteSettings("appsettings.Production.AllInOn.json", ValidSettings);

        var exitCode = await RunUntilExitAsync();

        Assert.NotEqual(0, exitCode);
        var log = ReadLog();
        Assert.Contains("忽略 appsettings.Production.AllInOn.json", log);
        Assert.Contains("需要設定 Line:ChannelSecret", log);
    }

    [Fact]
    public async Task MalformedSettingsFile_WritesFileNameAndReasonToLogFile()
    {
        WriteSettings("appsettings.json", ValidSettings);
        WriteSettings("appsettings.Production.AllInOne.json", "{ \"Line\": {,} }");

        var exitCode = await RunUntilExitAsync();

        Assert.NotEqual(0, exitCode);
        var log = ReadLog();
        Assert.Contains("appsettings.Production.AllInOne.json", log);
        Assert.Contains("JsonReaderException", log);
    }

    [Fact]
    public async Task TwoSuffixSettingsFiles_WritesFileNamesAndReasonToLogFile()
    {
        WriteSettings("appsettings.json", ValidSettings);
        WriteSettings("appsettings.Production.AllInOne.json", "{}");
        WriteSettings("appsettings.Production.Edge.json", "{}");

        var exitCode = await RunUntilExitAsync();

        Assert.NotEqual(0, exitCode);
        var log = ReadLog();
        Assert.Contains("appsettings.Production.AllInOne.json", log);
        Assert.Contains("appsettings.Production.Edge.json", log);
        Assert.Contains("同一環境只能存在一份後綴設定檔", log);
    }

    [Theory]
    [InlineData(null, "appsettings.json")]
    [InlineData("appsettings.Production.json", "appsettings.Production.json")]
    [InlineData("appsettings.Production.AllInOne.json", "appsettings.Production.AllInOne.json")]
    public async Task SuccessfulStart_LogsSettingsFileAndRole(string? extraFile, string expectedFile)
    {
        WriteSettings("appsettings.json", ValidSettings);
        if (extraFile is not null)
        {
            WriteSettings(extraFile, "{}");
        }

        using var site = StartSite();
        try
        {
            var expected = $"啟動完成：設定檔 {expectedFile}，角色 AllInOne";
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline && !site.HasExited && !ReadLog().Contains(expected))
            {
                await Task.Delay(100);
            }

            var log = ReadLog();
            Assert.Contains(expected, log);
            Assert.DoesNotContain("啟動失敗", log);
        }
        finally
        {
            site.Kill(entireProcessTree: true);
            await site.WaitForExitAsync();
        }
    }

    private void WriteSettings(string fileName, string content)
        => File.WriteAllText(Path.Combine(_siteDir, fileName), content);

    private async Task<int> RunUntilExitAsync()
    {
        using var site = StartSite();
        try
        {
            await site.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return site.ExitCode;
        }
        finally
        {
            // 該失敗卻啟動成功時不可以把站台留在背景
            site.Kill(entireProcessTree: true);
        }
    }

    private Process StartSite()
    {
        // 從目前的 runtime 目錄（<root>/shared/Microsoft.NETCore.App/<版本>）回推 dotnet 執行檔
        var dotnet = Path.GetFullPath(Path.Combine(
            RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var startInfo = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = _siteDir,
            ArgumentList = { "MessageService.Web.dll", "--urls", "http://127.0.0.1:0" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";

        var process = Process.Start(startInfo)!;
        // 輸出要持續讀掉，管線塞滿會讓子行程卡住
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private string ReadLog()
    {
        var logDir = Path.Combine(_siteDir, "logs");
        if (!Directory.Exists(logDir))
        {
            return "";
        }

        return string.Concat(Directory.EnumerateFiles(logDir, "messageservice-*.log").Select(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));
    }
}
