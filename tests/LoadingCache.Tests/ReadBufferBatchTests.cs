using System.Runtime.CompilerServices;
using FluentAssertions;
using LoadingCache.Maintenance;

namespace LoadingCache.Tests;

public sealed class ReadBufferBatchTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task ConcurrentPauseClaimsHaveDistinctUsableIds(
        CancellationToken cancellationToken
    )
    {
        // Pause IDs are compared with a thread-local full observation that
        // can outlive its original buffer and be reused on another owner.
        var ids = new long[32_768];
        const int workers = 4;
        using var start = new Barrier(workers);
        await Task.WhenAll(
            Enumerable
                .Range(0, workers)
                .Select(worker =>
                    Task.Factory.StartNew(
                        () =>
                        {
                            if (!start.SignalAndWait(TestTimeout, cancellationToken))
                                throw new TimeoutException(
                                    "Pause claim workers did not rendezvous."
                                );
                            int length = ids.Length / workers;
                            for (int i = 0; i < length; ++i)
                                ids[worker * length + i] = ReadBufferThreadProbe.NextPause();
                        },
                        cancellationToken,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    )
                )
        );
        ids.All(id => id is > 0 and < long.MaxValue).Should().BeTrue();
        ids.Distinct().Count().Should().Be(ids.Length);
    }

    [Test]
    public async Task RememberingFullNeverWaitsForAnActiveDrainOrHidesItsReleasedSlot()
    {
        using var buffer = new StripedReadBuffer<int>(1, 2);
        await using var gate = new BlockingTestHook(TestTimeout);
        buffer.TryEnqueue(1).Should().BeTrue();
        buffer.TryEnqueue(2).Should().BeTrue();
        buffer.TryRememberFull();
        buffer.TryOffer(3).Should().Be(ReadBufferOfferResult.Full);
        Task<int> drain = Task.Factory.StartNew(
            () => buffer.DrainTo(_ => gate.Invoke(), 1),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        try
        {
            await gate.Entered.WaitAsync(TestTimeout);
            buffer.TryRememberFull();
            buffer.TryResumeConsumer().Should().BeFalse();
            drain.IsCompleted.Should().BeFalse();
        }
        finally
        {
            gate.Release();
            (await drain.WaitAsync(TestTimeout)).Should().Be(1);
        }
        gate.TimedOut.Should().BeFalse();
        buffer.TryEnqueue(4).Should().BeTrue();
        var remaining = new List<int>();
        buffer.DrainTo(remaining.Add, 2).Should().Be(2);
        remaining.Should().Equal(2, 4);
        buffer.GetStatistics().DroppedFull.Should().Be(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void LocalityChangeSelectsFreshStripesWithoutLosingPreviousBatches(bool statistics)
    {
        ulong previous = ReadBufferThreadProbe.ExchangeForTesting(1UL << 32);
        try
        {
            using var buffer = new StripedReadBuffer<int>(4, 2, statistics);
            buffer.TryResumeConsumer().Should().BeFalse();
            for (int stripe = 0; stripe < 4; stripe++)
            {
                buffer.TryEnqueue(stripe * 2).Should().BeTrue();
                buffer.TryEnqueue(stripe * 2 + 1).Should().BeTrue();
                buffer.TryRememberFull();
                buffer.TryOffer(99).Should().Be(ReadBufferOfferResult.Full);
                buffer.TryResumeConsumer().Should().BeTrue();
                buffer.TryResumeConsumer().Should().BeFalse();
                buffer.TryChangeStripe();
            }
            buffer.StripeCountForTesting.Should().Be(4);
            buffer.TryOffer(99).Should().Be(ReadBufferOfferResult.Full);
            var values = new List<int>();
            buffer.DrainTo(values.Add, 8).Should().Be(8);
            values.Order().Should().Equal(Enumerable.Range(0, 8));
            var counts = buffer.GetStatistics();
            counts.DroppedFull.Should().Be(statistics ? 5 : 0);
            counts.Dequeued.Should().Be(statistics ? 8 : 0);
            counts.Queued.Should().Be(0);
            buffer.Dispose();
            buffer.TryChangeStripe();
            buffer.TryResumeConsumer().Should().BeFalse();
            buffer.TryOffer(100).Should().Be(ReadBufferOfferResult.Shutdown);
        }
        finally
        {
            ReadBufferThreadProbe.ExchangeForTesting(previous);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void AFullStripeObservationDoesNotCrossBuffersDrainsOrShutdown(bool statistics)
    {
        using var first = new StripedReadBuffer<int>(1, 1, statistics);
        using var second = new StripedReadBuffer<int>(1, 1, statistics);
        first.TryEnqueue(1).Should().BeTrue();
        first.TryRememberFull();
        first.TryOffer(2).Should().Be(ReadBufferOfferResult.Full);
        first.TryOffer(3).Should().Be(ReadBufferOfferResult.Full);
        second.TryRememberFull();
        second.TryEnqueue(4).Should().BeTrue();
        first.TryRead(out int old).Should().BeTrue();
        old.Should().Be(1);
        first.TryEnqueue(5).Should().BeTrue();
        first.TryRememberFull();
        first.TryOffer(6).Should().Be(ReadBufferOfferResult.Full);
        first.DrainTo(item => item.Should().Be(5), 1).Should().Be(1);
        first.TryEnqueue(7).Should().BeTrue();
        first.TryRememberFull();
        first.TryOffer(8).Should().Be(ReadBufferOfferResult.Full);
        first.Dispose();
        first.TryOffer(9).Should().Be(ReadBufferOfferResult.Shutdown);
        first.GetStatistics().DroppedFull.Should().Be(statistics ? 4 : 0);
        first.GetStatistics().DroppedShutdown.Should().Be(statistics ? 2 : 0);
    }

    [Test]
    public void AFullRetryStripeDoesNotSuppressThePrimaryStripe()
    {
        using var buffer = new StripedReadBuffer<int>(2, 4);
        buffer.TryEnqueue(0).Should().BeTrue();
        Expand(buffer, 0, 2);
        for (int i = 0; i < 4; i++)
            OfferOnStripe(buffer, i, 1).Should().Be(ReadBufferOfferResult.Success);
        ulong previous = ReadBufferThreadProbe.ExchangeForTesting(1UL << 32);
        try
        {
            buffer.TryRememberFull();
            buffer.SetForcedCasFailuresForTesting(1);
            buffer.TryOffer(5).Should().Be(ReadBufferOfferResult.Full);
            buffer.TryOffer(6).Should().Be(ReadBufferOfferResult.Success);
            buffer.GetStatistics().DroppedFull.Should().Be(1);
        }
        finally
        {
            ReadBufferThreadProbe.ExchangeForTesting(previous);
        }
    }

    [Test]
    [Arguments("finish")]
    [Arguments("throw")]
    [Arguments("expand")]
    [Arguments("shutdown")]
    public async Task AFullObservationDuringReplayExpiresAtTheFirstChange(string action)
    {
        const int capacity = 32;
        using var buffer = new StripedReadBuffer<int>(action == "expand" ? 4 : 1, capacity);
        buffer.TryEnqueue(0).Should().BeTrue();
        buffer.SetCounterForTesting(long.MaxValue - 8);
        for (int i = 0; i < capacity; ++i)
            buffer.TryEnqueue(i).Should().BeTrue();

        await using var gate = new BlockingTestHook(TestTimeout);
        using var finished = new ManualResetEventSlim();
        var consumed = new List<int>();
        Task drain = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    buffer.DrainTo(
                        item =>
                        {
                            consumed.Add(item);
                            if (item == 5)
                            {
                                gate.Invoke();
                                if (action == "throw")
                                    throw new InvalidOperationException("interrupted batch");
                            }
                        },
                        capacity
                    );
                }
                finally
                {
                    finished.Set();
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

        Task? shutdown = null;
        try
        {
            await gate.Entered.WaitAsync(TestTimeout);
            // Keep all offers on this one producer thread across the handoff.
            buffer.TryOffer(-1).Should().Be(ReadBufferOfferResult.Full);
            buffer.TryOffer(-2).Should().Be(ReadBufferOfferResult.Full);
            buffer.TryResumeConsumer().Should().BeFalse();
            if (action == "expand")
            {
                buffer.TryChangeStripe();
                buffer.TryOffer(capacity).Should().Be(ReadBufferOfferResult.Success);
            }
            if (action == "shutdown")
            {
                shutdown = Task.Factory.StartNew(
                    buffer.Dispose,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                );
                SpinWait
                    .SpinUntil(() => buffer.StripeCountForTesting == 0, TestTimeout)
                    .Should()
                    .BeTrue();
                buffer.TryOffer(-3).Should().Be(ReadBufferOfferResult.Shutdown);
            }
            gate.Release();
            finished.Wait(TestTimeout).Should().BeTrue();
            if (action != "expand")
                buffer
                    .TryOffer(capacity)
                    .Should()
                    .Be(
                        action == "shutdown"
                            ? ReadBufferOfferResult.Shutdown
                            : ReadBufferOfferResult.Success
                    );
        }
        finally
        {
            gate.Release();
            if (shutdown is not null)
                await shutdown.WaitAsync(TestTimeout);
            if (action == "throw")
            {
                Func<Task> wait = () => drain.WaitAsync(TestTimeout);
                await wait.Should()
                    .ThrowExactlyAsync<InvalidOperationException>()
                    .WithMessage("interrupted batch");
            }
            else
                await drain.WaitAsync(TestTimeout);
        }
        gate.TimedOut.Should().BeFalse();
        int expected = action == "shutdown" ? capacity : capacity + 1;
        buffer.DrainTo(consumed.Add, 2 * capacity);
        consumed.Should().Equal(Enumerable.Range(0, expected));
        var stats = buffer.GetStatistics();
        stats.Enqueued.Should().Be(expected);
        stats.Dequeued.Should().Be(expected);
        stats.Queued.Should().Be(0);
        stats.DroppedFull.Should().Be(2);
        stats.DroppedShutdown.Should().Be(action == "shutdown" ? 2 : 0);
    }

    [Test]
    public void ExpansionChangesTheSelectedStripeDuringAConsumerPause()
    {
        using var buffer = new StripedReadBuffer<int>(8, 4);
        buffer.TryEnqueue(0).Should().BeTrue();
        Expand(buffer, 0, 2);
        OfferOnStripe(buffer, 1, 1).Should().Be(ReadBufferOfferResult.Success);
        Expand(buffer, 0, 4);
        OfferOnStripe(buffer, 2, 2).Should().Be(ReadBufferOfferResult.Success);
        OfferOnStripe(buffer, 3, 3).Should().Be(ReadBufferOfferResult.Success);
        ulong previous = ReadBufferThreadProbe.ExchangeForTesting((1UL << 32) | 4);
        try
        {
            for (int i = 0; i < 3; i++)
                buffer.TryOffer(i).Should().Be(ReadBufferOfferResult.Success);
            buffer.TryRememberFull();
            buffer.TryOffer(7).Should().Be(ReadBufferOfferResult.Full);
            buffer.TryOffer(8).Should().Be(ReadBufferOfferResult.Full);

            // A different producer expands from stripes 1, 2 and 3. The original
            // thread now selects the empty stripe 4 with its unchanged probe.
            buffer.SetForcedCasFailuresForTesting(3);
            var worker = new Thread(() => OfferOnStripe(buffer, -1, 1));
            worker.Start();
            worker.Join(TestTimeout).Should().BeTrue();
            buffer.SetForcedCasFailuresForTesting(0);
            buffer.StripeCountForTesting.Should().Be(8);
            buffer.TryOffer(9).Should().Be(ReadBufferOfferResult.Success);
            buffer.GetStatistics().DroppedFull.Should().Be(2);
        }
        finally
        {
            ReadBufferThreadProbe.ExchangeForTesting(previous);
        }
    }

    private static void Expand(StripedReadBuffer<int> buffer, uint stripe, int size)
    {
        buffer.SetForcedCasFailuresForTesting(3);
        OfferOnStripe(buffer, -1, stripe).Should().Be(ReadBufferOfferResult.Failed);
        buffer.StripeCountForTesting.Should().Be(size);
        buffer.SetForcedCasFailuresForTesting(0);
    }

    [Test]
    public async Task AnUnpublishedHeadDoesNotPreventAnotherInitializedStripeFromDraining()
    {
        using StripedReadBuffer<int> buffer = new(2, 4);
        await using BlockingTestHook publication = new(TestTimeout);
        Action pausePublication = publication.Invoke;
        buffer.TryOffer(0).Should().Be(ReadBufferOfferResult.Success);
        buffer.SetForcedCasFailuresForTesting(3);
        buffer.TryOffer(-1).Should().Be(ReadBufferOfferResult.Failed);
        buffer.StripeCountForTesting.Should().Be(2);
        buffer.SetForcedCasFailuresForTesting(0);
        OfferOnStripe(buffer, 10, 1).Should().Be(ReadBufferOfferResult.Success);
        buffer.DrainTo(static _ => { }, 4).Should().Be(2);
        int publications = 0;
        buffer.SetHooksForTesting(beforeReserve: null, beforePublish: () =>
        {
            if (Interlocked.Increment(ref publications) == 1)
            {
                pausePublication();
            }
        });
        Task<ReadBufferOfferResult> paused = Task.Factory.StartNew(
            static state => OfferOnStripe((StripedReadBuffer<int>)state!, 1, 0),
            buffer,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        try
        {
            await publication.Entered.WaitAsync(TestTimeout);
            OfferOnStripe(buffer, 11, 1).Should().Be(ReadBufferOfferResult.Success);
            buffer.HasPublished.Should().BeTrue();
            buffer.GetStatistics().Queued.Should().Be(1);
            List<int> observed = [];
            buffer.DrainTo(observed.Add, 4).Should().Be(1);
            observed.Should().Equal(11);
            buffer.HasPublished.Should().BeFalse();
            buffer.GetStatistics().Queued.Should().Be(0);
            publication.Release();
            (await paused.WaitAsync(TestTimeout)).Should().Be(ReadBufferOfferResult.Success);
            buffer.DrainTo(observed.Add, 4).Should().Be(1);
            observed.Should().Equal(11, 1);
            buffer.GetStatistics().Enqueued.Should().Be(4);
            buffer.GetStatistics().Dequeued.Should().Be(4);
            buffer.GetStatistics().Queued.Should().Be(0);
            publication.TimedOut.Should().BeFalse();
        }
        finally
        {
            publication.Release();
            await paused.WaitAsync(TestTimeout);
            buffer.SetHooksForTesting(null, null);
        }
    }

    private static ReadBufferOfferResult OfferOnStripe(
        StripedReadBuffer<int> buffer,
        int value,
        uint stripe
    )
    {
        ulong previous = ReadBufferThreadProbe.ExchangeForTesting((1UL << 32) | stripe);
        try
        {
            return buffer.TryOffer(value);
        }
        finally
        {
            ReadBufferThreadProbe.ExchangeForTesting(previous);
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    [Arguments(64)]
    public void BacklogRequiresAtLeastAQuarterOfAStripe(int capacity)
    {
        using StripedReadBuffer<int> buffer = new(1, capacity);
        int threshold = Math.Max(1, capacity / 4);
        buffer.HasBacklog.Should().BeFalse();
        for (int index = 0; index < threshold - 1; index++)
        {
            buffer.TryEnqueue(index).Should().BeTrue();
            buffer.HasBacklog.Should().BeFalse();
        }

        buffer.TryEnqueue(threshold).Should().BeTrue();
        buffer.HasBacklog.Should().BeTrue();
        buffer.DrainTo(_ => { }, 1).Should().Be(1);
        buffer.HasBacklog.Should().BeFalse();
        // Dispose here to assert shutdown clears backlog; retain the using guard for failure cleanup.
        // ReSharper disable once DisposeOnUsingVariable
        buffer.Dispose();
        buffer.HasBacklog.Should().BeFalse();
    }

    [Test]
    [Arguments(long.MaxValue - 2)]
    [Arguments(-2L)]
    public void BoundedBatchReleasesTheConsumedPrefixAcrossCounterWrap(long counter)
    {
        using StripedReadBuffer<int> buffer = new(1, 4);
        buffer.TryEnqueue(0).Should().BeTrue();
        buffer.SetCounterForTesting(counter);
        for (int value = 1; value <= 4; value++)
        {
            buffer.TryEnqueue(value).Should().BeTrue();
        }

        buffer.HasBacklog.Should().BeTrue();
        List<int> observed = [];
        buffer.DrainTo(observed.Add, 3).Should().Be(3);
        buffer.HasBacklog.Should().BeTrue();
        buffer.GetStatistics().Queued.Should().Be(1);
        buffer.GetStatistics().Dequeued.Should().Be(3);
        for (int value = 5; value <= 7; value++)
        {
            buffer.TryEnqueue(value).Should().BeTrue();
        }

        buffer.TryOffer(8).Should().Be(ReadBufferOfferResult.Full);
        buffer.DrainTo(observed.Add, 4).Should().Be(4);
        observed.Should().Equal(1, 2, 3, 4, 5, 6, 7);
        buffer.HasPublished.Should().BeFalse();
        buffer.HasBacklog.Should().BeFalse();
        ReadBufferStatistics statistics = buffer.GetStatistics();
        statistics.Queued.Should().Be(0);
        statistics.Enqueued.Should().Be(7);
        statistics.Dequeued.Should().Be(7);
        statistics.DroppedFull.Should().Be(1);
    }

    [Test]
    public void ThrowingBatchCommitsItsConsumedPrefixAndKeepsTheRemainingEvent()
    {
        using StripedReadBuffer<int> buffer = new(1, 4);
        for (int value = 1; value <= 4; value++)
        {
            buffer.TryEnqueue(value).Should().BeTrue();
        }

        List<int> observed = [];
        Action drain = buffer.Invoking(current =>
        {
            current.DrainTo(
                value =>
                {
                    observed.Add(value);
                    if (value == 3)
                    {
                        throw new InvalidOperationException("test callback failure");
                    }
                },
                4
            );
        });
        drain.Should().Throw<InvalidOperationException>();
        ReadBufferStatistics interrupted = buffer.GetStatistics();
        interrupted.Queued.Should().Be(1);
        interrupted.Dequeued.Should().Be(3);
        buffer.TryEnqueue(5).Should().BeTrue();
        buffer.TryEnqueue(6).Should().BeTrue();
        buffer.TryEnqueue(7).Should().BeTrue();
        buffer.DrainTo(observed.Add, 4).Should().Be(4);
        observed.Should().Equal(1, 2, 3, 4, 5, 6, 7);
        buffer.GetStatistics().Queued.Should().Be(0);
        buffer.GetStatistics().Dequeued.Should().Be(7);
    }

    [Test]
    public async Task PublishedCountIncludesEventsBeyondAPausedHeadWithoutMakingItReadable()
    {
        using StripedReadBuffer<int> buffer = new(1, 4);
        await using BlockingTestHook publication = new(TestTimeout);
        Action pausePublication = publication.Invoke;
        buffer.TryEnqueue(0).Should().BeTrue();
        int publishCalls = 0;
        buffer.SetHooksForTesting(null, () =>
        {
            if (Interlocked.Increment(ref publishCalls) == 1)
            {
                pausePublication();
            }
        });
        Task<bool> paused = Task.Factory.StartNew(
            static state => ((StripedReadBuffer<int>)state!).TryEnqueue(1),
            buffer,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        try
        {
            await publication.Entered.WaitAsync(TestTimeout);
            buffer.TryEnqueue(2).Should().BeTrue();
            buffer.GetStatistics().Queued.Should().Be(2);
            buffer.GetStatistics().Enqueued.Should().Be(2);
            buffer.HasBacklog.Should().BeTrue();
            List<int> observed = [];
            buffer.DrainTo(observed.Add, 4).Should().Be(1);
            observed.Should().Equal(0);
            buffer.GetStatistics().Queued.Should().Be(1);
            buffer.HasPublished.Should().BeFalse();
            buffer.HasBacklog.Should().BeFalse();
            publication.Release();
            (await paused.WaitAsync(TestTimeout)).Should().BeTrue();
            buffer.DrainTo(observed.Add, 4).Should().Be(2);
            observed.Should().Equal(0, 1, 2);
            buffer.GetStatistics().Queued.Should().Be(0);
            buffer.GetStatistics().Enqueued.Should().Be(3);
            buffer.GetStatistics().Dequeued.Should().Be(3);
            publication.TimedOut.Should().BeFalse();
        }
        finally
        {
            publication.Release();
            try
            {
                await paused.WaitAsync(TestTimeout);
            }
            finally
            {
                buffer.SetHooksForTesting(null, null);
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposeReleasesOtherQueuedValuesWhileAProducerStillHoldsTheSlotArray(
        bool recordStatistics
    )
    {
        StripedReadBuffer<object> buffer = new(1, 4, recordStatistics);
        try
        {
            await using BlockingTestHook publication = new(TestTimeout);
            WeakReference<object> queued = EnqueueCollectibleValue(buffer);
            buffer.SetHooksForTesting(null, publication.Invoke);
            Task<bool> paused = Task.Factory.StartNew(
                static state => ((StripedReadBuffer<object>)state!).TryEnqueue(new object()),
                buffer,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            try
            {
                await publication.Entered.WaitAsync(TestTimeout);
                buffer.Dispose();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                queued.TryGetTarget(out _).Should().BeFalse();
                paused.IsCompleted.Should().BeFalse();
                publication.Release();
                (await paused.WaitAsync(TestTimeout)).Should().BeFalse();
                buffer.GetStatistics().Queued.Should().Be(0);
                publication.TimedOut.Should().BeFalse();
                GC.KeepAlive(buffer);
            }
            finally
            {
                publication.Release();
                try
                {
                    await paused.WaitAsync(TestTimeout);
                }
                finally
                {
                    buffer.SetHooksForTesting(null, null);
                }
            }
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<object> EnqueueCollectibleValue(StripedReadBuffer<object> buffer)
    {
        object value = new();
        buffer.TryEnqueue(value).Should().BeTrue();
        return new WeakReference<object>(value);
    }
}
