using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class FixedWritePublicationTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReaderWatchdog = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TimeToLive = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FixedReplacementCanFinishWhileACollidingKeyPublishes(bool access)
    {
        await using var publication = new BlockingTestHook(Watchdog);
        int writes = 0;
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumResidentCount = 1024,
                MaximumWeight = 2048,
                Weigher = static (_, _) => 2,
                Comparer = EqualityComparer<int>.Create(static (a, b) => a == b, static _ => 0),
                ExpireAfterWrite = access ? null : TimeSpan.FromHours(1),
                ExpireAfterAccess = access ? TimeSpan.FromHours(1) : null,
                SupportsRefresh = true,
                RecordStatistics = true,
                TestHooks = new()
                {
                    BeforeEntryPublicationCommit = _ =>
                    {
                        if (Interlocked.Increment(ref writes) == 2)
                            publication.Invoke();
                    },
                },
            }
        );
        await using var cache = CreateCache(engine, "initial", "refreshed");
        cache.Put(1, "initial");
        cache.CleanUp();
        cache.TryGetTask(1, out var initial).Should().BeTrue();
        var insert = Task.Run(() => cache.Put(2, "other"));
        Task update = Task.CompletedTask;
        try
        {
            await publication.Entered.WaitAsync(Watchdog);
            update = Task.Run(() => cache.Put(1, "replacement"));
            await update.WaitAsync(Watchdog);
            publication.Returned.IsCompleted.Should().BeFalse();
        }
        finally
        {
            publication.Release();
            await Task.WhenAll(insert, update).WaitAsync(Watchdog);
        }

        publication.TimedOut.Should().BeFalse();
        cache.TryGetTask(1, out var current).Should().BeTrue();
        (await current!).Should().Be("replacement");
        (await initial!).Should().Be("initial");
        cache.TryGet(2, out var other).Should().BeTrue();
        other.Should().Be("other");
        cache.CleanUp();
        cache.Statistics.ReplacedRemovals.Should().Be(1);
        cache.Statistics.ExpiredRemovals.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FixedPutRetriesWhenItsProbeSpansAReplacement(bool clear)
    {
        await using var probe = new BlockingTestHook(Watchdog);
        int armed = 0;
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 1024,
                Comparer = EqualityComparer<int>.Create(
                    (left, right) =>
                    {
                        if (Interlocked.Exchange(ref armed, 0) == 1)
                            probe.Invoke();
                        return left == right;
                    },
                    static key => key
                ),
                ExpireAfterWrite = TimeSpan.FromHours(1),
                ExpireAfterAccess = TimeSpan.FromHours(1),
                RecordStatistics = true,
            }
        );
        await using var cache = CreateCache(engine, "initial", "refreshed");
        cache.Put(1, "initial");
        Interlocked.Exchange(ref armed, 1);
        var update = Task.Run(() => cache.Put(1, "final"));
        try
        {
            await probe.Entered.WaitAsync(Watchdog);
            if (clear)
                cache.Clear();
            else
                cache.Invalidate(1).Should().BeTrue();
            cache.Put(1, "intermediate");
            cache.TryGetTask(1, out var previous).Should().BeTrue();
            (await previous!).Should().Be("intermediate");
        }
        finally
        {
            probe.Release();
            await update.WaitAsync(Watchdog);
        }
        probe.TimedOut.Should().BeFalse();
        cache.TryGetTask(1, out var current).Should().BeTrue();
        (await current!).Should().Be("final");
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(1);
        cache.Statistics.ReplacedRemovals.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AReadAcrossRefreshAndPutCannotReuseTheOriginalDeadline(bool access)
    {
        await using var timestamp = new BlockingTestHook(Watchdog);
        var clock = new ReaderGatedTimeProvider(timestamp);
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumResidentCount = 1024,
                MaximumWeight = 2048,
                Weigher = static (_, _) => 2,
                ExpireAfterWrite = access ? null : TimeToLive,
                ExpireAfterAccess = access ? TimeToLive : null,
                TimeProvider = clock,
            }
        );
        await using var cache = CreateCache(engine, "initial", "refreshed");
        cache.Put(1, "initial");
        cache.TryGetTask(1, out var initial).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(7));
        var read = Task.Run(() =>
            clock.ReadAtNextTimestamp(() => cache.TryGet(1, out var value) ? value : null)
        );
        try
        {
            // The reader has captured the original value and a null marker.
            await timestamp.Entered.WaitAsync(Watchdog);
            (await cache.RefreshAsync(1).AsTask().WaitAsync(Watchdog)).Should().Be("refreshed");
            cache.TryGetTask(1, out var refreshed).Should().BeTrue();
            clock.Advance(TimeSpan.FromSeconds(1));
            cache.Put(1, "last");
            cache.TryGetTask(1, out var last).Should().BeTrue();
            (await initial!).Should().Be("initial");
            (await refreshed!).Should().Be("refreshed");
            (await last!).Should().Be("last");
            // The marker is null again. Only the original deadline has passed.
            clock.Advance(TimeSpan.FromSeconds(3));
        }
        finally
        {
            timestamp.Release();
        }

        (await read.WaitAsync(Watchdog)).Should().Be("last");
        clock.Advance(TimeSpan.FromSeconds(7));
        engine.Policy.TryGetQuietly(1, out _).Should().Be(access);
        clock.Advance(TimeSpan.FromSeconds(3));
        cache.TryGet(1, out _).Should().BeFalse();
        engine.CleanUp();
        engine.AssertInvariants();
    }

    [Test]
    [MatrixDataSource]
    public async Task RenewalFencesTheOldReadTaskAndTimer(
        [Matrix("write", "access", "both")] string expiration,
        [Matrix(false, true)] bool supportsRefresh
    )
    {
        await using var timestamp = new BlockingTestHook(Watchdog);
        var clock = new ReaderGatedTimeProvider(timestamp);
        var removed = new TaskCompletionSource<RemovalNotification<int, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 4,
                SupportsRefresh = supportsRefresh,
                ExpireAfterWrite = expiration is "write" or "both" ? TimeToLive : null,
                ExpireAfterAccess = expiration is "access" or "both" ? TimeToLive : null,
                TimeProvider = clock,
                RecordStatistics = true,
                RemovalListener = notification => removed.TrySetResult(notification),
            }
        );
        engine.Put(1, "old");
        engine.CleanUp();
        engine.TryGetTask(1, out var original).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(8));
        var read = Task.Run(() =>
            clock.ReadAtNextTimestamp(() => engine.TryGet(1, out var value) ? value : null)
        );
        try
        {
            await timestamp.Entered.WaitAsync(Watchdog);
            engine.Put(1, "new");
            engine.TryGetTask(1, out var current).Should().BeTrue();
            (await original!).Should().Be("old");
            (await current!).Should().Be("new");
            (await removed.Task.WaitAsync(Watchdog))
                .Should()
                .Be(new RemovalNotification<int, string>(1, "old", RemovalCause.Replaced, 1));
            // The old timer is due and the paused read has the old value.
            clock.Advance(TimeSpan.FromSeconds(3));
            engine.CleanUp();
        }
        finally
        {
            timestamp.Release();
            await read.WaitAsync(Watchdog);
        }
        (await read).Should().Be("new");
        engine.GetStatistics().ReplacedRemovals.Should().Be(1);
        engine.GetStatistics().ExpiredRemovals.Should().Be(0);
        // The resumed read touched the access clock, never the write clock.
        clock.Advance(TimeSpan.FromSeconds(7));
        engine.Policy.TryGetQuietly(1, out _).Should().Be(expiration == "access");
        clock.Advance(TimeSpan.FromSeconds(3));
        engine.TryGet(1, out _).Should().BeFalse();
        engine.CleanUp();
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TimedManualReadRechecksIdentityAfterConcurrentReplacement(bool dictionary)
    {
        await using var timestamp = new BlockingTestHook(Watchdog);
        var clock = new ReaderGatedTimeProvider(timestamp);
        using var cache = CacheBuilder
            .Create<int, LargeValue>(4)
            .ExpireAfterWrite(TimeToLive)
            .TimeProvider(clock)
            .Build();
        var replacement = new LargeValue(5, 6, 7, 8);
        cache.Put(1, new LargeValue(1, 2, 3, 4));
        clock.Advance(TimeSpan.FromSeconds(11));
        Task<LargeValue> read = Task.Run(() =>
            clock.ReadAtNextTimestamp(() =>
            {
                cache.TryGet(1, out LargeValue value).Should().BeTrue();
                return value;
            })
        );
        try
        {
            await timestamp.Entered.WaitAsync(Watchdog);
            if (dictionary)
                cache.AsDictionary()[1] = replacement;
            else
                cache.Put(1, replacement);
            cache.Policy.ExpireAfterWrite!.SetDuration(TimeSpan.FromSeconds(20));
        }
        finally
        {
            timestamp.Release();
            await read.WaitAsync(Watchdog);
        }
        (await read).Should().Be(replacement);
        clock.Advance(TimeSpan.FromSeconds(20));
        cache.TryGet(1, out _).Should().BeFalse();
    }

    [Test]
    public async Task AsyncManualTimedTaskPublicationKeepsTheWholeValueAndDeadline()
    {
        var clock = new FakeTimeProvider();
        await using var cache = CacheBuilder
            .Create<int, LargeValue>(4)
            .ExpireAfterWrite(TimeToLive)
            .TimeProvider(clock)
            .BuildAsync();
        var first = new LargeValue(1, 2, 3, 4);
        var replacement = new LargeValue(5, 6, 7, 8);
        cache.PutTask(1, Task.FromResult(first));
        (await cache.GetOrAddAsync(1, static (_, _) => throw new InvalidOperationException()))
            .Should()
            .Be(first);
        clock.Advance(TimeSpan.FromSeconds(9));
        cache.PutTask(1, Task.FromResult(replacement));
        clock.Advance(TimeSpan.FromSeconds(1));
        (await cache.GetOrAddAsync(1, static (_, _) => throw new InvalidOperationException()))
            .Should()
            .Be(replacement);
        clock.Advance(TimeSpan.FromSeconds(9));
        cache.TryGetTask(1, out _).Should().BeFalse();
    }

    [Test]
    public async Task AccessReadThatCapturedUpdatingPublicationKeepsAnExactTouch()
    {
        await using var publication = new BlockingTestHook(Watchdog);
        await using var timestamp = new BlockingTestHook(Watchdog);
        var clock = new ReaderGatedTimeProvider(timestamp);
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 8,
                TimeProvider = clock,
                ExpireAfterAccess = TimeSpan.FromDays(1),
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeRefreshSnapshotPublished = publication.Invoke,
                },
            }
        );
        await using var cache = new AsyncLoadingCache<int, string>(
            engine,
            static (_, _) => throw new InvalidOperationException("Unexpected load."),
            static (_, _, _) => Task.FromResult("refreshed")
        );
        cache.Put(1, "old");
        clock.Advance(TimeSpan.FromTicks(1));
        Task<string> refresh = StartRefresh(cache);
        Task<string>? reader = null;
        try
        {
            await publication.Entered.WaitAsync(Watchdog);
            clock.Advance(TimeSpan.FromTicks(1));
            reader = Task.Factory.StartNew(
                () =>
                    clock.ReadAtNextTimestamp(() =>
                    {
                        // Keep the captured cache: finally releases both gates and joins the reader before async cleanup.
                        // ReSharper disable once AccessToDisposedClosure
                        cache.TryGet(1, out string? value).Should().BeTrue();
                        return value!;
                    }),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            if (Environment.Is64BitProcess)
            {
                // The lock-free reader captured Updating before sampling time.
                // A 32-bit reader instead waits for the entry lock first.
                await timestamp.Entered.WaitAsync(Watchdog);
            }

            publication.Release();
            (await refresh.WaitAsync(Watchdog)).Should().Be("refreshed");
            timestamp.Release();
            (await reader.WaitAsync(Watchdog)).Should().Be("refreshed");
            // One tick after refresh is inside the coalescing tolerance, but this
            // reader must retry through the exact locked publication fallback.
            cache.Policy.ExpireAfterAccess!.AgeOf(1).Should().Be(TimeSpan.Zero);
        }
        finally
        {
            publication.Release();
            timestamp.Release();
            await Task.WhenAll(refresh, reader ?? Task.CompletedTask).WaitAsync(Watchdog);
        }

        publication.TimedOut.Should().BeFalse();
        timestamp.TimedOut.Should().BeFalse();
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task ReferenceReadsKeepOldSnapshotWhileRefreshPublicationIsPaused(
        bool recordStatistics
    ) => VerifyPausedPublication("old", "refreshed", recordStatistics);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task LargeStructReadsKeepOldSnapshotWhileRefreshPublicationIsPaused(
        bool recordStatistics
    ) =>
        VerifyPausedPublication(
            new LargeValue(1, 2, 3, 4),
            new LargeValue(5, 6, 7, 8),
            recordStatistics
        );

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task ReferenceReadsKeepNewSnapshotWhileRefreshRollbackIsPaused(bool recordStatistics) =>
        VerifyPausedRollback("old", "refreshed", recordStatistics);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task LargeStructReadsKeepNewSnapshotWhileRefreshRollbackIsPaused(
        bool recordStatistics
    ) =>
        VerifyPausedRollback(
            new LargeValue(1, 2, 3, 4),
            new LargeValue(5, 6, 7, 8),
            recordStatistics
        );

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DurationExtensionCannotReviveAnExpiredCapturedPublication(
        bool recordStatistics,
        bool replaceWithSet
    )
    {
        await using var timestamp = new BlockingTestHook(Watchdog);
        var clock = new ReaderGatedTimeProvider(timestamp);
        var reloadEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var reloadResult = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 2,
                TimeProvider = clock,
                ExpireAfterWrite = TimeToLive,
                RecordStatistics = recordStatistics,
            }
        );
        await using var cache = new AsyncLoadingCache<int, string>(
            engine,
            static (_, _) =>
                throw new InvalidOperationException("The pending resident refresh became a load."),
            (_, current, _) =>
            {
                current.Should().Be("old");
                reloadEntered.TrySetResult();
                return reloadResult.Task;
            }
        );
        cache.Put(1, "old");
        cache.CleanUp();
        clock.Advance(TimeSpan.FromSeconds(9));
        string expectedValue = replaceWithSet ? "replacement" : "refreshed";
        Task<string> refresh = StartRefresh(cache);
        Task<string>? reader = null;
        try
        {
            await reloadEntered.Task.WaitAsync(Watchdog);
            clock.Advance(TimeSpan.FromSeconds(2));
            reader = Task.Factory.StartNew(
                static state =>
                {
                    var (readerCache, readerClock) = ((
                        AsyncLoadingCache<int, string>,
                        ReaderGatedTimeProvider
                    ))
                        state!;
                    return readerClock.ReadAtNextTimestamp(() =>
                    {
                        readerCache.TryGet(1, out string? value).Should().BeTrue();
                        return value!;
                    });
                },
                (cache, clock),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            // At t=11 the reader has captured old@t=0, already past its t=10
            // deadline, and pauses before returning the clock observation.
            await timestamp.Entered.WaitAsync(Watchdog);
            reader.IsCompleted.Should().BeFalse();
            if (replaceWithSet)
            {
                // Fixed-write Set replaces the physical Entry and revokes the
                // old refresh's publication, but still serves its original waiter.
                cache.Put(1, expectedValue);
            }

            reloadResult.TrySetResult("refreshed");
            (await refresh.WaitAsync(Watchdog)).Should().Be("refreshed");
            cache.Policy.ExpireAfterWrite!.SetDuration(TimeSpan.FromSeconds(20));
            timestamp.Returned.IsCompleted.Should().BeFalse();
            // The new duration must not make the captured, expired old value
            // eligible again after a different publication has replaced it.
            timestamp.Release();
            (await reader.WaitAsync(Watchdog)).Should().Be(expectedValue);
        }
        finally
        {
            reloadResult.TrySetResult("refreshed");
            timestamp.Release();
            await Task.WhenAll(refresh, reader ?? Task.CompletedTask).WaitAsync(Watchdog);
        }

        timestamp.TimedOut.Should().BeFalse();
        cache.TryGet(1, out string? currentValue).Should().BeTrue();
        currentValue.Should().Be(expectedValue);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpiredCapturedPublicationCannotRemoveANewerPendingLoad(bool recordStatistics)
    {
        await using var timestamp = new BlockingTestHook(Watchdog);
        var clock = new ReaderGatedTimeProvider(timestamp);
        var loadEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var loadResult = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int[] loadCount = [0];
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 2,
                TimeProvider = clock,
                ExpireAfterWrite = TimeToLive,
                RecordStatistics = recordStatistics,
            }
        );
        await using var cache = new AsyncLoadingCache<int, string>(engine, (_, _) =>
        {
            Interlocked.Increment(ref loadCount[0]);
            loadEntered.TrySetResult();
            return loadResult.Task;
        });
        cache.Put(1, "old");
        cache.CleanUp();
        clock.Advance(TimeSpan.FromSeconds(11));
        Task<bool> reader = Task.Factory.StartNew(
            static state =>
            {
                var (readerCache, readerClock) = ((
                    AsyncLoadingCache<int, string>,
                    ReaderGatedTimeProvider
                ))
                    state!;
                return readerClock.ReadAtNextTimestamp(() => readerCache.TryGet(1, out _));
            },
            (cache, clock),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        Task<string>? firstLoad = null;
        Task<string>? secondLoad = null;
        try
        {
            // The reader holds old@t=0 past its deadline, before observing t=11.
            await timestamp.Entered.WaitAsync(Watchdog);
            cache.Invalidate(1).Should().BeTrue();
            firstLoad = cache.GetAsync(1).AsTask();
            await loadEntered.Task.WaitAsync(Watchdog);
            cache.TryGetTask(1, out Task<string>? pendingTask).Should().BeTrue();
            pendingTask!.IsCompleted.Should().BeFalse();
            timestamp.Returned.IsCompleted.Should().BeFalse();
            // Retrying the lookup must leave this newer Loading entry intact.
            timestamp.Release();
            (await reader.WaitAsync(Watchdog)).Should().BeFalse();
            cache.TryGetTask(1, out Task<string>? currentTask).Should().BeTrue();
            currentTask.Should().BeSameAs(pendingTask);
            secondLoad = cache.GetAsync(1).AsTask();
            secondLoad.IsCompleted.Should().BeFalse();
            Volatile.Read(ref loadCount[0]).Should().Be(1);
            loadResult.TrySetResult("loaded");
            (await firstLoad.WaitAsync(Watchdog)).Should().Be("loaded");
            (await secondLoad.WaitAsync(Watchdog)).Should().Be("loaded");
        }
        finally
        {
            timestamp.Release();
            loadResult.TrySetResult("loaded");
            await Task.WhenAll(
                    reader,
                    firstLoad ?? Task.CompletedTask,
                    secondLoad ?? Task.CompletedTask
                )
                .WaitAsync(Watchdog);
        }

        timestamp.TimedOut.Should().BeFalse();
        Volatile.Read(ref loadCount[0]).Should().Be(1);
        cache.TryGet(1, out string? currentValue).Should().BeTrue();
        currentValue.Should().Be("loaded");
        engine.AssertInvariants();
    }

    private static async Task VerifyPausedPublication<TValue>(
        TValue oldValue,
        TValue refreshedValue,
        bool recordStatistics
    )
        where TValue : notnull
    {
        await using var publication = new BlockingTestHook(Watchdog);
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var engine = CreateEngine<TValue>(
            clock,
            recordStatistics,
            new LoadingCacheTestHooks { BeforeRefreshSnapshotPublished = publication.Invoke }
        );
        await using var cache = CreateCache(engine, oldValue, refreshedValue);
        cache.Put(1, oldValue);
        cache.CleanUp();
        cache.TryGetTask(1, out Task<TValue>? oldTask).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(5));
        Task<TValue> refresh = StartRefresh(cache);
        Task<TValue>[] readers = [];
        try
        {
            // Mutable value, timestamps and Task are already new, but the
            // composite snapshot has not been published and entry.Sync is held.
            await publication.Entered.WaitAsync(Watchdog);
            refresh.IsCompleted.Should().BeFalse();
            readers = StartReaders(cache);
            TValue[] observations = await Task.WhenAll(readers).WaitAsync(ReaderWatchdog);
            observations.Should().HaveCount(2);
            AssertValue(observations[0], oldValue);
            AssertValue(observations[1], oldValue);
            publication.Returned.IsCompleted.Should().BeFalse();
            refresh.IsCompleted.Should().BeFalse();
        }
        finally
        {
            publication.Release();
            await Task.WhenAll(readers.Append<Task>(refresh)).WaitAsync(Watchdog);
        }

        publication.TimedOut.Should().BeFalse();
        AssertValue(await refresh, refreshedValue);
        cache.TryGet(1, out TValue? currentValue).Should().BeTrue();
        AssertValue(currentValue, refreshedValue);
        cache.TryGetTask(1, out Task<TValue>? currentTask).Should().BeTrue();
        currentTask.Should().NotBeSameAs(oldTask);
        AssertValue(await currentTask, refreshedValue);
        AssertValue(await oldTask!, oldValue);
        // A complete new publication expires at t=15, not the old t=10 deadline.
        clock.Advance(TimeSpan.FromSeconds(5));
        cache.TryGet(1, out currentValue).Should().BeTrue();
        AssertValue(currentValue, refreshedValue);
        clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        cache.TryGet(1, out currentValue).Should().BeTrue();
        AssertValue(currentValue, refreshedValue);
        clock.Advance(TimeSpan.FromTicks(1));
        cache.TryGet(1, out _).Should().BeFalse();
        cache.TryGetTask(1, out _).Should().BeFalse();
        cache.CleanUp();
        engine.AssertInvariants();
    }

    private static async Task VerifyPausedRollback<TValue>(
        TValue oldValue,
        TValue refreshedValue,
        bool recordStatistics
    )
        where TValue : notnull
    {
        await using var published = new FailingPublicationHook(Watchdog);
        await using var restoration = new BlockingTestHook(Watchdog);
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var engine = CreateEngine<TValue>(
            clock,
            recordStatistics,
            new LoadingCacheTestHooks
            {
                AfterRefreshPublished = published.InvokeThenThrow,
                BeforeRefreshSnapshotRestored = restoration.Invoke,
            }
        );
        await using var cache = CreateCache(engine, oldValue, refreshedValue);
        cache.Put(1, oldValue);
        cache.CleanUp();
        cache.TryGetTask(1, out Task<TValue>? oldTask).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(5));
        Task<TValue> refresh = StartRefresh(cache);
        Task<TValue>[] readers = [];
        Task<TValue>? publishedTask;
        try
        {
            // Preserve a caller-owned Task from the successful new publication
            // before the controlled finalization failure begins its rollback.
            await published.Entered.WaitAsync(Watchdog);
            cache.TryGetTask(1, out publishedTask).Should().BeTrue();
            publishedTask.Should().NotBeSameAs(oldTask);
            AssertValue(await publishedTask, refreshedValue);
            published.Release();
            await restoration.Entered.WaitAsync(Watchdog);
            // SetValue(old) has run while entry.Sync is held; the still-published
            // new snapshot must remain the complete reader-visible version.
            refresh.IsCompleted.Should().BeFalse();
            readers = StartReaders(cache);
            TValue[] observations = await Task.WhenAll(readers).WaitAsync(ReaderWatchdog);
            observations.Should().HaveCount(2);
            AssertValue(observations[0], refreshedValue);
            AssertValue(observations[1], refreshedValue);
            restoration.Returned.IsCompleted.Should().BeFalse();
            refresh.IsCompleted.Should().BeFalse();
        }
        finally
        {
            published.Release();
            restoration.Release();
            await Task.WhenAll(readers.Append(ObserveControlledFailure(refresh)))
                .WaitAsync(Watchdog);
        }

        published.TimedOut.Should().BeFalse();
        restoration.TimedOut.Should().BeFalse();
        cache.TryGet(1, out TValue? restoredValue).Should().BeTrue();
        AssertValue(restoredValue, oldValue);
        cache.TryGetTask(1, out Task<TValue>? restoredTask).Should().BeTrue();
        restoredTask.Should().BeSameAs(oldTask);
        AssertValue(await restoredTask, oldValue);
        AssertValue(await oldTask!, oldValue);
        AssertValue(await publishedTask, refreshedValue);
        // Rollback restores the old t=0 write time, so t=10 is hard-expired.
        clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        cache.TryGet(1, out restoredValue).Should().BeTrue();
        AssertValue(restoredValue, oldValue);
        clock.Advance(TimeSpan.FromTicks(1));
        cache.TryGet(1, out _).Should().BeFalse();
        cache.TryGetTask(1, out _).Should().BeFalse();
        cache.CleanUp();
        engine.AssertInvariants();
    }

    private static CacheEngine<int, TValue> CreateEngine<TValue>(
        FakeTimeProvider clock,
        bool recordStatistics,
        LoadingCacheTestHooks hooks
    )
        where TValue : notnull =>
        new(
            new CacheEngineOptions<int, TValue>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 2,
                TimeProvider = clock,
                ExpireAfterWrite = TimeToLive,
                RecordStatistics = recordStatistics,
                TestHooks = hooks,
            }
        );

    private static AsyncLoadingCache<int, TValue> CreateCache<TValue>(
        CacheEngine<int, TValue> engine,
        TValue oldValue,
        TValue refreshedValue
    )
        where TValue : notnull =>
        new(
            engine,
            static (_, _) =>
                throw new InvalidOperationException(
                    "A resident read unexpectedly invoked the loader."
                ),
            (_, current, _) =>
            {
                AssertValue(current, oldValue);
                return Task.FromResult(refreshedValue);
            }
        );

    private static Task<TValue> StartRefresh<TValue>(AsyncLoadingCache<int, TValue> cache)
        where TValue : notnull =>
        Task
            .Factory.StartNew(
                static state => ((AsyncLoadingCache<int, TValue>)state!).RefreshAsync(1).AsTask(),
                cache,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )
            .Unwrap();

    private static Task<TValue>[] StartReaders<TValue>(AsyncLoadingCache<int, TValue> cache)
        where TValue : notnull =>
        [
            Task.Factory.StartNew(
                static state =>
                {
                    var readerCache = (AsyncLoadingCache<int, TValue>)state!;
                    readerCache.TryGet(1, out TValue? value).Should().BeTrue();
                    return value!;
                },
                cache,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            ),
            Task
                .Factory.StartNew(
                    static state =>
                    {
                        var readerCache = (AsyncLoadingCache<int, TValue>)state!;
                        ValueTask<TValue> read = readerCache.GetAsync(1);
                        read.IsCompletedSuccessfully.Should().BeTrue();
                        return read.AsTask();
                    },
                    cache,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
                .Unwrap(),
        ];

    private static async Task ObserveControlledFailure<TValue>(Task<TValue> refresh) =>
        await FluentActions
            .Awaiting(() => refresh.WaitAsync(Watchdog))
            .Should()
            .ThrowExactlyAsync<ControlledPublicationFailure>();

    private static void AssertValue<TValue>(TValue? actual, TValue expected)
        where TValue : notnull
    {
        if (actual is LargeValue actualLarge && expected is LargeValue expectedLarge)
        {
            actualLarge.First.Should().Be(expectedLarge.First);
            actualLarge.Second.Should().Be(expectedLarge.Second);
            actualLarge.Third.Should().Be(expectedLarge.Third);
            actualLarge.Fourth.Should().Be(expectedLarge.Fourth);
        }
        else
        {
            actual.Should().Be(expected);
        }
    }

    private sealed class FailingPublicationHook(TimeSpan timeout) : IAsyncDisposable
    {
        private readonly BlockingTestHook _publication = new(timeout);
        internal Task Entered => _publication.Entered;
        internal bool TimedOut => _publication.TimedOut;

        internal void InvokeThenThrow()
        {
            _publication.Invoke();
            throw new ControlledPublicationFailure();
        }

        internal void Release() => _publication.Release();

        public ValueTask DisposeAsync() => _publication.DisposeAsync();
    }

    private sealed class ReaderGatedTimeProvider(BlockingTestHook timestamp) : TimeProvider
    {
        private readonly FakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch);
        private readonly AsyncLocal<bool> _pauseNextTimestamp = new();
        public override long TimestampFrequency => _clock.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        public override long GetTimestamp()
        {
            if (!_pauseNextTimestamp.Value)
            {
                return _clock.GetTimestamp();
            }

            _pauseNextTimestamp.Value = false;
            timestamp.Invoke();
            return _clock.GetTimestamp();
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        ) => _clock.CreateTimer(callback, state, dueTime, period);

        internal void Advance(TimeSpan duration) => _clock.Advance(duration);

        internal TResult ReadAtNextTimestamp<TResult>(Func<TResult> read)
        {
            bool previous = _pauseNextTimestamp.Value;
            _pauseNextTimestamp.Value = true;
            try
            {
                return read();
            }
            finally
            {
                _pauseNextTimestamp.Value = previous;
            }
        }
    }

    private sealed class ControlledPublicationFailure : Exception;

    private readonly record struct LargeValue(long First, long Second, long Third, long Fourth);
}
