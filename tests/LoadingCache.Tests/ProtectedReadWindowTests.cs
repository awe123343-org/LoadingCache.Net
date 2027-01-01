using FluentAssertions;
using LoadingCache.Policy;

namespace LoadingCache.Tests;

public sealed class ProtectedReadWindowTests
{
    private const int Capacity = 65_536;

    [Test]
    public void ProtectedReadsCountImmediatelyAndCannotPromoteAReplacement()
    {
        using var cache = CacheBuilder.Create<int, int>(Capacity).RecordStatistics().Build();
        for (int i = 0; i < Capacity / 2; i++)
            cache.Put(i, i);
        cache.CleanUp();
        cache.TryGet(0, out _).Should().BeTrue();
        cache.TryGet(1, out _).Should().BeTrue();
        cache.Put(Capacity, Capacity);
        for (int i = 0; i < 7; i++)
            cache.TryGet(0, out _).Should().BeTrue();
        var snapshot = cache.Statistics;
        snapshot.Hits.Should().Be(9);
        snapshot.MaintenanceBacklog.Should().Be(7);
        snapshot.DroppedReadEvents.Should().Be(0);
        cache.Invalidate(0);
        cache.Put(0, 42);
        cache.CleanUp();

        cache.Statistics.MaintenanceBacklog.Should().Be(0);
        cache.Policy.Eviction!.Hottest(1).Should().ContainSingle().Which.Key.Should().Be(1);
        cache.Policy.TryGetQuietly(0, out int current).Should().BeTrue();
        current.Should().Be(42);
    }

    [Test]
    [Arguments("cleanup")]
    [Arguments("resize")]
    [Arguments("snapshot")]
    [Arguments("journal")]
    public void ADelayedGenerationCannotJoinAProtectedCount(string boundary)
    {
        var gate = new object();
        using var policy = Create(gate);
        var entries = Fill(policy, gate);
        var first = entries[0];
        first.Generation = PolicyEntry.MaxGeneration;
        first.BeginObserving();
        PolicyEntry.ProtectedSlot(first.Observed).Should().BeNegative();
        first.Observed = 0;

        policy.OnAccess(first, PolicyEntry.MaxGeneration);
        policy.OnAccess(entries[1]);
        lock (gate)
            policy.BeginChanges(inline: true);
        first.Generation.Should().Be(0);
        long enqueued = policy.GetReadBufferStatistics().Enqueued;
        policy.OnAccess(first, PolicyEntry.MaxGeneration);
        policy.PendingRecentHits.Should().Be(0);
        for (int i = 0; i < 15; i++)
            policy.OnAccess(first);
        policy.GetReadBufferStatistics().Enqueued.Should().Be(enqueued);
        policy.PendingRecentHits.Should().Be(15);

        switch (boundary)
        {
            case "cleanup":
                policy.RequestReadDrain(explicitCleanup: true);
                policy.CleanUp();
                break;
            case "resize":
                policy.SetMaximum(Capacity + 1, weighted: false);
                break;
            case "journal":
                lock (gate)
                    policy.BeginChanges();
                policy.OnAccess(first, PolicyEntry.MaxGeneration);
                policy.PendingRecentHits.Should().Be(15);
                policy
                    .Snapshot(hottest: true, 1)
                    .Should()
                    .ContainSingle()
                    .Which.Should()
                    .BeSameAs(first);
                break;
            case "snapshot":
                policy
                    .Snapshot(hottest: true, 1)
                    .Should()
                    .ContainSingle()
                    .Which.Should()
                    .BeSameAs(first);
                break;
        }
        policy.PendingRecentHits.Should().Be(0);
        policy.Snapshot(hottest: true, 1).Should().ContainSingle().Which.Should().BeSameAs(first);
        policy.AssertInvariants();
    }

    [Test]
    public void AnOrdinaryOfferSpillsTheCounterAndClearDiscardsTheOldWindow()
    {
        var gate = new object();
        using var policy = Create(gate);
        var old = Fill(policy, gate)[0];
        policy.OnAccess(old);
        lock (gate)
            policy.BeginChanges(inline: true);
        long enqueued = policy.GetReadBufferStatistics().Enqueued;
        for (int i = 0; i < 63; ++i)
            policy.OnAccess(old);
        policy.PendingRecentHits.Should().Be(63);
        policy.GetReadBufferStatistics().Enqueued.Should().Be(enqueued);
        policy.OnAccess(old);
        policy.GetReadBufferStatistics().Enqueued.Should().Be(enqueued + 1);
        lock (gate)
            policy.BeginChanges(inline: true);
        policy.PendingRecentHits.Should().Be(0);
        policy.OnAccess(old);
        policy.PendingRecentHits.Should().Be(1);
        policy.Clear();

        var replacement = Fill(policy, gate);
        policy.OnAccess(replacement[0]);
        policy.OnAccess(replacement[1]);
        lock (gate)
            policy.BeginChanges(inline: true);
        for (int i = 0; i < 20; i++)
            policy.OnAccess(old);
        policy.PendingRecentHits.Should().Be(0);
        policy.CleanUp();
        policy
            .Snapshot(hottest: true, 1)
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeSameAs(replacement[1]);
        policy.AssertInvariants();
    }

