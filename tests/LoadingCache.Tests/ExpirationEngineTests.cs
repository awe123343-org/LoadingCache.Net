using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class ExpirationEngineTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Test]
    [MatrixDataSource]
    public async Task VariableReplacementFencesTheOldTaskAndReadDeadlineAtTheSameTimestamp(
        [Matrix(true, false)] bool explicitDuration,
        [Matrix(4, 32)] int originalSeconds
    )
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromSeconds(originalSeconds),
            UpdateDuration = TimeSpan.FromSeconds(20),
            ReadDurationFactory = call => call == 1 ? TimeSpan.Zero : TimeSpan.FromSeconds(2),
        };
        await using var cache = CreateVariableCache(clock, expiry);
        cache.Put(1, "old");
        expiry.OnRead = () =>
        {
            expiry.OnRead = null;
            if (explicitDuration)
                cache.Put(1, "new", expiry.UpdateDuration);
            else
                cache.Put(1, "new");
        };
        cache.TryGetTask(1, out var old).Should().BeTrue();
        (await old!).Should().Be("old");
        expiry.UpdateCalls.Should().Be(explicitDuration ? 0 : 1);
        cache.Policy.VariableExpiration!.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(20));
        clock.Advance(TimeSpan.FromSeconds(5));
        cache.CleanUp();
        cache.TryGetTask(1, out var current).Should().BeTrue();
        current.Should().NotBeSameAs(old);
        (await current!).Should().Be("new");
        (await old).Should().Be("old");
        clock.Advance(TimeSpan.FromSeconds(3));
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    [MatrixDataSource]
    public async Task VariableReplacementBringsForwardOrCancelsTheOldTimer(
        [Matrix(0, 2, -1)] int seconds,
        [Matrix(true, false)] bool explicitDuration
    )
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromSeconds(10),
            UpdateDuration = seconds < 0 ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds),
        };
        await using var cache = CreateVariableCache(clock, expiry);
        cache.Put(1, "before");
        if (explicitDuration)
            cache.Put(1, "after", expiry.UpdateDuration);
        else
            cache.Put(1, "after");
        expiry.UpdateCalls.Should().Be(explicitDuration ? 0 : 1);
        clock.Advance(TimeSpan.FromSeconds(seconds < 0 ? 15 : seconds));
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(seconds < 0 ? 1 : 0);
        cache.Policy.TryGetQuietly(1, out var current).Should().Be(seconds < 0);
        if (seconds < 0)
            current.Should().Be("after");
    }

    [Test]
    public async Task VariableExpiryUsesCreateUpdateAndReadCallbacks()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromSeconds(10),
            UpdateDuration = TimeSpan.FromSeconds(20),
            ReadDuration = TimeSpan.FromSeconds(30),
        };
        await using IAsyncLoadingCache<int, string> cache = CreateVariableCache(clock, expiry);
        (await cache.GetAsync(1)).Should().Be("1");
        expiry.CreateCalls.Should().Be(1);
        cache.Policy.VariableExpiration!.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(2));
        cache.TryGet(1, out string? readValue).Should().BeTrue();
        readValue.Should().Be("1");
        expiry.ReadCalls.Should().Be(1);
        cache.Policy.VariableExpiration.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(30));
        cache.Put(1, "updated");
        expiry.UpdateCalls.Should().Be(1);
        cache.Policy.VariableExpiration.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(20));
    }

    [Test]
    public async Task VariableCreateRechecksBothEpochAndMappingAfterTheCallback()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromSeconds(10),
            UpdateDuration = TimeSpan.FromSeconds(20),
        };
        await using var cache = CreateVariableCache(clock, expiry);
        expiry.OnCreate = () =>
        {
            if (expiry.CreateCalls == 1)
                cache.Clear();
            else
                cache.Put(1, "racing put", TimeSpan.FromSeconds(5));
        };

        cache.Put(1, "outer");

        expiry.CreateCalls.Should().Be(2);
        expiry.UpdateCalls.Should().Be(1);
        cache.Policy.VariableExpiration!.GetExpiresAfter(1).Should().Be(expiry.UpdateDuration);
        cache.Policy.TryGetQuietly(1, out string? value).Should().BeTrue();
        value.Should().Be("outer");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VariableUpdateUsesTheCurrentIdentityAndDurationAfterAConflict(bool clear)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry();
        await using var cache = CreateVariableCache(clock, expiry);
        cache.Put(1, "old");
        var policy = cache.Policy.VariableExpiration!;
        var remaining = new List<TimeSpan>();
        expiry.OnUpdate = duration =>
        {
            remaining.Add(duration);
            if (remaining.Count != 1)
                return;
            if (clear)
            {
                cache.Clear();
                cache.Put(1, "replacement", TimeSpan.FromSeconds(7));
            }
            else
                policy.SetExpiresAfter(1, TimeSpan.FromSeconds(7)).Should().BeTrue();
        };
        cache.Put(1, "latest");
        remaining.Should().Equal(expiry.CreateDuration, TimeSpan.FromSeconds(7));
        clock.Advance(TimeSpan.FromSeconds(7));
        cache.CleanUp();
        cache.Policy.TryGetQuietly(1, out var current).Should().BeTrue();
        current.Should().Be("latest");
        policy.GetExpiresAfter(1).Should().Be(expiry.UpdateDuration - TimeSpan.FromSeconds(7));
    }

    [Test]
    public void VariableAndFixedExpirationAreMutuallyExclusive()
    {
        Action action = () =>
            CacheBuilder
                .Create<int, string>(4)
                .MaxConcurrentLoads(2)
                .ExpireAfterWrite(TimeSpan.FromSeconds(1))
                .ExpireAfter(new TestExpiry())
                .Build();
        action.Should().ThrowExactly<InvalidOperationException>();
    }

    [Test]
    public async Task VariableZeroAndNegativeDurationsExpireImmediatelyWhileMaxValueDoesNot()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using IAsyncLoadingCache<int, string> cache = CreateVariableCache(
            clock,
            new TestExpiry { CreateDuration = TimeSpan.MaxValue }
        );
        (await cache.GetAsync(1)).Should().Be("1");
        cache.Policy.VariableExpiration!.SetExpiresAfter(1, TimeSpan.Zero).Should().BeTrue();
        cache.TryGet(1, out _).Should().BeFalse();
        cache.Put(2, "negative", TimeSpan.FromTicks(-1));
        cache.TryGet(2, out _).Should().BeFalse();
        cache.Put(3, "long", TimeSpan.MaxValue);
        clock.Advance(TimeSpan.FromDays(365));
        cache.TryGet(3, out string? value).Should().BeTrue();
        value.Should().Be("long");
    }

    [Test]
    [Arguments(500, 3)]
    [Arguments(8_999, 20)]
    [Arguments(9_000, 20)]
    [Arguments(11_000, 20)]
    public async Task ReadDurationStartsOnReturnOnlyIfTheOldDeadlineIsStillLive(
        int delayMilliseconds,
        int renewalSeconds
    )
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromSeconds(10),
            ReadDuration = TimeSpan.FromSeconds(renewalSeconds),
            OnRead = () => clock.Advance(TimeSpan.FromMilliseconds(delayMilliseconds)),
        };
        await using var cache = CreateVariableCache(clock, expiry);
        cache.Put(1, "value");
        cache.CleanUp();
        clock.Advance(TimeSpan.FromSeconds(1));

        cache.TryGet(1, out var value).Should().BeTrue();
        value.Should().Be("value");
        expiry.ReadCalls.Should().Be(1);
        var remaining = cache.Policy.VariableExpiration!.GetExpiresAfter(1);
        if (delayMilliseconds < 9_000)
        {
            remaining.Should().Be(expiry.ReadDuration);
            clock.Advance(expiry.ReadDuration - TimeSpan.FromTicks(1));
            cache.Policy.TryGetQuietly(1, out _).Should().BeTrue();
            clock.Advance(TimeSpan.FromTicks(1));
        }
        else
        {
            remaining.Should().BeNull();
        }
        cache.Policy.TryGetQuietly(1, out _).Should().BeFalse();
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    public async Task VariableReadCallbackRunsOutsideEntryLock()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromMinutes(1),
            ReadDuration = TimeSpan.FromMinutes(1),
        };
        IAsyncLoadingCache<int, string> cache = CreateVariableCache(clock, expiry);
        expiry.OnRead = () =>
        {
            Task probe = Task.Run(() => cache.Policy.VariableExpiration!.GetExpiresAfter(1));
            probe.Wait(Watchdog).Should().BeTrue();
        };
        try
        {
            (await cache.GetAsync(1)).Should().Be("1");
            cache.TryGet(1, out _).Should().BeTrue();
        }
        finally
        {
            await cache.DisposeAsync();
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(120)]
    public async Task StaleReadCallbackCannotOverwriteSameTimestampRuntimeUpdate(int seconds)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using BlockingTestHook callback = new(Watchdog);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromMinutes(1),
            ReadDuration = TimeSpan.FromSeconds(seconds),
            OnRead = callback.Invoke,
        };
        await using IAsyncLoadingCache<int, string> cache = CreateVariableCache(clock, expiry);
        Task<bool>? read = null;
        try
        {
            (await cache.GetAsync(1)).Should().Be("1");
            read = Task.Factory.StartNew(
                static state => ((IAsyncLoadingCache<int, string>)state!).TryGet(1, out _),
                cache,
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default
            );
            await callback.Entered.WaitAsync(Watchdog, CancellationToken.None);
            cache
                .Policy.VariableExpiration!.SetExpiresAfter(1, TimeSpan.FromSeconds(7))
                .Should()
                .BeTrue();
            callback.Release();
            (await read.WaitAsync(Watchdog, CancellationToken.None)).Should().BeTrue();
            cache.Policy.VariableExpiration.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(7));
        }
        finally
        {
            callback.Release();
            if (read is not null)
            {
                await read.WaitAsync(Watchdog, CancellationToken.None);
            }
        }
    }

    [Test]
    public async Task CoveredEditsCanPassAnUnrelatedRemovalInTheSameBucket()
    {
        await using var held = new BlockingTestHook(Watchdog);
        Action? pause = null;
        using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 256,
                SupportsBulkLoading = false,
                Comparer = EqualityComparer<int>.Create(static (x, y) => x == y, static _ => 0),
                TimeProvider = new FakeTimeProvider(DateTimeOffset.UnixEpoch),
                Expiry = new TestExpiry(),
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeEntryMutationCommit = _ =>
                        Interlocked.Exchange(ref pause, null)?.Invoke(),
                },
            }
        );
        engine.Put(1, "old", TimeSpan.FromMinutes(1));
        engine.Put(2, "other", TimeSpan.FromMinutes(1));
        engine.CleanUp();
        var policy = engine.Policy.VariableExpiration!;
        pause = held.Invoke;
        var removal = Task.Run(() => engine.Invalidate(2));
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            await Task.Run(() =>
                {
                    engine.Put(1, "new", TimeSpan.FromMinutes(2));
                    policy.SetExpiresAfter(1, TimeSpan.FromMinutes(3)).Should().BeTrue();
                })
                .WaitAsync(Watchdog);
        }
        finally
        {
            held.Release();
            (await removal.WaitAsync(Watchdog)).Should().BeTrue();
        }
        held.TimedOut.Should().BeFalse();
        policy.GetExpiresAfter(1).Should().Be(TimeSpan.FromMinutes(3));
        engine.Policy.TryGetQuietly(1, out var value).Should().BeTrue();
        value.Should().Be("new");
        engine.CleanUp();
        engine.AssertInvariants();
    }

    [Test]
    public async Task OnlyAnEarlierVariableDeadlineNeedsToReachTheBusyWheel()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using var held = new BlockingTestHook(Watchdog);
        int changes = 0;
        Action? pause = null;
        using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 256,
                SupportsBulkLoading = false,
                TimeProvider = clock,
                Expiry = new TestExpiry
                {
                    UpdateDuration = TimeSpan.FromMinutes(2),
                    ReadDurationFactory = call => TimeSpan.FromMinutes(call == 1 ? 1 : 3),
                },
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforePolicyMaintenance = () => Interlocked.Exchange(ref pause, null)?.Invoke(),
                    BeforePolicyChange = () => Interlocked.Increment(ref changes),
                },
            }
        );
        engine.Put(1, "old");
        engine.Put(2, "other");
        engine.TryGetTask(1, out var old).Should().BeTrue();
        engine.CleanUp();
        int before = changes;
        pause = held.Invoke;
        Task cleanup = Task.Run(engine.CleanUp);
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            await Task.Run(() =>
                {
                    engine.Put(1, "new");
                    engine.TryGet(1, out string? value).Should().BeTrue();
                    value.Should().Be("new");
                    engine
                        .Policy.VariableExpiration!.GetExpiresAfter(1)
                        .Should()
                        .Be(TimeSpan.FromMinutes(3));
                    changes.Should().Be(before);
                    engine
                        .Policy.VariableExpiration.SetExpiresAfter(2, TimeSpan.FromSeconds(1))
                        .Should()
                        .BeTrue();
                    changes.Should().Be(before + 1);
                })
                .WaitAsync(Watchdog);
        }
        finally
        {
            held.Release();
            await cleanup.WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        (await old!.WaitAsync(Watchdog)).Should().Be("old");
        engine.TryGetTask(1, out var current).Should().BeTrue();
        (await current!.WaitAsync(Watchdog)).Should().Be("new");
        clock.Advance(TimeSpan.FromMinutes(1));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(1);
        engine.Policy.TryGetQuietly(1, out var live).Should().BeTrue();
        live.Should().Be("new");
        clock.Advance(TimeSpan.FromMinutes(2));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments("put")]
    [Arguments("set")]
    [Arguments("read")]
    [Arguments("explicit")]
    public void AShortenedDeadlineCanReuseOnlyAnEarlierWheelVisit(string operation)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        int changes = 0;
        var shortened = TimeSpan.FromMilliseconds(8);
        using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 256,
                SupportsBulkLoading = false,
                TimeProvider = clock,
                Expiry = new TestExpiry
                {
                    CreateDuration = TimeSpan.FromMilliseconds(10),
                    UpdateDuration = shortened,
                    ReadDuration = shortened,
                },
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforePolicyChange = () => Interlocked.Increment(ref changes),
                },
            }
        );
        engine.Put(1, "old");
        int before = changes;
        var policy = engine.Policy.VariableExpiration!;
        clock.Advance(TimeSpan.FromMilliseconds(3));
        policy.SetExpiresAfter(1, TimeSpan.FromMilliseconds(20)).Should().BeTrue();
        // The new deadline is at 11 ms. The original visit at 10 ms suffices.
        if (operation == "set")
            policy.SetExpiresAfter(1, shortened).Should().BeTrue();
        else if (operation == "read")
            engine.TryGet(1, out _).Should().BeTrue();
        else if (operation == "explicit")
            engine.Put(1, "new", shortened);
        else
            engine.Put(1, "new");
        changes.Should().Be(before);
        policy.GetExpiresAfter(1).Should().Be(shortened);
        clock.Advance(TimeSpan.FromMilliseconds(7));
        engine.CleanUp();
        engine.Policy.TryGetQuietly(1, out var value).Should().BeTrue();
        value.Should().Be(operation is "put" or "explicit" ? "new" : "old");
        policy.GetExpiresAfter(1).Should().Be(TimeSpan.FromMilliseconds(1));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments("set")]
    [Arguments("read")]
    [Arguments("put")]
    [Arguments("explicit")]
    public void RepeatedShorteningSharesAnEarlyVisitButExpiresAtTheExactDeadline(string operation)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        int changes = 0;
        int publications = 0;
        var expiry = new TestExpiry { CreateDuration = TimeSpan.FromSeconds(128) };
        using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 256,
                SupportsBulkLoading = false,
                TimeProvider = clock,
                Expiry = expiry,
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforePolicyChange = () => changes++,
                    BeforeEntryPublicationCommit = _ => publications++,
                },
            }
        );
        var policy = engine.Policy.VariableExpiration!;
        engine.Put(1, "initial");
        int before = changes;
        string expected = "initial";
        for (int seconds = 124; seconds >= 64; seconds -= 4)
        {
            TimeSpan next = TimeSpan.FromSeconds(seconds);
            switch (operation)
            {
                case "set":
                    policy.SetExpiresAfter(1, next).Should().BeTrue();
                    break;
                case "read":
                    expiry.ReadDuration = next;
                    engine.TryGet(1, out var hit).Should().BeTrue();
                    hit.Should().Be(expected);
                    break;
                case "put":
                    expiry.UpdateDuration = next;
                    engine.Put(1, expected = $"value-{seconds}");
                    break;
                default:
                    engine.Put(1, expected = $"value-{seconds}", next);
                    break;
            }
            policy.GetExpiresAfter(1).Should().Be(next);
        }

        publications.Should().Be(1);
        (changes - before).Should().BeInRange(1, 3);
        expiry.UpdateCalls.Should().Be(operation == "put" ? 16 : 0);
        clock.Advance(TimeSpan.FromSeconds(63));
        engine.CleanUp();
        engine.Policy.TryGetQuietly(1, out var live).Should().BeTrue();
        live.Should().Be(expected);
        policy.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public void EarlyVisitRearmsAtTheLiveDeadlineAndCannotOverwriteLaterEdits()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        int changes = 0;
        using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 256,
                SupportsBulkLoading = false,
                TimeProvider = clock,
                Expiry = new TestExpiry { CreateDuration = TimeSpan.FromSeconds(180) },
                TestHooks = new LoadingCacheTestHooks { BeforePolicyChange = () => changes++ },
            }
        );
        var policy = engine.Policy.VariableExpiration!;
        engine.Put(1, "original");
        foreach (int seconds in new[] { 140, 120, 100, 80 })
            policy.SetExpiresAfter(1, TimeSpan.FromSeconds(seconds)).Should().BeTrue();

        clock.Advance(TimeSpan.FromSeconds(50));
        engine.CleanUp();
        policy.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(30));

        // A second speculative visit at 65 s would hide this edit.
        int before = changes;
        policy.SetExpiresAfter(1, TimeSpan.FromSeconds(20)).Should().BeTrue();
        changes.Should().Be(before + 1);
        engine.Put(1, "extended", TimeSpan.FromSeconds(120));
        clock.Advance(TimeSpan.FromSeconds(30));
        engine.CleanUp();
        engine.Policy.TryGetQuietly(1, out var current).Should().BeTrue();
        current.Should().Be("extended");
        policy.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(90));
        clock.Advance(TimeSpan.FromSeconds(90));
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public async Task FractionalClockAndDurationCannotHideAnEarlierWheelVisit()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromMilliseconds(10),
            UpdateDuration = TimeSpan.FromMicroseconds(5_250),
        };
        await using var cache = CreateVariableCache(clock, expiry);
        cache.Put(1, "old");
        cache.CleanUp();
        clock.Advance(TimeSpan.FromMicroseconds(3_750));
        cache
            .Policy.VariableExpiration!.SetExpiresAfter(1, TimeSpan.FromSeconds(1))
            .Should()
            .BeTrue();

        // 3.75 + 5.25 is 9 ms. Rounding both terms up would reuse the
        // original 10 ms visit and leave the expired entry in the directory.
        cache.Put(1, "new");
        clock.Advance(expiry.UpdateDuration - TimeSpan.FromTicks(1));
        cache.CleanUp();
        cache.Policy.TryGetQuietly(1, out var value).Should().BeTrue();
        value.Should().Be("new");
        clock.Advance(TimeSpan.FromTicks(1));
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    public async Task SameTimestampReadCallbacksCommitInCompletionOrder()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var bothEntered = new CountdownEvent(2);
        using var releaseFirst = new ManualResetEventSlim(false);
        using var releaseSecond = new ManualResetEventSlim(false);
        Func<bool> signalEntered = bothEntered.Signal;
        Func<TimeSpan, bool> waitFirst = releaseFirst.Wait;
        Func<TimeSpan, bool> waitSecond = releaseSecond.Wait;
        var committed = NewSignal();
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromMinutes(1),
            ReadDurationFactory = call =>
            {
                signalEntered();
                Func<TimeSpan, bool> wait = call == 1 ? waitFirst : waitSecond;
                wait(Watchdog).Should().BeTrue();
                return call == 1 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(7);
            },
        };
        var hooks = new LoadingCacheTestHooks
        {
            AfterReadExpiryUpdate = () => committed.TrySetResult(true),
        };
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 4,
                Expiry = expiry,
                TimeProvider = clock,
                TestHooks = hooks,
            }
        );
        await using var cache = new AsyncLoadingCache<int, string>(engine, (key, _) =>
            Task.FromResult(key.ToString(System.Globalization.CultureInfo.InvariantCulture))
        );
        (await cache.GetAsync(1)).Should().Be("1");
        Task<bool> first = Task.Factory.StartNew(
            static state => ((IAsyncLoadingCache<int, string>)state!).TryGet(1, out _),
            cache,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default
        );
        Task<bool> second = Task.Factory.StartNew(
            static state => ((IAsyncLoadingCache<int, string>)state!).TryGet(1, out _),
            cache,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default
        );
        try
        {
            bothEntered.Wait(Watchdog).Should().BeTrue();
            // The second callback is released first.  The engine hook proves that
            // its revision was committed before the first callback is released.
            releaseSecond.Set();
            await committed.Task.WaitAsync(Watchdog);
            releaseFirst.Set();
            (await Task.WhenAll(first, second).WaitAsync(Watchdog, CancellationToken.None))
                .Should()
                .OnlyContain(result => result);
            cache
                .Policy.VariableExpiration!.GetExpiresAfter(1)
                .Should()
                .Be(TimeSpan.FromSeconds(7));
        }
        finally
        {
            releaseSecond.Set();
            releaseFirst.Set();
            await Task.WhenAll(first, second).WaitAsync(Watchdog, CancellationToken.None);
        }
    }

    [Test]
    public void ExpirationWheelKeepsExtendedAccessEntriesBoundedPerPass()
    {
        const int entryCount = 256;
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using ICache<int, string> cache = CacheBuilder
            .Create<int, string>(entryCount + 1)
            .MaxConcurrentLoads(4)
            .TimeProvider(clock)
            .ExpireAfterAccess(TimeSpan.FromSeconds(1))
            .Build();
        for (int key = 0; key < entryCount; key++)
        {
            cache.Put(key, key.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        clock.Advance(TimeSpan.FromMilliseconds(500));
        for (int key = 0; key < entryCount; key++)
        {
            cache.TryGet(key, out _).Should().BeTrue();
        }

        // The original access bounds are due. Repair the touched entries
        // in bounded passes without recursively advancing expiration.
        clock.Advance(TimeSpan.FromMilliseconds(500));
        cache.CleanUp();
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(entryCount);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        cache.CleanUp();
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    public void FixedPolicyExposesRuntimeDurationAndAge()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using ICache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .TimeProvider(clock)
            .ExpireAfterWrite(TimeSpan.FromSeconds(10))
            .Build();
        cache.Put(1, "value");
        cache.Policy.ExpireAfterWrite!.GetExpiresAfter(1).Should().Be(TimeSpan.FromSeconds(10));
        cache.Policy.ExpireAfterWrite.AgeOf(1).Should().Be(TimeSpan.Zero);
        clock.Advance(TimeSpan.FromSeconds(2));
        cache.Policy.ExpireAfterWrite.AgeOf(1).Should().Be(TimeSpan.FromSeconds(2));
        cache.Policy.ExpireAfterWrite.SetDuration(TimeSpan.FromSeconds(1));
        cache.TryGet(1, out _).Should().BeFalse();
    }

    [Test]
    public void PromptExpirationSchedulerUsesConfiguredTimeProvider()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using ICache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .TimeProvider(clock)
            .ExpireAfterWrite(TimeSpan.FromSeconds(5))
            .EnableExpirationScheduler()
            .Build();
        cache.Put(1, "value");
        cache.EstimatedCount.Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(5));
        cache.EstimatedCount.Should().Be(0);
        cache.TryGet(1, out _).Should().BeFalse();
    }

    [Test]
    public async Task ExpirationTimerArmCannotOverwriteADeadlineInsertedWhileArmIsPaused()
    {
        using var timeProvider = new RecordingTimerProvider();
        var armEntered = NewSignal();
        using var releaseArm = new ManualResetEventSlim(false);
        Func<TimeSpan, bool> waitForArmRelease = releaseArm.Wait;
        int armCount = 0;
        var hooks = new LoadingCacheTestHooks
        {
            BeforeExpirationTimerArm = () =>
            {
                if (Interlocked.Increment(ref armCount) != 2)
                {
                    return;
                }

                armEntered.TrySetResult(true);
                waitForArmRelease(Watchdog).Should().BeTrue();
            },
        };
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 4,
                ExpireAfterWrite = TimeSpan.FromSeconds(10),
                EnableExpirationScheduler = true,
                TimeProvider = timeProvider,
                TestHooks = hooks,
            }
        );
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "value");
        IFixedExpirationPolicy<int> writeExpiry = cache.Policy.ExpireAfterWrite!;
        Task staleArm = Task.Run(cache.CleanUp);
        Task? shorterArm = null;
        try
        {
            await armEntered.Task.WaitAsync(Watchdog, CancellationToken.None);
            shorterArm = Task.Run(() => writeExpiry.SetDuration(TimeSpan.FromSeconds(1)));
            SpinWait
                .SpinUntil(
                    () => writeExpiry.GetExpiresAfter(1) == TimeSpan.FromSeconds(1),
                    Watchdog
                )
                .Should()
                .BeTrue();
            releaseArm.Set();
            await Task.WhenAll(staleArm, shorterArm).WaitAsync(Watchdog, CancellationToken.None);
            // A paused submission must not restore its ten-second delay.
            timeProvider.LastDueTime.Should().BeLessThan(TimeSpan.FromSeconds(2));
        }
        finally
        {
            releaseArm.Set();
            await Task.WhenAll(staleArm, shorterArm ?? Task.CompletedTask)
                .WaitAsync(Watchdog, CancellationToken.None);
        }
    }

    [Test]
    public async Task PromptExpirationSchedulerRemovesVariableEntry()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .TimeProvider(clock)
            .ExpireAfter(new TestExpiry { CreateDuration = TimeSpan.FromSeconds(3) })
            .EnableExpirationScheduler()
            .BuildAsyncLoading(
                (key, _) =>
                    Task.FromResult(key.ToString(System.Globalization.CultureInfo.InvariantCulture))
            );
        (await cache.GetAsync(1)).Should().Be("1");
        clock.Advance(TimeSpan.FromSeconds(3));
        cache.EstimatedCount.Should().Be(0);
    }

    [Test]
    public async Task ExpirationCallbackFailureDoesNotCorruptTheEntry()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new TestExpiry
        {
            CreateDuration = TimeSpan.FromMinutes(1),
            ReadDuration = TimeSpan.FromMinutes(1),
            ThrowOnRead = true,
        };
        await using IAsyncLoadingCache<int, string> cache = CreateVariableCache(clock, expiry);
        (await cache.GetAsync(1)).Should().Be("1");
        Exception? failure = null;
        try
        {
            cache.TryGet(1, out _);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        failure.Should().BeOfType<InvalidOperationException>();
        expiry.ThrowOnRead = false;
        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("1");
    }

    private static IAsyncLoadingCache<int, string> CreateVariableCache(
        TimeProvider clock,
        TestExpiry expiry
    ) =>
        CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(4)
            .TimeProvider(clock)
            .ExpireAfter(expiry)
            .BuildAsyncLoading(
                (key, _) =>
                    Task.FromResult(key.ToString(System.Globalization.CultureInfo.InvariantCulture))
            );

    private sealed class TestExpiry : IExpiry<int, string>
    {
        internal TimeSpan CreateDuration { get; init; } = TimeSpan.FromMinutes(1);
        internal TimeSpan UpdateDuration { get; set; } = TimeSpan.FromMinutes(1);
        internal TimeSpan ReadDuration { get; set; } = TimeSpan.FromMinutes(1);
        internal Func<int, TimeSpan>? ReadDurationFactory { get; init; }
        internal bool ThrowOnRead { get; set; }
        internal Action? OnCreate { get; set; }
        internal Action<TimeSpan>? OnUpdate { get; set; }
        internal Action? OnRead { get; set; }

        internal int CreateCalls;
        internal int UpdateCalls;
        internal int ReadCalls;

        public TimeSpan ExpireAfterCreate(int key, string value, TimeSpan currentDuration)
        {
            Interlocked.Increment(ref CreateCalls);
            OnCreate?.Invoke();
            return CreateDuration;
        }

        public TimeSpan ExpireAfterUpdate(int key, string value, TimeSpan currentDuration)
        {
            Interlocked.Increment(ref UpdateCalls);
            OnUpdate?.Invoke(currentDuration);
            return UpdateDuration;
        }

        public TimeSpan ExpireAfterRead(int key, string value, TimeSpan currentDuration)
        {
            int call = Interlocked.Increment(ref ReadCalls);
            OnRead?.Invoke();
            if (ThrowOnRead)
            {
                throw new InvalidOperationException("read callback failed");
            }

            return ReadDurationFactory?.Invoke(call) ?? ReadDuration;
        }
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class RecordingTimerProvider : TimeProvider, IDisposable
    {
        private readonly RecordingTimer _timer = new();
        public override long TimestampFrequency => global::System.Diagnostics.Stopwatch.Frequency;

        public override long GetTimestamp() => 0;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        ) => _timer;

        internal TimeSpan LastDueTime => _timer.LastDueTime;

        public void Dispose() => _timer.Dispose();

        private sealed class RecordingTimer : ITimer
        {
            private readonly object _sync = new();
            private TimeSpan _lastDueTime = Timeout.InfiniteTimeSpan;
            internal TimeSpan LastDueTime
            {
                get
                {
                    lock (_sync)
                    {
                        return _lastDueTime;
                    }
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_sync)
                {
                    _lastDueTime = dueTime;
                }

                return true;
            }

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
