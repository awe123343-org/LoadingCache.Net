using FluentAssertions;
using LoadingCache.Policy;

namespace LoadingCache.Tests;

public sealed class WeightedPolicyTests
{
    [Test]
    [Arguments(3, 1, false, false)]
    [Arguments(1, 1, false, true)]
    [Arguments(3, 0, true, true)]
    [Arguments(3, 2, false, true)]
    public void AHeavyCandidateNeedsEvidenceBeforeDisplacingSeveralResidents(
        int excess,
        int collisions,
        bool reuse,
        bool admitted
    )
    {
        const uint hash = 0xD17E6A49u;
        var policy = new WindowTinyLfuPolicy<int>(256, seed: 739);
        for (int id = 0; id < 253; id++)
        {
            uint keyHash = id >= 253 - collisions ? hash : unchecked((uint)id * 0x9E3779B9u);
            policy.Add(new PolicyNode<int>.Standalone(id, 1, keyHash));
        }
        var candidate = new PolicyNode<int>.Standalone(253, 3, hash);
        policy.Add(candidate);
        if (reuse)
            policy.RecordAccess(candidate);

        policy.Frequency(0).Should().Be(1);
        policy.Frequency(hash).Should().Be(1 + collisions + (reuse ? 1 : 0));
        var evicted = policy.Add(new PolicyNode<int>.Standalone(254, excess, 0x1234u));
        if (admitted)
            evicted.Select(node => node.Value).Should().Equal(Enumerable.Range(0, excess));
        else
            evicted.Should().ContainSingle().Which.Should().BeSameAs(candidate);
        policy.WeightedSize.Should().Be(256);
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(1)]
    [Arguments(65535)]
    public void AnUnadmittedEntryAlreadyBelongsToItsOriginalEpoch(int weight)
    {
        var epoch = new PolicyOwner();
        var original = new WindowTinyLfuPolicy<PolicyEntry>(100_000, owner: epoch);
        var successor = new WindowTinyLfuPolicy<PolicyEntry>(100_000);
        var entry = new PolicyEntry(owner: epoch);
        entry.SetWeight(weight);

        FluentActions
            .Invoking(() => successor.Add(entry))
            .Should()
            .Throw<InvalidOperationException>();
        original.Add(entry).Should().BeEmpty();
        successor.RecordAccess(entry).Should().BeFalse();
        successor.TryRemove(entry).Should().BeFalse();
        original.WeightedSize.Should().Be(weight);
        original.TryRemove(entry).Should().BeTrue();
        FluentActions
            .Invoking(() => original.Add(entry))
            .Should()
            .Throw<InvalidOperationException>();
    }

