using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class AsyncLoadOwnershipTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    // Scheduling an asynchronous continuation calls Post on the producer.
    // Its implementation may synchronously wait for an independent write.
    private sealed class RequestContext(Action posted) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            posted();
            base.Post(callback, state);
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task CompletingARequestPostsAfterReleasingTheKey(
        [Matrix(false, true)] bool cancellable,
        [Matrix(false, true)] bool failure
    )
    {
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int> { MaximumSize = 1024 }
        );
        var backend = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var caller = new CancellationTokenSource();
        var request = engine
            .GetAsync(1, (_, _) => backend.Task, cancellable ? caller.Token : default)
            .AsTask();
        var posted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int> response = CapturePost(request, () =>
            posted.TrySetResult(engine.IsCoordinationLockHeldForTesting)
        );
        if (failure)
        {
            backend.SetException(new TestException());
            await FluentActions
                .Awaiting(() => response.WaitAsync(Timeout))
                .Should()
                .ThrowExactlyAsync<TestException>();
        }
        else
        {
            backend.SetResult(42);
            (await response.WaitAsync(Timeout)).Should().Be(42);
        }
        (await posted.Task.WaitAsync(Timeout)).Should().BeFalse();
        engine.ReservedLoadCount.Should().Be(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShutdownCanFinishDeliveryWhileAContinuationIsBeingScheduled(bool crowded)
    {
        await using var held = new BlockingTestHook(Timeout);
        using var caller = new CancellationTokenSource();
        using var blocker = new CancellationTokenSource();
        var flight = new LoadCompletion<int>();
        var waiter = crowded
            ? flight.WaitContendedAsync(caller.Token)
            : flight.WaitAsync(caller.Token);
        var response = CapturePost(
            crowded ? flight.WaitAsync(blocker.Token) : flight.SharedTask,
            held.Invoke
        );
        var publish = Task.Run(() => flight.SetResult(35));
        try
        {
            await held.Entered.WaitAsync(Timeout);
            await caller.CancelAsync();
            // Model a shutdown snapshot taken before the result won.
            await Task.Run(flight.SetDisposed).WaitAsync(Timeout);
            (await waiter.WaitAsync(Timeout)).Should().Be(35);
        }
        finally
        {
            held.Release();
            await publish.WaitAsync(Timeout);
        }
        (await response.WaitAsync(Timeout)).Should().Be(35);
        held.TimedOut.Should().BeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShutdownDeliversTheSelectedBatchWhileASiblingIsPosting(bool fail)
    {
        await using var held = new BlockingTestHook(Timeout);
        await using var cache = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int> { MaximumSize = 32, SupportsBulkLoading = true }
        );
        var backend = new TaskCompletionSource<IReadOnlyDictionary<int, int>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var batch = cache
            .GetAllAsync(Reject, null, (_, _) => backend.Task, [1, 2], CancellationToken.None)
            .AsTask();
        cache.TryGetTask(1, out var first).Should().BeTrue();
        cache.TryGetTask(2, out var second).Should().BeTrue();
        var response = CapturePost(first!, held.Invoke);
        if (fail)
            backend.SetException(new TestException());
        else
            backend.SetResult(new Dictionary<int, int> { [1] = 11, [2] = 22 });
        try
        {
            await held.Entered.WaitAsync(Timeout);
            await Task.Run(() => cache.DisposeAsync().AsTask()).WaitAsync(Timeout);
            second!.IsCompleted.Should().BeTrue();
            if (fail)
            {
                await FluentActions
                    .Awaiting(() => second)
                    .Should()
                    .ThrowExactlyAsync<TestException>();
                await FluentActions
                    .Awaiting(() => batch.WaitAsync(Timeout))
                    .Should()
                    .ThrowExactlyAsync<TestException>();
            }
            else
            {
                (await second).Should().Be(22);
                (await batch.WaitAsync(Timeout)).Values.Should().Equal(11, 22);
            }
        }
        finally
        {
            held.Release();
        }
        if (fail)
            await FluentActions
                .Awaiting(() => response.WaitAsync(Timeout))
                .Should()
                .ThrowExactlyAsync<TestException>();
        else
            (await response.WaitAsync(Timeout)).Should().Be(11);
        held.TimedOut.Should().BeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplacingACancellingRegistrationPostsOutsideTheFlight(bool interleaved)
    {
        await using var held = new BlockingTestHook(Timeout);
        using var caller = new CancellationTokenSource();
        var flight = new LoadCompletion<int>();
        using var before = new CancellationTokenSource();
        using var after = new CancellationTokenSource();
        var first = flight.WaitAsync(before.Token);
        var original = flight.WaitAsync(caller.Token);
        var last = interleaved ? flight.WaitAsync(after.Token) : null;
        var posted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var response = CapturePost(original, () => posted.TrySetResult(Monitor.IsEntered(flight)));

        // Cancellation callbacks run newest first. The token is already
        // cancelled but the existing registration can still be removed.
        await using var gate = caller.Token.Register(held.Invoke);
        var cancel = caller.CancelAsync();
        try
        {
            await held.Entered.WaitAsync(Timeout);
            var next = flight.WaitAsync(caller.Token);
            next.Should().BeSameAs(original);
            await AssertCanceled(next, caller.Token);
            await AssertCanceled(response, caller.Token);
            (await posted.Task.WaitAsync(Timeout)).Should().BeFalse();
        }
        finally
        {
            held.Release();
            await cancel.WaitAsync(Timeout);
        }
        flight.SetResult(17);
        (await first.WaitAsync(Timeout)).Should().Be(17);
        if (last is not null)
            (await last.WaitAsync(Timeout)).Should().Be(17);
        held.TimedOut.Should().BeFalse();
        (await flight.SharedTask).Should().Be(17);
    }

    private static Task<int> CapturePost(Task<int> request, Action posted)
    {
        var prior = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new RequestContext(posted));
            return AwaitOnRequestContext(request);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prior);
        }

        static async Task<int> AwaitOnRequestContext(Task<int> value) =>
            await value.ConfigureAwait(true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task JoiningARunningLoadDoesNotWaitForTheDirectoryWriter(
        bool timed,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Timeout);
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 512,
                RecordStatistics = true,
                ExpireAfterWrite = timed ? TimeSpan.FromHours(1) : null,
                TestHooks = new LoadingCacheTestHooks { BeforeDirectorySwap = held.Invoke },
            }
        );
        var backend = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var owner = engine.GetAsync(0, (_, _) => backend.Task, CancellationToken.None).AsTask();
        var writer = Task.Run(
            () =>
            {
                for (int key = 1; key < 64; key++)
                    engine.Put(key, key);
            },
            CancellationToken.None
        );
        using var request = new CancellationTokenSource();
        try
        {
            await held.Entered.WaitAsync(Timeout, cancellationToken);
            var joined = await Task.Run(
                    () =>
                        (
                            Shared: engine.GetAsync(0, Reject, CancellationToken.None).AsTask(),
                            Cancelable: engine.GetAsync(0, Reject, request.Token).AsTask()
                        ),
                    CancellationToken.None
                )
                .WaitAsync(Timeout, cancellationToken);
            joined.Shared.Should().BeSameAs(owner);
            await request.CancelAsync();
            await AssertCanceled(joined.Cancelable, request.Token);
            owner.IsCompleted.Should().BeFalse();
        }
        finally
        {
            held.Release();
            await writer.WaitAsync(Timeout, CancellationToken.None);
            backend.TrySetResult(42);
        }
        (await owner.WaitAsync(Timeout, cancellationToken)).Should().Be(42);
        held.TimedOut.Should().BeFalse();
        engine.GetStatistics().CoalescedWaiters.Should().Be(2);
        engine.GetStatistics().LoadsStarted.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BatchCanJoinBeforeASingleLoaderReturnsItsTask(
        bool replace,
        CancellationToken cancellationToken
    )
    {
        await using var prefix = new BlockingTestHook(Timeout);
        await using var engine = CacheBuilder
            .Create<int, int>(16)
            .MaxConcurrentLoads(2)
            .MaxPendingLoadKeys(3)
            .MaximumBulkKeys(3)
            .CreateEngine(hasFixedLoader: true, isAsync: true);
        var group = new TaskCompletionSource<IReadOnlyDictionary<int, int>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var installer = Task.Run(
            () =>
                engine.GetAsync(
                    1,
                    (_, _) =>
                    {
                        prefix.Invoke();
                        return Task.FromResult(101);
                    },
                    CancellationToken.None
                ),
            CancellationToken.None
        );
        Task<IReadOnlyDictionary<int, int>> batch;
        Task<int>? single;
        try
        {
            await prefix.Entered.WaitAsync(Timeout, cancellationToken);
            engine.ReservedLoadCount.Should().Be(1);
            await FluentActions
                .Awaiting(() =>
                    engine
                        .GetAllAsync(
                            Reject,
                            null,
                            (_, _) => group.Task,
                            [2, 3, 4],
                            CancellationToken.None
                        )
                        .AsTask()
                )
                .Should()
                .ThrowAsync<CacheLoadRejectedException>();
            int[]? requested = null;
            batch = engine
                .GetAllAsync(
                    Reject,
                    null,
                    (keys, _) =>
                    {
                        requested = [.. keys];
                        return group.Task;
                    },
                    [1, 2, 3],
                    CancellationToken.None
                )
                .AsTask();
            requested.Should().Equal(2, 3);
            engine.TryGetTask(1, out single).Should().BeTrue();
            single!.IsCompleted.Should().BeFalse();
            engine.ReservedLoadCount.Should().Be(2);
            if (replace)
                engine.Put(1, 404);
            engine.AssertInvariants();
        }
        finally
        {
            prefix.Release();
            group.TrySetResult(new Dictionary<int, int> { [2] = 202, [3] = 303 });
        }

        var installed = (await installer.WaitAsync(Timeout, cancellationToken)).AsTask();
        installed.Should().BeSameAs(single);
        (await installed.WaitAsync(Timeout, cancellationToken)).Should().Be(101);
        var result = await batch.WaitAsync(Timeout, cancellationToken);
        result
            .Should()
            .Equal(
                new Dictionary<int, int>
                {
                    [1] = 101,
                    [2] = 202,
                    [3] = 303,
                }
            );
        (await engine.GetAsync(1, Reject, cancellationToken)).Should().Be(replace ? 404 : 101);
        engine.ReservedLoadCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OutOfOrderCompletionPreservesSingleRefreshAndBulkMappings(
        bool fail,
        CancellationToken cancellationToken
    )
    {
        await using var engine = CacheBuilder
            .Create<int, int>(16)
            .MaxPendingLoadKeys(8)
            .MaximumBulkKeys(8)
            .CreateEngine(hasFixedLoader: true, isAsync: true);
        var first = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var second = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var reload = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var group = new TaskCompletionSource<IReadOnlyDictionary<int, int>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        engine.Put(3, 3);
        var a = engine.GetAsync(1, (_, _) => first.Task, CancellationToken.None).AsTask();
        var b = engine.GetAsync(2, (_, _) => second.Task, CancellationToken.None).AsTask();
        var refresh = engine
            .RefreshAsync(3, Reject, (_, _, _) => reload.Task, CancellationToken.None)
            .AsTask();
        var batch = engine
            .GetAllAsync(Reject, null, (_, _) => group.Task, [4, 5], CancellationToken.None)
            .AsTask();
        var joined = engine.GetAsync(5, Reject, CancellationToken.None).AsTask();
        try
        {
            engine.ReservedLoadCount.Should().Be(4);
            engine.AssertInvariants();
            first.SetResult(10);
            (await a.WaitAsync(Timeout, cancellationToken)).Should().Be(10);
            second.SetResult(20);
            (await b.WaitAsync(Timeout, cancellationToken)).Should().Be(20);
            engine.ReservedLoadCount.Should().Be(2);
            engine.AssertInvariants();
            engine.Put(4, 400);
            if (fail)
            {
                group.SetException(new TestException());
                await FluentActions
                    .Awaiting(() => batch.WaitAsync(Timeout, cancellationToken))
                    .Should()
                    .ThrowAsync<TestException>();
                await FluentActions
                    .Awaiting(() => joined.WaitAsync(Timeout, cancellationToken))
                    .Should()
                    .ThrowAsync<TestException>();
                engine.TryGetTask(5, out _).Should().BeFalse();
            }
            else
            {
                group.SetResult(new Dictionary<int, int> { [4] = 40, [5] = 50 });
                (await batch.WaitAsync(Timeout, cancellationToken))[4].Should().Be(40);
                (await joined.WaitAsync(Timeout, cancellationToken)).Should().Be(50);
                (await engine.GetAsync(5, Reject, CancellationToken.None)).Should().Be(50);
            }
            (await engine.GetAsync(4, Reject, CancellationToken.None)).Should().Be(400);
            reload.SetResult(30);
            (await refresh.WaitAsync(Timeout, cancellationToken)).Should().Be(30);
            (await engine.GetAsync(3, Reject, CancellationToken.None)).Should().Be(30);
            engine.CleanUp();
            engine.AssertInvariants();
        }
        finally
        {
            first.TrySetCanceled(CancellationToken.None);
            second.TrySetCanceled(CancellationToken.None);
            reload.TrySetCanceled(CancellationToken.None);
            group.TrySetCanceled(CancellationToken.None);
        }
    }

    private static Task<int> Reject(int key, CancellationToken token) =>
        throw new InvalidOperationException();

    [Test]
    public async Task RemovalDeliveryDoesNotHoldTheLoadPermitOrTaskView(CancellationToken token)
    {
        await using var delivery = new BlockingTestHook(Timeout);
        await using var cache = CacheBuilder
            .Create<int, int>(1)
            .MaxConcurrentLoads(1)
            .RemovalListener(_ => delivery.Invoke())
            .RecordStatistics()
            .BuildAsyncLoading(static (key, _) => Task.FromResult(key));
        try
        {
            (await cache.GetAsync(1, token)).Should().Be(1);
            (await cache.GetAsync(2, token)).Should().Be(2);
            cache.CleanUp();
            await delivery.Entered.WaitAsync(Timeout, token);
            cache.ReservedLoadCount.Should().Be(0);
            cache.TryGetTask(2, out var ready).Should().BeTrue();
            ready!.IsCompletedSuccessfully.Should().BeTrue();
            (await cache.GetAsync(3, token)).Should().Be(3);
            cache.Statistics.LoadSuccesses.Should().Be(3);
        }
        finally
        {
            delivery.Release();
        }
        delivery.TimedOut.Should().BeFalse();
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, true, true)]
    [Arguments(true, false, true)]
    public async Task TaskViewsAndRefreshJoinBeforeTheLoaderReturnsATask(
        bool suspend,
        bool viewFirst,
        bool notify,
        CancellationToken cancellationToken
    )
    {
        await using var prefix = new BlockingTestHook(Timeout);
        var backend = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int calls = 0;
        CancellationToken loaderToken = default;
        var builder = CacheBuilder
            .Create<string, int>(8)
            .Comparer(StringComparer.OrdinalIgnoreCase)
            .MaxConcurrentLoads(1)
            .RecordStatistics();
        if (notify)
            builder.RemovalListener(static _ => { });
        await using var cache = builder.BuildAsyncLoading(
            (_, token) =>
            {
                Interlocked.Increment(ref calls);
                loaderToken = token;
                prefix.Invoke();
                return suspend ? backend.Task : Task.FromResult(101);
            }
        );
        var installer = Task.Run(
            () => cache.GetAsync("key", CancellationToken.None),
            CancellationToken.None
        );
        Task<int>? first = null;
        Task<int>? installed = null;
        try
        {
            await prefix.Entered.WaitAsync(Timeout, cancellationToken);
            if (viewFirst)
                cache.TryGetTask("KEY", out first).Should().BeTrue();
            var refresh = cache.RefreshAsync("Key", CancellationToken.None).AsTask();
            if (!viewFirst)
                cache.TryGetTask("KEY", out first).Should().BeTrue();
            refresh.Should().BeSameAs(first);
            refresh.IsCompleted.Should().BeFalse();
            cache.ReservedLoadCount.Should().Be(1);
            cache.Statistics.InFlightLoads.Should().Be(1);
            using var caller = new CancellationTokenSource();
            var canceled = cache.GetAsync("KEY", caller.Token).AsTask();
            await caller.CancelAsync();
            await FluentActions
                .Awaiting(() => canceled.WaitAsync(Timeout, cancellationToken))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            loaderToken.IsCancellationRequested.Should().BeFalse();
            prefix.Release();
            installed = (await installer.WaitAsync(Timeout, cancellationToken)).AsTask();
            installed.IsCompleted.Should().Be(!suspend);
            installed.Should().BeSameAs(first);
        }
        finally
        {
            prefix.Release();
            backend.TrySetResult(101);
        }

        (await installed!.WaitAsync(Timeout, cancellationToken)).Should().Be(101);
        (await first!.WaitAsync(Timeout, cancellationToken)).Should().Be(101);
        cache.TryGetTask("key", out var ready).Should().BeTrue();
        ready.Should().BeSameAs(first);
        cache.ReservedLoadCount.Should().Be(0);
        cache.Statistics.LoadSuccesses.Should().Be(1);
        cache.Statistics.CoalescedWaiters.Should().Be(2);
        calls.Should().Be(1);
        prefix.TimedOut.Should().BeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancelingTheInstallerAfterSuspensionLeavesTheReservationWithTheBackend(
        bool replace,
        CancellationToken cancellationToken
    )
    {
        var backend = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var caller = new CancellationTokenSource();
        CancellationToken loaderToken = default;
        await using var cache = CacheBuilder
            .Create<int, int>(8)
            .MaxConcurrentLoads(1)
            .RecordStatistics()
            .BuildAsyncLoading(
                (_, token) =>
                {
                    loaderToken = token;
                    return backend.Task;
                }
            );
        var installer = cache.GetAsync(1, caller.Token).AsTask();
        Task<int>? joined = null;
        try
        {
            installer.IsCompleted.Should().BeFalse();
            cache.TryGetTask(1, out joined).Should().BeTrue();
            await caller.CancelAsync();
            await FluentActions
                .Awaiting(() => installer.WaitAsync(Timeout, cancellationToken))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            if (replace)
                cache.Put(1, 201);
            joined!.IsCompleted.Should().BeFalse();
            cache.ReservedLoadCount.Should().Be(1);
            loaderToken.IsCancellationRequested.Should().BeFalse();
            await FluentActions
                .Awaiting(() => cache.GetAsync(2, cancellationToken).AsTask())
                .Should()
                .ThrowAsync<CacheLoadRejectedException>();
        }
        finally
        {
            backend.TrySetResult(101);
        }
        (await joined!.WaitAsync(Timeout, cancellationToken)).Should().Be(101);
        cache.TryGet(1, out var resident).Should().BeTrue();
        resident.Should().Be(replace ? 201 : 101);
        cache.ReservedLoadCount.Should().Be(0);
        cache.Statistics.LoadSuccesses.Should().Be(1);
        cache.Statistics.LoadCancellations.Should().Be(0);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DetachedAsyncPrefixCannotPublishOrReturnItsPermitEarly(
        bool clear,
        bool fail,
        CancellationToken cancellationToken
    )
    {
        await using var prefix = new BlockingTestHook(Timeout);
        await using var cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(1)
            .BuildAsync();
        var owner = Task.Run(
            () =>
                cache
                    .GetOrAddAsync(
                        1,
                        (_, _) =>
                        {
                            prefix.Invoke();
                            if (fail)
                                throw new TestException();
                            return Task.FromResult("stale");
                        },
                        CancellationToken.None
                    )
                    .AsTask(),
            CancellationToken.None
        );
        try
        {
            await prefix.Entered.WaitAsync(Timeout, cancellationToken);
            if (clear)
                cache.Clear();
            else
                cache.Invalidate(1).Should().BeTrue();
            cache.Put(1, "new");
            await FluentActions
                .Awaiting(() =>
                    cache
                        .GetOrAddAsync(2, static (_, _) => Task.FromResult("no"), cancellationToken)
                        .AsTask()
                )
                .Should()
                .ThrowAsync<CacheLoadRejectedException>();
            cache.ReservedLoadCount.Should().Be(1);
        }
        finally
        {
            prefix.Release();
        }
        if (fail)
            await FluentActions
                .Awaiting(() => owner.WaitAsync(Timeout, cancellationToken))
                .Should()
                .ThrowAsync<TestException>();
        else
            (await owner.WaitAsync(Timeout, cancellationToken)).Should().Be("stale");
        cache.ReservedLoadCount.Should().Be(0);
        cache.TryGet(1, out var current).Should().BeTrue();
        current.Should().Be("new");
        prefix.TimedOut.Should().BeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShutdownReleasesObserversAndKeepsThePrefixCharged(
        bool observe,
        CancellationToken cancellationToken
    )
    {
        await using var prefix = new BlockingTestHook(Timeout);
        await using var cache = CacheBuilder
            .Create<int, int>(8)
            .BuildAsyncLoading(
                (_, _) =>
                {
                    prefix.Invoke();
                    return Task.FromResult(101);
                }
            );
        var owner = Task.Run(
            () => cache.GetAsync(1, CancellationToken.None).AsTask(),
            CancellationToken.None
        );
        try
        {
            await prefix.Entered.WaitAsync(Timeout, cancellationToken);
            Task<int>? task = null;
            if (observe)
                cache.TryGetTask(1, out task).Should().BeTrue();
            await cache.DisposeAsync().AsTask().WaitAsync(Timeout, cancellationToken);
            if (task is not null)
                await FluentActions
                    .Awaiting(() => task.WaitAsync(Timeout, cancellationToken))
                    .Should()
                    .ThrowAsync<ObjectDisposedException>();
            cache.ReservedLoadCount.Should().Be(1);
        }
        finally
        {
            prefix.Release();
        }
        await FluentActions
            .Awaiting(() => owner.WaitAsync(Timeout, cancellationToken))
            .Should()
            .ThrowAsync<ObjectDisposedException>();
        cache.ReservedLoadCount.Should().Be(0);
        prefix.TimedOut.Should().BeFalse();
    }

    [Test]
    [Arguments("throw")]
    [Arguments("fault")]
    [Arguments("cancel")]
    [Arguments("null-task")]
    [Arguments("null-value")]
    public async Task ObserverOfAFailedPrefixGetsTheSameTerminalTaskAndCanRetry(string failure)
    {
        await using var cache = CacheBuilder
            .Create<int, string>(32)
            .RecordStatistics()
            .BuildAsync();
        Task<string>? observed = null;
        var installer = cache
            .GetOrAddAsync(1, (_, _) =>
            {
                cache.TryGetTask(1, out observed).Should().BeTrue();
                return failure switch
                {
                    "throw" => throw new TestException(),
                    "fault" => Task.FromException<string>(new TestException()),
                    "cancel" => Task.FromCanceled<string>(new CancellationToken(true)),
                    "null-task" => null!,
                    _ => Task.FromResult<string>(null!),
                };
            })
            .AsTask();
        installer.Should().BeSameAs(observed);
        var outcome = FluentActions.Awaiting(() => installer.WaitAsync(Timeout));
        if (failure == "cancel")
            await outcome.Should().ThrowAsync<OperationCanceledException>();
        else if (failure is "throw" or "fault")
            await outcome.Should().ThrowAsync<TestException>();
        else
            await outcome.Should().ThrowAsync<InvalidOperationException>();
        cache.ReservedLoadCount.Should().Be(0);
        cache.Statistics.LoadCancellations.Should().Be(failure == "cancel" ? 1 : 0);
        cache.Statistics.LoadFailures.Should().Be(failure == "cancel" ? 0 : 1);
        cache.TryGetTask(1, out _).Should().BeFalse();
        (await cache.GetOrAddAsync(1, static (_, _) => Task.FromResult("retry")))
            .Should()
            .Be("retry");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InlinePublicationRestoresTheBackendCompletionContext(bool fail)
    {
        var context = new AsyncLocal<string>();
        // A backend is allowed to run its continuations inside SetResult.
        var backend = new TaskCompletionSource<int>(TaskCreationOptions.None);
        await using var cache = CacheBuilder
            .CreateWeighted<int, int>(64, 32, (_, _) =>
            {
                context.Value = "weigher";
                if (fail)
                    throw new TestException();
                return 1;
            })
            .BuildAsyncLoading((_, _) => backend.Task);
        Task<int> pending = cache.GetAsync(1).AsTask();
        pending.IsCompleted.Should().BeFalse();
        string? observed = await Task.Run(() =>
        {
            context.Value = "backend";
            backend.SetResult(101);
            return context.Value;
        });
        if (fail)
            await FluentActions
                .Awaiting(() => pending.WaitAsync(Timeout))
                .Should()
                .ThrowAsync<TestException>();
        else
            (await pending.WaitAsync(Timeout)).Should().Be(101);
        observed.Should().Be("backend");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ACompletedBackendKeepsFlowChangesInsidePublication(bool suppressed)
    {
        var context = new AsyncLocal<int> { Value = 1 };
        bool? loaderFlow = null;
        bool? publicationFlow = null;
        await using var cache = CacheBuilder
            .CreateWeighted<int, int>(64, 32, (_, _) =>
            {
                publicationFlow = ExecutionContext.IsFlowSuppressed();
                ExecutionContext.RestoreFlow();
                context.Value = 2;
                return 1;
            })
            .BuildAsyncLoading(
                (key, _) =>
                {
                    loaderFlow = ExecutionContext.IsFlowSuppressed();
                    return Task.FromResult(key);
                }
            );

        Task<int> result;
        using (suppressed ? ExecutionContext.SuppressFlow() : default(IDisposable))
        {
            result = cache.GetAsync(1).AsTask();
            ExecutionContext.IsFlowSuppressed().Should().Be(suppressed);
            context.Value.Should().Be(1);
        }
        (await result.WaitAsync(Timeout)).Should().Be(1);
        loaderFlow.Should().Be(suppressed);
        publicationFlow.Should().BeTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AsyncPublicationIsolatesTheWeigherFromTheCaller(bool fail)
    {
        var context = new AsyncLocal<int> { Value = 1 };
        int calls = 0;
        await using var cache = CacheBuilder
            .CreateWeighted<int, int>(64, 32, (_, _) =>
            {
                context.Value = 2;
                calls++;
                if (fail)
                    throw new OperationCanceledException();
                return 1;
            })
            .RecordStatistics()
            .BuildAsyncLoading(static (_, _) => Task.FromResult(101));
        var result = cache.GetAsync(1).AsTask();
        context.Value.Should().Be(1);
        if (fail)
        {
            await FluentActions
                .Awaiting(() => result.WaitAsync(Timeout))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            cache.Statistics.LoadFailures.Should().Be(1);
            cache.Statistics.LoadCancellations.Should().Be(0);
            cache.TryGet(1, out _).Should().BeFalse();
        }
        else
            (await result.WaitAsync(Timeout)).Should().Be(101);
        calls.Should().Be(1);
        cache.ReservedLoadCount.Should().Be(0);
    }

    [Test]
    [Arguments("success")]
    [Arguments("canceled")]
    [Arguments("failed")]
    public async Task RemovingIndividualWaitersPreservesTheOtherResults(string outcome)
    {
        using var first = new CancellationTokenSource();
        using var keep = new CancellationTokenSource();
        using var remove = new CancellationTokenSource();
        using var backend = new CancellationTokenSource();
        var gate = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cache = CacheBuilder
            .Create<int, int>(1024)
            .RecordStatistics()
            .BuildAsyncLoading(
                (_, _) =>
                {
                    // The first caller is canceled between installation and registration.
                    first.Cancel();
                    return gate.Task;
                }
            );

        var installer = cache.GetAsync(1, first.Token).AsTask();
        await AssertCanceled(installer, first.Token);
        var waiters = new Task<int>[7];
        for (int i = 0; i < waiters.Length; i++)
            waiters[i] = cache.GetAsync(1, i % 2 == 0 ? remove.Token : keep.Token).AsTask();
        cache.TryGetTask(1, out var shared).Should().BeTrue();
        await remove.CancelAsync();
        for (int i = 0; i < waiters.Length; i += 2)
            await AssertCanceled(waiters[i], remove.Token);
        shared!.IsCompleted.Should().BeFalse();
        cache.ReservedLoadCount.Should().Be(1);

        if (outcome == "success")
            gate.SetResult(41);
        else if (outcome == "failed")
            gate.SetException(new TestException());
        else
        {
            await backend.CancelAsync();
            gate.SetCanceled(backend.Token);
        }

        foreach (var task in waiters.Where((_, i) => i % 2 != 0).Prepend(shared!))
        {
            if (outcome == "success")
                (await task.WaitAsync(Timeout)).Should().Be(41);
            else if (outcome == "failed")
                await FluentActions
                    .Awaiting(() => task.WaitAsync(Timeout))
                    .Should()
                    .ThrowAsync<TestException>();
            else
                await AssertCanceled(task, backend.Token);
        }
        await keep.CancelAsync();
        cache.Statistics.LoadsStarted.Should().Be(1);
        cache.Statistics.CoalescedWaiters.Should().Be(7);
        cache.ReservedLoadCount.Should().Be(0);
    }

    [Test]
    public async Task CallersCanJoinAndCancelWhileTheFlightMonitorIsBusy()
    {
        var flight = new LoadCompletion<int>();
        var callers = Enumerable.Range(0, 20).Select(_ => new CancellationTokenSource()).ToArray();
        try
        {
            await using var held = new BlockingTestHook(Timeout);
            var owner = Task.Run(() =>
            {
                lock (flight)
                    held.Invoke();
            });
            Task<int>[] waits;
            try
            {
                await held.Entered.WaitAsync(Timeout);
                // Another registration can be blocked inside a shared token
                // source. The first independent group must also make progress.
                waits = await Task.Run(() =>
                        callers.Select(caller => flight.WaitAsync(caller.Token)).ToArray()
                    )
                    .WaitAsync(Timeout / 2);
                await callers[^1].CancelAsync().WaitAsync(Timeout / 2);
                await AssertCanceled(waits[^1], callers[^1].Token);
            }
            finally
            {
                held.Release();
                await owner.WaitAsync(Timeout);
            }
            held.TimedOut.Should().BeFalse();
            flight.SetResult(42);
            foreach (var other in waits[..^1])
                (await other.WaitAsync(Timeout)).Should().Be(42);
        }
        finally
        {
            foreach (var caller in callers)
                caller.Dispose();
        }
    }

    [Test]
    public async Task CreatingGroupsDuringCommitCannotStrandAWaiter()
    {
        const int rounds = 128;
        var flights = Enumerable.Range(0, rounds).Select(_ => new LoadCompletion<int>()).ToArray();
        using var start = new Barrier(3);
        using var caller = new CancellationTokenSource();

        Task<Task<int>[]> Join() =>
            Task.Factory.StartNew(
                () =>
                {
                    var waits = new Task<int>[rounds];
                    for (int i = 0; i < rounds; i++)
                    {
                        start.SignalAndWait(Timeout).Should().BeTrue();
                        waits[i] = flights[i].WaitContendedAsync(caller.Token);
                    }
                    return waits;
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
        var joined = Task.WhenAll(Join(), Join());
        for (int i = 0; i < rounds; i++)
        {
            start.SignalAndWait(Timeout).Should().BeTrue();
            flights[i].SetResult(i);
        }
        foreach (var waits in await joined.WaitAsync(Timeout))
            (await Task.WhenAll(waits).WaitAsync(Timeout))
                .Should()
                .Equal(Enumerable.Range(0, rounds));
    }

    [Test]
    [Arguments("success")]
    [Arguments("failure")]
    [Arguments("canceled")]
    public async Task ACommittedOutcomeWinsAcrossRegistrationGroups(string outcome)
    {
        var flight = new LoadCompletion<int>();
        using var before = new CancellationTokenSource();
        using var after = new CancellationTokenSource();
        using var backend = new CancellationTokenSource();
        var sources = Enumerable.Range(0, 20).Select(_ => new CancellationTokenSource()).ToArray();
        try
        {
            var first = flight.WaitAsync(before.Token);
            var active = sources.Select(source => flight.WaitAsync(source.Token)).ToList();
            // Each caller joins with both tokens. The first cancellation
            // must unlink from every list, including the original one.
            var joins = await Task.WhenAll(
                    Enumerable
                        .Range(0, 6)
                        .Select(_ =>
                            Task.Factory.StartNew(
                                () =>
                                    (
                                        Early: flight.WaitContendedAsync(before.Token),
                                        Late: flight.WaitAsync(after.Token)
                                    ),
                                CancellationToken.None,
                                TaskCreationOptions.LongRunning,
                                TaskScheduler.Default
                            )
                        )
                )
                .WaitAsync(Timeout);
            await before.CancelAsync();
            await AssertCanceled(first, before.Token);
            foreach (var join in joins)
            {
                await AssertCanceled(join.Early, before.Token);
                active.Add(join.Late);
            }

            await backend.CancelAsync();
            Exception? error = outcome switch
            {
                "failure" => new TestException(),
                "canceled" => new OperationCanceledException(backend.Token),
                _ => null,
            };
            flight.Commit(37, error, outcome == "canceled");
            await after.CancelAsync();
            foreach (var source in sources)
                await source.CancelAsync();
            active.Should().OnlyContain(task => !task.IsCompleted);
            flight.Deliver();

            foreach (var task in active)
            {
                if (outcome == "canceled")
                    await AssertCanceled(task, backend.Token);
                else if (outcome == "failure")
                    task.Exception!.InnerException.Should().BeSameAs(error);
                else
                    (await task.WaitAsync(Timeout)).Should().Be(37);
            }
        }
        finally
        {
            foreach (var source in sources)
                source.Dispose();
        }
    }

    [Test]
    public async Task IndependentCancellationsPreserveTheRestOfALargeFlight()
    {
        var flight = new LoadCompletion<int>();
        var sources = Enumerable.Range(0, 48).Select(_ => new CancellationTokenSource()).ToArray();
        try
        {
            var tasks = sources.Select(source => flight.WaitAsync(source.Token)).ToArray();
            var repeat = flight.WaitAsync(sources[0].Token);
            for (int i = 0; i < sources.Length; i += 2)
            {
                await sources[i].CancelAsync();
                await AssertCanceled(tasks[i], sources[i].Token);
            }
            await AssertCanceled(repeat, sources[0].Token);
            flight.SharedTask.IsCompleted.Should().BeFalse();
            flight.SetResult(71);
            for (int i = 1; i < tasks.Length; i += 2)
                (await tasks[i].WaitAsync(Timeout)).Should().Be(71);
        }
        finally
        {
            foreach (var source in sources)
                source.Dispose();
        }
    }

    [Test]
    public async Task ResetSeparatesWaitersEvenWhenTheTokensCompareEqual()
    {
        using var request = new CancellationTokenSource();
        var gate = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cache = CacheBuilder
            .Create<int, int>(64)
            .RecordStatistics()
            .BuildAsyncLoading((_, _) => gate.Task);

        using var unrelated = new CancellationTokenSource();
        var original = cache.GetAsync(1, request.Token).AsTask();
        var other = cache.GetAsync(1, unrelated.Token).AsTask();
        request.TryReset().Should().BeTrue();
        var next = cache.GetAsync(1, request.Token).AsTask();
        var duplicate = cache.GetAsync(1, request.Token).AsTask();
        duplicate.Should().BeSameAs(next);
        next.Should().NotBeSameAs(original);
        await request.CancelAsync();

        await AssertCanceled(next, request.Token);
        await AssertCanceled(duplicate, request.Token);
        original.IsCompleted.Should().BeFalse();
        other.IsCompleted.Should().BeFalse();
        gate.SetResult(23);
        (await original.WaitAsync(Timeout)).Should().Be(23);
        (await other.WaitAsync(Timeout)).Should().Be(23);
        cache.Statistics.LoadsStarted.Should().Be(1);
        cache.Statistics.CoalescedWaiters.Should().Be(3);
    }

    [Test]
    public async Task RepeatedJoinsRespectTheTokenLifetimeAcrossAllGroups()
    {
        using var request = new UnhashableSource();
        var flight = new LoadCompletion<int>();
        var first = flight.WaitAsync(request.Token);
        var previous = flight.WaitContendedAsync(request.Token);
        flight.WaitAsync(request.Token).Should().BeSameAs(previous);

        request.TryReset().Should().BeTrue();
        var next = flight.WaitAsync(request.Token);
        flight.WaitAsync(request.Token).Should().BeSameAs(next);
        await request.CancelAsync().WaitAsync(Timeout);

        await AssertCanceled(next, request.Token);
        first.IsCompleted.Should().BeFalse();
        previous.IsCompleted.Should().BeFalse();
        flight.SetResult(91);
        (await first.WaitAsync(Timeout)).Should().Be(91);
        (await previous.WaitAsync(Timeout)).Should().Be(91);
    }

    private sealed class UnhashableSource : CancellationTokenSource
    {
        public override int GetHashCode() => throw new InvalidOperationException();
    }

    [Test]
    public async Task AResetTokenCannotCancelAnEarlierWaitInTheSameGroup()
    {
        using var request = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        var flight = new LoadCompletion<int>();
        var original = flight.WaitContendedAsync(request.Token);
        var other = flight.WaitAsync(unrelated.Token);
        request.TryReset().Should().BeTrue();
        var next = flight.WaitAsync(request.Token);
        next.Should().NotBeSameAs(original);
        await request.CancelAsync();
        await AssertCanceled(next, request.Token);
        original.IsCompleted.Should().BeFalse();
        flight.SetResult(23);
        (await original.WaitAsync(Timeout)).Should().Be(23);
        (await other.WaitAsync(Timeout)).Should().Be(23);
    }

    private static async Task AssertCanceled(Task<int> task, CancellationToken token)
    {
        var canceled = await FluentActions
            .Awaiting(() => task.WaitAsync(Timeout, CancellationToken.None))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        canceled.Which.CancellationToken.Should().Be(token);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FailedStartClockReleasesReservationWithoutRecordingALoad(bool asynchronous)
    {
        var clock = new StartClock();
        int calls = 0;
        var builder = CacheBuilder
            .Create<int, int>(1024)
            .TimeProvider(clock)
            .MaxConcurrentLoads(1)
            .RecordStatistics();
        if (asynchronous)
        {
            await using var cache = builder.BuildAsyncLoading((_, _) => Task.FromResult(++calls));
            clock.FailNext();
            await FluentActions
                .Awaiting(() => cache.GetAsync(1).AsTask())
                .Should()
                .ThrowAsync<TestException>();
            cache.ReservedLoadCount.Should().Be(0);
            cache.Statistics.LoadsStarted.Should().Be(0);
            cache.Statistics.LoadFailures.Should().Be(0);
            (await cache.GetAsync(1)).Should().Be(1);
        }
        else
        {
            using var cache = builder.BuildLoading(_ => ++calls);
            clock.FailNext();
            FluentActions.Invoking(() => cache.Get(1)).Should().Throw<TestException>();
            cache.ReservedLoadCount.Should().Be(0);
            cache.Statistics.LoadsStarted.Should().Be(0);
            cache.Statistics.LoadFailures.Should().Be(0);
            cache.Get(1).Should().Be(1);
        }
    }

    private sealed class StartClock : TimeProvider
    {
        private int _fail;

        internal void FailNext() => Volatile.Write(ref _fail, 1);

        public override long GetTimestamp() =>
            Interlocked.Exchange(ref _fail, 0) != 0
                ? throw new TestException()
                : base.GetTimestamp();
    }

    private sealed class TestException : Exception;
}
