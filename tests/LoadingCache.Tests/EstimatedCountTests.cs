using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class EstimatedCountTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ExpiredRefreshCountsOnlyItsCurrentResident(bool replace, bool fail)
    {
        var clock = new FakeTimeProvider();
        var reload = NewSignal<int>();
        await using var cache = CacheBuilder
            .Create<int, int>(4)
            .TimeProvider(clock)
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .BuildAsyncLoading((_, _) => reload.Task);
        cache.Put(1, 10);
        Task<int> refresh = cache.RefreshAsync(1).AsTask();
        clock.Advance(TimeSpan.FromSeconds(2));
        cache.EstimatedCount.Should().Be(1);
        cache.TryGet(1, out _).Should().BeFalse();
        cache.CleanUp();
        cache.TryGet(1, out _).Should().BeFalse();
        cache.EstimatedCount.Should().Be(0);
        if (replace)
        {
            cache.Put(1, 30);
            cache.EstimatedCount.Should().Be(1);
        }

        if (fail)
        {
            reload.SetException(new InvalidOperationException());
            await FluentActions
                .Awaiting(() => refresh.WaitAsync(TimeSpan.FromSeconds(5)))
                .Should()
                .ThrowExactlyAsync<InvalidOperationException>();
        }
        else
        {
            reload.SetResult(20);
            (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(20);
        }

        cache.CleanUp();
        cache.EstimatedCount.Should().Be(replace || !fail ? 1 : 0);
        if (replace || !fail)
        {
            cache.TryGet(1, out int value).Should().BeTrue();
            value.Should().Be(replace ? 30 : 20);
        }
        cache.Invalidate(1);
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    public void BulkAndDictionaryChangesMatchResidentMembership()
    {
        var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 8,
                SupportsBulkLoading = true,
                MaximumBulkKeys = 4,
                MaxPendingLoadKeys = 4,
            }
        );
        using var cache = new LoadingCache<int, int>(
            engine,
            static key => key,
            bulkLoader: static _ => new Dictionary<int, int>
            {
                [1] = 1,
                [2] = 2,
                [3] = 3,
            }
        );
        var view = cache.AsDictionary();
        cache.GetAll([1, 1, 2]).Count.Should().Be(2);
        view[2] = 20;
        view.TryAdd(4, 4).Should().BeTrue();
        cache.EstimatedCount.Should().Be(4);
        view.Count.Should().Be(4);
        engine.AssertInvariants();
        cache.Policy.Eviction!.SetMaximum(2);
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(2);
        view.Count.Should().Be(2);
        engine.AssertInvariants();
        cache.Clear();
        view.Count.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public async Task EstimatedCountTracksPendingSuccessRemovalAndClear()
    {
        var started = NewSignal();
        var release = NewSignal<string>();
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(1)
            .BuildAsyncLoading(
                (_, _) =>
                {
                    started.TrySetResult(true);
                    return release.Task;
                }
            );
        Task<string> pending = cache.GetAsync(1).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cache.EstimatedCount.Should().Be(0);
        var view = cache.AsDictionary();
        view.CopyTo([], 0);
        cache.Put(2, "two");
        var copy = new KeyValuePair<int, string>[2];
        copy[0] = new(-1, "sentinel");
        view.CopyTo(copy, 1);
        copy[0].Should().Be(new KeyValuePair<int, string>(-1, "sentinel"));
        copy[1].Should().Be(new KeyValuePair<int, string>(2, "two"));
        cache.Invalidate(2).Should().BeTrue();
        release.SetResult("ready");
        (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be("ready");
        cache.EstimatedCount.Should().Be(1);
        cache.Invalidate(1).Should().BeTrue();
        cache.EstimatedCount.Should().Be(0);
        cache.Put(2, "two");
        cache.EstimatedCount.Should().Be(1);
        cache.Clear();
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    public void EstimatedCountUsesTheWeakEntryDictionaryPath()
    {
        using ICache<object, object> cache = CacheBuilder
            .Create<object, object>(8)
            .MaxConcurrentLoads(1)
            .WeakKeys()
            .WeakValues()
            .Build();
        object key = new();
        object value = new();
        cache.Put(key, value);
        GC.KeepAlive(value);
        cache.EstimatedCount.Should().Be(1);
        cache.Invalidate(key).Should().BeTrue();
        GC.KeepAlive(value);
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    public Task EstimatedCountDoesNotAllocateAValuesSnapshotPerEntry() =>
        AllocationTestProcess.VerifyAsync("estimated-count");

    private static TaskCompletionSource<T> NewSignal<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<bool> NewSignal() => NewSignal<bool>();
}
