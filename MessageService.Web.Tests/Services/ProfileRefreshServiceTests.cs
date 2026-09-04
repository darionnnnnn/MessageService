using MessageService.Data;
using MessageService.Models;
using MessageService.Options;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace MessageService.Tests.Services;

public class ProfileRefreshServiceTests : IDisposable
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;

        private readonly List<FakeTimer> _timers = [];

        public void Advance(TimeSpan delta)
        {
            Now = Now.Add(delta);
            var fired = true;
            while (fired)
            {
                fired = false;
                foreach (var timer in _timers.ToArray())
                {
                    if (timer.DueTime.HasValue && timer.DueTime.Value <= Now)
                    {
                        timer.Fire();
                        fired = true;
                        break;
                    }
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        private sealed class FakeTimer : ITimer
        {
            private readonly FakeTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private TimeSpan _period;
            public DateTimeOffset? DueTime { get; private set; }
            private bool _disposed;

            public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                _period = period;
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    DueTime = owner.Now.Add(dueTime);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed) return false;
                _period = period;
                DueTime = dueTime == Timeout.InfiniteTimeSpan ? null : _owner.Now.Add(dueTime);
                return true;
            }

            public void Fire()
            {
                if (_disposed) return;
                if (_period == Timeout.InfiniteTimeSpan || _period == TimeSpan.Zero)
                {
                    DueTime = null;
                }
                else
                {
                    DueTime = _owner.Now.Add(_period);
                }
                _callback(_state);
            }

            public void Dispose()
            {
                _disposed = true;
                DueTime = null;
                _owner._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private readonly FakeTimeProvider _time = new();

    /// <summary>staleness 查詢的內部通道設定。空 BaseUrl＝本機資料庫（AllInOne／Core），
    /// 有值＝Edge 打 Core 的 ingest API。</summary>
    private static Microsoft.Extensions.Options.IOptions<IngestOptions> IngestOpts(string? baseUrl = null) =>
        OptionsFactory.Create(new IngestOptions { BaseUrl = baseUrl });

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly FakeLineProfileClient _profileClient = new();

    public ProfileRefreshServiceTests()
    {
        _connection = SqliteTestDatabase.CreateOpenConnection();

        var services = new ServiceCollection();
        services.AddDbContext<MessageDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton(MessageService.Data.Crypto.FieldCipher.Disabled);
        services.AddScoped<IProfileStore, DbProfileStore>();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILineProfileClient>(_profileClient);
        _provider = services.BuildServiceProvider();

        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<MessageDbContext>().Database.EnsureCreated();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private ProfileRefreshService CreateService(
        ProfileCacheOptions? options = null,
        IProfileRefreshQueue? queue = null,
        ILogger<ProfileRefreshService>? logger = null) =>
        new(
            queue ?? new FakeProfileRefreshQueue(),
            _provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(options ?? new ProfileCacheOptions { RefreshAfter = TimeSpan.FromDays(7) }),
            IngestOpts(),
            _time,
            logger ?? NullLogger<ProfileRefreshService>.Instance);

    private async Task<Group?> GetGroupAsync(string groupId)
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        return await dbContext.Groups.FindAsync(groupId);
    }

    private async Task<GroupMember?> GetMemberAsync(string groupId, string userId)
    {
        using var scope = _provider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
        return await dbContext.GroupMembers.FindAsync(groupId, userId);
    }

    [Fact]
    public async Task ProcessAsync_NewGroupAndMember_FetchesAndInserts()
    {
        _profileClient.OnGetGroupSummary = _ => new GroupSummary("G1", "工作群組", "https://example/pic.jpg");
        _profileClient.OnGetGroupMemberProfile = (_, userId) => new MemberProfile(userId, "小明", null);

        var service = CreateService();
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        var group = await GetGroupAsync("G1");
        Assert.NotNull(group);
        Assert.Equal("工作群組", group!.GroupName);

        var member = await GetMemberAsync("G1", "U1");
        Assert.NotNull(member);
        Assert.Equal("小明", member!.DisplayName);
    }

    [Fact]
    public async Task ProcessAsync_FreshCache_SkipsApiCall()
    {
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.Groups.Add(new Group { GroupId = "G1", GroupName = "Cached", UpdatedAt = DateTimeOffset.UtcNow });
            dbContext.GroupMembers.Add(new GroupMember { GroupId = "G1", UserId = "U1", DisplayName = "Cached User", UpdatedAt = DateTimeOffset.UtcNow });
            await dbContext.SaveChangesAsync();
        }

        var service = CreateService();
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        Assert.Empty(_profileClient.GroupSummaryCalls);
        Assert.Empty(_profileClient.MemberProfileCalls);
    }

    [Fact]
    public async Task ProcessAsync_StaleCache_RefetchesAndUpdates()
    {
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.Groups.Add(new Group { GroupId = "G1", GroupName = "Old Name", UpdatedAt = DateTimeOffset.UtcNow.AddDays(-8) });
            await dbContext.SaveChangesAsync();
        }

        _profileClient.OnGetGroupSummary = _ => new GroupSummary("G1", "New Name", null);

        var service = CreateService(new ProfileCacheOptions { RefreshAfter = TimeSpan.FromDays(7) });
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        Assert.Single(_profileClient.GroupSummaryCalls);
        var group = await GetGroupAsync("G1");
        Assert.Equal("New Name", group!.GroupName);
    }

    [Fact]
    public async Task ProcessAsync_ApiReturnsNull_DoesNotThrowAndLeavesNoRow()
    {
        _profileClient.OnGetGroupSummary = _ => null;

        var service = CreateService();
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        Assert.Null(await GetGroupAsync("G1"));
    }

    [Fact]
    public async Task ProcessAsync_NullUserId_OnlyRefreshesGroup()
    {
        var service = CreateService();
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        Assert.Single(_profileClient.GroupSummaryCalls);
        Assert.Empty(_profileClient.MemberProfileCalls);
    }

    // === 失敗冷卻：LINE profile API 失敗（暫時性故障／bot 已被踢出群組）後，同一個群組／成員
    // 在冷卻時間內不該每一則訊息都再打一次 API，見 ProfileCacheOptions.FailureRetryAfter ===

    [Fact]
    public async Task ProcessAsync_GroupApiFails_SecondCallWithinCooldown_SkipsApiCall()
    {
        _profileClient.OnGetGroupSummary = _ => null;
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7), FailureRetryAfter = TimeSpan.FromMinutes(10)
        });

        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        Assert.Single(_profileClient.GroupSummaryCalls);
    }

    [Fact]
    public async Task ProcessAsync_GroupApiFails_AfterCooldownExpires_RetriesApiCall()
    {
        _profileClient.OnGetGroupSummary = _ => null;
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7), FailureRetryAfter = TimeSpan.FromMilliseconds(20)
        });

        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        // 冷卻未到期不重打
        _time.Advance(TimeSpan.FromMilliseconds(19));
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);

        // 過了 FailureRetryAfter 才重打
        _time.Advance(TimeSpan.FromMilliseconds(2));
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        Assert.Equal(2, _profileClient.GroupSummaryCalls.Count);
    }

    [Fact]
    public async Task ProcessAsync_GroupApiSucceedsAfterPriorFailure_ClearsCooldown()
    {
        var succeed = false;
        _profileClient.OnGetGroupSummary = groupId => succeed ? new GroupSummary(groupId, "Recovered", null) : null;
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7), FailureRetryAfter = TimeSpan.FromMilliseconds(20)
        });

        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);
        _time.Advance(TimeSpan.FromMilliseconds(21));
        succeed = true;
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        var group = await GetGroupAsync("G1");
        Assert.Equal("Recovered", group!.GroupName);
    }

    [Fact]
    public async Task ProcessAsync_MemberApiFails_SecondCallWithinCooldown_SkipsApiCall()
    {
        // Group 快取先設成新鮮，這裡只想單獨看 member 冷卻的行為，不想連 group 也一起打 API
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.Groups.Add(new Group { GroupId = "G1", GroupName = "Cached", UpdatedAt = DateTimeOffset.UtcNow });
            await dbContext.SaveChangesAsync();
        }
        _profileClient.OnGetGroupMemberProfile = (_, _) => null;
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7), FailureRetryAfter = TimeSpan.FromMinutes(10)
        });

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        Assert.Single(_profileClient.MemberProfileCalls);
        Assert.Empty(_profileClient.GroupSummaryCalls);
    }

    [Fact]
    public async Task ProcessAsync_MemberApiFails_DifferentGroupSameUser_IsNotAffectedByOtherGroupsCooldown()
    {
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.Groups.Add(new Group { GroupId = "G1", GroupName = "Cached", UpdatedAt = DateTimeOffset.UtcNow });
            dbContext.Groups.Add(new Group { GroupId = "G2", GroupName = "Cached", UpdatedAt = DateTimeOffset.UtcNow });
            await dbContext.SaveChangesAsync();
        }
        _profileClient.OnGetGroupMemberProfile = (_, _) => null;
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7), FailureRetryAfter = TimeSpan.FromMinutes(10)
        });

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        await service.ProcessAsync(new ProfileRefreshTask("G2", "U1"), CancellationToken.None);

        // 冷卻鍵含 GroupId，不同群組的同一個 UserId 不該互相影響
        Assert.Equal(2, _profileClient.MemberProfileCalls.Count);
    }

    private (ProfileRefreshService Service, FakeProfileStore Store, IProfileRefreshQueue Queue) CreateServiceWithFakeStoreAndQueue(
        ProfileCacheOptions? options = null,
        ProfileStaleness? stalenessToReturn = null,
        IProfileRefreshQueue? queue = null)
    {
        var store = new FakeProfileStore();
        if (stalenessToReturn is not null)
        {
            store.StalenessToReturn = stalenessToReturn;
        }

        var queueInstance = queue ?? new FakeProfileRefreshQueue();

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            queueInstance,
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(options ?? new ProfileCacheOptions { RefreshAfter = TimeSpan.FromDays(7) }),
            IngestOpts(),
            _time,
            NullLogger<ProfileRefreshService>.Instance);

        return (service, store, queueInstance);
    }

    private (ProfileRefreshService Service, FakeProfileStore Store) CreateServiceWithFakeStore(
        ProfileCacheOptions? options = null,
        ProfileStaleness? stalenessToReturn = null)
    {
        var (service, store, _) = CreateServiceWithFakeStoreAndQueue(options, stalenessToReturn);
        return (service, store);
    }

    [Fact]
    public async Task ProcessAsync_SameTaskCalledTwice_ShortCircuitsAndQueriesStalenessOnlyOnce()
    {
        var (service, store) = CreateServiceWithFakeStore(stalenessToReturn: new ProfileStaleness(false, false));

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        Assert.Single(store.GetStalenessCalls);
    }

    [Fact]
    public async Task ProcessAsync_DifferentUserInSameGroup_QueriesStalenessAgain()
    {
        var (service, store) = CreateServiceWithFakeStore(stalenessToReturn: new ProfileStaleness(false, false));

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U2"), CancellationToken.None);

        Assert.Equal(2, store.GetStalenessCalls.Count);
    }

    [Fact]
    public async Task ProcessAsync_ProfileClientThrows_RecordsCooldownAndSkipsSubsequentCalls()
    {
        _profileClient.OnGetGroupSummary = _ => throw new HttpRequestException("LINE API error");
        var (service, _) = CreateServiceWithFakeStore(
            options: new ProfileCacheOptions
            {
                RefreshAfter = TimeSpan.FromDays(7),
                FailureRetryAfter = TimeSpan.FromMinutes(10)
            },
            stalenessToReturn: new ProfileStaleness(true, false));

        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        Assert.Single(_profileClient.GroupSummaryCalls);
    }

    [Fact]
    public async Task ProcessAsync_GroupSuppressedButMemberNot_StillQueriesStaleness()
    {
        var (service, store) = CreateServiceWithFakeStore(stalenessToReturn: new ProfileStaleness(false, false));

        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);
        Assert.Single(store.GetStalenessCalls);

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        Assert.Equal(2, store.GetStalenessCalls.Count);
    }

    [Fact]
    public async Task ProcessAsync_ExceedsCleanupThreshold_PerformsExpiredEntriesCleanup()
    {
        var (service, _) = CreateServiceWithFakeStore(
            options: new ProfileCacheOptions
            {
                RefreshAfter = TimeSpan.FromDays(7),
                FailureRetryAfter = TimeSpan.FromMilliseconds(1)
            },
            stalenessToReturn: new ProfileStaleness(false, false));

        for (var i = 0; i < 1005; i++)
        {
            await service.ProcessAsync(new ProfileRefreshTask($"G_{i}", null), CancellationToken.None);
        }

        _time.Advance(TimeSpan.FromMilliseconds(10));
        await service.ProcessAsync(new ProfileRefreshTask("G_Trigger", null), CancellationToken.None);
    }

    [Fact]
    public async Task ProcessAsync_GroupPictureDownloadFails_UpsertsNameAndEntersFailureCooldown()
    {
        _profileClient.OnGetGroupSummary = groupId => new GroupSummary(groupId, "GroupName", "https://example.com/pic.jpg");
        var downloadCalls = 0;
        _profileClient.OnDownloadPicture = (_, _, _) =>
        {
            downloadCalls++;
            return ProfilePictureFetch.Transient;
        };
        var queue = new FakeProfileRefreshQueue();
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7),
            FailureRetryAfter = TimeSpan.FromMilliseconds(50)
        }, queue);

        // 1. 名稱階段先執行：名稱成功寫入入庫，並入列圖檔階段
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        var group = await GetGroupAsync("G1");
        Assert.NotNull(group);
        Assert.Equal("GroupName", group!.GroupName);
        Assert.Equal("https://example.com/pic.jpg", group.PictureUrl);
        Assert.Null(group.PictureFetchedUrl);

        var picTask = Assert.Single(queue.Enqueued);
        Assert.Equal(ProfileRefreshPhase.Picture, picTask.Phase);

        // 2. 執行圖檔階段：圖檔下載暫時性失敗，處於失敗冷卻內（50ms），未過期時跳過
        await service.ProcessAsync(picTask, CancellationToken.None);
        Assert.Equal(1, downloadCalls);

        await service.ProcessAsync(picTask, CancellationToken.None);
        Assert.Equal(1, downloadCalls);

        // 3. 失敗冷卻過期後重試
        _time.Advance(TimeSpan.FromMilliseconds(51));
        await service.ProcessAsync(picTask, CancellationToken.None);
        Assert.Equal(2, downloadCalls);
    }

    [Fact]
    public async Task ProcessAsync_MemberPictureDownloadFails_UpsertsNameAndEntersFailureCooldown()
    {
        using (var scope = _provider.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<MessageDbContext>();
            dbContext.Groups.Add(new Group { GroupId = "G1", GroupName = "Cached", UpdatedAt = DateTimeOffset.UtcNow });
            await dbContext.SaveChangesAsync();
        }

        _profileClient.OnGetGroupMemberProfile = (_, userId) => new MemberProfile(userId, "UserName", "https://example.com/pic.jpg");
        var downloadCalls = 0;
        _profileClient.OnDownloadPicture = (_, _, _) =>
        {
            downloadCalls++;
            return ProfilePictureFetch.Transient;
        };
        var queue = new FakeProfileRefreshQueue();
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7),
            FailureRetryAfter = TimeSpan.FromMilliseconds(50)
        }, queue);

        // 1. 名稱階段先執行：名稱成功寫入入庫，並入列圖檔階段
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        var member = await GetMemberAsync("G1", "U1");
        Assert.NotNull(member);
        Assert.Equal("UserName", member!.DisplayName);
        Assert.Equal("https://example.com/pic.jpg", member.PictureUrl);
        Assert.Null(member.PictureFetchedUrl);

        var picTask = Assert.Single(queue.Enqueued);
        Assert.Equal(ProfileRefreshPhase.Picture, picTask.Phase);

        // 2. 執行圖檔階段：圖檔下載暫時性失敗，處於失敗冷卻內（50ms），未過期時跳過
        await service.ProcessAsync(picTask, CancellationToken.None);
        Assert.Equal(1, downloadCalls);

        await service.ProcessAsync(picTask, CancellationToken.None);
        Assert.Equal(1, downloadCalls);

        // 3. 失敗冷卻過期後重試
        _time.Advance(TimeSpan.FromMilliseconds(51));
        await service.ProcessAsync(picTask, CancellationToken.None);
        Assert.Equal(2, downloadCalls);
    }

    private sealed class CapturingLogger : ILogger<ProfileRefreshService>
    {
        private readonly object _lock = new();
        private readonly TaskCompletionSource<string> _warningTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Warnings
        {
            get
            {
                lock (_lock)
                {
                    return [.. _warnings];
                }
            }
        }
        private readonly List<string> _warnings = [];

        public Task<string> WaitForWarningAsync(TimeSpan timeout) =>
            _warningTcs.Task.WaitAsync(timeout);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                var msg = formatter(state, exception);
                lock (_lock)
                {
                    _warnings.Add(msg);
                }
                _warningTcs.TrySetResult(msg);
            }
        }
    }

    /// <summary>staleness 查詢打的是內部通道（Edge→Core 的 ingest API），不是 LINE。
    /// 標成 api.line.me 會讓維運去開錯誤的防火牆洞——實測踩過這個坑。</summary>
    [Fact]
    public async Task ProcessAsync_StalenessFails_LogsInternalChannelTarget_NotLineDomain()
    {
        var store = new ThrowingProfileStore((_, _, _) =>
            throw new HttpRequestException("timeout", new System.Net.Sockets.SocketException(
                (int)System.Net.Sockets.SocketError.TimedOut)));
        var logger = new CapturingLogger();

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            new FakeProfileRefreshQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ProfileCacheOptions { RefreshAfter = TimeSpan.FromDays(7) }),
            IngestOpts("http://core.example/MSWeb/"),
            _time,
            logger);

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("core.example", warning);
        Assert.Contains("api/ingest/profiles/staleness", warning);
        Assert.DoesNotContain("line.me", warning);
    }

    [Fact]
    public async Task ProcessAsync_StalenessFails_WithoutIngestBaseUrl_LogsLocalDatabaseTarget()
    {
        var store = new ThrowingProfileStore((_, _, _) => throw new InvalidOperationException("db down"));
        var logger = new CapturingLogger();

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            new FakeProfileRefreshQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ProfileCacheOptions { RefreshAfter = TimeSpan.FromDays(7) }),
            IngestOpts(),
            _time,
            logger);

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        Assert.Contains("本機資料庫", Assert.Single(logger.Warnings));
    }

    /// <summary>內部通道失敗只冷卻 30 秒，不吃 FailureRetryAfter（預設 10 分鐘）。
    /// 通道切換的過渡期只有 180 秒，用 10 分鐘冷卻會把切換後的第一批派工整批抑制掉，
    /// 名稱／頭貼要等十幾分鐘才出得來——這正是實測回報的症狀。</summary>
    [Fact]
    public async Task ProcessAsync_StalenessFails_UsesShortInternalCooldown_NotFailureRetryAfter()
    {
        var store = new ThrowingProfileStore((_, _, _) =>
            throw new HttpRequestException("timeout", new System.Net.Sockets.SocketException(
                (int)System.Net.Sockets.SocketError.TimedOut)));

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            new FakeProfileRefreshQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ProfileCacheOptions
            {
                RefreshAfter = TimeSpan.FromDays(7),
                FailureRetryAfter = TimeSpan.FromMinutes(10)
            }),
            IngestOpts("http://core.example/"),
            _time,
            NullLogger<ProfileRefreshService>.Instance);

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        Assert.Equal(1, store.GetStalenessCallCount);

        // 29 秒：仍在冷卻內
        _time.Advance(TimeSpan.FromSeconds(29));
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        Assert.Equal(1, store.GetStalenessCallCount);

        // 31 秒：冷卻結束，重新查詢（若沿用 FailureRetryAfter 這裡還要再等 9 分半）
        _time.Advance(TimeSpan.FromSeconds(2));
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        Assert.Equal(2, store.GetStalenessCallCount);
    }

    /// <summary>Edge 打 Core 的 staleness 查詢遇到 HttpClient 逾時時是 TaskCanceledException，
    /// 不是停機——要走內部失敗的短冷卻，不能穿出去（穿出 ExecuteAsync 會讓服務靜默結束）。</summary>
    [Fact]
    public async Task ProcessAsync_StalenessHttpClientTimeout_IsInternalFailure_NotPropagated()
    {
        var store = new ThrowingProfileStore((_, _, _) =>
            throw new TaskCanceledException("timeout", new TimeoutException()));
        var logger = new CapturingLogger();

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            new FakeProfileRefreshQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ProfileCacheOptions { RefreshAfter = TimeSpan.FromDays(7) }),
            IngestOpts("http://core.example/"),
            _time,
            logger);

        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        Assert.Contains("core.example", Assert.Single(logger.Warnings));

        _time.Advance(TimeSpan.FromSeconds(31));
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        Assert.Equal(2, store.GetStalenessCallCount);
    }

    private class ThrowingProfileStore(Func<string, string?, DateTimeOffset, Task<ProfileStaleness>> onGetStaleness) : IProfileStore
    {
        public int GetStalenessCallCount { get; private set; }

        public Task<ProfileStaleness> GetStalenessAsync(string groupId, string? userId, DateTimeOffset cutoff, CancellationToken cancellationToken)
        {
            GetStalenessCallCount++;
            return onGetStaleness(groupId, userId, cutoff);
        }

        public Task UpsertGroupAsync(string groupId, GroupSummary summary, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpsertMemberAsync(string groupId, string userId, MemberProfile profile, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<ProfileRefreshTask>> GetStaleProfilesAsync(int max, DateTimeOffset cutoff, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProfileRefreshTask>>([]);
    }

    [Fact]
    public async Task ProcessAsync_GetStalenessAsyncThrows_WithUserId_SuppressesGroupAndMemberAndLogsWarning()
    {
        var store = new ThrowingProfileStore((_, _, _) =>
            throw new HttpRequestException("Server error", null, System.Net.HttpStatusCode.InternalServerError));
        var logger = new CapturingLogger();

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            new FakeProfileRefreshQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ProfileCacheOptions { RefreshAfter = TimeSpan.FromDays(7), FailureRetryAfter = TimeSpan.FromMinutes(10) }),
            IngestOpts(),
            _time,
            logger);

        // 呼叫不會往外拋例外
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);

        // 記了含分類字串的 Warning
        Assert.Single(logger.Warnings);
        Assert.Contains("查詢名稱／頭貼快取狀態失敗", logger.Warnings[0]);
        Assert.Contains("HTTP 500", logger.Warnings[0]);

        // Group 與 Member 均進入冷卻，第二次呼叫直接短路，不重打 GetStalenessAsync
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        Assert.Equal(1, store.GetStalenessCallCount);
    }

    [Fact]
    public async Task ProcessAsync_GetStalenessAsyncThrows_WithoutUserId_SuppressesGroupAndLogsWarning()
    {
        var store = new ThrowingProfileStore((_, _, _) =>
            throw new HttpRequestException("DNS failed", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound)));
        var logger = new CapturingLogger();

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            new FakeProfileRefreshQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ProfileCacheOptions { RefreshAfter = TimeSpan.FromDays(7), FailureRetryAfter = TimeSpan.FromMinutes(10) }),
            IngestOpts(),
            _time,
            logger);

        // 呼叫不會往外拋例外
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);

        // 記了含分類字串的 Warning
        Assert.Single(logger.Warnings);
        Assert.Contains("查詢名稱／頭貼快取狀態失敗", logger.Warnings[0]);
        Assert.Contains("DNS 解析失敗", logger.Warnings[0]);

        // Group 進入冷卻，第二次呼叫直接短路
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);
        Assert.Equal(1, store.GetStalenessCallCount);
    }

    private class ThrowingUpsertProfileStore(Action? onUpsertGroup = null, Action? onUpsertMember = null) : IProfileStore
    {
        public Task<ProfileStaleness> GetStalenessAsync(string groupId, string? userId, DateTimeOffset cutoff, CancellationToken cancellationToken) =>
            Task.FromResult(new ProfileStaleness(true, userId != null));

        public Task UpsertGroupAsync(string groupId, GroupSummary summary, CancellationToken cancellationToken)
        {
            onUpsertGroup?.Invoke();
            return Task.CompletedTask;
        }

        public Task UpsertMemberAsync(string groupId, string userId, MemberProfile profile, CancellationToken cancellationToken)
        {
            onUpsertMember?.Invoke();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ProfileRefreshTask>> GetStaleProfilesAsync(int max, DateTimeOffset cutoff, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProfileRefreshTask>>([]);
    }

    [Fact]
    public async Task ProcessAsync_GroupUpsertThrows_RecordsCooldownAndSkipsSubsequentLineCalls()
    {
        // 10. Edge 推送失敗記冷卻：upsert 拋例外後，同一 (groupId,userId) 在冷卻期內再收到任務時不會再打 LINE
        var store = new ThrowingUpsertProfileStore(
            onUpsertGroup: () => throw new HttpRequestException("Core ingest API down"));

        _profileClient.OnGetGroupSummary = _ => new GroupSummary("G1", "GroupName", null);

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            new FakeProfileRefreshQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ProfileCacheOptions
            {
                RefreshAfter = TimeSpan.FromDays(7),
                FailureRetryAfter = TimeSpan.FromMinutes(10)
            }),
            IngestOpts("http://core.example/"),
            _time,
            NullLogger<ProfileRefreshService>.Instance);

        // 第一次處理：打 LINE API，但 upsert 拋出例外，應記錄冷卻
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);

        // 第二次在冷卻期內再收到同一任務：group 處於冷卻期內被跳過，不打 LINE
        await service.ProcessAsync(new ProfileRefreshTask("G1", null), CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);
    }

    [Fact]
    public async Task ProcessAsync_MemberUpsertThrows_RecordsCooldownAndSkipsSubsequentLineCalls()
    {
        // 10（成員版）. Edge 推送失敗記冷卻：member upsert 拋例外後，同一 (groupId,userId) 在冷卻期內再收到任務時不會再打 LINE
        var store = new ThrowingUpsertProfileStore(
            onUpsertGroup: () => { /* group upsert 成功 */ },
            onUpsertMember: () => throw new HttpRequestException("Core ingest API down"));

        _profileClient.OnGetGroupSummary = _ => new GroupSummary("G1", "GroupName", null);
        _profileClient.OnGetGroupMemberProfile = (_, userId) => new MemberProfile(userId, "UserName", null);

        var services = new ServiceCollection();
        services.AddSingleton<IProfileStore>(store);
        services.AddSingleton<ILineProfileClient>(_profileClient);
        var provider = services.BuildServiceProvider();

        var service = new ProfileRefreshService(
            new FakeProfileRefreshQueue(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            OptionsFactory.Create(new ProfileCacheOptions
            {
                RefreshAfter = TimeSpan.FromDays(7),
                FailureRetryAfter = TimeSpan.FromMinutes(10)
            }),
            IngestOpts("http://core.example/"),
            _time,
            NullLogger<ProfileRefreshService>.Instance);

        // 第一次處理：member upsert 拋出例外，記錄冷卻
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);
        Assert.Single(_profileClient.MemberProfileCalls);

        // 第二次在冷卻期內（group 已成功進入 SuppressWindow，member 進入 FailureRetryAfter）：
        // 兩者皆被抑制，不打 LINE
        await service.ProcessAsync(new ProfileRefreshTask("G1", "U1"), CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);
        Assert.Single(_profileClient.MemberProfileCalls);
    }

    [Fact]
    public async Task ProcessAsync_NamePhase_UpsertsNameWithoutPictureOrMemberCount()
    {
        // 1. 名稱階段成功後，UpsertGroupAsync 收到的 GroupSummary 的 PictureBytes 為 null 且 MemberCount 為 null
        var (service, store, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(true, false, GroupNameStale: true));

        _profileClient.OnGetGroupSummary = id => new GroupSummary(id, "Group Alpha", "https://example.com/pic.jpg");

        await service.ProcessAsync(new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name), CancellationToken.None);

        var (_, summary) = Assert.Single(store.UpsertedGroups);
        Assert.Equal("Group Alpha", summary.GroupName);
        Assert.Equal("https://example.com/pic.jpg", summary.PictureUrl);
        Assert.Null(summary.PictureBytes);
        Assert.Null(summary.MemberCount);
    }

    [Fact]
    public async Task ProcessAsync_NamePhaseSuccess_EnqueuesPictureTaskWithHint()
    {
        // 2. 名稱階段成功後，佇列確實收到一筆 Phase = Picture 的任務，且 PictureUrlHint 等於名稱 API 回傳的 PictureUrl
        var queue = new FakeProfileRefreshQueue();
        var (service, _, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(true, false, GroupNameStale: true),
            queue: queue);

        _profileClient.OnGetGroupSummary = id => new GroupSummary(id, "Group Alpha", "https://example.com/new_pic.jpg");

        await service.ProcessAsync(new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name), CancellationToken.None);

        var enqueued = Assert.Single(queue.Enqueued);
        Assert.Equal("G1", enqueued.GroupId);
        Assert.Null(enqueued.UserId);
        Assert.Equal(ProfileRefreshPhase.Picture, enqueued.Phase);
        Assert.Equal("https://example.com/new_pic.jpg", enqueued.PictureUrlHint);
    }

    [Fact]
    public async Task ProcessAsync_NameFreshPictureStale_SkipsSummaryApiAndEnqueuesPictureTask()
    {
        // 3. 名稱不過期但圖檔過期時，完全沒有呼叫 GetGroupSummaryAsync，且入列了 Phase = Picture 的任務，PictureUrlHint 取自 staleness
        var queue = new FakeProfileRefreshQueue();
        var (service, _, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(
                GroupStale: true,
                MemberStale: false,
                GroupNameStale: false,
                GroupPictureStale: true,
                GroupPictureUrl: "https://example.com/stale_pic.jpg"),
            queue: queue);

        await service.ProcessAsync(new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name), CancellationToken.None);

        Assert.Empty(_profileClient.GroupSummaryCalls);
        var enqueued = Assert.Single(queue.Enqueued);
        Assert.Equal("G1", enqueued.GroupId);
        Assert.Null(enqueued.UserId);
        Assert.Equal(ProfileRefreshPhase.Picture, enqueued.Phase);
        Assert.Equal("https://example.com/stale_pic.jpg", enqueued.PictureUrlHint);
    }

    [Fact]
    public async Task ProcessAsync_BothFresh_CallsNoLineApiAndEnqueuesNothing()
    {
        // 4. 名稱與圖檔都不過期時，不呼叫任何 LINE API、不入列任何任務
        var queue = new FakeProfileRefreshQueue();
        var (service, _, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(
                GroupStale: false,
                MemberStale: false,
                GroupNameStale: false,
                GroupPictureStale: false),
            queue: queue);

        await service.ProcessAsync(new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name), CancellationToken.None);

        Assert.Empty(_profileClient.GroupSummaryCalls);
        Assert.Empty(_profileClient.MemberProfileCalls);
        Assert.Empty(queue.Enqueued);
    }

    [Fact]
    public async Task ProcessAsync_NameApiFails_DoesNotEnqueuePictureTask()
    {
        // 5. 名稱 API 失敗時不入列圖檔階段任務
        var queue = new FakeProfileRefreshQueue();
        var (service, _, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(true, false, GroupNameStale: true),
            queue: queue);

        _profileClient.OnGetGroupSummary = _ => null;

        await service.ProcessAsync(new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name), CancellationToken.None);

        Assert.Single(_profileClient.GroupSummaryCalls);
        Assert.Empty(queue.Enqueued);
    }

    [Fact]
    public async Task ProcessAsync_PicturePhaseGroup_DownloadsPictureAndGetsMemberCount()
    {
        // 6. 圖檔階段：呼叫 DownloadPictureAsync 與 GetGroupMemberCountAsync，UpsertGroupAsync 收到的 GroupSummary 的 GroupName 為 null、圖檔位元組與 MemberCount 有值
        var (service, store, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(false, false, GroupPictureUrl: "https://example.com/pic.jpg"));

        var downloadedUrl = (string?)null;
        _profileClient.OnDownloadPicture = (url, _, _) =>
        {
            downloadedUrl = url;
            return ProfilePictureFetch.Downloaded([1, 2, 3], "image/jpeg");
        };
        _profileClient.OnGetGroupMemberCount = _ => 42;

        var task = new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Picture, "https://example.com/pic.jpg");
        await service.ProcessAsync(task, CancellationToken.None);

        Assert.Equal("https://example.com/pic.jpg", downloadedUrl);
        var (_, summary) = Assert.Single(store.UpsertedGroups);
        Assert.Null(summary.GroupName);
        Assert.Equal("https://example.com/pic.jpg", summary.PictureUrl);
        Assert.Equal(new byte[] { 1, 2, 3 }, summary.PictureBytes);
        Assert.Equal(42, summary.MemberCount);
    }

    [Fact]
    public async Task ProcessAsync_PicturePhaseMember_EmptyPictureUrl_SkipsDownloadAndUpsert()
    {
        // 7. 圖檔階段（成員）：PictureUrlHint 與 staleness 的網址都為空時，不呼叫 DownloadPictureAsync、不呼叫 upsert
        var (service, store, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(false, false, MemberPictureUrl: null));

        var downloadCalled = false;
        _profileClient.OnDownloadPicture = (_, _, _) =>
        {
            downloadCalled = true;
            return ProfilePictureFetch.NotAttempted;
        };

        var task = new ProfileRefreshTask("G1", "U1", ProfileRefreshPhase.Picture, PictureUrlHint: null);
        await service.ProcessAsync(task, CancellationToken.None);

        Assert.False(downloadCalled);
        Assert.Empty(store.UpsertedMembers);
    }

    [Fact]
    public async Task ProcessAsync_SuppressionKeys_DoNotInterfereBetweenPhases()
    {
        // 8. 抑制鍵不互相干擾：名稱階段成功（名稱鍵被抑制 5 分鐘）之後，緊接著送進來的 Phase = Picture 任務仍然會被處理（不被名稱鍵的抑制擋掉）
        var queue = new FakeProfileRefreshQueue();
        var (service, store, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(
                GroupStale: true,
                MemberStale: false,
                GroupNameStale: true,
                GroupPictureStale: true,
                GroupPictureUrl: "https://example.com/pic.jpg"),
            queue: queue);

        _profileClient.OnGetGroupSummary = id => new GroupSummary(id, "Group Alpha", "https://example.com/pic.jpg");
        var downloadCalled = false;
        _profileClient.OnDownloadPicture = (_, _, _) =>
        {
            downloadCalled = true;
            return ProfilePictureFetch.Downloaded([1, 2, 3], "image/jpeg");
        };

        // 1. 執行名稱階段：成功後名稱鍵被抑制 5 分鐘
        await service.ProcessAsync(new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name), CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);
        Assert.Single(store.UpsertedGroups);

        // 再次送名稱階段任務：應被抑制跳過，不打 API、不 upsert
        await service.ProcessAsync(new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name), CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);
        Assert.Single(store.UpsertedGroups);

        // 2. 緊接著送進來的 Phase = Picture 任務仍然會被處理（不被名稱鍵抑制擋掉）
        await service.ProcessAsync(new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Picture, "https://example.com/pic.jpg"), CancellationToken.None);
        Assert.True(downloadCalled);
        Assert.Equal(2, store.UpsertedGroups.Count);
    }

    [Fact]
    public async Task ProcessAsync_ConsecutiveTransientFailures_FollowsGraduatedBackoffSequence()
    {
        // 退避序列：同一個鍵連續四次暫時性失敗，冷卻依序是 10 秒、30 秒、2 分鐘、FailureRetryAfter。
        _profileClient.OnGetGroupSummary = _ => throw new HttpRequestException("transient error");
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7),
            FailureRetryAfter = TimeSpan.FromMinutes(10)
        });

        var task = new ProfileRefreshTask("G1", null);

        // 第 1 次失敗：冷卻 10 秒
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);

        _time.Advance(TimeSpan.FromSeconds(9));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls); // 冷卻未到期被跳過

        _time.Advance(TimeSpan.FromSeconds(2)); // 累計 11 秒，冷卻已過

        // 第 2 次失敗：冷卻 30 秒
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(2, _profileClient.GroupSummaryCalls.Count);

        _time.Advance(TimeSpan.FromSeconds(29));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(2, _profileClient.GroupSummaryCalls.Count); // 冷卻未到期被跳過

        _time.Advance(TimeSpan.FromSeconds(2)); // 累計 31 秒，冷卻已過

        // 第 3 次失敗：冷卻 2 分鐘
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(3, _profileClient.GroupSummaryCalls.Count);

        _time.Advance(TimeSpan.FromMinutes(1).Add(TimeSpan.FromSeconds(59)));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(3, _profileClient.GroupSummaryCalls.Count); // 冷卻未到期被跳過

        _time.Advance(TimeSpan.FromSeconds(2)); // 累計 2 分 01 秒，冷卻已過

        // 第 4 次失敗：冷卻 FailureRetryAfter（10 分鐘）
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(4, _profileClient.GroupSummaryCalls.Count);

        _time.Advance(TimeSpan.FromMinutes(9).Add(TimeSpan.FromSeconds(59)));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(4, _profileClient.GroupSummaryCalls.Count); // 冷卻未到期被跳過

        _time.Advance(TimeSpan.FromSeconds(2)); // 累計 10 分 01 秒，冷卻已過
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(5, _profileClient.GroupSummaryCalls.Count);
    }

    [Fact]
    public async Task ProcessAsync_SuccessAfterFailures_ResetsConsecutiveFailureCount()
    {
        // 成功歸零：失敗兩次後成功一次，再失敗時冷卻回到 10 秒（不是 2 分鐘）。
        var fail = true;
        _profileClient.OnGetGroupSummary = id => fail
            ? throw new HttpRequestException("transient error")
            : new GroupSummary(id, "SuccessGroup", null);

        var (service, _) = CreateServiceWithFakeStore(
            options: new ProfileCacheOptions
            {
                RefreshAfter = TimeSpan.FromDays(7),
                FailureRetryAfter = TimeSpan.FromMinutes(10)
            },
            stalenessToReturn: new ProfileStaleness(true, false, GroupNameStale: true));

        var task = new ProfileRefreshTask("G1", null);

        // 第 1 次失敗（冷卻 10 秒）
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);

        _time.Advance(TimeSpan.FromSeconds(11));

        // 第 2 次失敗（冷卻 30 秒）
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(2, _profileClient.GroupSummaryCalls.Count);

        _time.Advance(TimeSpan.FromSeconds(31));

        // 成功一次（成功歸零，名稱鍵進入 5 分鐘抑制）
        fail = false;
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(3, _profileClient.GroupSummaryCalls.Count);

        // 推進時間超過 5 分鐘抑制期
        _time.Advance(TimeSpan.FromMinutes(6));

        // 再次失敗：冷卻應回到第 1 檔（10 秒），而非第 3 檔（2 分鐘）
        fail = true;
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(4, _profileClient.GroupSummaryCalls.Count);

        // 9 秒後應仍在冷卻中
        _time.Advance(TimeSpan.FromSeconds(9));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(4, _profileClient.GroupSummaryCalls.Count);

        // 11 秒後冷卻結束，可再重打
        _time.Advance(TimeSpan.FromSeconds(2));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(5, _profileClient.GroupSummaryCalls.Count);
    }

    [Fact]
    public async Task ProcessAsync_404SummaryNull_UsesLongestCooldownDirectly()
    {
        // 404 走最長檔：summary is null 的路徑第一次就冷卻 FailureRetryAfter，不是 10 秒。
        _profileClient.OnGetGroupSummary = _ => null;
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7),
            FailureRetryAfter = TimeSpan.FromMinutes(10)
        });

        var task = new ProfileRefreshTask("G1", null);

        // 第 1 次遇 404
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);

        // 若走漸進退避第 1 檔（10 秒），此時 15 秒應該過期重試；但 404 直接走 FailureRetryAfter，此時應仍被抑制
        _time.Advance(TimeSpan.FromSeconds(15));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);

        // 超過 2 分鐘（第 3 檔）也仍在冷卻中
        _time.Advance(TimeSpan.FromMinutes(3));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);

        // 超過 10 分鐘（FailureRetryAfter）後才解除冷卻重打
        _time.Advance(TimeSpan.FromMinutes(7).Add(TimeSpan.FromSeconds(1)));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(2, _profileClient.GroupSummaryCalls.Count);
    }

    [Fact]
    public async Task ProcessAsync_404DoesNotCountTowardsConsecutiveFailures()
    {
        // 404 不計入連續失敗：一次 404 之後的第一次暫時性失敗，冷卻是 10 秒。
        var is404 = true;
        _profileClient.OnGetGroupSummary = _ => is404
            ? null
            : throw new HttpRequestException("transient error");

        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7),
            FailureRetryAfter = TimeSpan.FromMinutes(10)
        });

        var task = new ProfileRefreshTask("G1", null);

        // 1. 遭遇 404，冷卻 FailureRetryAfter（10 分鐘），且不計入連續失敗次數
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Single(_profileClient.GroupSummaryCalls);

        // 推進時間超過 10 分鐘冷卻
        _time.Advance(TimeSpan.FromMinutes(10).Add(TimeSpan.FromSeconds(1)));

        // 2. 第一次暫時性失敗
        is404 = false;
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(2, _profileClient.GroupSummaryCalls.Count);

        // 若 404 被計入，此時為第 2 次失敗（冷卻 30 秒）；若未被計入，則為第 1 次失敗（冷卻 10 秒）
        _time.Advance(TimeSpan.FromSeconds(9));
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(2, _profileClient.GroupSummaryCalls.Count); // 9 秒仍在冷卻中

        _time.Advance(TimeSpan.FromSeconds(2)); // 累計 11 秒，冷卻到期
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Equal(3, _profileClient.GroupSummaryCalls.Count); // 證明冷卻為 10 秒，未計入 404
    }

    [Fact]
    public async Task ProcessAsync_Tier1Failure_AutomaticallyRequeuesTaskAfterDelay()
    {
        // 自動重試發生：暫時性失敗（第 1 檔）後把時間推進超過 10 秒，任務自動回到佇列（不需要外部再入列）。
        var queue = new FakeProfileRefreshQueue();
        _profileClient.OnGetGroupSummary = _ => throw new HttpRequestException("transient error");
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7),
            FailureRetryAfter = TimeSpan.FromMinutes(10)
        }, queue);

        var task = new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name);
        await service.ProcessAsync(task, CancellationToken.None);

        // 剛失敗時佇列中尚無自動重試任務
        Assert.Empty(queue.Enqueued);

        // 推進 9 秒（未滿 10 秒）
        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.Empty(queue.Enqueued);

        // 推進超過 10 秒，第 1 檔自動重試排程觸發，任務自動回佇列
        _time.Advance(TimeSpan.FromSeconds(2));
        var reattempt = Assert.Single(queue.Enqueued);
        Assert.Equal("G1", reattempt.GroupId);
        Assert.Null(reattempt.UserId);
        Assert.Equal(ProfileRefreshPhase.Name, reattempt.Phase);
    }

    [Fact]
    public async Task ProcessAsync_Tier4Failure_DoesNotAutomaticallyRequeue()
    {
        // 第四檔不自動重試：連續失敗四次後推進時間超過 FailureRetryAfter，佇列沒有自動出現該任務。
        var queue = new FakeProfileRefreshQueue();
        _profileClient.OnGetGroupSummary = _ => throw new HttpRequestException("transient error");
        var service = CreateService(new ProfileCacheOptions
        {
            RefreshAfter = TimeSpan.FromDays(7),
            FailureRetryAfter = TimeSpan.FromMinutes(10)
        }, queue);

        var task = new ProfileRefreshTask("G1", null, ProfileRefreshPhase.Name);

        // 第 1 次失敗 -> 推進 11 秒，自動重試入列
        await service.ProcessAsync(task, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(11));
        Assert.Single(queue.Enqueued);
        queue.Enqueued.Clear();

        // 第 2 次失敗 -> 推進 31 秒，自動重試入列
        await service.ProcessAsync(task, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Single(queue.Enqueued);
        queue.Enqueued.Clear();

        // 第 3 次失敗 -> 推進 121 秒，自動重試入列
        await service.ProcessAsync(task, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(121));
        Assert.Single(queue.Enqueued);
        queue.Enqueued.Clear();

        // 第 4 次失敗 -> 進入第 4 檔（FailureRetryAfter）
        await service.ProcessAsync(task, CancellationToken.None);
        Assert.Empty(queue.Enqueued);

        // 推進超過 FailureRetryAfter（10 分鐘）
        _time.Advance(TimeSpan.FromMinutes(11));
        // 第 4 檔不自動重試，佇列維持空白
        Assert.Empty(queue.Enqueued);
    }

    [Fact]
    public async Task ProcessAsync_SameKeySimultaneousExecution_DeduplicatesInFlight()
    {
        // 在途去重：同一個鍵的兩筆任務同時處理時，只有一筆真的執行（第二筆被跳過）。
        var startedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _profileClient.OnGetGroupSummary = id =>
        {
            startedTcs.TrySetResult(true);
            resumeTcs.Task.GetAwaiter().GetResult();
            return new GroupSummary(id, "Alpha", null);
        };

        var (service, store, _) = CreateServiceWithFakeStoreAndQueue(
            stalenessToReturn: new ProfileStaleness(true, false, GroupNameStale: true));

        var task = new ProfileRefreshTask("G1", null);

        // 任務 1 在背景啟動並卡在 OnGetGroupSummary
        var task1 = Task.Run(async () => await service.ProcessAsync(task, CancellationToken.None));
        await startedTcs.Task;

        // 任務 2 在任務 1 仍在處理中時進入，應被在途去重跳過
        await service.ProcessAsync(task, CancellationToken.None);

        // 釋放任務 1 讓它完成
        resumeTcs.SetResult(true);
        await task1;

        // 驗證 LINE API 只有任務 1 真正呼叫，第二筆被在途去重跳過
        Assert.Single(_profileClient.GroupSummaryCalls);
        Assert.Single(store.UpsertedGroups);
    }

    [Fact]
    public async Task ExecuteAsync_MaxConcurrency3_ProcessesThreeDifferentTasksConcurrently()
    {
        // 並行度生效：MaxConcurrency 設 3、佇列放入三筆不同鍵的任務，三筆能同時在處理中。
        // 這條必須用真實的 ProfileRefreshQueue 跑 StartAsync／StopAsync，不能只呼叫 ProcessAsync。
        var enteredCount = 0;
        var maxConcurrentObserved = 0;
        var lockObj = new object();
        var allThreeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorkers = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var currentActive = 0;
        _profileClient.OnGetGroupSummary = id =>
        {
            lock (lockObj)
            {
                currentActive++;
                if (currentActive > maxConcurrentObserved)
                {
                    maxConcurrentObserved = currentActive;
                }
                enteredCount++;
                if (enteredCount == 3)
                {
                    allThreeEntered.TrySetResult(true);
                }
            }

            releaseWorkers.Task.GetAwaiter().GetResult();

            lock (lockObj)
            {
                currentActive--;
            }

            return new GroupSummary(id, "Group " + id, null);
        };

        var queue = new ProfileRefreshQueue();
        var (service, _, _) = CreateServiceWithFakeStoreAndQueue(
            options: new ProfileCacheOptions { MaxConcurrency = 3, RefreshAfter = TimeSpan.FromDays(7) },
            stalenessToReturn: new ProfileStaleness(true, false, GroupNameStale: true),
            queue: queue);

        queue.Enqueue(new ProfileRefreshTask("G1", null));
        queue.Enqueue(new ProfileRefreshTask("G2", null));
        queue.Enqueue(new ProfileRefreshTask("G3", null));

        await service.StartAsync(CancellationToken.None);

        var completed = await Task.WhenAny(allThreeEntered.Task, Task.Delay(5000));
        Assert.Same(allThreeEntered.Task, completed);
        Assert.Equal(3, maxConcurrentObserved);

        releaseWorkers.SetResult(true);

        await service.StopAsync(CancellationToken.None);
        Assert.Equal(3, enteredCount);
    }

    [Fact]
    public async Task ExecuteAsync_MaxConcurrencyBelowOne_ClampsToOneAndLogsWarning()
    {
        // 並行度夾值：設 0 夾成 1 並記一則 Warning
        var logger = new CapturingLogger();
        var queue = new ProfileRefreshQueue();
        var service = CreateService(
            options: new ProfileCacheOptions { MaxConcurrency = 0 },
            queue: queue,
            logger: logger);

        await service.StartAsync(CancellationToken.None);
        await logger.WaitForWarningAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("MaxConcurrency", warning);
        Assert.Contains("0", warning);
        Assert.Contains("1", warning);
    }

    [Fact]
    public async Task ExecuteAsync_MaxConcurrencyAboveTen_ClampsToTenAndLogsWarning()
    {
        // 並行度夾值：設 99 夾成 10 並記一則 Warning
        var logger = new CapturingLogger();
        var queue = new ProfileRefreshQueue();
        var service = CreateService(
            options: new ProfileCacheOptions { MaxConcurrency = 99 },
            queue: queue,
            logger: logger);

        await service.StartAsync(CancellationToken.None);
        await logger.WaitForWarningAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("MaxConcurrency", warning);
        Assert.Contains("99", warning);
        Assert.Contains("10", warning);
    }
}
