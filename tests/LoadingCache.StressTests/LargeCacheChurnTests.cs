using FluentAssertions;

namespace LoadingCache.StressTests;

/// <summary>Exercises mapping identity during concurrent eviction and reuse in large caches.</summary>
public sealed class LargeCacheChurnTests
{
    /// <summary>Checks that collisions, recycled entries and deferred reads preserve each resident's value.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SharedReadsAndCollidingWritersPreserveLiveMappings(
        bool timed,
        CancellationToken cancellationToken
    )
    {
        // Large enough to exercise the protected read window and additional key stripes.
        const int capacity = 65_536;
        const int workers = 8;
        var clock = new Clock();
        var builder = CacheBuilder.Create<Key, Key>(capacity).RecordStatistics();
        if (timed)
            builder.TimeProvider(clock).ExpireAfterAccess(TimeSpan.FromSeconds(1));
        using var cache = (LoadingCache<Key, Key>)builder.BuildLoading(static key => key);
        var keys = Enumerable.Range(0, 3 * capacity).Select(i => new Key(i)).ToArray();
        for (int i = 0; i < capacity; i++)
            cache.Put(keys[i], keys[i]);
        cache.CleanUp();

        const int hot = capacity / 8;
        for (int i = 0; i < 2 * hot; i++)
        {
            CheckValue(keys[i % hot]);
            if ((i & 15) == 15)
                cache.CleanUp();
        }

        using var start = new Barrier(workers);
        var jobs = Enumerable
            .Range(0, workers)
            .Select(worker =>
                Task.Factory.StartNew(
                    () => Churn(worker),
                    cancellationToken,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
            );
        await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        cache.CleanUp();
        cache.AssertInvariants();
        cache.EstimatedCount.Should().Be(capacity);
        cache.Statistics.InFlightLoads.Should().Be(0);
        cache.Statistics.MaintenanceBacklog.Should().Be(0);
        cache.Statistics.Evictions.Should().BeGreaterThanOrEqualTo(2 * capacity);
        var residents = cache.AsDictionary().ToArray();
        residents.Should().HaveCount(capacity);
        residents.All(pair => ReferenceEquals(pair.Key, pair.Value)).Should().BeTrue();

        if (timed)
        {
            clock.Expire();
            cache.CleanUp();
            cache.AsDictionary().Count.Should().Be(0);
            cache.AssertInvariants();
        }

        void CheckValue(Key key)
        {
            if (!ReferenceEquals(cache.Get(key), key))
                throw new InvalidOperationException("A lookup returned another mapping's value.");
        }

        void Churn(int worker)
        {
            var random = new Random(419 + worker);
            start.SignalAndWait(cancellationToken);
            for (int i = capacity + worker; i < keys.Length; i += workers)
            {
                var key = keys[i];
                if ((worker & 1) == 0)
                    CheckValue(key);
                else
                    cache.Put(key, key);
                for (int j = 0; j < 7; j++)
                    CheckValue(keys[random.Next(hot)]);
            }
        }
    }

    /// <summary>Alternates both duration policies while unrelated keys churn and expire.</summary>
    [Test]
    public async Task ConcurrentDeadlineChangesPreserveIdentityAndRetireExactlyOnce(
        CancellationToken cancellationToken
    )
    {
        const int capacity = 4096;
        const int workers = 8;
        var clock = new Clock();
        using var cache =
            (LoadingCache<Key, Key>)
                CacheBuilder
                    .Create<Key, Key>(capacity)
                    .TimeProvider(clock)
                    .ExpireAfterWrite(TimeSpan.MaxValue)
                    .ExpireAfterAccess(TimeSpan.MaxValue)
                    .RecordStatistics()
                    .BuildLoading(static key => key);
        var keys = Enumerable.Range(0, 2 * capacity).Select(i => new Key(i)).ToArray();
        var write = cache.Policy.ExpireAfterWrite!;
        var access = cache.Policy.ExpireAfterAccess!;
        using var start = new Barrier(workers);
        var jobs = Enumerable
            .Range(0, workers)
            .Select(worker =>
                Task.Factory.StartNew(
                    () =>
                    {
                        var random = new Random(1701 + worker);
                        var policy = (worker & 1) == 0 ? write : access;
                        start.SignalAndWait(cancellationToken);
                        for (int i = 0; i < capacity * 4; i++)
                        {
                            if ((i & 31) == 0)
                            {
                                clock.Tick();
                                policy.SetDuration(
                                    (i & 32) == 0
                                        ? TimeSpan.FromMilliseconds(64)
                                        : TimeSpan.MaxValue
                                );
                            }
                            var key = keys[random.Next(keys.Length)];
                            if ((i & 7) == 0)
                                cache.Put(key, key);
                            else if ((i & 7) == 1)
                                cache.Invalidate(key);
                            else if (!ReferenceEquals(cache.Get(key), key))
                                throw new InvalidOperationException(
                                    "A load returned another mapping's value."
                                );
                        }
                    },
                    cancellationToken,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
            );
        await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

        write.SetDuration(TimeSpan.MaxValue);
        access.SetDuration(TimeSpan.MaxValue);
        cache.CleanUp();
        cache.AssertInvariants();
        var remaining = cache.EstimatedCount;
        remaining.Should().BeInRange(1, capacity);
        var expired = cache.Statistics.ExpiredRemovals;
        clock.Tick();
        write.SetDuration(TimeSpan.FromMilliseconds(1));
        access.SetDuration(TimeSpan.FromMilliseconds(1));
        cache.AsDictionary().Count.Should().Be(0);
        for (int pass = 0; pass < 2 * capacity / 128 && cache.EstimatedCount > 0; pass++)
            cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
        cache.Statistics.ExpiredRemovals.Should().Be(expired + remaining);
        cache.Statistics.MaintenanceFaults.Should().Be(0);
        cache.AssertInvariants();
    }

    // Four writers share a hash, but equality is by reference.
    private sealed class Key(int id)
    {
        public override int GetHashCode() => id >> 2;
    }

    private sealed class Clock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Volatile.Read(ref _now);

        internal void Tick() => Interlocked.Increment(ref _now);

        internal void Expire() => Volatile.Write(ref _now, 1000);
    }
}
