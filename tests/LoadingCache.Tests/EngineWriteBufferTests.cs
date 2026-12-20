using System.Collections.Concurrent;
using FluentAssertions;
using LoadingCache.Maintenance;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class EngineWriteBufferTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public void FixedExpiryClearIsolatesReinsertedMappingsFromOldDeadlines(
        bool access,
        bool refresh
    )
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var scheduler = new ControlledScheduler();
        var duration = TimeSpan.FromSeconds(10);
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 512,
                SupportsRefresh = refresh,
                SupportsBulkLoading = refresh,
                TimeProvider = clock,
                ExpireAfterAccess = access ? duration : null,
                ExpireAfterWrite = access ? null : duration,
                RecordStatistics = true,
                MaintenanceScheduler = scheduler,
                MaintenanceWriteBufferCapacity = 512,
            }
        );
        const int count = 300;
        for (int i = 0; i < count; i++)
            engine.Put(i, i);
        scheduler.RunAll();
        engine.AssertInvariants();
        clock.Advance(TimeSpan.FromSeconds(6));

        engine.Clear();
        scheduler.RunAll();
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ClearedRemovals.Should().Be(count);
        engine.AssertInvariants();

        // The old bucket becomes due before the replacement mapping.
        engine.Put(0, 800);
        scheduler.RunAll();
        clock.Advance(TimeSpan.FromSeconds(4));
        engine.CleanUp();
        scheduler.RunAll();
        engine.Policy.TryGetQuietly(0, out int value).Should().BeTrue();
        value.Should().Be(800);
        engine.AssertInvariants();
        clock.Advance(TimeSpan.FromSeconds(6));
        engine.CleanUp();
        scheduler.RunAll();
        engine.TryGet(0, out _).Should().BeFalse();
        engine.EstimatedCount.Should().Be(0);
        engine.GetStatistics().ClearedRemovals.Should().Be(count);
        engine.GetStatistics().ExpiredRemovals.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ClearCountsEveryReadyMappingAndFencesPendingOperations(bool bulk)
    {
        var scheduler = new ControlledScheduler();
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 512,
                SupportsBulkLoading = bulk,
                MaintenanceScheduler = scheduler,
                MaintenanceReadStripeCount = 1,
                MaintenanceReadStripeCapacity = 512,
                MaintenanceWriteBufferCapacity = 512,
                RecordStatistics = true,
            }
        );
        for (int i = 0; i < 300; i++)
            engine.Put(i, i);
        scheduler.RunAll();
        engine.Put(300, 300);
        engine.Put(301, 301);
        for (int i = 0; i < 330; i++)
            engine.TryGet(i % 300, out _).Should().BeTrue();
        engine.GetPolicyReadBufferStatistics().Queued.Should().Be(330);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(2);

        engine.Clear();
        engine.EstimatedCount.Should().Be(0);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        engine.GetPolicyReadBufferStatistics().Queued.Should().Be(74);
        engine.Put(0, 900);
        engine.Put(300, 901);
        scheduler.RunAll();
        engine.CleanUp();
        scheduler.RunAll();
        engine.GetPolicyReadBufferStatistics().Queued.Should().Be(0);
        engine.GetStatistics().ClearedRemovals.Should().Be(302);
        engine.EstimatedCount.Should().Be(2);
        engine.Policy.Eviction!.WeightedSize.Should().Be(2);
        engine.TryGet(0, out int first).Should().BeTrue();
        first.Should().Be(900);
        engine.TryGet(300, out int last).Should().BeTrue();
        last.Should().Be(901);
        engine.AssertInvariants();
        engine.Clear();
        engine.Clear();
        engine.GetStatistics().ClearedRemovals.Should().Be(304);
    }

    [Test]
    [Arguments(3, false, false, 3)]
    [Arguments(256, false, false, 256)]
    [Arguments(300, false, false, 256)]
    [Arguments(3, true, false, 0)]
    [Arguments(3, false, true, 3)]
    public void IsolatedAdmissionReplaysOnlyAnAvailableBoundedReadBatch(
        int reads,
        bool explicitDrain,
        bool atSampleBoundary,
        int expectedReplays
    )
    {
        // Start at capacity after one overflow, with no background worker.
        const int capacity = 1024;
        var recent = new PolicyEntry(capacity);
        var observations = new List<int>();
        using var policy = new WindowTinyLfuEnginePolicy(
            maximum: capacity,
            maximumResidentCount: capacity,
            _ => observations.Add(recent.Observed),
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 512,
            deferWriteMaintenance: true,
            unitWeight: true
        );
        for (uint i = 0; i < capacity; i++)
        {
            policy.OnPublish(new PolicyEntry(i), 1);
            if ((i + 1) % 128 == 0)
                policy.FlushWrites();
        }

        policy.OnPublish(recent, 1);
        policy.CleanUp();
        observations.Should().Equal(0);
        // Leave exactly this batch and the next miss in the sample.
        int priorReads = atSampleBoundary ? 10 * capacity - (capacity + 1) - reads - 1 : 0;
        for (int remaining = priorReads; remaining > 0; remaining -= 256)
        {
            for (int i = 0; i < Math.Min(256, remaining); i++)
                policy.OnAccess(recent);
            policy.CleanUp();
        }
        for (int i = 0; i < reads; i++)
            policy.OnAccess(recent);
        if (explicitDrain)
            policy.RequestReadDrain();

        policy.OnPublish(new PolicyEntry(capacity + 1), 1);
        var snapshot = policy.GetReadBufferStatistics();
        snapshot.Dequeued.Should().Be(priorReads + expectedReplays);
        snapshot.Queued.Should().Be(reads - expectedReplays);
        bool deferred = explicitDrain || reads >= 256 || atSampleBoundary;
        policy.HasPendingWrites.Should().Be(deferred);
        observations.Count.Should().Be(deferred ? 1 : 2);

        policy.CleanUp();
        observations.Should().HaveCount(2);
        observations[1].Should().BePositive();
        policy.GetReadBufferStatistics().Queued.Should().Be(0);
        policy.ResidentCount.Should().Be(capacity);
        policy.AssertInvariants();
    }

    [Test]
    public void FullWriteQueueReplaysOneBoundedReadBatchBeforeChoosingVictims()
    {
        var first = new PolicyEntry(0);
        int observedAtFirstEviction = -1;
        using var policy = new WindowTinyLfuEnginePolicy(
            maximum: 4,
            maximumResidentCount: 4,
            _ =>
            {
                if (observedAtFirstEviction == -1)
                    observedAtFirstEviction = first.Observed;
            },
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 512,
            writeBufferCapacity: 2,
            unitWeight: true
        );

        policy.OnPublish(first, 1);
        for (uint i = 1; i < 4; i++)
            Add(i);
        policy.FlushWrites();
        for (int i = 0; i < 300; i++)
            policy.OnAccess(first);
        Add(4);
        Add(5);
        observedAtFirstEviction.Should().Be(-1);
        policy.GetReadBufferStatistics().Queued.Should().Be(300);
        Add(6);
        observedAtFirstEviction.Should().BePositive();
        policy.GetReadBufferStatistics().Dequeued.Should().Be(256);
        policy.GetReadBufferStatistics().Queued.Should().Be(44);
        policy.HasPendingWrites.Should().BeTrue();
        policy.CleanUp();
        policy.GetReadBufferStatistics().Queued.Should().Be(0);
        policy.ResidentCount.Should().Be(4);
        policy.AssertInvariants();
        return;

        void Add(uint hash) => policy.OnPublish(new PolicyEntry(hash), 1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task AStableFillingWriterCanAssistAtTheThresholdUntilPressureChanges(
        bool force,
        bool handoff
    )
    {
        var gate = new object();
        int evictions = 0;
        using var policy = new WindowTinyLfuEnginePolicy(
            maximum: 320,
            maximumResidentCount: 320,
            _ => evictions++,
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 4,
            coordinationGate: gate,
            deferWriteMaintenance: true,
            unitWeight: true
        );
        lock (gate)
        {
            var first = Add(0);
            for (uint i = 1; i < 256; i++)
            {
                Add(i);
                if ((i + 1) % 64 == 0)
                {
                    policy.GetWriteBufferStatistics().Queued.Should().Be(64);
                    policy.FlushWrites();
                }
            }
            for (uint i = 256; i < 319; i++)
                Add(i);
            policy.GetWriteBufferStatistics().Queued.Should().Be(63);
            policy.ShouldDeferWriteMaintenance.Should().BeTrue();
            policy.OnAccess(first);
            if (!handoff)
                Add(319, force);
        }
        if (handoff)
        {
            await Task
                .Factory.StartNew(
                    () =>
                    {
                        lock (gate)
                            Add(319);
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
                .WaitAsync(Watchdog, CancellationToken.None);
        }
        lock (gate)
        {
            policy.GetWriteBufferStatistics().Queued.Should().Be(force || handoff ? 64 : 0);
            policy.GetReadBufferStatistics().Queued.Should().Be(force || handoff ? 1 : 0);
            if (force || handoff)
                policy.CleanUp();
            policy.ResidentCount.Should().Be(320);
            evictions.Should().Be(0);
            Add(320);
            policy.ShouldDeferWriteMaintenance.Should().BeFalse();
            policy.GetWriteBufferStatistics().Queued.Should().Be(1);
            policy.FlushWrites();
            evictions.Should().Be(1);
            policy.AssertInvariants();
        }
        return;

        PolicyEntry Add(uint i, bool forceMaintenance = false)
        {
            var token = new PolicyEntry(i);
            policy.OnPublishLocked(token, 1);
            policy.AssistSingleWriteLocked(forceMaintenance);
            return token;
        }
    }

    [Test]
    public void SingleWriterAssistanceRespectsReadOrderingForcedRequestsAndClear()
    {
        var gate = new object();
        int evictions = 0;
        using var policy = new WindowTinyLfuEnginePolicy(
            maximum: 4,
            maximumResidentCount: 4,
            _ => evictions++,
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 4,
            coordinationGate: gate,
            deferWriteMaintenance: true
        );
        uint sequence = 0;
        lock (gate)
        {
            for (int i = 0; i < 4; i++)
                Add();
            policy.FlushWrites();
            for (int i = 0; i < 257; i++)
            {
                Add();
                policy.HasPendingWrites.Should().BeTrue();
                policy.FlushWrites();
            }
            var current = Add();
            policy.HasPendingWrites.Should().BeFalse();
            evictions.Should().Be(258);
            policy.ResidentCount.Should().Be(4);
            policy.OnAccess(current);
            var next = Add();
            // The writer must replay the observation before selecting a victim.
            policy.HasPendingWrites.Should().BeFalse();
            policy.GetReadBufferStatistics().Queued.Should().Be(0);
            policy.GetReadBufferStatistics().Dequeued.Should().Be(1);
            evictions.Should().Be(259);
            // An explicit drain preempts this shortcut. A read-only pass
            // then resets the consecutive single-writer pressure count.
            policy.OnAccess(next);
            policy.RequestReadDrain();
            Add();
            policy.HasPendingWrites.Should().BeTrue();
            policy.GetReadBufferStatistics().Queued.Should().Be(1);
            policy.CleanUp();
            policy.GetReadBufferStatistics().Queued.Should().Be(0);
            policy.OnAccess(next);
            policy.CleanUp();
            Add();
            policy.HasPendingWrites.Should().BeTrue();
            policy.FlushWrites();
            for (int i = 0; i < 256; i++)
            {
                Add();
                policy.FlushWrites();
            }
            Add();
            policy.HasPendingWrites.Should().BeFalse();
            Add(force: true);
            policy.HasPendingWrites.Should().BeTrue();
            policy.FlushWrites();
            Add();
            policy.HasPendingWrites.Should().BeTrue();
            policy.FlushWrites();
            for (int i = 0; i < 260; i++)
            {
                Add();
                policy.FlushWrites();
            }
            Add();
            policy.HasPendingWrites.Should().BeFalse();
            policy.Clear();
            for (int i = 0; i < 4; i++)
                Add();
            policy.FlushWrites();
            Add();
            policy.HasPendingWrites.Should().BeTrue();
            policy.FlushWrites();
            policy.ResidentCount.Should().Be(4);
            policy.AssertInvariants();
        }
        return;

        PolicyEntry Add(bool force = false)
        {
            var token = new PolicyEntry(sequence++);
            policy.OnPublishLocked(token, 1);
            policy.AssistSingleWriteLocked(force);
            return token;
        }
    }

    [Test]
    public void FailedFallbackReleasesTheNewWriteReservation()
    {
        var incoming = new PolicyEntry(3);
        using var policy = new WindowTinyLfuEnginePolicy(
            maximum: 1,
            maximumResidentCount: 1,
            static _ => throw new InvalidOperationException("Controlled eviction failure."),
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 4,
            writeBufferCapacity: 1
        );
        policy.OnPublish(new PolicyEntry(1), 1);
        policy.FlushWrites();
        policy.OnPublish(new PolicyEntry(2), 1);
        policy
            .Invoking(owner => owner.OnPublish(incoming, 1))
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage("Controlled eviction failure.");
        incoming.PendingPolicyWrites.Should().Be(0);
        incoming.Node.Should().BeNull();
        policy.FlushWrites();
        policy.AssertInvariants();
    }

    [Test]
    public void QueuedWritesShareOneMaintenanceRequestAndRearmAfterDraining()
    {
        var scheduler = new ControlledScheduler();
        var engine = CreateEngine(scheduler, capacity: 8);
        using var cache = new Cache<int, string>(engine);
        for (int key = 0; key < 128; key++)
        {
            cache.Put(key, "value");
        }

        engine.GetMaintenanceStatistics().Requests.Should().Be(1);
        scheduler.Pending.Should().Be(1);
        engine.GetPolicyWriteBufferStatistics().Full.Should().BeGreaterThan(0);
        scheduler.RunAll();
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.Put(128, "next batch");
        engine.GetMaintenanceStatistics().Requests.Should().Be(2);
        scheduler.Pending.Should().Be(1);
        scheduler.RunAll();
        engine.AssertInvariants();
    }

    [Test]
    public void PolicySnapshotFlushDoesNotStrandTheFollowingWrite()
    {
        var scheduler = new ControlledScheduler();
        var engine = CreateEngine(scheduler);
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "first");
        cache.Policy.Eviction!.WeightedSize.Should().Be(1);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.Put(2, "following write");
        scheduler.RunAll();
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.Policy.Eviction.WeightedSize.Should().Be(2);
        engine.AssertInvariants();
    }

    [Test]
    public void ReadyMappingsAreVisibleBeforeDeferredPolicyWritesRun()
    {
        var scheduler = new ControlledScheduler();
        var engine = CreateEngine(scheduler);
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "ready");
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(1);
        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("ready");
        scheduler.Pending.Should().Be(1);
        cache.Statistics.WriteBufferBacklog.Should().Be(1);
        cache.Statistics.MaintenanceBacklog.Should().BeGreaterThanOrEqualTo(1);
        scheduler.RunAll();
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.Policy.Eviction!.WeightedSize.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void FullBufferAssistsWithoutLosingWritesOrExceedingTheDerivedCountBound(bool statistics)
    {
        const int maximum = 2;
        const int capacity = 2;
        var scheduler = new ControlledScheduler();
        var engine = CreateEngine(
            scheduler,
            maximum: maximum,
            capacity: capacity,
            statistics: statistics
        );
        using var cache = new Cache<int, string>(engine);
        for (int key = 0; key < 64; key++)
        {
            cache.Put(key, "value");
            engine.GetPolicyWriteBufferStatistics().Queued.Should().BeLessThanOrEqualTo(capacity);
            cache.EstimatedCount.Should().BeLessThanOrEqualTo(maximum + capacity + 1);
        }

        engine.GetPolicyWriteBufferStatistics().Full.Should().BeGreaterThan(0);
        if (statistics)
        {
            cache.Statistics.WriteBufferPressure.Should().BeGreaterThan(0);
        }
        else
        {
            cache.Statistics.WriteBufferPressure.Should().Be(0);
        }

        cache.CleanUp();
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.EstimatedCount.Should().BeLessThanOrEqualTo(maximum);
        cache.Policy.Eviction!.WeightedSize.Should().BeLessThanOrEqualTo(maximum);
        engine.AssertInvariants();
    }

    [Test]
    public async Task ConcurrentPublishersConvergeWithAStoppedConsumer()
    {
        var scheduler = new ControlledScheduler();
        var engine = CreateEngine(scheduler, maximum: 16, capacity: 2);
        using var cache = new Cache<int, string>(engine);
        await Task.WhenAll(StartPublishers(cache)).WaitAsync(Watchdog, CancellationToken.None);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().BeLessThanOrEqualTo(2);
        cache.EstimatedCount.Should().BeLessThanOrEqualTo(19);
        cache.CleanUp();
        cache.EstimatedCount.Should().BeLessThanOrEqualTo(16);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public void QueuedAddRemoveAndReplacementOnlyAffectTheirExactEntries()
    {
        var scheduler = new ControlledScheduler();
        var engine = CreateEngine(scheduler, capacity: 8);
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "old");
        cache.Invalidate(1).Should().BeTrue();
        cache.Put(1, "replacement");
        cache.Put(2, "other");
        scheduler.RunAll();
        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("replacement");
        cache.Policy.Eviction!.WeightedSize.Should().Be(2);
        cache.EstimatedCount.Should().Be(2);
        engine.AssertInvariants();
    }

    [Test]
    public void ClearDiscardsOldEpochWritesWithoutTurningThemIntoSizeEvictions()
    {
        var scheduler = new ControlledScheduler();
        var engine = CreateEngine(scheduler, maximum: 2, capacity: 8, statistics: true);
        using var cache = new Cache<int, string>(engine);
        for (int key = 0; key < 4; key++)
        {
            cache.Put(key, "old");
        }

        cache.Clear();
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.Statistics.SizeRemovals.Should().Be(0);
        cache.Statistics.ClearedRemovals.Should().Be(4);
        cache.Put(1, "new epoch");
        scheduler.RunAll();
        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("new epoch");
        cache.EstimatedCount.Should().Be(1);
        cache.Policy.Eviction!.WeightedSize.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    public void DisposeReleasesPendingWritesAndMakesAnOldWorkerHarmless()
    {
        var scheduler = new ControlledScheduler();
        var engine = CreateEngine(scheduler);
        var cache = new Cache<int, string>(engine);
        cache.Put(1, "queued");
        cache.Dispose();
        scheduler.RunAll();
        var buffer = engine.GetPolicyWriteBufferStatistics();
        buffer.IsDisposed.Should().BeTrue();
        buffer.Queued.Should().Be(0);
        engine.GetMaintenanceStatistics().State.Should().Be(MaintenanceCoordinatorState.Disposed);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void RejectedOrInlineSchedulingRunsOutsideTheEngineLocks(bool inline)
    {
        var scheduler = new ControlledScheduler
        {
            Inline = inline,
            AcceptLimit = inline ? int.MaxValue : 0,
        };
        var engine = CreateEngine(scheduler);
        scheduler.IsCacheLockHeld = () => engine.IsCoordinationLockHeldForTesting;
        using var cache = new Cache<int, string>(engine);
        for (int key = 0; key < 8; key++)
        {
            cache.Put(key, "value");
        }

        scheduler.ObservedCacheLock.Should().BeFalse();
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.EstimatedCount.Should().BeLessThanOrEqualTo(4);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LastWriteDuringWorkerExitSurvivesAnAcceptedOrRejectedRearm(bool rejectRearm)
    {
        var scheduler = new ControlledScheduler { AcceptLimit = rejectRearm ? 1 : int.MaxValue };
        await using var hook = new BlockingTestHook(Watchdog);
        var engine = CreateEngine(
            scheduler,
            hooks: new LoadingCacheTestHooks { AfterPolicyMaintenance = hook.Invoke },
            maxPasses: 1
        );
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "first");
        Task worker = Task.Run(scheduler.RunNext, CancellationToken.None);
        try
        {
            await hook.Entered.WaitAsync(Watchdog, CancellationToken.None);
            cache.Put(2, "last write");
            engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(1);
        }
        finally
        {
            hook.Release();
            await worker.WaitAsync(Watchdog, CancellationToken.None);
        }

        scheduler.RunAll();
        hook.TimedOut.Should().BeFalse();
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.Policy.Eviction!.WeightedSize.Should().Be(2);
        if (rejectRearm)
        {
            engine.GetMaintenanceStatistics().ScheduleRejections.Should().BeGreaterThan(0);
        }

        engine.AssertInvariants();
    }

    [Test]
    public void FailedMaintenancePassUsesTheReliableWriteFallback()
    {
        var scheduler = new ControlledScheduler();
        var hooks = new LoadingCacheTestHooks
        {
            BeforePolicyMaintenance = () =>
                throw new InvalidOperationException("injected maintenance fault"),
        };
        var engine = CreateEngine(scheduler, hooks: hooks);
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "ready");
        scheduler.RunAll();
        engine.GetMaintenanceStatistics().DrainFaults.Should().BeGreaterThan(0);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.Policy.Eviction!.WeightedSize.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    public void ExpirationIsAuthoritativeEvenWhenTheAddEventHasNotRun()
    {
        var time = new FakeTimeProvider();
        var scheduler = new ControlledScheduler();
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 4,
                MaxConcurrentLoads = 4,
                TimeProvider = time,
                ExpireAfterWrite = TimeSpan.FromSeconds(1),
                MaintenanceScheduler = scheduler,
                MaintenanceWriteBufferCapacity = 8,
            }
        );
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "expired");
        time.Advance(TimeSpan.FromSeconds(1));
        cache.TryGet(1, out _).Should().BeFalse();
        cache.Put(1, "new");
        scheduler.RunAll();
        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("new");
        cache.Policy.Eviction!.WeightedSize.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(0L)]
    [Arguments(7L)]
    [Arguments(11L)]
    [Arguments(long.MaxValue)]
    public async Task RefreshWeightUpdatesRemainTrackedOrRemoveTheOversizedVersion(long weight)
    {
        var scheduler = new ControlledScheduler();
        var engine = new CacheEngine<int, long>(
            new CacheEngineOptions<int, long>
            {
                MaximumWeight = 10,
                MaximumResidentCount = 4,
                Weigher = static (_, value) => value,
                MaxConcurrentLoads = 2,
                MaintenanceScheduler = scheduler,
                MaintenanceWriteBufferCapacity = 8,
            }
        );
        await using var cache = new AsyncLoadingCache<int, long>(
            engine,
            static (_, _) => Task.FromResult(1L),
            (_, _, _) => Task.FromResult(weight)
        );
        (await cache.GetAsync(1)).Should().Be(1);
        cache.CleanUp();
        (await cache.RefreshAsync(1)).Should().Be(weight);
        if (weight > 10)
        {
            cache.TryGet(1, out _).Should().BeFalse();
        }

        scheduler.RunAll();
        cache.CleanUp();
        cache.Policy.Eviction!.WeightedSize.Should().Be(weight > 10 ? 0 : weight);
        cache.EstimatedCount.Should().Be(weight > 10 ? 0 : 1);
        cache.Policy.Eviction.Coldest(4).Count.Should().Be((int)cache.EstimatedCount);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public async Task SeveralRefreshesBeforeReplayUseOnlyTheLatestValueWeight()
    {
        var scheduler = new ControlledScheduler();
        var engine = new CacheEngine<int, long>(
            new CacheEngineOptions<int, long>
            {
                MaximumWeight = 10,
                MaximumResidentCount = 4,
                Weigher = static (_, value) => value,
                MaxConcurrentLoads = 2,
                MaintenanceScheduler = scheduler,
                MaintenanceWriteBufferCapacity = 8,
            }
        );
        await using var cache = new AsyncLoadingCache<int, long>(
            engine,
            static (_, _) => Task.FromResult(1L),
            static (_, oldValue, _) => Task.FromResult(oldValue + 2)
        );
        (await cache.GetAsync(1)).Should().Be(1);
        cache.CleanUp();
        (await cache.RefreshAsync(1)).Should().Be(3);
        (await cache.RefreshAsync(1)).Should().Be(5);
        (await cache.RefreshAsync(1)).Should().Be(7);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(3);
        scheduler.RunAll();
        cache.TryGet(1, out long value).Should().BeTrue();
        value.Should().Be(7);
        cache.Policy.Eviction!.WeightedSize.Should().Be(7);
        cache.Policy.Eviction.Coldest(4).Should().ContainSingle();
        engine.AssertInvariants();
    }

    [Test]
    public void WeightedAndZeroWeightWritesRemainBoundedWithAStoppedConsumer()
    {
        const int residentMaximum = 4;
        const int bufferCapacity = 2;
        var scheduler = new ControlledScheduler();
        var engine = new CacheEngine<int, long>(
            new CacheEngineOptions<int, long>
            {
                MaximumWeight = 10,
                MaximumResidentCount = residentMaximum,
                Weigher = static (_, value) => value,
                MaxConcurrentLoads = 2,
                MaintenanceScheduler = scheduler,
                MaintenanceWriteBufferCapacity = bufferCapacity,
            }
        );
        using var cache = new Cache<int, long>(engine);
        for (int key = 0; key < 128; key++)
        {
            cache.Put(key, key % 2 == 0 ? 0 : 6);
            cache.EstimatedCount.Should().BeLessThanOrEqualTo(residentMaximum + bufferCapacity + 1);
        }

        cache.Policy.Eviction!.SetMaximum(3);
        cache.CleanUp();
        cache.Policy.Eviction.WeightedSize.Should().BeLessThanOrEqualTo(3);
        cache.EstimatedCount.Should().BeLessThanOrEqualTo(residentMaximum);
        cache.Policy.Eviction.Coldest(residentMaximum).Count.Should().Be((int)cache.EstimatedCount);
        engine.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        engine.AssertInvariants();
    }

    private static IEnumerable<Task> StartPublishers(Cache<int, string> cache) =>
        Enumerable
            .Range(0, 8)
            .Select(producer =>
                Task.Run(
                    () =>
                    {
                        for (int index = 0; index < 128; index++)
                        {
                            cache.Put(producer * 128 + index, "value");
                        }
                    },
                    CancellationToken.None
                )
            );

    private static CacheEngine<int, string> CreateEngine(
        ControlledScheduler scheduler,
        int maximum = 4,
        int capacity = 4,
        bool statistics = false,
        LoadingCacheTestHooks? hooks = null,
        int maxPasses = 32
    ) =>
        new(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = maximum,
                MaxConcurrentLoads = 4,
                MaintenanceScheduler = scheduler,
                MaintenanceWriteBufferCapacity = capacity,
                MaintenanceMaxPasses = maxPasses,
                RecordStatistics = statistics,
                TestHooks = hooks,
            }
        );

    private sealed class ControlledScheduler : IMaintenanceScheduler
    {
        private readonly ConcurrentQueue<Action> _callbacks = new();
        private int _scheduleCalls;
        internal int AcceptLimit { get; init; } = int.MaxValue;
        internal bool Inline { get; init; }
        internal Func<bool>? IsCacheLockHeld { get; set; }
        internal bool ObservedCacheLock { get; private set; }
        internal int Pending => _callbacks.Count;

        public bool TrySchedule(Action callback)
        {
            ObservedCacheLock |= IsCacheLockHeld?.Invoke() == true;
            int call = Interlocked.Increment(ref _scheduleCalls);
            if (call > AcceptLimit)
            {
                return false;
            }

            if (Inline)
            {
                callback();
            }
            else
            {
                _callbacks.Enqueue(callback);
            }

            return true;
        }

        internal void RunNext()
        {
            _callbacks.TryDequeue(out var callback).Should().BeTrue();
            callback!();
        }

        internal void RunAll()
        {
            int budget = 128;
            while (_callbacks.TryDequeue(out var callback))
            {
                if (--budget == 0)
                {
                    throw new InvalidOperationException("Maintenance did not quiesce.");
                }

                callback();
            }
        }
    }
}