    [Test]
    public void AWorkerKeepsNewObservationsUntilExplicitCleanupOrAReadOnlyPass()
    {
        var gate = new object();
        using var policy = Create(gate);
        var hot = Fill(policy, gate)[0];

        policy.OnAccess(hot);
        lock (gate)
        {
            policy.BeginChanges();
            policy.Reconcile(new PolicyEntry(), retired: false);
            policy.FinishChanges();
            policy.CleanUp(replayedWrites: true);
        }

        policy.OnAccess(hot);
        policy.PendingRecentHits.Should().Be(1);
        policy.CleanUp();
        policy.PendingRecentHits.Should().Be(0);

        policy.OnAccess(hot);
        lock (gate)
            policy.BeginChanges();
        policy.OnAccess(hot);
        policy.PendingRecentHits.Should().Be(1);
        policy.RequestReadDrain(explicitCleanup: true);
        policy.CleanUp(replayedWrites: true);
        policy.PendingRecentHits.Should().Be(0);
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(7, false)]
    [Arguments(8, true)]
    public void ConcurrentWritesCapOnlyEstablishedRepeatsForOneTurn(int first, bool cap)
    {
        var gate = new object();
        using var policy = Create(gate);
        var hot = Fill(policy, gate)[0];
        policy.OnAccess(hot);
        lock (gate)
        {
            policy.BeginChanges();
            policy.BeginChanges();
        }
        long enqueued = policy.GetReadBufferStatistics().Enqueued;
        for (int i = 0; i < first; i++)
            policy.OnAccess(hot);
        policy.PendingRecentHits.Should().Be(first);

        lock (gate)
            policy.ObserveConcurrentWrites();
        Advance();
        policy.OnAccess(hot, PolicyEntry.MaxGeneration);
        for (int i = 0; i < 4; i++)
            policy.OnAccess(hot);
        policy.PendingRecentHits.Should().Be(4);
        for (int i = 0; i < 32; i++)
            policy.OnAccess(hot);
        policy.PendingRecentHits.Should().Be(cap ? 8 : 36);
        policy.GetReadBufferStatistics().Enqueued.Should().Be(enqueued);

        // Without more concurrent writes even a hot entry returns to
        // ordinary counting when the slot comes around again.
        Advance();
        for (int i = 0; i < 28; i++)
            policy.OnAccess(hot);
        policy.PendingRecentHits.Should().Be(28);
        policy.CleanUp();
        policy.AssertInvariants();

        void Advance()
        {
            lock (gate)
            {
                policy.BeginChanges();
                for (int i = 0; i < 4; i++)
                    policy.Reconcile(new PolicyEntry(), retired: false);
                policy.FinishChanges();
            }
        }
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(false, PolicyEntry.ProtectedCapacity - 1)]
    [Arguments(true, 0)]
    [Arguments(true, PolicyEntry.ProtectedCapacity - 1)]
    public void AFullCounterPreservesTheSlotAndCappingMode(bool cap, int slot)
    {
        var token = new PolicyEntry();
        token.ObserveProtected(slot, cap);
        int initial = token.Observed;
        for (int count = 0; count <= PolicyEntry.ProtectedHitMask; count++)
        {
            int stamp = initial - count;
            PolicyEntry.ProtectedSlot(stamp).Should().Be(slot);
            PolicyEntry.IsCapped(stamp).Should().Be(cap);
            PolicyEntry.Hits(stamp).Should().Be(count);
        }
    }

