using FluentAssertions;

namespace LoadingCache.Tests;

public sealed class SyncLoadOwnershipTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static CacheEngine<string, int> Create(Action? installed = null) =>
        new(
            new CacheEngineOptions<string, int>
            {
                MaximumSize = 8,
                SupportsBulkLoading = false,
                MaxConcurrentLoads = 1,
                MaxPendingLoadKeys = 1,
                RecordStatistics = true,
                Comparer = StringComparer.OrdinalIgnoreCase,
                TestHooks = new LoadingCacheTestHooks { AfterFlightInstalled = installed },
            }
        );

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task InstallerKeepsTheHelpersOutcomeAfterAnotherPublication(
        bool refreshJoins,
        bool installationThrows,
        CancellationToken cancellationToken
    )
    {
        await using var installed = new BlockingTestHook(Timeout);
        int calls = 0;
        using var cache = Create(() =>
        {
            installed.Invoke();
            if (installationThrows)
                throw new TestException();
        });
        Task<int> installer = Task.Run(() => cache.GetOrAdd("first", key =>
                {
                    key.Should().Be("first");
                    return Interlocked.Increment(ref calls);
                }), CancellationToken.None);
        try
        {
            await installed.Entered.WaitAsync(Timeout, cancellationToken);
            cache.ReservedLoadCount.Should().Be(1);
            cache.GetStatistics().InFlightLoads.Should().Be(0);
            cache.AssertInvariants();

            int result = refreshJoins
                ? await cache
                    .RefreshSyncAsync("FIRST", NeverLoad, NeverReload, cancellationToken)
                    .WaitAsync(Timeout, cancellationToken)
                : cache.GetOrAdd("FIRST", NeverLoad, cancellationToken);
            result.Should().Be(1);
            cache.ReservedLoadCount.Should().Be(0);

            (
                await cache
                    .RefreshSyncAsync(
                        "first",
                        NeverLoad,
                        static (_, value) => value + 1,
                        cancellationToken
                    )
                    .WaitAsync(Timeout, cancellationToken)
            )
                .Should()
                .Be(2);
            cache.GetOrAdd("First", NeverLoad, cancellationToken).Should().Be(2);
            cache.Clear();
            cache.Put("First", 3);
        }
        finally
        {
            installed.Release();
        }
        (await installer.WaitAsync(Timeout, cancellationToken)).Should().Be(1);
        installed.TimedOut.Should().BeFalse();
        calls.Should().Be(1);
        cache.GetOrAdd("First", NeverLoad, cancellationToken).Should().Be(3);
        cache.GetStatistics().CoalescedWaiters.Should().Be(1);
        cache.AssertInvariants();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DetachedOwnerKeepsOnePermitAndCannotTouchTheReplacement(
        bool joined,
        bool fail,
        CancellationToken cancellationToken
    )
    {
        await using var backend = new BlockingTestHook(Timeout);
        using var cache = Create();
        Task<int> owner = Task.Run(() => cache.GetOrAdd("a", _ =>
                {
                    backend.Invoke();
                    if (fail)
                        throw new TestException();
                    return 11;
                }), CancellationToken.None);
        Task<int>? waiter = null;
        try
        {
            await backend.Entered.WaitAsync(Timeout, cancellationToken);
            if (joined)
                waiter = cache.RefreshSyncAsync(
                    "A",
                    NeverLoad,
                    NeverReload,
                    CancellationToken.None
                );
            cache.AssertInvariants();
            cache.Clear();
            cache.Put("A", 42);
            cache.ReservedLoadCount.Should().Be(1);
            cache.GetStatistics().InFlightLoads.Should().Be(1);
            cache.AssertInvariants();
            FluentActions
                .Invoking(() => cache.GetOrAdd("b", NeverLoad))
                .Should()
                .ThrowExactly<CacheLoadRejectedException>();
        }
        finally
        {
            backend.Release();
        }
        await CheckResult(owner);
        if (waiter is not null)
            await CheckResult(waiter);
        backend.TimedOut.Should().BeFalse();
        cache.ReservedLoadCount.Should().Be(0);
        cache.GetOrAdd("a", NeverLoad, cancellationToken).Should().Be(42);
        var stats = cache.GetStatistics();
        stats.InFlightLoads.Should().Be(0);
        stats.LoadsStarted.Should().Be(1);
        stats.LoadSuccesses.Should().Be(fail ? 0 : 1);
        stats.LoadFailures.Should().Be(fail ? 1 : 0);
        cache.GetOrAdd("b", static _ => 7, cancellationToken).Should().Be(7);
        cache.AssertInvariants();

        async Task CheckResult(Task<int> task)
        {
            if (fail)
                await FluentActions
                    .Awaiting(() => task.WaitAsync(Timeout, cancellationToken))
                    .Should()
                    .ThrowExactlyAsync<TestException>();
            else
                (await task.WaitAsync(Timeout, cancellationToken)).Should().Be(11);
        }
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task ShutdownTerminatesTheWaiterButCannotReleaseTheOwner(
        bool beforeStart,
        bool joined,
        CancellationToken cancellationToken
    )
    {
        await using var blocked = new BlockingTestHook(Timeout);
        using var cache = Create(beforeStart ? blocked.Invoke : null);
        int entered = 0;
        Task<int> owner = Task.Run(() => cache.GetOrAdd("a", _ =>
                {
                    Interlocked.Increment(ref entered);
                    blocked.Invoke();
                    return 1;
                }), CancellationToken.None);
        try
        {
            await blocked.Entered.WaitAsync(Timeout, cancellationToken);
            Task<int>? waiter = joined
                ? cache.RefreshSyncAsync("A", NeverLoad, NeverReload, CancellationToken.None)
                : null;
            await cache.DisposeAsync().AsTask().WaitAsync(Timeout, cancellationToken);
            if (waiter is not null)
                await FluentActions
                    .Awaiting(() => waiter.WaitAsync(Timeout, cancellationToken))
                    .Should()
                    .ThrowAsync<ObjectDisposedException>();
            cache.ReservedLoadCount.Should().Be(1);
        }
        finally
        {
            blocked.Release();
        }
        await FluentActions
            .Awaiting(() => owner.WaitAsync(Timeout, cancellationToken))
            .Should()
            .ThrowAsync<ObjectDisposedException>();
        entered.Should().Be(beforeStart ? 0 : 1);
        cache.ReservedLoadCount.Should().Be(0);
        blocked.TimedOut.Should().BeFalse();
    }

    [Test]
    public void InstallationAndLoaderFailuresAllowAReplacement()
    {
        bool fail = true;
        using var cache = Create(() =>
        {
            if (fail)
                throw new TestException();
        });
        FluentActions
            .Invoking(() => cache.GetOrAdd("a", NeverLoad))
            .Should()
            .ThrowExactly<TestException>();
        cache.ReservedLoadCount.Should().Be(0);
        cache.GetStatistics().LoadsStarted.Should().Be(0);
        fail = false;
        FluentActions
            .Invoking(() => cache.GetOrAdd("a", static _ => throw new TestException()))
            .Should()
            .ThrowExactly<TestException>();
        cache.ReservedLoadCount.Should().Be(0);
        cache.GetStatistics().LoadFailures.Should().Be(1);
        cache.GetOrAdd("A", static _ => 42).Should().Be(42);
        cache.AssertInvariants();
    }

    [Test]
    public async Task AHelperFailureBelongsToTheOriginalGeneration(
        CancellationToken cancellationToken
    )
    {
        await using var installed = new BlockingTestHook(Timeout);
        using var cache = Create(installed.Invoke);
        var failure = new TestException();
        Task<int> installer = Task.Run(
            () => cache.GetOrAdd("a", _ => throw failure),
            CancellationToken.None
        );
        try
        {
            await installed.Entered.WaitAsync(Timeout, cancellationToken);
            FluentActions
                .Invoking(() => cache.GetOrAdd("A", NeverLoad, cancellationToken))
                .Should()
                .ThrowExactly<TestException>()
                .Which.Should()
                .BeSameAs(failure);
            cache.ReservedLoadCount.Should().Be(0);
            cache.Put("A", 2);
        }
        finally
        {
            installed.Release();
        }

        var result = await FluentActions
            .Awaiting(() => installer.WaitAsync(Timeout, cancellationToken))
            .Should()
            .ThrowExactlyAsync<TestException>();
        result.Which.Should().BeSameAs(failure);
        cache.GetOrAdd("a", NeverLoad, cancellationToken).Should().Be(2);
        cache.GetStatistics().LoadFailures.Should().Be(1);
        installed.TimedOut.Should().BeFalse();
        cache.AssertInvariants();
    }

    [Test]
    public async Task CancelingARefreshWaiterDoesNotRetireTheRunningLoad(
        CancellationToken cancellationToken
    )
    {
        await using var blocked = new BlockingTestHook(Timeout);
        using var cache = Create();
        Task<int> owner = Task.Run(() => cache.GetOrAdd("a", _ =>
                {
                    blocked.Invoke();
                    return 21;
                }), CancellationToken.None);
        using var caller = new CancellationTokenSource();
        Task<int> second;
        try
        {
            await blocked.Entered.WaitAsync(Timeout, cancellationToken);
            var first = cache.RefreshSyncAsync("A", NeverLoad, NeverReload, caller.Token);
            await caller.CancelAsync();
            await FluentActions
                .Awaiting(() => first.WaitAsync(Timeout, cancellationToken))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            second = cache.RefreshSyncAsync("a", NeverLoad, NeverReload, cancellationToken);
            cache.ReservedLoadCount.Should().Be(1);
            cache.GetStatistics().InFlightLoads.Should().Be(1);
            cache.AssertInvariants();
            cache.Put("a", 42);
        }
        finally
        {
            blocked.Release();
        }

        (await owner.WaitAsync(Timeout, cancellationToken)).Should().Be(21);
        (await second.WaitAsync(Timeout, cancellationToken)).Should().Be(21);
        blocked.TimedOut.Should().BeFalse();
        cache.GetOrAdd("A", NeverLoad, cancellationToken).Should().Be(42);
        cache.GetStatistics().CoalescedWaiters.Should().Be(2);
        cache.ReservedLoadCount.Should().Be(0);
        cache.AssertInvariants();
    }

    private static int NeverLoad(string key) => throw new InvalidOperationException(key);

    private static int NeverReload(string key, int value) =>
        throw new InvalidOperationException(key);

    private sealed class TestException : Exception;
}
