using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

// Timed, weighted and listening caches record changes under a key stripe. The
// policy owner later follows the latest state of each named entry.
public sealed class StripedPolicyStateTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReweighingPreservesTaskAndNotificationVersions(bool buffered)
    {
        var policy = new PolicyHold();
        var replaced = new TaskCompletionSource<RemovalNotification<int, int>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var evictions = new List<RemovalNotification<int, int>>();
        await using var engine = Create(
            TimeProvider.System,
            policy,
            maximumWeight: 32,
            listener: notification =>
            {
                if (notification.Cause == RemovalCause.Replaced)
                    replaced.TrySetResult(notification);
            },
            evictionListener: evictions.Add
        );
        if (buffered)
            await policy.BufferWrites(engine);
        engine.Put(1, 3);
        engine.CleanUp();
        engine.TryGetTask(1, out var first).Should().BeTrue();
        engine.Put(1, 8);
        engine.TryGetTask(1, out var second).Should().BeTrue();
        second.Should().NotBeSameAs(first);
        (await first!).Should().Be(3);
        (await second!).Should().Be(8);
        (await replaced.Task.WaitAsync(Watchdog))
            .Should()
            .Be(new RemovalNotification<int, int>(1, 3, RemovalCause.Replaced, 3));
        engine.CleanUp();
        engine.Policy.Eviction!.WeightedSize.Should().Be(8);
        engine.Policy.Eviction.SetMaximum(7);
        evictions.Should().Equal(new RemovalNotification<int, int>(1, 8, RemovalCause.Weight, 8));
        engine.GetStatistics().EvictedWeight.Should().Be(8);
        engine.GetStatistics().ReplacedRemovals.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(17, false)]
    [Arguments(2, true)]
    [Arguments(17, true)]
    public async Task TimedReplacementOfASelectedVictimSurvivesItsRetirement(
        int otherKey,
        bool variable
    )
    {
        await using var selected = new BlockingTestHook(Watchdog);
        int victim = 0;
        await using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 2,
                ExpireAfterWrite = variable ? null : TimeSpan.FromMinutes(1),
                Expiry = variable ? new RemainingExpiry() : null,
                TimeProvider = new FakeTimeProvider(),
                RecordStatistics = true,
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeVictimRetirement = key =>
                    {
                        if (Interlocked.CompareExchange(ref victim, (int)key, 0) == 0)
                            selected.Invoke();
                    },
                },
            }
        );
        // Exercise both one journal and different journals. A second
        // selection can see the invalidated key before its removal replays.
        engine.Put(1, 10);
        engine.Put(otherKey, 20);
        engine.CleanUp();
        var trim = Task.Run(() => engine.Policy.Eviction!.SetMaximum(1));
        try
        {
            await selected.Entered.WaitAsync(Watchdog);
            await Task.Run(() =>
                {
                    engine.Invalidate(victim == 1 ? otherKey : 1).Should().BeTrue();
                    engine.Put(victim, 42);
                })
                .WaitAsync(Watchdog);
        }
        finally
        {
            selected.Release();
            await trim.WaitAsync(Watchdog);
        }
        selected.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.TryGet(victim, out int current).Should().BeTrue();
        current.Should().Be(42);
        engine.GetStatistics().Evictions.Should().Be(0);
        engine.GetStatistics().ReplacedRemovals.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    public async Task AWeightChangeRacingSelectionInstallsAFreshIdentity()
    {
        await using var selected = new BlockingTestHook(Watchdog);
        int callbacks = 0;
        await using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumWeight = 10,
                MaximumResidentCount = 8,
                Weigher = static (_, value) => value,
                RecordStatistics = true,
                EvictionListener = _ => Interlocked.Increment(ref callbacks),
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeVictimRetirement = _ => selected.Invoke(),
                },
            }
        );
        engine.Put(1, 8);
        var policy = engine.Policy.Eviction!;
        var trim = Task.Run(() => policy.SetMaximum(5));
        try
        {
            await selected.Entered.WaitAsync(Watchdog);
            await Task.Run(() => engine.Put(1, 3)).WaitAsync(Watchdog);
        }
        finally
        {
            selected.Release();
            await trim.WaitAsync(Watchdog);
        }
        selected.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.TryGet(1, out int value).Should().BeTrue();
        value.Should().Be(3);
        policy.WeightedSize.Should().Be(3);
        callbacks.Should().Be(0);
        engine.GetStatistics().Evictions.Should().Be(0);
        engine.GetStatistics().ReplacedRemovals.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ARefreshReadmitsAnEntryThatExpiredWhileItWasLoading(bool buffered)
    {
        var clock = new FakeTimeProvider();
        var policy = new PolicyHold();
        await using var engine = Create(clock, policy, timed: true);
        if (buffered)
            await policy.BufferWrites(engine);
        engine.Put(1, 1);
        engine.CleanUp();
        var reload = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int> refresh = engine
            .RefreshAsync(1, (_, _) => Task.FromResult(-1), (_, _, _) => reload.Task)
            .AsTask();

        clock.Advance(TimeSpan.FromMinutes(2));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();

        reload.SetResult(2);
        (await refresh.WaitAsync(Watchdog)).Should().Be(2);
        engine.CleanUp();
        engine.TryGet(1, out int value).Should().BeTrue();
        value.Should().Be(2);
        engine.EstimatedCount.Should().Be(1);
        engine.AssertInvariants();

        // The admitted entry has a deadline of its own again.
        clock.Advance(TimeSpan.FromMinutes(2));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ARefreshUpdatesTheWeightOfAnAdmittedEntry(bool buffered)
    {
        var policy = new PolicyHold();
        await using var engine = Create(TimeProvider.System, policy, maximumWeight: 10);
        if (buffered)
            await policy.BufferWrites(engine);
        engine.Put(1, 3);
        engine.Put(2, 3);
        engine.Policy.Eviction!.WeightedSize.Should().Be(6);

        await Refresh(engine, 1, 4);
        engine.Policy.Eviction!.WeightedSize.Should().Be(7);
        await Refresh(engine, 1, 9);
        engine.Policy.Eviction!.WeightedSize.Should().BeLessThanOrEqualTo(10);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnOversizedValueLeavesBeforeItsWriterReturns(bool buffered)
    {
        var policy = new PolicyHold();
        await using var engine = Create(TimeProvider.System, policy, maximumWeight: 10);
        if (buffered)
            await policy.BufferWrites(engine);
        long removals = engine.GetStatistics().WeightRemovals;
        engine.Put(1, 11);
        engine.EstimatedCount.Should().Be(0);
        engine.GetOrAdd(1, static _ => 12).Should().Be(12);
        engine.EstimatedCount.Should().Be(0);
        engine.Put(1, 1);
        await Refresh(engine, 1, 13);
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().WeightRemovals.Should().Be(removals + 3);
        engine.AssertInvariants();
    }

    [Test]
    public async Task AnOversizedValueLeavesEvenIfAnotherOwnerHasCapturedIt()
    {
        var policy = new PolicyHold();
        await using var engine = Create(TimeProvider.System, policy, maximumWeight: 10);
        await policy.BufferWrites(engine);
        // Growing the directory would wait for the policy owner below.
        engine.Put(1, 1);
        engine.Invalidate(1).Should().BeTrue();
        engine.CleanUp();
        await using var recorded = new BlockingTestHook(Watchdog);
        await using var replaying = new BlockingTestHook(Watchdog);
        bool resumed = false;
        bool returned = false;
        bool visible = true;
        policy.Recorded = () =>
        {
            policy.Recorded = null;
            // ReSharper disable once AccessToDisposedClosure
            recorded.Invoke();
            Volatile.Write(ref resumed, true);
        };
        policy.Reading = () =>
        {
            policy.Reading = null;
            // ReSharper disable once AccessToDisposedClosure
            replaying.Invoke();
        };
        var writer = new Thread(() =>
        {
            // The writer is joined before the engine leaves its scope.
            // ReSharper disable AccessToDisposedClosure
            engine.Put(1, 11);
            visible = engine.TryGet(1, out _);
            // ReSharper restore AccessToDisposedClosure
            Volatile.Write(ref returned, true);
        });
        writer.Start();
        await recorded.Entered.WaitAsync(Watchdog);
        Task owner = Task.Run(engine.CleanUp);
        await replaying.Entered.WaitAsync(Watchdog);

        // The change has left the queue but is not applied. The writer must wait.
        recorded.Release();
        SpinWait
            .SpinUntil(
                () =>
                    Volatile.Read(ref returned)
                    || (
                        Volatile.Read(ref resumed)
                        && (writer.ThreadState & ThreadState.WaitSleepJoin) != 0
                    ),
                Watchdog
            )
            .Should()
            .BeTrue();
        replaying.Release();
        await owner.WaitAsync(Watchdog);
        writer.Join(Watchdog).Should().BeTrue();
        visible.Should().BeFalse();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public async Task AValueMadeOversizedByALowerMaximumLeavesBeforeItsWriterReturns()
    {
        var policy = new PolicyHold();
        await using var engine = Create(TimeProvider.System, policy, maximumWeight: 10);
        await policy.BufferWrites(engine);
        engine.Put(1, 1);
        engine.Invalidate(1).Should().BeTrue();
        engine.CleanUp();
        await using var changing = new BlockingTestHook(Watchdog);
        policy.Changing = () =>
        {
            policy.Changing = null;
            // ReSharper disable once AccessToDisposedClosure
            changing.Invoke();
        };
        Task<bool> writer = Task.Run(() =>
        {
            // ReSharper disable AccessToDisposedClosure
            engine.Put(1, 5);
            return engine.TryGet(1, out _);
            // ReSharper restore AccessToDisposedClosure
        });
        await changing.Entered.WaitAsync(Watchdog);
        engine.Policy.Eviction!.SetMaximum(3);
        changing.Release();
        (await writer.WaitAsync(Watchdog)).Should().BeFalse();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AJoinedPrivateLoadRunsItsCallbacksOnce(bool buffered)
    {
        int weighed = 0;
        var policy = new PolicyHold();
        var expiry = new CountingExpiry();
        await using var engine = Create(
            TimeProvider.System,
            policy,
            maximumWeight: 10,
            expiry: expiry,
            weigher: (_, value) =>
                value != 7 ? 1
                : Interlocked.Increment(ref weighed) == 1 ? 3
                : throw new InvalidOperationException("The weigher ran twice.")
        );
        if (buffered)
            await policy.BufferWrites(engine);
        expiry.Created = 0;
        await using var loading = new BlockingTestHook(Watchdog);
        // Both loads are awaited before the engine leaves its scope.
        // ReSharper disable AccessToDisposedClosure
        Task<int> owner = Task.Run(() => engine.GetOrAdd(1, _ =>
            {
                loading.Invoke();
                return 7;
            }));
        await loading.Entered.WaitAsync(Watchdog);
        long joined = engine.GetStatistics().CoalescedWaiters;
        Task<int> waiter = Task.Run(() => engine.GetOrAdd(1, static _ => -1));
        SpinWait
            .SpinUntil(() => engine.GetStatistics().CoalescedWaiters > joined, Watchdog)
            .Should()
            .BeTrue();
        // ReSharper restore AccessToDisposedClosure
        loading.Release();
        (await owner.WaitAsync(Watchdog)).Should().Be(7);
        (await waiter.WaitAsync(Watchdog)).Should().Be(7);
        weighed.Should().Be(1);
        expiry.Created.Should().Be(1);
        engine.Policy.Eviction!.WeightedSize.Should().Be(3);
        engine.AssertInvariants();
    }

    [Test]
    public async Task AnEvictionListenerCanLoadTheKeyWhoseLoadEvictedIt()
    {
        var clock = new FakeTimeProvider();
        CacheEngine<int, int>? engine = null;
        int evictions = 0;
        int nested = 0;
        engine = Create(clock, new PolicyHold(), timed: true, evictionListener: _ =>
        {
            if (++evictions == 1)
            {
                // The lookup has missed. Leave its load a stale entry to remove.
                engine!.Put(1, 2);
                clock.Advance(TimeSpan.FromMinutes(2));
            }
            else
                nested = engine!.GetOrAdd(1, static _ => -1);
        });
        engine.Put(1, 1);
        clock.Advance(TimeSpan.FromMinutes(2));

        int loaded = await Task.Run(() => engine.GetOrAdd(1, static _ => 7)).WaitAsync(Watchdog);
        loaded.Should().Be(7);
        nested.Should().Be(7);
        evictions.Should().Be(2);
        engine.GetStatistics().LoadsStarted.Should().Be(1);
        engine.AssertInvariants();
        await engine.DisposeAsync();
    }

    [Test]
    public async Task AnEvictionListenerCannotWaitForTheLoadThatRunsIt()
    {
        var clock = new FakeTimeProvider();
        CacheEngine<int, int>? engine = null;
        Exception? failure = null;
        engine = Create(clock, new PolicyHold(), timed: true, evictionListener: _ =>
        {
            // Task.Wait could run the lookup inline, on this thread.
            Task<int> lookup = Task.Run(() => engine!.GetOrAdd(1, static _ => -1));
            ((IAsyncResult)lookup).AsyncWaitHandle.WaitOne();
            failure = lookup.Exception?.InnerException;
        });
        engine.Put(2, 2);

        Task<int> load = Task.Run(() => engine.GetOrAdd(1, _ =>
            {
                clock.Advance(TimeSpan.FromMinutes(2));
                engine.CleanUp();
                return 7;
            }));
        (await load.WaitAsync(Watchdog)).Should().Be(7);
        failure.Should().BeOfType<LoadingCacheReentrancyException>();
        engine.AssertInvariants();
        await engine.DisposeAsync();
    }

    [Test]
    [Arguments(false, "reload")]
    [Arguments(false, "publication")]
    [Arguments(false, "timeout")]
    [Arguments(true, "reload")]
    [Arguments(true, "publication")]
    [Arguments(true, "timeout")]
    public async Task AFailedRefreshReturnsARevivedEntryToThePolicy(bool buffered, string failure)
    {
        var clock = new FakeTimeProvider();
        var policy = new PolicyHold();
        await using var engine = Create(
            clock,
            policy,
            timed: true,
            loadTimeout: failure == "timeout" ? TimeSpan.FromMinutes(10) : null
        );
        if (buffered)
            await policy.BufferWrites(engine);
        engine.Put(1, 1);
        engine.CleanUp();
        var reload = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int> refresh = engine
            .RefreshAsync(1, (_, _) => Task.FromResult(-1), (_, _, _) => reload.Task)
            .AsTask();
        clock.Advance(TimeSpan.FromMinutes(2));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);

        // The old value is fresh again, but the policy has let it go.
        engine.Policy.ExpireAfterWrite!.SetDuration(TimeSpan.FromHours(1));
        switch (failure)
        {
            case "publication":
                policy.Published = static () => throw new IOException("publication");
                reload.SetResult(2);
                break;
            case "timeout":
                clock.Advance(TimeSpan.FromMinutes(10));
                break;
            default:
                reload.SetException(new IOException("reload"));
                break;
        }
        // The timeout exception must be the cache's, not the watchdog's.
        await Task.WhenAny(refresh).WaitAsync(Watchdog);
        Type expected = failure == "timeout" ? typeof(TimeoutException) : typeof(IOException);
        refresh.Exception!.InnerException.Should().BeOfType(expected);
        engine.CleanUp();
        engine.TryGet(1, out int value).Should().BeTrue();
        value.Should().Be(1);
        engine.EstimatedCount.Should().Be(1);
        engine.Policy.Eviction!.WeightedSize.Should().Be(1);
        engine.AssertInvariants();

        clock.Advance(TimeSpan.FromHours(2));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.Policy.Eviction!.WeightedSize.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public async Task AVictimIsNotAdmittedAgainByALaterChangeInItsBatch()
    {
        var policy = new PolicyHold();
        await using var engine = Create(TimeProvider.System, policy, maximumWeight: 10);
        await policy.BufferWrites(engine);
        // Growing the directory would wait for the policy owner below.
        for (int key = 0; key < 8; key++)
            engine.Put(key << 4, 0);
        for (int key = 0; key < 8; key++)
            engine.Invalidate(key << 4).Should().BeTrue();
        engine.CleanUp();
        await using var hold = new BlockingTestHook(Watchdog);
        policy.Held = hold.Invoke;
        Task owner = Task.Run(engine.CleanUp);
        await hold.Entered.WaitAsync(Watchdog);
        policy.Held = null;
        // One stripe records each value and then a new weight for it.
        for (int key = 0; key < 3; key++)
        {
            engine.Put(key << 4, 4);
            await Refresh(engine, key << 4, 6);
        }
        hold.Release();
        await owner.WaitAsync(Watchdog);
        hold.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.Policy.Eviction!.WeightedSize.Should().BeLessThanOrEqualTo(10);
        engine.EstimatedCount.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    public async Task AnEntryRemovedWhileItsChangeReplaysStaysOutOfThePolicy()
    {
        var clock = new FakeTimeProvider();
        var policy = new PolicyHold();
        await using var engine = Create(clock, policy, timed: true);
        await policy.BufferWrites(engine);
        engine.Put(1, 1);
        engine.CleanUp();
        // Leave a change queued, then expire the entry under a second refresh.
        // Holding the policy keeps the timer from replaying the change early.
        await using var hold = new BlockingTestHook(Watchdog);
        policy.Held = hold.Invoke;
        Task owner = Task.Run(engine.CleanUp);
        await hold.Entered.WaitAsync(Watchdog);
        policy.Held = null;
        await Refresh(engine, 1, 2);
        var reload = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int> refresh = engine
            .RefreshAsync(1, (_, _) => reload.Task, (_, _, _) => reload.Task)
            .AsTask();
        clock.Advance(TimeSpan.FromMinutes(2));
        bool invalidated = false;
        policy.Reading = () =>
        {
            policy.Reading = null;
            // The policy owner holds no key lock here.
            // ReSharper disable once AccessToDisposedClosure
            invalidated = Task.Run(() => engine.Invalidate(1)).Wait(Watchdog);
        };
        hold.Release();
        await owner.WaitAsync(Watchdog);
        hold.TimedOut.Should().BeFalse();
        engine.CleanUp();
        invalidated.Should().BeTrue();
        reload.SetResult(3);
        await refresh.WaitAsync(Watchdog);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.Policy.Eviction!.WeightedSize.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AClockFailureDoesNotKeepACommittedWriteFromThePolicy(bool buffered)
    {
        var clock = new FailingClock();
        var policy = new PolicyHold();
        await using var engine = Create(clock, policy, timed: true);
        if (buffered)
            await policy.BufferWrites(engine);
        for (int key = 0; key < 2_000; key++)
        {
            // The write takes the first sample and policy work the later ones.
            clock.FailAfterFirstSample();
            try
            {
                engine.Put(key, 1);
            }
            catch (IOException)
            {
                // A full stripe drained first, so the write itself met the
                // failing sample and stopped before it committed.
            }
        }
        clock.Recover();
        clock.Failures.Should().BeGreaterThan(0);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(256);
        engine.Policy.Eviction!.WeightedSize.Should().Be(256);
        engine.AssertInvariants();

        clock.Advance(TimeSpan.FromMinutes(2));
        for (int pass = 0; pass < 16 && engine.EstimatedCount != 0; pass++)
            engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VariableDeadlinesFollowLoadsReadsAndDirectChanges(bool buffered)
    {
        var clock = new FakeTimeProvider();
        var policy = new PolicyHold();
        var expiry = new RemainingExpiry();
        await using var engine = Create(clock, policy, expiry: expiry);
        if (buffered)
            await policy.BufferWrites(engine);
        // A private load, a read that shortens and a direct change.
        engine.GetOrAdd(1, static _ => 1).Should().Be(1);
        engine.GetOrAdd(2, static _ => 1).Should().Be(1);
        engine.Put(3, 1);
        engine.CleanUp();
        expiry.AfterRead = TimeSpan.FromSeconds(5);
        engine.TryGet(2, out _).Should().BeTrue();
        expiry.AfterRead = null;
        engine
            .Policy.VariableExpiration!.SetExpiresAfter(3, TimeSpan.FromMinutes(3))
            .Should()
            .BeTrue();

        clock.Advance(TimeSpan.FromSeconds(10));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(2);
        clock.Advance(TimeSpan.FromMinutes(1));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(1);
        engine.TryGet(3, out _).Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(3));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ExpiredRemovals.Should().Be(3);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ShorteningADeadlinePastTheWheelRemovesTheEntry(bool buffered, bool byRead)
    {
        var clock = new FakeTimeProvider();
        var policy = new PolicyHold();
        var expiry = new RemainingExpiry();
        await using var engine = Create(clock, policy, expiry: expiry);
        if (buffered)
            await policy.BufferWrites(engine);
        engine.Put(1, 1);
        engine.CleanUp();
        // The wheel keeps the first deadline after a read extends it.
        expiry.AfterRead = TimeSpan.FromHours(1);
        engine.TryGet(1, out _).Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(2));
        // The change is due by the time that the policy samples the clock.
        clock.AutoAdvanceAmount = TimeSpan.FromSeconds(1);
        expiry.AfterRead = TimeSpan.FromTicks(1);
        if (byRead)
            engine.TryGet(1, out _);
        else
            engine.Policy.VariableExpiration!.SetExpiresAfter(1, TimeSpan.FromTicks(1));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.Policy.Eviction!.WeightedSize.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public async Task AReadSurvivesAClockThatStepsBack()
    {
        var clock = new FailingClock();
        await using var engine = Create(clock, new PolicyHold(), expiry: new EndlessExpiry());
        clock.Advance(TimeSpan.FromSeconds(2));
        engine.Put(1, 1);
        clock.Advance(TimeSpan.FromSeconds(-1));
        engine.TryGet(1, out _).Should().BeTrue();
        engine.CleanUp();
        engine.AssertInvariants();
    }

    [Test]
    public async Task APressureSampleDeliversTheEvictionsItSettles()
    {
        var policy = new PolicyHold();
        int evicted = 0;
        await using var engine = Create(
            TimeProvider.System,
            policy,
            evictionListener: _ => Interlocked.Increment(ref evicted),
            samplePressure: true
        );
        await policy.BufferWrites(engine);
        for (int round = 0; round < 200; round++)
        {
            for (int key = 0; key < 32; key++)
                engine.Put(round * 32 + key, 1);
            engine.SampleMemoryPressureForTesting();
        }
        engine.CleanUp();
        engine.GetStatistics().SizeRemovals.Should().Be(6_400 - 256);
        SpinWait
            .SpinUntil(() => Volatile.Read(ref evicted) == 6_400 - 256, Watchdog)
            .Should()
            .BeTrue();
    }

    [Test]
    public async Task ConcurrentWritersDeliverEveryEvictionOnce()
    {
        var policy = new PolicyHold();
        int evicted = 0;
        await using var engine = Create(TimeProvider.System, policy, evictionListener: _ =>
            Interlocked.Increment(ref evicted)
        );
        await policy.BufferWrites(engine);
        // Every writer is joined before the engine leaves its scope.
        // ReSharper disable AccessToDisposedClosure
        await Task.WhenAll(
                Enumerable
                    .Range(0, 8)
                    .Select(writer =>
                        Task.Run(() =>
                        {
                            for (int i = 0; i < 5_000; i++)
                                engine.Put(writer * 10_000 + i, 1);
                        })
                    )
            )
            .WaitAsync(TimeSpan.FromSeconds(60));
        engine.CleanUp();
        // ReSharper restore AccessToDisposedClosure
        engine.EstimatedCount.Should().Be(256);
        // The deadline timer's thread may still be delivering a batch.
        SpinWait
            .SpinUntil(() => Volatile.Read(ref evicted) == 40_000 - 256, Watchdog)
            .Should()
            .BeTrue();
        engine.GetStatistics().SizeRemovals.Should().Be(40_000 - 256);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MixedWritersKeepEntriesPolicyAndDeadlinesConsistent(bool variable)
    {
        var clock = new FakeTimeProvider();
        var policy = new PolicyHold();
        int notified = 0;
        int maximum = variable ? 256 * ushort.MaxValue : 256;
        await using var engine = Create(
            clock,
            policy,
            timed: !variable,
            expiry: variable ? new RemainingExpiry { AfterRead = TimeSpan.FromMinutes(1) } : null,
            maximumWeight: maximum,
            weigher: variable
                ? static (_, value) =>
                    value switch
                    {
                        1 => 0,
                        2 => 1,
                        3 => ushort.MaxValue,
                        _ => 2L * ushort.MaxValue,
                    }
                : null,
            listener: _ => Interlocked.Increment(ref notified)
        );
        await policy.BufferWrites(engine);
        // Every writer is joined before the engine leaves its scope.
        // ReSharper disable AccessToDisposedClosure
        Task[] writers =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(seed =>
                    Task.Factory.StartNew(
                        () => Churn(engine, clock, seed),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    )
                ),
        ];
        // ReSharper restore AccessToDisposedClosure
        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(60));
        SpinWait.SpinUntil(() => !engine.HasActiveFlights, Watchdog).Should().BeTrue();
        engine.CleanUp();
        engine.Policy.Eviction!.WeightedSize.Should().BeLessThanOrEqualTo(maximum);
        engine.AssertInvariants();

        clock.Advance(TimeSpan.FromMinutes(5));
        for (int pass = 0; pass < 16 && engine.EstimatedCount != 0; pass++)
            engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
        SpinWait.SpinUntil(() => Volatile.Read(ref notified) > 0, Watchdog).Should().BeTrue();
    }

    private static void Churn(CacheEngine<int, int> engine, FakeTimeProvider clock, int seed)
    {
        var random = new Random(seed);
        for (int i = 0; i < 20_000; i++)
        {
            int key = random.Next(400);
            int weight = 1 + random.Next(4);
            switch (random.Next(16))
            {
                case < 7:
                    engine.Put(key, weight);
                    break;
                case < 11:
                    engine.GetOrAdd(key, _ => weight).Should().BeInRange(1, 4);
                    break;
                case 11:
                    engine.Invalidate(key);
                    break;
                case 12:
                    _ = engine.RefreshSyncAsync(key, _ => weight, (_, _) => weight);
                    break;
                case 13 when i % 50 == 0:
                    engine.Clear();
                    break;
                case 14 when i % 10 == 0:
                    clock.Advance(TimeSpan.FromSeconds(5));
                    break;
                default:
                    if (engine.TryGet(key, out int value))
                        value.Should().BeInRange(1, 4);
                    break;
            }
        }
    }

    private static async Task Refresh(CacheEngine<int, int> engine, int key, int value) =>
        (
            await engine
                .RefreshAsync(
                    key,
                    static (_, _) => throw new InvalidOperationException(),
                    (_, _, _) => Task.FromResult(value)
                )
                .AsTask()
                .WaitAsync(Watchdog)
        )
            .Should()
            .Be(value);

    private static CacheEngine<int, int> Create(
        TimeProvider clock,
        PolicyHold policy,
        bool timed = false,
        int? maximumWeight = null,
        Action<RemovalNotification<int, int>>? listener = null,
        Action<RemovalNotification<int, int>>? evictionListener = null,
        IExpiry<int, int>? expiry = null,
        bool samplePressure = false,
        Func<int, int, long>? weigher = null,
        TimeSpan? loadTimeout = null
    ) =>
        new(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = maximumWeight is null ? 256 : null,
                MaximumWeight = maximumWeight,
                MaximumResidentCount = maximumWeight is null ? null : 1_024,
                Weigher = maximumWeight is null ? null : weigher ?? (static (_, value) => value),
                ExpireAfterWrite = timed ? TimeSpan.FromMinutes(1) : null,
                LoadTimeout = loadTimeout,
                TimeProvider = clock,
                RemovalListener = listener,
                EvictionListener = evictionListener,
                Expiry = expiry,
                MemoryPressureSamplingInterval = samplePressure ? TimeSpan.FromHours(1) : null,
                // The machine's own pressure must not trim entries here.
                MemoryPressureSource = new FixedPressure(0),
                RecordStatistics = true,
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforePolicyMaintenance = () => policy.Held?.Invoke(),
                    BetweenPolicyStateReads = () => policy.Reading?.Invoke(),
                    BeforePolicyChange = () => policy.Changing?.Invoke(),
                    AfterPolicyChangeRecorded = () => policy.Recorded?.Invoke(),
                    AfterRefreshPublished = () => policy.Published?.Invoke(),
                },
            }
        );

    private sealed class RemainingExpiry : IExpiry<int, int>
    {
        internal TimeSpan? AfterRead;

        public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration) =>
            TimeSpan.FromMinutes(1);

        public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration) =>
            currentDuration;

        public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration) =>
            AfterRead ?? currentDuration;
    }

    private sealed class FixedPressure(double load) : IMemoryPressureSource
    {
        public MemoryPressureSample GetSample() => new(load);
    }

    private sealed class CountingExpiry : IExpiry<int, int>
    {
        internal int Created;

        public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration)
        {
            Interlocked.Increment(ref Created);
            return TimeSpan.FromMinutes(1);
        }

        public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration) =>
            currentDuration;

        public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration) =>
            currentDuration;
    }

    private sealed class EndlessExpiry : IExpiry<int, int>
    {
        public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration) =>
            TimeSpan.MaxValue;

        public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration) =>
            currentDuration;

        public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration) =>
            currentDuration;
    }

    private sealed class FailingClock : TimeProvider
    {
        private long _now = 1;
        private int _writer;
        private int _samples;
        internal int Failures;

        // The deadline timer's thread fails on every sample meanwhile.
        internal void FailAfterFirstSample()
        {
            _samples = 0;
            Volatile.Write(ref _writer, Environment.CurrentManagedThreadId);
        }

        internal void Recover() => Volatile.Write(ref _writer, 0);

        internal void Advance(TimeSpan time) => Interlocked.Add(ref _now, time.Ticks);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            int writer = Volatile.Read(ref _writer);
            if (writer != 0 && (Environment.CurrentManagedThreadId != writer || _samples++ > 0))
            {
                Interlocked.Increment(ref Failures);
                throw new IOException("clock");
            }
            return Volatile.Read(ref _now);
        }
    }

    private sealed class PolicyHold
    {
        internal Action? Held;
        internal Action? Reading;
        internal Action? Changing;
        internal Action? Recorded;
        internal Action? Published;

        // A stripe records its changes from the first time it finds the
        // policy busy. Reach every stripe while another caller owns it.
        internal async Task BufferWrites(CacheEngine<int, int> engine)
        {
            await using var hold = new BlockingTestHook(Watchdog);
            Held = hold.Invoke;
            Task owner = Task.Run(engine.CleanUp);
            await hold.Entered.WaitAsync(Watchdog);
            Held = null;
            for (int key = 1_000; key < 1_016; key++)
                engine.Put(key, 1);
            hold.Release();
            await owner.WaitAsync(Watchdog);
            hold.TimedOut.Should().BeFalse();
            engine.GetPolicyWriteBufferStatistics().Enqueued.Should().Be(16);
            engine.Clear();
        }
    }
}
