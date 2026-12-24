using FluentAssertions;
using FluentAssertions.Execution;

namespace LoadingCache.Tests;

public sealed class EnginePersonalityTests
{
    [Test]
    public void ExceptionPayloadDoesNotUseTheFailureCompletionPath()
    {
        Exception payload = new OperationCanceledException();
        using var cache = CacheBuilder
            .Create<int, Exception>(4)
            .MaxConcurrentLoads(1)
            .BuildLoading(key => key == 1 ? payload : throw new FormatException());
        cache.Get(1).Should().BeSameAs(payload);
        Action fail = () => cache.Get(2);
        fail.Should().ThrowExactly<FormatException>();
        cache.TryGet(2, out _).Should().BeFalse();
        cache.Get(1).Should().BeSameAs(payload);
    }

    [Test]
    public void BuilderCreatesManualSynchronousCache()
    {
        using ICache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .Build();
        cache.Policy.Eviction.Should().NotBeNull();
        cache.Policy.Eviction!.Maximum.Should().Be(8);
        cache.Put(1, "one");
        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("one");
        cache.EstimatedCount.Should().Be(1);
    }

    [Test]
    public void SynchronousLoadingCacheUsesARealSynchronousFactory()
    {
        int calls = 0;
        using ILoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .BuildLoading(key =>
            {
                Interlocked.Increment(ref calls);
                return key.ToString(System.Globalization.CultureInfo.InvariantCulture);
            });
        cache.Get(7).Should().Be("7");
        cache.Get(7).Should().Be("7");
        calls.Should().Be(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SynchronousCompletionWakesEveryJoinerAndReleasesItsOnlyPermit(
        bool fail,
        CancellationToken cancellationToken
    )
    {
        await using var loading = new BlockingTestHook(TestTimeout);
        int starts = 0;
        using var cache = CacheBuilder
            .Create<int, int>(8)
            .MaxConcurrentLoads(1)
            .RecordStatistics()
            .BuildLoading(key =>
            {
                if (Interlocked.Increment(ref starts) == 1)
                {
                    loading.Invoke();
                    if (fail)
                        throw new FormatException("shared failure");
                }
                return key;
            });

        const int callers = 5;
        var reads = new Task<int>[callers];
        for (int i = 0; i < reads.Length; i++)
        {
            reads[i] = Task.Factory.StartNew(
                static state =>
                {
                    try
                    {
                        return ((ILoadingCache<int, int>)state!).Get(1);
                    }
                    catch (FormatException)
                    {
                        return -1;
                    }
                },
                cache,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
        }

        int[] results;
        try
        {
            await loading.Entered.WaitAsync(TestTimeout, cancellationToken);
            SpinWait
                .SpinUntil(() => cache.Statistics.CoalescedWaiters == callers - 1, TestTimeout)
                .Should()
                .BeTrue();
            cache.Statistics.InFlightLoads.Should().Be(1);
            starts.Should().Be(1);
        }
        finally
        {
            loading.Release();
            results = await Task.WhenAll(reads).WaitAsync(TestTimeout, CancellationToken.None);
        }
        results.Should().Equal(Enumerable.Repeat(fail ? -1 : 1, callers));
        cache.Get(2).Should().Be(2);
        starts.Should().Be(2);
        cache.Statistics.LoadRejections.Should().Be(0);
        cache.Statistics.InFlightLoads.Should().Be(0);
        cache.Statistics.LoadFailures.Should().Be(fail ? 1 : 0);
        loading.TimedOut.Should().BeFalse();
    }

    [Test]
    public async Task ManualAsyncFactoryIsSharedPerKey()
    {
        int calls = 0;
        var entered = NewSignal();
        var release = NewSignal();
        await using IAsyncCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .BuildAsync();
        ValueTask<string> first = cache.GetOrAddAsync(1, Load);
        ValueTask<string> second = cache.GetOrAddAsync(1, Load);
        await entered.Task.WaitAsync(TestTimeout, CancellationToken.None);
        release.TrySetResult(true);
        (await first).Should().Be("1");
        (await second).Should().Be("1");
        calls.Should().Be(1);
        return;
        Task<string> Load(int key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult(true);
            return CompleteAfterRelease(
                key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                release.Task,
                cancellationToken
            );
        }
    }

    [Test]
    public async Task AsyncLoadingCacheUsesSharedEngine()
    {
        int calls = 0;
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .BuildAsyncLoading(
                async (key, _) =>
                {
                    Interlocked.Increment(ref calls);
                    await Task.Yield();
                    return key.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
            );
        (await cache.GetAsync(3)).Should().Be("3");
        (await cache.GetAsync(3)).Should().Be("3");
        calls.Should().Be(1);
    }

    [Test]
    public async Task AsyncCallerCancellationOnlyCancelsThatWaiter()
    {
        var entered = NewSignal();
        var release = NewSignal();
        await using IAsyncCache<int, int> cache = CacheBuilder
            .Create<int, int>(8)
            .MaxConcurrentLoads(8)
            .BuildAsync();
        using var canceled = new CancellationTokenSource();
        ValueTask<int> first = cache.GetOrAddAsync(1, Load, canceled.Token);
        await entered.Task.WaitAsync(TestTimeout, CancellationToken.None);
        ValueTask<int> second = cache.GetOrAddAsync(1, Load, CancellationToken.None);
        await canceled.CancelAsync();
        Func<Task<int>> waitFirst = first.AsTask;
        await waitFirst.Should().ThrowAsync<OperationCanceledException>();
        release.TrySetResult(true);
        (await second).Should().Be(42);
        return;
        Task<int> Load(int _, CancellationToken cancellationToken)
        {
            entered.TrySetResult(true);
            return CompleteAfterRelease(42, release.Task, cancellationToken);
        }
    }

    [Test]
    public void CapacityFactoriesValidateAllRequiredInputs()
    {
        Action size = () => CacheBuilder.Create<int, string>(-1);
        Action weight = () => CacheBuilder.CreateWeighted<int, string>(0, 3, static (_, _) => 0);
        Action count = () => CacheBuilder.CreateWeighted<int, string>(1, -1, static (_, _) => 0);
        Action callback = () => CacheBuilder.CreateWeighted<int, string>(2, 1, null!);
        size.Should().ThrowExactly<ArgumentOutOfRangeException>().WithParameterName("maximumSize");
        weight
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>()
            .WithParameterName("maximumWeight");
        count
            .Should()
            .ThrowExactly<ArgumentOutOfRangeException>()
            .WithParameterName("maximumResidentCount");
        callback.Should().ThrowExactly<ArgumentNullException>().WithParameterName("weigher");
    }

    [Test]
    public void EachBuildKeepsItsOwnWeightAndCountLimits()
    {
        var builder = CacheBuilder.CreateWeighted<int, string>(8, 2, static (_, value) =>
            value.Length
        );
        using var first = builder.Build();
        first.Policy.Eviction.SetMaximum(4);
        using var cache = builder.Build();
        cache.Put(1, "one");
        cache.Put(2, "two");
        cache.CleanUp();
        cache.Policy.Eviction.WeightedSize.Should().Be(6);
        cache.Policy.Eviction.Maximum.Should().Be(8);
        cache.Put(3, "");
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(2);
        first.Policy.Eviction.Maximum.Should().Be(4);
    }

    [Test]
    public async Task WeigherRunsOutsideMutationGateAndClearKeepsCurrentEpochCommit()
    {
        var weigherEntered = NewSignal();
        using var releaseWeigher = new ManualResetEventSlim(false);
        Func<TimeSpan, bool> waitForWeigherRelease = releaseWeigher.Wait;
        using ICache<int, string> cache = CacheBuilder
            .CreateWeighted<int, string>(100, 8, (_, item) =>
            {
                weigherEntered.TrySetResult(true);
                return waitForWeigherRelease(TestTimeout)
                    ? item.Length
                    : throw new TimeoutException("The controlled weigher was not released.");
            })
            .MaxConcurrentLoads(8)
            .Build();
        Task put = Task.Factory.StartNew(
            static state => ((ICache<int, string>)state!).Put(1, "value"),
            cache,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default
        );
        try
        {
            await weigherEntered.Task.WaitAsync(TestTimeout, CancellationToken.None);
            cache.Clear();
            releaseWeigher.Set();
            await put.WaitAsync(TestTimeout, CancellationToken.None);
        }
        finally
        {
            releaseWeigher.Set();
            await put.WaitAsync(TestTimeout, CancellationToken.None);
        }

        cache.TryGet(1, out string? value).Should().BeTrue();
        value.Should().Be("value");
    }

    [Test]
    public async Task WeightedPolicyUsesZeroWeightEntriesWithinResidentCountBound()
    {
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .CreateWeighted<int, string>(1, 2, (_, _) => 0)
            .MaxConcurrentLoads(8)
            .BuildAsyncLoading(
                (key, _) =>
                    Task.FromResult(key.ToString(System.Globalization.CultureInfo.InvariantCulture))
            );
        (await cache.GetAsync(1)).Should().Be("1");
        (await cache.GetAsync(2)).Should().Be("2");
        (await cache.GetAsync(3)).Should().Be("3");
        // Capacity is a quiescent bound; ready publication precedes policy replay.
        cache.CleanUp();
        cache.EstimatedCount.Should().BeLessThanOrEqualTo(2);
    }

    [Test]
    public async Task SameKeyAsyncLoadingSurvivesSetFence()
    {
        var load = NewSignal<string>();
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .BuildAsyncLoading((_, _) => load.Task);
        Task<string> pending = cache.GetAsync(1).AsTask();
        cache.Put(1, "new");
        load.TrySetResult("old");
        (await pending).Should().Be("old");
        (await cache.GetAsync(1)).Should().Be("new");
    }

    [Test]
    public async Task SameKeyAsyncLoadingSurvivesClearFence()
    {
        var oldLoad = NewSignal<string>();
        var newLoad = NewSignal<string>();
        int calls = 0;
        await using IAsyncLoadingCache<int, string> cache = CacheBuilder
            .Create<int, string>(8)
            .MaxConcurrentLoads(8)
            .BuildAsyncLoading(
                (_, _) => Interlocked.Increment(ref calls) == 1 ? oldLoad.Task : newLoad.Task
            );
        Task<string> old = cache.GetAsync(1).AsTask();
        cache.Clear();
        Task<string> current = cache.GetAsync(1).AsTask();
        newLoad.TrySetResult("new");
        oldLoad.TrySetResult("old");
        (await current).Should().Be("new");
        (await old).Should().Be("old");
        (await cache.GetAsync(1)).Should().Be("new");
    }

    [Test]
    public async Task DifferentKeysCanRunAsyncFactoriesConcurrently()
    {
        int active = 0;
        int maximum = 0;
        var release = NewSignal();
        await using IAsyncCache<int, int> cache = CacheBuilder
            .Create<int, int>(8)
            .MaxConcurrentLoads(2)
            .BuildAsync();
        Task<int> first = cache.GetOrAddAsync(1, Load).AsTask();
        Task<int> second = cache.GetOrAddAsync(2, Load).AsTask();
        try
        {
            await Eventually(() => Volatile.Read(ref maximum) == 2);
            release.TrySetResult(true);
            (await first).Should().Be(1);
            (await second).Should().Be(2);
        }
        finally
        {
            release.TrySetResult(true);
            await Task.WhenAll(first, second).WaitAsync(TestTimeout, CancellationToken.None);
        }

        return;
        async Task<int> Load(int key, CancellationToken _)
        {
            int now = Interlocked.Increment(ref active);
            UpdateMaximum(ref maximum, now);
            try
            {
                await release.Task;
                return key;
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task ReadyPublicationDoesNotExposeAnIncompleteEntrySnapshot(
        bool timed,
        bool supportsRefresh
    )
    {
        await using BlockingTestHook publication = new(TestTimeout);
        var hooks = new LoadingCacheTestHooks { BeforeReadyPublish = publication.Invoke };
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 2,
                ExpireAfterWrite = timed ? TimeSpan.FromHours(1) : null,
                SupportsRefresh = supportsRefresh,
                TestHooks = hooks,
            }
        );
        var source = NewSignal<string>();
        await using var cache = new AsyncLoadingCache<int, string>(engine, (_, _) => source.Task);
        Task<string> load = cache.GetAsync(1).AsTask();
        cache.TryGetTask(1, out Task<string>? pending).Should().BeTrue();
        Task<bool>? probe = null;
        try
        {
            source.SetResult("1");
            await publication.Entered.WaitAsync(TestTimeout, CancellationToken.None);
            probe = Task.Factory.StartNew(
                static state => ((AsyncLoadingCache<int, string>)state!).TryGet(1, out _),
                cache,
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default
            );
            (await probe.WaitAsync(TestTimeout, CancellationToken.None)).Should().BeFalse();
            cache.TryGetTask(1, out Task<string>? publishing).Should().BeTrue();
            publishing.Should().BeSameAs(pending);
            publishing!.IsCompleted.Should().BeFalse();
            publication.Release();
            (await load.WaitAsync(TestTimeout, CancellationToken.None)).Should().Be("1");
            cache.TryGet(1, out string? value).Should().BeTrue();
            value.Should().Be("1");
            cache.EstimatedCount.Should().Be(1);
        }
        finally
        {
            publication.Release();
            await Task.WhenAll(load, probe ?? Task.CompletedTask)
                .WaitAsync(TestTimeout, CancellationToken.None);
        }
    }

    [Test]
    public async Task PendingTaskPutCanBeStartedByAJoinerWhileInstallerIsPaused()
    {
        await using BlockingTestHook installation = new(TestTimeout);
        var hooks = new LoadingCacheTestHooks { AfterFlightInstalled = installation.Invoke };
        var engine = new CacheEngine<int, string>(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 2,
                TestHooks = hooks,
            }
        );
        await using var cache = new AsyncCache<int, string>(engine);
        var source = NewSignal<string>();
        Task installer = Task.Factory.StartNew(
            static state =>
            {
                (AsyncCache<int, string> current, Task<string> pending) = ((
                    AsyncCache<int, string>,
                    Task<string>
                ))
                    state!;
                current.PutTask(1, pending);
            },
            (cache, source.Task),
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default
        );
        try
        {
            await installation.Entered.WaitAsync(TestTimeout, CancellationToken.None);
            ValueTask<string> joined = cache.GetOrAddAsync(1, (_, _) =>
                throw new AssertionFailedException("The stored task was not joined.")
            );
            source.SetResult("stored");
            installation.Release();
            await installer.WaitAsync(TestTimeout, CancellationToken.None);
            (await joined.AsTask().WaitAsync(TestTimeout, CancellationToken.None))
                .Should()
                .Be("stored");
        }
        finally
        {
            installation.Release();
            await installer.WaitAsync(TestTimeout, CancellationToken.None);
        }
    }

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> NewSignal<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<T> CompleteAfterRelease<T>(
        T value,
        Task release,
        CancellationToken cancellationToken = default
    )
    {
        await release.WaitAsync(cancellationToken);
        return value;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TestTimeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new AssertionFailedException(
                    "The controlled concurrency condition was not reached."
                );
            }

            await Task.Yield();
        }
    }

    private static void UpdateMaximum(ref int target, int candidate)
    {
        while (true)
        {
            int current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                return;
            }
        }
    }
}