    [Test]
    [Arguments(11, true)]
    [Arguments(12, false)]
    public void AnAdmissionLargerThanTheInitialWindowKeepsRepeatEvidenceForOneInterval(
        int weight,
        bool sample
    )
    {
        const int capacity = 1024;
        var policy = new WindowTinyLfuPolicy<int>(capacity, seed: 739);
        policy.WindowMaximum.Should().Be(11);
        int id = 0;
        void Admit(int size = 1)
        {
            uint hash = unchecked((uint)id * 0x9E3779B9u);
            policy.Add(new PolicyNode<int>.Standalone(id++, size, hash));
        }

        for (int i = 0; i <= capacity; i++)
            Admit();
        policy.RecordAccess(policy.WindowHead!);
        Admit(weight);
        for (int i = 0; i < capacity / 4; i++)
            Admit();
        policy.SampleRepeats.Should().Be(sample);

        policy.RecordAccess(policy.WindowHead!);
        for (int i = 0; i < capacity / 4; i++)
            Admit();
        policy.SampleRepeats.Should().BeTrue();
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void RepeatSamplingRequiresReuseAcrossACompleteEvictionInterval(bool resize)
    {
        const int capacity = 1024;
        var policy = new WindowTinyLfuPolicy<int>(capacity, seed: 919);
        int id = 0;
        void Admit(int count)
        {
            for (int i = 0; i < count; i++)
            {
                uint hash = unchecked((uint)id * 0x9E3779B9u);
                policy.Add(new PolicyNode<int>.Standalone(id++, 1, hash));
            }
        }

        Admit(capacity);
        policy.RecordAccess(policy.WindowHead!);
        Admit(1);
        policy.SampleRepeats.Should().BeFalse();
        policy.RecordAccess(policy.WindowHead!);
        Admit(capacity / 4 - 1);
        policy.SampleRepeats.Should().BeFalse();
        Admit(1);
        policy.SampleRepeats.Should().BeTrue();
        if (resize)
            policy.SetMaximum(capacity * 2);
        else
            Admit(capacity / 4);
        policy.SampleRepeats.Should().BeFalse();
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(0)]
    [Arguments(16)]
    public void RepeatedScanKeysLeaveRoomForTheReturningHotSet(int hotStride)
    {
        const int capacity = 1024;
        const int requests = 4 * capacity;
        var policy = new WindowTinyLfuPolicy<int>(
            2 * capacity,
            seed: 347,
            maximumCount: 2 * capacity,
            lazySketch: true
        );
        var random = new Random(347);
        var entries = new PolicyNode<int>?[3 * capacity];

        int HotKey(int _) => random.Next(3 * capacity / 4);

        // The second use of a scan key fits even the smallest window.
        // Some scans also touch the original set throughout.
        int ScanKey(int i) => hotStride != 0 && i % hotStride == 0 ? HotKey(i) : capacity + i / 2;

        ReplayBlock(policy, entries, requests, HotKey);
        ReplayBlock(policy, entries, requests, ScanKey);
        int hits = ReplayBlock(policy, entries, requests, HotKey);
        hits.Should().BeGreaterThan(requests * 95 / 100);
    }

    [Test]
    public void SuccessiveWorkingSetsCanWarmUpWithSparseProtectedHits()
    {
        const int capacity = 1024;
        const int requests = 4 * capacity;
        var policy = new WindowTinyLfuPolicy<int>(
            2 * capacity,
            seed: 347,
            maximumCount: 2 * capacity,
            lazySketch: true
        );
        var random = new Random(347);
        var entries = new PolicyNode<int>?[12 * capacity];
        for (int block = 0; block < 12; block++)
        {
            int start = block * capacity;
            int hits = ReplayBlock(
                policy,
                entries,
                requests,
                _ => start + random.Next(5 * capacity / 8),
                sparseProtected: block != 0
            );

            // Each new set incurs up to 640 compulsory misses. A growing
            // window used to cause more than 2,000 misses in one block.
            hits.Should().BeGreaterThan(requests * 7 / 10, "block {0} should warm up", block);
        }
    }

    private static int ReplayBlock(
        WindowTinyLfuPolicy<int> policy,
        PolicyNode<int>?[] entries,
        int requests,
        Func<int, int> keyAt,
        bool sparseProtected = false
    )
    {
        int hits = 0;
        for (int i = 0; i < requests; i++)
        {
            int key = keyAt(i);
            if (entries[key] is { IsAlive: true } current)
            {
                hits++;
                // Keep every promotion even when feedback on protected hits is sparse.
                if (!sparseProtected || current.Queue != PolicyQueue.Protected || (i & 7) == 0)
                    policy.RecordAccess(current);
            }
            else
            {
                uint hash = unchecked((uint)key * 0x9E3779B9u);
                var node = new PolicyNode<int>.Standalone(key, 2, hash);
                entries[key] = node;
                policy.Add(node);
            }
            if (policy.MaintenanceDue)
                policy.Maintain();
        }

        policy.AssertInvariants();
        return hits;
    }

    [Test]
    public void ADisjointWorkingSetCanWarmUpAndTheOriginalCanReturn()
    {
        const int size = 8192;
        const int requests = size * 4;
        var policy = new WindowTinyLfuPolicy<int>(
            2 * size,
            seed: 347,
            maximumCount: 2 * size,
            lazySketch: true
        );
        var random = new Random(347);
        var entries = new PolicyNode<int>?[2 * size];
        foreach (int start in new[] { 0, size, 0 })
        {
            int hits = 0;
            for (int i = 0; i < requests; i++)
            {
                int key = start + random.Next(3 * size / 4);
                if (entries[key] is { IsAlive: true } current)
                {
                    policy.RecordAccess(current);
                    hits++;
                }
                else
                {
                    uint hash = unchecked((uint)key * 0x9E3779B9u);
                    int weight = (hash >> 28) switch
                    {
                        0 => 0,
                        <= 12 => 1,
                        <= 14 => 4,
                        _ => 12,
                    };
                    var node = new PolicyNode<int>.Standalone(key, weight, hash);
                    entries[key] = node;
                    policy.Add(node);
                }
                if (policy.MaintenanceDue)
                    policy.Maintain();
            }

            // Compulsory misses alone cost about 19%. A stuck protected
            // segment used to cost roughly 40% misses after the first set.
            hits.Should().BeGreaterThan(requests * 7 / 10);
            policy.AssertInvariants();
        }
    }

    [Test]
    public void PositiveOrderFollowsTheDequeAcrossZeroRuns()
    {
        // Exercise every arrangement of eight zero/positive weights. Moves,
        // reweighs and removals can each join or split a run.
        for (int mask = 0; mask < 256; mask++)
        {
            var policy = new WindowTinyLfuPolicy<int>(65_536, maximumCount: 16, adaptive: false);
            var nodes = new PolicyNode<int>[8];
            for (int i = 0; i < nodes.Length; i++)
            {
                nodes[i] = new PolicyNode<int>.Standalone(i, (mask >> i) & 1, (uint)i);
                policy.Add(nodes[i]);
            }
            policy.AssertInvariants();
            foreach (int index in new[] { 3, 4, 0, 6, 2 })
            {
                var node = nodes[index];
                policy.RecordAccess(node);
                policy.AssertInvariants();
                policy.UpdateWeight(node, 1 - node.Weight);
                policy.AssertInvariants();
            }
            foreach (int index in new[] { 7, 0, 1, 2, 5, 6, 4, 3 })
            {
                policy.TryRemove(nodes[index]);
                policy.AssertInvariants();
            }
            policy.WeightedSize.Should().Be(0);
        }
    }

    [Test]
    public void ReplacementAndEvictionPreserveTheEntireWeightRange()
    {
        var evicted = new List<RemovalNotification<int, long>>();
        using var engine = new CacheEngine<int, long>(
            new CacheEngineOptions<int, long>
            {
                MaximumWeight = long.MaxValue,
                MaximumResidentCount = 16,
                Weigher = static (_, value) => value,
                EvictionListener = evicted.Add,
            }
        );
        long[] weights =
        [
            0,
            1,
            ushort.MaxValue - 1L,
            ushort.MaxValue,
            ushort.MaxValue + 1L,
            1,
            ushort.MaxValue,
            uint.MaxValue - 1L,
            uint.MaxValue,
            uint.MaxValue + 1L,
            1L << 62,
            2,
            long.MaxValue,
            0,
            long.MaxValue,
        ];
        foreach (long weight in weights)
        {
            engine.Put(1, weight);
            engine.CleanUp();
            engine.Policy.Eviction!.WeightedSize.Should().Be(weight);
            engine.Policy.TryGetQuietly(1, out long actual).Should().BeTrue();
            actual.Should().Be(weight);
            engine.AssertInvariants();
        }
        engine.Policy.Eviction!.SetMaximum(long.MaxValue - 1);
        evicted
            .Should()
            .Equal(
                new RemovalNotification<int, long>(
                    1,
                    long.MaxValue,
                    RemovalCause.Weight,
                    long.MaxValue
                )
            );
        engine.Policy.Eviction.WeightedSize.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public void WeightedTurnoverRequiresPositiveHitsAndKeepsOneWholeCandidate()
    {
        var policy = new WindowTinyLfuPolicy<int>(2048, seed: 97, maximumCount: 2048);
        var zero = new PolicyNode<int>.Standalone(-1, 0, 91);
        policy.Add(zero);
        for (int i = 0; i < 1024; ++i)
            policy.Add(new PolicyNode<int>.Standalone(i, 2, (uint)i));
        policy.RecordAccess(zero, 30);
        policy.Add(new PolicyNode<int>.Standalone(1024, 2, 1024));
        policy.MaintenanceDue.Should().BeFalse();
        var protectedEntry = policy.Snapshot(false, 16).First(node => node.Weight > 0);
        policy.RecordAccess(protectedEntry, policy.PositiveWindowCount);
        policy.MaintenanceDue.Should().BeTrue();
        policy.Maintain();
        policy.PositiveWindowCount.Should().Be(1);
        policy.WindowWeight.Should().Be(2);
        policy.Adjustment.Should().Be(0);
        policy.MissesInSample.Should().Be(0);
        zero.IsAlive.Should().BeTrue();
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(3, 0)]
    [Arguments(30, 20)]
    public void FirstWeightedProbeProtectsProvenDemandAndLimitsExpansion(
        int windowHits,
        int expectedGrowth
    )
    {
        var policy = new WindowTinyLfuPolicy<int>(2064, seed: 97, maximumCount: 2064);
        for (int i = 0; i <= 1032; i++)
            policy.Add(new PolicyNode<int>.Standalone(i, 2, (uint)i));
        long initial = policy.WindowMaximum;
        var main = policy.Snapshot(false, 1).Single();
        var window = policy.WindowHead!;
        for (int i = 0; i < 100; i++)
            policy.RecordAccess(i < windowHits ? window : main);
        policy.MaintenanceDue.Should().BeTrue();
        policy.Maintain();
        policy.WindowMaximum.Should().Be(initial + expectedGrowth);
        policy.Adjustment.Should().Be(0);
        policy.AssertInvariants();
    }

    [Test]
    public void AnEmptyMainSegmentCannotKeepAnExpansionPending()
    {
        var policy = new WindowTinyLfuPolicy<int>(2048, seed: 7);
        var only = new PolicyNode<int>.Standalone(0, 2, 0);
        policy.Add(only);
        for (long i = policy.MissesInSample; i < policy.SketchSampleSize; i++)
            policy.RecordAccess(only);
        policy.Maintain();
        policy.Adjustment.Should().Be(0);
        policy.MaintenanceDue.Should().BeFalse();
        policy.AssertInvariants();
    }

    [Test]
    public void OnlyBudgetLimitedTransfersDelayTheNextWeightedSample()
    {
        // A step of 129 can transfer 64 nodes of weight two in either direction.
        var policy = new WindowTinyLfuPolicy<int>(2064, seed: 23, maximumCount: 1032);
        for (int i = 0; i < 1032; i++)
            policy.Add(new PolicyNode<int>.Standalone(i, 2, (uint)i));
        var window = policy.WindowHead!;
        long initial = policy.WindowMaximum;
        for (long i = policy.MissesInSample; i < policy.SketchSampleSize; i++)
            policy.RecordAccess(window);
        policy.Maintain(1);
        policy.Adjustment.Should().Be(127);
        policy.Maintain();
        policy.Adjustment.Should().Be(0);
        policy.WindowMaximum.Should().Be(initial + 128);
        policy.MaintenanceDue.Should().BeFalse();
        for (int i = 0; i < policy.SketchSampleSize; i++)
            policy.RecordMiss((uint)i);
        policy.Maintain(1);
        // The original window had one unit of slack. Return that first.
        policy.Adjustment.Should().Be(-126);
        policy.Maintain();
        policy.WindowMaximum.Should().Be(initial - 1);
        policy.Adjustment.Should().Be(0);
        policy.MissesInSample.Should().Be(0);
        policy.AssertInvariants();
    }

    [Test]
    public void WeightedRecentCountingWaitsForAnAccessAtTheNewestEnd()
    {
        using var engine = Create(32_768);
        for (int i = 0; i < 328; i++)
            engine.Put(i, 1);

        engine.TryGet(10, out _).Should().BeTrue();
        engine.Put(328, 1);
        long before = engine.GetPolicyReadBufferStatistics().Enqueued;
        engine.TryGet(328, out _).Should().BeTrue();
        engine.GetPolicyReadBufferStatistics().Enqueued.Should().Be(before + 1);

        engine.Put(329, 1);
        for (int i = 0; i < 7; i++)
            engine.TryGet(329, out _).Should().BeTrue();
        engine.GetPolicyReadBufferStatistics().Enqueued.Should().Be(before + 1);
        engine.GetStatistics().MaintenanceBacklog.Should().Be(7);
        engine.CleanUp();
        engine.AssertInvariants();
    }

    [Test]
    public void HeavyAdmissionReplaysHitsBeforeMovingTheWholeWindowPrefix()
    {
        using var engine = Create(32_768);
        engine.Put(-1, 0);
        for (int i = 0; i < 328; i++)
            engine.Put(i, 1);
        engine.TryGet(327, out _).Should().BeTrue();
        engine.Put(328, 1);

        long before = engine.GetPolicyReadBufferStatistics().Enqueued;
        for (int i = 0; i < 7; i++)
            engine.TryGet(328, out _).Should().BeTrue();
        engine.GetPolicyReadBufferStatistics().Enqueued.Should().Be(before);
        engine.GetStatistics().MaintenanceBacklog.Should().Be(7);
        engine.Put(329, 1);

        // The last outgoing candidate is 328. Recording it after the move
        // would promote it to protected instead of keeping it in the window.
        engine.Put(330, 327);
        engine.Policy.Eviction!.Hottest(2).Select(entry => entry.Key).Should().Equal(330, 328);
        engine.Policy.TryGetQuietly(-1, out _).Should().BeTrue();
        engine.GetStatistics().MaintenanceBacklog.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public void AStableProtectedReadCountCannotPromoteAReplacement()
    {
        using var engine = Create(131_072);
        for (int i = 0; i < 32_768; i++)
            engine.Put(i, 2);
        engine.CleanUp();
        for (int i = 0; i < 64; i++)
        {
            for (int j = 0; j < 7; j++)
                engine.TryGet(0, out _).Should().BeTrue();
            engine.Put(32_768 + i, 2);
        }

        long before = engine.GetPolicyReadBufferStatistics().Enqueued;
        for (int j = 0; j < 7; j++)
            engine.TryGet(0, out _).Should().BeTrue();
        engine.GetPolicyReadBufferStatistics().Enqueued.Should().Be(before);
        engine.GetStatistics().Hits.Should().Be(65 * 7);
        engine.TryGet(1, out _).Should().BeTrue();
        engine.Invalidate(0);
        engine.Put(0, 3);
        engine.CleanUp();
        engine.GetStatistics().MaintenanceBacklog.Should().Be(0);
        engine.Policy.Eviction!.Hottest(1).Should().ContainSingle().Which.Key.Should().Be(1);
        engine.Policy.TryGetQuietly(0, out int actual).Should().BeTrue();
        actual.Should().Be(3);
        engine.AssertInvariants();
    }

    private static CacheEngine<int, int> Create(long maximum) =>
        new(
            new CacheEngineOptions<int, int>
            {
                MaximumWeight = maximum,
                MaximumResidentCount = 131_072,
                Weigher = static (_, value) => value,
                RecordStatistics = true,
            }
        );
}
