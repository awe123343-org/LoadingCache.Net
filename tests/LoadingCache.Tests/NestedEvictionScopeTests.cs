using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class NestedEvictionScopeTests
{
    [Test]
    public void NestedShrinksKeepEachLargeEvictionBatchUntilItsLastCallback()
    {
        var delivered = new List<int>();
        Action? shrink = null;
        using var cache = CacheBuilder
            .Create<int, int>(1024)
            .EvictionListener(notification =>
            {
                delivered.Add(notification.Key);
                var nested = shrink;
                shrink = null;
                nested?.Invoke();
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

            // Both the 512 outer victims and the 384 nested victims exceed
            // the small thread-local batch. A later round can reuse storage.
            shrink = () => eviction.SetMaximum(128);
            eviction.SetMaximum(512);
            cache.EstimatedCount.Should().Be(128);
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
