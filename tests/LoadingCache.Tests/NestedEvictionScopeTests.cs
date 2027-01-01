using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class NestedEvictionScopeTests
{
    [Test]
    [Arguments(1, false)]
    [Arguments(261, true)]
    public void NestedShrinksKeepEachLargeEvictionBatchUntilItsLastCallback(
        int reenterAt,
        bool fail
    )
    {
        var delivered = new List<int>();
        Action? shrink = null;
        using var cache = CacheBuilder
            .Create<int, int>(1024)
            .RecordStatistics()
            .EvictionListener(notification =>
            {
                delivered.Add(notification.Key);
                if (delivered.Count != reenterAt)
                    return;
                var nested = shrink;
                shrink = null;
                nested?.Invoke();
                if (fail)
                    throw new InvalidOperationException("Listener failed after the nested shrink.");
            })
            .Build();
        var eviction = cache.Policy.Eviction!;

        for (int round = 0; round < 3; round++)
        {
            cache.Clear();
            eviction.SetMaximum(1024);
            int offset = round * 1024;
            for (int key = offset; key < offset + 1024; key++)
                cache.Put(key, key);
            cache.CleanUp();

            // Re-enter at the first delivery or partway through the batch.
            // The outer tail must survive both the nested shrink and a throw.
            shrink = () => eviction.SetMaximum(128);
            eviction.SetMaximum(512);
            cache.EstimatedCount.Should().Be(128);
            cache.Statistics.ListenerFailures.Should().Be(fail ? round + 1 : 0);
            delivered.Should().HaveCount(896).And.OnlyHaveUniqueItems();
            delivered.Should().OnlyContain(key => key >= offset && key < offset + 1024);
            delivered.Clear();
        }
    }

    [Test]
    public void NestedExpiredLookupCompletesItsNotificationBeforeStartingTheNewLoader()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        int notifications = 0;
        bool notifiedBeforeNestedLoad = false;
        using var cache = CacheBuilder
            .Create<int, int>(8)
            .MaxConcurrentLoads(2)
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(time)
            .EvictionListener(_ => Interlocked.Increment(ref notifications))
            .Build();
        cache.Put(2, 0);
        time.Advance(TimeSpan.FromSeconds(1));
        Func<int, Func<int, int>, int> getOrAdd = cache.GetOrAdd;
        int value = cache.GetOrAdd(1, _ =>
            getOrAdd(2, _ =>
            {
                notifiedBeforeNestedLoad = Volatile.Read(ref notifications) == 1;
                return 2;
            })
        );
        value.Should().Be(2);
        notifiedBeforeNestedLoad.Should().BeTrue();
        notifications.Should().Be(1);
    }
}
