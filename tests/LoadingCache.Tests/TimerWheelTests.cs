using System.Globalization;
using FluentAssertions;
using LoadingCache.Expiration;

namespace LoadingCache.Tests;

public sealed class TimerWheelTests
{
    private sealed class TestTimer<T>(T value) : ITimerItem
        where T : notnull
    {
        internal T Value { get; } = value;
        public int TimerSlot { get; set; }
        public int TimerBucket { get; set; }
        public ulong TimerDeadline { get; set; }
        internal bool IsScheduled => TimerSlot > 0;
        internal bool IsRetired => TimerSlot < 0;
    }

    [Test]
    public void AReplacementTakesOnlyItsOwnFutureBucketAndDeadline()
    {
        var wheel = new TimerWheel<TestTimer<int>>();
        var previous = new TestTimer<int>(1);
        var incoming = new TestTimer<int>(2);
        var other = new TestTimer<int>(3);
        wheel.Schedule(previous, 70);
        wheel.Schedule(other, 140);
        wheel.TrySubstitute(previous, other, 80).Should().BeFalse();
        wheel.TrySubstitute(previous, incoming, 0).Should().BeFalse();
        wheel.TrySubstitute(previous, incoming, 140).Should().BeFalse();
        wheel.TrySubstitute(previous, incoming, 80).Should().BeTrue();
        previous.IsRetired.Should().BeTrue();
        wheel.Count.Should().Be(2);
        wheel.Retire(previous).Should().BeFalse();
        wheel.AssertInvariants();

        wheel.Advance(70, 8).DueNodes.Should().BeEmpty();
        wheel.Advance(80, 8).DueNodes.Should().Equal(incoming);
        wheel.Advance(140, 8).DueNodes.Should().Equal(other);
        wheel.AssertInvariants();
    }

    [Test]
    public void AQueuedOrResumingBucketKeepsItsOriginalFrontier()
    {
        const ulong span = 524_288;
        var wheel = new TimerWheel<TestTimer<int>>();
        var first = new TestTimer<int>(1);
        var last = new TestTimer<int>(2);
        var incoming = new TestTimer<int>(3);
        wheel.Schedule(first, span);
        wheel.Schedule(last, span);
        wheel.Advance(span, 0).HasPending.Should().BeTrue();
        wheel.TrySubstitute(last, incoming, 2 * span).Should().BeFalse();
        wheel.Advance(span, 1).DueNodes.Should().Equal(first);
        wheel.TrySubstitute(last, incoming, 2 * span).Should().BeFalse();
        wheel.AssertInvariants();

        wheel.Retire(last).Should().BeTrue();
        wheel.Schedule(incoming, 2 * span);
        wheel.Advance(span, 1).DueNodes.Should().BeEmpty();
        wheel.Advance(2 * span, 8).DueNodes.Should().Equal(incoming);
        wheel.AssertInvariants();
    }

    [Test]
    public void RemovingAMovedFrontierLeavesTheRestOfThePassFrozen()
    {
        var wheel = new TimerWheel<TestTimer<int>>();
        var nodes = Enumerable.Range(0, 5).Select(i => new TestTimer<int>(i)).ToArray();
        wheel.Schedule(nodes[0], 64);
        foreach (var item in nodes[1..4])
            wheel.Schedule(item, 1);

        // The first expiration compacts the original tail into its slot.
        wheel.Advance(1, 1).DueNodes.Should().Equal(nodes[1]);
        wheel.AssertInvariants();
        wheel.Schedule(nodes[4], 1);
        wheel.Reschedule(nodes[3], 1).Should().BeTrue();
        wheel.Deschedule(nodes[0]).Should().BeTrue();
        wheel.AssertInvariants();

        var rest = wheel.Advance(1, 8);
        rest.DueNodes.Should().Equal(nodes[2]);
        rest.HasPending.Should().BeFalse();
        wheel.Advance(1, 8).DueNodes.Should().Equal(nodes[4], nodes[3]);
        wheel.AssertInvariants();
    }

