using FluentAssertions;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class EntryDirectoryTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ClearDetachesEveryKeyBeforeRetiringIndividualEntries(
        bool timed,
        bool collisions,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        int retiring = 0;
        using var engine = new CacheEngine<int, int>(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 64,
                SupportsBulkLoading = false,
                RecordStatistics = true,
                Comparer = collisions ? new CollisionComparer() : null,
                TimeProvider = new FakeTimeProvider(),
                ExpireAfterWrite = timed ? TimeSpan.FromHours(1) : null,
                TestHooks = new LoadingCacheTestHooks
                {
                    BeforeEntryMutationCommit = _ =>
                    {
                        if (++retiring == 2)
                            held.Invoke();
                    },
                },
            }
        );
        const int count = 32;
        for (int key = 0; key < count; key++)
            engine.Put(key, key + 1);
        engine.CleanUp();

        // Stop between two retirements while the structural gate is held.
        // A reader must not see one key gone and another still resident.
        Task clear = Task.Run(engine.Clear, CancellationToken.None);
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            for (int key = 0; key < count; key++)
                engine.TryGet(key, out _).Should().BeFalse();
            engine.EstimatedCount.Should().Be(0);
        }
        finally
        {
            held.Release();
            await clear.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        retiring.Should().Be(count);
        engine.GetStatistics().ClearedRemovals.Should().Be(count);
        engine.Put(0, -1);
        engine.CleanUp();
        engine.TryGet(0, out var value).Should().BeTrue();
        value.Should().Be(-1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(0)]
    [Arguments(3)]
    [Arguments(7)]
    public async Task CollisionUnlinkAndGrowthPreserveAReaderAlreadyInsideTheBin(
        int remove,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = Create(comparer);
        for (int i = 0; i < 8; i++)
            engine.Put(i, i + 100);

        // The reader holds a bin reference while a writer removes either
        // end or an interior entry, then grows and changes the directory.
        comparer.OnNextComparison = held.Invoke;
        Task<int> reader = Task.Run(
            () => engine.TryGet(1, out int value) ? value : -1,
            CancellationToken.None
        );
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            engine.Invalidate(remove).Should().BeTrue();
            for (int i = 8; i < 256; i++)
                engine.Put(i, i + 100);
            engine.Put(remove, -10);
        }
        finally
        {
            held.Release();
            await reader.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        (await reader).Should().Be(101);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(256);
        for (int i = 0; i < 256; i++)
        {
            engine.TryGet(i, out int value).Should().BeTrue();
            value.Should().Be(i == remove ? -10 : i + 100);
        }
        engine.AssertInvariants();
    }

    [Test]
    [Arguments("put", 0)]
    [Arguments("put", 2)]
    [Arguments("update", 0)]
    [Arguments("update", 2)]
    [Arguments("task", 0)]
    [Arguments("task", 2)]
    public async Task ReplacementCannotOpenAHoleInACollisionChain(
        string operation,
        int target,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = CacheBuilder
            .CreateWeighted<int, int>(64, 16, static (_, v) => v)
            .Comparer(comparer)
            .RecordStatistics()
            .CreateEngine(isAsync: operation == "task");
        for (int key = 0; key < 6; ++key)
            engine.Put(key, 1);
        engine.CleanUp();

        // The reader has captured the head but has not reached the target.
        // Changing weight forces a new mapping even when TKey is unchanged.
        comparer.OnNextComparison = held.Invoke;
        var reader = Task.Run(
            async () =>
            {
                if (operation == "task")
                    return engine.TryGetTask(target, out var task) ? await task : -1;
                return engine.TryGet(target, out int value) ? value : -1;
            },
            CancellationToken.None
        );
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            int equivalent = target + 256;
            switch (operation)
            {
                case "put":
                    engine.Put(equivalent, 2);
                    break;
                case "update":
                    engine.DictionaryTryUpdate(equivalent, 2, 1).Should().BeTrue();
                    break;
                case "task":
                    engine.PutTask(equivalent, Task.FromResult(2));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }
        finally
        {
            held.Release();
            await reader.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        (await reader).Should().BeOneOf(1, 2);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(6);
        engine.Policy.Eviction.WeightedSize.Should().Be(7);
        engine.GetStatistics().ReplacedRemovals.Should().Be(1);
        for (int key = 0; key < 6; ++key)
        {
            engine.TryGet(key, out int value).Should().BeTrue();
            value.Should().Be(key == target ? 2 : 1);
        }
        engine.AssertInvariants();
    }

    [Test]
    public async Task ReadInAnOldDirectoryCannotPromoteANewIdentityAfterClear(
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = Create(comparer);
        engine.Put(1, 10);
        engine.Put(2, 20);
        engine.CleanUp();
        comparer.OnNextComparison = held.Invoke;
        Task reader = Task.Run(() => engine.TryGet(1, out _), CancellationToken.None);
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            engine.Clear();
            engine.Put(1, 100);
            engine.Put(2, 200);
            engine.CleanUp();
        }
        finally
        {
            held.Release();
            await reader.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.Policy.Eviction!.WeightedSize.Should().Be(2);
        engine.Policy.TryGetQuietly(1, out int current).Should().BeTrue();
        current.Should().Be(100);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WriterWithAnOldDirectoryRetriesAgainstTheCurrentEntry(
        bool clear,
        CancellationToken cancellationToken
    )
    {
        await using var held = new BlockingTestHook(Watchdog);
        var comparer = new CollisionComparer();
        using var engine = Create(comparer);
        engine.Put(1, 1);
        engine.CleanUp();
        comparer.OnNextComparison = held.Invoke;
        Task writer = Task.Run(() => engine.Put(257, 3), CancellationToken.None);
        try
        {
            await held.Entered.WaitAsync(Watchdog, cancellationToken);
            if (clear)
                engine.Clear();
            else
                engine.Invalidate(1).Should().BeTrue();
            engine.Put(1, 2);
        }
        finally
        {
            held.Release();
            await writer.WaitAsync(Watchdog, CancellationToken.None);
        }
        held.TimedOut.Should().BeFalse();
        engine.CleanUp();
        engine.TryGet(1, out int value).Should().BeTrue();
        value.Should().Be(3);
        engine.EstimatedCount.Should().Be(1);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments(0)]
    [Arguments(int.MinValue)]
    [Arguments(int.MaxValue)]
    public void CollisionHistoryMatchesADictionaryWithEquivalentRepresentatives(int hash)
    {
        var comparer = new CollisionComparer(hash);
        using var engine = Create(comparer);
        var expected = new Dictionary<int, int>(comparer);
        var random = new Random(3451);
        for (int step = 0; step < 4000; ++step)
        {
            int key = random.Next(512);
            if (step is 1550 or 2711)
            {
                engine.Clear();
                expected.Clear();
            }
            else if (random.Next(4) == 0)
            {
                engine.Invalidate(key).Should().Be(expected.Remove(key));
            }
            else
            {
                expected[key] = step;
                engine.Put(key, step);
            }

            if (step % 127 != 0)
                continue;
            engine.CleanUp();
            engine.EstimatedCount.Should().Be(expected.Count);
            engine.DictionaryCount().Should().Be(expected.Count);
            foreach (var pair in expected)
            {
                engine.Policy.TryGetQuietly(pair.Key ^ 256, out int actual).Should().BeTrue();
                actual.Should().Be(pair.Value);
            }
            engine.AssertInvariants();
        }
    }

    [Test]
    public async Task MovingAReservationNeverTransfersItsKeyOrPublicationRights(
        CancellationToken cancellationToken
    )
    {
        const int count = 32;
        using var engine = Create(new CollisionComparer());
        var sources = Enumerable
            .Range(0, count)
            .Select(_ => new TaskCompletionSource<int>(
                TaskCreationOptions.RunContinuationsAsynchronously
            ))
            .ToArray();
        Task<int>[] reads =
        [
            .. Enumerable
                .Range(0, count)
                .Select(i =>
                    engine.GetAsync(i, (key, _) => sources[key].Task, cancellationToken).AsTask()
                ),
        ];

        try
        {
            engine.ReservedLoadCount.Should().Be(count);
            for (int key = 0; key < count; key += 3)
                engine.Put(key ^ 256, -key - 1);

            int remaining = count;
            foreach (int index in Enumerable.Range(0, count).OrderBy(i => i * 17 % count))
            {
                sources[index].SetResult(index);
                (await reads[index].WaitAsync(Watchdog, cancellationToken)).Should().Be(index);
                engine.ReservedLoadCount.Should().Be(--remaining);
                engine.AssertInvariants();
            }
        }
        finally
        {
            for (int i = 0; i < sources.Length; i++)
                sources[i].TrySetResult(i);
        }
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(count);
        for (int i = 0; i < count; ++i)
        {
            engine.TryGet(i, out int value).Should().BeTrue();
            value.Should().Be(i % 3 == 0 ? -i - 1 : i);
        }
        engine.AssertInvariants();
    }

    private static CacheEngine<int, int> Create(CollisionComparer comparer) =>
        new(
            new CacheEngineOptions<int, int>
            {
                MaximumSize = 512,
                SupportsBulkLoading = false,
                Comparer = comparer,
                RecordStatistics = true,
            }
        );

    private sealed class CollisionComparer(int hash = -17) : IEqualityComparer<int>
    {
        internal Action? OnNextComparison;

        public bool Equals(int x, int y)
        {
            Interlocked.Exchange(ref OnNextComparison, null)?.Invoke();
            return (x & 255) == (y & 255);
        }

        public int GetHashCode(int obj) => hash;
    }
}
