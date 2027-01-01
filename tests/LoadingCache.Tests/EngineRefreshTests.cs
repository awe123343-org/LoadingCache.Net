using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class EngineRefreshTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Test]
    public void RefreshRequiresAFixedLoaderPersonality()
    {
        Action sync = () =>
            CacheBuilder
                .Create<int, string>(4)
                .MaxConcurrentLoads(2)
                .RefreshAfterWrite(TimeSpan.FromSeconds(1))
                .Build();
        Action async = () =>
            CacheBuilder
                .Create<int, string>(4)
                .MaxConcurrentLoads(2)
                .RefreshAfterWrite(TimeSpan.FromSeconds(1))
                .BuildAsync();
        sync.Should().ThrowExactly<InvalidOperationException>();
        async.Should().ThrowExactly<InvalidOperationException>();
    }

    [Test]
    public async Task FreshSnapshotTracksTheEarlierOfTwoMutableDeadlines()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var entered = NewSignal();
        var release = NewSignal<string>();
        var loader = new TestLoader(
            (_, _) => Task.FromResult("cold"),
            (_, _, _) =>
            {
                entered.TrySetResult(true);
                return release.Task;
            }
        );
        await using var cache = CacheBuilder
            .Create<int, string>(8)
            .ExpireAfterWrite(TimeSpan.FromSeconds(10))
            .RefreshAfterWrite(TimeSpan.FromSeconds(8))
            .RecordStatistics()
            .TimeProvider(clock)
            .BuildAsyncLoading(loader);
        cache.Put(1, "first");
        var refresh = cache.Policy.RefreshAfterWrite!;
        var ttl = cache.Policy.ExpireAfterWrite!;
        clock.Advance(TimeSpan.FromSeconds(3));
        refresh.SetDuration(TimeSpan.FromSeconds(3));
        ttl.SetDuration(TimeSpan.FromSeconds(20));
        try
        {
            (await cache.GetAsync(1)).Should().Be("first");
            await entered.Task.WaitAsync(Watchdog);
            Task<string> joined = cache.RefreshAsync(1).AsTask();
            release.SetResult("refreshed");
            (await joined.WaitAsync(Watchdog)).Should().Be("refreshed");
        }
        finally
        {
            release.TrySetResult("refreshed");
        }

        refresh.SetDuration(TimeSpan.FromSeconds(15));
        clock.Advance(TimeSpan.FromSeconds(4));
        (await cache.GetAsync(1)).Should().Be("refreshed");
        cache.Statistics.RefreshAttempts.Should().Be(1);
        ttl.SetDuration(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(1));
        cache.TryGet(1, out _).Should().BeFalse();
        (await cache.GetAsync(1)).Should().Be("cold");
        cache.Statistics.RefreshAttempts.Should().Be(1);
    }

    [Test]
    public async Task FailedExplicitRefreshCountsBackoffBeforeTheAutomaticDeadline()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var loader = new TestLoader(
            (_, _) => Task.FromResult("cold"),
            (_, _, _) => Task.FromException<string>(new InvalidOperationException("reload"))
        );
        await using var cache = CacheBuilder
            .Create<int, string>(8)
            .RefreshAfterWrite(TimeSpan.FromMinutes(1))
            .RefreshFailureBackoff(TimeSpan.FromSeconds(5))
            .RecordStatistics()
            .TimeProvider(clock)
            .BuildAsyncLoading(loader);
        cache.Put(1, "first");
        Func<Task> refresh = () => cache.RefreshAsync(1).AsTask();
        await refresh.Should().ThrowExactlyAsync<InvalidOperationException>();
        (await cache.GetAsync(1)).Should().Be("first");
        cache.Statistics.RefreshBackoff.Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(5));
        (await cache.GetAsync(1)).Should().Be("first");
        cache.Statistics.RefreshBackoff.Should().Be(1);
        cache.Statistics.RefreshAttempts.Should().Be(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AReplacementResetsRefreshBackoffAndKeepsSeparateTaskViews(bool bulk)
    {
        var clock = new FakeTimeProvider();
        await using var cache = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 1024,
                SupportsBulkLoading = bulk,
                ExpireAfterWrite = TimeSpan.FromSeconds(10),
                RefreshAfterWrite = TimeSpan.FromSeconds(4),
                RefreshFailureBackoff = TimeSpan.FromMinutes(1),
                TimeProvider = clock,
                RecordStatistics = true,
            }
        );
        static Task<string> Cold(int key, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected cold load");
        cache.Put(1, "old");
        cache.CleanUp();
        cache.TryGetTask(1, out var old).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(7));
        Func<Task> fail = () =>
            cache
                .RefreshAsync(1, Cold, static (_, _, _) =>
                    Task.FromException<string>(new InvalidOperationException("failed"))
                )
                .AsTask();
        await fail.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("failed");
        cache.Put(1, "new");
        cache.TryGetTask(1, out var replacement).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(3));
        cache.CleanUp();

        var started = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var backend = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<string> Reload(int key, string previous, CancellationToken token)
        {
            started.TrySetResult(previous);
            return backend.Task;
        }
        try
        {
            (await cache.GetAsync(1, Cold, Reload)).Should().Be("new");
            cache.GetStatistics().RefreshAttempts.Should().Be(1);
            clock.Advance(TimeSpan.FromSeconds(1));
            (await cache.GetAsync(1, Cold, Reload)).Should().Be("new");
            (await started.Task.WaitAsync(Watchdog)).Should().Be("new");
            cache.TryGetTask(1, out var during).Should().BeTrue();
            during.Should().BeSameAs(replacement);
            Task<string> joined = cache.RefreshAsync(1, Cold, Reload).AsTask();
            backend.SetResult("fresh");
            (await joined.WaitAsync(Watchdog)).Should().Be("fresh");
        }
        finally
        {
            backend.TrySetResult("fresh");
        }

        clock.Advance(TimeSpan.FromSeconds(6));
        cache.CleanUp();
        cache.TryGetTask(1, out var refreshed).Should().BeTrue();
        cache.TryGetTask(1, out var repeated).Should().BeTrue();
        refreshed.Should().BeSameAs(repeated);
        (await old!).Should().Be("old");
        (await replacement!).Should().Be("new");
        (await refreshed!).Should().Be("fresh");
        cache.GetStatistics().RefreshBackoff.Should().Be(0);
        clock.Advance(TimeSpan.FromSeconds(4));
        cache.CleanUp();
        cache.TryGetTask(1, out _).Should().BeFalse();
        cache.AssertInvariants();
    }

    [Test]
    public async Task AutomaticRefreshReturnsFreshOldValueAndCoalesces()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var reloadEntered = NewSignal();
        var releaseReload = NewSignal<string>();
        var loads = new System.Runtime.CompilerServices.StrongBox<int>();
        var reloads = new System.Runtime.CompilerServices.StrongBox<int>();
        var loader = new TestLoader(
            (key, _) =>
            {
                Interlocked.Increment(ref loads.Value);
                return Task.FromResult($"v{key}");
            },
            (_, _, _) =>
            {
                Interlocked.Increment(ref reloads.Value);
                reloadEntered.TrySetResult(true);
                return releaseReload.Task;
            }
        );
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .ExpireAfterWrite(TimeSpan.FromSeconds(10))
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .BuildAsyncLoading(loader);
        (await cache.GetAsync(1)).Should().Be("v1");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await cache.GetAsync(1)).Should().Be("v1");
        (await cache.GetAsync(1)).Should().Be("v1");
        await reloadEntered.Task.WaitAsync(Watchdog);
        Volatile.Read(ref reloads.Value).Should().Be(1);
        Task<string> joinedRefresh = cache.RefreshAsync(1).AsTask();
        releaseReload.SetResult("v2");
        (await joinedRefresh.WaitAsync(Watchdog)).Should().Be("v2");
        Volatile.Read(ref loads.Value).Should().Be(1);
    }

    [Test]
    public async Task TryGetDoesNotTriggerAutomaticRefresh()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var reloads = new System.Runtime.CompilerServices.StrongBox<int>();
        var loader = new TestLoader(
            (_, _) => Task.FromResult("old"),
            (_, _, _) =>
            {
                Interlocked.Increment(ref reloads.Value);
                return Task.FromResult("new");
            }
        );
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .BuildAsyncLoading(loader);
        (await cache.GetAsync(1)).Should().Be("old");
        clock.Advance(TimeSpan.FromSeconds(1));
        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("old");
        Volatile.Read(ref reloads.Value).Should().Be(0);
    }

    [Test]
    public async Task HardExpiredValueJoinsAnOngoingRefresh()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var reloadEntered = NewSignal();
        var releaseReload = NewSignal<string>();
        var loads = new System.Runtime.CompilerServices.StrongBox<int>();
        var reloads = new System.Runtime.CompilerServices.StrongBox<int>();
        var loader = new TestLoader(
            (_, _) =>
            {
                Interlocked.Increment(ref loads.Value);
                return Task.FromResult("old");
            },
            (_, _, _) =>
            {
                Interlocked.Increment(ref reloads.Value);
                reloadEntered.TrySetResult(true);
                return releaseReload.Task;
            }
        );
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .ExpireAfterWrite(TimeSpan.FromSeconds(2))
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .BuildAsyncLoading(loader);
        (await cache.GetAsync(1)).Should().Be("old");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await cache.GetAsync(1)).Should().Be("old");
        await reloadEntered.Task.WaitAsync(Watchdog);
        clock.Advance(TimeSpan.FromSeconds(1));
        Task<string> joined = cache.GetAsync(1).AsTask();
        joined.IsCompleted.Should().BeFalse();
        releaseReload.SetResult("new");
        (await joined.WaitAsync(Watchdog)).Should().Be("new");
        Volatile.Read(ref loads.Value).Should().Be(1);
        Volatile.Read(ref reloads.Value).Should().Be(1);
    }

    [Test]
    public async Task FailedAutomaticRefreshKeepsValueAndHonorsBackoff()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var reloads = new System.Runtime.CompilerServices.StrongBox<int>();
        var firstReloadEntered = NewSignal();
        var secondReloadEntered = NewSignal();
        var firstFailure = NewSignal<string>();
        var loader = new TestLoader(
            (_, _) => Task.FromResult("old"),
            (_, _, _) =>
            {
                int call = Interlocked.Increment(ref reloads.Value);
                (call == 1 ? firstReloadEntered : secondReloadEntered).TrySetResult(true);
                return call == 1
                    ? firstFailure.Task
                    : Task.FromException<string>(new InvalidOperationException("reload"));
            }
        );
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .RefreshFailureBackoff(TimeSpan.FromSeconds(5))
            .TimeProvider(clock)
            .BuildAsyncLoading(loader);
        (await cache.GetAsync(1)).Should().Be("old");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await cache.GetAsync(1)).Should().Be("old");
        await firstReloadEntered.Task.WaitAsync(Watchdog);
        Task<string> joinedRefresh = cache.RefreshAsync(1).AsTask();
        Volatile.Read(ref reloads.Value).Should().Be(1);
        firstFailure.SetException(new InvalidOperationException("reload"));
        await FluentActions
            .Awaiting(() => joinedRefresh)
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>();
        (await cache.GetAsync(1)).Should().Be("old");
        Volatile.Read(ref reloads.Value).Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(5));
        (await cache.GetAsync(1)).Should().Be("old");
        await secondReloadEntered.Task.WaitAsync(Watchdog);
    }

    [Test]
    public async Task SetFencesARefreshingCompletion()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var reloadEntered = NewSignal();
        var releaseReload = NewSignal<string>();
        var reloadCompleted = NewSignal();
        var loader = new TestLoader(
            (_, _) => Task.FromResult("old"),
            (_, _, _) =>
            {
                reloadEntered.TrySetResult(true);
                return CompleteAndSignal(releaseReload.Task, reloadCompleted);
            }
        );
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .BuildAsyncLoading(loader);
        (await cache.GetAsync(1)).Should().Be("old");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await cache.GetAsync(1)).Should().Be("old");
        await reloadEntered.Task.WaitAsync(Watchdog);
        Task<string> joinedRefresh = cache.RefreshAsync(1).AsTask();
        cache.Put(1, "set");
        releaseReload.SetResult("late");
        await reloadCompleted.Task.WaitAsync(Watchdog);
        await joinedRefresh.WaitAsync(Watchdog);
        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("set");
    }

    [Test]
    public async Task ExplicitRefreshSameKeyFailsFastInsideItsLoadChain()
    {
        var loader = new SameKeyRefreshLoader();
        await using var cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .BuildAsyncLoading(loader.LoadAsync);
        loader.Cache = cache;
        await cache
            .Awaiting(static current => current.GetAsync(1).AsTask())
            .Should()
            .ThrowExactlyAsync<LoadingCacheReentrancyException>();
    }

    [Test]
    public async Task ExplicitRefreshKToJToKCycleFailsFast()
    {
        var loader = new CyclicRefreshLoader();
        await using var cache = CacheBuilder
            .Create<string, int>(4)
            .MaxConcurrentLoads(4)
            .BuildAsyncLoading(loader.LoadAsync);
        loader.Cache = cache;
        await cache
            .Awaiting(static current => current.GetAsync("K").AsTask())
            .Should()
            .ThrowExactlyAsync<LoadingCacheReentrancyException>();
    }

    [Test]
    public void SynchronousRefreshSameKeyFailsFastInsideItsLoadChain()
    {
        var loader = new SyncReentrantRefreshLoader();
        using var cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .BuildLoading(loader.Load);
        loader.Cache = cache;
        cache
            .Invoking(static current => current.Get(1))
            .Should()
            .ThrowExactly<LoadingCacheReentrancyException>();
    }

    private sealed class SameKeyRefreshLoader
    {
        internal IAsyncLoadingCache<int, string> Cache { private get; set; } = null!;

        internal async Task<string> LoadAsync(int key, CancellationToken cancellationToken) =>
            await Cache.RefreshAsync(key, cancellationToken).ConfigureAwait(false);
    }

    private sealed class CyclicRefreshLoader
    {
        internal IAsyncLoadingCache<string, int> Cache { private get; set; } = null!;

        internal async Task<int> LoadAsync(string key, CancellationToken cancellationToken) =>
            await Cache
                .RefreshAsync(key == "K" ? "J" : "K", CancellationToken.None)
                .ConfigureAwait(false);
    }

    private sealed class SyncReentrantRefreshLoader
    {
        internal ILoadingCache<int, string> Cache { private get; set; } = null!;

        internal string Load(int key) => Cache.RefreshAsync(key).GetAwaiter().GetResult();
    }

    [Test]
    public async Task SynchronousRefreshUsesAnAsyncMirrorForTheSharedSyncFlight()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var loader = new SyncTestLoader(
            () => "old",
            () =>
            {
                entered.TrySetResult(true);
                release.Task.GetAwaiter().GetResult();
                return "new";
            }
        );
        using ILoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .BuildLoading(loader);
        cache.Get(1).Should().Be("old");
        Task<string> refresh = cache.RefreshAsync(1);
        await entered.Task.WaitAsync(Watchdog);
        refresh.IsCompleted.Should().BeFalse();
        release.TrySetResult(true);
        (await refresh.WaitAsync(Watchdog)).Should().Be("new");
    }

    private static async Task<string> CompleteAndSignal(
        Task<string> source,
        TaskCompletionSource<bool> completed
    )
    {
        string value = await source.ConfigureAwait(false);
        completed.TrySetResult(true);
        return value;
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> NewSignal<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class TestLoader : IAsyncCacheLoader<int, string>
    {
        private readonly Func<int, CancellationToken, Task<string>> _load;
        private readonly Func<int, string, CancellationToken, Task<string>> _reload;

        internal TestLoader(
            Func<int, CancellationToken, Task<string>> load,
            Func<int, string, CancellationToken, Task<string>> reload
        )
        {
            _load = load;
            _reload = reload;
        }

        public Task<string> LoadAsync(int key, CancellationToken cancellationToken) =>
            _load(key, cancellationToken);

        public Task<string> ReloadAsync(
            int key,
            string oldValue,
            CancellationToken cancellationToken
        ) => _reload(key, oldValue, cancellationToken);
    }

    private sealed class SyncTestLoader : ISyncCacheLoader<int, string>
    {
        private readonly Func<string> _load;
        private readonly Func<string> _reload;

        internal SyncTestLoader(Func<string> load, Func<string> reload)
        {
            _load = load;
            _reload = reload;
        }

        public string Load(int key) => _load();

        public string Reload(int key, string oldValue) => _reload();
    }
}
