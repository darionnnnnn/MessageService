using MessageService.Data;
using MessageService.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MessageService.Tests.Services;

public class ViewerRulesMigrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"viewer-rules-migration-test-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_dbPath}";

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            File.Delete(_dbPath);
        }
    }

    private void SeedPreMigrationData(DbContextOptions<SqliteMessageDbContext> options)
    {
        using var dbContext = new SqliteMessageDbContext(options);
        var migrator = dbContext.Database.GetService<IMigrator>();
        // 1. 先套用到新 migration 的前一版（AddHostHeartbeatProxyStatus）
        migrator.Migrate("20260904003459_AddHostHeartbeatProxyStatus");

        // 2. 塞入升級前資料：
        // - 全部群組的高亮關鍵字 (Id=1, Keyword="VIP", ApplyToAllGroups=1)
        // - 指定兩個群組的高亮關鍵字 (Id=2, Keyword="緊急", ApplyToAllGroups=0, Groups=["G1", "G2"])
        // - 全部群組的高亮人員 (Id=1, UserId="U_ALL", GroupId=NULL)
        // - 單一群組的高亮人員 (Id=2, UserId="U_SCOPED", GroupId="G1")
        dbContext.Database.ExecuteSqlRaw(@"
            INSERT INTO HighlightKeywords (Id, Keyword, ApplyToAllGroups) VALUES (1, 'VIP', 1);
            INSERT INTO HighlightKeywords (Id, Keyword, ApplyToAllGroups) VALUES (2, '緊急', 0);
            INSERT INTO HighlightKeywordGroups (HighlightKeywordId, GroupId) VALUES (2, 'G1');
            INSERT INTO HighlightKeywordGroups (HighlightKeywordId, GroupId) VALUES (2, 'G2');
            INSERT INTO HighlightUsers (Id, UserId, GroupId) VALUES (1, 'U_ALL', NULL);
            INSERT INTO HighlightUsers (Id, UserId, GroupId) VALUES (2, 'U_SCOPED', 'G1');
        ");
    }

    [Fact]
    public void Up_ViewerRulesMigrated_WithCorrectKindsValuesAndApplyToAllGroups()
    {
        var options = new DbContextOptionsBuilder<SqliteMessageDbContext>()
            .UseSqlite(ConnectionString)
            .Options;

        SeedPreMigrationData(options);

        using (var dbContext = new SqliteMessageDbContext(options))
        {
            dbContext.Database.Migrate();

            var rules = dbContext.ViewerRules.OrderBy(r => r.Id).ToList();
            Assert.Equal(4, rules.Count);

            // 關鍵字：全部群組
            var kwAll = rules.Single(r => r.Kind == ViewerRuleKind.HighlightKeyword && r.Keyword == "VIP");
            Assert.True(kwAll.ApplyToAllGroups);
            Assert.Null(kwAll.UserId);

            // 關鍵字：指定兩個群組
            var kwScoped = rules.Single(r => r.Kind == ViewerRuleKind.HighlightKeyword && r.Keyword == "緊急");
            Assert.False(kwScoped.ApplyToAllGroups);
            Assert.Null(kwScoped.UserId);

            // 人員：全部群組 (舊表 GroupId 為 NULL)
            var userAll = rules.Single(r => r.Kind == ViewerRuleKind.HighlightUser && r.UserId == "U_ALL");
            Assert.True(userAll.ApplyToAllGroups);
            Assert.Null(userAll.Keyword);

            // 人員：單一群組 (舊表 GroupId 非 NULL)
            var userScoped = rules.Single(r => r.Kind == ViewerRuleKind.HighlightUser && r.UserId == "U_SCOPED");
            Assert.False(userScoped.ApplyToAllGroups);
            Assert.Null(userScoped.Keyword);
        }
    }

    [Fact]
    public void Up_ViewerRuleGroupsMigrated_WithCorrectRowsAndRuleMapping()
    {
        var options = new DbContextOptionsBuilder<SqliteMessageDbContext>()
            .UseSqlite(ConnectionString)
            .Options;

        SeedPreMigrationData(options);

        using (var dbContext = new SqliteMessageDbContext(options))
        {
            dbContext.Database.Migrate();

            var groups = dbContext.ViewerRuleGroups.Include(g => g.ViewerRule).ToList();
            // 兩個群組的關鍵字有 2 列、單一群組的人員有 1 列，共 3 列
            Assert.Equal(3, groups.Count);

            // 兩個群組的關鍵字 (Keyword="緊急") 包含 G1 與 G2，且對應到正確的規則
            var kwRule = dbContext.ViewerRules.Single(r => r.Kind == ViewerRuleKind.HighlightKeyword && r.Keyword == "緊急");
            var kwGroups = groups.Where(g => g.ViewerRuleId == kwRule.Id).OrderBy(g => g.GroupId).ToList();
            Assert.Equal(2, kwGroups.Count);
            Assert.Equal("G1", kwGroups[0].GroupId);
            Assert.Equal("G2", kwGroups[1].GroupId);
            Assert.Equal("緊急", kwGroups[0].ViewerRule!.Keyword);
            Assert.Equal("緊急", kwGroups[1].ViewerRule!.Keyword);

            // 單一群組的人員 (UserId="U_SCOPED") 包含 G1，且對應到正確的規則
            var userRule = dbContext.ViewerRules.Single(r => r.Kind == ViewerRuleKind.HighlightUser && r.UserId == "U_SCOPED");
            var userGroup = Assert.Single(groups, g => g.ViewerRuleId == userRule.Id);
            Assert.Equal("G1", userGroup.GroupId);
            Assert.Equal("U_SCOPED", userGroup.ViewerRule!.UserId);
        }
    }

    [Fact]
    public void Up_KeywordAndUserRuleIds_DoNotConflict()
    {
        var options = new DbContextOptionsBuilder<SqliteMessageDbContext>()
            .UseSqlite(ConnectionString)
            .Options;

        SeedPreMigrationData(options);

        using (var dbContext = new SqliteMessageDbContext(options))
        {
            dbContext.Database.Migrate();

            var ids = dbContext.ViewerRules.Select(r => r.Id).ToList();
            Assert.Equal(4, ids.Count);
            Assert.Equal(ids.Distinct().Count(), ids.Count);
        }
    }

    [Fact]
    public void Down_RestoresOldTables_WithOriginalData()
    {
        var options = new DbContextOptionsBuilder<SqliteMessageDbContext>()
            .UseSqlite(ConnectionString)
            .Options;

        SeedPreMigrationData(options);

        using (var dbContext = new SqliteMessageDbContext(options))
        {
            // 先升級
            dbContext.Database.Migrate();

            // 再降級回前一版
            var migrator = dbContext.Database.GetService<IMigrator>();
            migrator.Migrate("20260904003459_AddHostHeartbeatProxyStatus");

            // 驗證三張舊表資料回復原樣
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();

            // 1. HighlightKeywords: 2 rows
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, Keyword, ApplyToAllGroups FROM HighlightKeywords ORDER BY Id;";
                using var reader = cmd.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal("VIP", reader.GetString(1));
                Assert.Equal(1, reader.GetInt32(2));

                Assert.True(reader.Read());
                Assert.Equal(2, reader.GetInt32(0));
                Assert.Equal("緊急", reader.GetString(1));
                Assert.Equal(0, reader.GetInt32(2));

                Assert.False(reader.Read());
            }

            // 2. HighlightKeywordGroups: 2 rows
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT HighlightKeywordId, GroupId FROM HighlightKeywordGroups ORDER BY GroupId;";
                using var reader = cmd.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(2, reader.GetInt32(0));
                Assert.Equal("G1", reader.GetString(1));

                Assert.True(reader.Read());
                Assert.Equal(2, reader.GetInt32(0));
                Assert.Equal("G2", reader.GetString(1));

                Assert.False(reader.Read());
            }

            // 3. HighlightUsers: 2 rows
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, UserId, GroupId FROM HighlightUsers ORDER BY Id;";
                using var reader = cmd.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal("U_ALL", reader.GetString(1));
                Assert.True(reader.IsDBNull(2));

                Assert.True(reader.Read());
                Assert.Equal(2, reader.GetInt32(0));
                Assert.Equal("U_SCOPED", reader.GetString(1));
                Assert.Equal("G1", reader.GetString(2));

                Assert.False(reader.Read());
            }
        }
    }
}