    [Test]
    public void ReturningANestedBatchCannotChangeTheOuterResult()
    {
        var wheel = new TimerWheel<TestTimer<int>>();
        var nodes = Enumerable.Range(1, 4).Select(i => new TestTimer<int>(i)).ToArray();
        foreach (var node in nodes)
            wheel.Schedule(node, 1);

        var outer = wheel.Advance(1, 2);
        var inner = wheel.Advance(1, 1);
        inner.DueNodes.Should().Equal(nodes[2]);
        wheel.ReturnBatch(inner);
        var next = wheel.Advance(1, 1);
        next.DueNodes.Should().Equal(nodes[3]);
        outer.DueNodes.Should().Equal(nodes[0], nodes[1]);
        wheel.ReturnBatch(outer);
        next.DueNodes.Should().Equal(nodes[3]);
        wheel.ReturnBatch(next);
        wheel.AssertInvariants();
    }

    [Test]
    public void ElapsedBucketRevisitsTheSuffixAfterAPartialPass()
    {
        var wheel = new TimerWheel<TestTimer<int>>();
        var first = new TestTimer<int>(1);
        var second = new TestTimer<int>(2);
        var late = new TestTimer<int>(3);
        wheel.Schedule(first, 1);
        wheel.Schedule(second, 1);
        wheel.Advance(1, 1).DueNodes.Should().Equal(first);
        wheel.Schedule(late, 1);

        // The current tick moves past the pending bucket. Without the
        // elapsed visit, late has to wait for a full wheel rotation.
        var result = wheel.Advance(2, 8);
        result.DueNodes.Should().Equal(second, late);
        result.HasPending.Should().BeFalse();
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void CompactionAcrossPagesPreservesBucketOrderAndTheCapturedFrontier()
    {
        var wheel = new TimerWheel<TestTimer<int>>();
        var original = Enumerable.Range(0, 517).Select(i => new TestTimer<int>(i)).ToArray();
        foreach (var item in original)
            wheel.Schedule(item, 1);

        var first = wheel.Advance(1, 3);
        first.HasPending.Should().BeTrue();
        var due = first.DueNodes.ToList();
        wheel.Reschedule(original[^1], 1).Should().BeTrue();
        wheel.Retire(original[12]).Should().BeTrue();
        var added = new TestTimer<int>(-1);
        wheel.Schedule(added, 1);

        var pending = true;
        for (int pass = 0; pass < original.Length && pending; pass++)
        {
            var batch = wheel.Advance(1, 11);
            due.AddRange(batch.DueNodes);
            pending = batch.HasPending;
            wheel.AssertInvariants();
        }
        pending.Should().BeFalse();
        due.Should().Equal(original[..^1].Where(item => item != original[12]));
        wheel.Advance(1, 8).DueNodes.Should().Equal(original[^1], added);
        wheel.Count.Should().Be(0);

        foreach (var item in due)
            wheel.Schedule(item, 2);
        wheel.AssertInvariants();
        wheel.Advance(2, original.Length).DueNodes.Should().Equal(due);
        wheel.AssertInvariants();
    }

    [Test]
    public void RecycledSlotCannotBeAlteredThroughAnotherNodeOrAnotherWheel()
    {
        var left = new TimerWheel<TestTimer<int>>();
        var right = new TimerWheel<TestTimer<int>>();
        var retired = new TestTimer<int>(1);
        var other = new TestTimer<int>(2);
        var current = new TestTimer<int>(3);
        left.Schedule(retired, 1);
        right.Schedule(other, 1);
        int slot = retired.TimerSlot;
        other.TimerSlot.Should().Be(slot);
        left.Retire(retired).Should().BeTrue();
        left.Schedule(current, 2);
        current.TimerSlot.Should().Be(slot);
        left.Deschedule(other).Should().BeFalse();
        right.Retire(current).Should().BeFalse();
        left.Reschedule(retired, 1).Should().BeFalse();
        left.Reschedule(other, 1).Should().BeFalse();
        right.Advance(1, 1).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(other);
        left.Advance(1, 1).DueNodes.Should().BeEmpty();
        left.Advance(2, 1).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(current);
        left.AssertInvariants();
        right.AssertInvariants();
    }

    [Test]
    public void RetireAllDetachesEveryLevelAndRejectsReuseOfRetiredNodes()
    {
        TimerWheel<TestTimer<int>> wheel = new();
        ulong[] deadlines = [1, 64, 4_096, 131_072, 524_288];
        TestTimer<int>[] nodes = [.. deadlines.Select((_, index) => new TestTimer<int>(index))];
        for (int index = 0; index < nodes.Length; index++)
        {
            wheel.Schedule(nodes[index], deadlines[index]);
        }

        wheel.RetireAll();
        wheel.RetireAll();
        foreach (TestTimer<int> node in nodes)
        {
            node.IsRetired.Should().BeTrue();
            node.IsScheduled.Should().BeFalse();
            node.TimerSlot.Should().Be(-1);
            wheel.GetBucketId(node).Should().Be(-1);
            Action schedule = () => new TimerWheel<TestTimer<int>>().Schedule(node, 1);
            schedule.Should().ThrowExactly<InvalidOperationException>();
        }
        wheel.Count.Should().Be(0);
        wheel.GetNextDelay().Should().Be(ulong.MaxValue);
        wheel.Advance(524_288, 1).DueNodes.Should().BeEmpty();
        wheel.AssertInvariants();
    }

    [Test]
    public void RetireAllClearsPendingFrontiersIncludingARescheduledDueNode()
    {
        TimerWheel<TestTimer<int>> wheel = new();
        TestTimer<int>[] nodes =
        [
            .. Enumerable.Range(0, 8).Select(value => new TestTimer<int>(value)),
        ];
        foreach (TestTimer<int> node in nodes)
        {
            wheel.Schedule(node, 1);
        }
        TimerAdvanceResult<TestTimer<int>> first = wheel.Advance(1, 1);
        first.HasPending.Should().BeTrue();
        TestTimer<int> due = first.DueNodes.Should().ContainSingle().Which;
        wheel.Schedule(due, 2);

        wheel.RetireAll();
        nodes.Should().OnlyContain(node => node.IsRetired && !node.IsScheduled);
        wheel.Count.Should().Be(0);
        wheel.GetNextDelay().Should().Be(ulong.MaxValue);
        TimerAdvanceResult<TestTimer<int>> drained = wheel.Advance(2, 1);
        drained.DueNodes.Should().BeEmpty();
        drained.HasPending.Should().BeFalse();

        TestTimer<int> fresh = new(9);
        wheel.Schedule(fresh, 2);
        wheel.Advance(2, 1).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(fresh);
        wheel.AssertInvariants();
    }

    [Test]
    public void RetireAllLeavesDetachedDueNodesWithTheirCaller()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string> due = new("due");
        TestTimer<string> future = new("future");
        wheel.Schedule(due, 1);
        wheel.Schedule(future, 100);
        wheel.Advance(1, 8).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(due);
        wheel.RetireAll();

        future.IsRetired.Should().BeTrue();
        due.IsRetired.Should().BeFalse();
        due.IsScheduled.Should().BeFalse();
        due.TimerSlot.Should().Be(0);
        wheel.GetBucketId(due).Should().Be(-1);
        wheel.Retire(due).Should().BeTrue();
        due.IsRetired.Should().BeTrue();
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void ExpiresNodesAtEachHierarchyBoundary()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        ulong[] deadlines =
        [
            1,
            63,
            64,
            65,
            4_095,
            4_096,
            4_097,
            131_071,
            131_072,
            131_073,
            524_287,
            524_288,
        ];
        TestTimer<string>[] nodes =
        [
            .. deadlines.Select(
                (deadline, index) =>
                {
                    TestTimer<string> node = new(index.ToString(CultureInfo.InvariantCulture));
                    wheel.Schedule(node, deadline);
                    return node;
                }
            ),
        ];
        List<TestTimer<string>> due = Drain(wheel, 524_288, 64);
        due.Select(node => node.Value).Should().BeEquivalentTo(nodes.Select(node => node.Value));
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void SameBucketFutureNodeIsNotReturnedEarly()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string> node = new("future");
        wheel.Schedule(node, 60);
        wheel.Advance(10, 32).DueNodes.Should().BeEmpty();
        node.IsScheduled.Should().BeTrue();
        wheel.Advance(59, 32).DueNodes.Should().BeEmpty();
        wheel.Advance(60, 32).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(node);
        wheel.AssertInvariants();
    }

