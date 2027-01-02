using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class ConcurrentMutationTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    public async Task AFullJournalReleasesExactlyItsWrappedPrefix()
    {
        // A 512-slot budget over 16 stripes. One can borrow up to
        // another 32 slots while the other stripes are idle.
        var gates = new Gates();
        using var cache = Create(gates, maximum: 16_384);
        await using var held = new BlockingTestHook(Watchdog);
        gates.Maintenance = held.Invoke;
        Task maintenance = Start(cache.CleanUp);
        Task writer = Task.CompletedTask;
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            var filled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            writer = Start(() =>
            {
                for (int i = 0; i < 32; i++)
                {
                    cache.Put(2, i);
                    cache.Invalidate(2).Should().BeTrue();
                }
                filled.SetResult();
                cache.Put(2, 42);
            });
            await gates.Full.Task.WaitAsync(Watchdog);
            filled.Task.IsCompletedSuccessfully.Should().BeTrue();
            writer.IsCompleted.Should().BeFalse();
        }
        finally
        {
            held.Release();
            await Task.WhenAll(maintenance, writer).WaitAsync(Watchdog);
        }

        held.TimedOut.Should().BeFalse();
        cache.CleanUp();
        var stats = cache.GetPolicyWriteBufferStatistics();
        stats.Enqueued.Should().Be(65);
        stats.Dequeued.Should().Be(stats.Enqueued);
        cache.TryGet(2, out int value).Should().BeTrue();
        value.Should().Be(42);
        Check(cache);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StripesShareExactlyOneJournalBudgetAcrossBursts(bool clear)
    {
        var gates = new Gates();
        using var cache = Create(gates, maximum: 16_384);
        void AppendPairs(int key, int count)
        {
            for (int i = 0; i < count; i++)
            {
                cache.Put(key, i);
                cache.Invalidate(key).Should().BeTrue();
            }
        }

        // 16 stripes retain 24 slots each. The first four claim all
        // 128 shared slots. Each remaining owner can still publish.
        await WhilePolicyBusy(cache, gates, () =>
        {
            for (int i = 0; i < 3; i++)
                AppendPairs(i, 32);
            AppendPairs(3, 16);
            for (int i = 4; i < 16; i++)
                AppendPairs(i, 12);
        });

        var full = cache.GetPolicyWriteBufferStatistics();
        full.Capacity.Should().Be(512);
        full.Queued.Should().Be(full.Capacity);
        cache.AssertInvariants();
        if (clear)
            cache.Clear();
        else
            cache.CleanUp();
        cache.AssertInvariants();

        await WhilePolicyBusy(cache, gates, () =>
        {
            // Revisit the old borrowers after the grant. Now four
            // different keys can borrow, even after the cursor wrap.
            for (int i = 0; i < 4; i++)
                AppendPairs(i, 1);
            for (int i = 4; i < 7; i++)
                AppendPairs(i, 32);
            AppendPairs(7, 16);
        });
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(232);
        gates.Full.Task.IsCompleted.Should().BeFalse();
        Check(cache);
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    public async Task AStripeReturningToInlineWritesReleasesItsLoanWithoutAnotherVisit()
    {
        const int capacity = 16_384;
        var gates = new Gates();
        using var cache = Create(gates, maximum: capacity);
        for (int key = 0; key < 3 * capacity; key++)
            cache.Put(key, key);

        await WhilePolicyBusy(cache, gates, () =>
        {
            // The 25th change requires a loan from the other stripes.
            for (int i = 0; i < 25; i++)
                cache.Put(3 * capacity + i * 16, i);
        });
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(25);
        cache.CleanUp();

        // Quiet batches on another stripe can restore inline publication
        // on the original one. It may never request journal space again.
        for (int i = 0; i < 4; i++)
        {
            int key = 3 * capacity + 1 + i * 16;
            await WhilePolicyBusy(cache, gates, () => cache.Put(key, key));
            cache.CleanUp();
        }
        cache.AssertInvariants();
    }

    [Test]
    public async Task InterruptedReplayReturnsOnlyTheAppliedSlots()
    {
        var gates = new Gates();
        int reads = 0;
        using var cache = Create(gates, maximum: 16_384, onReplay: () =>
        {
            if (++reads == 3)
                throw new InvalidOperationException("interrupted replay");
        });
        await WhilePolicyBusy(cache, gates, () =>
        {
            for (int i = 0; i < 32; i++)
            {
                cache.Put(2, i);
                cache.Invalidate(2).Should().BeTrue();
            }
        });

        Action clean = cache.CleanUp;
        clean.Should().ThrowExactly<InvalidOperationException>().WithMessage("interrupted replay");
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(62);

        // The next publisher needs both released slots for commit and rollback.
        cache.Put(2, 42);
        gates.Full.Task.IsCompleted.Should().BeFalse();
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(63);
        Check(cache);
        cache.GetPolicyWriteBufferStatistics().Dequeued.Should().Be(65);
        cache.TryGet(2, out int value).Should().BeTrue();
        value.Should().Be(42);
    }

    [Test]
    public async Task AWriterCanReplayARefillWithoutAnotherHandoff()
    {
        var gates = new Gates();
        await using var replay = new BlockingTestHook(Watchdog);
        Action? pause = null;
        using var cache = Create(gates, maximum: 65_536, onReplay: () =>
            Interlocked.Exchange(ref pause, null)?.Invoke()
        );

        // Start a journal for this key and drain the setup records.
        await WhilePolicyBusy(cache, gates, () =>
        {
            cache.Put(2, 0);
            cache.Invalidate(2);
        });
        cache.CleanUp();
        pause = replay.Invoke;
        var writer = Start(() =>
        {
            for (int i = 0; i < 64 && !replay.Entered.IsCompleted; i++)
            {
                cache.Put(2, i);
                cache.Invalidate(2).Should().BeTrue();
            }
        });
        try
        {
            await replay.Entered.WaitAsync(Watchdog);
            // The policy owner has captured the old identities. An independent
            // caller can already publish the next one into the same stripe.
            await Start(() => cache.GetOrAdd(2, static _ => 99).Should().Be(99))
                .WaitAsync(Watchdog);
        }
        finally
        {
            replay.Release();
            await writer.WaitAsync(Watchdog);
        }

        replay.TimedOut.Should().BeFalse();
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.TryGet(2, out int result).Should().BeTrue();
        result.Should().Be(99);
        Check(cache);
    }

    [Test]
    public async Task AWaitingWriterCanUseAReleasedPrefixDuringTheNextBatch()
    {
        var gates = new Gates();
        await using var first = new BlockingTestHook(Watchdog);
        await using var second = new BlockingTestHook(Watchdog);
        await using var recheck = new BlockingTestHook(Watchdog);
        int replayed = -1;
        using var cache = Create(gates, maximum: 16_384, onReplay: () =>
        {
            if (replayed < 0)
                return;
            int index = replayed++;
            if (index == 0)
                first.Invoke();
            else if (index == 8)
                second.Invoke();
        });
        void AppendPairs(int pairs)
        {
            for (int i = 0; i < pairs; i++)
            {
                cache.Put(2, i);
                cache.Invalidate(2).Should().BeTrue();
            }
        }

        await WhilePolicyBusy(cache, gates, () => AppendPairs(1));
        cache.CleanUp();
        // A helper captures eight slots. Fill the other 56, then park
        // two publishers on this stripe while those slots remain charged.
        gates.Recheck = recheck.Invoke;
        replayed = 0;
        Task owner = Start(() => AppendPairs(4));
        Task[] blocked = [];
        try
        {
            await first.Entered.WaitAsync(Watchdog);
            await Start(() => AppendPairs(28)).WaitAsync(Watchdog);
            blocked = [Start(() => cache.Put(18, 1)), Start(() => cache.Put(34, 2))];
            await recheck.Entered.WaitAsync(Watchdog);
            first.Release();
            await second.Entered.WaitAsync(Watchdog);
            recheck.Release();
            Task writer = await Task.WhenAny(blocked).WaitAsync(Watchdog);
            await writer;
            owner.IsCompleted.Should().BeFalse();
        }
        finally
        {
            first.Release();
            second.Release();
            recheck.Release();
            await Task.WhenAll(blocked.Append(owner)).WaitAsync(Watchdog);
        }
        first.TimedOut.Should().BeFalse();
        second.TimedOut.Should().BeFalse();
        recheck.TimedOut.Should().BeFalse();
        Check(cache);
        cache.EstimatedCount.Should().Be(2);
    }

    [Test]
    public async Task ALongRefillLeavesTheNextPublicationForMaintenance()
    {
        var gates = new Gates();
        await using var first = new BlockingTestHook(Watchdog);
        await using var second = new BlockingTestHook(Watchdog);
        const int batch = 8;
        int replayed = -1;
        using var cache = Create(gates, maximum: 16_384, onReplay: () =>
        {
            if (replayed < 0)
                return;
            int index = replayed++;
            if (index == 0)
                first.Invoke();
            else if (index == batch)
                second.Invoke();
        });

        // Reuse one key to avoid growing the directory. The eighth
        // change reaches a quarter of this stripe's original share.
        await WhilePolicyBusy(cache, gates, () => cache.Put(2, 0));
        cache.CleanUp();
        replayed = 0;
        var writer = Start(() =>
        {
            for (int i = 0; i < batch / 2; i++)
            {
                cache.Invalidate(2).Should().BeTrue();
                cache.Put(2, i);
            }
        });
        try
        {
            await first.Entered.WaitAsync(Watchdog);
            await Start(() => cache.Invalidate(2).Should().BeTrue()).WaitAsync(Watchdog);
            first.Release();
            await second.Entered.WaitAsync(Watchdog);
            await Start(() => cache.Put(2, 2)).WaitAsync(Watchdog);
            // Only the maintenance clock advances. Stay inside the
            // backstop interval so it cannot consume the next batch.
            gates.Clock.Advance(TimeSpan.FromMicroseconds(250));
        }
        finally
        {
            first.Release();
            second.Release();
            await writer.WaitAsync(Watchdog);
        }

        first.TimedOut.Should().BeFalse();
        second.TimedOut.Should().BeFalse();
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(1);
        cache.TryGet(2, out int value).Should().BeTrue();
        value.Should().Be(2);
        gates.Clock.Advance(TimeSpan.FromMilliseconds(1));
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        Check(cache);
    }

    [Test]
    public async Task ListenerDeliveryBoundsVoluntaryReplayEvenIfEveryBatchRefills()
    {
        const int capacity = 16_384;
        const int stripes = 16;
        const int batch = 8 * stripes;
        // The eighth change on the first stripe starts the helper.
        const int first = batch - stripes + 1;
        var gates = new Gates();
        var stops = Enumerable.Range(0, 10).Select(_ => new BlockingTestHook(Watchdog)).ToArray();
        int delivered = 0;
        int replayed = -1;
        using var cache = Create(
            gates,
            maximum: capacity,
            onReplay: () =>
            {
                if (replayed < 0)
                    return;
                int offset = replayed++;
                if (offset % batch == 0 && offset / batch < stops.Length)
                    stops[offset / batch].Invoke();
            },
            listener: _ => Interlocked.Increment(ref delivered)
        );

        void Insert(int start, int count)
        {
            for (int i = start; i < start + count; i++)
                cache.Put(i, i);
        }

        // Start a journal on each stripe, then reach capacity without eviction.
        await WhilePolicyBusy(cache, gates, () => Insert(0, stripes));
        Insert(stripes, capacity - stripes);
        cache.CleanUp();
        replayed = 0;
        int inserted = first;
        Task writer = Start(() => Insert(capacity, first));
        try
        {
            foreach (var stop in stops)
            {
                await Task.WhenAny(writer, stop.Entered).WaitAsync(Watchdog);
                if (writer.IsCompleted)
                    break;
                await Start(() => Insert(capacity + inserted, batch)).WaitAsync(Watchdog);
                inserted += batch;
                stop.Release();
            }
            await writer.WaitAsync(Watchdog);
        }
        finally
        {
            foreach (var stop in stops)
                await stop.DisposeAsync();
            await writer.WaitAsync(Watchdog);
        }

        // Delivery must interrupt the refills, leaving one batch for cleanup.
        stops.Should().OnlyContain(stop => !stop.TimedOut);
        delivered.Should().BeInRange(1024, 1024 + batch - 1);
        delivered.Should().Be(inserted - batch);
        replayed = -1;
        cache.CleanUp();
        delivered.Should().Be(inserted);
        Check(cache);
    }

    [Test]
    public async Task BufferedVictimsKeepTheirOwnValuesThroughListenerReentryAndFailure()
    {
        const int capacity = 16_384;
        const int stripes = 16;
        const int extra = 7 * stripes;
        var gates = new Gates();
        var delivered = new List<RemovalNotification<int, int>>();
        CacheEngine<int, int>? owner = null;
        using var cache = Create(gates, maximum: capacity, listener: notice =>
        {
            delivered.Add(notice);
            if (delivered.Count == 1)
            {
                owner!.Clear();
                owner.Put(notice.Key, -1);
                throw new InvalidOperationException();
            }
        });
        owner = cache;

        await WhilePolicyBusy(cache, gates, () =>
        {
            for (int key = 0; key < stripes; key++)
                cache.Put(key, key);
        });
        for (int key = stripes; key < capacity; key++)
            cache.Put(key, key);
        cache.CleanUp();

        for (int key = capacity; key < capacity + extra; key++)
            cache.Put(key, key);
        delivered.Should().BeEmpty();
        cache.CleanUp();

        delivered.Should().HaveCount(extra).And.OnlyHaveUniqueItems(n => n.Key);
        delivered
            .Should()
            .OnlyContain(n => n.Cause == RemovalCause.Size && n.Weight == 1 && n.Value == n.Key);
        cache.GetStatistics().ListenerFailures.Should().Be(1);
        cache.EstimatedCount.Should().Be(1);
        cache.TryGet(delivered[0].Key, out int value).Should().BeTrue();
        value.Should().Be(-1);
        Check(cache);
    }

    [Test]
    public async Task AStripeCanResumeReuseWhileEarlierVictimsAwaitNotification()
    {
        const int capacity = 4096;
        const int first = 5 * capacity;
        const int burst = 32;
        var gates = new Gates();
        var delivered = new List<RemovalNotification<int, int>>();
        CacheEngine<int, int>? owner = null;
        int generation = -1;
        int journalled = 0;
        bool armed = false;
        using var cache = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = capacity,
                RecordStatistics = true,
                EvictionListener = notice =>
                {
                    if (!armed)
                        return;
                    delivered.Add(notice);
                    if (delivered.Count != 1)
                        return;

                    // The outer notification list still owns the other victims.
                    // Drive one buffered stripe back to inline publication.
                    for (int i = 0; i < burst; i++)
                    {
                        int key = first + burst + 16 * i;
                        owner!.Put(key, ~key);
                    }
                },
                TestHooks = new()
                {
                    WritePacingClock = gates.Clock,
                    BeforePolicyMaintenance = () =>
                        Interlocked.Exchange(ref gates.Maintenance, null)?.Invoke(),
                    BeforeEntryPublicationCommit = item =>
                        generation = ((PolicyEntry)item).Generation,
                    AfterPolicyChangeRecorded = () => journalled++,
                },
            }
        );
        owner = cache;
        for (int i = 0; i < first; i++)
            cache.Put(i, ~i);
        armed = true;
        await WhilePolicyBusy(cache, gates, () =>
        {
            for (int i = first; i < first + burst; i++)
                cache.Put(i, ~i);
        });
        cache.CleanUp();

        generation.Should().BePositive();
        if (System.Runtime.GCSettings.IsServerGC)
            journalled.Should().BeInRange(burst + 1, 2 * burst - 1);
        delivered.Should().HaveCount(2 * burst).And.OnlyHaveUniqueItems(n => n.Key);
        delivered.Should().OnlyContain(n => n.Cause == RemovalCause.Size && n.Value == ~n.Key);
        cache.GetStatistics().ListenerFailures.Should().Be(0);
        cache.AssertInvariants();
    }

    [Test]
    public async Task AColdStripeResumesReuseAfterOverlappingWritesSettle()
    {
        const int capacity = 4096;
        int generation = -1;
        int journalled = 0;
        var gates = new Gates();
        using var cache = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = capacity,
                TestHooks = new()
                {
                    WritePacingClock = gates.Clock,
                    BeforePolicyMaintenance = () =>
                        Interlocked.Exchange(ref gates.Maintenance, null)?.Invoke(),
                    BeforeEntryPublicationCommit = item =>
                        generation = ((PolicyEntry)item).Generation,
                    AfterPolicyChangeRecorded = () => journalled++,
                },
            }
        );
        for (int i = 0; i < capacity * 5; i++)
            cache.Put(i, i);
        generation.Should().BePositive();
        journalled.Should().Be(0);

        await WhilePolicyBusy(cache, gates, () =>
        {
            // Same stripe. The first write switches it to the journal.
            cache.Put(capacity * 5, 1);
            cache.Put(capacity * 6, 2);
        });
        journalled.Should().Be(2);
        if (System.Runtime.GCSettings.IsServerGC)
            generation.Should().Be(0);
        else
            generation.Should().BePositive();

        // A single gap within a burst must not reactivate the pool.
        cache.Put(capacity * 7, 0);
        if (System.Runtime.GCSettings.IsServerGC)
            generation.Should().Be(0);

        // A lone writer must be able to recover without explicit cleanup.
        // These distinct keys stay on the stripe that saw the contention.
        for (int i = 1; i < 32; i++)
            cache.Put(capacity * 7 + i * 16, i);
        generation.Should().BePositive();
        if (System.Runtime.GCSettings.IsServerGC)
            journalled.Should().BeLessThan(34);

        // Leave one slot on this stripe. Rebalancing a full directory
        // budget would legitimately wait for the policy gate we hold below.
        cache.Invalidate(capacity * 7 + 31 * 16).Should().BeTrue();

        // Reuse the journal for a second burst. Drain it before any later
        // inline publication can overtake the second removal.
        int before = journalled;
        await WhilePolicyBusy(cache, gates, () =>
        {
            cache.Put(capacity * 8, 3);
            cache.Invalidate(capacity * 8).Should().BeTrue();
        });
        journalled.Should().Be(before + 2);
        cache.Put(capacity * 8, 4);
        cache.CleanUp();
        var writes = cache.GetPolicyWriteBufferStatistics();
        writes.Dequeued.Should().Be(writes.Enqueued);
        cache.TryGet(capacity * 8, out int value).Should().BeTrue();
        value.Should().Be(4);

        // The hit belongs to this admission sample. A quiet journal no
        // longer implies a stream of fresh keys, even on the same stripe.
        cache.CleanUp();
        before = journalled;
        for (int i = 1; i <= 32; i++)
            cache.Put(capacity * 8 + i * 16, i);
        cache.CleanUp();
        journalled.Should().Be(before + 32);
        cache.AssertInvariants();
    }

    [Test]
    [Arguments(64)]
    [Arguments(65_536)]
    public async Task ConcurrentFirstUsePreservesCountsAndJournalCapacity(int maximum)
    {
        using var cache = Create(new Gates(), maximum: maximum);
        int capacity = cache.GetPolicyWriteBufferStatistics().Capacity;
        capacity.Should().BePositive();
        cache.GetStatistics().Hits.Should().Be(0);
        cache.Clear();
        Check(cache);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] writes = Enumerable
            .Range(1, 32)
            .Select(async key =>
            {
                await start.Task;
                cache.TryGet(key, out _).Should().BeFalse();
                cache.Put(key, key);
                cache.TryGet(key, out int value).Should().BeTrue();
                value.Should().Be(key);
            })
            .ToArray();
        start.SetResult();
        await Task.WhenAll(writes).WaitAsync(Watchdog);

        Check(cache);
        cache.EstimatedCount.Should().Be(writes.Length);
        cache.GetPolicyWriteBufferStatistics().Capacity.Should().Be(capacity);
        var stats = cache.GetStatistics();
        stats.Hits.Should().Be(writes.Length);
        stats.Misses.Should().Be(writes.Length);
    }

    [Test]
    [Arguments(null)]
    [Arguments(2)]
    public async Task AStoppedMutationAllowsOtherKeysToCommit(int? limit)
    {
        var gates = new Gates();
        using var cache = Create(gates, limit);
        cache.Put(2, 2);
        cache.CleanUp();
        await using var held = new BlockingTestHook(Watchdog);
        gates.Retiring = held.Invoke;
        Task writer = Start(() => cache.Invalidate(2).Should().BeTrue());
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            await Start(() =>
                {
                    cache.Put(3, 3);
                    cache
                        .GetOrAdd(4, key =>
                        {
                            cache.IsCoordinationLockHeldForTesting.Should().BeFalse();
                            return key;
                        })
                        .Should()
                        .Be(4);
                    cache.DictionaryTryAdd(5, 5).Should().BeTrue();
                    cache.DictionaryTryUpdate(5, 6, 5).Should().BeTrue();
                    cache.DictionaryCompute(5, static (_, old) => CacheMutation.Set(old.Value + 1));
                    cache.DictionaryTryRemove(5, 7).Should().BeTrue();
                    cache.PutTask(6, Task.FromResult(6));
                })
                .WaitAsync(Watchdog);
            int value = await cache
                .GetAsync(6, static (_, _) => throw new InvalidOperationException())
                .AsTask()
                .WaitAsync(Watchdog);
            value.Should().Be(6);
            (
                await cache
                    .RefreshAsync(
                        6,
                        static (_, _) => throw new InvalidOperationException(),
                        static (_, v, _) => Task.FromResult(v + 1)
                    )
                    .AsTask()
                    .WaitAsync(Watchdog)
            )
                .Should()
                .Be(7);
        }
        finally
        {
            held.Release();
            await writer.WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        cache.TryGet(2, out _).Should().BeFalse();
        cache.TryGet(6, out int refreshed).Should().BeTrue();
        refreshed.Should().Be(7);
        Check(cache);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AFullStripeAppliesBackpressureBeforePublishingWithoutBlockingOtherKeys(
        bool replace
    )
    {
        var gates = new Gates();
        using var cache = Create(gates);
        await using var held = new BlockingTestHook(Watchdog);
        gates.Maintenance = held.Invoke;
        Task cleanup = Start(cache.CleanUp);
        Task? full = null;
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            // Alternate the same key across a cursor wrap. Each retired
            // identity must cancel without affecting a later installation.
            full = Start(() =>
            {
                for (int i = 0; i < 3; i++)
                {
                    cache.Put(2, i);
                    cache.Invalidate(2).Should().BeTrue();
                }
                cache.Put(2, 42);
                if (replace)
                {
                    // Only one slot remains. A dictionary replacement
                    // needs both the old retirement and the new admission.
                    cache.DictionaryTryUpdate(2, 99, 42).Should().BeTrue();
                }
                else
                {
                    cache.Invalidate(2).Should().BeTrue();
                    cache.Put(2, 99);
                }
            });
            await gates.Full.Task.WaitAsync(Watchdog);
            cache.TryGet(2, out int previous).Should().Be(replace);
            if (replace)
                previous.Should().Be(42);
            await Start(() =>
                {
                    cache.Put(3, 3);
                    cache.GetOrAdd(4, static x => x).Should().Be(4);
                })
                .WaitAsync(Watchdog);
            cache.TryGet(3, out int value).Should().BeTrue();
            value.Should().Be(3);
        }
        finally
        {
            held.Release();
            await Task.WhenAll(cleanup, full ?? Task.CompletedTask).WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        cache.TryGet(2, out int last).Should().BeTrue();
        last.Should().Be(99);
        Check(cache);
        cache.GetPolicyWriteBufferStatistics().Full.Should().BePositive();
        cache.GetStatistics().Evictions.Should().Be(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AWriterCanUseSpaceReleasedWhileItWasWaitingForThePolicy(bool sharedLoad)
    {
        var gates = new Gates();
        await using var full = new BlockingTestHook(Watchdog);
        await using var replay = new BlockingTestHook(Watchdog);
        using var cache = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 256,
                SupportsBulkLoading = false,
                TestHooks = new()
                {
                    WritePacingClock = gates.Clock,
                    InitialWriteCursor = int.MaxValue - 3,
                    BeforePolicyMaintenance = () =>
                        Interlocked.Exchange(ref gates.Maintenance, null)?.Invoke(),
                    OnWriteStripeFull = full.Invoke,
                    BetweenPolicyStateReads = replay.Invoke,
                },
            }
        );
        await WhilePolicyBusy(cache, gates, () =>
        {
            for (int i = 0; i < 4; i++)
            {
                cache.Put(2, i);
                cache.Invalidate(2).Should().BeTrue();
            }
        });

        async Task CompleteLoad()
        {
            var backend = new TaskCompletionSource<int>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var first = cache.GetAsync(2, (_, _) => backend.Task).AsTask();
            var second = cache
                .GetAsync(2, static (_, _) => throw new InvalidOperationException())
                .AsTask();
            backend.SetResult(42);
            (await first.WaitAsync(Watchdog)).Should().Be(42);
            (await second.WaitAsync(Watchdog)).Should().Be(42);
        }

        Task writer = sharedLoad ? CompleteLoad() : Start(() => cache.Put(2, 42));
        Task cleanup = Task.CompletedTask;
        try
        {
            await full.Entered.WaitAsync(Watchdog);
            cleanup = Start(cache.CleanUp);
            // The consumer has granted the next half, but still owns
            // the policy lock and is reading the retired identities.
            await replay.Entered.WaitAsync(Watchdog);
            full.Release();
            await writer.WaitAsync(Watchdog);
        }
        finally
        {
            full.Release();
            replay.Release();
            await Task.WhenAll(cleanup, writer).WaitAsync(Watchdog);
        }
        full.TimedOut.Should().BeFalse();
        replay.TimedOut.Should().BeFalse();
        Check(cache);
        cache.TryGet(2, out int value).Should().BeTrue();
        value.Should().Be(42);
    }

    [Test]
    public async Task OnlyAFreshPutCanTakeTheLastSlotAheadOfAReplacement()
    {
        var gates = new Gates();
        using var cache = CreateWeightedTtl(gates);
        await using var held = new BlockingTestHook(Watchdog);
        gates.Maintenance = held.Invoke;
        Task cleanup = Start(cache.CleanUp);
        Task writer = Task.CompletedTask;
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            writer = Start(() =>
            {
                // Eight producer slots wrap the initial cursor. Both
                // hashes use the same stripe, but the keys are distinct.
                for (int i = 0; i < 3; i++)
                {
                    cache.Put(2, i);
                    cache.Invalidate(2).Should().BeTrue();
                }
                cache.Put(2, 42);
                cache.Put(18, 43);
                cache.DictionaryTryUpdate(2, 99, 42).Should().BeTrue();
            });
            await gates.Full.Task.WaitAsync(Watchdog);
            cache.TryGet(18, out int fresh).Should().BeTrue();
            fresh.Should().Be(43);
            cache.TryGet(2, out int prior).Should().BeTrue();
            prior.Should().Be(42);
        }
        finally
        {
            held.Release();
            await Task.WhenAll(cleanup, writer).WaitAsync(Watchdog);
        }

        held.TimedOut.Should().BeFalse();
        cache.CleanUp();
        cache.TryGet(2, out int current).Should().BeTrue();
        current.Should().Be(99);
        cache.TryGet(18, out int other).Should().BeTrue();
        other.Should().Be(43);
        cache.Policy.Eviction!.WeightedSize.Should().Be(4);
        cache.AssertInvariants();
    }

    private static CacheEngine<int, int> CreateWeightedTtl(Gates gates) =>
        new(
            new CacheEngineOptions<int, int>
            {
                MaximumWeight = 512,
                MaximumResidentCount = 256,
                Weigher = static (_, _) => 2,
                ExpireAfterWrite = TimeSpan.FromMinutes(1),
                RecordStatistics = true,
                TestHooks = new()
                {
                    InitialWriteCursor = int.MaxValue - 3,
                    WritePacingClock = gates.Clock,
                    BeforePolicyMaintenance = () =>
                        Interlocked.Exchange(ref gates.Maintenance, null)?.Invoke(),
                    OnWriteStripeFull = () => gates.Full.TrySetResult(),
                },
            }
        );

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AFullStripeDelaysPublicationButCanStartAFreshLoad(bool weightedTtl)
    {
        var gates = new Gates();
        using var cache = weightedTtl ? CreateWeightedTtl(gates) : Create(gates);
        await using var held = new BlockingTestHook(Watchdog);
        gates.Maintenance = held.Invoke;
        Task cleanup = Start(cache.CleanUp);
        Task? load = null;
        int calls = 0;
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            load = Start(() =>
            {
                for (int i = 0; i < 4; i++)
                {
                    cache.Put(2, i);
                    cache.Invalidate(2).Should().BeTrue();
                }
                cache
                    .GetOrAdd(2, _ =>
                    {
                        Interlocked.Increment(ref calls);
                        return 42;
                    })
                    .Should()
                    .Be(42);
            });
            await gates.Full.Task.WaitAsync(Watchdog);
            Volatile.Read(ref calls).Should().Be(1);
            cache.TryGet(2, out _).Should().BeFalse();
        }
        finally
        {
            held.Release();
            await Task.WhenAll(cleanup, load ?? Task.CompletedTask).WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        cache.TryGet(2, out int value).Should().BeTrue();
        value.Should().Be(42);
        Check(cache, unitWeight: weightedTtl ? 2 : 1);
    }

    [Test]
    public async Task AnInlineAdmissionCannotBlockTheWriterOfItsVictim()
    {
        var gates = new Gates();
        using var cache = Create(gates, maximum: 1);
        cache.Put(2, 2);
        await using var retiring = new BlockingTestHook(Watchdog);
        await using var selected = new BlockingTestHook(Watchdog);
        gates.Retiring = retiring.Invoke;
        int victim = 0;
        gates.Selected = key =>
        {
            victim = key;
            selected.Invoke();
        };
        // Own the future victim's stripe. The next writer owns its own
        // key and wins the policy gate while this removal is paused.
        Task remove = Start(() => cache.Invalidate(2).Should().BeTrue());
        Task? insert = null;
        try
        {
            await retiring.Entered.WaitAsync(Watchdog);
            insert = Start(() => cache.Put(3, 3));
            await selected.Entered.WaitAsync(Watchdog);
            victim.Should().Be(2);
            retiring.Release();
            // The removal must enqueue without waiting for policy.
            await remove.WaitAsync(Watchdog);
        }
        finally
        {
            retiring.Release();
            selected.Release();
            await Task.WhenAll(remove, insert ?? Task.CompletedTask).WaitAsync(Watchdog);
        }
        retiring.TimedOut.Should().BeFalse();
        selected.TimedOut.Should().BeFalse();
        Check(cache);
        cache.GetStatistics().Evictions.Should().Be(0);
        cache.GetStatistics().ExplicitRemovals.Should().Be(1);
        cache.TryGet(3, out int value).Should().BeTrue();
        value.Should().Be(3);
    }

    [Test]
    public async Task ASelectedVictimCannotRetireAReplacementWithTheSameKey()
    {
        var gates = new Gates();
        using var cache = Create(gates);
        cache.Put(1, 1);
        cache.Put(2, 2);
        cache.CleanUp();
        await using var held = new BlockingTestHook(Watchdog);
        int key = 0;
        gates.Selected = selected =>
        {
            key = selected;
            held.Invoke();
        };
        Task trim = Start(() => cache.Policy.Eviction!.SetMaximum(1));
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            await Start(() =>
                {
                    cache.Invalidate(key).Should().BeTrue();
                    cache.Put(key, 99);
                    cache.Invalidate(key == 1 ? 2 : 1).Should().BeTrue();
                })
                .WaitAsync(Watchdog);
        }
        finally
        {
            held.Release();
            await trim.WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        Check(cache);
        cache.TryGet(key, out int current).Should().BeTrue();
        current.Should().Be(99);
        cache.GetStatistics().Evictions.Should().Be(0);
    }

    [Test]
    public async Task ABatchRetiresItsOtherVictimsWhenOneWasReplacedAfterSelection()
    {
        var gates = new Gates();
        using var cache = Create(gates, maximum: 1);
        await BufferWrites(cache, gates);
        // One owner gets several victims in one batch.
        cache.Put(2, 2);
        cache.CleanUp();
        cache.Put(18, 18);
        cache.Put(34, 34);
        cache.Put(50, 50);
        await using var held = new BlockingTestHook(Watchdog);
        int key = 0;
        gates.Selected = selected =>
        {
            key = selected;
            held.Invoke();
        };
        Task draining = Start(cache.CleanUp);
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            // Victims stay readable until their key owner retires them.
            cache.EstimatedCount.Should().Be(4);
            await Start(() =>
                {
                    cache.Invalidate(key).Should().BeTrue();
                    cache.Put(key, 99);
                })
                .WaitAsync(Watchdog);
        }
        finally
        {
            held.Release();
            await draining.WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        // The replaced victim was removed by its caller. The other two were
        // evicted. The replacement then competes in a batch of its own.
        cache.GetStatistics().ExplicitRemovals.Should().Be(17);
        Check(cache);
        cache.EstimatedCount.Should().Be(1);
        cache.GetStatistics().Evictions.Should().Be(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnInlineLoadCanFinishBehindABufferedCollision(bool joined)
    {
        var gates = new Gates();
        int queued = 0;
        using var cache = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumWeight = 512,
                MaximumResidentCount = 256,
                Weigher = static (_, value) => value,
                ExpireAfterWrite = TimeSpan.FromMinutes(1),
                Comparer = new Collisions(),
                RecordStatistics = true,
                MaxConcurrentLoads = 1,
                TestHooks = new()
                {
                    BeforePolicyMaintenance = () =>
                        Interlocked.Exchange(ref gates.Maintenance, null)?.Invoke(),
                    AfterPolicyChangeRecorded = () => Interlocked.Increment(ref queued),
                    WritePacingClock = gates.Clock,
                },
            }
        );
        cache.Put(0, 1);
        await using var loading = new BlockingTestHook(Watchdog);
        await using var policy = new BlockingTestHook(Watchdog);
        Task owner = Start(() =>
            cache
                .GetOrAdd(1, _ =>
                {
                    cache.IsCoordinationLockHeldForTesting.Should().BeFalse();
                    loading.Invoke();
                    return 7;
                })
                .Should()
                .Be(7)
        );
        Task waiter = Task.CompletedTask;
        Task maintenance = Task.CompletedTask;
        try
        {
            await loading.Entered.WaitAsync(Watchdog);
            if (joined)
            {
                waiter = Start(() => cache.GetOrAdd(1, static _ => -1).Should().Be(7));
                SpinWait
                    .SpinUntil(() => cache.GetStatistics().CoalescedWaiters == 1, Watchdog)
                    .Should()
                    .BeTrue();
            }
            gates.Maintenance = policy.Invoke;
            maintenance = Start(cache.CleanUp);
            await policy.Entered.WaitAsync(Watchdog);
            // A different key shares both the hash and the stripe. The
            // returning loader must follow this write into the journal.
            await Start(() => cache.Put(129, 3)).WaitAsync(Watchdog);
            loading.Release();
            await Task.WhenAll(owner, waiter).WaitAsync(Watchdog);
            queued.Should().Be(2);
        }
        finally
        {
            loading.Release();
            policy.Release();
            await Task.WhenAll(owner, waiter, maintenance).WaitAsync(Watchdog);
        }
        loading.TimedOut.Should().BeFalse();
        policy.TimedOut.Should().BeFalse();
        cache.CleanUp();
        cache.ReservedLoadCount.Should().Be(0);
        cache.GetStatistics().LoadsStarted.Should().Be(1);
        cache.GetStatistics().LoadSuccesses.Should().Be(1);
        cache.GetOrAdd(1, static _ => -1).Should().Be(7);
        cache.GetOrAdd(129, static _ => -1).Should().Be(3);
        cache.Policy.Eviction!.WeightedSize.Should().Be(11);
        cache.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void RevocationInsideTheWeigherFencesTheReturningLoad(bool clear)
    {
        CacheEngine<int, int> current = null!;
        using var cache = current = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumWeight = 512,
                MaximumResidentCount = 256,
                ExpireAfterWrite = TimeSpan.FromMinutes(1),
                MaxConcurrentLoads = 1,
                Weigher = (key, value) =>
                {
                    if (value == 7)
                    {
                        current.IsCoordinationLockHeldForTesting.Should().BeFalse();
                        if (clear)
                            current.Clear();
                        current.Put(key, 3);
                        current.ReservedLoadCount.Should().Be(1);
                        var rejected = () => current.GetOrAdd(2, static i => i);
                        rejected.Should().ThrowExactly<CacheLoadRejectedException>();
                    }
                    return value;
                },
            }
        );
        cache.Put(0, 1);
        cache.GetOrAdd(1, static _ => 7).Should().Be(7);
        cache.GetOrAdd(1, static _ => -1).Should().Be(3);
        cache.ReservedLoadCount.Should().Be(0);
        cache.GetOrAdd(2, static i => i).Should().Be(2);
        cache.Policy.Eviction!.WeightedSize.Should().Be(clear ? 5 : 6);
        cache.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RevokedWorkStillOwnsItsPermitUntilTheOriginalBackendFinishes(bool clear)
    {
        var gates = new Gates();
        using var cache = Create(gates, 2);
        await using var held = new BlockingTestHook(Watchdog);
        Task old = Start(() =>
            cache
                .GetOrAdd(2, _ =>
                {
                    held.Invoke();
                    return 2;
                })
                .Should()
                .Be(2)
        );
        var other = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int>? pending = null;
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            pending = cache.GetAsync(3, (_, _) => other.Task).AsTask();
            if (clear)
                cache.Clear();
            else
                cache.Invalidate(2).Should().BeTrue();
            cache.Put(2, 42);
            cache.ReservedLoadCount.Should().Be(2);
            var rejected = () => cache.GetOrAdd(4, static x => x);
            rejected.Should().ThrowExactly<CacheLoadRejectedException>();
            cache.AssertInvariants();
        }
        finally
        {
            held.Release();
            other.TrySetResult(3);
            await Task.WhenAll(old, pending ?? Task.CompletedTask).WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        cache.TryGet(2, out int current).Should().BeTrue();
        current.Should().Be(42);
        cache.TryGet(3, out _).Should().Be(!clear);
        cache.GetOrAdd(4, static x => x).Should().Be(4);
        Check(cache);
    }

    [Test]
    public async Task WritersCanFillTheNextBatchWhileAnEvictionIsInProgress()
    {
        var gates = new Gates();
        using var cache = Create(gates);
        await BufferWrites(cache, gates);
        // Give the directory room so this schedule never requires growth.
        for (int key = 100; key < 340; key++)
            cache.Put(key, key);
        cache.CleanUp();
        cache.Policy.Eviction!.SetMaximum(1);
        await using var held = new BlockingTestHook(Watchdog);
        gates.Selected = _ => held.Invoke();
        cache.Put(2, 2);
        Task draining = Start(cache.CleanUp);
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            // 2 and 18 have the same owner. Reuse the whole producer
            // budget while the consumer still holds the previous entry.
            await Start(() =>
                {
                    for (int i = 0; i < 4; i++)
                    {
                        cache.Put(18, i);
                        cache.Invalidate(18).Should().BeTrue();
                    }
                })
                .WaitAsync(Watchdog);
        }
        finally
        {
            held.Release();
            await draining.WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        Check(cache);
        cache.EstimatedCount.Should().Be(1);
    }

    [Test]
    [Arguments(256, 256)]
    [Arguments(65536, 2048)]
    public async Task AnArmedDeadlineAcrossClearOnlyAppliesTheNewEpoch(int maximum, int bound)
    {
        var gates = new Gates();
        using var cache = Create(gates, maximum: maximum);
        await BufferWrites(cache, gates);
        gates.Clock.Advance(TimeSpan.FromSeconds(1));
        cache.Put(2, 2);
        var before = cache.GetPolicyWriteBufferStatistics();
        before.Capacity.Should().Be(bound);
        before.Queued.Should().Be(1);
        cache.Clear();
        cache.Put(2, 22);
        var queued = cache.GetPolicyWriteBufferStatistics();
        queued.DroppedClear.Should().Be(before.DroppedClear + 1);
        queued.Queued.Should().Be(1);
        gates.Clock.Advance(TimeSpan.FromMilliseconds(1));
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.TryGet(2, out int value).Should().BeTrue();
        value.Should().Be(22);
        Check(cache);
    }

    [Test]
    public void FailedInstallReturnsThePermitAndPreservesTheExistingMapping()
    {
        var gates = new Gates();
        using var cache = Create(gates, 1);
        cache.Put(1, 1);
        gates.Retiring = static () => throw new InvalidOperationException("injected failure");
        var failed = () => cache.PutTask(1, Task.FromResult(10));
        failed.Should().ThrowExactly<InvalidOperationException>().WithMessage("injected failure");
        cache.TryGet(1, out int original).Should().BeTrue();
        original.Should().Be(1);
        cache.GetOrAdd(2, static key => key).Should().Be(2);
        Check(cache);
    }

    [Test]
    public async Task ARevokedAsyncLoadKeepsItsPermitThroughShutdownUntilBackendCompletion()
    {
        var gates = new Gates();
        using var cache = Create(gates, 1);
        var backend = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int> load = cache.GetAsync(3, (_, _) => backend.Task).AsTask();
        Task<int> join = cache
            .GetAsync(3, static (_, _) => throw new InvalidOperationException())
            .AsTask();
        cache.Invalidate(3).Should().BeTrue();
        cache.Clear();
        cache.Dispose();
        try
        {
            await FluentActions
                .Awaiting(() => load.WaitAsync(Watchdog))
                .Should()
                .ThrowAsync<ObjectDisposedException>();
            await FluentActions
                .Awaiting(() => join.WaitAsync(Watchdog))
                .Should()
                .ThrowAsync<ObjectDisposedException>();
            cache.ReservedLoadCount.Should().Be(1);
        }
        finally
        {
            backend.TrySetResult(3);
        }
        SpinWait.SpinUntil(() => cache.ReservedLoadCount == 0, Watchdog).Should().BeTrue();
        cache.AssertInvariants();
    }

    [Test]
    public async Task AHelperCanStartAndPublishAPausedInstallationWhilePolicyIsBusy()
    {
        var gates = new Gates();
        using var cache = Create(gates, 1);
        await using var pause = new BlockingTestHook(Watchdog);
        gates.Installed = pause.Invoke;
        int calls = 0;
        Task original = Start(() =>
            cache.GetOrAdd(5, _ => Interlocked.Increment(ref calls)).Should().Be(1)
        );
        try
        {
            await pause.Entered.WaitAsync(Watchdog);
            cache.ReservedLoadCount.Should().Be(1);
            cache.GetStatistics().InFlightLoads.Should().Be(0);
            cache.AssertInvariants();
            await WhilePolicyBusy(cache, gates, () =>
                cache.GetOrAdd(5, static _ => throw new InvalidOperationException()).Should().Be(1)
            );
            cache.ReservedLoadCount.Should().Be(0);
            cache.Clear();
            cache.Put(5, 42);
        }
        finally
        {
            pause.Release();
            await original.WaitAsync(Watchdog);
        }
        pause.TimedOut.Should().BeFalse();
        calls.Should().Be(1);
        cache.GetStatistics().CoalescedWaiters.Should().Be(1);
        cache.TryGet(5, out int current).Should().BeTrue();
        current.Should().Be(42);
        Check(cache);
    }

    [Test]
    [Arguments(2, 8)]
    [Arguments(8, 2)]
    public async Task DistinctKeysContendForOneRemainingPermit(int loads, int pending)
    {
        const int racers = 8;
        var gates = new Gates();
        using var cache = Create(gates, loads, pending: pending);
        using var barrier = new Barrier(racers);
        var release = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int starts = 0;
        Task<int> Load(int key, CancellationToken token)
        {
            cache.IsCoordinationLockHeldForTesting.Should().BeFalse();
            Interlocked.Increment(ref starts);
            return release.Task;
        }

        Task<int> prior = cache.GetAsync(2, Load).AsTask();
        var results = new Task<int>[racers];
        try
        {
            var submitting = Enumerable
                .Range(0, racers)
                .Select(i =>
                    Start(() =>
                    {
                        barrier.SignalAndWait(Watchdog).Should().BeTrue();
                        results[i] = cache.GetAsync(3 + i, Load).AsTask();
                    })
                )
                .ToArray();
            await Task.WhenAll(submitting).WaitAsync(Watchdog);
            starts.Should().Be(2);
            cache.ReservedLoadCount.Should().Be(2);
            cache.GetStatistics().InFlightLoads.Should().Be(2);
            cache.GetStatistics().LoadRejections.Should().Be(racers - 1);
            cache.AssertInvariants();
            cache.Clear();
            cache.ReservedLoadCount.Should().Be(2);
        }
        finally
        {
            release.TrySetResult(99);
        }
        (await prior.WaitAsync(Watchdog)).Should().Be(99);
        int successes = 0;
        foreach (var result in results)
        {
            try
            {
                (await result.WaitAsync(Watchdog)).Should().Be(99);
                successes++;
            }
            catch (CacheLoadRejectedException) { }
        }
        successes.Should().Be(1);
        cache.EstimatedCount.Should().Be(0);
        cache.GetOrAdd(2, static x => x).Should().Be(2);
        Check(cache);
    }

    [Test]
    public async Task AWriteDeadlineCoversNewChangesUntilItCanStartTheDrain()
    {
        var gates = new Gates();
        using var cache = Create(gates);
        await BufferWrites(cache, gates);
        await using var pause = new BlockingTestHook(Watchdog);
        cache.Put(2, 2);
        var timer = gates.Clock.Timers.Single();
        int arms = timer.Arms;
        gates.Deadline = pause.Invoke;
        Task callback = Start(() => gates.Clock.Advance(TimeSpan.FromMilliseconds(1)));
        try
        {
            await pause.Entered.WaitAsync(Watchdog);
            await Start(() => cache.Put(3, 3)).WaitAsync(Watchdog);
            timer.Arms.Should().Be(arms);
        }
        finally
        {
            pause.Release();
            await callback.WaitAsync(Watchdog);
        }
        pause.TimedOut.Should().BeFalse();
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.Put(4, 4);
        timer.Arms.Should().Be(arms + 1);
        gates.Clock.Advance(TimeSpan.FromMilliseconds(1));
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        Check(cache);
    }

    [Test]
    public async Task ConcurrentGrowthKeepsAllKeysIncludingCollisions()
    {
        var gates = new Gates();
        const int writers = 8;
        const int length = 512;
        const int residents = 64;
        using var cache = Create(gates, maximum: 8192, comparer: new Collisions());
        for (int i = 0; i < residents; i++)
            cache.Put(i, -i);
        using var barrier = new Barrier(writers);
        var tasks = Enumerable
            .Range(0, writers)
            .Select(id =>
                Start(() =>
                {
                    barrier.SignalAndWait(Watchdog).Should().BeTrue();
                    for (int n = 0; n < length; n++)
                    {
                        int key = 100 + n * writers + id;
                        if ((n & 1) == 0)
                            cache.Put(key, -key);
                        else
                            cache.GetOrAdd(key, static k => -k).Should().Be(-key);
                        if (n % 3 == 0)
                        {
                            cache.Invalidate(key).Should().BeTrue();
                            cache.DictionaryTryAdd(key, -key).Should().BeTrue();
                        }

                        // Check the original suffix while other writers
                        // split bins and unlink entries in front of it.
                        int resident = key % residents;
                        cache.TryGet(resident, out int value).Should().BeTrue();
                        value.Should().Be(-resident);
                    }
                })
            )
            .ToArray();
        await Task.WhenAll(tasks).WaitAsync(Watchdog);
        Check(cache);
        cache.EstimatedCount.Should().Be(length * writers + residents);
        for (int i = 100; i < 100 + writers * length; i++)
        {
            cache.TryGet(i, out int value).Should().BeTrue();
            value.Should().Be(-i);
        }
    }

    private sealed class Collisions : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x == y;

        public int GetHashCode(int key) => key & 127;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SustainedAdmissionsAdjustTheWindowWithoutExplicitCleanup(bool concurrent)
    {
        const int maximum = 1024;
        var gates = new Gates();
        using var cache = Create(gates, maximum: maximum);
        if (concurrent)
            await BufferWrites(cache, gates);
        long initial = cache.WindowMaximumForTesting;
        initial.Should().BeGreaterThan(1);
        // One full sample of misses after the frequency sketch is warm.
        for (int key = 100; key < 100 + 12 * maximum; key++)
            cache.Put(key, key);
        cache.WindowMaximumForTesting.Should().BeLessThan(initial);
        Check(cache);
    }

    private static void Check(CacheEngine<int, int> cache, int unitWeight = 1)
    {
        cache.CleanUp();
        cache.AssertInvariants();
        cache.GetPolicyWriteBufferStatistics().Queued.Should().Be(0);
        cache.ReservedLoadCount.Should().Be(0);
        cache.Policy.Eviction!.WeightedSize.Should().Be(unitWeight * cache.EstimatedCount);
    }

    private static CacheEngine<int, int> Create(
        Gates gates,
        int? limit = null,
        int maximum = 256,
        IEqualityComparer<int>? comparer = null,
        int? pending = null,
        Action? onReplay = null,
        Action<RemovalNotification<int, int>>? listener = null
    ) =>
        new(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = maximum,
                Comparer = comparer,
                SupportsBulkLoading = false,
                RecordStatistics = true,
                MaxConcurrentLoads = limit,
                MaxPendingLoadKeys = pending,
                EvictionListener = listener,
                TestHooks = new LoadingCacheTestHooks
                {
                    WritePacingClock = gates.Clock,
                    InitialWriteCursor = int.MaxValue - 3,
                    BetweenPolicyStateReads = onReplay,
                    SpareCapacity = listener is null ? null : 0,
                    AfterFlightInstalled = () =>
                        Interlocked.Exchange(ref gates.Installed, null)?.Invoke(),
                    BeforeWriteDeadlineDrain = () =>
                        Interlocked.Exchange(ref gates.Deadline, null)?.Invoke(),
                    OnWriteStripeFull = () => gates.Full.TrySetResult(),
                    BeforeCapacityRecheck = () => gates.Recheck?.Invoke(),
                    BeforeEntryMutationCommit = _ =>
                        Interlocked.Exchange(ref gates.Retiring, null)?.Invoke(),
                    BeforePolicyMaintenance = () =>
                        Interlocked.Exchange(ref gates.Maintenance, null)?.Invoke(),
                    BeforeVictimRetirement = key =>
                        Interlocked.Exchange(ref gates.Selected, null)?.Invoke((int)key),
                },
            }
        );

    // Exercise the real fallback by holding the policy monitor. No
    // special option changes how a writer chooses its publication path.
    private static async Task WhilePolicyBusy(
        CacheEngine<int, int> cache,
        Gates gates,
        Action write
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        gates.Maintenance = held.Invoke;
        Task maintenance = Start(cache.CleanUp);
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            await Start(write).WaitAsync(Watchdog);
        }
        finally
        {
            held.Release();
            await maintenance.WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
    }

    private static async Task BufferWrites(CacheEngine<int, int> cache, Gates gates)
    {
        await WhilePolicyBusy(cache, gates, () =>
        {
            for (int key = 0; key < 16; key++)
            {
                cache.Put(key, key);
                cache.Invalidate(key).Should().BeTrue();
            }
        });
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
    }

    private sealed class Gates
    {
        internal readonly WriteMaintenanceBackstopTests.TrackingClock Clock = new();
        internal Action? Installed;
        internal Action? Recheck;
        internal Action? Deadline;
        internal Action? Retiring;
        internal Action? Maintenance;
        internal Action<int>? Selected;
        internal readonly TaskCompletionSource Full = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
    }

    private static Task Start(Action action) =>
        Task.Factory.StartNew(
            action,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
}