    [Test]
    public void JournalAdmissionsRenewActiveCountsAndReleaseQuietMappings()
    {
        var gate = new object();
        using var policy = Create(gate);
        var hot = Fill(policy, gate)[0];
        policy.OnAccess(hot);
        lock (gate)
        {
            policy.BeginChanges();
            long enqueued = policy.GetReadBufferStatistics().Enqueued;
            for (int batch = 0; batch < 3; ++batch)
            {
                for (int hit = 0; hit < 28; ++hit)
                    policy.OnAccess(hot);
                policy.PendingRecentHits.Should().Be(28);
                policy.GetReadBufferStatistics().Enqueued.Should().Be(enqueued);
                policy.BeginChanges();
                for (int i = 0; i < 4; ++i)
                    policy.Reconcile(new PolicyEntry(), retired: false);
                policy.FinishChanges();
                policy.PendingRecentHits.Should().Be(0);
            }

            for (int i = 0; i < 4; ++i)
                policy.Reconcile(new PolicyEntry(), retired: false);
            policy.OnAccess(hot);
            policy.GetReadBufferStatistics().Enqueued.Should().Be(enqueued + 1);
        }
        policy.CleanUp();
        policy.AssertInvariants();
    }

    [Test]
    public void LastProtectedCountCannotWrapIntoARecencyStamp()
    {
        var gate = new object();
        using var policy = Create(gate);
        var entries = Fill(policy, gate);
        lock (gate)
        {
            for (int i = 0; i < PolicyEntry.ProtectedCapacity; i++)
            {
                policy.OnAccess(entries[i]);
                policy.BeginChanges();
            }
        }
        var last = entries[PolicyEntry.ProtectedCapacity - 1];
        for (int i = 0; i < 63; i++)
            policy.OnAccess(last);
        last.Observed.Should().Be(int.MinValue);
        var before = policy.GetReadBufferStatistics().Enqueued;
        policy.OnAccess(last);
        policy.GetReadBufferStatistics().Enqueued.Should().Be(before + 1);
        policy.RequestReadDrain(explicitCleanup: true);
        policy.CleanUp();
        policy.PendingRecentHits.Should().Be(0);
        policy.AssertInvariants();
    }

    [Test]
    public void WrappingAndWithdrawingSlotsPreservesTheNewOccupant()
    {
        var gate = new object();
        using var policy = Create(gate);
        var entries = Fill(policy, gate);
        int last = PolicyEntry.ProtectedCapacity;
        for (int i = 0; i <= last; i++)
        {
            policy.OnAccess(entries[i]);
            lock (gate)
                policy.BeginChanges(inline: true);
            if (i == 0)
                policy.OnAccess(entries[0]);
        }
        policy.PendingRecentHits.Should().Be(0);
        policy.OnAccess(entries[last]);
        lock (gate)
            policy.Reconcile(entries[0], retired: true);
        policy.PendingRecentHits.Should().Be(1);
        policy.AssertInvariants();
        lock (gate)
            policy.Reconcile(entries[last], retired: true);
        policy.PendingRecentHits.Should().Be(0);
        policy.AssertInvariants();
    }

    [Test]
    public void ContinuingAdmissionsApplyTheExactFrequencyEvenIfTheHotSetGoesQuiet()
    {
        var policy = new WindowTinyLfuPolicy<PolicyEntry>(
            Capacity,
            maximumCount: Capacity,
            unitWeight: true
        );
        var token = new PolicyEntry(21);
        token.Node = token;
        policy.FillOne(token);
        var window = new ProtectedReadWindow(policy);
        int before = policy.Frequency(token.Hash);
        window.Observe(token);
        Interlocked.Add(ref token.Observed, -7);
        for (int i = 0; i < ProtectedReadWindow.MinimumProtectedSize && !window.IsEmpty; i++)
            window.OnAdmission();
        window.IsEmpty.Should().BeTrue();
        policy.Frequency(token.Hash).Should().Be(before + 7);
        window.Replay();
        policy.Frequency(token.Hash).Should().Be(before + 7);
    }

    private static WindowTinyLfuEnginePolicy Create(object gate) =>
        new(
            Capacity,
            Capacity,
            static _ => { },
            static () => false,
            null,
            null,
            1,
            64,
            coordinationGate: gate,
            counters: new(),
            enableColdStart: true,
            deferWriteMaintenance: true,
            unitWeight: true
        );

    private static PolicyEntry[] Fill(WindowTinyLfuEnginePolicy policy, object gate)
    {
        var entries = new PolicyEntry[Capacity / 2];
        lock (gate)
        {
            policy.TryBeginFillLocked(entries.Length).Should().BeTrue();
            for (int i = 0; i < entries.Length; i++)
            {
                entries[i] = new PolicyEntry((uint)i);
                policy.FillOneLocked(entries[i]);
            }
        }
        return entries;
    }
}
