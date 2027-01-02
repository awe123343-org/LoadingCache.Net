using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class EntryDirectoryTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments("size")]
    [Arguments("write")]
    [Arguments("variable")]
    public void AColdStreamReusesOnlyRetiredMappingsAndClearResetsItsEvidence(string kind)
    {
        const int capacity = 4096;
        bool reused = false;
        int generation = 0;
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = capacity,
                ExpireAfterWrite = kind == "write" ? TimeSpan.FromHours(1) : null,
                Expiry = kind == "variable" ? new Lifetime(TimeSpan.FromHours(1)) : null,
                TestHooks = new()
                {
                    BeforeEntryPublicationCommit = item =>
                    {
                        generation = ((PolicyEntry)item).Generation;
                        reused |= generation > 1;
                    },
                },
            }
        );
        engine.Put(0, 0);
        int first = System.Runtime.GCSettings.IsServerGC ? 0 : 1;
        generation.Should().Be(first);

        for (int i = 1; i < capacity * 5; i++)
            engine.Put(i, i);
        reused.Should().BeTrue();
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(capacity);
        engine.AssertInvariants();
        for (int i = 0; i < capacity * 5; i++)
            if (engine.TryGet(i, out var value))
                value.Should().Be(i);

        engine.Clear();
        engine.Put(0, -1);
        generation.Should().Be(first);
        engine.TryGet(0, out var fresh).Should().BeTrue();
        fresh.Should().Be(-1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ADetachedPlaceholderCannotAttractNewWaiters(
        bool clear,
        CancellationToken cancellationToken
    )
    {
        var comparer = new SplitComparer();
        await using var held = new BlockingTestHook(Watchdog);
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 32,
                Comparer = comparer,
                RecordStatistics = true,
            }
        );
        var first = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var next = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int> original = engine
            .GetAsync(1, (_, _) => first.Task, CancellationToken.None)
            .AsTask();
        comparer.BeforeComparison = held.Invoke;
        var paused = Task.Run(
            () =>
                engine.GetAsync(
                    1,
                    static (_, _) => throw new InvalidOperationException(),
                    CancellationToken.None
                ),
            CancellationToken.None
        );
        try
        {
            // The probe holds the old key but has yet to observe its flight.
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            if (clear)
                engine.Clear();
            else
                engine.Invalidate(1).Should().BeTrue();
            Task<int> current = engine
                .GetAsync(1, (_, _) => next.Task, CancellationToken.None)
                .AsTask();
            held.Release();
            var joined = await paused.WaitAsync(Watchdog, cancellationToken);
            joined.AsTask().Should().BeSameAs(current);
            next.SetResult(20);
            (await current.WaitAsync(Watchdog, cancellationToken)).Should().Be(20);
            original.IsCompleted.Should().BeFalse();
        }
        finally
        {
            held.Release();
            first.TrySetResult(10);
            next.TrySetResult(20);
        }

        (await original.WaitAsync(Watchdog, cancellationToken)).Should().Be(10);
        held.TimedOut.Should().BeFalse();
        engine.TryGet(1, out int value).Should().BeTrue();
        value.Should().Be(20);
        engine.GetStatistics().CoalescedWaiters.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments("value")]
    [Arguments("quiet")]
    [Arguments("task")]
    [Arguments("put")]
    public async Task PausedComparisonCannotCrossAnEvictedGeneration(
        string operation,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        var entries = new List<PolicyEntry>();
        var evictions = new ConcurrentQueue<RemovalNotification<int, int>>();
        var delivered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 1,
                Comparer = comparer,
                EvictionListener = notification =>
                {
                    evictions.Enqueue(notification);
                    if (evictions.Count == 15)
                        delivered.TrySetResult();
                },
                RecordStatistics = true,
                TestHooks = new LoadingCacheTestHooks
                {
                    SpareCapacity = 1,
                    BeforeEntryPublicationCommit = e => entries.Add((PolicyEntry)e),
                },
            }
        );
        engine.Put(1, 10);
        engine.CleanUp();
        int original = entries[0].Generation;
        // A quiet hit must neither record an observation nor pin the
        // storage. The next eviction below still needs to recycle it.
        engine.Policy.TryGetQuietly(1, out int snapshot).Should().BeTrue();
        snapshot.Should().Be(10);
        engine.GetStatistics().Hits.Should().Be(0);
        entries[0].Generation.Should().Be(original);
        comparer.OnNextComparison = held.Invoke;
        var paused = Task.Run(
            async () =>
            {
                if (operation == "quiet")
                    return engine.Policy.TryGetQuietly(1, out int quiet) ? quiet : -1;
                if (operation == "task")
                    return engine.TryGetTask(1, out var task) ? await task! : -1;
                if (operation == "put")
                    engine.Put(1, 100);
                return engine.TryGet(1, out int value) ? value : -1;
            },
            CancellationToken.None
        );
        try
        {
            // The reader has captured the first key and generation. The
            // same storage now describes key 3, at the same hash.
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            engine.Put(2, 20);
            engine.CleanUp();
            engine.Put(3, 30);
            engine.CleanUp();
            entries[2].Should().BeSameAs(entries[0]);
            entries[2].Generation.Should().BeGreaterThan(original);
        }
        finally
        {
            held.Release();
            await paused.WaitAsync(Watchdog, CancellationToken.None);
        }

        held.TimedOut.Should().BeFalse();
        (await paused).Should().Be(operation == "put" ? 100 : -1);
        int next = operation == "put" ? 4 : 3;
        for (int i = next + 1; i <= 16; i++)
            engine.Put(i, i * 10);
        engine.CleanUp();
        await delivered.Task.WaitAsync(Watchdog, cancellationToken);
        evictions.Should().HaveCount(15);
        engine.GetStatistics().Evictions.Should().Be(evictions.Count);

        // All keys collide, so admission jitter can reject the last write.
        // Account for every published version exactly once, in any callback order.
        var resident = engine.DictionarySnapshot().Should().ContainSingle().Which;
        engine.TryGet(resident.Key, out int last).Should().BeTrue();
        last.Should().Be(resident.Value);
        evictions
            .Should()
            .BeEquivalentTo(
                Enumerable
                    .Range(1, 16)
                    .Select(i =>
                        i == 4 && operation == "put"
                            ? new RemovalNotification<int, int>(1, 100, RemovalCause.Size, 1)
                            : new RemovalNotification<int, int>(i, i * 10, RemovalCause.Size, 1)
                    )
                    .Where(e => e.Key != resident.Key || e.Value != resident.Value)
            );
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(3)]
    public void InlineRejectionReturnsStorageAfterCapturingTheFullWeight(int nextWeight)
    {
        var entries = new List<PolicyEntry>();
        var evictions = new List<RemovalNotification<int, int>>();
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumWeight = 4,
                MaximumResidentCount = 8,
                Weigher = static (_, value) => value,
                Comparer = new CollisionComparer(),
                EvictionListener = evictions.Add,
                RecordStatistics = true,
                TestHooks = new LoadingCacheTestHooks
                {
                    SpareCapacity = 1,
                    BeforeEntryPublicationCommit = e => entries.Add((PolicyEntry)e),
                },
            }
        );

        engine.Put(1, 9);
        engine.EstimatedCount.Should().Be(0);
        entries[0].Generation.Should().BeNegative();
        engine.Put(2, nextWeight);
        engine.CleanUp();
        entries[1].Should().BeSameAs(entries[0]);
        entries[1].Generation.Should().Be(2);
        entries[1].LatestWeight.Should().Be(nextWeight);
        entries[1].Weight.Should().Be(nextWeight);
        engine.Policy.Eviction!.WeightedSize.Should().Be(nextWeight);
        engine.GetStatistics().EvictedWeight.Should().Be(9);
        evictions.Should().Equal(new RemovalNotification<int, int>(1, 9, RemovalCause.Weight, 9));
        engine.TryGet(1, out _).Should().BeFalse();
        engine.TryGet(2, out var value).Should().BeTrue();
        value.Should().Be(nextWeight);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments("pressure")]
    [Arguments("task")]
    [Arguments("exhaustion")]
    [Arguments("clear")]
    public async Task RetainedAndExhaustedIdentitiesCannotBeRecycled(string reason)
    {
        var entries = new List<PolicyEntry>();
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 1,
                Comparer = new CollisionComparer(),
                TestHooks = new LoadingCacheTestHooks
                {
                    SpareCapacity = 1,
                    BeforeEntryPublicationCommit = e => entries.Add((PolicyEntry)e),
                },
            }
        );
        engine.Put(1, 10);
        var first = entries.Single();
        first.Generation.Should().BePositive();
        var snapshot = reason == "pressure" ? engine.CaptureMemoryPressureSnapshot(1, 1) : null;
        Task<int>? task = null;
        if (reason == "task")
            engine.TryGetTask(1, out task).Should().BeTrue();
        if (reason == "exhaustion")
            first.Generation = PolicyEntry.MaxGeneration;
        engine.Put(2, 20);
        engine.CleanUp();
        if (reason == "clear")
        {
            first.Generation.Should().BeNegative();
            engine.Clear();
        }
        engine.Put(3, 30);
        entries[2].Should().NotBeSameAs(first);
        if (reason == "pressure")
        {
            snapshot!.Candidates.Should().ContainSingle();
            engine.TrimForMemoryPressure(snapshot).Should().Be(0);
        }
        if (reason == "task")
            (await task!).Should().Be(10);
        engine.TryGet(3, out int current).Should().BeTrue();
        current.Should().Be(30);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ClearDetachesEveryKeyBeforeRetiringIndividualEntries(
        bool timed,
        bool collisions,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        int retiring = 0;
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 64,
                SupportsBulkLoading = false,
                RecordStatistics = true,
                Comparer = collisions ? new CollisionComparer() : null,
                TimeProvider = new FakeTimeProvider(),
                ExpireAfterWrite = timed ? TimeSpan.FromHours(1) : null,
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeEntryMutationCommit = _ =>
                    {
                        if (++retiring == 2)
                            held.Invoke();
                    },
                },
            }
        );
        const int count = 32;
        for (int key = 0; key < count; key++)
            engine.Put(key, key + 1);
        engine.CleanUp();

        // Stop between two retirements while the structural gate is held.
        // A reader must not see one key gone and another still resident.
        Task clear = Task.Run(engine.Clear, CancellationToken.None);
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            for (int key = 0; key < count; key++)
                engine.TryGet(key, out _).Should().BeFalse();
            engine.EstimatedCount.Should().Be(0);
        }
        finally
        {
            held.Release();
            await clear.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        retiring.Should().Be(count);
        engine.GetStatistics().ClearedRemovals.Should().Be(count);
        engine.Put(0, -1);
        engine.CleanUp();
        engine.TryGet(0, out var value).Should().BeTrue();
        value.Should().Be(-1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShrinkingTheMaximumPreservesReadersReservationsAndDeadlines(
        bool timed,
        CancellationToken cancellationToken
    )
    {
        var clock = new FakeTimeProvider();
        var comparer = new SplitComparer();
        int transfers = 0;
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 32768,
                Comparer = comparer,
                TimeProvider = clock,
                ExpireAfterAccess = timed ? TimeSpan.FromSeconds(70) : null,
                ExpireAfterWrite = timed ? TimeSpan.FromSeconds(100) : null,
                TestHooks = new LoadingCacheTestHooks { BeforeDirectorySwap = () => transfers++ },
            }
        );
        for (int i = 1; i <= 16384; i++)
            engine.Put(i, i);
        engine.Put(-1, 10);
        engine.CleanUp();
        for (int i = 81; i <= 16384; i++)
            engine.Invalidate(i);
        clock.Advance(TimeSpan.FromSeconds(40));
        engine.Put(-2, 20);
        engine.CleanUp();

        // Keep the head of a collision chain in flight while a reader is
        // searching the old chain for a value further down.
        var source = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int> pending = engine.GetAsync(-3, (_, _) => source.Task, cancellationToken).AsTask();
        await using var held = new BlockingTestHook(Watchdog);
        comparer.BeforeComparison = held.Invoke;
        Task<int> reader = Task.Run(
            () => engine.TryGet(-1, out int value) ? value : -1,
            CancellationToken.None
        );
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            int before = transfers;
            engine.Policy.Eviction!.SetMaximum(128);
            transfers.Should().BeGreaterThan(before);
            engine.ReservedLoadCount.Should().Be(1);
        }
        finally
        {
            held.Release();
            source.TrySetResult(30);
        }
        (await reader.WaitAsync(Watchdog, cancellationToken)).Should().Be(10);
        (await pending.WaitAsync(Watchdog, cancellationToken)).Should().Be(30);
        held.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(83);
        engine.AssertInvariants();

        // The read at 40 renewed idle time, but cannot extend the write deadline.
        clock.Advance(TimeSpan.FromSeconds(30));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(timed ? 3 : 83);
        clock.Advance(TimeSpan.FromSeconds(30));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(timed ? 2 : 83);
        engine.TryGet(-1, out _).Should().Be(!timed);
        engine.TryGet(-3, out int loaded).Should().BeTrue();
        loaded.Should().Be(30);

        engine.Policy.Eviction!.SetMaximum(4096);
        for (int i = 1000; i < 3000; i++)
            engine.Put(i, i);
        engine.CleanUp();
        engine.AssertInvariants();
    }

    [Test]
    public async Task ReaderCanFollowASplitBinWhileTheGrowerIsPaused(
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 512,
                TestHooks = new LoadingCacheTestHooks { BeforeDirectorySwap = held.Invoke },
            }
        );

        // All keys share one bucket at the initial width. After the split,
        // the old head can only reach one of the new buckets.
        for (int i = 0; i < 8; i++)
            engine.Put(i * 16, i);
        var grow = Task.Run(
            () =>
            {
                for (int i = 8; i < 24; i++)
                    engine.Put(i * 16, i);
            },
            CancellationToken.None
        );
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            for (int i = 0; i < 8; i++)
            {
                engine.TryGet(i * 16, out int value).Should().BeTrue();
                value.Should().Be(i);
            }
            engine.TryGet(-1, out _).Should().BeFalse();
        }
        finally
        {
            held.Release();
            await grow.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(3, true)]
    [Arguments(7, true)]
    [Arguments(6, false)]
    public async Task CollisionUnlinkPreservesAReaderAlreadyInsideTheBin(
        int remove,
        bool grow,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = Create(comparer);
        for (int i = 0; i < 8; i++)
            engine.Put(i, i + 100);

        // Without growth, pause on the second entry and unlink it. A
        // table change cannot rescue a reader following a cleared link.
        comparer.OnNextComparison = grow
            ? held.Invoke
            : () => comparer.OnNextComparison = held.Invoke;
        int count = grow ? 256 : 8;
        Task<int> reader = Task.Run(
            () => engine.TryGet(1, out int value) ? value : -1,
            CancellationToken.None
        );
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            engine.Invalidate(remove).Should().BeTrue();
            for (int i = 8; i < count; i++)
                engine.Put(i, i + 100);
            engine.Put(remove, -10);
        }
        finally
        {
            held.Release();
            await reader.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        (await reader).Should().Be(101);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(count);
        for (int i = 0; i < count; i++)
        {
            engine.TryGet(i, out int value).Should().BeTrue();
            value.Should().Be(i == remove ? -10 : i + 100);
        }
        engine.AssertInvariants();
    }

    [Test]
    [Arguments("write")]
    [Arguments("access")]
    [Arguments("variable")]
    public async Task ReusedDeadlineRejectsAnOldReaderAndExpiresOnlyAtTheNewTime(
        string kind,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var clock = new FakeTimeProvider();
        var comparer = new CollisionComparer();
        var entries = new List<PolicyEntry>();
        var duration = TimeSpan.FromSeconds(10);
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 1,
                Comparer = comparer,
                TimeProvider = clock,
                ExpireAfterWrite = kind == "write" ? duration : null,
                ExpireAfterAccess = kind == "access" ? duration : null,
                Expiry = kind == "variable" ? new Lifetime(duration) : null,
                SupportsRefresh = kind == "write",
                TestHooks = new LoadingCacheTestHooks
                {
                    SpareCapacity = 1,
                    BeforeEntryPublicationCommit = e => entries.Add((PolicyEntry)e),
                },
            }
        );
        engine.Put(1, 10);
        engine.CleanUp();
        comparer.OnNextComparison = held.Invoke;
        var reader = Task.Run(() => engine.TryGet(1, out _), CancellationToken.None);
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            engine.Put(2, 20);
            engine.CleanUp();
            engine.Invalidate(2).Should().BeTrue();
            clock.Advance(TimeSpan.FromSeconds(6));
            engine.Put(3, 30);
            engine.CleanUp();
            entries[2].Should().BeSameAs(entries[0]);
            entries[2].Generation.Should().Be(2);
            clock.Advance(TimeSpan.FromSeconds(5));
            engine.CleanUp();
            engine.EstimatedCount.Should().Be(1);
        }
        finally
        {
            held.Release();
            await reader.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        (await reader).Should().BeFalse();
        engine.Policy.TryGetQuietly(3, out int current).Should().BeTrue();
        current.Should().Be(30);
        clock.Advance(TimeSpan.FromSeconds(5));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void DetachedIdentityDoesNotRetainCollidingValues(bool invalidate)
    {
        var (identity, neighbour) = DetachCollidingEntries(invalidate);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        neighbour.IsAlive.Should().BeFalse();
        GC.KeepAlive(identity);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (object, WeakReference) DetachCollidingEntries(bool invalidate)
    {
        object? identity = null;
        using var engine = new CacheEngine<int, object>(
            new CacheEngineOptions<int, object>
            {
                MaximumSize = 512,
                SupportsBulkLoading = true,
                Comparer = new CollisionComparer(),
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeEntryPublicationCommit = entry => identity = entry,
                },
            }
        );
        var value = new object();
        engine.Put(1, value);
        engine.Put(2, new object());
        engine.CleanUp();
        identity.Should().NotBeNull();
        if (invalidate)
            engine.Invalidate(2).Should().BeTrue();
        engine.Clear();
        return (identity!, new WeakReference(value));
    }

    [Test]
    [Arguments("put", 0)]
    [Arguments("put", 2)]
    [Arguments("update", 0)]
    [Arguments("update", 2)]
    [Arguments("task", 0)]
    [Arguments("task", 2)]
    public async Task ReplacementCannotOpenAHoleInACollisionChain(
        string operation,
        int target,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = CacheBuilder
            .CreateWeighted<int, int>(64, 16, static (_, v) => v)
            .ExpireAfterWrite(TimeSpan.FromHours(1))
            .Comparer(comparer)
            .RecordStatistics()
            .CreateEngine(isAsync: operation == "task");
        for (int key = 0; key < 6; ++key)
            engine.Put(key, 1);
        engine.CleanUp();

        // The reader has captured the head but has not reached the target.
        // Changing both weight and deadline requires a fresh identity.
        comparer.OnNextComparison = held.Invoke;
        var reader = Task.Run(
            async () =>
            {
                if (operation == "task")
                    return engine.TryGetTask(target, out var task) ? await task : -1;
                return engine.TryGet(target, out int value) ? value : -1;
            },
            CancellationToken.None
        );
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            int equivalent = target + 256;
            switch (operation)
            {
                case "put":
                    engine.Put(equivalent, 2);
                    break;
                case "update":
                    engine.DictionaryTryUpdate(equivalent, 2, 1).Should().BeTrue();
                    break;
                case "task":
                    engine.PutTask(equivalent, Task.FromResult(2));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }
        finally
        {
            held.Release();
            await reader.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        (await reader).Should().BeOneOf(1, 2);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(6);
        engine.Policy.Eviction.WeightedSize.Should().Be(7);
        engine.GetStatistics().ReplacedRemovals.Should().Be(1);
        for (int key = 0; key < 6; ++key)
        {
            engine.TryGet(key, out int value).Should().BeTrue();
            value.Should().Be(key == target ? 2 : 1);
        }
        engine.AssertInvariants();
    }

    [Test]
    public async Task ReadInAnOldDirectoryCannotPromoteANewIdentityAfterClear(
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = Create(comparer);
        engine.Put(1, 10);
        engine.Put(2, 20);
        engine.CleanUp();
        comparer.OnNextComparison = held.Invoke;
        Task reader = Task.Run(() => engine.TryGet(1, out _), CancellationToken.None);
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            engine.Clear();
            engine.Put(1, 100);
            engine.Put(2, 200);
            engine.CleanUp();
        }
        finally
        {
            held.Release();
            await reader.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.Policy.Eviction!.WeightedSize.Should().Be(2);
        engine.Policy.TryGetQuietly(1, out int current).Should().BeTrue();
        current.Should().Be(100);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WriterWithAnOldDirectoryRetriesAgainstTheCurrentEntry(
        bool clear,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = Create(comparer);
        engine.Put(1, 1);
        engine.CleanUp();
        comparer.OnNextComparison = held.Invoke;
        Task writer = Task.Run(() => engine.Put(257, 3), CancellationToken.None);
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            if (clear)
                engine.Clear();
            else
                engine.Invalidate(1).Should().BeTrue();
            engine.Put(1, 2);
        }
        finally
        {
            held.Release();
            await writer.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.TryGet(1, out int value).Should().BeTrue();
        value.Should().Be(3);
        engine.EstimatedCount.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments("sync")]
    [Arguments("async")]
    [Arguments("put")]
    public async Task MissRechecksTheCollisionChainBeforeInstallingAnEquivalentKey(
        string operation,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = Create(comparer);
        engine.Put(3, 103);
        engine.Put(4, 104);

        // Pause on the second entry. Prepending a mapping changes neither
        // the suffix being searched nor the stripe's unlink counter.
        comparer.OnNextComparison = () => comparer.OnNextComparison = held.Invoke;
        Task probe = Task.Run(
            async () =>
            {
                if (operation == "put")
                    engine.Put(257, 201);
                else if (operation == "sync")
                    engine.GetOrAdd(257, static _ => -1, CancellationToken.None).Should().Be(101);
                else
                {
                    int loaded = await engine.GetAsync(
                        257,
                        static (_, _) => Task.FromResult(-1),
                        CancellationToken.None
                    );
                    loaded.Should().Be(101);
                }
            },
            CancellationToken.None
        );
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            engine.Put(1, 101);
            engine.Put(2, 102);
        }
        finally
        {
            held.Release();
            await probe.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(4);
        engine.TryGet(1, out int value).Should().BeTrue();
        value.Should().Be(operation == "put" ? 201 : 101);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(0)]
    [Arguments(int.MinValue)]
    [Arguments(int.MaxValue)]
    public void CollisionHistoryMatchesADictionaryWithEquivalentRepresentatives(int hash)
    {
        var comparer = new CollisionComparer(hash);
        using var engine = Create(comparer);
        var expected = new Dictionary<int, int>(comparer);
        var random = new Random(3451);
        for (int step = 0; step < 4000; ++step)
        {
            int key = random.Next(512);
            if (step is 1550 or 2711)
            {
                engine.Clear();
                expected.Clear();
            }
            else if (random.Next(4) == 0)
            {
                engine.Invalidate(key).Should().Be(expected.Remove(key));
            }
            else
            {
                expected[key] = step;
                engine.Put(key, step);
            }

            if (step % 127 != 0)
                continue;
            engine.CleanUp();
            engine.EstimatedCount.Should().Be(expected.Count);
            engine.DictionaryCount().Should().Be(expected.Count);
            foreach (var pair in expected)
            {
                engine.Policy.TryGetQuietly(pair.Key ^ 256, out int actual).Should().BeTrue();
                actual.Should().Be(pair.Value);
            }
            engine.AssertInvariants();
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public void AChangeInWeightMixCanOutgrowTheInitialDirectoryEstimate(int lighterWeight)
    {
        const int heavyCount = 8_192;
        const int capacity = heavyCount * 4;
        int transfers = 0;
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumWeight = capacity,
                MaximumResidentCount = capacity,
                Weigher = static (_, value) => value,
                Comparer = EqualityComparer<int>.Create(static (x, y) => x == y, static x => x / 2),
                TestHooks = new LoadingCacheTestHooks { BeforeDirectorySwap = () => transfers++ },
            }
        );
        for (int key = 0; key < heavyCount; key++)
            engine.Put(key, 4);
        engine.CleanUp();
        int heavyTransfers = transfers;
        heavyTransfers.Should().BePositive();
        for (int key = 0; key < capacity; key++)
            engine.Put(key, lighterWeight);
        engine.CleanUp();

        transfers.Should().BeGreaterThan(heavyTransfers);
        engine.EstimatedCount.Should().Be(capacity);
        for (int key = 0; key < capacity; key++)
        {
            engine.Policy.TryGetQuietly(key, out int actual).Should().BeTrue();
            actual.Should().Be(lighterWeight);
        }
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(16_384, 512)]
    [Arguments(32_768, 1024)]
    [Arguments(65_536, 2048)]
    public async Task GrowthAndClearPreserveEveryKeyPartitionAndTheJournalBudget(
        int maximum,
        int journalCapacity,
        CancellationToken cancellationToken
    )
    {
        const int count = 2048;
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = maximum,
                SupportsBulkLoading = false,
                Comparer = EqualityComparer<int>.Create(
                    static (x, y) => x == y,
                    static x => x & 63
                ),
            }
        );

        for (int epoch = 0; epoch < 2; ++epoch)
        {
            int offset = epoch * count;
            await Task.WhenAll(
                    Enumerable
                        .Range(0, 4)
                        .Select(worker =>
                            Task.Run(
                                () =>
                                {
                                    for (int i = worker; i < count; i += 4)
                                    {
                                        engine.Put(i, i + offset);
                                        if ((i & 64) != 0)
                                            engine.Invalidate(i).Should().BeTrue();
                                    }
                                },
                                cancellationToken
                            )
                        )
                )
                .WaitAsync(Watchdog, cancellationToken);

            engine.CleanUp();
            engine.GetPolicyWriteBufferStatistics().Capacity.Should().Be(journalCapacity);
            engine.EstimatedCount.Should().Be(count / 2);
            engine.DictionaryCount().Should().Be(count / 2);
            for (int i = 0; i < count; i++)
            {
                bool found = engine.Policy.TryGetQuietly(i, out int value);
                found.Should().Be((i & 64) == 0);
                if (found)
                    value.Should().Be(i + offset);
            }
            engine.AssertInvariants();
            engine.Clear();
            engine.EstimatedCount.Should().Be(0);
        }
    }

    [Test]
    public async Task MovingAReservationNeverTransfersItsKeyOrPublicationRights(
        CancellationToken cancellationToken
    )
    {
        const int count = 32;
        using var engine = Create(new CollisionComparer());
        var sources = Enumerable
            .Range(0, count)
            .Select(_ => new TaskCompletionSource<int>(
                TaskCreationOptions.RunContinuationsAsynchronously
            ))
            .ToArray();
        Task<int>[] reads =
        [
            .. Enumerable
                .Range(0, count)
                .Select(i =>
                    engine.GetAsync(i, (key, _) => sources[key].Task, cancellationToken).AsTask()
                ),
        ];

        try
        {
            engine.ReservedLoadCount.Should().Be(count);
            for (int key = 0; key < count; key += 3)
                engine.Put(key ^ 256, -key - 1);

            int remaining = count;
            foreach (int index in Enumerable.Range(0, count).OrderBy(i => i * 17 % count))
            {
                sources[index].SetResult(index);
                (await reads[index].WaitAsync(Watchdog, cancellationToken)).Should().Be(index);
                engine.ReservedLoadCount.Should().Be(--remaining);
                engine.AssertInvariants();
            }
        }
        finally
        {
            for (int i = 0; i < sources.Length; i++)
                sources[i].TrySetResult(i);
        }
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(count);
        for (int i = 0; i < count; ++i)
        {
            engine.TryGet(i, out int value).Should().BeTrue();
            value.Should().Be(i % 3 == 0 ? -i - 1 : i);
        }
        engine.AssertInvariants();
    }

    private static CacheEngine<int, int> Create(CollisionComparer comparer) =>
        new(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 512,
                SupportsBulkLoading = false,
                Comparer = comparer,
                RecordStatistics = true,
            }
        );

    private sealed class Lifetime(TimeSpan duration) : IExpiry<int, int>
    {
        public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration) => duration;

        public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration) => duration;

        public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration) =>
            currentDuration;
    }

    private sealed class CollisionComparer(int hash = -17) : IEqualityComparer<int>
    {
        internal Action? OnNextComparison;

        public bool Equals(int x, int y)
        {
            Interlocked.Exchange(ref OnNextComparison, null)?.Invoke();
            return (x & 255) == (y & 255);
        }

        public int GetHashCode(int obj) => hash;
    }

    private sealed class SplitComparer : IEqualityComparer<int>
    {
        internal Action? BeforeComparison;

        public bool Equals(int x, int y)
        {
            Interlocked.Exchange(ref BeforeComparison, null)?.Invoke();
            return x == y;
        }

        public int GetHashCode(int key) => key < 0 ? 0 : key;
    }
}