    [Test]
    public void RescheduleAndDeschedulePreserveIdentityLinks()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string> rescheduled = new("rescheduled");
        TestTimer<string> removed = new("removed");
        wheel.Schedule(rescheduled, 100);
        wheel.Reschedule(rescheduled, 5).Should().BeTrue();
        wheel.Advance(5, 8).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(rescheduled);
        wheel.Schedule(removed, 200);
        wheel.Deschedule(removed).Should().BeTrue();
        wheel.Deschedule(removed).Should().BeFalse();
        wheel.Advance(200, 8).DueNodes.Should().BeEmpty();
        wheel.Retire(rescheduled).Should().BeTrue();
        wheel.Retire(rescheduled).Should().BeFalse();
        wheel.AssertInvariants();
    }

    [Test]
    public void RetiringAQueuedNodeDoesNotStrandItsBucket()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string> retired = new("retired");
        TestTimer<string> survivor = new("survivor");
        wheel.Schedule(retired, 64);
        wheel.Schedule(survivor, 65);
        wheel.Retire(retired).Should().BeTrue();
        wheel.Advance(65, 16).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(survivor);
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void BudgetReturnsAContinuationWithoutDroppingNodes()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string>[] nodes =
        [
            .. Enumerable
                .Range(1, 32)
                .Select(value => new TestTimer<string>(
                    value.ToString(CultureInfo.InvariantCulture)
                )),
        ];
        foreach (TestTimer<string> node in nodes)
        {
            wheel.Schedule(node, uint.Parse(node.Value, CultureInfo.InvariantCulture));
        }

        HashSet<TestTimer<string>> due = [];
        TimerAdvanceResult<TestTimer<string>> result = wheel.Advance(32, 3);
        while (true)
        {
            due.UnionWith(result.DueNodes);
            if (!result.HasPending)
            {
                break;
            }

            result = wheel.Advance(32, 3);
        }

        due.Should().BeEquivalentTo(nodes);
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void BudgetContinuationDoesNotReprocessRescheduledNodes()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string>[] nodes =
        [
            .. Enumerable
                .Range(0, 100)
                .Select(value => new TestTimer<string>(
                    value.ToString(CultureInfo.InvariantCulture)
                )),
        ];
        foreach (TestTimer<string> node in nodes)
        {
            wheel.Schedule(node, 1);
        }

        List<TestTimer<string>> due = Drain(wheel, 1, 10);
        due.Should().BeEquivalentTo(nodes);
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void DescheduledContinuationTailDoesNotBusyLoop()
    {
        TimerWheel<TestTimer<int>> wheel = new();
        TestTimer<int> survivor = new(1);
        TestTimer<int> tail = new(2);
        wheel.Schedule(survivor, 100_000_000);
        wheel.Schedule(tail, 100_000_000);
        wheel.Advance(524_288, 1).HasPending.Should().BeTrue();
        wheel.Deschedule(tail).Should().BeTrue();
        for (int value = 3; value < 10_003; value++)
        {
            wheel.Schedule(new TestTimer<int>(value), 100_000_000);
        }

        bool settled = false;
        for (int i = 0; i < 100; i++)
        {
            if (wheel.Advance(524_288, 1).HasPending)
            {
                continue;
            }

            settled = true;
            break;
        }

        settled.Should().BeTrue();
        wheel.Count.Should().Be(10_001);
        wheel.GetNextDelay().Should().BeGreaterThan(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void RetiredContinuationTailDoesNotBusyLoop()
    {
        TimerWheel<TestTimer<int>> wheel = new();
        TestTimer<int> survivor = new(1);
        TestTimer<int> tail = new(2);
        wheel.Schedule(survivor, 100_000_000);
        wheel.Schedule(tail, 100_000_000);
        wheel.Advance(524_288, 1).HasPending.Should().BeTrue();
        wheel.Retire(tail).Should().BeTrue();
        bool settled = false;
        for (int i = 0; i < 100; i++)
        {
            if (wheel.Advance(524_288, 1).HasPending)
            {
                continue;
            }

            settled = true;
            break;
        }

        settled.Should().BeTrue();
        wheel.Count.Should().Be(1);
        wheel.GetNextDelay().Should().BeGreaterThan(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void RescheduledContinuationTailDoesNotBusyLoop()
    {
        TimerWheel<TestTimer<int>> wheel = new();
        TestTimer<int> survivor = new(1);
        TestTimer<int> tail = new(2);
        wheel.Schedule(survivor, 100_000_000);
        wheel.Schedule(tail, 100_000_000);
        wheel.Advance(524_288, 1).HasPending.Should().BeTrue();
        wheel.Reschedule(tail, 600_000).Should().BeTrue();
        bool settled = false;
        for (int i = 0; i < 100; i++)
        {
            if (wheel.Advance(524_288, 1).HasPending)
            {
                continue;
            }

            settled = true;
            break;
        }

        settled.Should().BeTrue();
        wheel.Count.Should().Be(2);
        wheel.Advance(600_000, 16).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(tail);
        wheel.AssertInvariants();
    }

    [Test]
    public void CrossWheelDescheduleCannotMutateTheOwningWheel()
    {
        TimerWheel<TestTimer<string>> owner = new();
        TimerWheel<TestTimer<string>> other = new();
        TestTimer<string> node = new("owned");
        owner.Schedule(node, 100);
        other.Deschedule(node).Should().BeFalse();
        node.IsScheduled.Should().BeTrue();
        other.Retire(node).Should().BeFalse();
        owner.Advance(100, 16).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(node);
        owner.AssertInvariants();
        other.AssertInvariants();
    }

    [Test]
    public void WrapAroundUsesUnsignedMonotonicDistance()
    {
        const ulong start = ulong.MaxValue - 2;
        TimerWheel<TestTimer<string>> wheel = new(start);
        TestTimer<string> beforeWrap = new("before-wrap");
        TestTimer<string> afterWrap = new("after-wrap");
        wheel.Schedule(beforeWrap, unchecked(start + 1));
        wheel.Schedule(afterWrap, unchecked(start + 4));
        TimerAdvanceResult<TestTimer<string>> result = wheel.Advance(1, 16);
        result.DueNodes.Should().BeEquivalentTo([beforeWrap, afterWrap]);
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void LargeForwardJumpVisitsOuterWheelAndExpiresDueNodes()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string> node = new("large-jump");
        wheel.Schedule(node, 1000);
        TimerAdvanceResult<TestTimer<string>> result = wheel.Advance(1_000_000, 128);
        result.DueNodes.Should().ContainSingle().Which.Should().BeSameAs(node);
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void PastDeadlineIsPlacedInTheCurrentBucketForImmediateCleanup()
    {
        TimerWheel<TestTimer<string>> wheel = new(100);
        TestTimer<string> node = new("past");
        wheel.Schedule(node, 50);
        wheel.GetNextDelay().Should().Be(0);
        wheel.Advance(100, 16).DueNodes.Should().ContainSingle().Which.Should().BeSameAs(node);
        wheel.AssertInvariants();
    }

    [Test]
    public void DeadlineBeyondTheSignedHalfRangeIsRejected()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string> node = new("too-far");
        Action action = () => wheel.Schedule(node, (ulong)long.MaxValue + 1);
        action.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Test]
    public void MaximumSupportedForwardDurationUsesTheOuterWheel()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string> node = new("maximum");
        wheel.Schedule(node, long.MaxValue);
        wheel
            .Advance(long.MaxValue, int.MaxValue)
            .DueNodes.Should()
            .ContainSingle()
            .Which.Should()
            .BeSameAs(node);
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    [Test]
    public void BackwardClockMoveDoesNotExpireFutureNodes()
    {
        TimerWheel<TestTimer<string>> wheel = new(100);
        TestTimer<string> node = new("future");
        wheel.Schedule(node, 200);
        wheel.Advance(90, 16).DueNodes.Should().BeEmpty();
        node.IsScheduled.Should().BeTrue();
        wheel.CurrentTime.Should().Be(100);
        wheel.AssertInvariants();
    }

    [Test]
    public void NextDelayIsBoundedByTheNextBucketBoundary()
    {
        TimerWheel<TestTimer<string>> wheel = new();
        TestTimer<string> node = new("next");
        wheel.Schedule(node, 100);
        wheel.GetNextDelay().Should().Be(64);
        wheel.Advance(64, 16).DueNodes.Should().BeEmpty();
        wheel.GetNextDelay().Should().Be(36);
        wheel.Advance(100, 16).DueNodes.Should().ContainSingle();
        wheel.GetNextDelay().Should().Be(ulong.MaxValue);
    }

    [Test]
    public void DelayMatchesAFullBucketScanAcrossEveryRotationAndRelink()
    {
        var random = new Random(0x51CA);
        TimerWheel<TestTimer<int>> wheel = new(63);
        TestTimer<int>[] nodes = [.. Enumerable.Range(0, 100).Select(i => new TestTimer<int>(i))];
        ulong[] spans = [1, 64, 4_096, 131_072, 524_288];
        int[] widths = [64, 64, 32, 4, 1];
        for (int step = 0; step < 4096; step++)
        {
            TestTimer<int> selected = nodes[random.Next(nodes.Length)];
            ulong span = spans[random.Next(spans.Length)];
            ulong deadline = wheel.CurrentTime + (ulong)random.Next(65) * span;
            if (!selected.IsScheduled)
                wheel.Schedule(selected, deadline);
            else if (step % 3 == 0)
                wheel.Deschedule(selected).Should().BeTrue();
            else
                wheel.Reschedule(selected, deadline).Should().BeTrue();

            if (step % 8 == 0)
            {
                Drain(wheel, wheel.CurrentTime + (ulong)random.Next(1, 16384), 3);
                wheel.AssertInvariants();
            }
            ulong minimum = ulong.MaxValue;
            foreach (TestTimer<int> node in nodes)
            {
                if (!node.IsScheduled)
                    continue;
                int index = wheel.GetBucketId(node);
                int level = 0;
                while (index >= widths[level])
                    index -= widths[level++];
                ulong tick = spans[level];
                ulong width = (ulong)widths[level];
                ulong current = wheel.CurrentTime / tick % width;
                ulong distance = ((ulong)index + width - current) % width;
                ulong delay =
                    distance == 0 && level != 0
                        ? tick - wheel.CurrentTime % tick
                        : distance * tick - wheel.CurrentTime % tick;
                minimum = Math.Min(minimum, delay);
            }
            wheel.GetNextDelay().Should().Be(minimum, "at mutation {0}", step);
        }
        wheel.RetireAll();
        wheel.AssertInvariants();
        wheel.GetNextDelay().Should().Be(ulong.MaxValue);
    }

    [Test]
    public void EmptyPendingAndRetainedBatchesKeepIndependentMembership()
    {
        TimerWheel<TestTimer<int>> wheel = new();
        var first = new TestTimer<int>(1);
        var second = new TestTimer<int>(2);
        wheel.Schedule(first, 1);
        wheel.Schedule(second, 1);
        var deferred = wheel.Advance(1, 0);
        deferred.HasPending.Should().BeTrue();
        deferred.DueNodes.Should().BeEmpty();
        wheel.GetNextDelay().Should().Be(0);
        var earlier = wheel.Advance(1, 1);
        earlier.HasPending.Should().BeTrue();
        var later = wheel.Advance(1, 2);
        later.HasPending.Should().BeFalse();
        later.DueNodes.Should().ContainSingle().Which.Should().BeSameAs(second);
        earlier.DueNodes.Should().ContainSingle().Which.Should().BeSameAs(first);
        deferred.DueNodes.Should().BeEmpty();
        wheel.GetNextDelay().Should().Be(ulong.MaxValue);
        wheel.AssertInvariants();
    }

    [Test]
    public void FixedSeedOracleFindsEveryDueNodeAfterRepeatedAdvances()
    {
        Random random = new(0x5EED);
        TimerWheel<TestTimer<int>> wheel = new();
        Dictionary<int, TestTimer<int>> scheduled = [];
        for (int key = 0; key < 256; key++)
        {
            ulong deadline = (ulong)random.Next(1, 50_000);
            TestTimer<int> node = new(key);
            scheduled.Add(key, node);
            wheel.Schedule(node, deadline);
        }

        HashSet<int> expired = [];
        for (ulong now = 0; now <= 50_000; now += 257)
        {
            TimerAdvanceResult<TestTimer<int>> result = wheel.Advance(now, 64);
            while (true)
            {
                expired.UnionWith(result.DueNodes.Select(node => node.Value));
                if (!result.HasPending)
                {
                    break;
                }

                result = wheel.Advance(now, 64);
            }
        }

        TimerAdvanceResult<TestTimer<int>> final = wheel.Advance(50_000, 64);
        while (true)
        {
            expired.UnionWith(final.DueNodes.Select(node => node.Value));
            if (!final.HasPending)
            {
                break;
            }

            final = wheel.Advance(50_000, 64);
        }

        expired.Should().BeEquivalentTo(scheduled.Keys);
        wheel.Count.Should().Be(0);
        wheel.AssertInvariants();
    }

    private static List<TestTimer<T>> Drain<T>(
        TimerWheel<TestTimer<T>> wheel,
        ulong now,
        int budget
    )
        where T : notnull
    {
        List<TestTimer<T>> result = [];
        TimerAdvanceResult<TestTimer<T>> batch = wheel.Advance(now, budget);
        while (true)
        {
            result.AddRange(batch.DueNodes);
            if (!batch.HasPending)
            {
                return result;
            }

            batch = wheel.Advance(now, budget);
        }
    }
}
