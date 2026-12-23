using System.Runtime.CompilerServices;
using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class BulkParentChainTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    public async Task MixedKeyTypesUseOnlyTheirOwnComparerAndRestoreTheParent(
        CancellationToken cancellationToken
    )
    {
        await using var outer = CreateEngine<int, int>();
        await using var inner = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambient = LoadChainContext.Current;
        int result = await outer
            .GetAsync(7, LoadParent, cancellationToken)
            .AsTask()
            .WaitAsync(Watchdog, cancellationToken);
        result.Should().Be(2);
        LoadChainContext.Current.Should().BeSameAs(ambient);
        outer.AssertInvariants();
        inner.AssertInvariants();
        return;

        async Task<int> LoadParent(int key, CancellationToken token)
        {
            var parent = LoadChainContext.Current;
            var values = await Load(inner, true, ["leader", "other"], LoadChildren, token);
            LoadChainContext.Current.Should().BeSameAs(parent);
            LoadChainContext.Contains(outer, key).Should().BeTrue();
            LoadChainContext.Contains(inner, "LEADER").Should().BeFalse();
            return values.Count;
        }

        async Task<IReadOnlyDictionary<string, string>> LoadChildren(
            IReadOnlyCollection<string> keys,
            CancellationToken _
        )
        {
            await Task.Yield();
            LoadChainContext.Contains(inner, "OTHER").Should().BeTrue();
            LoadChainContext.Contains(outer, 7).Should().BeTrue();
            LoadChainContext.Contains(outer, 8).Should().BeFalse();
            var ids = BulkKeyIndex<int>.FromDistinct([8, 7], outer.Comparer);
            LoadChainContext.Overlaps(outer, ids, LoadChainContext.Current).Should().BeTrue();
            return keys.ToDictionary(static key => key, static key => key);
        }
    }

    [Test]
    public void CapturedContextPreservesComparerSemanticsAfterTheGroupIndexIsCollected()
    {
        using var engine = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);
        var (context, index) = CaptureBulkContext(engine);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        index.IsAlive.Should().BeFalse();
        LoadChainContext.Contains(engine, "SIBLING", context).Should().BeTrue();
        LoadChainContext.Contains(engine, "PARENT", context).Should().BeTrue();
        LoadChainContext.Contains(engine, "other", context).Should().BeFalse();
        var requested = BulkKeyIndex<string>.FromDistinct(["SIBLING"], engine.Comparer);
        LoadChainContext.Overlaps(engine, requested, context).Should().BeTrue();
        requested = BulkKeyIndex<string>.FromDistinct(["PARENT"], engine.Comparer);
        LoadChainContext.Overlaps(engine, requested, context).Should().BeTrue();
        requested = BulkKeyIndex<string>.FromDistinct(["other"], engine.Comparer);
        LoadChainContext.Overlaps(engine, requested, context).Should().BeFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (LoadChainContext.Node Context, WeakReference Index) CaptureBulkContext(
        CacheEngine<string, string> engine
    )
    {
        var owner = engine.LoadChainIdentity;
        string[] keys = ["first", "sibling"];
        var index = BulkKeyIndex<string>.FromDistinct(keys, engine.Comparer);
        var parent = new LoadChainContext.SingleNode<string>(owner, "parent", null);
        var context = new LoadChainContext.BulkNode<string>(owner, keys, index, parent);
        LoadChainContext.Contains(engine, "SIBLING", context).Should().BeTrue();
        return (context, new WeakReference(index));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NestedSiblingGetStillDetectsBulkReentrancy(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);

        Task<IReadOnlyDictionary<string, string>> operation = Load(
            engine,
            asynchronous,
            ["owner", "sibling", "SIBLING", "tail"],
            Loader,
            cancellationToken
        );
        await FluentActions
            .Awaiting(() => operation.WaitAsync(Watchdog, cancellationToken))
            .Should()
            .ThrowExactlyAsync<LoadingCacheReentrancyException>();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
        return;

        async Task<IReadOnlyDictionary<string, string>> Loader(
            IReadOnlyCollection<string> keys,
            CancellationToken token
        )
        {
            keys.Should().Equal("owner", "sibling", "tail");
            await Task.Yield();
            await Task.Run(
                async () =>
                {
                    // Check before joining a pending flight, so a broken chain cannot hang.
                    // Keep the captured engine identity: the load awaits this nested task before async cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    LoadChainContext.Contains(engine, "SIBLING").Should().BeTrue();
                    if (asynchronous)
                    {
                        // Keep the captured engine: the load awaits this nested task before async cleanup.
                        // ReSharper disable once AccessToDisposedClosure
                        await engine.GetAsync(
                            "SIBLING",
                            static (key, _) => Task.FromResult(key),
                            token
                        );
                    }
                    else
                    {
                        // Keep the captured engine: the load awaits this nested task before async cleanup.
                        // ReSharper disable once AccessToDisposedClosure
                        engine.GetOrAdd("SIBLING", static key => key, token);
                    }
                },
                token
            );
            return keys.ToDictionary(static key => key, static key => key);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BulkRequestStillDetectsAnAncestorKey(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);
        int bulkCalls = 0;

        Task<string> operation = Task.Run(
            async () =>
                asynchronous
                    // Keep this engine capture: the load task is awaited before async scope cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    ? await engine.GetAsync("ancestor", OuterLoader, cancellationToken)
                    // Keep this engine capture: the load task is awaited before async scope cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    : engine.GetOrAdd(
                        "ancestor",
                        key => OuterLoader(key, cancellationToken).GetAwaiter().GetResult(),
                        cancellationToken
                    ),
            cancellationToken
        );
        await FluentActions
            .Awaiting(() => operation.WaitAsync(Watchdog, cancellationToken))
            .Should()
            .ThrowExactlyAsync<LoadingCacheReentrancyException>();
        bulkCalls.Should().Be(0);
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
        return;

        async Task<string> OuterLoader(string key, CancellationToken token)
        {
            await Task.Yield();
            await Load(
                // Keep the outer engine capture: the loader is awaited before async scope cleanup.
                // ReSharper disable once AccessToDisposedClosure
                engine,
                asynchronous,
                ["left", "ANCESTOR", "right"],
                (keys, _) =>
                {
                    bulkCalls++;
                    return Task.FromResult<IReadOnlyDictionary<string, string>>(
                        keys.ToDictionary(static key => key, static key => key)
                    );
                },
                token
            );
            return key;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LargeBulkRetainsEveryValueAndOwnedKeyInTheChain(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<int, int>();
        int[] requested = [.. Enumerable.Range(0, 4096)];
        var expected = requested.ToDictionary(static key => key, static key => key * 10);
        int bulkCalls = 0;

        IReadOnlyDictionary<int, int> result = await Load(
                engine,
                asynchronous,
                requested,
                Loader,
                cancellationToken
            )
            .WaitAsync(Watchdog, cancellationToken);
        result.Should().Equal(expected);
        bulkCalls.Should().Be(1);
        engine.EstimatedCount.Should().Be(4096);
        IReadOnlyDictionary<int, int> cached = await Load(
                engine,
                asynchronous,
                requested,
                Loader,
                cancellationToken
            )
            .WaitAsync(Watchdog, cancellationToken);
        cached.Should().Equal(expected);
        bulkCalls.Should().Be(1);
        engine.AssertInvariants();
        return;

        async Task<IReadOnlyDictionary<int, int>> Loader(
            IReadOnlyCollection<int> keys,
            CancellationToken token
        )
        {
            keys.Should().Equal(requested);
            bulkCalls++;
            await Task.Yield();
            // Keep the engine identity: both calls await this loader before async scope cleanup.
            // ReSharper disable once AccessToDisposedClosure
            LoadChainContext.Contains(engine, 1).Should().BeTrue();
            // Keep the engine identity: both calls await this loader before async scope cleanup.
            // ReSharper disable once AccessToDisposedClosure
            LoadChainContext.Contains(engine, 2048).Should().BeTrue();
            // Keep the engine identity: both calls await this loader before async scope cleanup.
            // ReSharper disable once AccessToDisposedClosure
            LoadChainContext.Contains(engine, 4095).Should().BeTrue();
            token.ThrowIfCancellationRequested();
            return expected;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NestedBulkChecksIndexedSiblingsAndRetainsOuterKeys(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        const int count = 1024;
        var comparer = new CountingComparer();
        await using var engine = CreateEngine<int, int>(comparer);
        int[] parents = [.. Enumerable.Range(0, count)];
        int[] children = [.. Enumerable.Range(count, count)];
        foreach (int key in children)
        {
            if ((key & 1) == 0)
                engine.Put(key, key * 2);
        }

        int calls = 0;
        var result = await Load(engine, asynchronous, parents, LoadParents, cancellationToken)
            .WaitAsync(Watchdog, cancellationToken);
        result.Keys.Should().Equal(parents);
        result.Values.Should().Equal(children.Select(key => key * 2));
        calls.Should().Be(1);
        engine.EstimatedCount.Should().Be(2 * count);
        engine.AssertInvariants();
        return;

        async Task<IReadOnlyDictionary<int, int>> LoadParents(
            IReadOnlyCollection<int> keys,
            CancellationToken token
        )
        {
            await Task.Yield();
            long before = comparer.Comparisons;
            var nested = await Load(engine, asynchronous, children, LoadChildren, token);
            // Count actual comparisons instead of assuming a particular scheduling speed.
            (comparer.Comparisons - before).Should().BeLessThan(64L * count);
            nested.Keys.Should().Equal(children);
            LoadChainContext.Contains(engine, count - 1).Should().BeTrue();
            LoadChainContext.Contains(engine, count + 1).Should().BeFalse();
            return keys.ToDictionary(key => key, key => nested[count + key]);
        }

        async Task<IReadOnlyDictionary<int, int>> LoadChildren(
            IReadOnlyCollection<int> keys,
            CancellationToken token
        )
        {
            calls++;
            keys.Should().Equal(children.Where(key => (key & 1) != 0));
            await Task.Yield();
            LoadChainContext.Contains(engine, 0).Should().BeTrue();
            LoadChainContext.Contains(engine, count - 1).Should().BeTrue();
            LoadChainContext.Contains(engine, 2 * count - 1).Should().BeTrue();
            LoadChainContext.Contains(engine, count).Should().BeFalse();
            await FluentActions
                .Awaiting(() =>
                    Load(engine, asynchronous, [2 * count, count - 1], LoadChildren, token)
                )
                .Should()
                .ThrowExactlyAsync<LoadingCacheReentrancyException>();
            return keys.ToDictionary(key => key, key => key * 2);
        }
    }

    private sealed class CountingComparer : IEqualityComparer<int>
    {
        private long _comparisons;
        internal long Comparisons => Volatile.Read(ref _comparisons);

        public bool Equals(int x, int y)
        {
            Interlocked.Increment(ref _comparisons);
            return x == y;
        }

        public int GetHashCode(int obj) => obj;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ArraySnapshotGrowsOnDistinctKeysAndRetainsOnlyTheFirstSpelling(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] expected = [.. Enumerable.Range(0, 4_103).Select(static i => $"Key{i}")];
        string[] requested =
        [
            .. expected.Take(1025),
            .. expected.Take(1025).Select(static s => s.ToUpperInvariant()),
            .. expected.Skip(1025),
            "key4097",
            "KEY4102",
        ];
        var result = await Load(engine, asynchronous, requested, LoadDistinct, cancellationToken)
            .WaitAsync(Watchdog, cancellationToken);
        result.Keys.Should().Equal(expected);
        result["KEY4102"].Should().Be("Key4102");
        engine.EstimatedCount.Should().Be(expected.Length);
        engine.AssertInvariants();
        return;

        Task<IReadOnlyDictionary<string, string>> LoadDistinct(
            IReadOnlyCollection<string> keys,
            CancellationToken token
        )
        {
            token.ThrowIfCancellationRequested();
            Array.Fill(requested, "changed");
            keys.Should().Equal(expected);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(
                keys.ToDictionary(static k => k)
            );
        }
    }

    private static CacheEngine<TKey, TValue> CreateEngine<TKey, TValue>(
        IEqualityComparer<TKey>? comparer = null
    )
        where TKey : notnull
        where TValue : notnull =>
        new(
            new CacheEngineOptions<TKey, TValue>
            {
                SupportsBulkLoading = true,
                MaximumSize = 8192,
                MaxConcurrentLoads = 4,
                MaxPendingLoadKeys = 8192,
                MaximumBulkKeys = 8192,
                Comparer = comparer,
            }
        );

    private static Task<IReadOnlyDictionary<TKey, TValue>> Load<TKey, TValue>(
        CacheEngine<TKey, TValue> engine,
        bool asynchronous,
        IEnumerable<TKey> keys,
        Func<
            IReadOnlyCollection<TKey>,
            CancellationToken,
            Task<IReadOnlyDictionary<TKey, TValue>>
        > loader,
        CancellationToken cancellationToken
    )
        where TKey : notnull
        where TValue : notnull =>
        asynchronous
            ? engine
                .GetAllAsync(
                    static (_, _) => throw new InvalidOperationException("Unexpected single load."),
                    null,
                    loader,
                    keys,
                    cancellationToken
                )
                .AsTask()
            : Task.Run(
                () =>
                    engine.GetAll(
                        keys,
                        static _ => throw new InvalidOperationException("Unexpected single load."),
                        null,
                        requested => loader(requested, cancellationToken).GetAwaiter().GetResult()
                    ),
                cancellationToken
            );
}
