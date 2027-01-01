using System.Numerics;
using FluentAssertions;
using LoadingCache.Diagnostics;

namespace LoadingCache.Tests;

public sealed class StripedCacheCountersTests
{
    [Test]
    public void SnapshotKeepsItsSampleAfterFurtherUpdates()
    {
        StripedCacheCounters counters = new(4);
        counters.Add(CacheCounterKind.Misses, 5);
        var first = counters.Snapshot();
        counters.Add(CacheCounterKind.Misses, 7);

        first[CacheCounterKind.Misses].Should().Be(5);
        counters.Snapshot()[CacheCounterKind.Misses].Should().Be(12);
        default(CacheCounterSnapshot)[CacheCounterKind.Misses].Should().Be(0);
    }

    [Test]
    public void OverflowingUnitAddsExposeSaturationEvenWhileTheFirstWriterIsPaused()
    {
        long value = long.MaxValue;
        // Stop the first increment just after its atomic add. Another producer
        // and a snapshot can both reach this location before it restores MaxValue.
        Interlocked.Increment(ref value).Should().Be(long.MinValue);
        SaturatingCounter.Read(ref value).Should().Be(long.MaxValue);
        SaturatingCounter.Increment(ref value);
        value.Should().Be(long.MaxValue);
        SaturatingCounter.Increment(ref value);
        SaturatingCounter.Read(ref value).Should().Be(long.MaxValue);
    }

    [Test]
    public void ParallelAddsAreExactAfterQuiescence()
    {
        StripedCacheCounters counters = new(8);
        const int workerCount = 8;
        const int incrementsPerWorker = 20_000;
        Parallel.For(0, workerCount, _ =>
        {
            for (int index = 0; index < incrementsPerWorker; index++)
            {
                counters.Add(CacheCounterKind.Hits);
                counters.Add(CacheCounterKind.TotalLoadTimeTicks, 3);
            }
        });
        CacheCounterSnapshot snapshot = counters.Snapshot();
        snapshot[CacheCounterKind.Hits].Should().Be(workerCount * incrementsPerWorker);
        snapshot[CacheCounterKind.TotalLoadTimeTicks]
            .Should()
            .Be(workerCount * incrementsPerWorker * 3L);
    }

    [Test]
    public void SingleStripeCounterSaturatesAtLongMaxValue()
    {
        StripedCacheCounters counters = new(1);
        counters.Add(CacheCounterKind.Misses, long.MaxValue - 1);
        counters.Add(CacheCounterKind.Misses, 2);
        counters.Snapshot()[CacheCounterKind.Misses].Should().Be(long.MaxValue);
    }

    [Test]
    public void EveryCounterSaturatesAcrossRepeatedUnitAdds()
    {
        StripedCacheCounters counters = new(1);
        for (int index = 0; index < (int)CacheCounterKind.Count; index++)
        {
            CacheCounterKind counter = (CacheCounterKind)index;
            counters.Add(counter, long.MaxValue - 1);
            counters.Add(counter);
            counters.Snapshot()[counter].Should().Be(long.MaxValue);
            counters.Add(counter);
            counters.Snapshot()[counter].Should().Be(long.MaxValue);
        }
    }

