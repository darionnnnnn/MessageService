using System.Security.Cryptography;
using MessageService.Data;
using MessageService.Data.Crypto;
using MessageService.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MessageService.Tests.Services;

/// <summary>收回與編輯用的欄位、索引與暫存表：由前一版升級不可動到既有資料。</summary>
public class MessageChangesMigrationTests : IDisposable
{
    private const string PreviousMigration = "20260904120000_AddViewerRules";
    private const string SqlServerPreviousMigration = "20260904120010_AddViewerRules";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"message-changes-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_dbPath}";

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    [Fact]
    public void Sqlite_UpgradeAndDowngrade_KeepExistingRowsIntact()
    {
        using (var dbContext = CreateSqliteContext())
        {
            dbContext.GetService<IMigrator>().Migrate(PreviousMigration);
        }
        Execute("""
            INSERT INTO GroupMessages (Id, WebhookEventId, LineMessageId, GroupId, UserId, MessageType, Text, StickerId, PackageId, EventTimestamp, ReceivedAt)
            VALUES (1, 'evt-1', 'line-1', 'G1', 'U1', 'text', '文字', NULL, NULL, 1000, '2026-08-17T00:00:00Z'),
                   (2, 'evt-2', 'line-2', 'G1', NULL, 'sticker', NULL, '11', '22', 1001, '2026-08-17T00:00:01Z'),
                   (3, 'evt-3', 'line-3', 'G2', 'U2', 'image', NULL, NULL, NULL, 1002, '2026-08-17T00:00:02Z');
            INSERT INTO MessageContents (Id, GroupMessageId, DownloadStatus, FailedAttempts) VALUES (7, 3, 'Completed', 0);
            INSERT INTO MessageContentBlobs (MessageContentId, Content) VALUES (7, x'0102');
            """);
        var columns = Query("SELECT group_concat(name) FROM pragma_table_info('GroupMessages')").Single();
        string[] snapshotQueries =
        [
            $"SELECT {columns} FROM GroupMessages ORDER BY Id",
            "SELECT Id, GroupMessageId, DownloadStatus FROM MessageContents",
            "SELECT MessageContentId, hex(Content) FROM MessageContentBlobs",
        ];
        var before = snapshotQueries.SelectMany(Query).ToList();
        Assert.Equal(5, before.Count);

        using (var dbContext = CreateSqliteContext())
        {
            dbContext.Database.Migrate();
        }
        Assert.Equal(before, snapshotQueries.SelectMany(Query));
        Assert.Equal("3", Query(
            "SELECT count(*) FROM GroupMessages WHERE UnsentAt IS NULL AND EditedAt IS NULL AND ChangeSeq IS NULL").Single());

        using (var dbContext = CreateSqliteContext())
        {
            dbContext.GetService<IMigrator>().Migrate(PreviousMigration);
        }
        Assert.Equal(before, snapshotQueries.SelectMany(Query));
    }

    [Fact]
    public void SqlServer_UpgradeScript_OnlyAddsNullableColumns()
    {
        using var dbContext = new SqlServerMessageDbContext(new DbContextOptionsBuilder<SqlServerMessageDbContext>()
            .UseSqlServer("Server=(local);Database=script-only;Trusted_Connection=True").Options);
        var script = dbContext.GetService<IMigrator>().GenerateScript(SqlServerPreviousMigration);

        Assert.Contains("ALTER TABLE [GroupMessages] ADD [UnsentAt] datetimeoffset NULL;", script);
        Assert.Contains("ALTER TABLE [GroupMessages] ADD [EditedAt] datetimeoffset NULL;", script);
        Assert.Contains("ALTER TABLE [GroupMessages] ADD [ChangeSeq] bigint NULL;", script);
        Assert.Contains("ON [GroupMessages] ([GroupId], [ChangeSeq])", script);
        // 改既有欄位會重寫整張表，大資料庫升級時會鎖住很久
        Assert.DoesNotContain("ALTER COLUMN", script);
    }

    [Fact]
    public void PendingChange_TextIsEncrypted_WhenEncryptionIsEnabled()
    {
        var cipher = new FieldCipher(
            OptionsFactory.Create(new EncryptionOptions { Enabled = true, Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }),
            NullLogger<FieldCipher>.Instance);
        using (var dbContext = CreateSqliteContext(cipher))
        {
            dbContext.Database.Migrate();
            dbContext.PendingMessageChanges.Add(NewPending("line-1", MessageChangeKind.Edit, DateTimeOffset.UtcNow, "機密內容"));
            dbContext.SaveChanges();
        }

        Assert.DoesNotContain("機密內容", Query("SELECT Text FROM PendingMessageChanges").Single());
        using var reader = CreateSqliteContext(cipher);
        Assert.Equal("機密內容", reader.PendingMessageChanges.Single().Text);
    }

    [Fact]
    public void NewTimeColumns_SupportRangeQueries()
    {
        var now = new DateTimeOffset(2026, 12, 31, 8, 0, 0, TimeSpan.FromHours(8));
        using var dbContext = CreateSqliteContext();
        dbContext.Database.Migrate();
        dbContext.PendingMessageChanges.AddRange(
            NewPending("old", MessageChangeKind.Unsend, now.AddDays(-31), null),
            NewPending("new", MessageChangeKind.Unsend, now, null));
        dbContext.GroupMessages.Add(new GroupMessage
        {
            WebhookEventId = "evt", LineMessageId = "line", GroupId = "G1", MessageType = "text",
            EventTimestamp = now, ReceivedAt = now, UnsentAt = now, EditedAt = now,
        });
        dbContext.SaveChanges();

        var cutoff = now.AddDays(-30).ToUniversalTime();
        Assert.Equal("old", dbContext.PendingMessageChanges.Single(p => p.ReceivedAt < cutoff).LineMessageId);
        Assert.Equal("old", dbContext.PendingMessageChanges.Single(p => p.EventTimestamp < cutoff).LineMessageId);
        Assert.Equal(1, dbContext.GroupMessages.Count(m => m.UnsentAt > cutoff && m.EditedAt > cutoff));
        Assert.Equal(0, dbContext.GroupMessages.Count(m => m.UnsentAt < cutoff || m.EditedAt < cutoff));
    }

    private static PendingMessageChange NewPending(string lineMessageId, MessageChangeKind kind, DateTimeOffset at, string? text) =>
        new() { GroupId = "G1", LineMessageId = lineMessageId, Kind = kind, EventTimestamp = at, ReceivedAt = at, Text = text };

    private SqliteMessageDbContext CreateSqliteContext(FieldCipher? cipher = null) =>
        new(new DbContextOptionsBuilder<SqliteMessageDbContext>().UseSqlite(ConnectionString).Options, cipher);

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>每列各欄以 | 串成一個字串，方便整列比對。</summary>
    private List<string> Query(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "<null>" : reader.GetValue(i))));
        }
        return rows;
    }
}
