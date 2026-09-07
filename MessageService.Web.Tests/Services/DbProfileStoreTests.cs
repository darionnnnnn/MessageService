using MessageService.Data;
using MessageService.Data.Crypto;
using MessageService.Models;
using MessageService.Options;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MessageService.Web.Tests.Services;

public class DbProfileStoreTests : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private readonly SqliteMessageDbContext _dbContext;

    public DbProfileStoreTests()
    {
        _connection = SqliteTestDatabase.CreateOpenConnection();
        var options = new DbContextOptionsBuilder<SqliteMessageDbContext>()
            .UseSqlite(_connection)
            .Options;

        var cipher = CreateCipher(false);
        _dbContext = new SqliteMessageDbContext(options, cipher);
        _dbContext.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _connection.Dispose();
    }

    private FieldCipher CreateCipher(bool enabled)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new EncryptionOptions
        {
            Enabled = enabled,
            Key = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="
        });
        return new FieldCipher(options, NullLogger<FieldCipher>.Instance);
    }

    [Fact]
    public async Task UpsertGroupAsync_WithPictureBytes_WritesContentAndMetadata()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var pictureBytes = new byte[] { 1, 2, 3 };
        var summary = new GroupSummary("g1", "Group 1", "https://example.com/pic", pictureBytes, "image/jpeg");

        await store.UpsertGroupAsync("g1", summary, CancellationToken.None);

        var group = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(group);
        Assert.Equal(pictureBytes, group.Picture?.Content);
        Assert.Equal("image/jpeg", group.PictureContentType);
        Assert.Equal("https://example.com/pic", group.PictureFetchedUrl);
        Assert.NotNull(group.PictureUpdatedAt);
    }

    [Fact]
    public async Task UpsertGroupAsync_WithoutPictureBytes_DoesNotClearExistingPicture()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var pictureBytes = new byte[] { 1, 2, 3 };
        var summary1 = new GroupSummary("g1", "Group 1", "https://example.com/pic", pictureBytes, "image/jpeg");
        await store.UpsertGroupAsync("g1", summary1, CancellationToken.None);

        var summary2 = new GroupSummary("g1", "Group 1", "https://example.com/pic2", null, null);
        await store.UpsertGroupAsync("g1", summary2, CancellationToken.None);

        var group = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(group);
        Assert.Equal(pictureBytes, group.Picture?.Content);
        Assert.Equal("image/jpeg", group.PictureContentType);
        Assert.Equal("https://example.com/pic", group.PictureFetchedUrl);
    }

    [Fact]
    public async Task UpsertGroupAsync_ExistingGroupWithPicture_WithoutPictureBytes_PreservesPictureAndMetadataAndDoesNotTrackBlob()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var originalTime = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Original Group",
            PictureUrl = "https://example.com/pic1",
            UpdatedAt = originalTime,
            PictureContentType = "image/jpeg",
            PictureFetchedUrl = "https://example.com/pic1",
            PictureUpdatedAt = originalTime,
            Picture = new GroupPicture { GroupId = "g1", Content = [1, 2, 3, 4] }
        };
        _dbContext.Groups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var summary = new GroupSummary("g1", "Updated Group", "https://example.com/pic2", null, null);
        await store.UpsertGroupAsync("g1", summary, CancellationToken.None);

        // 驗證 ChangeTracker 完全沒有載入或追蹤 GroupPicture
        Assert.Empty(_dbContext.ChangeTracker.Entries<GroupPicture>());

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(reloaded);
        Assert.Equal("Updated Group", reloaded.GroupName);
        Assert.Equal("https://example.com/pic2", reloaded.PictureUrl);
        Assert.Equal("image/jpeg", reloaded.PictureContentType);
        Assert.Equal("https://example.com/pic1", reloaded.PictureFetchedUrl);
        Assert.Equal(originalTime, reloaded.PictureUpdatedAt);
        Assert.NotNull(reloaded.Picture);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, reloaded.Picture.Content);
        Assert.Equal(1, await _dbContext.GroupPictures.CountAsync(p => p.GroupId == "g1"));
    }

    [Fact]
    public async Task UpsertGroupAsync_ExistingGroupWithPicture_WithNewPictureBytes_UpdatesPictureWithoutDuplicates()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/pic1",
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            PictureContentType = "image/jpeg",
            PictureFetchedUrl = "https://example.com/pic1",
            PictureUpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Picture = new GroupPicture { GroupId = "g1", Content = [1, 2, 3] }
        };
        _dbContext.Groups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var newBytes = new byte[] { 9, 8, 7, 6 };
        var summary = new GroupSummary("g1", "Group 1 New", "https://example.com/pic2", newBytes, "image/png");
        await store.UpsertGroupAsync("g1", summary, CancellationToken.None);

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(reloaded);
        Assert.Equal("Group 1 New", reloaded.GroupName);
        Assert.Equal("https://example.com/pic2", reloaded.PictureUrl);
        Assert.Equal("image/png", reloaded.PictureContentType);
        Assert.Equal("https://example.com/pic2", reloaded.PictureFetchedUrl);
        Assert.NotNull(reloaded.Picture);
        Assert.Equal(newBytes, reloaded.Picture.Content);
        Assert.Equal(1, await _dbContext.GroupPictures.CountAsync(p => p.GroupId == "g1"));
    }

    [Fact]
    public async Task UpsertGroupAsync_ExistingGroupWithoutPicture_WithPictureBytes_InsertsPicture()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/pic1",
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1)
        };
        _dbContext.Groups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var pictureBytes = new byte[] { 5, 6, 7 };
        var summary = new GroupSummary("g1", "Group 1", "https://example.com/pic1", pictureBytes, "image/webp");
        await store.UpsertGroupAsync("g1", summary, CancellationToken.None);

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(reloaded);
        Assert.Equal("image/webp", reloaded.PictureContentType);
        Assert.Equal("https://example.com/pic1", reloaded.PictureFetchedUrl);
        Assert.NotNull(reloaded.Picture);
        Assert.Equal(pictureBytes, reloaded.Picture.Content);
        Assert.Equal(1, await _dbContext.GroupPictures.CountAsync(p => p.GroupId == "g1"));
    }

    [Fact]
    public async Task UpsertGroupAsync_ConcurrentInsert_RetriesAndUpdatesAsExpected()
    {
        var interceptor = new SaveFailureInterceptor();
        var options = new DbContextOptionsBuilder<SqliteMessageDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(interceptor)
            .Options;
        var cipher = CreateCipher(false);
        using var dbContext = new SqliteMessageDbContext(options, cipher);
        var store = new DbProfileStore(dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        interceptor.BeforeSaveOnce = async () =>
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "INSERT INTO Groups (GroupId, GroupName, UpdatedAt) VALUES ('g-concurrent', 'Concurrent Group', '2026-08-16T00:00:00Z');";
            await cmd.ExecuteNonQueryAsync();
        };

        var pictureBytes = new byte[] { 101, 102, 103 };
        var summary = new GroupSummary("g-concurrent", "Retried Group", "https://example.com/pic-retried", pictureBytes, "image/png");

        await store.UpsertGroupAsync("g-concurrent", summary, CancellationToken.None);

        var group = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g-concurrent");
        Assert.NotNull(group);
        Assert.Equal("Retried Group", group.GroupName);
        Assert.Equal("https://example.com/pic-retried", group.PictureUrl);
        Assert.Equal("image/png", group.PictureContentType);
        Assert.NotNull(group.Picture);
        Assert.Equal(pictureBytes, group.Picture.Content);
    }

    [Fact]
    public async Task UpsertMemberAsync_WithPictureBytes_WritesContentAndMetadata()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var pictureBytes = new byte[] { 1, 2, 3 };
        var profile = new MemberProfile("u1", "User 1", "https://example.com/pic", pictureBytes, "image/jpeg");

        await store.UpsertMemberAsync("g1", "u1", profile, CancellationToken.None);

        var member = await _dbContext.GroupMembers.Include(m => m.Picture).FirstOrDefaultAsync(m => m.GroupId == "g1" && m.UserId == "u1");
        Assert.NotNull(member);
        Assert.Equal(pictureBytes, member.Picture?.Content);
        Assert.Equal("image/jpeg", member.PictureContentType);
        Assert.Equal("https://example.com/pic", member.PictureFetchedUrl);
        Assert.NotNull(member.PictureUpdatedAt);
    }

    [Fact]
    public async Task UpsertMemberAsync_WithoutPictureBytes_DoesNotClearExistingPicture()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var pictureBytes = new byte[] { 1, 2, 3 };
        var profile1 = new MemberProfile("u1", "User 1", "https://example.com/pic", pictureBytes, "image/jpeg");
        await store.UpsertMemberAsync("g1", "u1", profile1, CancellationToken.None);

        var profile2 = new MemberProfile("u1", "User 1", "https://example.com/pic2", null, null);
        await store.UpsertMemberAsync("g1", "u1", profile2, CancellationToken.None);

        var member = await _dbContext.GroupMembers.Include(m => m.Picture).FirstOrDefaultAsync(m => m.GroupId == "g1" && m.UserId == "u1");
        Assert.NotNull(member);
        Assert.Equal(pictureBytes, member.Picture?.Content);
        Assert.Equal("image/jpeg", member.PictureContentType);
        Assert.Equal("https://example.com/pic", member.PictureFetchedUrl);
    }

    [Fact]
    public async Task UpsertMemberAsync_ExistingMemberWithPicture_WithoutPictureBytes_PreservesPictureAndMetadataAndDoesNotTrackBlob()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var originalTime = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "Original Name",
            PictureUrl = "https://example.com/pic1",
            UpdatedAt = originalTime,
            PictureContentType = "image/jpeg",
            PictureFetchedUrl = "https://example.com/pic1",
            PictureUpdatedAt = originalTime,
            Picture = new GroupMemberPicture { GroupId = "g1", UserId = "u1", Content = [10, 20, 30] }
        };
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var profile = new MemberProfile("u1", "Updated Name", "https://example.com/pic2", null, null);
        await store.UpsertMemberAsync("g1", "u1", profile, CancellationToken.None);

        // 驗證 ChangeTracker 完全沒有載入或追蹤 GroupMemberPicture
        Assert.Empty(_dbContext.ChangeTracker.Entries<GroupMemberPicture>());

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.GroupMembers.Include(m => m.Picture).FirstOrDefaultAsync(m => m.GroupId == "g1" && m.UserId == "u1");
        Assert.NotNull(reloaded);
        Assert.Equal("Updated Name", reloaded.DisplayName);
        Assert.Equal("https://example.com/pic2", reloaded.PictureUrl);
        Assert.Equal("image/jpeg", reloaded.PictureContentType);
        Assert.Equal("https://example.com/pic1", reloaded.PictureFetchedUrl);
        Assert.Equal(originalTime, reloaded.PictureUpdatedAt);
        Assert.NotNull(reloaded.Picture);
        Assert.Equal(new byte[] { 10, 20, 30 }, reloaded.Picture.Content);
        Assert.Equal(1, await _dbContext.GroupMemberPictures.CountAsync(p => p.GroupId == "g1" && p.UserId == "u1"));
    }

    [Fact]
    public async Task UpsertMemberAsync_ExistingMemberWithPicture_WithNewPictureBytes_UpdatesPictureWithoutDuplicates()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/pic1",
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            PictureContentType = "image/jpeg",
            PictureFetchedUrl = "https://example.com/pic1",
            PictureUpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Picture = new GroupMemberPicture { GroupId = "g1", UserId = "u1", Content = [1, 2, 3] }
        };
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var newBytes = new byte[] { 40, 50, 60 };
        var profile = new MemberProfile("u1", "User 1", "https://example.com/pic2", newBytes, "image/png");
        await store.UpsertMemberAsync("g1", "u1", profile, CancellationToken.None);

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.GroupMembers.Include(m => m.Picture).FirstOrDefaultAsync(m => m.GroupId == "g1" && m.UserId == "u1");
        Assert.NotNull(reloaded);
        Assert.Equal("image/png", reloaded.PictureContentType);
        Assert.Equal("https://example.com/pic2", reloaded.PictureFetchedUrl);
        Assert.NotNull(reloaded.Picture);
        Assert.Equal(newBytes, reloaded.Picture.Content);
        Assert.Equal(1, await _dbContext.GroupMemberPictures.CountAsync(p => p.GroupId == "g1" && p.UserId == "u1"));
    }

    [Fact]
    public async Task UpsertMemberAsync_ExistingMemberWithoutPicture_WithPictureBytes_InsertsPicture()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/pic1",
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1)
        };
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var pictureBytes = new byte[] { 70, 80, 90 };
        var profile = new MemberProfile("u1", "User 1", "https://example.com/pic1", pictureBytes, "image/webp");
        await store.UpsertMemberAsync("g1", "u1", profile, CancellationToken.None);

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.GroupMembers.Include(m => m.Picture).FirstOrDefaultAsync(m => m.GroupId == "g1" && m.UserId == "u1");
        Assert.NotNull(reloaded);
        Assert.Equal("image/webp", reloaded.PictureContentType);
        Assert.Equal("https://example.com/pic1", reloaded.PictureFetchedUrl);
        Assert.NotNull(reloaded.Picture);
        Assert.Equal(pictureBytes, reloaded.Picture.Content);
        Assert.Equal(1, await _dbContext.GroupMemberPictures.CountAsync(p => p.GroupId == "g1" && p.UserId == "u1"));
    }

    [Fact]
    public async Task UpsertMemberAsync_ConcurrentInsert_RetriesAndUpdatesAsExpected()
    {
        var interceptor = new SaveFailureInterceptor();
        var options = new DbContextOptionsBuilder<SqliteMessageDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(interceptor)
            .Options;
        var cipher = CreateCipher(false);
        using var dbContext = new SqliteMessageDbContext(options, cipher);
        var store = new DbProfileStore(dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        interceptor.BeforeSaveOnce = async () =>
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "INSERT INTO GroupMembers (GroupId, UserId, DisplayName, UpdatedAt) VALUES ('g-concurrent', 'u-concurrent', 'Concurrent User', '2026-08-16T00:00:00Z');";
            await cmd.ExecuteNonQueryAsync();
        };

        var pictureBytes = new byte[] { 111, 112, 113 };
        var profile = new MemberProfile("u-concurrent", "Retried User", "https://example.com/pic-member-retried", pictureBytes, "image/png");

        await store.UpsertMemberAsync("g-concurrent", "u-concurrent", profile, CancellationToken.None);

        var member = await _dbContext.GroupMembers.Include(m => m.Picture).FirstOrDefaultAsync(m => m.GroupId == "g-concurrent" && m.UserId == "u-concurrent");
        Assert.NotNull(member);
        Assert.Equal("Retried User", member.DisplayName);
        Assert.Equal("https://example.com/pic-member-retried", member.PictureUrl);
        Assert.Equal("image/png", member.PictureContentType);
        Assert.NotNull(member.Picture);
        Assert.Equal(pictureBytes, member.Picture.Content);
    }

    [Fact]
    public async Task UpsertGroupAsync_EncryptionEnabled_WritesEncryptedContent()
    {
        var cipher = CreateCipher(true);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var pictureBytes = new byte[] { 1, 2, 3 };
        var summary = new GroupSummary("g1", "Group 1", "https://example.com/pic", pictureBytes, "image/jpeg");

        await store.UpsertGroupAsync("g1", summary, CancellationToken.None);

        var group = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(group);
        Assert.NotNull(group.Picture?.Content);
        Assert.True(ChunkedBlobCipher.IsEncryptedHeader(group.Picture.Content));
    }

    [Fact]
    public async Task GetStalenessAsync_DoesNotLoadPicturesIntoChangeTracker()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/pic1",
            PictureFetchedUrl = "https://example.com/pic1",
            PictureContentType = "image/jpeg",
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupPicture { GroupId = "g1", Content = [1, 2, 3] }
        };
        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/pic2",
            PictureFetchedUrl = "https://example.com/pic2",
            PictureContentType = "image/jpeg",
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupMemberPicture { GroupId = "g1", UserId = "u1", Content = [4, 5, 6] }
        };
        _dbContext.Groups.Add(group);
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();

        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupStale);
        Assert.False(staleness.MemberStale);
        Assert.Equal("https://example.com/pic1", staleness.GroupPictureFetchedUrl);
        Assert.Equal("https://example.com/pic2", staleness.MemberPictureFetchedUrl);
        Assert.True(staleness.HasGroupPicture);
        Assert.True(staleness.HasMemberPicture);

        Assert.Empty(_dbContext.ChangeTracker.Entries<GroupPicture>());
        Assert.Empty(_dbContext.ChangeTracker.Entries<GroupMemberPicture>());
        Assert.Empty(_dbContext.ChangeTracker.Entries<Group>());
        Assert.Empty(_dbContext.ChangeTracker.Entries<GroupMember>());
    }

    [Fact]
    public async Task GetStalenessAsync_Group_FreshUpdatedAt_WithPictureUrl_NoPictureInChildTable_IsStale()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/pic1",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _dbContext.Groups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.True(staleness.GroupStale);
        Assert.False(staleness.HasGroupPicture);
    }

    [Fact]
    public async Task GetStalenessAsync_Group_FreshUpdatedAt_NullPictureUrl_NoPictureInChildTable_IsNotStale()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = null,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _dbContext.Groups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupStale);
        Assert.False(staleness.HasGroupPicture);
    }

    [Fact]
    public async Task GetStalenessAsync_Group_FreshUpdatedAt_WithPictureUrl_WithPictureInChildTable_IsNotStale()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/pic1",
            PictureFetchedUrl = "https://example.com/pic1",
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupPicture { GroupId = "g1", Content = [1, 2, 3] }
        };
        _dbContext.Groups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupStale);
        Assert.True(staleness.HasGroupPicture);
    }

    [Fact]
    public async Task GetStalenessAsync_Member_FreshUpdatedAt_WithPictureUrl_NoPictureInChildTable_IsStale()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/pic2",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.True(staleness.MemberStale);
        Assert.False(staleness.HasMemberPicture);
    }

    [Fact]
    public async Task GetStalenessAsync_Member_FreshUpdatedAt_NullPictureUrl_NoPictureInChildTable_IsNotStale()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = null,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.MemberStale);
        Assert.False(staleness.HasMemberPicture);
    }

    [Fact]
    public async Task GetStalenessAsync_Member_FreshUpdatedAt_WithPictureUrl_WithPictureInChildTable_IsNotStale()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/pic2",
            PictureFetchedUrl = "https://example.com/pic2",
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupMemberPicture { GroupId = "g1", UserId = "u1", Content = [4, 5, 6] }
        };
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.MemberStale);
        Assert.True(staleness.HasMemberPicture);
    }

    [Fact]
    public async Task GetStalenessAsync_GroupAndMember_WhitespacePictureUrl_NoPictureInChildTable_IsNotStale()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "   ",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "   ",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _dbContext.Groups.Add(group);
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupStale);
        Assert.False(staleness.MemberStale);
    }

    [Fact]
    public async Task GetStalenessAsync_Group_PictureUrlAlreadyTriedAndUnavailable_IsNotStale()
    {
        // PictureFetchedUrl 等於目前的 PictureUrl 代表「這個網址試過而且永久拿不到」
        // （檔案超過上限、404）——再判為過期就會變成無限期的每 10 分鐘重抓
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/too-big.png",
            PictureFetchedUrl = "https://example.com/too-big.png",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupStale);
    }

    [Fact]
    public async Task GetStalenessAsync_Group_PictureUrlChangedAfterPermanentFailure_IsStaleAgain()
    {
        // 換了一張新頭貼就要重新試——「試過了」只對當時那個網址成立
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/new.png",
            PictureFetchedUrl = "https://example.com/old-too-big.png",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.True(staleness.GroupStale);
    }

    [Fact]
    public async Task UpsertGroupAsync_PicturePermanentlyUnavailable_StampsFetchedUrlSoItStopsRetrying()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        await store.UpsertGroupAsync(
            "g1",
            new GroupSummary("g1", "Group 1", "https://example.com/too-big.png", PicturePermanentlyUnavailable: true),
            CancellationToken.None);
        _dbContext.ChangeTracker.Clear();

        var group = await _dbContext.Groups.FindAsync("g1");
        Assert.Equal("https://example.com/too-big.png", group!.PictureFetchedUrl);

        var staleness = await store.GetStalenessAsync("g1", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);
        Assert.False(staleness.GroupStale);
    }

    [Fact]
    public async Task UpsertMemberAsync_PicturePermanentlyUnavailable_StampsFetchedUrlSoItStopsRetrying()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        await store.UpsertMemberAsync(
            "g1",
            "u1",
            new MemberProfile("u1", "Member 1", "https://example.com/too-big.png", PicturePermanentlyUnavailable: true),
            CancellationToken.None);
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);
        Assert.False(staleness.MemberStale);
    }

    [Fact]
    public async Task UpsertGroupAsync_TransientPictureFailure_LeavesFetchedUrlAloneSoItRetries()
    {
        // 暫時性失敗（防火牆不通）不能蓋掉 PictureFetchedUrl，否則修好後就不會自動補圖
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        await store.UpsertGroupAsync(
            "g1",
            new GroupSummary("g1", "Group 1", "https://example.com/pic.png", PictureDownloadFailed: true),
            CancellationToken.None);
        _dbContext.ChangeTracker.Clear();

        var group = await _dbContext.Groups.FindAsync("g1");
        Assert.Null(group!.PictureFetchedUrl);

        var staleness = await store.GetStalenessAsync("g1", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);
        Assert.True(staleness.GroupStale);
    }

    [Fact]
    public async Task GetStalenessAsync_PictureUrlChanged_WithExistingPicture_IsStale()
    {
        // 核心修正：成員換頭貼後 PictureUrl 為新網址，但若先前下載失敗時名稱仍會寫入、UpdatedAt 落在有效期間內，
        // 且既有舊圖仍在。缺圖子句不應被 hasPicture 短路，只要 PictureUrl 與 PictureFetchedUrl 不同即判為過期。
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/new-pic.png",
            PictureFetchedUrl = "https://example.com/old-pic.png",
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupPicture { GroupId = "g1", Content = [1, 2, 3] }
        });
        _dbContext.GroupMembers.Add(new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/new-member-pic.png",
            PictureFetchedUrl = "https://example.com/old-member-pic.png",
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupMemberPicture { GroupId = "g1", UserId = "u1", Content = [4, 5, 6] }
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.True(staleness.GroupStale);
        Assert.True(staleness.MemberStale);
    }

    [Fact]
    public async Task GetStalenessAsync_PictureUrlEqualsPictureFetchedUrl_IsNotStale()
    {
        // 永久失敗閂鎖：PictureFetchedUrl 等於 PictureUrl 代表該網址已記錄嘗試過（例如 404 或超過大小），未過期時不應再判為過期
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/pic1.png",
            PictureFetchedUrl = "https://example.com/pic1.png",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        _dbContext.GroupMembers.Add(new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/pic2.png",
            PictureFetchedUrl = "https://example.com/pic2.png",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupStale);
        Assert.False(staleness.MemberStale);
    }

    [Fact]
    public async Task GetStalenessAsync_FreshUpdatedAt_SamePictureUrl_WithPicture_IsNotStale()
    {
        // UpdatedAt 未到期、網址相同且已有圖 → 不過期
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/group.png",
            PictureFetchedUrl = "https://example.com/group.png",
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupPicture { GroupId = "g1", Content = [1, 2] }
        });
        _dbContext.GroupMembers.Add(new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/user.png",
            PictureFetchedUrl = "https://example.com/user.png",
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupMemberPicture { GroupId = "g1", UserId = "u1", Content = [3, 4] }
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g1", "u1", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupStale);
        Assert.False(staleness.MemberStale);
    }

    [Fact]
    public async Task UpsertGroupAsync_WithNullPictureUrl_DeletesChildPictureAndClearsMetadata()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        var group = new Group
        {
            GroupId = "g1",
            GroupName = "Group 1",
            PictureUrl = "https://example.com/pic1",
            PictureFetchedUrl = "https://example.com/pic1",
            PictureContentType = "image/jpeg",
            PictureUpdatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupPicture { GroupId = "g1", Content = [1, 2, 3] }
        };
        _dbContext.Groups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var summary = new GroupSummary("g1", "Group 1", null, null, null);
        await store.UpsertGroupAsync("g1", summary, CancellationToken.None);

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(reloaded);
        Assert.Null(reloaded.Picture);
        Assert.Null(reloaded.PictureUrl);
        Assert.Null(reloaded.PictureContentType);
        Assert.Null(reloaded.PictureFetchedUrl);
        Assert.Null(reloaded.PictureUpdatedAt);
        Assert.Equal(0, await _dbContext.GroupPictures.CountAsync(p => p.GroupId == "g1"));
    }

    [Fact]
    public async Task UpsertMemberAsync_WithNullPictureUrl_DeletesChildPictureAndClearsMetadata()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "User 1",
            PictureUrl = "https://example.com/pic1",
            PictureFetchedUrl = "https://example.com/pic1",
            PictureContentType = "image/jpeg",
            PictureUpdatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Picture = new GroupMemberPicture { GroupId = "g1", UserId = "u1", Content = [1, 2, 3] }
        };
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var profile = new MemberProfile("u1", "User 1", null, null, null);
        await store.UpsertMemberAsync("g1", "u1", profile, CancellationToken.None);

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.GroupMembers.Include(m => m.Picture).FirstOrDefaultAsync(m => m.GroupId == "g1" && m.UserId == "u1");
        Assert.NotNull(reloaded);
        Assert.Null(reloaded.Picture);
        Assert.Null(reloaded.PictureUrl);
        Assert.Null(reloaded.PictureContentType);
        Assert.Null(reloaded.PictureFetchedUrl);
        Assert.Null(reloaded.PictureUpdatedAt);
        Assert.Equal(0, await _dbContext.GroupMemberPictures.CountAsync(p => p.GroupId == "g1" && p.UserId == "u1"));
    }

    [Fact]
    public async Task UpsertGroupAsync_WithPictureUrlAndNullPictureBytes_PreservesPictureRowAndUpdatesName()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        var originalTime = DateTimeOffset.UtcNow.AddHours(-2);
        var group = new Group
        {
            GroupId = "g1",
            GroupName = "舊群組名稱",
            PictureUrl = "https://example.com/old-pic.png",
            PictureFetchedUrl = "https://example.com/old-pic.png",
            PictureContentType = "image/png",
            PictureUpdatedAt = originalTime,
            UpdatedAt = originalTime,
            Picture = new GroupPicture { GroupId = "g1", Content = [10, 20, 30] }
        };
        _dbContext.Groups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var summary = new GroupSummary("g1", "新群組名稱", "https://example.com/new-pic.png", null, null, PictureDownloadFailed: true);
        await store.UpsertGroupAsync("g1", summary, CancellationToken.None);

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.Groups.Include(g => g.Picture).FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(reloaded);
        Assert.Equal("新群組名稱", reloaded.GroupName);
        Assert.Equal("https://example.com/new-pic.png", reloaded.PictureUrl);
        Assert.NotNull(reloaded.Picture);
        Assert.Equal(new byte[] { 10, 20, 30 }, reloaded.Picture.Content);
        Assert.Equal("image/png", reloaded.PictureContentType);
        Assert.Equal("https://example.com/old-pic.png", reloaded.PictureFetchedUrl);
    }

    [Fact]
    public async Task UpsertMemberAsync_WithPictureUrlAndNullPictureBytes_PreservesPictureRowAndUpdatesName()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        var originalTime = DateTimeOffset.UtcNow.AddHours(-2);
        var member = new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "舊成員名稱",
            PictureUrl = "https://example.com/old-member.png",
            PictureFetchedUrl = "https://example.com/old-member.png",
            PictureContentType = "image/png",
            PictureUpdatedAt = originalTime,
            UpdatedAt = originalTime,
            Picture = new GroupMemberPicture { GroupId = "g1", UserId = "u1", Content = [40, 50, 60] }
        };
        _dbContext.GroupMembers.Add(member);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var profile = new MemberProfile("u1", "新成員名稱", "https://example.com/new-member.png", null, null, PictureDownloadFailed: true);
        await store.UpsertMemberAsync("g1", "u1", profile, CancellationToken.None);

        _dbContext.ChangeTracker.Clear();
        var reloaded = await _dbContext.GroupMembers.Include(m => m.Picture).FirstOrDefaultAsync(m => m.GroupId == "g1" && m.UserId == "u1");
        Assert.NotNull(reloaded);
        Assert.Equal("新成員名稱", reloaded.DisplayName);
        Assert.Equal("https://example.com/new-member.png", reloaded.PictureUrl);
        Assert.NotNull(reloaded.Picture);
        Assert.Equal(new byte[] { 40, 50, 60 }, reloaded.Picture.Content);
        Assert.Equal("image/png", reloaded.PictureContentType);
        Assert.Equal("https://example.com/old-member.png", reloaded.PictureFetchedUrl);
    }

    [Fact]
    public async Task UpsertGroupAsync_NameProtection_PreservesExistingNameWhenNewNameIsNullOrWhitespace()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g1",
            GroupName = "甲",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        // 帶 null -> 仍是「甲」
        await store.UpsertGroupAsync("g1", new GroupSummary("g1", null, null), CancellationToken.None);
        _dbContext.ChangeTracker.Clear();
        var reloaded1 = await _dbContext.Groups.FindAsync("g1");
        Assert.Equal("甲", reloaded1!.GroupName);

        // 帶 "" -> 仍是「甲」
        await store.UpsertGroupAsync("g1", new GroupSummary("g1", "", null), CancellationToken.None);
        _dbContext.ChangeTracker.Clear();
        var reloaded2 = await _dbContext.Groups.FindAsync("g1");
        Assert.Equal("甲", reloaded2!.GroupName);

        // 帶 "乙" -> 變「乙」
        await store.UpsertGroupAsync("g1", new GroupSummary("g1", "乙", null), CancellationToken.None);
        _dbContext.ChangeTracker.Clear();
        var reloaded3 = await _dbContext.Groups.FindAsync("g1");
        Assert.Equal("乙", reloaded3!.GroupName);
    }

    [Fact]
    public async Task UpsertMemberAsync_NameProtection_PreservesExistingDisplayNameWhenNewDisplayNameIsNullOrWhitespace()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.GroupMembers.Add(new GroupMember
        {
            GroupId = "g1",
            UserId = "u1",
            DisplayName = "甲",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        // 帶 null -> 仍是「甲」
        await store.UpsertMemberAsync("g1", "u1", new MemberProfile("u1", null, null), CancellationToken.None);
        _dbContext.ChangeTracker.Clear();
        var reloaded1 = await _dbContext.GroupMembers.FindAsync("g1", "u1");
        Assert.Equal("甲", reloaded1!.DisplayName);

        // 帶 "" -> 仍是「甲」
        await store.UpsertMemberAsync("g1", "u1", new MemberProfile("u1", "", null), CancellationToken.None);
        _dbContext.ChangeTracker.Clear();
        var reloaded2 = await _dbContext.GroupMembers.FindAsync("g1", "u1");
        Assert.Equal("甲", reloaded2!.DisplayName);

        // 帶 "乙" -> 變「乙」
        await store.UpsertMemberAsync("g1", "u1", new MemberProfile("u1", "乙", null), CancellationToken.None);
        _dbContext.ChangeTracker.Clear();
        var reloaded3 = await _dbContext.GroupMembers.FindAsync("g1", "u1");
        Assert.Equal("乙", reloaded3!.DisplayName);
    }

    [Fact]
    public async Task GetStaleProfilesAsync_ReturnsStaleGroupAndMissingPictureMember_IgnoresFresh()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-7);

        // 1. UpdatedAt 過期的群組（LastMessageId 非 null＝側欄看得見，補刷只挑這種）
        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_stale",
            GroupName = "過期群組",
            UpdatedAt = now.AddDays(-8),
            LastMessageId = 1
        });

        // 2. 缺圖的成員（有 PictureUrl 但沒有圖片子列且 PictureFetchedUrl != PictureUrl）
        _dbContext.GroupMembers.Add(new GroupMember
        {
            GroupId = "g_member_missing_pic",
            UserId = "u_missing_pic",
            DisplayName = "缺圖成員",
            PictureUrl = "https://example.com/pic.png",
            PictureFetchedUrl = null,
            UpdatedAt = now
        });

        // 3. 完全正常的群組（未過期、有圖且 PictureFetchedUrl == PictureUrl）
        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_normal",
            GroupName = "正常群組",
            PictureUrl = "https://example.com/normal.png",
            PictureFetchedUrl = "https://example.com/normal.png",
            UpdatedAt = now,
            Picture = new GroupPicture { GroupId = "g_normal", Content = [1, 2] }
        });

        // 4. 永久失敗的群組（未過期、PictureFetchedUrl == PictureUrl 且無圖）
        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_perm_failed",
            GroupName = "永久失敗群組",
            PictureUrl = "https://example.com/perm.png",
            PictureFetchedUrl = "https://example.com/perm.png",
            UpdatedAt = now
        });

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var results = await store.GetStaleProfilesAsync(100, cutoff, CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.Contains(results, t => t.GroupId == "g_stale" && t.UserId == null);
        Assert.Contains(results, t => t.GroupId == "g_member_missing_pic" && t.UserId == "u_missing_pic");
        Assert.DoesNotContain(results, t => t.GroupId == "g_normal");
        Assert.DoesNotContain(results, t => t.GroupId == "g_perm_failed");
    }

    [Fact]
    public async Task GetStaleProfilesAsync_CandidatesExceedLimit_GroupsTakeAtMostHalfSoMembersAreNotStarved()
    {
        // 群組先吃到一半的名額就停，剩下讓給成員。沒有這個上限的話，
        // 一批永遠刷不成功的群組（UpdatedAt 恆為最舊、排序永遠在最前）會把每一輪的名額吃光，
        // 成員永遠輪不到
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-7);

        for (var i = 0; i < 5; i++)
        {
            _dbContext.Groups.Add(new Group
            {
                GroupId = $"g_{i}",
                UpdatedAt = now.AddDays(-10 - i),
                LastMessageId = 1
            });
        }

        for (var i = 0; i < 5; i++)
        {
            _dbContext.GroupMembers.Add(new GroupMember
            {
                GroupId = $"g_m_{i}",
                UserId = $"u_m_{i}",
                UpdatedAt = now.AddDays(-10 - i)
            });
        }

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        // 上限 4：群組最多拿 2（4/2），剩下 2 個名額給成員
        var limit4 = await store.GetStaleProfilesAsync(4, cutoff, CancellationToken.None);
        Assert.Equal(4, limit4.Count);
        Assert.Equal(2, limit4.Count(t => t.UserId == null));
        Assert.Equal(2, limit4.Count(t => t.UserId != null));

        // 上限 20：候選只有 10 筆，全部回傳
        var limit20 = await store.GetStaleProfilesAsync(20, cutoff, CancellationToken.None);
        Assert.Equal(10, limit20.Count);
        Assert.Equal(5, limit20.Count(t => t.UserId == null));
        Assert.Equal(5, limit20.Count(t => t.UserId != null));
    }

    [Fact]
    public async Task GetStaleProfilesAsync_SkipsGroupsWithoutLastMessage()
    {
        // bot 被踢出、或訊息被保留期清光的群組在側欄根本看不到，
        // 但它們的 UpdatedAt 永遠最舊、排序恆在最前，會把名額吃光
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-7);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_zombie",
            UpdatedAt = now.AddDays(-100),
            LastMessageId = null
        });
        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_visible",
            UpdatedAt = now.AddDays(-8),
            LastMessageId = 1
        });

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var result = await store.GetStaleProfilesAsync(10, cutoff, CancellationToken.None);

        var task = Assert.Single(result);
        Assert.Equal("g_visible", task.GroupId);
    }

    [Fact]
    public async Task GetStaleProfilesAsync_PictureUrlChangedButOldPictureStillThere_IsCandidate()
    {
        // 與 IsStale 對齊：換了頭貼但新圖下載失敗時舊圖還在，
        // 若候選條件要求「沒有圖」就會漏掉這種情況，等於本輪的過期判定修正只做了一半
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-7);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_changed_pic",
            GroupName = "換了頭貼",
            UpdatedAt = now,
            LastMessageId = 1,
            PictureUrl = "https://example.com/new.png",
            PictureFetchedUrl = "https://example.com/old.png",
            Picture = new GroupPicture { GroupId = "g_changed_pic", Content = [1, 2, 3] }
        });

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var result = await store.GetStaleProfilesAsync(10, cutoff, CancellationToken.None);

        var task = Assert.Single(result);
        Assert.Equal("g_changed_pic", task.GroupId);
        Assert.Null(task.UserId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task GetStaleProfilesAsync_MaxZeroOrNegative_ReturnsEmpty(int max)
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var results = await store.GetStaleProfilesAsync(max, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Empty(results);
    }

    [Fact]
    public async Task UpsertGroupAsync_WithMemberCount_SavesMemberCount()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var summary = new GroupSummary("g1", "Group 1", null, MemberCount: 25);
        await store.UpsertGroupAsync("g1", summary, CancellationToken.None);

        var group = await _dbContext.Groups.FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(group);
        Assert.Equal(25, group.MemberCount);
    }

    [Fact]
    public async Task UpsertGroupAsync_WhenMemberCountIsNull_PreservesExistingMemberCount()
    {
        var cipher = CreateCipher(false);
        var store = new DbProfileStore(_dbContext, cipher, NullLogger<DbProfileStore>.Instance);

        var summary1 = new GroupSummary("g1", "Group 1", null, MemberCount: 42);
        await store.UpsertGroupAsync("g1", summary1, CancellationToken.None);

        var group1 = await _dbContext.Groups.FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(group1);
        Assert.Equal(42, group1.MemberCount);

        // Update with MemberCount = null
        var summary2 = new GroupSummary("g1", "Group 1 Renamed", null, MemberCount: null);
        await store.UpsertGroupAsync("g1", summary2, CancellationToken.None);

        var group2 = await _dbContext.Groups.FirstOrDefaultAsync(g => g.GroupId == "g1");
        Assert.NotNull(group2);
        Assert.Equal("Group 1 Renamed", group2.GroupName);
        Assert.Equal(42, group2.MemberCount);
    }

    [Fact]
    public async Task GetStalenessAsync_RowDoesNotExist_NameStaleIsTrue()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        var staleness = await store.GetStalenessAsync("g_nonexistent", "u_nonexistent", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.True(staleness.GroupNameStale);
        Assert.True(staleness.EffectiveGroupNameStale);
        Assert.True(staleness.MemberNameStale);
        Assert.True(staleness.EffectiveMemberNameStale);
        Assert.True(staleness.GroupStale);
        Assert.True(staleness.MemberStale);
    }

    [Fact]
    public async Task GetStalenessAsync_RowDoesNotExist_PictureStaleIsFalse()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        var staleness = await store.GetStalenessAsync("g_nonexistent", "u_nonexistent", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.False(staleness.GroupPictureStale);
        Assert.False(staleness.EffectiveGroupPictureStale);
        Assert.False(staleness.MemberPictureStale);
        Assert.False(staleness.EffectiveMemberPictureStale);
    }

    [Fact]
    public async Task GetStalenessAsync_FreshUpdatedAt_PictureUrlDifferentFromFetched_NameNotStale_PictureStale()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_pic_diff",
            GroupName = "Group Pic Diff",
            PictureUrl = "https://example.com/new.png",
            PictureFetchedUrl = "https://example.com/old.png",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g_pic_diff", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupNameStale);
        Assert.False(staleness.EffectiveGroupNameStale);
        Assert.True(staleness.GroupPictureStale);
        Assert.True(staleness.EffectiveGroupPictureStale);
        Assert.True(staleness.GroupStale);
    }

    [Fact]
    public async Task GetStalenessAsync_ExpiredUpdatedAt_NullPictureUrl_NameStale_PictureNotStale()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_expired_nopic",
            GroupName = "Group Expired No Pic",
            PictureUrl = null,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-10)
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g_expired_nopic", null, DateTimeOffset.UtcNow.AddDays(-7), CancellationToken.None);

        Assert.True(staleness.GroupNameStale);
        Assert.True(staleness.EffectiveGroupNameStale);
        Assert.False(staleness.GroupPictureStale);
        Assert.False(staleness.EffectiveGroupPictureStale);
        Assert.True(staleness.GroupStale);
    }

    [Fact]
    public async Task GetStalenessAsync_SamePictureUrl_FreshUpdatedAt_BothNotStale()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_same_pic",
            GroupName = "Group Same Pic",
            PictureUrl = "https://example.com/same.png",
            PictureFetchedUrl = "https://example.com/same.png",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g_same_pic", null, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.False(staleness.GroupNameStale);
        Assert.False(staleness.EffectiveGroupNameStale);
        Assert.False(staleness.GroupPictureStale);
        Assert.False(staleness.EffectiveGroupPictureStale);
        Assert.False(staleness.GroupStale);
    }

    [Fact]
    public async Task GetStalenessAsync_ReturnsCurrentPictureUrls()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_urls",
            GroupName = "Group Urls",
            PictureUrl = "https://example.com/group_avatar.png",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        _dbContext.GroupMembers.Add(new GroupMember
        {
            GroupId = "g_urls",
            UserId = "u_urls",
            DisplayName = "User Urls",
            PictureUrl = "https://example.com/member_avatar.png",
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var staleness = await store.GetStalenessAsync("g_urls", "u_urls", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.Equal("https://example.com/group_avatar.png", staleness.GroupPictureUrl);
        Assert.Equal("https://example.com/member_avatar.png", staleness.MemberPictureUrl);
    }

    [Fact]
    public async Task GetStaleProfilesAsync_PictureOnlyStale_ReturnsTaskWithPicturePhaseAndUrlHint()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-7);

        // UpdatedAt 未過期（名稱未過期），但 PictureUrl != PictureFetchedUrl（圖檔過期）
        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_pic_only_stale",
            GroupName = "圖檔過期群組",
            UpdatedAt = now,
            LastMessageId = 1,
            PictureUrl = "https://example.com/new_g_pic.png",
            PictureFetchedUrl = "https://example.com/old_g_pic.png"
        });
        _dbContext.GroupMembers.Add(new GroupMember
        {
            GroupId = "g_pic_only_stale",
            UserId = "u_pic_only_stale",
            DisplayName = "圖檔過期成員",
            UpdatedAt = now,
            PictureUrl = "https://example.com/new_u_pic.png",
            PictureFetchedUrl = null
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var results = await store.GetStaleProfilesAsync(10, cutoff, CancellationToken.None);

        var groupTask = Assert.Single(results, t => t.GroupId == "g_pic_only_stale" && t.UserId == null);
        Assert.Equal(ProfileRefreshPhase.Picture, groupTask.Phase);
        Assert.Equal("https://example.com/new_g_pic.png", groupTask.PictureUrlHint);

        var memberTask = Assert.Single(results, t => t.GroupId == "g_pic_only_stale" && t.UserId == "u_pic_only_stale");
        Assert.Equal(ProfileRefreshPhase.Picture, memberTask.Phase);
        Assert.Equal("https://example.com/new_u_pic.png", memberTask.PictureUrlHint);
    }

    [Fact]
    public async Task GetStaleProfilesAsync_NameStale_ReturnsTaskWithNamePhaseAndNullUrlHint()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-7);

        // UpdatedAt < cutoff（名稱過期）
        _dbContext.Groups.Add(new Group
        {
            GroupId = "g_name_stale",
            GroupName = "名稱過期群組",
            UpdatedAt = now.AddDays(-10),
            LastMessageId = 1,
            PictureUrl = "https://example.com/g_pic.png",
            PictureFetchedUrl = "https://example.com/g_pic.png"
        });
        _dbContext.GroupMembers.Add(new GroupMember
        {
            GroupId = "g_name_stale",
            UserId = "u_name_stale",
            DisplayName = "名稱過期成員",
            UpdatedAt = now.AddDays(-10),
            PictureUrl = "https://example.com/u_pic.png",
            PictureFetchedUrl = null
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var results = await store.GetStaleProfilesAsync(10, cutoff, CancellationToken.None);

        var groupTask = Assert.Single(results, t => t.GroupId == "g_name_stale" && t.UserId == null);
        Assert.Equal(ProfileRefreshPhase.Name, groupTask.Phase);
        Assert.Null(groupTask.PictureUrlHint);

        var memberTask = Assert.Single(results, t => t.GroupId == "g_name_stale" && t.UserId == "u_name_stale");
        Assert.Equal(ProfileRefreshPhase.Name, memberTask.Phase);
        Assert.Null(memberTask.PictureUrlHint);
    }


    /// <summary>體檢輪迴歸：圖檔階段的 upsert 只帶圖檔、不帶名稱。若這一列在名稱階段之後被刪掉
    /// （使用者刪群組），不可以把它建回來變成一列沒有名字的殭屍群組。</summary>
    [Fact]
    public async Task UpsertGroupAsync_PictureOnlyForMissingGroup_DoesNotCreateRow()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);
        var pictureOnly = new GroupSummary("ghost", GroupName: null, "https://example.com/pic", [1, 2, 3], "image/jpeg");

        await store.UpsertGroupAsync("ghost", pictureOnly, CancellationToken.None);

        Assert.False(await _dbContext.Groups.AnyAsync(g => g.GroupId == "ghost"));
        Assert.False(await _dbContext.GroupPictures.AnyAsync(p => p.GroupId == "ghost"));
    }

    [Fact]
    public async Task UpsertMemberAsync_PictureOnlyForMissingMember_DoesNotCreateRow()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);
        var pictureOnly = new MemberProfile("u-ghost", DisplayName: null, "https://example.com/pic", [1, 2, 3], "image/jpeg");

        await store.UpsertMemberAsync("g1", "u-ghost", pictureOnly, CancellationToken.None);

        Assert.False(await _dbContext.GroupMembers.AnyAsync(m => m.GroupId == "g1" && m.UserId == "u-ghost"));
    }

    /// <summary>反例：名稱階段帶著名字來、列不存在，仍然要建列（那是正常的首次快取）。</summary>
    [Fact]
    public async Task UpsertGroupAsync_NameOnlyForMissingGroup_CreatesRow()
    {
        var store = new DbProfileStore(_dbContext, CreateCipher(false), NullLogger<DbProfileStore>.Instance);

        await store.UpsertGroupAsync("fresh", new GroupSummary("fresh", "新群組", null), CancellationToken.None);

        Assert.Equal("新群組", (await _dbContext.Groups.SingleAsync(g => g.GroupId == "fresh")).GroupName);
    }
}