    [Test]
    [Arguments(37L)]
    [Arguments(long.MaxValue - 17)]
    public async Task CollidingUnitAndArbitraryAddsAreExactAfterQuiescence(long initialValue)
    {
        StripedCacheCounters counters = new(4);
        const int stripe = 2;
        const int incrementsPerWorker = 2_048;
        long[] deltas = [0, 2, 17, 1_024];
        counters.AddToStripeForTesting(stripe, CacheCounterKind.TotalLoadTimeTicks, initialValue);
        using CountdownEvent ready = new(deltas.Length);
        using ManualResetEventSlim start = new();
        Task[] workers = new Task[deltas.Length];
        for (int worker = 0; worker < workers.Length; worker++)
        {
            workers[worker] = Task.Factory.StartNew(
                static state =>
                {
                    var work = ((
                        StripedCacheCounters Counters,
                        CountdownEvent Ready,
                        ManualResetEventSlim Start,
                        long Delta
                    ))
                        state!;
                    work.Ready.Signal();
                    work.Start.Wait();
                    for (int index = 0; index < incrementsPerWorker; index++)
                    {
                        work.Counters.AddToStripeForTesting(
                            stripe,
                            CacheCounterKind.TotalLoadTimeTicks
                        );
                        work.Counters.AddToStripeForTesting(
                            stripe,
                            CacheCounterKind.TotalLoadTimeTicks,
                            work.Delta
                        );
                    }
                },
                (counters, ready, start, deltas[worker]),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
        }

        try
        {
            ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        }
        finally
        {
            // The gate starts colliding writers together. Exact counts are
            // asserted only after every writer has completed.
            start.Set();
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        }

        BigInteger sum = deltas.Aggregate((BigInteger)initialValue, static (total, delta) =>
            total + (BigInteger)incrementsPerWorker * (delta + 1)
        );
        long expected = (long)BigInteger.Min(sum, long.MaxValue);
        counters.Snapshot()[CacheCounterKind.TotalLoadTimeTicks].Should().Be(expected);
    }

    [Test]
    public void AggregateSnapshotSaturatesAcrossStripes()
    {
        StripedCacheCounters counters = new(4);
        counters.AddToStripeForTesting(0, CacheCounterKind.EvictedWeight, long.MaxValue - 10);
        counters.AddToStripeForTesting(1, CacheCounterKind.EvictedWeight, 11);
        counters.Snapshot()[CacheCounterKind.EvictedWeight].Should().Be(long.MaxValue);
    }

    [Test]
    public void InvalidCounterAndDeltaAreRejectedWithoutMutation()
    {
        StripedCacheCounters counters = new(1);
        Action invalidCounter = () => counters.Add((CacheCounterKind)byte.MaxValue);
        Action countSentinel = () => counters.Add(CacheCounterKind.Count);
        Action invalidDelta = () => counters.Add(CacheCounterKind.Hits, -1);
        invalidCounter.Should().Throw<ArgumentOutOfRangeException>();
        countSentinel.Should().Throw<ArgumentOutOfRangeException>();
        invalidDelta.Should().Throw<ArgumentOutOfRangeException>();
        counters.Snapshot()[CacheCounterKind.Hits].Should().Be(0);
    }

    [Test]
    public void InvalidStripeCountsAreRejected()
    {
        Action zero = () => CreateCounters(0);
        Action nonPowerOfTwo = () => CreateCounters(3);
        Action tooLarge = () => CreateCounters(128);
        zero.Should().Throw<ArgumentOutOfRangeException>();
        nonPowerOfTwo.Should().Throw<ArgumentOutOfRangeException>();
        tooLarge.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Test]
    public void StripeNormalizationIsBoundedPowerOfTwo()
    {
        StripedCacheCounters.NormalizeStripeCount(1).Should().Be(1);
        StripedCacheCounters.NormalizeStripeCount(3).Should().Be(4);
        StripedCacheCounters.NormalizeStripeCount(64).Should().Be(64);
        StripedCacheCounters.NormalizeStripeCount(65).Should().Be(64);
    }

    [Test]
    public async Task SnapshotValuesRemainNonNegativeDuringConcurrentUpdates(
        CancellationToken cancellationToken
    )
    {
        // An unbounded, inlined add loop can prevent GC suspension and
        // block the very reader responsible for cancelling it. Use finite
        // rounds so the reader observes progress even on a single core.
        const int rounds = 100;
        const int writes = 4096;
        StripedCacheCounters counters = new(8);
        using var start = new Barrier(2);
        void Rendezvous()
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10), cancellationToken))
                throw new TimeoutException("Snapshot reader and writer did not rendezvous.");
        }

        Task writer = Task.Factory.StartNew(
            () =>
            {
                for (int round = 0; round < rounds; round++)
                {
                    Rendezvous();
                    for (int i = 0; i < writes; i++)
                    {
                        counters.Add(CacheCounterKind.RefreshSuccesses);
                        counters.Add(CacheCounterKind.ListenerFailures);
                    }
                }
            },
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

        try
        {
            for (int round = 0; round < rounds; round++)
            {
                Rendezvous();
                for (int i = 0; i < 100; i++)
                {
                    CacheCounterSnapshot snapshot = counters.Snapshot();
                    snapshot[CacheCounterKind.RefreshSuccesses]
                        .Should()
                        .BeInRange(round * writes, (round + 1L) * writes);
                    for (int counter = 0; counter < (int)CacheCounterKind.Count; counter++)
                        snapshot[(CacheCounterKind)counter].Should().BeGreaterThanOrEqualTo(0);
                }
            }
        }
        finally
        {
            await writer.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }

        var final = counters.Snapshot();
        final[CacheCounterKind.RefreshSuccesses].Should().Be(rounds * writes);
        final[CacheCounterKind.ListenerFailures].Should().Be(rounds * writes);
    }

    [Test]
    public void MetadataDoesNotGrowWithThreadsOrKeys()
    {
        StripedCacheCounters counters = new(8);
        int slotCount = counters.CounterSlotCount;
        Parallel.For(0, 256, index =>
        {
            counters.Add(CacheCounterKind.Misses, index + 1L);
        });
        counters.StripeCount.Should().Be(8);
        counters.CounterSlotCount.Should().Be(slotCount);
        counters.Snapshot()[CacheCounterKind.Misses].Should().Be(256L * 257 / 2);
    }

    [Test]
    public void ZeroDeltaDoesNotChangeCounters()
    {
        StripedCacheCounters counters = new(1);
        counters.Add(CacheCounterKind.Hits, 0);
        counters.AddToStripeForTesting(0, CacheCounterKind.Hits, 0);
        counters.Snapshot()[CacheCounterKind.Hits].Should().Be(0);
    }

    [Test]
    public Task HotCounterUpdatesDoNotAllocatePerEvent() =>
        AllocationTestProcess.VerifyAsync("counter");

    private static void CreateCounters(int stripeCount) =>
        _ = new StripedCacheCounters(stripeCount);
}
