using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class SynchronousEvictionRaceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FreshPublicationDeliversItsOwnEvictionAfterKeyRelease(bool load)
    {
        var notifications = new ConcurrentQueue<int>();
        var mutation = new ReentrantMutation();
        using var cache = CacheBuilder
            .CreateWeighted<int, int>(1, 1024, static (key, _) => key == 0 ? 1 : 2)
            .EvictionListener(notification =>
            {
                notifications.Enqueue(notification.Key);
                if (notification.Key == 1)
                    mutation.Invoke();
            })
            .BuildLoading(static key => key);
        mutation.Cache = cache;
        cache.Put(0, 0);
        cache.Clear();
        if (load)
            cache.Get(1).Should().Be(1);
        else
            cache.Put(1, 1);

        mutation.Finished.Should().BeTrue();
        await mutation.Pending.WaitAsync(Timeout);
        notifications.Should().Equal(1, 2);
    }

    [Test]
    public async Task ConcurrentRemovalsEachWaitForTheirOwnCallback()
    {
        await using var first = new BlockingTestHook(Timeout);
        await using var second = new BlockingTestHook(Timeout);
        Action pauseFirst = first.Invoke;
        Action pauseSecond = second.Invoke;
        var notifications = new ConcurrentQueue<int>();
        using var cache = CacheBuilder
            .CreateWeighted<int, int>(1, 8, static (_, _) => 2)
            .MaxConcurrentLoads(4)
            .EvictionListener(notification =>
            {
                notifications.Enqueue(notification.Key);
                (notification.Key == 1 ? pauseFirst : pauseSecond)();
            })
            .Build();
        Task firstPut = Task.Factory.StartNew(
            static state => ((ICache<int, int>)state!).Put(1, 1),
            cache,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default
        );
        Task secondPut = Task.CompletedTask;
        try
        {
            await first.Entered.WaitAsync(Timeout);
            secondPut = Task.Factory.StartNew(
                static state => ((ICache<int, int>)state!).Put(2, 2),
                cache,
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default
            );
            await second.Entered.WaitAsync(Timeout);
            firstPut.IsCompleted.Should().BeFalse();
            secondPut.IsCompleted.Should().BeFalse();
            first.Release();
            await firstPut.WaitAsync(Timeout);
            secondPut.IsCompleted.Should().BeFalse();
            await Task.Run(cache.Dispose).WaitAsync(Timeout);
            secondPut.IsCompleted.Should().BeFalse();
        }
        finally
        {
            first.Release();
            second.Release();
            await Task.WhenAll(firstPut, secondPut).WaitAsync(Timeout);
        }

        notifications.Should().BeEquivalentTo([1, 2]);
        first.TimedOut.Should().BeFalse();
        second.TimedOut.Should().BeFalse();
    }

    [Test]
    public async Task EvictionCallbackCanWaitForAnotherThreadToMutateTheCache()
    {
        var notifications = new ConcurrentQueue<int>();
        var mutation = new ReentrantMutation();
        using var cache = CacheBuilder
            .CreateWeighted<int, int>(1, 8, static (_, _) => 2)
            .MaxConcurrentLoads(4)
            .EvictionListener(notification =>
            {
                notifications.Enqueue(notification.Key);
                if (notification.Key != 1)
                {
                    return;
                }

                mutation.Invoke();
            })
            .Build();
        mutation.Cache = cache;
        cache.Put(1, 1);
        await mutation.Pending.WaitAsync(Timeout);
        mutation
            .Finished.Should()
            .BeTrue("no engine, entry, policy, or timer lock may surround the callback");
        notifications.Should().BeEquivalentTo([1, 2]);
    }

    [Test]
    public async Task ColdLoadPromiseWaitsForEvictionCallback()
    {
        await using var callback = new BlockingTestHook(Timeout);
        Action pauseCallback = callback.Invoke;
        var result = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int calls = 0;
        await using var cache = CacheBuilder
            .CreateWeighted<int, int>(1, 8, static (_, _) => 2)
            .MaxConcurrentLoads(4)
            .EvictionListener(_ =>
            {
                Interlocked.Increment(ref calls);
                pauseCallback();
            })
            .BuildAsyncLoading((_, _) => result.Task);
        Task<int> waiting = cache.GetAsync(1).AsTask();
        result.SetResult(1);
        try
        {
            await callback.Entered.WaitAsync(Timeout);
            waiting.IsCompleted.Should().BeFalse();
        }
        finally
        {
            callback.Release();
            (await waiting.WaitAsync(Timeout)).Should().Be(1);
        }

        calls.Should().Be(1);
        callback.TimedOut.Should().BeFalse();
    }

    [Test]
    [Arguments("observe")]
    [Arguments("replace")]
    [Arguments("refresh")]
    [Arguments("shutdown")]
    public async Task FirstTaskObserverDuringEvictionSeesThePublishingFlight(
        string action,
        CancellationToken token
    )
    {
        await using var callback = new BlockingTestHook(Timeout);
        var reload = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int calls = 0;
        await using var cache = CacheBuilder
            .Create<int, int>(1)
            .MaxConcurrentLoads(4)
            .EvictionListener(notification =>
            {
                if (notification.Key == 1)
                    callback.Invoke();
            })
            .BuildAsyncLoading(
                (_, _) => Interlocked.Increment(ref calls) == 1 ? Task.FromResult(200) : reload.Task
            );
        cache.Put(1, 100);
        cache.CleanUp();
        var owner = Task.Run(
            () => cache.GetAsync(2, CancellationToken.None).AsTask(),
            CancellationToken.None
        );
        try
        {
            await callback.Entered.WaitAsync(Timeout, token);
            (await cache.GetAsync(2, token)).Should().Be(200);
            var refresh =
                action == "refresh" ? cache.RefreshAsync(2, CancellationToken.None).AsTask() : null;
            cache.TryGetTask(2, out var view).Should().BeTrue();
            view!.IsCompleted.Should().BeFalse();
            cache.TryGetTask(2, out var again).Should().BeTrue();
            again.Should().BeSameAs(view);
            if (action == "shutdown")
            {
                await cache.DisposeAsync().AsTask().WaitAsync(Timeout, token);
                await FluentActions
                    .Awaiting(() => view.WaitAsync(Timeout, token))
                    .Should()
                    .ThrowExactlyAsync<ObjectDisposedException>();
                callback.Release();
                await FluentActions
                    .Awaiting(() => owner.WaitAsync(Timeout, token))
                    .Should()
                    .ThrowExactlyAsync<ObjectDisposedException>();
                return;
            }

            if (action == "replace")
                cache.Put(2, 300);
            if (refresh is not null)
            {
                reload.SetResult(300);
                (await refresh.WaitAsync(Timeout, token)).Should().Be(300);
            }
            cache.TryGetTask(2, out var resident).Should().BeTrue();
            if (action == "observe")
                resident.Should().BeSameAs(view);
            else
                (await resident!.WaitAsync(Timeout, token)).Should().Be(300);
            view.IsCompleted.Should().BeFalse();
            callback.Release();
            (await owner.WaitAsync(Timeout, token)).Should().Be(200);
            (await view.WaitAsync(Timeout, token)).Should().Be(200);
            cache.TryGetTask(2, out var after).Should().BeTrue();
            after.Should().BeSameAs(resident);
            cache.ReservedLoadCount.Should().Be(0);
        }
        finally
        {
            callback.Release();
            reload.TrySetResult(300);
            callback.TimedOut.Should().BeFalse();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InlineEvictionDoesNotLeakContextChangesToTheCaller(bool suppressed)
    {
        var context = new AsyncLocal<int> { Value = 41 };
        bool? publicationFlow = null;
        await using var cache = CacheBuilder
            .Create<int, int>(1)
            .EvictionListener(_ =>
            {
                publicationFlow = ExecutionContext.IsFlowSuppressed();
                context.Value = 200;
            })
            .BuildAsyncLoading(static (key, _) => Task.FromResult(key));
        cache.Put(1, 1);
        cache.CleanUp();

        Task<int> pending;
        using (suppressed ? ExecutionContext.SuppressFlow() : default(IDisposable))
        {
            pending = cache.GetAsync(2).AsTask();
            context.Value.Should().Be(41);
            ExecutionContext.IsFlowSuppressed().Should().Be(suppressed);
        }
        (await pending.WaitAsync(Timeout)).Should().Be(2);
        publicationFlow.Should().BeTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClearDuringInlineEvictionDoesNotReleaseThePublishingPermit(
        bool observe,
        CancellationToken token
    )
    {
        await using var callback = new BlockingTestHook(Timeout);
        await using var cache = CacheBuilder
            .Create<int, int>(1)
            .MaxConcurrentLoads(1)
            .EvictionListener(notification =>
            {
                if (notification.Key == 1)
                    callback.Invoke();
            })
            .BuildAsyncLoading(static (key, _) => Task.FromResult(key * 10));
        cache.Put(1, 10);
        cache.CleanUp();
        var owner = Task.Run(() => cache.GetAsync(2).AsTask(), CancellationToken.None);
        Task<int>? old = null;
        try
        {
            await callback.Entered.WaitAsync(Timeout, token);
            if (observe)
            {
                cache.TryGetTask(2, out old).Should().BeTrue();
                old!.IsCompleted.Should().BeFalse();
            }
            cache.Clear();
            cache.ReservedLoadCount.Should().Be(1);
            await FluentActions
                .Awaiting(() => cache.GetAsync(3, token).AsTask())
                .Should()
                .ThrowAsync<CacheLoadRejectedException>();
            cache.Put(2, 200);
            cache.TryGetTask(2, out var current).Should().BeTrue();
            (await current!.WaitAsync(Timeout, token)).Should().Be(200);
        }
        finally
        {
            callback.Release();
        }
        (await owner.WaitAsync(Timeout, token)).Should().Be(20);
        if (old is not null)
            (await old.WaitAsync(Timeout, token)).Should().Be(20);
        cache.ReservedLoadCount.Should().Be(0);
        (await cache.GetAsync(2, token)).Should().Be(200);
        callback.TimedOut.Should().BeFalse();
    }

    [Test]
    public async Task BulkPromisesWaitForRequestedAndPrefetchedEvictionCallbacks()
    {
        await using var callback = new BlockingTestHook(Timeout);
        Action pauseCallback = callback.Invoke;
        var loader = new GatedBulkLoader();
        var notifications = new ConcurrentQueue<int>();
        await using var cache = CacheBuilder
            .CreateWeighted<int, int>(1, 8, static (_, _) => 2)
            .MaxConcurrentLoads(4)
            .MaxConcurrentLoads(1)
            .MaxPendingLoadKeys(4)
            .MaximumBulkKeys(4)
            .EvictionListener(notification =>
            {
                notifications.Enqueue(notification.Key);
                pauseCallback();
            })
            .BuildAsyncLoading(loader);
        Task<IReadOnlyDictionary<int, int>> waiting = cache.GetAllAsync([1, 2]).AsTask();
        loader.Result.SetResult(
            new Dictionary<int, int>
            {
                [1] = 1,
                [2] = 2,
                [3] = 3,
            }
        );
        try
        {
            await callback.Entered.WaitAsync(Timeout);
            waiting.IsCompleted.Should().BeFalse();
        }
        finally
        {
            callback.Release();
            (await waiting.WaitAsync(Timeout)).Count.Should().Be(2);
        }

        notifications.Should().BeEquivalentTo([1, 2, 3]);
        callback.TimedOut.Should().BeFalse();
    }

    [Test]
    public async Task DisposeCompletesBulkWaitersWhileEvictionListenerIsBlocked()
    {
        var callback = new BlockingTestHook(Timeout);
        var loader = new GatedBulkLoader();
        var cache = CacheBuilder
            .CreateWeighted<int, int>(1, 8, static (_, _) => 2)
            .MaxConcurrentLoads(1)
            .MaxPendingLoadKeys(4)
            .MaximumBulkKeys(4)
            .EvictionListener(_ => callback.Invoke())
            .BuildAsyncLoading(loader);
        Task<IReadOnlyDictionary<int, int>> bulk = cache.GetAllAsync([1, 2]).AsTask();
        Task<int> leader = cache.GetAsync(1).AsTask();
        Task<int> joined = cache.GetAsync(2).AsTask();
        loader.Result.SetResult(
            new Dictionary<int, int>
            {
                [1] = 1,
                [2] = 2,
                [3] = 3,
            }
        );
        try
        {
            await callback.Entered.WaitAsync(Timeout);
            leader.IsCompleted.Should().BeFalse();
            joined.IsCompleted.Should().BeFalse();
            await cache.DisposeAsync().AsTask().WaitAsync(Timeout);
            leader.IsCompleted.Should().BeTrue("shutdown must end pending shared promises");
            joined.IsCompleted.Should().BeTrue("a nonleader shares the same bulk outcome");
            await FluentActions
                .Awaiting(() => leader)
                .Should()
                .ThrowExactlyAsync<ObjectDisposedException>();
            await FluentActions
                .Awaiting(() => joined)
                .Should()
                .ThrowExactlyAsync<ObjectDisposedException>();
            await FluentActions
                .Awaiting(() => bulk.WaitAsync(Timeout))
                .Should()
                .ThrowExactlyAsync<ObjectDisposedException>();
            callback
                .Returned.IsCompleted.Should()
                .BeFalse("shutdown cannot wait for user callbacks");
        }
        finally
        {
            callback.Release();
            try
            {
                foreach (Task pending in new Task[] { leader, joined, bulk })
                {
                    await ObserveShutdownAsync(pending);
                }
            }
            finally
            {
                await cache.DisposeAsync();
                await callback.DisposeAsync();
            }
        }

        callback.TimedOut.Should().BeFalse();
    }

    [Test]
    public async Task DisposeCompletesSyncBulkJoinerWhileEvictionListenerIsBlocked()
    {
        var backend = new BlockingTestHook(Timeout);
        var callback = new BlockingTestHook(Timeout);
        var cache = CacheBuilder
            .CreateWeighted<int, int>(1, 8, static (_, _) => 2)
            .MaxConcurrentLoads(1)
            .MaxPendingLoadKeys(2)
            .MaximumBulkKeys(2)
            .EvictionListener(_ => callback.Invoke())
            .RecordStatistics()
            .BuildLoading(new GatedSyncBulkLoader(backend));
        Task<IReadOnlyDictionary<int, int>> bulk = Task.Factory.StartNew(
            static state => ((ILoadingCache<int, int>)state!).GetAll([1, 2]),
            cache,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default
        );
        Task<int> joined = Task.FromResult(0);
        try
        {
            await backend.Entered.WaitAsync(Timeout);
            joined = Task.Factory.StartNew(
                static state => ((ILoadingCache<int, int>)state!).Get(2),
                cache,
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default
            );
            WaitForSyncJoin(cache);
            backend.Release();
            await callback.Entered.WaitAsync(Timeout);
            await Task.Run(cache.Dispose).WaitAsync(Timeout);
            await FluentActions
                .Awaiting(() => joined.WaitAsync(Timeout))
                .Should()
                .ThrowExactlyAsync<ObjectDisposedException>();
            callback.Returned.IsCompleted.Should().BeFalse();
            bulk.IsCompleted.Should().BeFalse("the owner is still executing user callback code");
        }
        finally
        {
            backend.Release();
            callback.Release();
            try
            {
                await ObserveShutdownAsync(joined);
                await ObserveShutdownAsync(bulk);
            }
            finally
            {
                cache.Dispose();
                await callback.DisposeAsync();
                await backend.DisposeAsync();
            }
        }

        backend.TimedOut.Should().BeFalse();
        callback.TimedOut.Should().BeFalse();
    }

    [Test]
    public void RuntimeShrinkDoesNotDropEvictionsAtNotificationCapacity()
    {
        var notifications = new ConcurrentQueue<int>();
        using var cache = CacheBuilder
            .Create<int, int>(100)
            .MaxConcurrentLoads(4)
            .NotificationCapacity(1)
            .EvictionListener(notification => notifications.Enqueue(notification.Key))
            .Build();
        for (int key = 0; key < 100; key++)
        {
            cache.Put(key, key);
        }

        cache.Policy.Eviction!.SetMaximum(1);
        notifications.Count.Should().Be(99);
        notifications.Distinct().Count().Should().Be(99);
    }

    [Test]
    public async Task PromptExpirationCallbackRunsOutsideTimerCoordination()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var mutation = new ReentrantMutation();
        int calls = 0;
        using var cache = CacheBuilder
            .Create<int, int>(10)
            .MaxConcurrentLoads(4)
            .ExpireAfterWrite(TimeSpan.FromSeconds(1))
            .TimeProvider(time)
            .EnableExpirationScheduler()
            .EvictionListener(_ =>
            {
                Interlocked.Increment(ref calls);
                mutation.Invoke();
            })
            .Build();
        mutation.Cache = cache;
        cache.Put(1, 1);
        time.Advance(TimeSpan.FromSeconds(1));
        await mutation.Pending.WaitAsync(Timeout);
        mutation.Finished.Should().BeTrue();
        calls.Should().Be(1);
        cache.TryGet(2, out int value).Should().BeTrue();
        value.Should().Be(2);
    }

    private sealed class ReentrantMutation
    {
        internal ICache<int, int> Cache { private get; set; } = null!;
        internal Task Pending { get; private set; } = Task.CompletedTask;
        internal bool Finished { get; private set; }

        internal void Invoke()
        {
            Pending = Task.Run(Put);
            Finished = Pending.Wait(Timeout);
        }

        private void Put() => Cache.Put(2, 2);
    }

    private static void WaitForSyncJoin(ILoadingCache<int, int> cache) =>
        SpinWait.SpinUntil(() => cache.Statistics.CoalescedWaiters == 1, Timeout).Should().BeTrue();

    private static async Task ObserveShutdownAsync(Task pending)
    {
        try
        {
            await pending.WaitAsync(Timeout);
        }
        catch (ObjectDisposedException)
        {
            // Only shutdown is an expected failure when releasing the controlled callbacks.
        }
    }

    private sealed class GatedSyncBulkLoader(BlockingTestHook backend)
        : IBulkSyncCacheLoader<int, int>
    {
        public int Load(int key) =>
            throw new InvalidOperationException($"Unexpected single load {key}.");

        public IReadOnlyDictionary<int, int> LoadAll(IReadOnlyCollection<int> keys)
        {
            backend.Invoke();
            return new Dictionary<int, int> { [1] = 1, [2] = 2 };
        }
    }

    private sealed class GatedBulkLoader : IBulkAsyncCacheLoader<int, int>
    {
        internal TaskCompletionSource<IReadOnlyDictionary<int, int>> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> LoadAsync(int key, CancellationToken cancellationToken) =>
            Task.FromResult(key);

        public Task<IReadOnlyDictionary<int, int>> LoadAllAsync(
            IReadOnlyCollection<int> keys,
            CancellationToken cancellationToken
        ) => Result.Task;
    }
}
