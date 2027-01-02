using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

/// <summary>Checks selected live-root boundaries without relying on allocation counts.</summary>
public sealed class EngineRetentionTests
{
    [Test]
    public void LongLivedCallerTokenDoesNotRetainACompletedLoad()
    {
        using var caller = new CancellationTokenSource();
        var released = FinishWithLiveToken(caller.Token);
        CollectTargets([released]);
        released.IsAlive.Should().BeFalse();
        GC.KeepAlive(caller);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FinishWithLiveToken(CancellationToken token)
    {
        var flight = new LoadCompletion<Payload>();
        var first = flight.WaitAsync(token);
        var second = flight.WaitAsync(token);
        var value = new Payload();
        flight.SetResult(value);
        first.IsCompletedSuccessfully.Should().BeTrue();
        second.IsCompletedSuccessfully.Should().BeTrue();
        return new WeakReference(value);
    }

    [Test]
    [Arguments("load")]
    [Arguments("refresh")]
    [Arguments("bulk")]
    [Arguments("mixed")]
    public async Task OutstandingLoaderDoesNotRetainUnrelatedResidents(string operation)
    {
        var gate = new TaskCompletionSource<Payload>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var (engine, residents, request, pending) = AbandonWhileLoading(operation, gate.Task);
        var result = new Payload();
        try
        {
            pending.IsCompleted.Should().BeFalse();
            CollectTargets([engine, request, .. residents]);
            engine.IsAlive.Should().BeFalse();
            residents.Count(reference => reference.IsAlive).Should().Be(0);
            request.IsAlive.Should().BeFalse();
        }
        finally
        {
            gate.TrySetResult(result);
        }
        (await pending.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeSameAs(result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        WeakReference Engine,
        WeakReference[] Residents,
        WeakReference Request,
        Task<Payload> Pending
    ) AbandonWhileLoading(string operation, Task<Payload> gate)
    {
        // Force the pending placeholder to point at a populated bucket. No
        // Clear or Dispose runs before the engine becomes unreachable.
        var builder = CacheBuilder
            .Create<int, Payload>(128)
            .Comparer(EqualityComparer<int>.Create(static (x, y) => x == y, static _ => 0))
            .MaximumBulkKeys(8);
        if (operation == "mixed")
            builder.ExpireAfterWrite(TimeSpan.FromHours(1));
        var engine = builder.CreateEngine(
            hasFixedLoader: true,
            isAsync: true,
            supportsBulkLoading: operation is "bulk" or "mixed"
        );
        engine.Put(0, new Payload());
        var residents = new WeakReference[64];
        for (int i = 0; i < residents.Length; i++)
        {
            var value = new Payload();
            residents[i] = new WeakReference(value);
            engine.Put(i + 1, value);
        }
        engine.CleanUp();
        var request = new Payload();
        Task<Payload> Invoke()
        {
            GC.KeepAlive(request);
            return gate;
        }
        Task<Payload> pending = operation switch
        {
            "load" => engine.GetAsync(-1, (_, _) => Invoke()).AsTask(),
            "refresh" => engine
                .RefreshAsync(
                    0,
                    static (_, _) => throw new InvalidOperationException(),
                    (_, _, _) => Invoke()
                )
                .AsTask(),
            "bulk" or "mixed" => SelectFirst(
                engine.GetAllAsync(
                    static (_, _) => throw new InvalidOperationException(),
                    null,
                    (_, _) => Reply(Invoke()),
                    operation == "mixed" ? [0, -1, -2] : [-1, -2],
                    CancellationToken.None
                )
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        return (new WeakReference(engine), residents, new WeakReference(request), pending);

        static async Task<IReadOnlyDictionary<int, Payload>> Reply(Task<Payload> task) =>
            new Dictionary<int, Payload> { [-1] = await task, [-2] = new Payload() };

        static async Task<Payload> SelectFirst(
            ValueTask<IReadOnlyDictionary<int, Payload>> group
        ) => (await group)[-1];
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SuspendedBackendReleasesTheManualFactory(bool weighted)
    {
        var gate = new TaskCompletionSource<Payload>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cache = (
            weighted
                ? CacheBuilder.CreateWeighted<int, Payload>(4, 4, static (_, _) => 1)
                : CacheBuilder.Create<int, Payload>(4)
        ).BuildAsync();
        var (request, pending) = StartManualLoad(cache, gate.Task);
        var value = new Payload();
        try
        {
            pending.IsCompleted.Should().BeFalse();
            CollectTargets([request]);
            request.IsAlive.Should().BeFalse();
            cache.ReservedLoadCount.Should().Be(1);
        }
        finally
        {
            gate.TrySetResult(value);
        }
        (await pending.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeSameAs(value);
        cache.TryGetTask(1, out var resident).Should().BeTrue();
        resident.Should().BeSameAs(pending);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Request, Task<Payload> Pending) StartManualLoad(
        IAsyncCache<int, Payload> cache,
        Task<Payload> backend
    )
    {
        var request = new Payload();
        var pending = cache
            .GetOrAddAsync(1, (_, _) =>
            {
                GC.KeepAlive(request);
                return backend;
            })
            .AsTask();
        return (new WeakReference(request), pending);
    }

    [Test]
    public async Task AQuietCacheReleasesTheCompletedBackendAndItsKey()
    {
        await using var cache = CacheBuilder.Create<Payload, Payload>(16).BuildAsync();
        var (pending, references) = RetireBeforeCompletion(cache);
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
        cache.CleanUp();
        cache.ReservedLoadCount.Should().Be(0);
        CollectTargets(references);
        references.Should().OnlyContain(reference => !reference.IsAlive);
        GC.KeepAlive(cache);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Task<Payload> Pending, WeakReference[] References) RetireBeforeCompletion(
        IAsyncCache<Payload, Payload> cache
    )
    {
        var gate = new TaskCompletionSource<Payload>();
        var key = new Payload();
        var pending = cache.GetOrAddAsync(key, (_, _) => gate.Task).AsTask();
        cache.Clear();
        gate.SetResult(new Payload());
        return (pending, [new WeakReference(gate.Task), new WeakReference(key)]);
    }

    [Test]
    public async Task ReentrantPublicationKeepsEachBackendWithItsOwnWaiters()
    {
        var gates = Enumerable
            .Range(0, 3)
            .Select(_ => new TaskCompletionSource<Payload>())
            .ToArray();
        IAsyncLoadingCache<int, Payload>? owner = null;
        Task<Payload>? nested = null;
        await using var cache = CacheBuilder
            .CreateWeighted<int, Payload>(8, 8, (key, _) =>
            {
                if (key == 1)
                    nested = owner!.GetAsync(2).AsTask();
                return 1;
            })
            .Comparer(EqualityComparer<int>.Create(static (x, y) => x == y, static _ => 0))
            .BuildAsyncLoading((key, _) => gates[key].Task);
        owner = cache;
        var oldest = cache.GetAsync(0).AsTask();
        var first = cache.GetAsync(1).AsTask();
        var result = new Payload();
        gates[1].SetResult(result);
        (await first.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeSameAs(result);
        nested.Should().NotBeNull();
        nested!.IsCompleted.Should().BeFalse();
        var joined = cache.GetAsync(2).AsTask();
        var last = new Payload();
        gates[2].SetResult(last);
        (await nested.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeSameAs(last);
        (await joined).Should().BeSameAs(last);
        oldest.IsCompleted.Should().BeFalse();
        gates[0].SetCanceled();
        await FluentActions
            .Awaiting(() => oldest)
            .Should()
            .ThrowAsync<OperationCanceledException>();
        cache.ReservedLoadCount.Should().Be(0);
    }

    [Test]
    public async Task PendingBackendAndCapturedLoadChainDoNotKeepTheirCacheAlive()
    {
        var loader = new CapturedLoad();
        (WeakReference cache, WeakReference engine, Task<Payload> pending) = StartDetachedLoad(
            loader
        );
        try
        {
            loader.Context.Should().NotBeNull();
            pending.IsCompleted.Should().BeFalse();
            CollectTargets([cache, engine]);
            cache.IsAlive.Should().BeFalse();
            engine.IsAlive.Should().BeFalse();
        }
        finally
        {
            loader.Completion.TrySetResult(new Payload());
            if (cache.Target is IAsyncLoadingCache<int, Payload> retained)
            {
                await retained.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        (await pending.WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
        GC.KeepAlive(loader.Context);
    }

    [Test]
    public async Task ADisposedDeadlineDoesNotLetAPendingBackendRetainTheEngine()
    {
        await using var cancellation = new BlockingTestHook(TimeSpan.FromSeconds(10));
        var loader = new CapturedLoad { Cancellation = cancellation };
        (WeakReference engine, Task<Payload> pending) = DisposeWithDeadline(loader);
        try
        {
            await FluentActions
                .Awaiting(() => pending)
                .Should()
                .ThrowExactlyAsync<ObjectDisposedException>();
            // The loader and its cancellation callback are both outstanding.
            // Shutdown must observe their completion without holding the cache.
            await cancellation.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            CollectTargets([engine]);
            engine.IsAlive.Should().BeFalse();
            cancellation.Returned.IsCompleted.Should().BeFalse();
        }
        finally
        {
            cancellation.Release();
            loader.Completion.TrySetResult(new Payload());
        }
        await cancellation.Returned.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.TimedOut.Should().BeFalse();
        GC.KeepAlive(loader.Context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Engine, Task<Payload> Pending) DisposeWithDeadline(
        CapturedLoad loader
    )
    {
        using var engine = new CacheEngine<int, Payload>(
            new CacheEngineOptions<int, Payload>
            {
                MaximumSize = 4,
                MaxConcurrentLoads = 1,
                LoadTimeout = TimeSpan.FromHours(1),
            }
        );
        Task<Payload> pending = engine.GetAsync(1, loader.Load).AsTask();
        return (new WeakReference(engine), pending);
    }

    /// <summary>A retired load must not keep unrelated values from its old epoch alive.</summary>
    [Test]
    public async Task RetiredLoadDoesNotRetainOtherValuesFromClearedEpoch()
    {
        var release = new TaskCompletionSource<Payload>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using IAsyncLoadingCache<int, Payload> cache = CacheBuilder
            .Create<int, Payload>(64)
            .MaxConcurrentLoads(1)
            .BuildAsyncLoading((_, _) => release.Task);
        Task<Payload> oldWaiter = cache.GetAsync(0).AsTask();
        WeakReference[] retiredValues = PopulateAndClear(cache);
        try
        {
            oldWaiter.IsCompleted.Should().BeFalse();
            CollectTargets(retiredValues);
            retiredValues.Should().OnlyContain(reference => !reference.IsAlive);
            cache.EstimatedCount.Should().Be(0);
        }
        finally
        {
            release.TrySetResult(new Payload());
            await oldWaiter.WaitAsync(TimeSpan.FromSeconds(10));
        }

        cache.EstimatedCount.Should().Be(0);
        GC.KeepAlive(cache);
    }

    [Test]
    [Arguments("invalidate")]
    [Arguments("clear")]
    [Arguments("replace")]
    [Arguments("timeout")]
    public async Task RevokedRefreshReleasesPreviousValueWhileTheBackendStillOwnsItsPermit(
        string operation
    )
    {
        var clock = new FakeTimeProvider();
        var backend = new TaskCompletionSource<Payload>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var builder = CacheBuilder.Create<int, Payload>(16).MaxConcurrentLoads(1);
        if (operation == "timeout")
            builder.TimeProvider(clock).LoadTimeout(TimeSpan.FromSeconds(1));
        await using var cache = builder.BuildAsyncLoading((_, _) => backend.Task);
        var (previous, pending) = StartRefresh(cache);
        var replacement = new Payload();
        try
        {
            if (operation == "timeout")
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                await FluentActions
                    .Awaiting(() => pending.WaitAsync(TimeSpan.FromSeconds(10)))
                    .Should()
                    .ThrowExactlyAsync<TimeoutException>();
                pending.IsFaulted.Should().BeTrue();
            }
            if (operation == "clear")
                cache.Clear();
            else if (operation == "replace")
                cache.Put(1, replacement);
            else
                cache.Invalidate(1).Should().BeTrue();
            cache.CleanUp();
            CollectTargets([previous]);
            previous.IsAlive.Should().BeFalse();
            cache.ReservedLoadCount.Should().Be(1);
        }
        finally
        {
            backend.TrySetResult(new Payload());
            if (operation != "timeout")
                await pending.WaitAsync(TimeSpan.FromSeconds(10));
        }
        cache.TryGet(1, out var current).Should().Be(operation == "replace");
        if (operation == "replace")
            current.Should().BeSameAs(replacement);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Value, Task<Payload> Pending) StartRefresh(
        IAsyncLoadingCache<int, Payload> cache
    )
    {
        var value = new Payload();
        cache.Put(1, value);
        return (new WeakReference(value), cache.RefreshAsync(1).AsTask());
    }

    [Test]
    [Arguments("none")]
    [Arguments("write")]
    [Arguments("access")]
    [Arguments("variable")]
    public async Task RetiredRefreshDoesNotRetainUnrelatedPolicyValues(string expiration)
    {
        var release = new TaskCompletionSource<Payload>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int calls = 0;
        CacheBuilder<int, Payload> builder = CacheBuilder
            .Create<int, Payload>(64)
            .MaxConcurrentLoads(1);
        switch (expiration)
        {
            case "write":
                builder.ExpireAfterWrite(TimeSpan.FromHours(1));
                break;
            case "access":
                builder.ExpireAfterAccess(TimeSpan.FromHours(1));
                break;
            case "variable":
                builder.ExpireAfter(new RetentionExpiry());
                break;
        }
        await using IAsyncLoadingCache<int, Payload> cache = builder.BuildAsyncLoading(
            (_, _) =>
                Interlocked.Increment(ref calls) == 1
                    ? Task.FromResult(new Payload())
                    : release.Task
        );
        _ = await cache.GetAsync(0);
        Task<Payload> refresh = cache.RefreshAsync(0).AsTask();
        WeakReference[] retiredValues = PopulateAndClear(cache);
        try
        {
            refresh.IsCompleted.Should().BeFalse();
            CollectTargets(retiredValues);
            retiredValues.Should().OnlyContain(reference => !reference.IsAlive);
        }
        finally
        {
            release.TrySetResult(new Payload());
            await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        }

        cache.EstimatedCount.Should().Be(0);
        GC.KeepAlive(cache);
    }

    [Test]
    public void CompletedEvictionBatchesDoNotRetainValues()
    {
        int delivered = 0;
        using var cache = CacheBuilder
            .Create<int, Payload>(1024)
            .EvictionListener(_ => delivered++)
            .Build();
        var values = ShrinkAndClear(cache);
        delivered.Should().Be(1023);
        CollectTargets(values);
        values.Should().OnlyContain(reference => !reference.IsAlive);
        GC.KeepAlive(cache);
    }

    [Test]
    public async Task BufferedShrinkPreservesOrderAndReleasesBothKindsOfNotifications()
    {
        // Exceed the limit on held identities in a single synchronous delivery.
        const int capacity = 8_192;
        var selected = new List<int>();
        var delivered = new List<int>();
        var values = new List<WeakReference>();
        var watchdog = TimeSpan.FromSeconds(10);
        await using var held = new BlockingTestHook(watchdog);
        using var cache = new CacheEngine<int, Payload>(
            new CacheEngineOptions<int, Payload>
            {
                MaximumSize = capacity,
                SupportsBulkLoading = false,
                EvictionListener = notice =>
                {
                    delivered.Add(notice.Key);
                    values.Add(new WeakReference(notice.Value));
                },
                TestHooks = new LoadingCacheTestHooks
                {
                    SpareCapacity = 0,
                    WritePacingClock = new WriteMaintenanceBackstopTests.TrackingClock(),
                    BeforePolicyMaintenance = held.Invoke,
                    BeforeVictimRetirement = key => selected.Add((int)key),
                },
            }
        );
        // Put once on each stripe while maintenance holds the policy lock.
        var maintenance = Task.Run(cache.CleanUp);
        try
        {
            await held.Entered.WaitAsync(watchdog);
            FillRange(cache, 0, 16);
        }
        finally
        {
            held.Release();
            await maintenance.WaitAsync(watchdog);
        }
        held.TimedOut.Should().BeFalse();
        FillAndShrink(cache, capacity);
        delivered.Should().HaveCount(capacity - 1).And.Equal(selected);
        var references = values.ToArray();
        CollectTargets(references);
        references.Should().OnlyContain(reference => !reference.IsAlive);
        GC.KeepAlive(cache);
    }

    // If maintenance has already completed, the await above can continue on
    // the same stack. Keep the last payload out of that frame during collection.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillRange(CacheEngine<int, Payload> cache, int start, int end)
    {
        for (int key = start; key < end; key++)
            cache.Put(key, new Payload());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillAndShrink(CacheEngine<int, Payload> cache, int capacity)
    {
        FillRange(cache, 16, capacity);
        cache.CleanUp();
        cache.Policy.Eviction!.SetMaximum(1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ShrinkAndClear(ICache<int, Payload> cache)
    {
        var values = new WeakReference[1024];
        for (int key = 0; key < values.Length; key++)
        {
            var value = new Payload();
            cache.Put(key, value);
            values[key] = new WeakReference(value);
        }
        cache.Policy.Eviction!.SetMaximum(1);
        cache.Clear();
        return values;
    }

    /// <summary>Explicit removal releases both mapping and policy references to old values.</summary>
    [Test]
    public void RepeatedReplacementAndCleanupDoNotRetainHistoricalValues()
    {
        using ICache<int, Payload> cache = CacheBuilder
            .Create<int, Payload>(8)
            .MaxConcurrentLoads(1)
            .Build();
        WeakReference[] retiredValues = ReplaceAndInvalidate(cache);
        cache.CleanUp();
        CollectTargets(retiredValues);
        retiredValues.Should().OnlyContain(reference => !reference.IsAlive);
        cache.EstimatedCount.Should().Be(0);
        ((Cache<int, Payload>)cache).AssertInvariants();
        GC.KeepAlive(cache);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] PopulateAndClear(IAsyncLoadingCache<int, Payload> cache)
    {
        var references = new WeakReference[32];
        for (int index = 0; index < references.Length; index++)
        {
            var value = new Payload();
            references[index] = new WeakReference(value);
            cache.Put(index + 1, value);
        }

        cache.Clear();
        return references;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ReplaceAndInvalidate(ICache<int, Payload> cache)
    {
        var references = new WeakReference[256];
        for (int index = 0; index < references.Length; index++)
        {
            var value = new Payload();
            references[index] = new WeakReference(value);
            cache.Put(index % 8, value);
        }

        cache.Clear();
        return references;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void TinyCachesDoNotKeepAJournalOfSpareEntries(bool weighted)
    {
        const int limit = 127;
        var identities = new HashSet<PolicyEntry>(ReferenceEqualityComparer.Instance);
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = weighted ? null : limit,
                MaximumWeight = weighted ? 10_000 : null,
                MaximumResidentCount = weighted ? limit : null,
                Weigher = weighted ? static (_, _) => 1 : null,
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeEntryPublicationCommit = e => identities.Add((PolicyEntry)e),
                },
            }
        );
        for (int i = 0; i < 4 * limit; i++)
            engine.Put(i, i);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(limit);
        identities.Should().HaveCount(4 * limit);
        identities.Should().OnlyContain(entry => entry.Generation == 0);
        engine.AssertInvariants();
    }

    [Test]
    public void AQuietStripeHoldingASpareReleasesBothPayloads()
    {
        PolicyEntry? first = null;
        using var engine = new CacheEngine<Payload, Payload>(
            new CacheEngineOptions<Payload, Payload>
            {
                MaximumSize = 1,
                TestHooks = new LoadingCacheTestHooks
                {
                    SpareCapacity = 1,
                    BeforeEntryPublicationCommit = e => first ??= (PolicyEntry)e,
                },
            }
        );
        var weak = EvictPayload(engine);
        first!.Generation.Should().BeNegative();
        CollectTargets(weak);
        weak.Should().OnlyContain(reference => !reference.IsAlive);
        GC.KeepAlive(engine);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] EvictPayload(CacheEngine<Payload, Payload> engine)
    {
        var key = new Payload();
        var value = new Payload();
        engine.Put(key, value);
        engine.Put(new Payload(), new Payload());
        engine.CleanUp();
        return [new WeakReference(key), new WeakReference(value)];
    }

    private static void CollectTargets(WeakReference[] references)
    {
        // NoInlining factories keep temporary local roots outside this frame.
        // This is evidence for these specific graphs, not a full leak proof.
        for (
            int attempt = 0;
            attempt < 8 && references.Any(reference => reference.IsAlive);
            attempt++
        )
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        WeakReference Cache,
        WeakReference Engine,
        Task<Payload> Pending
    ) StartDetachedLoad(CapturedLoad loader)
    {
        IAsyncLoadingCache<int, Payload> cache = CacheBuilder
            .Create<int, Payload>(4)
            .BuildAsyncLoading(loader.Load);
        var engine = ((AsyncLoadingCache<int, Payload>)cache).Engine;
        Task<Payload> pending = cache.GetAsync(1).AsTask();
        return (new WeakReference(cache), new WeakReference(engine), pending);
    }

    [Test]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(false, true, true)]
    [Arguments(false, false, false)]
    [Arguments(false, false, true)]
    public async Task DetachedBulkBackendReleasesOwnerAndStillResolvesJoinedKeys(
        bool dispose,
        bool cancel,
        bool fail
    )
    {
        var loader = new CapturedBatch();
        var (engine, aggregate, single) = StartDetachedBatch(loader, dispose, cancel);
        try
        {
            if (dispose)
                await FluentActions
                    .Awaiting(() => aggregate)
                    .Should()
                    .ThrowExactlyAsync<ObjectDisposedException>();
            else if (cancel)
                await FluentActions
                    .Awaiting(() => aggregate)
                    .Should()
                    .ThrowAsync<OperationCanceledException>();
            else
                aggregate.IsCompleted.Should().BeFalse();

            CollectTargets([engine]);
            engine.IsAlive.Should().BeFalse();
            single.IsCompleted.Should().Be(dispose);
        }
        finally
        {
            if (fail)
                loader.Completion.TrySetException(new InvalidOperationException("batch failed"));
            else
                loader.Completion.TrySetResult(new Dictionary<int, int> { [1] = 101, [2] = 202 });
        }

        if (dispose)
            await FluentActions
                .Awaiting(() => single)
                .Should()
                .ThrowExactlyAsync<ObjectDisposedException>();
        else if (fail)
            await FluentActions
                .Awaiting(() => single.WaitAsync(TimeSpan.FromSeconds(10)))
                .Should()
                .ThrowExactlyAsync<InvalidOperationException>()
                .WithMessage("batch failed");
        else
            (await single.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(202);
        if (!cancel && !dispose)
        {
            if (fail)
                await FluentActions
                    .Awaiting(() => aggregate.WaitAsync(TimeSpan.FromSeconds(10)))
                    .Should()
                    .ThrowExactlyAsync<InvalidOperationException>()
                    .WithMessage("batch failed");
            else
                (await aggregate.WaitAsync(TimeSpan.FromSeconds(10)))[1].Should().Be(101);
        }
        GC.KeepAlive(loader.Context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        WeakReference Engine,
        Task<IReadOnlyDictionary<int, int>> Aggregate,
        Task<int> Single
    ) StartDetachedBatch(CapturedBatch loader, bool dispose, bool cancel)
    {
        using var caller = new CancellationTokenSource();
        var engine = CacheBuilder
            .Create<int, int>(16)
            .MaxPendingLoadKeys(8)
            .MaximumBulkKeys(8)
            .CreateEngine(hasFixedLoader: true, isAsync: true);
        var aggregate = engine
            .GetAllAsync(
                static (_, _) => throw new InvalidOperationException(),
                null,
                loader.Load,
                [1, 2],
                caller.Token
            )
            .AsTask();
        Task<int> single = engine
            .GetAsync(2, static (_, _) => throw new InvalidOperationException())
            .AsTask();
        if (dispose)
            engine.Dispose();
        else if (cancel)
            caller.Cancel();
        return (new WeakReference(engine), aggregate, single);
    }

    private sealed class CapturedBatch
    {
        internal readonly TaskCompletionSource<IReadOnlyDictionary<int, int>> Completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        internal ExecutionContext? Context;

        internal Task<IReadOnlyDictionary<int, int>> Load(
            IReadOnlyCollection<int> keys,
            CancellationToken cancellationToken
        )
        {
            Context = ExecutionContext.Capture();
            return Completion.Task;
        }
    }

    private sealed class CapturedLoad
    {
        internal readonly TaskCompletionSource<Payload> Completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        internal ExecutionContext? Context;
        internal BlockingTestHook? Cancellation { get; init; }

        internal Task<Payload> Load(int key, CancellationToken cancellationToken)
        {
            Context = ExecutionContext.Capture();
            if (Cancellation is not null)
                cancellationToken.UnsafeRegister(
                    static callback => ((BlockingTestHook)callback!).Invoke(),
                    Cancellation
                );
            return Completion.Task;
        }
    }

    private sealed class Payload;

    private sealed class RetentionExpiry : IExpiry<int, Payload>
    {
        public TimeSpan ExpireAfterCreate(int key, Payload value, TimeSpan currentDuration) =>
            TimeSpan.FromHours(1);

        public TimeSpan ExpireAfterUpdate(int key, Payload value, TimeSpan currentDuration) =>
            TimeSpan.FromHours(1);

        public TimeSpan ExpireAfterRead(int key, Payload value, TimeSpan currentDuration) =>
            currentDuration;
    }
}
