using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class DynamicExpirationTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task LateAdmissionCanLowerTheSelectedVictimsExpirationBound(
        bool weighted,
        bool access
    )
    {
        const int capacity = 512;
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        Action? pause = null;
        await using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = weighted ? null : capacity,
                MaximumWeight = weighted ? 2 * capacity : null,
                MaximumResidentCount = weighted ? 2 * capacity : null,
                Weigher = weighted ? static (_, _) => 2 : null,
                TimeProvider = clock,
                ExpireAfterAccess = 20 * Second,
                ExpireAfterWrite = 20 * Second,
                RecordStatistics = true,
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeEntryPublicationCommit = _ =>
                        Interlocked.Exchange(ref pause, null)?.Invoke(),
                },
            }
        );
        // Grow the directory before stopping a writer. Empty the index so
        // every occupied slot will have a later lower bound than key 1.
        for (int i = 0; i < capacity; i++)
            engine.Put(2 * i, i);
        for (int i = 0; i < capacity; i++)
            engine.Invalidate(2 * i);
        engine.CleanUp();

        pause = paused.Invoke;
        var first = Task.Run(() => engine.Put(1, 1));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            clock.Advance(2 * Second);
            await Task.Run(() =>
                {
                    for (int i = 0; i < capacity; i++)
                        engine.Put(2 * (capacity + i), i);
                })
                .WaitAsync(Watchdog);
            first.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            await first.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(capacity);
        engine.Policy.TryGetQuietly(1, out _).Should().BeTrue();
        Policy(engine, access).SetDuration(3 * Second);
        clock.Advance(Second);
        engine.CleanUp();
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
        engine.EstimatedCount.Should().Be(capacity - 1);
        Policy(engine, access).SetDuration(20 * Second);
        engine.Policy.TryGetQuietly(1, out _).Should().BeFalse();
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void RepeatedTimedHitsKeepDeadlinesAndRecoverFullFeedbackUnderPressure(bool shrink)
    {
        var clock = new FakeTimeProvider();
        var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumWeight = 4096,
                MaximumResidentCount = 2048,
                Weigher = static (_, _) => 1,
                TimeProvider = clock,
                ExpireAfterAccess = 3 * Second,
                ExpireAfterWrite = 8 * Second,
                RecordStatistics = true,
            }
        );
        using var cache = new Cache<int, int>(engine);
        for (int key = 0; key < 1200; key++)
            cache.Put(key, key);
        cache.CleanUp();

        long Offers() => engine.GetPolicyReadBufferStatistics().Enqueued;
        long first = Offers();
        cache.TryGet(0, out _).Should().BeTrue();
        Offers().Should().Be(first + 1);
        cache.CleanUp();

        long warm = Offers();
        for (int i = 0; i < 32; i++)
        {
            clock.Advance(Second / 16);
            cache.TryGet(0, out _).Should().BeTrue();
            cache.Policy.ExpireAfterAccess!.GetExpiresAfter(0).Should().Be(3 * Second);
        }
        cache.Statistics.Hits.Should().Be(33);
        (Offers() - warm).Should().BeInRange(1, 8);
        cache.CleanUp();

        if (shrink)
            cache.Policy.Eviction.SetMaximum(1500);
        else
            for (int key = 1200; key < 1600; key++)
                cache.Put(key, key);
        cache.CleanUp();

        long busy = Offers();
        for (int i = 0; i < 32; i++)
        {
            clock.Advance(3 * Second / 16);
            bool found = cache.TryGet(0, out _);
            found.Should().Be(i != 31);
        }
        (Offers() - busy).Should().Be(31);
        cache.Statistics.Hits.Should().Be(64);
        cache.Statistics.Misses.Should().Be(1);
        cache.CleanUp();
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ADelayedWriterCannotBlockAnEditOrHideAnOlderDeadline(
        bool access,
        bool scheduler
    )
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        int changes = 0;
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeEntryPublicationCommit = _ =>
                {
                    if (Interlocked.Increment(ref changes) == 1)
                        paused.Invoke();
                },
            },
            scheduler
        );

        Task first = Task.Run(() => engine.Put(1, 1));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            clock.Advance(Second);
            await Task.Run(() =>
                {
                    Policy(engine, access).SetDuration(Second + Second);
                    engine.Put(2, 2);
                })
                .WaitAsync(Watchdog);
            first.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            await first.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        clock.Advance(Second);
        if (!scheduler)
            engine.CleanUp();
        engine.EstimatedCount.Should().Be(1);
        engine.Policy.TryGetQuietly(2, out _).Should().BeTrue();
        Policy(engine, access).SetDuration(TimeSpan.MaxValue);
        engine.TryGet(1, out _).Should().BeFalse();
        engine.AssertInvariants();
    }

    [Test]
    public async Task AWriterCanPublishWhileAnotherExpiredKeyIsBusy()
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks { BeforeEntryMutationCommit = _ => paused.Invoke() }
        );
        engine.Put(1, 1);
        engine.CleanUp();
        clock.Advance(Second);
        var invalidate = Task.Run(() => engine.Invalidate(1));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            await Task.Run(() =>
                {
                    engine.Policy.ExpireAfterWrite!.SetDuration(Second);
                    engine.Put(2, 2);
                })
                .WaitAsync(Watchdog);
            engine.TryGet(2, out _).Should().BeTrue();
            invalidate.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            await invalidate.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    public async Task ConcurrentDurationChangesPreserveBothClocksAndRefresh()
    {
        var clock = new CheckClock();
        await using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 128,
                TimeProvider = clock,
                ExpireAfterWrite = Second * 10,
                ExpireAfterAccess = Second * 10,
                RefreshAfterWrite = Second * 10,
            }
        );
        engine.Put(1, 1);
        await using var paused = new BlockingTestHook(Watchdog);
        // The writer of TTL has read the old policy and is computing the
        // guard band. Both other changes must survive its publication.
        clock.OnElapsed = paused.Invoke;
        var change = Task.Run(() => engine.Policy.ExpireAfterWrite!.SetDuration(Second * 4));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            engine.Policy.ExpireAfterAccess!.SetDuration(Second * 2);
            engine.Policy.RefreshAfterWrite!.SetDuration(Second);
        }
        finally
        {
            paused.Release();
            await change.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        engine.Policy.ExpireAfterWrite!.Duration.Should().Be(Second * 4);
        engine.Policy.ExpireAfterAccess!.Duration.Should().Be(Second * 2);
        engine.Policy.RefreshAfterWrite!.Duration.Should().Be(Second);
        clock.Now = Second.Ticks * 2;
        engine.Policy.TryGetQuietly(1, out _).Should().BeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChangingDurationDoesNotWaitForPolicyMaintenance(bool scheduler)
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks { BeforePolicyMaintenance = paused.Invoke },
            scheduler
        );
        engine.Put(1, 1);
        clock.Advance(Second);
        Task cleanup = Task.Run(engine.CleanUp);
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            await Task.Run(() => engine.Policy.ExpireAfterWrite!.SetDuration(Second))
                .WaitAsync(Watchdog);
            engine.Policy.TryGetQuietly(1, out _).Should().BeFalse();
            cleanup.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            await cleanup.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
    }

    [Test]
    [Arguments(false, "read")]
    [Arguments(true, "read")]
    [Arguments(false, "count")]
    [Arguments(true, "snapshot")]
    public async Task AnExtensionBeforeTheOldDeadlineCannotCauseATransientMiss(
        bool access,
        string operation
    )
    {
        var clock = new CheckClock();
        await using var engine = Create(clock);
        var policy = Policy(engine, access);
        policy.SetDuration(Second);
        engine.Put(1, 1);
        clock.Now = Second.Ticks / 2;
        await using var paused = new BlockingTestHook(Watchdog);
        clock.OnTimestamp = paused.Invoke;
        var reader = Task.Run(() =>
            operation switch
            {
                "read" => engine.TryGet(1, out var value) ? value : -1,
                "count" => engine.DictionaryCount(),
                "snapshot" => engine.DictionarySnapshot().Length,
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            }
        );
        try
        {
            // The reader has the old limit. Extend it before the old
            // deadline, then let the reader sample time at that deadline.
            await paused.Entered.WaitAsync(Watchdog);
            policy.SetDuration(Second * 2);
            clock.Now = Second.Ticks;
        }
        finally
        {
            paused.Release();
        }
        (await reader.WaitAsync(Watchdog)).Should().Be(1);
        paused.TimedOut.Should().BeFalse();
        engine.GetStatistics().ExpiredRemovals.Should().Be(0);
        engine.Policy.TryGetQuietly(1, out var live).Should().BeTrue();
        live.Should().Be(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnExtensionThatIsAlreadyExpiredCannotCreateAFreshInterval(bool insert)
    {
        var clock = new CheckClock();
        await using var engine = Create(clock);
        var policy = engine.Policy.ExpireAfterWrite!;
        policy.SetDuration(Second);
        engine.Put(1, 1);
        clock.Now = Second.Ticks;
        await using var paused = new BlockingTestHook(Watchdog);
        if (insert)
            clock.OnElapsed = paused.Invoke;
        else
            clock.AfterTimestamp = paused.Invoke;
        var action = Task.Run(() =>
            insert ? engine.DictionaryTryAdd(1, 2) : engine.Policy.TryGetQuietly(1, out _)
        );
        try
        {
            // At t=1 the limit is 1. At t=3 the limit becomes 2.
            // Combining the earlier sample with the later limit creates
            // a hit that was impossible at every point in this operation.
            await paused.Entered.WaitAsync(Watchdog);
            clock.Now = Second.Ticks * 3;
            policy.SetDuration(Second * 2);
        }
        finally
        {
            paused.Release();
        }
        (await action.WaitAsync(Watchdog)).Should().Be(insert);
        paused.TimedOut.Should().BeFalse();
        engine.Policy.TryGetQuietly(1, out var value).Should().Be(insert);
        if (insert)
            value.Should().Be(2);
    }

    [Test]
    public async Task ADelayedAccessCannotReviveAKeyAfterShortening()
    {
        var clock = new CheckClock();
        await using var engine = Create(clock);
        var policy = engine.Policy.ExpireAfterAccess!;
        policy.SetDuration(Second * 10);
        engine.Put(1, 1);
        engine.CleanUp();
        await using var paused = new BlockingTestHook(Watchdog);
        clock.OnTimestamp = paused.Invoke;
        var read = Task.Run(() => engine.TryGet(1, out _));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            clock.Now = Second.Ticks;
            policy.SetDuration(Second);
            engine.Policy.TryGetQuietly(1, out _).Should().BeFalse();
        }
        finally
        {
            paused.Release();
        }
        (await read.WaitAsync(Watchdog)).Should().BeFalse();
        paused.TimedOut.Should().BeFalse();
        engine.Policy.TryGetQuietly(1, out _).Should().BeFalse();
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExtensionDuringTheExpiryCheckRescuesTheCurrentValue(bool access)
    {
        var clock = new CheckClock();
        await using var engine = Create(clock);
        var policy = Policy(engine, access);
        policy.SetDuration(Second);
        engine.Put(1, 1);
        engine.CleanUp();
        clock.Now = Second.Ticks;

        // Stop in GetElapsedTime after acquiring the old duration, with
        // the key and entry both owned by the conditional insert.
        await using var paused = new BlockingTestHook(Watchdog);
        clock.OnElapsed = paused.Invoke;
        Task<bool> insert = Task.Run(() => engine.DictionaryTryAdd(1, 2));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            await Task.Run(() => policy.SetDuration(Second + Second)).WaitAsync(Watchdog);
        }
        finally
        {
            paused.Release();
        }
        (await insert.WaitAsync(Watchdog)).Should().BeFalse();
        paused.TimedOut.Should().BeFalse();
        engine.TryGet(1, out int value).Should().BeTrue();
        value.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ExtensionAfterTheExpiryClaimCannotExposeTheRetiringValue(bool supportsRefresh)
    {
        var clock = new FakeTimeProvider();
        Action? atCommit = null;
        using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeEntryMutationCommit = _ => Interlocked.Exchange(ref atCommit, null)?.Invoke(),
            },
            supportsRefresh: supportsRefresh
        );
        engine.Put(1, 1);
        engine.CleanUp();
        engine.Policy.ExpireAfterWrite!.SetDuration(Second);
        clock.Advance(Second);
        bool? hit = null;
        atCommit = () =>
        {
            engine.Policy.ExpireAfterWrite.SetDuration(Second + Second);
            hit = engine.TryGet(1, out _);
        };
        engine.CleanUp();
        hit.Should().BeFalse();
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void SchedulerTracksShorteningAndExtensionFromRecordedTime(bool access)
    {
        var clock = new FakeTimeProvider();
        using var engine = Create(clock, scheduler: true);
        engine.Put(1, 1);
        var policy = Policy(engine, access);
        clock.Advance(Second);
        policy.SetDuration(Second + Second);
        policy.SetDuration(TimeSpan.MaxValue);
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(1);
        policy.SetDuration(Second * 3);
        clock.Advance(Second - TimeSpan.FromTicks(1));
        engine.Policy.TryGetQuietly(1, out _).Should().BeTrue();
        clock.Advance(TimeSpan.FromTicks(1));
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ExtensionKeepsAnEarlierWakeupAndRechecksTheCurrentLimit(bool access)
    {
        var clock = new FakeTimeProvider();
        int arms = 0;
        using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeExpirationTimerArm = () => Interlocked.Increment(ref arms),
            },
            scheduler: true
        );
        var limit = Policy(engine, access);
        engine.Put(1, 1);
        limit.SetDuration(Second * 2);
        int installed = arms;
        clock.Advance(Second);
        limit.SetDuration(TimeSpan.MaxValue);
        limit.SetDuration(Second * 4);
        limit.SetDuration(Second * 3);
        arms.Should().Be(installed);

        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(1);
        engine.Policy.TryGetQuietly(1, out _).Should().BeTrue();
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
    }

    [Test]
    public void AShorterLimitOnTheOtherClockCanAdvanceTheAlarm()
    {
        var clock = new FakeTimeProvider();
        using var engine = Create(clock, scheduler: true);
        engine.Put(1, 1);
        engine.Policy.ExpireAfterWrite!.SetDuration(Second * 4);
        engine.Policy.ExpireAfterWrite.SetDuration(Second * 6);
        clock.Advance(Second);
        engine.Policy.ExpireAfterAccess!.SetDuration(Second * 2);
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void EarlierAlarmCoversRenewalsAndLaterLoads(bool access)
    {
        var clock = new FakeTimeProvider();
        int arms = 0;
        using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeExpirationTimerArm = () => Interlocked.Increment(ref arms),
            },
            scheduler: true
        );
        Policy(engine, access).SetDuration(Second * 2);
        engine.Put(1, 1);
        int installed = arms;
        clock.Advance(Second);
        engine.Put(1, 2);
        engine.GetOrAdd(2, key => key).Should().Be(2);
        engine.Put(3, 3);
        arms.Should().Be(installed);

        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(3);
        engine.Policy.TryGetQuietly(1, out int value).Should().BeTrue();
        value.Should().Be(2);
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ExpiredRemovals.Should().Be(3);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false, 1)]
    [Arguments(true, 1)]
    [Arguments(false, 256)]
    [Arguments(true, 256)]
    [Arguments(false, 1536)]
    [Arguments(true, 1536)]
    public async Task ExpirationKeepsPaceWithCapturedPublications(bool access, int writes)
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        Action? onPass = null;
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforePolicyMaintenance = () => Interlocked.Exchange(ref onPass, null)?.Invoke(),
                WritePacingClock = new FakeTimeProvider(),
                InitialWriteCursor = int.MaxValue - 1,
            },
            maximumSize: 65_536
        );
        Policy(engine, access).SetDuration(Second);
        int initial = Math.Max(1024, writes);
        for (int key = 0; key < initial; key++)
            engine.Put(key, key);
        // Grow the directory before blocking policy. A resize also needs
        // the gate and would prevent the whole burst from reaching replay.
        for (int key = initial; key < initial + writes; key++)
            engine.Put(key, key);
        for (int key = initial; key < initial + writes; key++)
            engine.Invalidate(key);

        // The initial cleanup has already sampled the clock. Keep the
        // consumer parked while a burst fills the previously empty journals.
        onPass = paused.Invoke;
        var cleanup = Task.Run(engine.CleanUp);
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            clock.Advance(Second);
            await Task.Run(() =>
                {
                    for (int key = initial; key < initial + writes; key++)
                        engine.Put(key, key);
                })
                .WaitAsync(Watchdog);
            cleanup.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            await cleanup.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();

        // Reading the applied weight replays one batch. It does not run
        // an additional, explicit expiration pass.
        engine.GetStatistics().WriteBufferBacklog.Should().Be(writes);
        int expired = writes == 1 ? 128 : initial;
        engine.Policy.Eviction!.WeightedSize.Should().Be(initial - expired + writes);
        engine.GetStatistics().ExpiredRemovals.Should().Be(expired);
        engine.GetStatistics().WriteBufferBacklog.Should().Be(0);
        engine.Policy.TryGetQuietly(initial, out int fresh).Should().BeTrue();
        fresh.Should().Be(initial);
        engine.AssertInvariants();
    }

    [Test]
    public async Task ScheduledPublicationsCanFinishAheadOfPolicyReplay()
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforePolicyMaintenance = paused.Invoke,
                // Only the expiry alarm can wake the idle cache after the gate opens.
                WritePacingClock = new FakeTimeProvider(),
            },
            scheduler: true
        );
        var cleanup = Task.Run(engine.CleanUp);
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            await Task.Run(() =>
                {
                    engine.Put(1, 1);
                    engine.Policy.ExpireAfterAccess!.SetDuration(Second * 2);
                    clock.Advance(Second);
                    engine.GetOrAdd(2, key => key).Should().Be(2);
                    engine.Put(2, 3);
                })
                .WaitAsync(Watchdog);
            cleanup.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            await cleanup.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(1);
        engine.Policy.TryGetQuietly(2, out int value).Should().BeTrue();
        value.Should().Be(3);
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public void ANewPublicationRetriesAnUnconfirmedAlarm()
    {
        var clock = new FakeTimeProvider();
        Action? beforeArm = null;
        using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeExpirationTimerArm = () =>
                    Interlocked.Exchange(ref beforeArm, null)?.Invoke(),
            },
            scheduler: true
        );
        engine.Put(1, 1);
        beforeArm = () => throw new IOException("Timer rejected");
        Action shorten = () => engine.Policy.ExpireAfterWrite!.SetDuration(Second);
        shorten.Should().ThrowExactly<IOException>();
        engine.Put(1, 2);
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
    }

    [Test]
    public void RetryingTheSameDurationRearmsAfterATimerFailure()
    {
        var clock = new FakeTimeProvider();
        Action? beforeArm = null;
        using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeExpirationTimerArm = () =>
                    Interlocked.Exchange(ref beforeArm, null)?.Invoke(),
            },
            scheduler: true
        );
        engine.Put(1, 1);
        var policy = engine.Policy.ExpireAfterWrite!;
        beforeArm = () => throw new InvalidOperationException("Timer rejected");
        Action set = () => policy.SetDuration(Second);
        set.Should().ThrowExactly<InvalidOperationException>().WithMessage("Timer rejected");
        policy.Duration.Should().Be(Second);
        set();
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WritersCoveredByASubmissionOnlyNeedARetryOnFailure(bool fail)
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        Action? beforeArm = null;
        int arms = 0;
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeExpirationTimerArm = () =>
                {
                    Interlocked.Increment(ref arms);
                    Interlocked.Exchange(ref beforeArm, null)?.Invoke();
                },
            },
            scheduler: true
        );
        engine.Put(1, 1);
        int installed = arms;
        beforeArm = () =>
        {
            paused.Invoke();
            if (fail)
                throw new IOException("Timer rejected");
        };
        Task edit = Task.Run(() => engine.Policy.ExpireAfterWrite!.SetDuration(Second));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            await Task.Run(() =>
                {
                    engine.Put(1, 2);
                    engine.Put(2, 2);
                })
                .WaitAsync(Watchdog);
            edit.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            if (fail)
                await edit.Awaiting(t => t.WaitAsync(Watchdog))
                    .Should()
                    .ThrowExactlyAsync<IOException>();
            else
                await edit.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        arms.Should().Be(installed + (fail ? 2 : 1));
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void AFailingSubmissionCannotBeKeptAliveByCoveredWrites(bool bulk)
    {
        var clock = new FakeTimeProvider();
        Action? beforeArm = null;
        using var engine = Create(
            clock,
            new LoadingCacheTestHooks { BeforeExpirationTimerArm = () => beforeArm?.Invoke() },
            scheduler: true,
            bulk: bulk
        );
        engine.Put(1, 1);
        int attempts = 0;
        beforeArm = () =>
        {
            if (++attempts < 4)
                engine.Put(1, attempts);
            throw new IOException("Timer rejected");
        };
        Action shorten = () => engine.Policy.ExpireAfterWrite!.SetDuration(Second);
        shorten.Should().ThrowExactly<IOException>();
        attempts.Should().Be(2);
        beforeArm = null;
        shorten();
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
    }

    [Test]
    public async Task ABusyTimerCannotHoldAnotherWriterOrOverwriteTheNewDeadline()
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        Action? beforeArm = null;
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeExpirationTimerArm = () =>
                    Interlocked.Exchange(ref beforeArm, null)?.Invoke(),
            },
            scheduler: true
        );
        engine.Put(1, 1);
        beforeArm = paused.Invoke;
        var oldArm = Task.Run(() => engine.Policy.ExpireAfterWrite!.SetDuration(Second * 3));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            clock.Advance(Second);
            await Task.Run(() =>
                {
                    engine.Put(2, 2);
                    engine.Policy.ExpireAfterWrite!.SetDuration(Second * 2);
                })
                .WaitAsync(Watchdog);
            oldArm.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            await oldArm.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(1);
        engine.Policy.TryGetQuietly(2, out _).Should().BeTrue();
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
    }

    [Test]
    [Arguments("load", 1)]
    [Arguments("refresh", 1)]
    [Arguments("bulk", 2)]
    [Arguments("failure", 0)]
    public async Task AFlightSubmitsItsOwnTimerWhileAnEditIsPaused(string operation, int retained)
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        Action? beforeArm = null;
        await using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 8,
                TimeProvider = clock,
                ExpireAfterWrite = TimeSpan.MaxValue,
                EnableExpirationScheduler = true,
                SupportsBulkLoading = operation == "bulk",
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeExpirationTimerArm = () =>
                        Interlocked.Exchange(ref beforeArm, null)?.Invoke(),
                },
            }
        );
        if (operation == "refresh")
            engine.Put(1, -1);

        // With an empty cache the paused edit will submit an infinite
        // delay. Its late return must not cancel the new flight's alarm.
        beforeArm = paused.Invoke;
        Task edit = Task.Run(() => engine.Policy.ExpireAfterWrite!.SetDuration(Second * 2));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            clock.Advance(Second);
            await Task.Run(Publish).WaitAsync(Watchdog);
            edit.IsCompleted.Should().BeFalse();
        }
        finally
        {
            paused.Release();
            await edit.WaitAsync(Watchdog);
        }
        paused.TimedOut.Should().BeFalse();
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(retained);
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();

        async Task Publish()
        {
            switch (operation)
            {
                case "bulk":
                    engine
                        .GetAll([1, 2], k => k, null, keys => keys.ToDictionary(k => k))
                        .Should()
                        .HaveCount(2);
                    break;
                case "refresh":
                    int value = await engine.RefreshAsync(
                        1,
                        (_, _) => Task.FromResult(-1),
                        (k, _, _) => Task.FromResult(k)
                    );
                    value.Should().Be(1);
                    break;
                case "failure":
                    beforeArm = () => throw new IOException("Timer rejected");
                    Action load = () => engine.GetOrAdd(1, k => k);
                    load.Should().ThrowExactly<IOException>().WithMessage("Timer rejected");
                    break;
                default:
                    engine.GetOrAdd(1, k => k).Should().Be(1);
                    break;
            }
        }
    }

    [Test]
    [Arguments("original")]
    [Arguments("put")]
    [Arguments("refresh")]
    [Arguments("clear")]
    public async Task AFailedColdAlarmCanOnlyRollBackItsOwnPublication(string newer)
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        Action? beforeArm = null;
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeExpirationTimerArm = () =>
                    Interlocked.Exchange(ref beforeArm, null)?.Invoke(),
            },
            scheduler: true,
            supportsRefresh: newer == "refresh"
        );
        engine.Policy.ExpireAfterWrite!.SetDuration(Second * 2);
        beforeArm = () =>
        {
            paused.Invoke();
            throw new IOException("Cold timer rejected");
        };
        Task<int> owner = Task.Run(() => engine.GetOrAdd(1, _ => 11));
        try
        {
            await paused.Entered.WaitAsync(Watchdog);
            engine.ReservedLoadCount.Should().Be(1);
            engine.Policy.TryGetQuietly(1, out int original).Should().BeTrue();
            original.Should().Be(11);
            clock.Advance(Second);
            if (newer == "refresh")
            {
                int value = await engine.RefreshAsync(
                    1,
                    (_, _) => Task.FromResult(-1),
                    (_, _, _) => Task.FromResult(22)
                );
                value.Should().Be(22);
            }
            else if (newer != "original")
            {
                if (newer == "clear")
                    engine.Clear();
                engine.Put(1, 22);
            }
        }
        finally
        {
            paused.Release();
        }
        Func<Task> completion = () => owner.WaitAsync(Watchdog);
        await completion.Should().ThrowExactlyAsync<IOException>();
        paused.TimedOut.Should().BeFalse();
        engine.ReservedLoadCount.Should().Be(0);
        engine.GetStatistics().TotalLoadTime.Should().Be(TimeSpan.Zero);
        bool found = engine.Policy.TryGetQuietly(1, out int live);
        found.Should().Be(newer != "original");
        if (found)
            live.Should().Be(22);
        clock.Advance(Second * 2);
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public async Task AJoinedColdLoadSharesAnAlarmFailure()
    {
        var clock = new FakeTimeProvider();
        await using var paused = new BlockingTestHook(Watchdog);
        Action? beforeArm = null;
        await using var engine = Create(
            clock,
            new LoadingCacheTestHooks
            {
                BeforeExpirationTimerArm = () =>
                    Interlocked.Exchange(ref beforeArm, null)?.Invoke(),
            },
            scheduler: true
        );
        engine.Policy.ExpireAfterWrite!.SetDuration(Second);
        beforeArm = () => throw new IOException("Timer rejected");
        Task<int> owner = Task.Run(() => engine.GetOrAdd(1, _ =>
            {
                paused.Invoke();
                return 11;
            }));
        await paused.Entered.WaitAsync(Watchdog);
        Task<int> joiner = Task.Run(() => engine.GetOrAdd(1, _ => -1));
        try
        {
            SpinWait
                .SpinUntil(() => engine.GetStatistics().CoalescedWaiters == 1, Watchdog)
                .Should()
                .BeTrue();
        }
        finally
        {
            paused.Release();
        }
        Func<Task> first = () => owner.WaitAsync(Watchdog);
        Func<Task> second = () => joiner.WaitAsync(Watchdog);
        await first.Should().ThrowExactlyAsync<IOException>();
        await second.Should().ThrowExactlyAsync<IOException>();
        paused.TimedOut.Should().BeFalse();
        engine.GetStatistics().LoadsStarted.Should().Be(1);
        engine.ReservedLoadCount.Should().Be(0);
        engine.EstimatedCount.Should().Be(0);
        engine.GetOrAdd(1, _ => 22).Should().Be(22);
        clock.Advance(Second);
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RestoringAnExpiredRefreshRearmsTheScheduler(bool timeout)
    {
        var clock = new FakeTimeProvider();
        await using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 8,
                TimeProvider = clock,
                ExpireAfterWrite = Second,
                EnableExpirationScheduler = true,
                LoadTimeout = timeout ? Second * 2 : null,
            }
        );
        engine.Put(1, 1);
        var reload = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var refresh = engine
            .RefreshAsync(1, (_, _) => Task.FromResult(-1), (_, _, _) => reload.Task)
            .AsTask();
        try
        {
            clock.Advance(Second);
            engine.EstimatedCount.Should().Be(0);
            engine.Policy.ExpireAfterWrite!.SetDuration(Second * 4);
            if (timeout)
                clock.Advance(Second);
            else
                reload.SetException(new IOException());
            await Task.WhenAny(refresh).WaitAsync(Watchdog);
            refresh
                .Exception!.InnerException.Should()
                .BeOfType(timeout ? typeof(TimeoutException) : typeof(IOException));
            engine.EstimatedCount.Should().Be(1);
            clock.Advance(timeout ? Second * 2 : Second * 3);
            engine.EstimatedCount.Should().Be(0);
            engine.AssertInvariants();
        }
        finally
        {
            reload.TrySetResult(2);
        }
    }

    [Test]
    public void SchedulerDrainsAnOverdueBatchWithoutRunningItOnTheSetter()
    {
        var clock = new FakeTimeProvider();
        using var engine = Create(clock, scheduler: true);
        for (int i = 0; i < 512; i++)
            engine.Put(i, i);
        clock.Advance(Second);
        engine.Policy.ExpireAfterWrite!.SetDuration(Second);
        engine.EstimatedCount.Should().Be(512);
        for (int i = 0; i < 4; i++)
            clock.Advance(TimeSpan.FromMilliseconds(1));
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public void ShorteningBothClocksMakesMissesImmediateAndRetirementBounded()
    {
        var clock = new FakeTimeProvider();
        using var engine = Create(clock);
        const int count = 512;
        for (int i = 0; i < count; i++)
            engine.Put(i, i);
        engine.CleanUp();
        clock.Advance(Second);
        engine.Policy.ExpireAfterAccess!.SetDuration(Second);
        engine.Policy.ExpireAfterWrite!.SetDuration(Second);
        engine.EstimatedCount.Should().Be(count);
        engine.DictionaryCount().Should().Be(0);
        engine.CleanUp();
        long retained = engine.EstimatedCount;
        retained.Should().BeInRange(1, count - 1);
        engine.Policy.ExpireAfterAccess.SetDuration(TimeSpan.MaxValue);
        engine.DictionaryCount().Should().Be(0);
        engine.Policy.ExpireAfterWrite.SetDuration(TimeSpan.MaxValue);
        engine.DictionaryCount().Should().Be((int)retained);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(retained);
        engine.GetStatistics().ExpiredRemovals.Should().Be(count - retained);
        engine.AssertInvariants();
    }

    [Test]
    public void RenewedNeighboursCannotHideIdleKeysAfterAShrink()
    {
        var clock = new FakeTimeProvider();
        using var engine = Create(clock);
        const int count = 1024;
        for (int i = 0; i < count; i++)
            engine.Put(i, i);
        engine.CleanUp();
        clock.Advance(Second * 4);
        for (int i = 1; i < count; i += 2)
            engine.TryGet(i, out _).Should().BeTrue();

        var access = engine.Policy.ExpireAfterAccess!;
        access.SetDuration(Second * 2);
        engine.DictionaryCount().Should().Be(count / 2);
        for (int pass = 0; pass < 12 && engine.EstimatedCount > count / 2; pass++)
            engine.CleanUp();

        engine.EstimatedCount.Should().Be(count / 2);
        engine.GetStatistics().ExpiredRemovals.Should().Be(count / 2);
        access.SetDuration(TimeSpan.MaxValue);
        for (int i = 0; i < count; i++)
        {
            bool found = engine.Policy.TryGetQuietly(i, out var value);
            found.Should().Be((i & 1) != 0);
            if (found)
                value.Should().Be(i);
        }
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ReplayingRenewalsKeepsOneColdDeadlineReachable(bool access)
    {
        const int renewed = 4096;
        var clock = new FakeTimeProvider();
        using var engine = Create(clock, maximumSize: renewed + 1);
        for (int i = 0; i < renewed; i++)
            engine.Put(i, i);
        engine.CleanUp();
        clock.Advance(Second);
        engine.Put(renewed, renewed);
        engine.CleanUp();

        // Every recorded minimum originally precedes the lone cold key.
        // Replay the renewals in batches before shortening the duration.
        clock.Advance(Second * 4);
        for (int i = 0; i < renewed; i++)
        {
            if (access)
                engine.TryGet(i, out _).Should().BeTrue();
            else
                engine.Put(i, i + renewed);
            if ((i + 1) % 64 == 0)
                engine.CleanUp();
        }
        var policy = Policy(engine, access);
        policy.SetDuration(Second * 4);
        engine.Policy.TryGetQuietly(renewed, out _).Should().BeFalse();
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(renewed);
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
        policy.SetDuration(TimeSpan.MaxValue);
        engine.Policy.TryGetQuietly(renewed, out _).Should().BeFalse();
        for (int i = 0; i < renewed; i++)
        {
            engine.Policy.TryGetQuietly(i, out var value).Should().BeTrue();
            value.Should().Be(access ? i : i + renewed);
        }
        engine.AssertInvariants();
    }

    [Test]
    public void SparseSurvivorsKeepBothDeadlinesAcrossShrinkAndRefill()
    {
        var clock = new FakeTimeProvider();
        using var engine = Create(clock, maximumSize: 16384);
        for (int key = 0; key < 10240; key++)
            engine.Put(key, key);
        engine.CleanUp();

        for (int key = 0; key < 10240; key++)
            if (key % 32 != 0)
                engine.Invalidate(key).Should().BeTrue();
        clock.Advance(2 * Second);
        for (int key = 0; key < 10240; key += 64)
            engine.TryGet(key, out _).Should().BeTrue();
        engine.Policy.Eviction.SetMaximum(1024);
        engine.Policy.ExpireAfterWrite!.SetDuration(4 * Second);
        engine.Policy.ExpireAfterAccess!.SetDuration(3 * Second);
        for (int key = -704; key < 0; key++)
            engine.Put(key, key);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(1024);
        engine.AssertInvariants();

        clock.Advance(Second);
        engine.CleanUp();
        engine.CleanUp();
        engine.GetStatistics().ExpiredRemovals.Should().Be(160);
        for (int key = 0; key < 10240; key += 32)
            engine.Policy.TryGetQuietly(key, out _).Should().Be(key % 64 == 0);

        clock.Advance(Second);
        engine.CleanUp();
        engine.CleanUp();
        engine.GetStatistics().ExpiredRemovals.Should().Be(320);
        engine.EstimatedCount.Should().Be(704);
        for (int key = -704; key < 0; key++)
            engine.Policy.TryGetQuietly(key, out _).Should().BeTrue();
        engine.AssertInvariants();
        engine.Clear();
        engine.AssertInvariants();
    }

    [Test]
    public void WriteAndAccessDeadlinesFollowTheSameSurvivorsThroughChurn()
    {
        var clock = new FakeTimeProvider();
        using var engine = Create(clock, new LoadingCacheTestHooks { SpareCapacity = 2 });
        var ttl = engine.Policy.ExpireAfterWrite!;
        var tti = engine.Policy.ExpireAfterAccess!;

        for (int epoch = 1; epoch <= 2; epoch++)
        {
            for (int key = 0; key < 4096; key++)
                engine.Put(key, key);
            engine.CleanUp();
            engine.EstimatedCount.Should().Be(1024);
            engine.GetStatistics().SizeRemovals.Should().Be(epoch * 3072);

            // Touch every other survivor. Expiring the rest by access
            // must leave the original write ages of the survivors intact.
            clock.Advance(Second * 2);
            var survivors = engine.DictionarySnapshot();
            for (int i = 0; i < survivors.Length; i += 2)
                engine.TryGet(survivors[i].Key, out _).Should().BeTrue();
            clock.Advance(Second);
            tti.SetDuration(Second * 2);
            DrainTo(512);
            tti.SetDuration(TimeSpan.MaxValue);
            for (int i = 0; i < survivors.Length; i++)
                engine.Policy.TryGetQuietly(survivors[i].Key, out _).Should().Be((i & 1) == 0);

            // Fill the holes, then expire the touched set by write age.
            for (int key = 4096; key < 4608; key++)
                engine.Put(key, key);
            engine.CleanUp();
            ttl.SetDuration(Second * 3);
            DrainTo(512);
            ttl.SetDuration(TimeSpan.MaxValue);
            engine
                .DictionarySnapshot()
                .Select(pair => pair.Key)
                .Order()
                .Should()
                .Equal(Enumerable.Range(4096, 512));
            engine.GetStatistics().ExpiredRemovals.Should().Be(epoch * 1024);
            engine.Clear();
            engine.AssertInvariants();
        }

        void DrainTo(int count)
        {
            engine.DictionaryCount().Should().Be(count);
            for (int pass = 0; pass < 16 && engine.EstimatedCount > count; pass++)
                engine.CleanUp();
            engine.EstimatedCount.Should().Be(count);
            engine.AssertInvariants();
        }
    }

    [Test]
    public void ChurnAndEditsMatchRecordedAgesAcrossSignedTimestampWrap()
    {
        var clock = new CheckClock { Now = long.MaxValue - 2000 };
        using var engine = Create(clock);
        var random = new Random(419);
        var model = new Dictionary<int, (int Value, long Write, long Access)>();
        const int keys = 513;
        for (int round = 0; round < 80; round++)
        {
            // No coalescing or expiry during the burst. The model records
            // each access exactly and applies the shorter limits below.
            engine.Policy.ExpireAfterWrite!.SetDuration(TimeSpan.FromTicks(50_000));
            engine.Policy.ExpireAfterAccess!.SetDuration(TimeSpan.FromTicks(50_000));
            // Write bursts cross multiple growth boundaries. Invalidation
            // and renewal change the two orders independently.
            for (int step = 0; step < (round == 0 ? keys : 96); step++)
            {
                int key = round == 0 ? step : random.Next(keys);
                int action = round == 0 ? 0 : random.Next(5);
                if (action == 4)
                {
                    engine.Invalidate(key).Should().Be(model.Remove(key));
                }
                else if (action == 3)
                {
                    bool hit = model.TryGetValue(key, out var old);
                    engine.TryGet(key, out int value).Should().Be(hit);
                    if (hit)
                    {
                        value.Should().Be(old.Value);
                        model[key] = (value, old.Write, clock.Now);
                    }
                }
                else
                {
                    int value = random.Next();
                    engine.Put(key, value);
                    model[key] = (value, clock.Now, clock.Now);
                }
                clock.Now = unchecked(clock.Now + random.Next(6));
            }
            int ttl = random.Next(500, 4500);
            int tti = random.Next(500, 4500);
            engine.Policy.ExpireAfterWrite!.SetDuration(TimeSpan.FromTicks(ttl));
            engine.Policy.ExpireAfterAccess!.SetDuration(TimeSpan.FromTicks(tti));
            foreach (var (key, item) in model.ToArray())
            {
                if (
                    unchecked(clock.Now - item.Write) >= ttl
                    || unchecked(clock.Now - item.Access) >= tti
                )
                    model.Remove(key);
            }
            engine.DictionaryCount().Should().Be(model.Count);
            for (int pass = 0; pass < 6; pass++)
                engine.CleanUp();
            engine.Policy.ExpireAfterWrite.SetDuration(TimeSpan.MaxValue);
            engine.Policy.ExpireAfterAccess.SetDuration(TimeSpan.MaxValue);
            engine.EstimatedCount.Should().Be(model.Count);
            foreach (var (key, item) in model)
            {
                engine.Policy.TryGetQuietly(key, out var value).Should().BeTrue();
                value.Should().Be(item.Value);
            }
            engine.AssertInvariants();
        }
    }

    private static IFixedExpirationPolicy<int> Policy(CacheEngine<int, int> engine, bool access) =>
        (access ? engine.Policy.ExpireAfterAccess : engine.Policy.ExpireAfterWrite)!;

    private static CacheEngine<int, int> Create(
        TimeProvider clock,
        LoadingCacheTestHooks? hooks = null,
        bool scheduler = false,
        bool supportsRefresh = false,
        int maximumSize = 1024,
        bool bulk = false
    ) =>
        new(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = maximumSize,
                TimeProvider = clock,
                ExpireAfterWrite = TimeSpan.MaxValue,
                ExpireAfterAccess = TimeSpan.MaxValue,
                EnableExpirationScheduler = scheduler,
                RecordStatistics = true,
                SupportsRefresh = supportsRefresh,
                SupportsBulkLoading = bulk,
                TestHooks = hooks,
            }
        );

    [Test]
    public void AFirstWriteInsideNestedClockReadsPreservesExclusiveOwnership()
    {
        var clock = new CheckClock();
        using var engine = Create(clock, new LoadingCacheTestHooks { MonotonicCountClock = true });
        clock.OnTimestamp = () =>
        {
            clock.OnTimestamp = () => engine.Put(7, 11);
            engine.DictionaryCount().Should().Be(1);
        };
        engine.DictionaryCount().Should().Be(1);
        engine.TryGet(7, out int value).Should().BeTrue();
        value.Should().Be(11);
        engine.Clear();
        engine.DictionaryCount().Should().Be(0);
        engine.AssertInvariants();
    }

    private sealed class CheckClock : TimeProvider
    {
        internal long Now;
        internal Action? OnElapsed;
        internal Action? OnTimestamp;
        internal Action? AfterTimestamp;

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref OnTimestamp, null)?.Invoke();
            long captured = Now;
            Interlocked.Exchange(ref AfterTimestamp, null)?.Invoke();
            return captured;
        }

        public override long TimestampFrequency
        {
            get
            {
                Interlocked.Exchange(ref OnElapsed, null)?.Invoke();
                return TimeSpan.TicksPerSecond;
            }
        }
    }
}
