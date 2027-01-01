using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class BulkReadRecordingTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void FullBulkOffersAccountForEveryHitAndRotateAfterPartialCapacity(bool record)
    {
        int signals = 0;
        using var policy = new WindowTinyLfuEnginePolicy(
            32,
            32,
            static _ => { },
            () =>
            {
                signals++;
                return false;
            },
            null,
            null,
            readStripeCount: 1,
            readStripeCapacity: 4,
            counters: record ? new() : null
        );
        var buffer = policy.ReadBufferForTesting;
        PolicyEntry[] tokens = [.. Enumerable.Range(0, 8).Select(i => new PolicyEntry((uint)i))];
        // The first offer has only two slots. A second offer finds
        // no space and should keep the next successful position intact.
        policy.OnAccess(tokens[6]);
        policy.OnAccess(tokens[7]);
        policy.OnBulkAccess(tokens, tokens.Length);
        policy.OnBulkAccess(tokens, tokens.Length);
        signals.Should().Be(1);
        long offered = 18;
        var actual = new List<PolicyEntry>();
        for (int i = 0; i < 3; i++)
        {
            if (i != 0)
            {
                policy.OnBulkAccess(tokens, tokens.Length);
                offered += tokens.Length;
            }
            buffer.DrainTo(actual.Add, 4).Should().Be(4);
            policy.CleanUp();
        }
        actual.Should().Equal(Enumerable.Range(6, 12).Select(i => tokens[i % 8]));
        var stats = buffer.GetStatistics();
        stats.Queued.Should().Be(0);
        stats.Dropped.Should().Be(record ? offered - actual.Count : 0);
        signals.Should().Be(3);
    }

    [Test]
    public void BulkAccessNeverPublishesUnusedPooledSlots()
    {
        using var policy = new WindowTinyLfuEnginePolicy(
            32,
            32,
            static _ => { },
            static () => false,
            null,
            null,
            readStripeCount: 1,
            readStripeCapacity: 8,
            counters: new()
        );
        PolicyEntry[] tokens = [.. Enumerable.Range(0, 8).Select(i => new PolicyEntry((uint)i))];
        policy.OnBulkAccess(tokens, 3);
        var actual = new List<PolicyEntry>();
        policy.ReadBufferForTesting.DrainTo(actual.Add, 8).Should().Be(3);
        actual.Should().Equal(tokens[..3]);
        policy.GetReadBufferStatistics().Dropped.Should().Be(0);
    }
}
