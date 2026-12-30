namespace MessageService.Web.Tests.SqlServer;

/// <summary>需要真 SQL Server 的案例：環境變數提供連線字串才執行，否則標示略過（不是默默通過）。
/// 由 .github/workflows/sqlserver.yml 在 GitHub 的 Windows 主機上用 LocalDB 執行。</summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public const string ConnectionStringVariable = "MESSAGESERVICE_TEST_SQLSERVER";

    public static string? ServerConnectionString =>
        Environment.GetEnvironmentVariable(ConnectionStringVariable) is { Length: > 0 } value ? value : null;

    public SqlServerFactAttribute()
    {
        if (ServerConnectionString is null)
        {
            Skip = $"沒有設定 {ConnectionStringVariable}，略過需要真 SQL Server 的案例。";
        }
    }
}
