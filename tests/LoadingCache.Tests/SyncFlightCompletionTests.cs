using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class SyncFlightCompletionTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    public void DistinctCompletionsKeepIndependentIdentity()
    {
        object first = new LoadCompletion<string>();
        object second = new LoadCompletion<string>();

        // Keep the same-object comparison: this assertion checks reflexive flight identity, separately from distinct flights.
        // ReSharper disable once EqualExpressionComparison
        first.Equals(first).Should().BeTrue();
        first.Equals(second).Should().BeFalse();
        new HashSet<object> { first, second }
            .Should()
            .HaveCount(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TaskViewIsStableBeforeAndAfterSuccessfulCompletion(bool requestTaskFirst)
    {
        var flight = new LoadCompletion<string>();
        Task<string>? earlyTask = requestTaskFirst ? flight.SharedTask : null;

        flight.SetResult("value");
        flight.ExistingTask.Should().BeSameAs(earlyTask);

        flight.Wait().Should().Be("value");
        Task<string> task = earlyTask ?? flight.SharedTask;
        flight.SharedTask.Should().BeSameAs(task);
        (await task.WaitAsync(Watchdog)).Should().Be("value");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TaskAndMonitorWaitersObserveTheSameFailure(bool requestTaskFirst)
    {
        var flight = new LoadCompletion<string>();
        var failure = new InvalidOperationException("loader failed");
        Task<string>? earlyTask = requestTaskFirst ? flight.SharedTask : null;

        flight.SetError(failure);

        var waitFailure = FluentActions
            .Invoking(flight.Wait)
            .Should()
            .Throw<InvalidOperationException>();
        waitFailure.Which.Should().BeSameAs(failure);
        Task<string> task = earlyTask ?? flight.SharedTask;
        flight.SharedTask.Should().BeSameAs(task);
        var taskFailure = await FluentActions
            .Awaiting(() => task.WaitAsync(Watchdog))
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>();
        taskFailure.Which.Should().BeSameAs(failure);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposalCompletesTaskViewsCreatedBeforeOrAfterIt(bool requestTaskFirst)
    {
        var flight = new LoadCompletion<string>();
        Task<string>? earlyTask = requestTaskFirst ? flight.SharedTask : null;

        flight.SetDisposed();

        Task<string> task = earlyTask ?? flight.SharedTask;
        flight.SharedTask.Should().BeSameAs(task);
        await FluentActions
            .Awaiting(() => task.WaitAsync(Watchdog))
            .Should()
            .ThrowExactlyAsync<ObjectDisposedException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancellationCanBeReplayedWithoutLosingTheLoaderToken(bool requestTaskFirst)
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var flight = new LoadCompletion<string>();
        var mirror = requestTaskFirst ? flight.SharedTask : null;
        flight.SetError(new OperationCanceledException(cancel.Token), canceled: true);
        flight.SetResult("ignored");
        flight.ExistingTask.Should().BeSameAs(mirror);
        var error = await FluentActions
            .Awaiting(() => flight.SharedTask)
            .Should()
            .ThrowAsync<OperationCanceledException>();
        error.Which.CancellationToken.Should().Be(cancel.Token);
        flight.SharedTask.IsCanceled.Should().BeTrue();
    }

    [Test]
    public async Task ConcurrentTaskRequestsShareOneCompletion()
    {
        var flight = new LoadCompletion<string>();
        using var start = new ManualResetEventSlim();
        Task<object>[] requests =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(_ =>
                    Task.Factory.StartNew<object>(
                        () =>
                        {
                            // Keep the shared start gate: Task.WhenAll joins every requester before the gate is disposed.
                            // ReSharper disable once AccessToDisposedClosure
                            start.Wait(Watchdog).Should().BeTrue();
                            return flight.SharedTask;
                        },
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    )
                ),
        ];

        start.Set();
        flight.SetResult("value");
        object[] tasks = await Task.WhenAll(requests).WaitAsync(Watchdog);
        tasks.Should().OnlyContain(task => ReferenceEquals(task, flight.SharedTask));
        (await flight.SharedTask.WaitAsync(Watchdog)).Should().Be("value");
    }

    [Test]
    public async Task SynchronousLoaderReentrancyFlowsThroughTaskRun()
    {
        ILoadingCache<int, string> cache = null!;
        cache = CacheBuilder
            .Create<int, string>(4)
            // Keep the self-reference: invocation follows assignment and must re-enter this same cache to test inherited load-chain detection.
            // ReSharper disable once AccessToModifiedClosure
            .BuildLoading(key => Task.Run(() => cache.Get(key)).GetAwaiter().GetResult());
        using (cache)
        {
            Task<string> load = Task.Factory.StartNew(
                () => cache.Get(1),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            await FluentActions
                .Awaiting(() => load.WaitAsync(Watchdog))
                .Should()
                .ThrowExactlyAsync<LoadingCacheReentrancyException>();
        }
    }
}
