using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class ReadRecordingStateTests
{
    [Test]
    [Arguments("flush")]
    [Arguments("cleanup")]
    [Arguments("snapshot")]
    public void WriteDrainActivatesReadRecordingAndClearRestoresColdStart(string drain)
    {
        using WindowTinyLfuEnginePolicy policy = CreatePolicy(maximum: 4);
        var first = CreateToken(1);
        var second = CreateToken(2);
        policy.OnPublish(first, 1);
        DrainWrites(policy, drain);
        policy.OnAccess(first);
        policy.IsSketchInitialized.Should().BeFalse();
        policy.GetReadBufferStatistics().Enqueued.Should().Be(0);
        policy.OnPublish(second, 1);
        DrainWrites(policy, drain);
        policy.OnAccess(second);
        policy.IsSketchInitialized.Should().BeTrue();
        policy.GetReadBufferStatistics().Enqueued.Should().Be(1);
        policy.Clear();
        var third = CreateToken(3);
        var fourth = CreateToken(4);
        policy.OnPublish(third, 1);
        DrainWrites(policy, drain);
        policy.OnAccess(first);
        policy.OnAccess(third);
        policy.IsSketchInitialized.Should().BeFalse();
        policy.GetReadBufferStatistics().Enqueued.Should().Be(1);
        policy.OnPublish(fourth, 1);
        DrainWrites(policy, drain);
        policy.OnAccess(fourth);
        policy.IsSketchInitialized.Should().BeTrue();
        policy.GetReadBufferStatistics().Enqueued.Should().Be(2);
        policy.CleanUp();
        policy.GetReadBufferStatistics().Queued.Should().Be(0);
        policy
            .Snapshot(hottest: true, limit: 4)
            .Should()
            .BeEquivalentTo([third, fourth], options => options.ComparingByValue<PolicyEntry>());
    }

    [Test]
    [Arguments(6)]
    [Arguments(8)]
    [Arguments(16)]
    public void ResizeActivatesReadsAndRemovalBelowThresholdDoesNotDisableThem(int maximum)
    {
        using WindowTinyLfuEnginePolicy policy = CreatePolicy(maximum: 8);
        var first = CreateToken(1);
        policy.OnPublish(first, 1);
        policy.FlushWrites();
        policy.OnAccess(first);
        policy.IsSketchInitialized.Should().BeFalse();
        policy.GetReadBufferStatistics().Enqueued.Should().Be(0);
        // Same-size, smaller, and larger maxima all explicitly initialize the sketch,
        // even though one resident is below every selected half-capacity threshold.
        policy.SetMaximum(maximum, weighted: false);
        policy.OnAccess(first);
        policy.IsSketchInitialized.Should().BeTrue();
        policy.GetReadBufferStatistics().Enqueued.Should().Be(1);
        policy.OnRemove(first);
        policy.FlushWrites();
        policy.ResidentCount.Should().Be(0);
        var second = CreateToken(2);
        policy.OnPublish(second, 1);
        policy.FlushWrites();
        policy.OnAccess(second);
        policy.IsSketchInitialized.Should().BeTrue();
        policy.GetReadBufferStatistics().Enqueued.Should().Be(2);
        policy.CleanUp();
        policy.GetReadBufferStatistics().Queued.Should().Be(0);
        policy
            .Snapshot(hottest: true, limit: 4)
            .Should()
            .BeEquivalentTo([second], options => options.ComparingByValue<PolicyEntry>());
    }

    private static void DrainWrites(WindowTinyLfuEnginePolicy policy, string drain)
    {
        switch (drain)
        {
            case "flush":
                policy.FlushWrites();
                break;
            case "cleanup":
                policy.CleanUp();
                break;
            case "snapshot":
                policy.Snapshot(hottest: true, limit: 4);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(drain));
        }
    }

    private static WindowTinyLfuEnginePolicy CreatePolicy(long maximum) =>
        new(
            maximum,
            maximumResidentCount: checked((int)maximum),
            static _ => { },
            requestMaintenance: static () => false,
            beforeMaintenance: null,
            beforeMaintenanceSignalClear: null,
            readStripeCount: 1,
            readStripeCapacity: 8,
            counters: new(),
            enableColdStart: true
        );

    private static PolicyEntry CreateToken(int value) => new(unchecked((uint)value * 0x9E3779B9u));
}
