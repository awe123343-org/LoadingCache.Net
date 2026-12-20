using FluentAssertions;
using FluentAssertions.Execution;
using JetBrains.Annotations;
using LoadingCache.Maintenance;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class DictionaryViewTests
{
    [Test]
    public void ViewUsesCacheComparerAndSupportsMutableDictionaryOperations()
    {
        using ICache<string, string> cache = CacheBuilder
            .Create<string, string>(8)
            .MaxConcurrentLoads(8)
            .Comparer(StringComparer.OrdinalIgnoreCase)
            .Build();
        SyncCacheDictionary<string, string> dictionary = cache.AsDictionary();
        dictionary.Add("Key", "one");
        dictionary.ContainsKey("key").Should().BeTrue();
        dictionary["KEY"].Should().Be("one");
        dictionary.TryAdd("kEy", "two").Should().BeFalse();
        FluentActions
            .Invoking(() => dictionary.Add("KEY", "two"))
            .Should()
            .ThrowExactly<ArgumentException>();
        dictionary.TryUpdate("key", "two", "one").Should().BeTrue();
        dictionary.TryUpdate("key", "three", "one").Should().BeFalse();
        dictionary.TryRemove("KEY", "one").Should().BeFalse();
        dictionary.TryRemove("key", "two").Should().BeTrue();
        dictionary.Count.Should().Be(0);
    }

    [Test]
    public void EnumerationAndCollectionsAreSnapshotsOfReadyValues()
    {
        using ICache<int, string> cache = CreateCache<int, string>();
        SyncCacheDictionary<int, string> dictionary = cache.AsDictionary();
        dictionary[1] = "one";
        KeyValuePair<int, string>[] snapshot = [.. dictionary];
        dictionary[2] = "two";
        snapshot.Should().Equal([new KeyValuePair<int, string>(1, "one")]);
        dictionary.Keys.Should().Equal(1, 2);
        dictionary.Values.Should().Equal("one", "two");
        dictionary.Contains(new KeyValuePair<int, string>(1, "one")).Should().BeTrue();
        dictionary.Remove(new KeyValuePair<int, string>(1, "wrong")).Should().BeFalse();
    }

    [Test]
    public void ExpiredValuesAreAbsentFromDictionaryView()
    {
        var clock = new FakeTimeProvider();
        using ICache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .Build();
        SyncCacheDictionary<int, string> dictionary = cache.AsDictionary();
        dictionary[1] = "one";
        dictionary.Count.Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(1));
        dictionary.ContainsKey(1).Should().BeFalse();
        dictionary.Count.Should().Be(0);
        dictionary.Should().BeEmpty();
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public void CountUsesOnePreciseTimeAndMatchesLiveEntriesAcrossDeadlineChanges(
        bool write,
        bool access
    )
    {
        var clock = new CountClock();
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 128,
                TimeProvider = clock,
                ExpireAfterWrite = write ? TimeSpan.FromTicks(50) : null,
                ExpireAfterAccess = access ? TimeSpan.FromTicks(50) : null,
                MaintenanceScheduler = new InlineScheduler(),
                TestHooks = new LoadingCacheTestHooks { MonotonicCountClock = true },
            }
        );
        var view = new SyncCacheDictionary<int, int>(engine);
        for (int i = 0; i < 32; i++)
            engine.Put(i, i);
        int calls = clock.Reads;
        int count = view.Count;
        (clock.Reads - calls).Should().Be(1);
        count.Should().Be(32);
        clock.Advance(49);
        engine.TryGet(1, out _).Should().BeTrue();
        engine.Put(32, 32);
        view.Count.Should().Be(33);
        clock.Advance(1);
        view.Count.Should().Be(write ? 1 : 2);
        view.Count.Should().Be(engine.DictionarySnapshot().Length);

        var random = new Random(17439);
        for (int i = 0; i < 1500; i++)
        {
            int key = random.Next(64);
            switch (random.Next(12))
            {
                case 0 when write:
                    engine.Policy.ExpireAfterWrite!.SetDuration(
                        TimeSpan.FromTicks(random.Next(1, 200))
                    );
                    break;
                case 1 when access:
                    engine.Policy.ExpireAfterAccess!.SetDuration(
                        TimeSpan.FromTicks(random.Next(1, 200))
                    );
                    break;
                case 2:
                    engine.Invalidate(key);
                    break;
                case 3:
                    engine.CleanUp();
                    break;
                case 4 or 5:
                    engine.TryGet(key, out _);
                    break;
                default:
                    engine.Put(key, i);
                    break;
            }
            if (i % 251 == 250)
                engine.Clear();
            clock.Advance(random.Next(9));
            int expected = engine.DictionarySnapshot().Length;
            view.Count.Should().Be(expected, "step {0}", i);
            view.Count.Should().Be(expected, "repeated count at step {0}", i);
        }
        engine.AssertInvariants();
    }

    [Test]
    public async Task CountingATentativeRefreshDoesNotExtendTheRestoredDeadline()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        CacheEngine<int, int>? owner = null;
        int duringPublication = -1;
        await using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 4,
                TimeProvider = clock,
                ExpireAfterWrite = TimeSpan.FromSeconds(10),
                SupportsRefresh = true,
                TestHooks = new LoadingCacheTestHooks
                {
                    MonotonicCountClock = true,
                    AfterRefreshPublished = () =>
                    {
                        duringPublication = owner!.DictionaryCount();
                        throw new InvalidOperationException("Roll back after counting.");
                    },
                },
            }
        );
        owner = engine;
        clock.Advance(TimeSpan.FromSeconds(12));
        engine.Put(1, 1);
        clock.Advance(TimeSpan.FromSeconds(5));
        Task<int> refresh = engine
            .RefreshAsync(
                1,
                static (_, _) => Task.FromResult(2),
                static (_, _, _) => Task.FromResult(2)
            )
            .AsTask();
        await FluentActions
            .Awaiting(() => refresh.WaitAsync(TimeSpan.FromSeconds(10)))
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("Roll back after counting.");
        duringPublication.Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(5));
        engine.EstimatedCount.Should().Be(1);
        engine.DictionaryCount().Should().Be(0);
        engine.DictionarySnapshot().Should().BeEmpty();
        engine.CleanUp();
        engine.AssertInvariants();
    }

    private sealed class InlineScheduler : IMaintenanceScheduler
    {
        public bool TrySchedule(Action callback)
        {
            callback();
            return true;
        }
    }

    private sealed class CountClock : TimeProvider
    {
        private long _now = long.MaxValue - 64;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal int Reads { get; private set; }

        public override long GetTimestamp()
        {
            Reads++;
            return _now;
        }

        internal void Advance(long ticks) => _now = unchecked(_now + ticks);
    }

    [Test]
    public async Task AsyncViewDoesNotLoadOrBlockOnPendingFlight()
    {
        await using IAsyncCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .BuildAsync();
        AsyncCacheDictionary<int, string> dictionary = cache.AsDictionary();
        var source = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        ValueTask<string> pending = cache.GetOrAddAsync(1, (_, _) => source.Task);
        dictionary.TryGetValue(1, out _).Should().BeFalse();
        dictionary.Count.Should().Be(0);
        dictionary.Remove(1).Should().BeFalse();
        dictionary.TryAdd(1, "replacement").Should().BeFalse();
        dictionary[1] = "replacement";
        source.SetResult("stale");
        (await pending).Should().Be("stale");
        dictionary[1].Should().Be("replacement");
    }

    [Test]
    public async Task DictionaryReadDoesNotTriggerLoadingOrRefresh()
    {
        var clock = new FakeTimeProvider();
        int calls = 0;
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .BuildAsyncLoading(
                (key, _) =>
                {
                    int call = Interlocked.Increment(ref calls);
                    return Task.FromResult($"{key}:{call}");
                }
            );
        AsyncCacheDictionary<int, string> dictionary = cache.AsDictionary();
        (await cache.GetAsync(1)).Should().Be("1:1");
        clock.Advance(TimeSpan.FromSeconds(1));
        dictionary.TryGetValue(1, out string? value).Should().BeTrue();
        value.Should().Be("1:1");
        calls.Should().Be(1);
    }

    [Test]
    public async Task TryAddTreatsExpiredEntryWithActiveRefreshAsOccupied()
    {
        var clock = new FakeTimeProvider();
        var refreshStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var refreshResult = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int calls = 0;
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .ExpireAfterWrite(TimeSpan.FromSeconds(2))
            .RefreshAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .BuildAsyncLoading(
                (key, _) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        return Task.FromResult($"{key}:one");
                    }

                    refreshStarted.TrySetResult(true);
                    return refreshResult.Task;
                }
            );
        AsyncCacheDictionary<int, string> dictionary = cache.AsDictionary();
        (await cache.GetAsync(1)).Should().Be("1:one");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await cache.GetAsync(1)).Should().Be("1:one");
        (await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(1));
        dictionary.TryAdd(1, "replacement").Should().BeFalse();
        ValueTask<string> refresh = cache.RefreshAsync(1);
        refreshResult.SetResult("1:two");
        (await refresh).Should().Be("1:two");
        dictionary[1].Should().Be("1:two");
    }

    [Test]
    public async Task AsyncViewExposesAsyncFactoryWithoutBlocking()
    {
        await using IAsyncCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .BuildAsync();
        (await cache.AsDictionary().GetOrAddAsync(1, (_, _) => Task.FromResult("one")))
            .Should()
            .Be("one");
    }

    [Test]
    public async Task AsyncDictionaryFactoryJoinsExistingFlight()
    {
        await using IAsyncCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .BuildAsync();
        AsyncCacheDictionary<int, string> dictionary = cache.AsDictionary();
        var source = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int calls = 0;
        ValueTask<string> first = dictionary.GetOrAddAsync(1, (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return source.Task;
        });
        ValueTask<string> second = dictionary.GetOrAddAsync(1, (_, _) =>
            throw new AssertionFailedException("Factory was called twice.")
        );
        source.SetResult("one");
        (await first).Should().Be("one");
        (await second).Should().Be("one");
        calls.Should().Be(1);
    }

    [Test]
    public async Task ConditionalUpdateFencesAConcurrentSameReferenceReplacement()
    {
        var updateValue = new Box("updated");
        var original = new Box("original");
        var entered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new ManualResetEventSlim(false);
        Action waitForRelease = release.Wait;
        using ICache<int, Box> cache = CacheBuilder
            .CreateWeighted<int, Box>(8, 8, (_, value) =>
            {
                if (!ReferenceEquals(value, updateValue))
                {
                    return 1;
                }

                entered.TrySetResult(true);
                waitForRelease();
                return 1;
            })
            .MaxConcurrentLoads(8)
            .Build();
        SyncCacheDictionary<int, Box> dictionary = cache.AsDictionary();
        dictionary[1] = original;
        Task<bool> update = Task.Run(() => dictionary.TryUpdate(1, updateValue, original));
        try
        {
            (await entered.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
            dictionary[1] = original;
            release.Set();
            (await update.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeFalse();
            dictionary[1].Should().BeSameAs(original);
        }
        finally
        {
            release.Set();
            await update.WaitAsync(TimeSpan.FromSeconds(10));
            release.Dispose();
        }
    }

    [Test]
    public void ConditionalUpdateDoesNotHoldCacheLocksDuringValueEquality()
    {
        ICache<int, ReentrantValue> cache = CreateCache<int, ReentrantValue>();
        var replacement = new ReentrantValue("same");
        var current = new ReentrantValue("same");
        current.OnEquals = () =>
        {
            Task replacementTask = Task.Run(() => cache.Put(1, current));
            if (!replacementTask.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new AssertionFailedException("Cache mutation was blocked by value equality.");
            }
        };
        using (cache)
        {
            cache.Put(1, current);
            SyncCacheDictionary<int, ReentrantValue> dictionary = cache.AsDictionary();
            dictionary.TryUpdate(1, replacement, new ReentrantValue("same")).Should().BeFalse();
            dictionary[1].Should().BeSameAs(current);
        }
    }

    [Test]
    public void ConditionalRemoveDoesNotHoldCacheLocksDuringValueEquality()
    {
        ICache<int, ReentrantValue> cache = CreateCache<int, ReentrantValue>();
        var current = new ReentrantValue("same");
        current.OnEquals = () =>
        {
            Task replacementTask = Task.Run(() => cache.Put(1, current));
            if (!replacementTask.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new AssertionFailedException("Cache mutation was blocked by value equality.");
            }
        };
        using (cache)
        {
            cache.Put(1, current);
            SyncCacheDictionary<int, ReentrantValue> dictionary = cache.AsDictionary();
            dictionary.TryRemove(1, new ReentrantValue("same")).Should().BeFalse();
            dictionary[1].Should().BeSameAs(current);
        }
    }

    [Test]
    public void SynchronousViewUsesSharedFactoryFlight()
    {
        using ICache<int, string> cache = CreateCache<int, string>();
        SyncCacheDictionary<int, string> dictionary = cache.AsDictionary();
        int calls = 0;
        dictionary.GetOrAdd(1, _ =>
        {
            Interlocked.Increment(ref calls);
            return "one";
        });
        dictionary.GetOrAdd(1, _ =>
            throw new AssertionFailedException("Factory was called on a hit.")
        );
        calls.Should().Be(1);
        dictionary[1].Should().Be("one");
    }

    [Test]
    public async Task AddOrUpdateRetriesConcurrentTransformsWithoutLostUpdates()
    {
        using ICache<int, int> cache = CreateCache<int, int>();
        SyncCacheDictionary<int, int> dictionary = cache.AsDictionary();
        dictionary[1] = 0;
        Task[] workers =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(_ =>
                    Task.Run(() =>
                    {
                        for (int i = 0; i < 250; i++)
                        {
                            dictionary.AddOrUpdate(
                                1,
                                static _ => 1,
                                static (_, current) => current + 1
                            );
                        }
                    })
                ),
        ];
        await Task.WhenAll(workers);
        dictionary[1].Should().Be(2_000);
    }

    [Test]
    public async Task ClearAndReinsertOfTheSameValueInvalidatesTheCapturedTransform()
    {
        var watchdog = TimeSpan.FromSeconds(10);
        var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 8,
                SupportsBulkLoading = false,
                RecordStatistics = true,
            }
        );
        using var cache = new Cache<int, int>(engine);
        var dictionary = cache.AsDictionary();
        dictionary[1] = 10;
        dictionary[2] = 20;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var update = Task.Run(() =>
            dictionary.AddOrUpdate(
                1,
                static _ => throw new InvalidOperationException(),
                (_, current) =>
                {
                    if (++calls == 1)
                    {
                        entered.SetResult();
                        release.Wait(watchdog).Should().BeTrue();
                    }
                    return current + calls;
                }
            )
        );
        try
        {
            await entered.Task.WaitAsync(watchdog);
            cache.Clear();
            cache.Put(1, 10);
        }
        finally
        {
            release.Set();
        }
        (await update.WaitAsync(watchdog)).Should().Be(12);
        calls.Should().Be(2);
        dictionary[1].Should().Be(12);
        dictionary.Count.Should().Be(1);
        cache.Statistics.ClearedRemovals.Should().Be(2);
        cache.CleanUp();
        engine.AssertInvariants();
    }

    [Test]
    public async Task ComputeRetriesMissingSnapshotAfterSetAndInvalidateAba()
    {
        using ICache<int, int> cache = CreateCache<int, int>();
        SyncCacheDictionary<int, int> dictionary = cache.AsDictionary();
        var entered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int calls = 0;
        Task<CacheMutation<int>> compute = Task.Run(() => dictionary.Compute(1, (_, current) =>
            {
                int call = Interlocked.Increment(ref calls);
                current.HasValue.Should().BeFalse();
                if (call != 1)
                {
                    return CacheMutation.Set(20);
                }

                entered.SetResult(true);
                release.Task.GetAwaiter().GetResult();
                return CacheMutation.Set(10);
            }));
        (await entered.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        dictionary[1] = 2;
        dictionary.Remove(1).Should().BeTrue();
        release.SetResult(true);
        (await compute.WaitAsync(TimeSpan.FromSeconds(10))).Kind.Should().Be(CacheMutationKind.Set);
        calls.Should().Be(2);
        dictionary[1].Should().Be(20);
    }

    [Test]
    public void TryAddTreatsCollectedWeakValueAsAbsent()
    {
        using ICache<int, ReentrantValue> cache = CacheBuilder
            .Create<int, ReentrantValue>(8)
            .MaxConcurrentLoads(8)
            .WeakValues()
            .RecordStatistics()
            .Build();
        WeakReference oldReference = CreateWeakValue(cache);
        ForceCollection(oldReference);
        oldReference.IsAlive.Should().BeFalse();
        SyncCacheDictionary<int, ReentrantValue> dictionary = cache.AsDictionary();
        var replacement = new ReentrantValue("replacement");
        dictionary.TryAdd(1, replacement).Should().BeTrue();
        dictionary[1].Should().BeSameAs(replacement);
        cache.Statistics.Collected.Should().Be(1);
    }

    [Test]
    public void ComputeUsesExplicitMutationForDefaultValuesAndRemoval()
    {
        using ICache<int, int> cache = CreateCache<int, int>();
        SyncCacheDictionary<int, int> dictionary = cache.AsDictionary();
        CacheMutation<int> added = dictionary.Compute(1, static (_, current) =>
        {
            current.HasValue.Should().BeFalse();
            return CacheMutation.Set(0);
        });
        added.Kind.Should().Be(CacheMutationKind.Set);
        dictionary[1].Should().Be(0);
        CacheMutation<int> removed = dictionary.ComputeIfPresent(1, static (_, current) =>
        {
            current.Should().Be(0);
            return CacheMutation.Remove<int>();
        });
        removed.Kind.Should().Be(CacheMutationKind.Remove);
        dictionary.ContainsKey(1).Should().BeFalse();
        bool called = false;
        dictionary
            .ComputeIfPresent(1, (_, _) =>
            {
                called = true;
                return CacheMutation.Set(1);
            })
            .Kind.Should()
            .Be(CacheMutationKind.Keep);
        called.Should().BeFalse();
    }

    [Test]
    public void MergeCombinesValuesAndKeepsCallbackOutsideCacheLocks()
    {
        using ICache<int, int> cache = CreateCache<int, int>();
        SyncCacheDictionary<int, int> dictionary = cache.AsDictionary();
        dictionary.Merge(1, 2, static (current, added) => current + added).Should().Be(2);
        dictionary.Merge(1, 3, static (current, added) => current + added).Should().Be(5);
        bool reentered = false;
        FluentActions
            .Invoking(() => dictionary.Compute(1, (_, current) =>
                {
                    if (reentered)
                    {
                        return CacheMutation.Set(current.Value + 1);
                    }

                    reentered = true;
                    dictionary[1] = 10;
                    return CacheMutation.Set(current.Value + 1);
                }))
            .Should()
            .ThrowExactly<LoadingCacheReentrancyException>();
        dictionary[1].Should().Be(10);
    }

    [Test]
    public void TransformCallbackFailureLeavesExistingValueUntouched()
    {
        using ICache<int, int> cache = CreateCache<int, int>();
        SyncCacheDictionary<int, int> dictionary = cache.AsDictionary();
        dictionary[1] = 7;
        FluentActions
            .Invoking(() =>
                dictionary.Compute(1, static (_, _) =>
                    throw new InvalidOperationException("callback failure")
                )
            )
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage("callback failure");
        dictionary[1].Should().Be(7);
    }

    [Test]
    public async Task TransformsReplacePendingAsyncFlightWithoutWaiting()
    {
        await using IAsyncCache<int, int> cache = CacheBuilder
            .Create<int, int>(8)
            .MaxConcurrentLoads(8)
            .BuildAsync();
        AsyncCacheDictionary<int, int> dictionary = cache.AsDictionary();
        var source = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        ValueTask<int> pending = dictionary.GetOrAddAsync(1, (_, _) => source.Task);
        bool called = false;
        dictionary
            .ComputeIfPresent(1, (_, _) =>
            {
                called = true;
                return CacheMutation.Set(9);
            })
            .Kind.Should()
            .Be(CacheMutationKind.Keep);
        called.Should().BeFalse();
        dictionary.AddOrUpdate(1, static _ => 5, static (_, value) => value + 1).Should().Be(5);
        source.SetResult(4);
        (await pending).Should().Be(4);
        dictionary[1].Should().Be(5);
    }

    [Test]
    public void TransformCallbackClearFailsFastAndRestoresScope()
    {
        using ICache<int, int> cache = CreateCache<int, int>();
        SyncCacheDictionary<int, int> dictionary = cache.AsDictionary();
        dictionary[1] = 1;
        FluentActions
            .Invoking(() => dictionary.Compute(1, (_, _) =>
                {
                    dictionary.Clear();
                    return CacheMutation.Set(2);
                }))
            .Should()
            .ThrowExactly<LoadingCacheReentrancyException>();
        dictionary.ContainsKey(1).Should().BeFalse();
        dictionary.Compute(1, static (_, _) => CacheMutation.Set(3));
        dictionary[1].Should().Be(3);
    }

    [Test]
    public void OperationsAfterCacheDisposeAreRejected()
    {
        ICache<int, string> cache = CreateCache<int, string>();
        SyncCacheDictionary<int, string> dictionary = cache.AsDictionary();
        cache.Dispose();
        FluentActions
            .Invoking(() => dictionary.ContainsKey(1))
            .Should()
            .Throw<ObjectDisposedException>();
        FluentActions.Invoking(dictionary.Clear).Should().Throw<ObjectDisposedException>();
    }

    [Test]
    public void NullKeysAreValidatedBeforeDisposedChecks()
    {
        ICache<string, string> cache = CreateCache<string, string>();
        SyncCacheDictionary<string, string> dictionary = cache.AsDictionary();
        cache.Dispose();
        FluentActions
            .Invoking(() => dictionary.ContainsKey(null!))
            .Should()
            .ThrowExactly<ArgumentNullException>();
        FluentActions
            .Invoking(() => dictionary.Remove(null!))
            .Should()
            .ThrowExactly<ArgumentNullException>();
    }

    private static ICache<TKey, TValue> CreateCache<TKey, TValue>()
        where TKey : notnull
        where TValue : notnull =>
        CacheBuilder.Create<TKey, TValue>(8).MaxConcurrentLoads(8).Build();

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining
    )]
    private static WeakReference CreateWeakValue(ICache<int, ReentrantValue> cache)
    {
        var value = new ReentrantValue("old");
        cache.Put(1, value);
        WeakReference reference = new(value);
        GC.KeepAlive(value);
        return reference;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining
    )]
    private static void ForceCollection(WeakReference reference)
    {
        for (int attempt = 0; attempt < 20 && reference.IsAlive; attempt++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            Thread.Yield();
        }
    }

    private sealed record Box([property: UsedImplicitly] string Value);

    private sealed class ReentrantValue(string value) : IEquatable<ReentrantValue>
    {
        private string Value { get; } = value;

        public Action? OnEquals;

        public bool Equals(ReentrantValue? other)
        {
            Action? callback = Interlocked.Exchange(ref OnEquals, null);
            callback?.Invoke();
            return other is not null && Value == other.Value;
        }

        public override bool Equals(object? obj) => Equals(obj as ReentrantValue);

        public override int GetHashCode() => Value.GetHashCode(StringComparison.Ordinal);
    }
}
