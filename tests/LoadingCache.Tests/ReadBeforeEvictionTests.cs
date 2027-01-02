using FluentAssertions;
using LoadingCache.Maintenance;
using LoadingCache.Policy;

namespace LoadingCache.Tests;

public sealed class ReadBeforeEvictionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ReturningKeysEarnRecencyAfterAnotherWorkingSet(bool direct)
    {
        const int count = 1024;
        object gate = new();
        using var policy = new WindowTinyLfuEnginePolicy(
            2 * count,
            2 * count,
            static _ => { },
            static () => false,
            null,
            null,
            readStripeCount: 1,
            readStripeCapacity: 4,
            coordinationGate: gate,
            unitWeight: true
        );
        var entries = Enumerable.Range(0, count).Select(i => new PolicyEntry((uint)i)).ToArray();
        lock (gate)
        {
            foreach (var entry in entries)
                policy.Reconcile(entry, false);
            policy.FinishChanges(hasExpiration: true);
        }
        var original = entries[..4];
        void VisitOriginal()
        {
            foreach (var entry in original)
                policy.OnAccess(entry);
            policy.CleanUp();
            policy.Snapshot(hottest: true, original.Length).Should().Equal(original.Reverse());
        }

        VisitOriginal();
        if (direct)
        {
            // Two full stripes on this caller, then a long read-only burst.
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < 5; i++)
                    policy.OnAccess(entries[10 + pass * 5 + i]);
                policy.CleanUp();
            }
            for (int i = 0; i < 32 * count; i++)
                policy.OnAccess(entries[64 + i % 128]);
        }
        else
        {
            // Drain before any offer can report a full stripe.
            for (int i = 64; i < 576; i += 4)
            {
                for (int j = 0; j < 4; j++)
                    policy.OnAccess(entries[i + j]);
                policy.CleanUp();
            }
        }
        policy.Snapshot(hottest: true, original.Length).Should().NotIntersectWith(original);

        // The first visit to each returning key must bypass repeat sampling.
        VisitOriginal();
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void OneSelectedSampleOrFourOrdinaryRepeatsRestoreRecency(bool headroom)
    {
        const int count = 1024;
        int limit = headroom ? 2 * count : count;
        object gate = new();
        using var policy = new WindowTinyLfuEnginePolicy(
            limit,
            limit,
            static _ => { },
            static () => false,
            null,
            null,
            readStripeCount: 1,
            readStripeCapacity: 4,
            coordinationGate: gate,
            unitWeight: true
        );
        var entries = Enumerable.Range(0, count).Select(i => new PolicyEntry((uint)i)).ToArray();
        lock (gate)
        {
            foreach (var entry in entries)
                policy.Reconcile(entry, false);
            policy.FinishChanges(hasExpiration: true);
        }
        for (int batch = 0; batch < 2; batch++)
        {
            for (int i = 0; i < 5; i++)
                policy.OnAccess(entries[5 * batch + i], renewal: true);
            policy.CleanUp();
        }

        var hot = entries[0];
        hot.Queue.Should().Be(PolicyQueue.Protected);
        policy.Snapshot(hottest: true, 1).Single().Should().NotBeSameAs(hot);
        // Below the training threshold SampleRepeat selects at least one
        // of 13 consecutive hits for every starting position. That hit
        // must bypass coalescing. At capacity all four observations count.
        int repeats = headroom ? 13 : 4;
        for (int i = 0; i < repeats; i++)
            policy.OnAccess(hot, renewal: true);
        policy.CleanUp();
        policy.Snapshot(hottest: true, 1).Single().Should().BeSameAs(hot);
    }

    [Test]
    [Arguments("publication")]
    [Arguments("reader")]
    [Arguments("clear")]
    [Arguments("busy")]
    [Arguments("admission")]
    public async Task ARepeatedRenewalBurstYieldsToNewDemand(string transition)
    {
        const int capacity = 64;
        var gate = new object();
        using var policy = new WindowTinyLfuEnginePolicy(
            capacity,
            capacity,
            static _ => { },
            static () => false,
            null,
            null,
            readStripeCount: 1,
            readStripeCapacity: 4,
            coordinationGate: gate,
            counters: new(),
            unitWeight: true
        );
        PolicyEntry[] residents = [];
        void Fill()
        {
            residents = Enumerable
                .Range(0, capacity)
                .Select(i => new PolicyEntry((uint)i))
                .ToArray();
            lock (gate)
                foreach (var entry in residents)
                    policy.Reconcile(entry, false);
        }

        Fill();
        for (int pass = 1; pass <= 2; pass++)
        {
            for (int i = 0; i < 5; i++)
                policy.OnAccess(residents[i], renewal: true);
            policy.CleanUp();
        }

        var first = residents.Skip(5).First(e => e.Queue == PolicyQueue.Probation);
        policy.OnAccess(first, renewal: true);
        first.Queue.Should().Be(PolicyQueue.Protected);
        for (int i = 0; i < 8; i++)
            policy.OnAccess(first, renewal: true);
        policy.GetReadBufferStatistics().Queued.Should().Be(0);

        if (transition == "admission")
        {
            // A visible publication can still be waiting for admission.
            // Keep the observation until there is a node to promote.
            var pending = new PolicyEntry(capacity);
            policy.OnAccess(pending, renewal: true);
            policy.GetReadBufferStatistics().Queued.Should().Be(1);
            lock (gate)
                policy.Reconcile(pending, false);
            policy.CleanUp();
            pending.Observed.Should().BePositive();
            policy.AssertInvariants();
            return;
        }

        if (transition == "clear")
        {
            policy.Clear();
            Fill();
        }
        else if (transition == "publication")
        {
            lock (gate)
                policy.BeginChanges();
        }

        var next = residents.Skip(5).First(e => e.Queue == PolicyQueue.Probation);
        if (transition == "busy")
        {
            // Keep this caller on the thread that earned direct replay.
            // A busy owner must not delay it until the gate is released.
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var timeout = TimeSpan.FromSeconds(10);
            var owner = Task.Factory.StartNew(
                () =>
                {
                    lock (gate)
                    {
                        entered.Set();
                        release.Wait(timeout).Should().BeTrue();
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            try
            {
                entered.Wait(timeout).Should().BeTrue();
                policy.OnAccess(next, renewal: true);
            }
            finally
            {
                release.Set();
                await owner;
            }
        }
        else if (transition == "reader")
            await Task.Factory.StartNew(
                () => policy.OnAccess(next, renewal: true),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
        else
            policy.OnAccess(next, renewal: true);
        policy.GetReadBufferStatistics().Queued.Should().Be(1);
        next.Queue.Should().Be(PolicyQueue.Probation);
        policy.CleanUp();
        next.Queue.Should().Be(PolicyQueue.Protected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void AfterTurnoverASingleReaderCanStillPromoteTheNextWorkingSet(bool clear)
    {
        const int capacity = 1024;
        var gate = new object();
        using var policy = new WindowTinyLfuEnginePolicy(
            capacity,
            capacity,
            static _ => { },
            static () => false,
            null,
            null,
            readStripeCount: 1,
            readStripeCapacity: 64,
            counters: new(),
            coordinationGate: gate,
            unitWeight: false
        );
        var entries = Enumerable.Range(0, capacity).Select(i => new PolicyEntry((uint)i)).ToArray();
        var hot = entries[0];
        lock (gate)
        {
            foreach (var entry in entries)
                policy.Reconcile(entry, false);
            policy.OnAccess(hot);
            policy.BeginChanges();
            var newest = new PolicyEntry(capacity);
            policy.Reconcile(newest, false);
            policy.OnAccess(newest);
            policy.BeginChanges();
            for (int i = 1; i <= capacity / 4; i++)
                policy.Reconcile(new PolicyEntry((uint)(capacity + i)), false);
        }

        // A burst used to fill the entire ring before any of these promotions.
        var next = entries.Where(e => e.Queue == PolicyQueue.Probation).Take(32).ToArray();
        next.Should().HaveCount(32);
        for (int i = 0; i < 128; i++)
            policy.OnAccess(hot);
        foreach (var entry in next)
            policy.OnAccess(entry);
        policy.CleanUp();
        policy.GetReadBufferStatistics().DroppedFull.Should().Be(0);
        next.Should().OnlyContain(e => e.Queue == PolicyQueue.Protected);
        policy.AssertInvariants();

        // Both operations reset the turnover interval, even with no victims.
        if (clear)
            policy.Clear();
        else
            policy.SetMaximum(2 * capacity, weighted: true);
        var first = new PolicyEntry(2 * capacity);
        lock (gate)
        {
            policy.Reconcile(first, false);
            policy.OnAccess(first);
            policy.BeginChanges();
        }
        first.Queue.Should().Be(PolicyQueue.Window);
        for (int i = 0; i < 32; i++)
            policy.OnAccess(first);
        policy.GetReadBufferStatistics().Queued.Should().Be(32);
        policy.CleanUp();
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public void AFullRingPreservesTheNextFirstHitAndProbationPromotion(
        bool unitWeight,
        bool contended
    )
    {
        const int capacity = 1024;
        var gate = new object();
        int requests = 0;
        using var policy = new WindowTinyLfuEnginePolicy(
            capacity,
            capacity,
            static _ => { },
            () =>
            {
                requests++;
                return false;
            },
            null,
            null,
            readStripeCount: 8,
            readStripeCapacity: 128,
            counters: new(),
            coordinationGate: gate,
            unitWeight: unitWeight
        );
        var entries = Enumerable.Range(0, capacity).Select(i => new PolicyEntry((uint)i)).ToArray();
        var probation = entries[0];
        var hot = entries[1];
        var fresh = entries[^1];
        lock (gate)
        {
            policy.Reconcile(probation, false);
            policy.OnAccess(probation);
            policy.BeginChanges();
            foreach (var entry in entries.AsSpan(1))
                policy.Reconcile(entry, false);
            policy.OnAccess(hot);
            if (contended)
                ExpandByColliding(policy.ReadBufferForTesting, hot);
            policy.BeginChanges();
        }
        probation.Queue.Should().Be(PolicyQueue.Probation);
        hot.Queue.Should().Be(PolicyQueue.Protected);
        fresh.Queue.Should().Be(PolicyQueue.Window);

        // Fill a stripe. A writer makes room before the requested worker runs.
        for (int i = 0; i < 129; i++)
            policy.OnAccess(hot);
        requests.Should().Be(1);
        lock (gate)
            policy.BeginChanges();
        for (int i = 0; i < 64; i++)
            policy.OnAccess(hot);
        long repeats = policy.GetReadBufferStatistics().Queued;
        if (unitWeight || !contended)
            repeats.Should().Be(64);
        else
            repeats.Should().BeInRange(6, 10);

        policy.OnAccess(fresh);
        policy.OnAccess(probation);
        policy.GetReadBufferStatistics().Queued.Should().Be(repeats + 2);
        policy.CleanUp();
        probation.Queue.Should().Be(PolicyQueue.Protected);
        policy.GetReadBufferStatistics().DroppedFull.Should().Be(1);
        for (int i = 0; i < 32; i++)
            policy.OnAccess(hot);
        policy.GetReadBufferStatistics().Queued.Should().Be(32);
        policy.CleanUp();
        policy.AssertInvariants();
    }

    private static void ExpandByColliding(StripedReadBuffer<PolicyEntry> buffer, PolicyEntry token)
    {
        // Initialise each ring before forcing the bounded reservation retries.
        const ulong step = 1UL << 32;
        ulong previous = ReadBufferThreadProbe.ExchangeForTesting(step);
        try
        {
            for (uint size = 1; size <= 4; size *= 2)
            {
                for (uint stripe = 0; stripe < size; stripe++)
                {
                    ReadBufferThreadProbe.ExchangeForTesting(step | stripe);
                    buffer.TryEnqueue(token).Should().BeTrue();
                }
                buffer.SetForcedCasFailuresForTesting(3);
                buffer.TryOffer(token).Should().Be(ReadBufferOfferResult.Failed);
                buffer.SetForcedCasFailuresForTesting(0);
            }
        }
        finally
        {
            ReadBufferThreadProbe.ExchangeForTesting(previous);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void PublishedProbationAccessPrecedesWeightEviction(bool recordStatistics)
    {
        List<object> evicted = [];
        using WindowTinyLfuEnginePolicy policy = new(
            maximum: 3,
            maximumResidentCount: null,
            evicted.Add,
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 4,
            counters: recordStatistics ? new() : null
        );
        PolicyEntry hot = new(0);
        PolicyEntry growing = new(0);
        PolicyEntry window = new(0);
        policy.OnPublish(hot, 1);
        policy.OnPublish(growing, 1);
        policy.OnPublish(window, 1);
        policy.FlushWrites();
        evicted.Should().BeEmpty();
        // The first two residents are in probation. This accepted access must protect the
        // oldest before the following weight increase needs a victim. No new admission or
        // frequency comparison is involved, so the result does not depend on the sketch seed.
        policy.OnAccess(hot);
        policy.GetReadBufferStatistics().Queued.Should().Be(1);
        policy.OnPublish(growing, 2);
        policy.CleanUp();
        evicted.Should().Equal(growing);
        policy
            .Snapshot(hottest: true, limit: 3)
            .Should()
            .BeEquivalentTo([hot, window], options => options.ComparingByValue<PolicyEntry>());
        policy.WeightedSize.Should().Be(2);
        policy.GetReadBufferStatistics().Dequeued.Should().Be(recordStatistics ? 1 : 0);
        policy.GetReadBufferStatistics().Queued.Should().Be(0);
        policy.GetWriteBufferStatistics().Queued.Should().Be(0);
        policy.AssertInvariants();
    }
}
