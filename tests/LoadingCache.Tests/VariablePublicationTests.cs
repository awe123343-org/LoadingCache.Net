using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class VariablePublicationTests
{
    private static readonly TimeSpan Initial = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Revised = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false, "deadline")]
    [Arguments(true, "deadline")]
    [Arguments(false, "renew")]
    [Arguments(true, "renew")]
    [Arguments(false, "reweigh")]
    [Arguments(true, "reweigh")]
    public async Task OneClockSampleCannotMixRevisions(bool put, string change)
    {
        var clock = new PausingClock();
        var expiry = new Expiry();
        bool replace = change != "deadline";
        var builder =
            change == "reweigh"
                ? CacheBuilder.CreateWeighted<int, int>(128, 128, static (_, value) => value)
                : CacheBuilder.Create<int, int>(128);
        using var cache = builder.TimeProvider(clock).ExpireAfter(expiry).Build();
        cache.Put(1, 1, Initial);
        await using var gate = new BlockingTestHook(Timeout);
        var operation = Task.Run(() =>
        {
            clock.PauseNextSample(gate.Invoke);
            if (put)
                cache.Put(1, 3);
            else
            {
                cache.TryGet(1, out int value).Should().BeTrue();
                value.Should().Be(replace ? 2 : 1);
            }
        });
        try
        {
            await gate.Entered.WaitAsync(Timeout);
            // The clock stays fixed. Detect the edit by revision or, for a
            // different weight, by re-resolving the replaced mapping.
            await Task.Run(() =>
                {
                    if (replace)
                        cache.Put(1, 2, Revised);
                    else
                        cache
                            .Policy.VariableExpiration!.SetExpiresAfter(1, Revised)
                            .Should()
                            .BeTrue();
                })
                .WaitAsync(Timeout);
        }
        finally
        {
            gate.Release();
            await operation.WaitAsync(Timeout);
        }
        gate.TimedOut.Should().BeFalse();
        if (put)
            expiry.Updates.Should().Equal(Revised);
        else
            expiry.Reads.Should().Equal((replace ? 2 : 1, Revised));
        cache.Policy.VariableExpiration!.GetExpiresAfter(1).Should().Be(Revised);
    }

    private sealed class PausingClock : TimeProvider
    {
        private int _worker;
        private Action? _pause;

        internal void PauseNextSample(Action pause)
        {
            _pause = pause;
            _worker = Environment.CurrentManagedThreadId;
        }

        public override long GetTimestamp()
        {
            if (_worker == Environment.CurrentManagedThreadId)
                Interlocked.Exchange(ref _pause, null)?.Invoke();
            return 0;
        }
    }

    [Test]
    public void CreateThatOverlapsAnInsertRecomputesAsAnUpdate()
    {
        var expiry = new Expiry();
        using var cache = Builder(expiry).Build();
        expiry.Creating = () => cache.Put(1, 2, Revised);
        cache.Put(1, 3);
        expiry.Creates.Should().Be(1);
        expiry.Updates.Should().Equal(Revised);
        cache.Policy.VariableExpiration!.GetExpiresAfter(1).Should().Be(Revised);
        cache.TryGet(1, out var current).Should().BeTrue();
        current.Should().Be(3);
    }

    [Test]
    [Arguments("deadline")]
    [Arguments("replacement")]
    [Arguments("clear")]
    [Arguments("expire")]
    public async Task UpdateRechecksTheObservedStateButWeighsOnce(string conflict)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new Expiry();
        int weighs = 0;
        using var cache = CacheBuilder
            .CreateWeighted<int, int>(128, 8, (_, value) =>
            {
                if (value == 3)
                    Interlocked.Increment(ref weighs);
                return 1;
            })
            .ExpireAfter(expiry)
            .TimeProvider(clock)
            .Build();
        cache.Put(1, 1, Initial);
        await using var gate = new BlockingTestHook(Timeout);
        expiry.Updating = () =>
        {
            if (expiry.Updates.Count == 1)
                gate.Invoke();
        };
        var put = Task.Run(() => cache.Put(1, 3));
        try
        {
            await gate.Entered.WaitAsync(Timeout);
            await Task.Run(() =>
                {
                    switch (conflict)
                    {
                        case "deadline":
                            cache
                                .Policy.VariableExpiration!.SetExpiresAfter(1, Revised)
                                .Should()
                                .BeTrue();
                            break;
                        case "replacement":
                            cache.Put(1, 2, Revised);
                            break;
                        case "clear":
                            cache.Clear();
                            break;
                        case "expire":
                            clock.Advance(Initial);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(conflict));
                    }
                })
                .WaitAsync(Timeout);
        }
        finally
        {
            gate.Release();
            await put.WaitAsync(Timeout);
        }
        weighs.Should().Be(1);
        bool created = conflict is "clear" or "expire";
        expiry.Creates.Should().Be(created ? 1 : 0);
        expiry.Updates.Should().Equal(created ? [Initial] : [Initial, Revised]);
        cache
            .Policy.VariableExpiration!.GetExpiresAfter(1)
            .Should()
            .Be(created ? Initial : Revised);
        cache.TryGet(1, out var resident).Should().BeTrue();
        resident.Should().Be(3);
    }

    [Test]
    public void ACallbackThatAlwaysInvalidatesItsSnapshotCannotSpinOrOverwriteTheNewerDeadline()
    {
        var expiry = new Expiry();
        using var cache = Builder(expiry).Build();
        cache.Put(1, 1, Initial);
        expiry.Updating = () =>
        {
            if (expiry.Updates.Count > 1024)
                throw new TimeoutException();
            cache.Policy.VariableExpiration!.SetExpiresAfter(1, Revised).Should().BeTrue();
        };
        FluentActions
            .Invoking(() => cache.Put(1, 2))
            .Should()
            .ThrowExactly<InvalidOperationException>();
        expiry.Updates.Count.Should().BeInRange(2, 1024);
        cache.Policy.VariableExpiration!.GetExpiresAfter(1).Should().Be(Revised);
        cache.TryGet(1, out var resident).Should().BeTrue();
        resident.Should().Be(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RefreshUsesTheCurrentDurationWithoutRestartingTheBackend(bool duringCallback)
    {
        var expiry = new Expiry();
        var source = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int calls = 0;
        await using var cache = Builder(expiry)
            .BuildAsyncLoading(
                (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return source.Task;
                }
            );
        cache.Put(1, 1, Initial);
        var policy = cache.Policy.VariableExpiration!;
        var refreshing = cache.RefreshAsync(1).AsTask();
        if (duringCallback)
            expiry.Updating = () =>
            {
                if (expiry.Updates.Count == 1)
                    policy.SetExpiresAfter(1, Revised).Should().BeTrue();
            };
        else
            policy.SetExpiresAfter(1, Revised).Should().BeTrue();
        source.SetResult(2);
        (await refreshing.WaitAsync(Timeout)).Should().Be(2);
        calls.Should().Be(1);
        expiry.Updates.Should().Equal(duringCallback ? [Initial, Revised] : [Revised]);
        policy.GetExpiresAfter(1).Should().Be(Revised);
        cache.ReservedLoadCount.Should().Be(0);
    }

    private static CacheBuilder<int, int> Builder(Expiry expiry) =>
        CacheBuilder
            .Create<int, int>(8)
            .TimeProvider(new FakeTimeProvider(DateTimeOffset.UnixEpoch))
            .ExpireAfter(expiry);

    private sealed class Expiry : IExpiry<int, int>
    {
        internal List<TimeSpan> Updates { get; } = [];
        internal List<(int, TimeSpan)> Reads { get; } = [];
        internal int Creates { get; private set; }
        internal Action? Creating { get; set; }
        internal Action? Updating { get; set; }

        public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration)
        {
            Creates++;
            Creating?.Invoke();
            return Initial;
        }

        public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration)
        {
            Updates.Add(currentDuration);
            Updating?.Invoke();
            return currentDuration;
        }

        public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration)
        {
            Reads.Add((value, currentDuration));
            return currentDuration;
        }
    }
}
