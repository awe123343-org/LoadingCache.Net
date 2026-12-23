using System.Collections;
using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class BulkAllocationSemanticsTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ColdBatchReturnsOnlyOriginalKeysInOrderWithPrivateResults(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<string, int>(StringComparer.OrdinalIgnoreCase);
        string[] requested = ["second", "First", "SECOND"];
        var source = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["extra"] = 30,
            ["FIRST"] = 10,
            ["SECOND"] = 20,
        };
        int calls = 0;
        var results = asynchronous
            ? await engine.GetAllAsync(
                static (_, _) => throw new InvalidOperationException(),
                null,
                (keys, _) => Task.FromResult(LoadBatch(keys)),
                requested,
                cancellationToken
            )
            : engine.GetAll(
                requested,
                static _ => throw new InvalidOperationException(),
                null,
                LoadBatch
            );
        calls.Should().Be(1);
        source.Clear();
        results.Keys.Should().Equal("second", "First");
        results.Keys.First().Should().BeSameAs(requested[0]);
        results["FIRST"].Should().Be(10);
        results["second"].Should().Be(20);
        if (results is IDictionary<string, int> { IsReadOnly: false } mutable)
            mutable.Clear();
        engine.TryGet("SECOND", out int second).Should().BeTrue();
        second.Should().Be(20);
        engine.TryGet("extra", out int extra).Should().BeTrue();
        extra.Should().Be(30);
        engine.AssertInvariants();
        return;

        IReadOnlyDictionary<string, int> LoadBatch(IReadOnlyCollection<string> keys)
        {
            calls++;
            keys.Should().Equal("second", "First");
            return source;
        }
    }

    [Test]
    public async Task SyncBulkResidentTaskViewsHaveStableIdentity(
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<int, object>();
        object first = new();
        object second = new();
        engine.GetAll(
            [1, 2],
            static _ => throw new InvalidOperationException("Unexpected single load."),
            null,
            _ => new Dictionary<int, object> { [1] = first, [2] = second }
        );

        Task<object>[] views = new Task<object>[8];
        Parallel.For(0, views.Length, index =>
        {
            // Keep the captured engine: Parallel.For joins every reader before the engine scope ends.
            // ReSharper disable once AccessToDisposedClosure
            engine.TryGetTask(2, out Task<object>? task).Should().BeTrue();
            views[index] = task!;
        });
        foreach (Task<object> view in views)
        {
            view.Should().BeSameAs(views[0]);
            (await view.WaitAsync(Watchdog, cancellationToken)).Should().BeSameAs(second);
        }
        engine.TryGetTask(1, out Task<object>? firstView).Should().BeTrue();
        (await firstView!.WaitAsync(Watchdog, cancellationToken)).Should().BeSameAs(first);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BulkNonLeaderReentrancyFlowsAcrossTaskRun(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);

        Task<IReadOnlyDictionary<string, string>> operation = Task.Run(
            async () =>
                asynchronous
                    // Keep this engine capture: the load task is awaited before async scope cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    ? await engine.GetAllAsync(
                        static (key, _) => Task.FromResult(key),
                        null,
                        Loader,
                        ["a", "b"],
                        cancellationToken
                    )
                    // Keep this engine capture: the load task is awaited before async scope cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    : engine.GetAll(
                        ["a", "b"],
                        static key => key,
                        null,
                        keys => Loader(keys, cancellationToken).GetAwaiter().GetResult()
                    ),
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
            await Task.Yield();
            await Task.Run(
                async () =>
                {
                    // A broken chain must fail here before joining its own pending flight.
                    // Keep the outer engine in the loader: its Task.Run is awaited by the load before scope cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    LoadChainContext.Contains(engine, "B").Should().BeTrue();
                    if (asynchronous)
                    {
                        // Keep the outer engine in the loader: its Task.Run is awaited by the load before scope cleanup.
                        // ReSharper disable once AccessToDisposedClosure
                        await engine.GetAsync("B", static (key, _) => Task.FromResult(key), token);
                    }
                    else
                    {
                        // Keep the outer engine in the loader: its Task.Run is awaited by the load before scope cleanup.
                        // ReSharper disable once AccessToDisposedClosure
                        engine.GetOrAdd("B", static key => key, token);
                    }
                },
                token
            );
            return keys.ToDictionary(static key => key, static key => key);
        }
    }

    [Test]
    public async Task NestedBulkCachesRetainTheOuterLogicalChain(
        CancellationToken cancellationToken
    )
    {
        await using var outer = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var inner = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);
        LoadChainContext.Node? ambient = LoadChainContext.Current;

        IReadOnlyDictionary<string, string> result = await outer
            .GetAllAsync(
                static (key, _) => Task.FromResult(key),
                null,
                async (keys, token) =>
                {
                    // Keep the inner engine capture: the nested load is awaited before either engine scope ends.
                    // ReSharper disable once AccessToDisposedClosure
                    IReadOnlyDictionary<string, string> nested = await inner.GetAllAsync(
                        static (key, _) => Task.FromResult(key),
                        null,
                        InnerLoader,
                        ["b", "c"],
                        token
                    );
                    nested.Keys.Should().BeEquivalentTo("b", "c");
                    // Keep the outer engine identity: the awaited loader checks the same logical chain before cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    LoadChainContext.Contains(outer, "B").Should().BeTrue();
                    // Keep the inner engine identity: the awaited loader checks chain restoration before cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    LoadChainContext.Contains(inner, "b").Should().BeFalse();
                    return keys.ToDictionary(static key => key, static key => key);
                },
                ["a", "b"],
                cancellationToken
            )
            .AsTask()
            .WaitAsync(Watchdog, cancellationToken);
        result.Keys.Should().BeEquivalentTo("a", "b");
        LoadChainContext.Current.Should().BeSameAs(ambient);
        outer.AssertInvariants();
        inner.AssertInvariants();
        return;

        async Task<IReadOnlyDictionary<string, string>> InnerLoader(
            IReadOnlyCollection<string> keys,
            CancellationToken token
        )
        {
            await Task.Yield();
            // Keep the outer engine identity: this loader is awaited by GetAllAsync before scope cleanup.
            // ReSharper disable once AccessToDisposedClosure
            LoadChainContext.Contains(outer, "B").Should().BeTrue();
            await FluentActions
                .Awaiting(() =>
                    // Keep the outer engine capture: ThrowExactlyAsync awaits this reentrancy check before cleanup.
                    // ReSharper disable once AccessToDisposedClosure
                    outer.GetAsync("B", static (key, _) => Task.FromResult(key), token).AsTask()
                )
                .Should()
                .ThrowExactlyAsync<LoadingCacheReentrancyException>();
            return keys.ToDictionary(static key => key, static key => key);
        }
    }

    [Test]
    public void PartialBulkChainFailureRestoresTheSavedAmbientChain()
    {
        var comparer = new FailingChainComparer();
        using var engine = CreateEngine<int, int>(comparer);
        LoadChainContext.Node? previous = LoadChainContext.Current;
        var ambient = new LoadChainContext.SingleNode<int>(engine.LoadChainIdentity, 99, previous);
        int loaderCalls = 0;

        LoadChainContext.Scope scope = LoadChainContext.Enter(ambient);
        try
        {
            // Keep this capture: the assertion invokes the load synchronously before engine cleanup.
            // ReSharper disable once AccessToDisposedClosure
            Action load = () => engine.GetAll([1, 2, 3], static key => key, null, Loader);
            load.Should().ThrowExactly<ControlledEnumerationFailure>();
            comparer.AncestorFailures.Should().Be(1);
            loaderCalls.Should().Be(0);
            LoadChainContext.Current.Should().BeSameAs(ambient);
            engine.EstimatedCount.Should().Be(0);
            engine.AssertInvariants();

            comparer.Fail = false;
            engine.GetAll([1, 2, 3], static key => key, null, Loader).Should().HaveCount(3);
            loaderCalls.Should().Be(1);
            LoadChainContext.Current.Should().BeSameAs(ambient);
        }
        finally
        {
            scope.Dispose();
        }
        return;

        IReadOnlyDictionary<int, int> Loader(IReadOnlyCollection<int> keys)
        {
            loaderCalls++;
            return keys.ToDictionary(static key => key, static key => key);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReorderedOwnedKeysAndPrefetchesKeepIndependentResults(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        // Use an odd limit to exercise the last growth step of a bounded result.
        await using var engine = CreateEngine<int, int>(bulkLimit: 37);
        int[] request = [1, 21, 37, 21];
        var entries = Enumerable
            .Range(1, 37)
            .Reverse()
            .Select(key => new KeyValuePair<int, int>(key, key * 10))
            .ToArray();
        var source = new GuardedResult(entries, false);
        var result = await Load(engine, asynchronous, request, _ => source, cancellationToken)
            .WaitAsync(Watchdog, cancellationToken);
        result.Keys.Should().Equal(1, 21, 37);
        result.Values.Should().Equal(10, 210, 370);
        source.Enumerations.Should().Be(1);
        engine.EstimatedCount.Should().Be(37);
        foreach (var pair in entries)
        {
            engine.TryGet(pair.Key, out int value).Should().BeTrue();
            value.Should().Be(pair.Value);
        }
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task BulkResultsUseOneEnumerationWithoutCountMetadata(
        bool asynchronous,
        bool failMidway,
        CancellationToken cancellationToken
    )
    {
        // A large configured maximum is not a capacity hint for a two-key result.
        await using var engine = CreateEngine<int, int>(bulkLimit: int.MaxValue);
        var source = new GuardedResult(
            [new KeyValuePair<int, int>(1, 10), new KeyValuePair<int, int>(2, 20)],
            failMidway
        );
        Task<IReadOnlyDictionary<int, int>> operation = Load(
            engine,
            asynchronous,
            [1, 2],
            _ => source,
            cancellationToken
        );
        if (failMidway)
        {
            await FluentActions
                .Awaiting(() => operation.WaitAsync(Watchdog, cancellationToken))
                .Should()
                .ThrowExactlyAsync<ControlledEnumerationFailure>();
            engine.EstimatedCount.Should().Be(0);
        }
        else
        {
            (await operation.WaitAsync(Watchdog, cancellationToken))
                .Should()
                .Equal(new Dictionary<int, int> { [1] = 10, [2] = 20 });
        }
        source.Enumerations.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HitHeavyBulkOnlyOwnsItsColdSubset(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<int, int>(bulkLimit: int.MaxValue);
        for (int key = 0; key < 63; key++)
        {
            engine.Put(key, key * 10);
        }
        int calls = 0;
        IReadOnlyDictionary<int, int> result = await Load(
                engine,
                asynchronous,
                Enumerable.Range(0, 64),
                keys =>
                {
                    keys.Should().Equal(63);
                    calls++;
                    return new Dictionary<int, int> { [63] = 630 };
                },
                cancellationToken
            )
            .WaitAsync(Watchdog, cancellationToken);
        result.Should().Equal(Enumerable.Range(0, 64).ToDictionary(key => key, key => key * 10));
        calls.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ThrowingInputIsNotCountedOrLoadedTwice(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<int, int>();
        var keys = new ThrowingKeys();
        int calls = 0;
        Task<IReadOnlyDictionary<int, int>> operation = Load(
            engine,
            asynchronous,
            keys,
            _ =>
            {
                calls++;
                return new Dictionary<int, int>();
            },
            cancellationToken
        );
        await FluentActions
            .Awaiting(() => operation.WaitAsync(Watchdog, cancellationToken))
            .Should()
            .ThrowExactlyAsync<ControlledEnumerationFailure>();
        keys.Enumerations.Should().Be(1);
        calls.Should().Be(0);
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DuplicateOrOversizeOutputCannotPublishAnyKey(
        bool asynchronous,
        bool duplicate,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<int, int>(bulkLimit: 2);
        var source = new GuardedResult(
            duplicate
                ? [new KeyValuePair<int, int>(1, 10), new KeyValuePair<int, int>(1, 20)]
                :
                [
                    new KeyValuePair<int, int>(1, 10),
                    new KeyValuePair<int, int>(2, 20),
                    new KeyValuePair<int, int>(3, 30),
                ]
        );
        Task<IReadOnlyDictionary<int, int>> operation = Load(
            engine,
            asynchronous,
            [1, 2],
            _ => source,
            cancellationToken
        );
        await FluentActions
            .Awaiting(() => operation.WaitAsync(Watchdog, cancellationToken))
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>();
        engine.EstimatedCount.Should().Be(0);
        source.Enumerations.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MixedBatchJoinsAlreadyCompletedKeysInOriginalOrder(
        bool fail,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);
        engine.Put("ready", "cached");
        string[] request = ["a", "B", "ready", "A", "c", "D", "C"];
        var operation = engine
            .GetAllAsync(
                static (_, _) => throw new InvalidOperationException("Unexpected single load."),
                null,
                Load,
                request,
                cancellationToken
            )
            .AsTask();
        if (fail)
        {
            await FluentActions
                .Awaiting(() => operation.WaitAsync(Watchdog, cancellationToken))
                .Should()
                .ThrowExactlyAsync<FormatException>();
            engine.EstimatedCount.Should().Be(1);
        }
        else
        {
            var values = await operation.WaitAsync(Watchdog, cancellationToken);
            values.Keys.Should().Equal("a", "B", "ready", "c", "D");
            values.Values.Should().Equal("one", "two", "cached", "three", "four");
            engine.TryGetTask("c", out var first).Should().BeTrue();
            engine.TryGetTask("C", out var second).Should().BeTrue();
            second.Should().BeSameAs(first);
            (await first!.WaitAsync(Watchdog, cancellationToken)).Should().Be("three");
        }
        engine.AssertInvariants();
        return;

        Task<IReadOnlyDictionary<string, string>> Load(
            IReadOnlyCollection<string> keys,
            CancellationToken token
        )
        {
            keys.Should().Equal("a", "B", "c", "D");
            token.ThrowIfCancellationRequested();
            if (fail)
                return Task.FromException<IReadOnlyDictionary<string, string>>(
                    new FormatException("owner failed")
                );
            return Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string>
                {
                    ["D"] = "four",
                    ["C"] = "three",
                    ["b"] = "two",
                    ["a"] = "one",
                }
            );
        }
    }

    [Test]
    public async Task PendingBulkTaskRemainsVisibleUntilReady(CancellationToken cancellationToken)
    {
        await using var publication = new BlockingTestHook(Watchdog);
        await using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                SupportsBulkLoading = true,
                MaximumSize = 8,
                MaxPendingLoadKeys = 2,
                MaximumBulkKeys = 2,
                TestHooks = new LoadingCacheTestHooks { BeforeReadyPublish = publication.Invoke },
            }
        );
        var loader = new TaskCompletionSource<IReadOnlyDictionary<int, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var owner = engine
            .GetAllAsync(
                static (_, _) => throw new InvalidOperationException(),
                null,
                (_, _) => loader.Task,
                [1, 2],
                cancellationToken
            )
            .AsTask();
        try
        {
            engine.TryGetTask(2, out var pending).Should().BeTrue();
            // Publish the non-leader first so a fallback to the owner's task
            // would return the wrong key even if both promises succeed.
            loader.SetResult(new Dictionary<int, string> { [2] = "two", [1] = "one" });
            await publication.Entered.WaitAsync(Watchdog, cancellationToken);
            engine.TryGet(2, out _).Should().BeFalse();
            engine.TryGetTask(2, out var publishing).Should().BeTrue();
            publishing.Should().BeSameAs(pending);
            publishing!.IsCompleted.Should().BeFalse();
            publication.Release();
            (await publishing.WaitAsync(Watchdog, cancellationToken)).Should().Be("two");
        }
        finally
        {
            publication.Release();
            loader.TrySetResult(new Dictionary<int, string> { [1] = "one", [2] = "two" });
            await owner.WaitAsync(Watchdog, CancellationToken.None);
        }
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OverlappingReadersShareOnePendingTaskPerEquivalentKey(
        bool fail,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CreateEngine<string, string>(StringComparer.OrdinalIgnoreCase);
        var loader = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = engine
            .GetAllAsync(
                static (_, _) => throw new InvalidOperationException(),
                null,
                (_, _) =>
                {
                    started.TrySetResult();
                    return loader.Task;
                },
                ["key", "other", "untouched"],
                cancellationToken
            )
            .AsTask();
        await started.Task.WaitAsync(Watchdog, cancellationToken);

        var reads = new Task<string>[16];
        Parallel.For(0, reads.Length, i =>
        {
            // Parallel.For joins the readers before the awaited engine disposal.
            // ReSharper disable once AccessToDisposedClosure
            if (!engine.TryGetTask(i % 2 == 0 ? "OTHER" : "other", out var task))
                throw new InvalidOperationException("Missing pending key.");
            reads[i] = task;
        });
        engine.TryGetTask("key", out var leader).Should().BeTrue();
        foreach (Task<string> read in reads)
        {
            read.Should().BeSameAs(reads[0]);
            read.Should().NotBeSameAs(leader);
            read.IsCompleted.Should().BeFalse();
        }

        if (fail)
        {
            loader.SetException(new FormatException("late failure"));
            await FluentActions
                .Awaiting(() => owner.WaitAsync(Watchdog, cancellationToken))
                .Should()
                .ThrowExactlyAsync<FormatException>();
            await FluentActions
                .Awaiting(() => reads[0].WaitAsync(Watchdog, cancellationToken))
                .Should()
                .ThrowExactlyAsync<FormatException>();
            await FluentActions
                .Awaiting(() => leader!.WaitAsync(Watchdog, cancellationToken))
                .Should()
                .ThrowExactlyAsync<FormatException>();
            engine.EstimatedCount.Should().Be(0);
        }
        else
        {
            loader.SetResult(
                new Dictionary<string, string>
                {
                    ["other"] = "two",
                    ["KEY"] = "one",
                    ["untouched"] = "three",
                }
            );
            var result = await owner.WaitAsync(Watchdog, cancellationToken);
            (await reads[0].WaitAsync(Watchdog, cancellationToken)).Should().Be("two");
            (await leader!.WaitAsync(Watchdog, cancellationToken)).Should().Be("one");
            result["UNTOUCHED"].Should().Be("three");
        }
        engine.AssertInvariants();
    }

    private static CacheEngine<TKey, TValue> CreateEngine<TKey, TValue>(
        IEqualityComparer<TKey>? comparer = null,
        int bulkLimit = 128
    )
        where TKey : notnull
        where TValue : notnull =>
        new(
            new CacheEngineOptions<TKey, TValue>
            {
                SupportsBulkLoading = true,
                MaximumSize = 128,
                MaxConcurrentLoads = 4,
                MaxPendingLoadKeys = bulkLimit,
                MaximumBulkKeys = bulkLimit,
                Comparer = comparer,
            }
        );

    private static Task<IReadOnlyDictionary<int, int>> Load(
        CacheEngine<int, int> engine,
        bool asynchronous,
        IEnumerable<int> keys,
        Func<IReadOnlyCollection<int>, IReadOnlyDictionary<int, int>> loader,
        CancellationToken cancellationToken
    ) =>
        asynchronous
            ? engine
                .GetAllAsync(
                    static (_, _) => throw new InvalidOperationException("Unexpected single load."),
                    null,
                    (requested, _) => Task.FromResult(loader(requested)),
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
                        loader
                    ),
                cancellationToken
            );

    private sealed class FailingChainComparer : IEqualityComparer<int>
    {
        internal bool Fail = true;
        internal int AncestorFailures;
        private bool _firstSiblingChecked;

        public bool Equals(int first, int second)
        {
            // The request index checks the ancestor during initial validation.
            // Arm when chain construction checks the second key against it.
            if (first == 99 && second == 2)
            {
                _firstSiblingChecked = true;
            }

            if (!Fail || !_firstSiblingChecked || first != 99 || second != 3)
            {
                return first == second;
            }

            AncestorFailures++;
            throw new ControlledEnumerationFailure();
        }

        public int GetHashCode(int value) => value;
    }

    private sealed class ThrowingKeys : IReadOnlyCollection<int>
    {
        internal int Enumerations;
        public int Count => throw new InvalidOperationException("Do not read untrusted Count.");

        public IEnumerator<int> GetEnumerator()
        {
            Enumerations++;
            yield return 1;
            throw new ControlledEnumerationFailure();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class GuardedResult(KeyValuePair<int, int>[] values, bool failMidway = false)
        : IReadOnlyDictionary<int, int>
    {
        internal int Enumerations;
        public int Count => throw new InvalidOperationException("Do not read untrusted Count.");
        public IEnumerable<int> Keys => throw new NotSupportedException();
        public IEnumerable<int> Values => throw new NotSupportedException();
        public int this[int key] => throw new NotSupportedException();

        public bool ContainsKey(int key) => throw new NotSupportedException();

        public bool TryGetValue(int key, out int value) => throw new NotSupportedException();

        public IEnumerator<KeyValuePair<int, int>> GetEnumerator()
        {
            if (++Enumerations != 1)
            {
                throw new InvalidOperationException("The result was enumerated twice.");
            }
            for (int index = 0; index < values.Length; index++)
            {
                if (failMidway && index == 1)
                {
                    throw new ControlledEnumerationFailure();
                }
                yield return values[index];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ControlledEnumerationFailure : Exception;
}
