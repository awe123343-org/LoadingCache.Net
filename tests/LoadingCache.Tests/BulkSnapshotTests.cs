using System.Runtime.CompilerServices;
using FluentAssertions;
using LoadingCache.Maintenance;

namespace LoadingCache.Tests;

public sealed class BulkSnapshotTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MixedRequestRetainsFirstRepresentativesAndNeverExposesStorage(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        using var engine = new CacheEngine<string, string>(
            new CacheEngineOptions<string, string>
            {
                SupportsBulkLoading = true,
                MaximumSize = 16,
                MaxPendingLoadKeys = 10,
                MaximumBulkKeys = 10,
                Comparer = StringComparer.OrdinalIgnoreCase,
                RecordStatistics = true,
            }
        );
        engine.Put("hot", "hit");
        string[] keys = ["A", "hot", "B", "a", "C", "Hot"];
        string[] snapshot = [.. keys];
        IReadOnlyCollection<string>? captured = null;
        IReadOnlyDictionary<string, string> Loader(IReadOnlyCollection<string> request)
        {
            captured = request;
            Array.Fill(keys, "changed");
            return new Dictionary<string, string>
            {
                ["c"] = "third",
                ["extra"] = "prefetch",
                ["b"] = "second",
                ["a"] = "first",
            };
        }

        var result = asynchronous
            ? await engine
                .GetAllAsync(
                    static (_, _) => throw new InvalidOperationException(),
                    null,
                    (requested, _) => Task.FromResult(Loader(requested)),
                    keys,
                    cancellationToken
                )
                .AsTask()
                .WaitAsync(Watchdog, cancellationToken)
            : engine.GetAll(keys, static _ => throw new InvalidOperationException(), null, Loader);
        captured.Should().Equal("A", "B", "C");
        captured.Should().NotBeAssignableTo<ICollection<string>>();
        result.Keys.Should().Equal("A", "hot", "B", "C");
        result.Values.Should().Equal("first", "hit", "second", "third");
        result.Select(pair => pair.Key).Should().Equal(result.Keys);
        result.Select(pair => pair.Value).Should().Equal(result.Values);
        result.ContainsKey("extra").Should().BeFalse();
        result.ContainsKey("b").Should().BeTrue();
        result.TryGetValue("B", out string? second).Should().BeTrue();
        second.Should().Be("second");
        result.TryGetValue("not-here", out _).Should().BeFalse();
        FluentActions.Invoking(() => result["EXTRA"]).Should().ThrowExactly<KeyNotFoundException>();
        result.Keys.Should().NotBeAssignableTo<string[]>();
        result.Values.Should().NotBeAssignableTo<string[]>();
        result.Should().NotBeAssignableTo<IDictionary<string, string>>();
        CacheStatistics stats = engine.GetStatistics();
        stats.Hits.Should().Be(1);
        stats.Misses.Should().Be(3);
        stats.BulkLoads.Should().Be(1);
        engine.CleanUp();
        engine.Policy.TryGetQuietly("EXTRA", out _).Should().BeTrue();
        var hits = engine.GetAll(
            snapshot,
            static _ => throw new InvalidOperationException(),
            null,
            static _ => throw new InvalidOperationException()
        );
        engine.Clear();
        hits.Should().BeEquivalentTo(result);
        result["a"].Should().Be("first");
        engine.ReservedLoadCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public void ComparerFailureDuringInstallationCannotLeaveAnOrphan()
    {
        // Fail the same key in turn during de-duplication, membership
        // lookup, preparation for insertion and loader result validation.
        int failures = 0;
        for (int call = 1; call <= 10; call++)
        {
            var comparer = new FailingComparer(call);
            using var engine = new CacheEngine<int, int>(
                new CacheEngineOptions<int, int>
                {
                    SupportsBulkLoading = true,
                    MaximumSize = 8,
                    MaxPendingLoadKeys = 3,
                    MaximumBulkKeys = 3,
                    Comparer = comparer,
                }
            );
            try
            {
                Read(engine).Count.Should().Be(3);
                break;
            }
            catch (HashException)
            {
                ++failures;
            }
            engine.CleanUp();
            engine.ReservedLoadCount.Should().Be(0);
            engine.EstimatedCount.Should().Be(0);
            engine.AssertInvariants();
            Read(engine).Values.Should().Equal(11, 12, 13);
            engine.CleanUp();
            engine.AssertInvariants();
        }
        failures.Should().BeGreaterThanOrEqualTo(3);
        return;

        static IReadOnlyDictionary<int, int> Read(CacheEngine<int, int> engine) =>
            engine.GetAll(
                [1, 2, 3],
                static _ => throw new InvalidOperationException(),
                null,
                static keys => keys.ToDictionary(k => k, k => k + 10)
            );
    }

    [Test]
    public void AKeptResultDoesNotKeepTheCacheLoaderOrPrefetchAlive()
    {
        var (result, cache, loader, extra) = LoadAndRelease();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        cache.IsAlive.Should().BeFalse();
        loader.IsAlive.Should().BeFalse();
        extra.IsAlive.Should().BeFalse();
        result.Keys.Should().Equal(3, 1);
        result[1].Should().NotBeNull();
        GC.KeepAlive(result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        IReadOnlyDictionary<int, object> Result,
        WeakReference Engine,
        WeakReference Loader,
        WeakReference Extra
    ) LoadAndRelease()
    {
        using var engine = new CacheEngine<int, object>(
            new CacheEngineOptions<int, object>
            {
                SupportsBulkLoading = true,
                MaximumSize = 8,
                MaximumBulkKeys = 4,
                MaxPendingLoadKeys = 4,
                MaintenanceScheduler = new RejectScheduler(),
            }
        );
        object extra = new();
        var loader = new Loader(extra);
        var result = engine.GetAll(
            [3, 1],
            static _ => throw new InvalidOperationException(),
            null,
            loader.Read
        );
        engine.CleanUp();
        return (
            result,
            new WeakReference(engine),
            new WeakReference(loader),
            new WeakReference(extra)
        );
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void SnapshotPreservesPositionsThroughGrowthAndHashCollisions(bool array)
    {
        const int count = 2305;
        var comparer = new MagnitudeComparer();
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                SupportsBulkLoading = true,
                MaximumSize = count,
                MaximumBulkKeys = count * 2,
                Comparer = comparer,
            }
        );
        int[] first = [.. Enumerable.Range(1, count).Select(i => (i & 1) == 1 ? -i : i)];
        IEnumerable<int> input = first.Concat(first.Reverse().Select(i => -i));
        var result = engine.GetAll(
            array ? input.ToArray() : input,
            static _ => throw new InvalidOperationException(),
            null,
            keys => keys.Reverse().ToDictionary(i => -i, i => i)
        );
        result.Keys.Should().Equal(first);
        result.Values.Should().Equal(first);
        foreach (int key in first)
            result[-key].Should().Be(key);
        result.ContainsKey(0).Should().BeFalse();
        engine.CleanUp();
        engine.AssertInvariants();
    }

    private sealed class MagnitudeComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => Math.Abs((long)x) == Math.Abs((long)y);

        public int GetHashCode(int obj) => int.MinValue + (int)(Math.Abs((long)obj) % 11);
    }

    private sealed class RejectScheduler : IMaintenanceScheduler
    {
        public bool TrySchedule(Action callback) => false;
    }

    private sealed class Loader(object extra)
    {
        public Dictionary<int, object> Read(IReadOnlyCollection<int> keys)
        {
            var result = keys.ToDictionary(k => k, _ => new object());
            result.Add(2, extra);
            return result;
        }
    }

    private sealed class HashException : Exception;

    private sealed class FailingComparer(int failAt) : IEqualityComparer<int>
    {
        private int _count;

        public bool Equals(int x, int y) => x == y;

        public int GetHashCode(int obj)
        {
            if (obj == 3 && ++_count == failAt)
                throw new HashException();
            return obj;
        }
    }
}
