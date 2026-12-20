using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class CacheEntriesTests
{
    [Test]
    public async Task ReadyOperationsHaveTheSameContractForAllFourPersonalities()
    {
        var builder = CacheBuilder
            .Create<string, int>(8)
            .Comparer(StringComparer.OrdinalIgnoreCase)
            .RecordStatistics();
        using var manual = builder.Build();
        using var loading = builder.BuildLoading(static _ => throw new InvalidOperationException());
        await using var manualAsync = builder.BuildAsync();
        await using var loadingAsync = builder.BuildAsyncLoading(
            static (_, _) => throw new InvalidOperationException()
        );

        ICacheEntries<string, int>[] caches = [manual, loading, manualAsync, loadingAsync];
        foreach (var cache in caches)
        {
            cache.Put("a", 11);
            cache.PutAll([new("A", 12), new("b", 22)]);
            cache.GetAllPresent(["A", "a", "b", "missing"]).Values.Should().Equal(12, 22);
            cache.Statistics.Hits.Should().Be(2);
            cache.Statistics.Misses.Should().Be(1);
            cache.ReservedLoadCount.Should().Be(0);
            cache.EstimatedCount.Should().Be(2);
            cache.InvalidateAll(["B", "a", "b"]).Should().Be(2);
            cache.CleanUp();
            cache.EstimatedCount.Should().Be(0);
            cache.Policy.Eviction!.WeightedSize.Should().Be(0);
            cache.NotificationStatistics.Queued.Should().Be(0);
        }
    }

    [Test]
    public void ReusingABuilderCannotChangeAnExistingCache()
    {
        var builder = CacheBuilder
            .Create<string, int>(8)
            .Comparer(StringComparer.OrdinalIgnoreCase);
        using var first = builder.Build();
        using var second = builder
            .Comparer(StringComparer.Ordinal)
            .RecordStatistics()
            .BuildLoading(static _ => 7);
        second.Policy.Eviction.SetMaximum(4);
        first.Put("a", 42);
        second.Put("a", 41);
        first.TryGet("A", out int value).Should().BeTrue();
        value.Should().Be(42);
        second.Get("A").Should().Be(7);
        first.Policy.Eviction!.Maximum.Should().Be(8);
        second.Policy.Eviction!.Maximum.Should().Be(4);
        first.Statistics.Hits.Should().Be(0);
        second.Statistics.Misses.Should().Be(1);
    }

    [Test]
    public async Task TaskAsAValueAndSequenceAsAKeyAreUnambiguous(
        CancellationToken cancellationToken
    )
    {
        await using var cache = CacheBuilder.Create<object, object>(8).BuildAsync();
        object[] key = ["first", "second"];
        var pending = new TaskCompletionSource<object>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        cache.Put(key, pending.Task);
        cache.TryGet(key, out object? stored).Should().BeTrue();
        stored.Should().BeSameAs(pending.Task);
        cache.ReservedLoadCount.Should().Be(0);

        cache.PutTask("first", pending.Task);
        cache.Put("second", "ready");
        cache.TryGet("first", out _).Should().BeFalse();
        cache.TryGetTask("first", out Task<object>? joined).Should().BeTrue();
        cache.ReservedLoadCount.Should().Be(1);
        cache.Invalidate(key).Should().BeTrue();
        cache.TryGet("second", out _).Should().BeTrue();

        pending.SetResult("loaded");
        (await joined!.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
            .Should()
            .Be("loaded");
        cache.TryGet("first", out object? published).Should().BeTrue();
        published.Should().Be("loaded");
        cache.InvalidateAll(key).Should().Be(2);
        cache.ReservedLoadCount.Should().Be(0);
        cache.EstimatedCount.Should().Be(0);
    }
}
