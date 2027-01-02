using FluentAssertions;
using LoadingCache.Policy;

namespace LoadingCache.Tests;

public sealed class PolicyDequeRegressionTests
{
    [Test]
    public void ResizingPreservesTheOrderOfCountAndWeightVictims()
    {
        const int count = 512;
        var ordinary = new WindowTinyLfuPolicy<int>(2048, maximumCount: count);
        var resized = new WindowTinyLfuPolicy<int>(2048, maximumCount: count);
        foreach (var policy in new[] { ordinary, resized })
        {
            for (int i = 0; i < count; i++)
            {
                var node = new PolicyNode<int>.Standalone(i, 1 + i % 4, (uint)i);
                policy.Add(node);
                if (i % 3 == 0)
                    policy.RecordAccess(node);
            }
        }

        var byCount = ordinary.SetMaximumCount(300);
        var byWeight = ordinary.SetMaximum(60);
        byCount.Should().NotBeEmpty();
        byWeight.Should().NotBeEmpty();
        var victims = new WindowTinyLfuPolicy<int>.ResizeVictims();
        resized.SetMaximumCount(300, victims);
        resized.SetMaximum(60, victims);
        foreach (var expected in byCount.Concat(byWeight))
        {
            var removed = victims.Take()!;
            removed.Value.Should().Be(expected.Value);
            removed.Previous.Should().BeNull();
            removed.Next.Should().BeNull();
            removed.Queue.Should().Be(PolicyQueue.Retired);
        }
        victims.Take().Should().BeNull();
        resized.WeightedSize.Should().Be(ordinary.WeightedSize);
        resized.ResidentCount.Should().Be(ordinary.ResidentCount);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void AFailedRetirementDuringResizeDoesNotStrandTheRestOfTheBatch(bool weighted)
    {
        const int capacity = 128;
        var failure = new InvalidOperationException("first");
        List<PolicyEntry> seen = [];
        bool linked = false;
        var gate = new object();
        using var policy = new WindowTinyLfuEnginePolicy(
            capacity,
            capacity,
            token =>
            {
                seen.Add(token);
                linked |= token.Next is not null;
                if (seen.Count == 1)
                    throw failure;
                if (seen.Count == 2)
                    throw new InvalidOperationException("second");
            },
            static () => false,
            null,
            null,
            readStripeCount: 1,
            readStripeCapacity: 16,
            coordinationGate: gate,
            unitWeight: !weighted
        );
        lock (gate)
            for (int i = 0; i < capacity; i++)
                policy.Reconcile(new PolicyEntry((uint)i), false);

        Action shrink = () => policy.SetMaximum(16, weighted);
        shrink.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(failure);
        linked.Should().BeFalse();
        seen.Should().HaveCount(capacity - 16).And.OnlyHaveUniqueItems();
        seen.Should().OnlyContain(entry => entry.Next == null && entry.Node == null);
        policy.WeightedSize.Should().Be(16);
        policy.SetMaximum(32, weighted);
        policy.ResidentCount.Should().Be(16);
    }

    [Test]
    [MatrixDataSource]
    public void OnlySustainedReuseCanDisplaceAnOldProtectedSet(
        [Matrix(false, true)] bool unitWeight,
        [Matrix(false, true)] bool reuseWindow,
        [Matrix(1, 4)] int hits
    )
    {
        const int capacity = 1024;
        int weight = unitWeight ? 1 : 2;
        var direct = Replay(fast: true);
        var general = Replay(fast: false);
        direct.Should().Equal(general);

        List<int> Replay(bool fast)
        {
            var policy = new WindowTinyLfuPolicy<int>(
                capacity * weight,
                seed: 919,
                maximumCount: capacity * weight,
                unitWeight: unitWeight
            );
            var victims = new List<int>();
            var zero = new PolicyNode<int>.Standalone(-1, 0, 713);
            if (!unitWeight)
                policy.Add(zero);
            int next = 0;
            PolicyNode<int> NewNode()
            {
                int id = next++;
                return new PolicyNode<int>.Standalone(
                    id,
                    weight,
                    unchecked((uint)id * 0x9E3779B9u)
                );
            }

            void Insert()
            {
                var node = NewNode();
                if (!fast)
                    victims.Add(policy.Add(node).Single().Value);
                else if (unitWeight)
                    victims.Add(policy.AdmitOne(node).Value);
                else
                {
                    policy.AddDeferred(node);
                    policy.TryFinishWeightedAdmission(out var victim).Should().BeTrue();
                    victims.Add(victim!.Value);
                }
            }

            for (int i = 0; i < capacity; i++)
                policy.Add(NewNode());
            Insert();
            var old = policy.Snapshot(false, capacity / 2);
            foreach (var node in old)
                policy.RecordAccess(node, hits);
            if (reuseWindow)
                policy.RecordAccess(
                    policy
                        .Snapshot(true, capacity * 2)
                        .First(n => n.Queue == PolicyQueue.Window && n.Weight > 0)
                );
            if (!unitWeight)
                policy.RecordAccess(zero, 2048);

            // A full probe followed by a scan. Promotions alone can come
            // from a cycle, and a zero-weight key cannot demonstrate reuse.
            for (int i = 0; i < capacity / 4; i++)
                Insert();
            old.Should().OnlyContain(n => n.IsAlive);
            for (int i = 0; i < capacity; i++)
                Insert();
            old.Count(n => !n.IsAlive).Should().Be(reuseWindow && hits == 1 ? capacity / 4 : 0);
            if (!unitWeight)
                zero.IsAlive.Should().BeTrue();
            policy.AssertInvariants();
            return victims;
        }
    }

    [Test]
    [MatrixDataSource]
    public void FailedChallengesNeedWindowReuseAndAnIdleProtectedSet(
        [Matrix(0, 1024, 2048)] int maximumWeight,
        [Matrix(false, true)] bool reuseWindow,
        [Matrix(false, true)] bool reuseProtected
    )
    {
        const int capacity = 1024;
        // Zero selects size only. At twice the budget the resident limit
        // applies first, so no weight needs to move out of protected.
        bool bySize = maximumWeight == 0;
        var policy = new WindowTinyLfuPolicy<int>(
            bySize ? capacity : maximumWeight,
            maximumCount: capacity,
            unitWeight: bySize,
            seed: 319
        );
        PolicyNode<int> NewNode(int id) =>
            new PolicyNode<int>.Standalone(id, 1, unchecked((uint)id * 0x9E3779B9u));

        for (int key = 0; key < capacity; key++)
            policy.Add(NewNode(key));
        var protectedSet = policy.Snapshot(false, capacity / 2);
        foreach (var node in protectedSet)
            policy.RecordAccess(node, 4);
        protectedSet.Should().OnlyContain(n => n.Queue == PolicyQueue.Protected);

        // Give each incoming key evidence of an earlier miss. Keep
        // probation hits out of the trace so ordinary promotions cannot
        // demote the old protected set or trigger the other turnover rule.
        for (int step = 0; step < 8 * capacity; step++)
        {
            var incoming = NewNode(capacity + step);
            policy.RecordMiss(incoming.Hash);
            if (bySize)
                policy.AdmitOne(incoming);
            else
                policy.Add(incoming);
            if (reuseWindow && step % 128 == 0)
                policy.RecordAccess(incoming);
            if (reuseProtected && step % 2 == 0)
                policy.RecordAccess(protectedSet[(step / 2) % protectedSet.Count]);
        }

        protectedSet
            .Any(n => !n.IsAlive)
            .Should()
            .Be(reuseWindow && !reuseProtected && maximumWeight <= capacity);
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(7, 5)]
    [Arguments(128, 512)]
    public void WeightedAdmissionMatchesFullReplayAcrossMultipleVictims(int maximum, int limit)
    {
        var expected = new WindowTinyLfuPolicy<int>(maximum, seed: 919, maximumCount: limit);
        var actual = new WindowTinyLfuPolicy<int>(maximum, seed: 919, maximumCount: limit);
        var random = new Random(414);
        var reference = new List<PolicyNode<int>>();
        var direct = new List<PolicyNode<int>>();
        var live = new List<(PolicyNode<int> Left, PolicyNode<int> Right)>();
        int comparisons = 0;
        int fallbacks = 0;
        for (int i = 0; i < 8192; i++)
        {
            reference.Clear();
            direct.Clear();
            int weight = random.Next(0, 6);
            if (live.Count > 0 && i % 3 == 0)
            {
                var (left, right) = live[random.Next(live.Count)];
                expected.RecordAccess(left);
                actual.RecordAccess(right);
                reference.AddRange(expected.UpdateWeightDeferred(left, weight));
                direct.AddRange(actual.UpdateWeightDeferred(right, weight));
            }
            else
            {
                uint hash = (uint)random.Next(67);
                var left = new PolicyNode<int>.Standalone(i, weight, hash);
                var right = new PolicyNode<int>.Standalone(i, weight, hash);
                live.Add((left, right));
                reference.AddRange(expected.AddDeferred(left));
                direct.AddRange(actual.AddDeferred(right));
            }

            expected.EvictEntries(reference);
            if (actual.TryFinishWeightedAdmission(out var victim))
            {
                if (victim is not null)
                {
                    comparisons++;
                    direct.Add(victim);
                }
            }
            else
            {
                fallbacks++;
                actual.EvictEntries(direct);
            }
            reference.AddRange(expected.Maintain());
            direct.AddRange(actual.Maintain());
            if (
                !reference.Select(n => n.Value).SequenceEqual(direct.Select(n => n.Value))
                || expected.WeightedSize != actual.WeightedSize
                || expected.WindowMaximum != actual.WindowMaximum
                || expected.SketchSampleCount != actual.SketchSampleCount
            )
                throw new InvalidOperationException($"Weighted admission diverged at step {i}.");
            live.RemoveAll(static pair => !pair.Left.IsAlive);
            if ((i & 127) == 127)
            {
                actual.AssertInvariants();
                actual
                    .Snapshot(true, limit)
                    .Select(n => (n.Value, n.Weight, n.Queue, n.IsCandidate))
                    .Should()
                    .Equal(
                        expected
                            .Snapshot(true, limit)
                            .Select(n => (n.Value, n.Weight, n.Queue, n.IsCandidate))
                    );
            }
        }
        comparisons.Should().BePositive();
        fallbacks.Should().BePositive();
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(97)]
    [Arguments(1024)]
    public void PartialAndFullBatchesPreserveRecencyAndSubsequentVictims(int capacity)
    {
        var ordinary = new WindowTinyLfuPolicy<int>(capacity, seed: 614, maximumCount: capacity);
        var direct = new WindowTinyLfuPolicy<int>(
            capacity,
            seed: 614,
            maximumCount: capacity,
            unitWeight: true
        );
        var random = new Random(97);
        var removed = new List<PolicyNode<int>>();
        int next = 0;
        while (next < capacity)
        {
            int count = random.Next(1, capacity - next + 1);
            direct.CanFill(count).Should().BeTrue();
            direct.CanFill(capacity - next + 1).Should().BeFalse();
            for (int i = 0; i < count; ++i, ++next)
            {
                uint hash = (uint)(next % 97);
                ordinary.AddDeferred(new PolicyNode<int>.Standalone(next, 1, hash));
                direct.FillOne(new PolicyNode<int>.Standalone(next, 1, hash));
            }
            ordinary.EvictEntries(removed);
            removed.Should().BeEmpty();
            CheckOrder(false);
            var left = ordinary.Snapshot(true, capacity);
            var right = direct.Snapshot(true, capacity);
            for (int hit = 0; hit < 37; ++hit)
            {
                int index = random.Next(left.Count);
                ordinary.RecordAccess(left[index]);
                direct.RecordAccess(right[index]);
            }
            CheckOrder(true);
        }
        for (int i = capacity; i < capacity * 3; ++i)
        {
            uint hash = (uint)(i % 97);
            var expected = ordinary.Add(new PolicyNode<int>.Standalone(i, 1, hash));
            var observed = direct.Add(new PolicyNode<int>.Standalone(i, 1, hash));
            observed.Select(node => node.Value).Should().Equal(expected.Select(node => node.Value));
        }
        CheckOrder(true);
        CheckOrder(false);

        void CheckOrder(bool hottest)
        {
            direct
                .Snapshot(hottest, capacity)
                .Select(node => (node.Value, node.Queue, node.IsCandidate))
                .Should()
                .Equal(
                    ordinary
                        .Snapshot(hottest, capacity)
                        .Select(node => (node.Value, node.Queue, node.IsCandidate))
                );
            direct.MissesInSample.Should().Be(ordinary.MissesInSample);
            direct.SketchSampleCount.Should().Be(ordinary.SketchSampleCount);
            direct.WindowMaximum.Should().Be(ordinary.WindowMaximum);
            direct.AssertInvariants();
            ordinary.AssertInvariants();
        }
    }

    [Test]
    [MatrixDataSource]
    public void SingleAdmissionPreservesExactVictimsThroughAdaptiveEpochs(
        [Matrix(3, 97, 1024)] int capacity,
        [Matrix(false, true)] bool queuedReads
    )
    {
        int direct = 0;
        // The reference must run the same size-based controller. Its
        // list-returning eviction goes through the general candidate walk.
        var expected = new WindowTinyLfuPolicy<int>(
            capacity,
            seed: 707,
            maximumCount: capacity,
            unitWeight: true
        );
        var actual = new WindowTinyLfuPolicy<int>(
            capacity,
            seed: 707,
            maximumCount: capacity,
            unitWeight: true
        );
        var expectedVictims = new List<PolicyNode<int>>();
        var actualVictims = new List<PolicyNode<int>>();
        var random = new Random(441);
        for (int i = 0; i < 24_000; ++i)
        {
            if (i != 0 && (i & 31) == 0)
            {
                // Change the recency order, mix hits into the hill climber
                // and force comparisons above the randomized admission threshold.
                var left = expected.Snapshot(true, 16);
                var right = actual.Snapshot(true, 16);
                right.Select(node => node.Value).Should().Equal(left.Select(node => node.Value));
                int position = random.Next(left.Count);
                expected.RecordAccess(left[position]);
                actual.RecordAccess(right[position]);
            }

            uint hash = (uint)(i % 97);
            expectedVictims.Clear();
            actualVictims.Clear();
            var reference = new PolicyNode<int>.Standalone(i, 1, hash);
            int hits = queuedReads ? i & 15 : 0;
            expected.AddDeferred(reference);
            for (int j = 0; j < hits; j++)
                expected.RecordAccess(reference);
            expectedVictims.AddRange(expected.EvictEntries());
            expectedVictims.AddRange(expected.Maintain());
            var entry = new PolicyNode<int>.Standalone(i, 1, hash);
            if (actual.CanAdmitOne)
            {
                direct++;
                actualVictims.Add(actual.AdmitOne(entry, hits));
                if (actual.MaintenanceDue)
                    actualVictims.AddRange(actual.Maintain());
            }
            else
            {
                actual.AddDeferred(entry);
                if (hits != 0)
                    actual.RecordAccess(entry, hits);
                actual.EvictEntries(actualVictims);
                actualVictims.AddRange(actual.Maintain());
            }

            if (
                expectedVictims.Count != actualVictims.Count
                || (
                    expectedVictims.Count == 1 && expectedVictims[0].Value != actualVictims[0].Value
                )
                || expected.WindowMaximum != actual.WindowMaximum
                || expected.MissesInSample != actual.MissesInSample
                || expected.SketchSampleCount != actual.SketchSampleCount
                || expected.Frequency(hash) != actual.Frequency(hash)
                || expected.Adjustment != actual.Adjustment
            )
                throw new InvalidOperationException($"Admission diverged at key {i}.");
        }

        direct.Should().BePositive();
        actual
            .Snapshot(true, capacity)
            .Select(node => node.Value)
            .Should()
            .Equal(expected.Snapshot(true, capacity).Select(node => node.Value));
        expected.AssertInvariants();
        actual.AssertInvariants();
    }

    [Test]
    [Arguments(1, 64)]
    [Arguments(2, 256)]
    [Arguments(16, 31)]
    [Arguments(1024, 1)]
    [Arguments(1024, 256)]
    public void SizeOnlyBatchesMatchTheGeneralAdmissionOrder(int capacity, int batchSize)
    {
        var general = new WindowTinyLfuPolicy<int>(
            capacity,
            seed: 1337,
            maximumCount: capacity,
            unitWeight: true
        );
        var sized = new WindowTinyLfuPolicy<int>(
            capacity,
            seed: 1337,
            maximumCount: capacity,
            unitWeight: true
        );
        var generalVictims = new List<PolicyNode<int>>();
        var sizeVictims = new List<PolicyNode<int>>();
        var random = new Random(1234);
        int next = 0;
        Add(capacity);
        Evict();
        for (int batch = 0; batch < 140; batch++)
        {
            // Exercise sustained pressure as well as access promotions,
            // partly transferred queues and a batch larger than the main segment.
            if (batch > 35 && batch % 4 == 0)
            {
                var left = general.Snapshot(false, capacity);
                var right = sized.Snapshot(false, capacity);
                for (int j = 0; j < 100; j++)
                {
                    int i = random.Next(left.Count);
                    general.RecordAccess(left[i]);
                    sized.RecordAccess(right[i]);
                }
            }
            Add(batchSize);
            if (batch % 13 == 0)
                sized
                    .Maintain(1)
                    .Select(n => n.Value)
                    .Should()
                    .Equal(general.Maintain(1).Select(n => n.Value));
            Evict();
            sized
                .Maintain()
                .Select(n => n.Value)
                .Should()
                .Equal(general.Maintain().Select(n => n.Value));
            sized
                .Snapshot(false, capacity)
                .Select(n => (n.Value, n.Queue, n.IsCandidate))
                .Should()
                .Equal(
                    general.Snapshot(false, capacity).Select(n => (n.Value, n.Queue, n.IsCandidate))
                );
            sized.WindowMaximum.Should().Be(general.WindowMaximum);
            sized.WeightedSize.Should().Be(general.WeightedSize);
        }
        general.AssertInvariants();
        sized.AssertInvariants();
        return;

        void Add(int count)
        {
            for (int i = 0; i < count; i++)
            {
                int id = ++next;
                // Collisions make the tie-breaker's random draw order observable.
                uint hash = (uint)(id % 97);
                general.AddDeferred(new PolicyNode<int>.Standalone(id, 1, hash));
                sized.AddDeferred(new PolicyNode<int>.Standalone(id, 1, hash));
            }
        }

        void Evict()
        {
            generalVictims.Clear();
            sizeVictims.Clear();
            // Only the destination overload has the size-only shortcut.
            generalVictims.AddRange(general.EvictEntries());
            sized.EvictEntries(sizeVictims);
            sizeVictims.Select(n => n.Value).Should().Equal(generalVictims.Select(n => n.Value));
            if (sizeVictims.Count != 0)
                sizeVictims.Should().OnlyContain(n => !n.IsAlive);
        }
    }

    [Test]
    [Arguments(2, false, true)]
    [Arguments(31, true, true)]
    [Arguments(513, true, true)]
    [Arguments(1024, false, false)]
    public void SizeOnlyIndexesPreserveFullPolicyVictimsAndRecency(
        int initial,
        bool lazy,
        bool adaptive
    )
    {
        // At a large limit compare weighted and size-only indexes with
        // fixed geometry, independently of their different sample periods.
        WindowTinyLfuPolicy<int> general = new(
            initial,
            seed: 47,
            adaptive: adaptive,
            maximumCount: initial,
            lazySketch: lazy
        );
        WindowTinyLfuPolicy<int> sized = new(
            initial,
            seed: 47,
            adaptive: adaptive,
            maximumCount: initial,
            lazySketch: lazy,
            unitWeight: true
        );
        var random = new Random(441);
        var live = new List<int>();
        var regularNodes = new Dictionary<int, PolicyNode<int>>();
        var sizeNodes = new Dictionary<int, PolicyNode<int>>();
        int serial = 0;
        for (int step = 0; step < 12_000; step++)
        {
            int choice = random.Next(100);
            if (step > 0 && step % 733 == 0)
            {
                int maximum = random.Next(1, initial * 2 + 2);
                Compare(general.SetMaximumCount(maximum), sized.SetMaximumCount(maximum));
                Compare(general.SetMaximum(maximum), sized.SetMaximum(maximum));
            }
            else if (live.Count == 0 || choice < 28)
            {
                int id = ++serial;
                live.Add(id);
                var left = Node(id);
                var right = new PolicyNode<int>.Standalone(id, 1, left.Hash);
                regularNodes.Add(id, left);
                sizeNodes.Add(id, right);
                Compare(general.AddDeferred(left), sized.AddDeferred(right));
            }
            else
            {
                int id = live[random.Next(live.Count)];
                var left = regularNodes[id];
                var right = sizeNodes[id];
                if (choice < 33)
                    Compare(general.Remove(left), sized.Remove(right));
                else
                    sized.RecordAccess(right).Should().Be(general.RecordAccess(left));
            }

            int budget = random.Next(4);
            Compare(general.Maintain(budget), sized.Maintain(budget));
            if (step % 97 == 0)
            {
                Compare(general.Maintain(), sized.Maintain());
                CheckQueues();
            }
        }
        Compare(general.Maintain(), sized.Maintain());
        CheckQueues();
        return;

        void Compare(IReadOnlyList<PolicyNode<int>> left, IReadOnlyList<PolicyNode<int>> right)
        {
            if (left.Count == 0 && right.Count == 0)
                return;
            right.Select(n => n.Value).Should().Equal(left.Select(n => n.Value));
            foreach (PolicyNode<int> victim in left)
            {
                live.Remove(victim.Value).Should().BeTrue();
                regularNodes.Remove(victim.Value);
                sizeNodes.Remove(victim.Value, out var removed).Should().BeTrue();
                AssertRetired(removed!);
            }
        }

        void CheckQueues()
        {
            general.AssertInvariants();
            sized.AssertInvariants();
            sized.ResidentCount.Should().Be(live.Count);
            sized.WeightedSize.Should().Be(general.WeightedSize);
            sized.WindowMaximum.Should().Be(general.WindowMaximum);
            sized.ProtectedMaximum.Should().Be(general.ProtectedMaximum);
            sized.Adjustment.Should().Be(general.Adjustment);
            sized.SketchSampleCount.Should().Be(general.SketchSampleCount);
            foreach (bool hottest in new[] { false, true })
            {
                sized
                    .Snapshot(hottest, int.MaxValue)
                    .Select(x => (x.Value, x.Queue, x.IsCandidate))
                    .Should()
                    .Equal(
                        general
                            .Snapshot(hottest, int.MaxValue)
                            .Select(x => (x.Value, x.Queue, x.IsCandidate))
                    );
            }
        }
    }

    [Test]
    public void ANodeCannotChangeOwnersOrReenterAfterRetirement()
    {
        var node = Node(1);
        WindowTinyLfuPolicy<int> weighted = new(8);
        var sized = new WindowTinyLfuPolicy<int>(8, unitWeight: true);
        sized.Add(node).Should().BeEmpty();
        FluentActions
            .Invoking(() => weighted.AddDeferred(node))
            .Should()
            .Throw<InvalidOperationException>();
        weighted.ResidentCount.Should().Be(0);
        sized.Remove(node).Should().Equal(node);
        AssertRetired(node);
        FluentActions
            .Invoking(() => weighted.AddDeferred(node))
            .Should()
            .Throw<InvalidOperationException>();
        weighted.ResidentCount.Should().Be(0);
        weighted.AssertInvariants();
        sized.AssertInvariants();
    }

    [Test]
    public void SizeOnlyIndexesRejectNonUnitWeightsBeforeMutation()
    {
        WindowTinyLfuPolicy<int> policy = new(8, unitWeight: true);
        var resident = new PolicyNode<int>.Standalone(1, 1, 7);
        policy.Add(resident);
        FluentActions
            .Invoking(() => policy.Add(Node(2, 0)))
            .Should()
            .Throw<ArgumentOutOfRangeException>();
        FluentActions
            .Invoking(() => policy.UpdateWeight(resident, 2))
            .Should()
            .Throw<ArgumentOutOfRangeException>();
        policy.WeightedSize.Should().Be(1);
        policy.Snapshot(false, 8).Should().Equal(resident);
        policy.AssertInvariants();
    }

    [Test]
    [Arguments(0L)]
    [Arguments(1L)]
    public void WindowCountPressureUsesRecencyIncludingZeroWeight(long weight)
    {
        WindowTinyLfuPolicy<int> policy = new(1_000, seed: 7, adaptive: false);
        PolicyNode<int> first = Node(1, weight);
        PolicyNode<int> second = Node(2, weight);
        PolicyNode<int> third = Node(3, weight);
        policy.Add(first).Should().BeEmpty();
        policy.Add(second).Should().BeEmpty();
        policy.Add(third).Should().BeEmpty();
        policy.RecordAccess(first).Should().BeTrue();
        policy.Snapshot(hottest: false, limit: 4).Should().Equal(second, third, first);
        AssertRepresentation(policy);
        policy.SetMaximumCount(2).Should().Equal(second);
        policy.Snapshot(hottest: false, limit: 4).Should().Equal(third, first);
        policy.WeightedSize.Should().Be(weight * 2);
        AssertRetired(second);
        AssertRepresentation(policy);
    }

    [Test]
    public void ProtectedReorderDemotionAndShrinkKeepExactVictimOrder()
    {
        WindowTinyLfuPolicy<int> policy = new(5, seed: 7, adaptive: false);
        PolicyNode<int>[] nodes = [Node(1), Node(2), Node(3), Node(4), Node(5)];
        foreach (PolicyNode<int> node in nodes)
        {
            policy.Add(node).Should().BeEmpty();
        }

        policy.RecordAccess(nodes[0]).Should().BeTrue();
        policy.RecordAccess(nodes[1]).Should().BeTrue();
        policy.RecordAccess(nodes[2]).Should().BeTrue();
        policy.RecordAccess(nodes[0]).Should().BeTrue();
        policy.RecordAccess(nodes[3]).Should().BeTrue();
        nodes[1].Queue.Should().Be(PolicyQueue.Probation);
        policy
            .Snapshot(hottest: false, limit: 5)
            .Should()
            .Equal(nodes[1], nodes[4], nodes[2], nodes[0], nodes[3]);
        AssertRepresentation(policy);
        policy.SetMaximumCount(3).Should().Equal(nodes[1], nodes[2]);
        policy.SetMaximum(2).Should().Equal(nodes[0]);
        policy.Snapshot(hottest: false, limit: 5).Should().Equal(nodes[4], nodes[3]);
        AssertRepresentation(policy);
        foreach (PolicyNode<int> node in nodes)
        {
            policy.Remove(node);
            policy.RecordAccess(node).Should().BeFalse();
            AssertRetired(node);
        }

        policy.ResidentCount.Should().Be(0);
        policy.WeightedSize.Should().Be(0);
        AssertRepresentation(policy);
    }

    [Test]
    public void WeightPressureSkipsProtectedZeroAfterWeightChangesAndReorder()
    {
        WindowTinyLfuPolicy<int> policy = new(5, seed: 7, adaptive: false);
        PolicyNode<int> zero = Node(1);
        PolicyNode<int> positive = Node(2);
        PolicyNode<int> window = Node(3);
        policy.Add(zero);
        policy.Add(positive);
        policy.Add(window);
        policy.RecordAccess(zero).Should().BeTrue();
        policy.RecordAccess(positive).Should().BeTrue();
        policy.UpdateWeight(positive, 0).Should().BeEmpty();
        policy.UpdateWeight(positive, 1).Should().BeEmpty();
        policy.RecordAccess(zero).Should().BeTrue();
        policy.UpdateWeight(zero, 0).Should().BeEmpty();
        policy.RecordAccess(positive).Should().BeTrue();
        policy.Remove(window).Should().Equal(window);
        policy.Snapshot(hottest: false, limit: 3).Should().Equal(zero, positive);
        AssertRepresentation(policy);
        PolicyNode<int> incoming = Node(4, 5);
        for (int i = 0; i < 5; i++)
        {
            policy.RecordMiss(incoming.Hash);
        }

        policy.Frequency(incoming.Hash).Should().BeGreaterThan(policy.Frequency(positive.Hash));
        policy.Add(incoming).Should().Equal(positive);
        zero.IsAlive.Should().BeTrue();
        zero.Queue.Should().Be(PolicyQueue.Protected);
        incoming.IsAlive.Should().BeTrue();
        policy.WeightedSize.Should().Be(5);
        AssertRetired(positive);
        AssertRepresentation(policy);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void OverflowSelectionExcludesPriorVictimsAndSkipsZeroWeight(bool protectedQueue)
    {
        const long quarter = long.MaxValue / 4;
        WindowTinyLfuPolicy<int> policy = new(
            long.MaxValue,
            seed: 7,
            adaptive: false,
            maximumCount: 16
        );
        PolicyNode<int> zero = Node(1, protectedQueue ? 1 : 0);
        PolicyNode<int>[] positives = [Node(2, quarter), Node(3, quarter), Node(4, quarter)];
        PolicyNode<int>[] residents = [zero, .. positives];
        foreach (PolicyNode<int> node in residents)
        {
            if (protectedQueue)
            {
                policy.Add(node).Should().BeEmpty();
            }
            else
            {
                policy.AddDeferred(node).Should().BeEmpty();
            }
        }

        if (protectedQueue)
        {
            foreach (PolicyNode<int> node in residents)
            {
                policy.RecordAccess(node).Should().BeTrue();
            }

            policy.UpdateWeight(zero, 0).Should().BeEmpty();
            policy.RecordAccess(positives[0]).Should().BeTrue();
            policy.RecordAccess(positives[1]).Should().BeTrue();
            policy.RecordAccess(positives[2]).Should().BeTrue();
        }

        residents
            .Should()
            .OnlyContain(node =>
                node.Queue == (protectedQueue ? PolicyQueue.Protected : PolicyQueue.Window)
            );
        policy.Snapshot(hottest: false, limit: 5).Should().Equal(residents);
        AssertRepresentation(policy);
        PolicyNode<int> incoming = Node(5, long.MaxValue / 2 + 3);
        for (int i = 0; i < 15; i++)
        {
            policy.RecordMiss(incoming.Hash);
        }

        foreach (PolicyNode<int> node in positives)
        {
            policy.Frequency(incoming.Hash).Should().BeGreaterThan(policy.Frequency(node.Hash));
        }

        policy.AddDeferred(incoming).Should().Equal(positives[0], positives[1]);
        zero.IsAlive.Should().BeTrue();
        positives[2].IsAlive.Should().BeTrue();
        incoming.IsAlive.Should().BeTrue();
        policy.ResidentCount.Should().Be(3);
        policy.WeightedSize.Should().Be(quarter + incoming.Weight);
        AssertRetired(positives[0]);
        AssertRetired(positives[1]);
        AssertRepresentation(policy);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ClearedProbationCandidateBecomesTheVictimInPrimaryOrder(bool countBound)
    {
        WindowTinyLfuPolicy<int> policy = new(
            2,
            seed: 7,
            adaptive: false,
            maximumCount: countBound ? 2 : null
        );
        var first = Node(1);
        PolicyNode<int> cleared = Node(2);
        PolicyNode<int> removed = Node(3);
        PolicyNode<int> incoming = Node(4);
        policy.Add(first);
        policy.Add(cleared);
        policy.AddDeferred(removed);
        policy.Maintain(1).Should().BeEmpty();
        cleared.IsCandidate.Should().BeTrue();
        policy.RecordAccess(first).Should().BeTrue();
        policy.Remove(removed).Should().Equal(removed);
        policy.Maintain(1).Should().BeEmpty();
        policy.Snapshot(hottest: false, limit: 3).Should().Equal(cleared, first);
        cleared.IsCandidate.Should().BeFalse();
        cleared.Next.Should().BeSameAs(first);
        AssertRepresentation(policy);
        // The unread candidate precedes the entry demoted after its hit.
        policy.AddDeferred(incoming).Should().BeEmpty();
        policy.Maintain().Should().Equal(cleared);
        policy.Snapshot(hottest: false, limit: 3).Should().Equal(first, incoming);
        AssertRetired(cleared);
        AssertRepresentation(policy);
    }

    [Test]
    public void BudgetedTransfersAndCandidateClearingDoNotConsumeExtraWork()
    {
        WindowTinyLfuPolicy<int> policy = new(3, seed: 7, adaptive: false, maximumCount: 3);
        // The same hash keeps the admission decision a deterministic cold tie.
        PolicyNode<int>.Standalone[] nodes =
        [
            new(1, 1, 7),
            new(2, 1, 7),
            new(3, 1, 7),
            new(4, 1, 7),
        ];
        foreach (PolicyNode<int> node in nodes)
        {
            policy.AddDeferred(node).Should().BeEmpty();
        }

        policy.Maintain(0).Should().BeEmpty();
        nodes.Should().OnlyContain(node => node.Queue == PolicyQueue.Window);
        for (int i = 0; i < 3; i++)
        {
            policy.Maintain(1).Should().BeEmpty();
            nodes[i].IsCandidate.Should().BeTrue();
            nodes[i + 1].Queue.Should().Be(PolicyQueue.Window);
            policy.ResidentCount.Should().Be(4);
        }

        policy.Maintain(1).Should().Equal(nodes[0]);
        nodes[1].IsCandidate.Should().BeTrue();
        nodes[2].IsCandidate.Should().BeTrue();
        policy.Maintain(1).Should().BeEmpty();
        nodes[1].IsCandidate.Should().BeFalse();
        nodes[2].IsCandidate.Should().BeTrue();
        policy.Maintain(1).Should().BeEmpty();
        nodes[2].IsCandidate.Should().BeFalse();
        policy.Snapshot(hottest: false, limit: 4).Should().Equal(nodes[1], nodes[2], nodes[3]);
        AssertRetired(nodes[0]);
        AssertRepresentation(policy);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ADelayedReadCannotRecordAnAccessAfterReuse(bool trackingHits)
    {
        using WindowTinyLfuEnginePolicy policy = new(
            maximum: 5,
            maximumResidentCount: 5,
            static _ => { },
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 8
        );
        var token = new PolicyEntry(1) { Generation = 2 };
        if (trackingHits)
            token.BeginObserving();
        int before = token.Observed;
        policy.OnAccess(token, 1);
        token.Observed.Should().Be(before);
        token.Generation.Should().Be(2);
        policy.ReadBufferForTesting.HasPublished.Should().BeFalse();

        policy.OnAccess(token, 2);
        if (trackingHits)
        {
            PolicyEntry.Hits(token.Observed).Should().Be(1);
            token.Generation.Should().Be(2);
        }
        else
        {
            policy.ReadBufferForTesting.HasPublished.Should().BeTrue();
            token.Generation.Should().Be(0);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ClearRetiresEntriesAndRejectsOldGenerationReads(bool queueReadBeforeClear)
    {
        using WindowTinyLfuEnginePolicy policy = new(
            maximum: 5,
            maximumResidentCount: 5,
            static _ => { },
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 8
        );
        PolicyEntry[] tokens = [new(1), new(2), new(3)];
        foreach (PolicyEntry token in tokens)
        {
            policy.OnPublish(token, 1);
        }

        policy.CleanUp();
        policy.OnAccess(tokens[0]);
        policy.CleanUp();
        PolicyNode<PolicyEntry>[] oldNodes = [.. tokens.Select(token => token.Node!)];
        oldNodes
            .Select(node => node.Queue)
            .Should()
            .BeEquivalentTo([PolicyQueue.Protected, PolicyQueue.Probation, PolicyQueue.Window]);
        if (queueReadBeforeClear)
        {
            // Clear drains this read first, promoting the last Probation entry.
            // Without it, Clear retires entries from all three queues.
            policy.OnAccess(tokens[1]);
        }

        policy.Clear();
        policy.Snapshot(hottest: false, limit: 5).Should().BeEmpty();
        tokens.Should().OnlyContain(token => token.Node == null);
        foreach (PolicyNode<PolicyEntry> node in oldNodes)
        {
            AssertRetired(node);
        }

        PolicyEntry fresh = new(4);
        policy.OnPublish(fresh, 0);
        foreach (PolicyEntry token in tokens)
        {
            policy.OnAccess(token);
        }

        policy.CleanUp();
        policy.Snapshot(hottest: false, limit: 5).Should().Equal(fresh);
        policy.GetReadBufferStatistics().Queued.Should().Be(0);
    }

    [Test]
    public void RetiringAWeightedEpochDropsEveryLinkIncludingZeroWeightRuns()
    {
        var policy = new WindowTinyLfuPolicy<int>(maximum: 1000, maximumCount: 128);
        var nodes = Enumerable.Range(0, 64).Select(i => Node(i, i % 4 == 0 ? 5 : 0)).ToArray();
        foreach (var node in nodes)
            policy.Add(node).Should().BeEmpty();
        foreach (var node in nodes.Take(8))
            policy.RecordAccess(node).Should().BeTrue();
        AssertRepresentation(policy);
        var order = policy.Snapshot(hottest: false, limit: nodes.Length);
        List<PolicyNode<int>> retired = [];
        policy.RetireAll(retired.Add);
        retired.Should().Equal(order);
        retired.Should().HaveCount(nodes.Length);
        foreach (var node in nodes)
            AssertRetired(node);
        policy.WeightedSize.Should().Be(0);
        policy.ResidentCount.Should().Be(0);
        AssertRepresentation(policy);
    }

    private static PolicyNode<int>.Standalone Node(int value, long weight = 1) =>
        new(value, weight, unchecked((uint)value * 0x9E3779B9u));

    private static void AssertRepresentation(WindowTinyLfuPolicy<int> policy)
    {
        policy.AssertInvariants();
        foreach (
            PolicyNode<int>.Standalone node in policy.Snapshot(hottest: false, limit: int.MaxValue)
        )
        {
            if (node.IsCandidate)
            {
                node.Queue.Should().Be(PolicyQueue.Probation);
            }

            node.PositivePrevious?.PositiveNext.Should().BeSameAs(node);
            node.PositiveNext?.PositivePrevious.Should().BeSameAs(node);
            if (node.Queue == PolicyQueue.Probation)
            {
                continue;
            }
        }
    }

    private static void AssertRetired<T>(PolicyNode<T> node)
        where T : notnull
    {
        node.IsAlive.Should().BeFalse();
        node.IsCandidate.Should().BeFalse();
        node.Queue.Should().Be(PolicyQueue.Retired);
        node.Previous.Should().BeNull();
        node.Next.Should().BeNull();
        node.PositivePrevious.Should().BeNull();
        node.PositiveNext.Should().BeNull();
    }
}
