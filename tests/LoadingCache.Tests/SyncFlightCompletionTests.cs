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
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ASynchronousLoaderCannotWaitForItselfFromAnotherThread(
        bool indirect,
        bool dedicatedThread
    )
    {
        ILoadingCache<int, string> cache = null!;
        cache = CacheBuilder
            .Create<int, string>(4)
            .BuildLoading(key =>
            {
                // Key 1 loads itself, or key 2 which then loads key 1.
                int next = indirect && key == 1 ? 2 : 1;
                return Task
                    .Factory.StartNew(
                        // The loader first runs after this assignment.
                        // ReSharper disable once AccessToModifiedClosure
                        () => cache.Get(next),
                        CancellationToken.None,
                        dedicatedThread
                            ? TaskCreationOptions.LongRunning
                            : TaskCreationOptions.None,
                        TaskScheduler.Default
                    )
                    .GetAwaiter()
                    .GetResult();
            });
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

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ASynchronousLoaderLeavesTheCallersContextAsItWouldInAPlainCall(
        bool suppressed
    )
    {
        var ambient = new AsyncLocal<int>();
        await using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string> { MaximumSize = 4 }
        );
        // ReSharper disable once AccessToDisposedClosure
        await Task.Run(() =>
        {
            ambient.Value = 1;
            using (suppressed ? ExecutionContext.SuppressFlow() : default(IDisposable))
            {
                engine.GetOrAdd(1, static _ => "plain");
                ambient.Value.Should().Be(1);
                engine.GetOrAdd(2, _ =>
                {
                    ambient.Value = 2;
                    return "changed";
                });
                ambient.Value.Should().Be(2);
                engine.LoadChain.Current.Should().BeNull();
                ExecutionContext.IsFlowSuppressed().Should().Be(suppressed);
            }
        });
    }

    [Test]
    public async Task EqualKeysInDifferentCachesKeepBothLogicalAncestorsAcrossTasks()
    {
        var options = new CacheEngineOptions<string, string>
        {
            MaximumSize = 4,
            Comparer = StringComparer.OrdinalIgnoreCase,
        };
        await using var outer = new CacheEngine<string, string>(options);
        await using var inner = new CacheEngine<string, string>(options);
        int innerCalls = 0;

        Task<string> pending = outer
            .GetAsync("key", (_, token) => inner.GetAsync("KEY", LoadInner, token).AsTask())
            .AsTask();
        await FluentActions
            .Awaiting(() => pending.WaitAsync(Watchdog))
            .Should()
            .ThrowExactlyAsync<LoadingCacheReentrancyException>();

        innerCalls.Should().Be(1);
        outer.GetOrAdd("key", static _ => "recovered").Should().Be("recovered");
        inner.GetOrAdd("key", static _ => "independent").Should().Be("independent");

        Task<string> LoadInner(string key, CancellationToken token)
        {
            Interlocked.Increment(ref innerCalls);
            return Task.Run(
                () =>
                    outer
                        .GetAsync(key, static (_, _) => Task.FromResult("unexpected"), token)
                        .AsTask(),
                token
            );
        }
    }

    [Test]
    public async Task ASynchronousLoaderPassesItsChainToTheAsyncLoadsItStarts()
    {
        await using var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string> { MaximumSize = 4, MaxConcurrentLoads = 4 }
        );
        Task<string> load = Task.Factory.StartNew(
            // Keep this capture: the load is awaited before the engine is disposed.
            // ReSharper disable AccessToDisposedClosure
            () =>
                engine.GetOrAdd(1, _ =>
                    engine.GetAsync(2, LoadOuterKey).AsTask().GetAwaiter().GetResult()
                ),
            // ReSharper restore AccessToDisposedClosure
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

        await FluentActions
            .Awaiting(() => load.WaitAsync(Watchdog))
            .Should()
            .ThrowExactlyAsync<LoadingCacheReentrancyException>();
        engine.EstimatedCount.Should().Be(0);
        return;

        async Task<string> LoadOuterKey(int key, CancellationToken token)
        {
            await Task.Yield();
            // Keep this capture: the outer load awaits this loader.
            // ReSharper disable once AccessToDisposedClosure
            return await engine.GetAsync(1, static (_, _) => Task.FromResult("inner"), token);
        }
    }
}
