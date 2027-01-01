using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class TimeoutAdversarialTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Test]
    public async Task TimeoutDoesNotReleaseReservationBeforeCancellationCallbackCompletes()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var loaderEntered = Signal();
        var cancellationEntered = Signal();
        var cancellationExited = Signal();
        var cancellationRelease = Signal();
        var backend = Signal<string>();
        var callbackCount = new System.Runtime.CompilerServices.StrongBox<int>();
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(1)
            .LoadTimeout(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .BuildAsyncLoading(Loader);
        Task<string> first = cache.GetAsync(1).AsTask();
        try
        {
            await loaderEntered.Task.WaitAsync(Watchdog, CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(1));
            await WaitForCompletion(first);
            await FluentActions
                .Awaiting(() => first)
                .Should()
                .ThrowExactlyAsync<TimeoutException>();
            await cancellationEntered.Task.WaitAsync(Watchdog);
            backend.TrySetResult("late");
            Func<CacheStatistics> readStatistics = () => cache.Statistics;
            SpinWait
                .SpinUntil(() => readStatistics().InFlightLoads == 0, Watchdog)
                .Should()
                .BeTrue();
            cache.ReservedLoadCount.Should().Be(1);
            Task<string> second = cache.GetAsync(2).AsTask();
            await WaitForCompletion(second);
            await FluentActions
                .Awaiting(() => second)
                .Should()
                .ThrowExactlyAsync<CacheLoadRejectedException>();
            Volatile.Read(ref callbackCount.Value).Should().Be(1);
        }
        finally
        {
            cancellationRelease.TrySetResult(true);
            backend.TrySetResult("late");
            await cancellationExited.Task.WaitAsync(Watchdog, CancellationToken.None);
            await backend.Task.WaitAsync(Watchdog, CancellationToken.None);
        }

        return;
        Task<string> Loader(int key, CancellationToken cancellationToken)
        {
            if (key != 1)
            {
                return Task.FromResult("second");
            }

            cancellationToken.Register(() =>
            {
                Interlocked.Increment(ref callbackCount.Value);
                cancellationEntered.TrySetResult(true);
                cancellationRelease.Task.GetAwaiter().GetResult();
                cancellationExited.TrySetResult(true);
            });
            loaderEntered.TrySetResult(true);
            return backend.Task;
        }
    }

    [Test]
    public async Task SynchronouslyFiringTimeoutTimerDoesNotReadDisposedCancellationSource()
    {
        var clock = new ImmediateFireTimeProvider();
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(1)
            .LoadTimeout(TimeSpan.FromSeconds(1))
            .TimeProvider(clock)
            .BuildAsyncLoading((_, _) => Task.FromResult("value"));
        Task<string> first = cache.GetAsync(1).AsTask();
        await WaitForCompletion(first);
        await FluentActions.Awaiting(() => first).Should().ThrowExactlyAsync<TimeoutException>();
        cache.Statistics.InFlightLoads.Should().Be(0);
        (await cache.GetAsync(2).AsTask().WaitAsync(Watchdog)).Should().Be("value");
    }

    [Test]
    public async Task PostClaimClockFailureCompletesWaiterAndAllowsRetry()
    {
        var clock = new ThrowNextTimestampTimeProvider();
        int hookCalls = 0;
        var loads = new System.Runtime.CompilerServices.StrongBox<int>();
        var hooks = new LoadingCacheTestHooks
        {
            BeforeReadyPublish = () =>
            {
                if (Interlocked.Exchange(ref hookCalls, 1) == 0)
                {
                    clock.ThrowNextTimestamp();
                }
            },
        };
        var builder = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(2)
            .ExpireAfterWrite(TimeSpan.FromMinutes(1))
            .TimeProvider(clock);
        var engine = builder.CreateEngine(hooks, hasFixedLoader: true);
        await using var cache = new AsyncLoadingCache<int, string>(engine, (_, _) =>
            Task.FromResult(Interlocked.Increment(ref loads.Value) == 1 ? "first" : "retry")
        );
        Task<string> first = cache.GetAsync(1).AsTask();
        await WaitForCompletion(first);
        await FluentActions
            .Awaiting(() => first)
            .Should()
            .ThrowExactlyAsync<ControlledTimestampException>();
        Task<string> retry = cache.GetAsync(1).AsTask();
        await WaitForCompletion(retry);
        (await retry).Should().Be("retry");
        Volatile.Read(ref loads.Value).Should().Be(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RefreshFailureSurvivesASecondaryClockFault(bool timeout)
    {
        var clock = new ThrowNextTimestampTimeProvider();
        var backend = Signal<string>();
        var cancellation = Signal();
        await using var cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(1)
            .LoadTimeout(TimeSpan.FromSeconds(1))
            .ExpireAfterWrite(TimeSpan.FromSeconds(2))
            .RefreshAfterWrite(TimeSpan.FromMinutes(1))
            .TimeProvider(clock)
            .BuildAsyncLoading(Load);
        cache.Put(1, "old");
        try
        {
            Task<string> refresh = cache.RefreshAsync(1).AsTask();
            if (timeout)
            {
                // Let the timer establish that the flight has timed out.
                clock.ThrowNextTimestamp(after: 1);
                clock.Advance(TimeSpan.FromSeconds(1));
                await cancellation.Task.WaitAsync(Watchdog);
                cache.Statistics.InFlightLoads.Should().Be(1);
            }
            await WaitForCompletion(refresh);
            refresh
                .Exception!.InnerException.Should()
                .BeOfType(timeout ? typeof(TimeoutException) : typeof(IOException));
            cache.TryGet(1, out var previous).Should().BeTrue();
            previous.Should().Be("old");
        }
        finally
        {
            backend.TrySetResult("late");
        }
        using var watchdog = new CancellationTokenSource(Watchdog);
        // The loader can finish before its timeout callbacks release the reservation.
        while (cache.ReservedLoadCount != 0)
        {
            watchdog.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
        cache.Statistics.InFlightLoads.Should().Be(0);
        clock.Advance(TimeSpan.FromSeconds(timeout ? 1 : 2));
        cache.TryGet(1, out _).Should().BeFalse();
        (await cache.GetAsync(2)).Should().Be("retry");

        Task<string> Load(int key, CancellationToken token)
        {
            if (key == 2)
                return Task.FromResult("retry");
            if (!timeout)
            {
                clock.ThrowNextTimestamp();
                throw new IOException();
            }
            token.Register(() => cancellation.TrySetResult(true));
            return backend.Task;
        }
    }

    [Test]
    public async Task ClockFailureBeforeRefreshPublicationRestoresTheRescuedValue()
    {
        var clock = new ThrowNextTimestampTimeProvider();
        await using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 4,
                ExpireAfterWrite = TimeSpan.FromSeconds(1),
                TimeProvider = clock,
            }
        );
        engine.Put(1, "old");
        var backend = Signal<string>();
        Task<string> refresh = engine
            .RefreshAsync(1, (_, _) => Task.FromResult("unexpected"), (_, _, _) => backend.Task)
            .AsTask();
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            engine.CleanUp();
            engine.EstimatedCount.Should().Be(0);
            engine.Policy.ExpireAfterWrite!.SetDuration(TimeSpan.FromSeconds(2));
            clock.ThrowNextTimestamp();
            backend.SetResult("new");
            await WaitForCompletion(refresh);
            await FluentActions
                .Awaiting(() => refresh)
                .Should()
                .ThrowExactlyAsync<ControlledTimestampException>();
            engine.EstimatedCount.Should().Be(1);
            engine.TryGet(1, out var previous).Should().BeTrue();
            previous.Should().Be("old");
            clock.Advance(TimeSpan.FromSeconds(1));
            engine.CleanUp();
            engine.EstimatedCount.Should().Be(0);
            engine.AssertInvariants();
        }
        finally
        {
            backend.TrySetResult("late");
        }
    }

    [Test]
    public async Task DisposeReleasesActiveLoadTimeoutTimerWithoutWaitingForLoader()
    {
        var timeProvider = new TrackingTimeProvider();
        var loaderEntered = Signal();
        var releaseLoader = Signal<string>();
        IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(4)
            .MaxConcurrentLoads(1)
            .LoadTimeout(TimeSpan.FromHours(1))
            .TimeProvider(timeProvider)
            .BuildAsyncLoading(
                (_, _) =>
                {
                    loaderEntered.TrySetResult(true);
                    return releaseLoader.Task;
                }
            );
        Task<string> pending = cache.GetAsync(1).AsTask();
        try
        {
            await loaderEntered.Task.WaitAsync(Watchdog, CancellationToken.None);
            await cache.DisposeAsync().AsTask().WaitAsync(Watchdog, CancellationToken.None);
            await WaitForCompletion(pending);
            await FluentActions
                .Awaiting(() => pending)
                .Should()
                .ThrowExactlyAsync<ObjectDisposedException>();
            timeProvider.CreatedTimers.Should().ContainSingle();
            timeProvider.CreatedTimers[0].DisposeCount.Should().Be(1);
            timeProvider.CreatedTimers[0].CallbackCount.Should().Be(0);
        }
        finally
        {
            releaseLoader.TrySetResult("late");
            await releaseLoader.Task.WaitAsync(Watchdog, CancellationToken.None);
            await cache.DisposeAsync();
        }
    }

    private static async Task WaitForCompletion(Task task)
    {
        using CancellationTokenSource watchdog = new();
        try
        {
            Task completed = await Task.WhenAny(task, Task.Delay(Watchdog, watchdog.Token));
            completed
                .Should()
                .BeSameAs(task, "the adversarial operation must complete within the watchdog");
        }
        finally
        {
            await watchdog.CancelAsync();
        }
    }

    private static TaskCompletionSource<bool> Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> Signal<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ImmediateFireTimeProvider : TimeProvider
    {
        private long _timestamp;
        private int _fireNext = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = new ImmediateTimer();
            if (dueTime == Timeout.InfiniteTimeSpan || Interlocked.Exchange(ref _fireNext, 0) != 1)
            {
                return timer;
            }

            Interlocked.Add(ref _timestamp, dueTime.Ticks);
            callback(state);
            return timer;
        }

        private sealed class ImmediateTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowNextTimestampTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider _inner = new(DateTimeOffset.UnixEpoch);
        private int _throwNext;
        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override long GetTimestamp()
        {
            if (Volatile.Read(ref _throwNext) > 0 && Interlocked.Decrement(ref _throwNext) == 0)
                throw new ControlledTimestampException();
            return _inner.GetTimestamp();
        }

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        ) => _inner.CreateTimer(callback, state, dueTime, period);

        internal void Advance(TimeSpan amount) => _inner.Advance(amount);

        internal void ThrowNextTimestamp(int after = 0) =>
            Volatile.Write(ref _throwNext, after + 1);
    }

    private sealed class TrackingTimeProvider : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<TrackingTimer> _timers = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => 0;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        internal TrackingTimer[] CreatedTimers
        {
            get
            {
                lock (_sync)
                {
                    return [.. _timers];
                }
            }
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = new TrackingTimer(callback, state);
            lock (_sync)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        internal sealed class TrackingTimer : ITimer
        {
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private int _disposed;
            private int _disposeCount;
            private int _callbackCount;

            internal TrackingTimer(TimerCallback callback, object? state)
            {
                _callback = callback;
                _state = state;
            }

            internal int DisposeCount => Volatile.Read(ref _disposeCount);
            internal int CallbackCount => Volatile.Read(ref _callbackCount);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    return Volatile.Read(ref _disposed) == 0;
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                Interlocked.Increment(ref _callbackCount);
                _callback(_state);
                return true;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref _disposeCount);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ControlledTimestampException : InvalidOperationException
    {
        internal ControlledTimestampException()
            : base("Controlled timestamp failure.") { }
    }
}
