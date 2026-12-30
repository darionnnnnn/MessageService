using MessageService.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MessageService.Tests.Services;

// 守門測試：兩個 provider 各自的 migrations 集合都要跟目前的 EF model 完全同步——
// 改了 MessageDbContext 的模型卻忘了幫兩邊都跑 dotnet ef migrations add，這裡就會紅燈，
// 不必等到真的部署到某個 provider 才發現漏了一邊。HasPendingModelChanges() 是純粹的
// model 比對，不需要真的連得上資料庫（SqlServer 這邊本機也沒有真的實例可連）。
public class MessageDbMigrationsConsistencyTests
{
    [Fact]
    public void Sqlite_Migrations_HaveNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<SqliteMessageDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using var dbContext = new SqliteMessageDbContext(options);

        Assert.False(dbContext.Database.HasPendingModelChanges());
    }

    [Fact]
    public void SqlServer_Migrations_HaveNoPendingModelChanges()
    {
        using var dbContext = CreateSqlServerContext();

        Assert.False(dbContext.Database.HasPendingModelChanges());
    }

    /// <summary>模型比對全綠不代表 migration 跑得動：EF 對某些操作（例如改變 IDENTITY）會在產生指令時
    /// 才拒絕，全新的 SQL Server 資料庫就建不起來。逐一產生升級與降版指令不需要連線，本機就抓得到。</summary>
    [Theory]
    [MemberData(nameof(SqlServerMigrationSteps))]
    public void SqlServer_EachMigration_GeneratesUpAndDownScripts(string previous, string current)
    {
        using var dbContext = CreateSqlServerContext();
        var migrator = dbContext.GetService<IMigrator>();

        Assert.NotEmpty(migrator.GenerateScript(previous, current));
        Assert.NotEmpty(migrator.GenerateScript(current, previous));
    }

    public static TheoryData<string, string> SqlServerMigrationSteps()
    {
        using var dbContext = CreateSqlServerContext();
        var steps = new TheoryData<string, string>();
        var previous = Migration.InitialDatabase;
        foreach (var migration in dbContext.Database.GetMigrations())
        {
            steps.Add(previous, migration);
            previous = migration;
        }
        return steps;
    }

    private static SqlServerMessageDbContext CreateSqlServerContext() =>
        new(new DbContextOptionsBuilder<SqlServerMessageDbContext>()
            .UseSqlServer("Server=(local);Database=consistency-check-only;Trusted_Connection=True;TrustServerCertificate=True;")
            .Options);
}
