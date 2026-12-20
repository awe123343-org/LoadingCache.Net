using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class MissResolutionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedInstallationCannotRestartARetiredReservation(
        bool asynchronous,
        CancellationToken cancellationToken
    )
    {
        bool fail = true;
        int invocations = 0;
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 1,
                RecordStatistics = true,
                TestHooks = new LoadingCacheTestHooks
                {
                    AfterFlightInstalled = () =>
                    {
                        if (fail)
                            throw new InstallationException();
                    },
                },
            }
        );

        int Load(int key)
        {
            invocations++;
            return key;
        }

        async Task<int> Get() =>
            asynchronous
                ? await engine.GetAsync(
                    42,
                    (key, _) => Task.FromResult(Load(key)),
                    cancellationToken
                )
                : engine.GetOrAdd(42, Load, cancellationToken);

        await FluentActions.Awaiting(Get).Should().ThrowExactlyAsync<InstallationException>();
        invocations.Should().Be(0);
        engine.GetStatistics().InFlightLoads.Should().Be(0);
        engine.GetStatistics().LoadsStarted.Should().Be(0);
        engine.ReservedLoadCount.Should().Be(0);
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
        fail = false;
        (await Get()).Should().Be(42);
        invocations.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    public async Task InstallationFailureAfterAHelperStartsCannotReturnThePermit(
        CancellationToken cancellationToken
    )
    {
        var release = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int>? joined = null;
        CacheEngine<int, int> current = null!;
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 1,
                RecordStatistics = true,
                TestHooks = new LoadingCacheTestHooks
                {
                    AfterFlightInstalled = () =>
                    {
                        joined = current
                            .GetAsync(1, static (_, _) => throw new InvalidOperationException())
                            .AsTask();
                        throw new InstallationException();
                    },
                },
            }
        );
        current = engine;
        Task<int> leader = engine
            .GetAsync(1, (_, _) => release.Task, CancellationToken.None)
            .AsTask();
        try
        {
            leader.IsCompleted.Should().BeFalse();
            joined.Should().BeSameAs(leader);
            engine.ReservedLoadCount.Should().Be(1);
            engine.GetStatistics().InFlightLoads.Should().Be(1);
            await FluentActions
                .Awaiting(() => engine.GetAsync(2, (_, _) => release.Task).AsTask())
                .Should()
                .ThrowExactlyAsync<CacheLoadRejectedException>();
        }
        finally
        {
            release.TrySetResult(3);
        }
        (await leader.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)).Should().Be(3);
        engine.ReservedLoadCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    public async Task ExpirationDuringRefreshCannotJoinItsOwnLoadChain(
        CancellationToken cancellationToken
    )
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var engine = new CacheEngine<string, int>(
            new CacheEngineOptions<string, int>
            {
                MaximumSize = 4,
                MaxConcurrentLoads = 1,
                RecordStatistics = true,
                ExpireAfterWrite = TimeSpan.FromSeconds(1),
                TimeProvider = clock,
                Comparer = StringComparer.OrdinalIgnoreCase,
            }
        );
        engine.Put("Key", 1);

        async Task<int> Reload(string key, int previous, CancellationToken token)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            return await engine.GetAsync("KEY", Load, token);
        }

        static Task<int> Load(string key, CancellationToken token) => Task.FromResult(2);

        await FluentActions
            .Awaiting(() =>
                engine
                    .RefreshAsync("key", Load, Reload, cancellationToken)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
            )
            .Should()
            .ThrowExactlyAsync<LoadingCacheReentrancyException>();
        engine.GetStatistics().InFlightLoads.Should().Be(0);
        engine.ReservedLoadCount.Should().Be(0);
        (await engine.GetAsync("KEY", Load, cancellationToken)).Should().Be(2);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PublicationAndFailureNeedNoFurtherUserHashCalls(
        bool fail,
        CancellationToken cancellationToken
    )
    {
        var comparer = new GuardedComparer();
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 8,
                MaxConcurrentLoads = 1,
                RecordStatistics = true,
                Comparer = comparer,
            }
        );
        var source = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<int> owner = engine
            .GetAsync(42, (_, _) => source.Task, CancellationToken.None)
            .AsTask();
        Task<int> waiter = engine
            .GetAsync(
                42,
                static (_, _) => throw new InstallationException(),
                CancellationToken.None
            )
            .AsTask();
        waiter.Should().BeSameAs(owner);
        comparer.Seal();
        try
        {
            if (fail)
            {
                source.SetException(new InstallationException());
                await FluentActions
                    .Awaiting(() => waiter.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
                    .Should()
                    .ThrowExactlyAsync<InstallationException>();
            }
            else
            {
                source.SetResult(7);
                (await waiter.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
                    .Should()
                    .Be(7);
            }
        }
        finally
        {
            comparer.Unseal();
        }
        engine.ReservedLoadCount.Should().Be(0);
        engine.GetStatistics().InFlightLoads.Should().Be(0);
        engine.TryGet(42, out int current).Should().Be(!fail);
        current.Should().Be(fail ? 0 : 7);
        engine.CleanUp();
        engine.AssertInvariants();
    }

    private sealed class GuardedComparer : IEqualityComparer<int>
    {
        private volatile bool _sealed;

        internal void Seal() => _sealed = true;

        internal void Unseal() => _sealed = false;

        public bool Equals(int x, int y) => x == y;

        public int GetHashCode(int obj) => _sealed ? throw new InvalidOperationException() : obj;
    }

    private sealed class InstallationException : Exception;
}
