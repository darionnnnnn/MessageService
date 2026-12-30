using NLog;
using NLog.Config;

namespace MessageService.Web.Startup;

/// <summary>把啟動階段的例外寫進 logs/。IIS 上啟動失敗時看不到主控台，只能靠這份檔案查原因。</summary>
public static class StartupFailureLog
{
    public static void Write(Exception exception, LogFactory logFactory)
    {
        // dotnet ef 取得 DbContext 後刻意中止主機，不是啟動失敗
        if (exception is HostAbortedException)
        {
            return;
        }

        try
        {
            // 失敗點可能早於 builder.Host.UseNLog()（例如 appsettings.json 格式錯誤）
            logFactory.Configuration ??= new XmlLoggingConfiguration(
                Path.Combine(AppContext.BaseDirectory, "nlog.config"), logFactory);
            logFactory.GetLogger("Startup").Fatal(exception, "啟動失敗。原因：{Reason}", exception.Message);
            // 只 flush 不 Shutdown：測試會在同一個行程跑多個站台，共用同一套 NLog
            logFactory.Flush();
        }
        catch
        {
            // 寫 log 失敗不可蓋掉原本的例外，呼叫端接著原樣拋出
        }
    }
}
