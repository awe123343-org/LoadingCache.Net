using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class WindowObservationTests
{
    private const int Capacity = 32_768;

    [Test]
    [Arguments("cleanup")]
    [Arguments("snapshot")]
    [Arguments("resize")]
    [Arguments("remove")]
    public void RecentReadsAreReplayedBeforePolicyBoundaries(string boundary)
    {
        var gate = new object();
        using var policy = Create(gate);
        PolicyEntry recent = Prime(policy, gate);
        PolicyEntry later = new(17);
        policy.OnPublish(later, 1);
        long before = policy.GetReadBufferStatistics().Enqueued;
        for (int i = 0; i < 15; i++)
            policy.OnAccess(recent);
        policy.GetReadBufferStatistics().Enqueued.Should().Be(before);
        policy.PendingRecentHits.Should().Be(15);

        switch (boundary)
        {
            case "cleanup":
                policy.CleanUp();
                break;
            case "resize":
                policy.SetMaximum(Capacity + 1, weighted: false);
                break;
            case "remove":
                policy.OnRemove(later);
                break;
        }

        policy
            .Snapshot(hottest: true, limit: 1)
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeSameAs(recent);
        policy.PendingRecentHits.Should().Be(0);
        policy.OnAccess(recent);
        policy.GetReadBufferStatistics().Enqueued.Should().Be(before + 1);
        policy.CleanUp();
        policy.AssertInvariants();
    }

    [Test]
    public void SaturatedHitsReturnToTheReadBufferAndCannotOutliveClear()
    {
        var gate = new object();
        using var policy = Create(gate);
        PolicyEntry recent = Prime(policy, gate);
        long before = policy.GetReadBufferStatistics().Enqueued;
        for (int i = 0; i < 16; i++)
            policy.OnAccess(recent);
        policy.GetReadBufferStatistics().Enqueued.Should().Be(before + 1);
        PolicyEntry next = new(100);
        policy.OnPublish(next, 1);
        policy.OnAccess(next);
        policy.Clear();

        PolicyEntry replacement = Prime(policy, gate);
        // Even an already captured token can only describe its old mapping.
        for (int i = 0; i < 20; i++)
            policy.OnAccess(next);
        policy.CleanUp();
        policy
            .Snapshot(hottest: true, limit: 1)
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeSameAs(replacement);
        policy.ResidentCount.Should().Be(Capacity);
        policy.AssertInvariants();
    }

    [Test]
    public void ContinuousAdmissionReplaysHitsBeforeARecentCandidateCanBeEvicted()
    {
        var gate = new object();
        using var policy = Create(gate);
        PolicyEntry recent = Prime(policy, gate);
        policy.OnAccess(recent);
        // A recent read must move this entry back before its original
        // position reaches the front, regardless of the victim choice.
        for (int i = 0; i < (Capacity + 99) / 100; i++)
            policy.OnPublish(new PolicyEntry(1), 1);
        policy.Snapshot(hottest: true, limit: 328).Should().Contain(recent);
        policy.ResidentCount.Should().Be(Capacity);
        policy.AssertInvariants();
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
            counters: new(),
            coordinationGate: gate,
            enableColdStart: true,
            deferWriteMaintenance: true,
            unitWeight: true
        );

    private static PolicyEntry Prime(WindowTinyLfuEnginePolicy policy, object gate)
    {
        lock (gate)
        {
            policy.TryBeginFillLocked(Capacity).Should().BeTrue();
            for (int i = 0; i < Capacity; i++)
                policy.FillOneLocked(new PolicyEntry(1));
        }

        PolicyEntry initial = new(1);
        policy.OnPublish(initial, 1);
        policy.CleanUp();
        policy.OnAccess(initial);
        PolicyEntry recent = new(1);
        policy.OnPublish(recent, 1);
        return recent;
    }
}
