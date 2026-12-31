using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MessageService.Tests.TestSupport;

/// <summary>讓符合條件的 SQL 指令在送出前失敗（或插隊做事），模擬資料庫在特定步驟出錯。
/// 用在 ExecuteUpdate／ExecuteDelete／查詢這些不經 SaveChanges 的路徑。</summary>
public class CommandFailureInterceptor : DbCommandInterceptor
{
    public Func<DbCommand, bool>? FailWhen { get; set; }

    public Action<DbCommand>? BeforeExecute { get; set; }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Intercept(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Intercept(command);
        return ValueTask.FromResult(result);
    }

    private void Intercept(DbCommand command)
    {
        BeforeExecute?.Invoke(command);
        if (FailWhen?.Invoke(command) == true)
        {
            throw new InvalidOperationException("simulated command failure");
        }
    }
}
