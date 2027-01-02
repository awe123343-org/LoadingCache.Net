using System.Collections;
using System.Reflection;
using FluentAssertions;
using LoadingCache.Expiration;
using Microsoft.Extensions.Time.Testing;

namespace LoadingCache.Tests;

public sealed class ExpirationNodeOwnershipTests
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Test]
    public async Task VariableAdmissionReusesTheSelectedTimersBeforeRetiringTheBatch()
    {
        const int capacity = 512;
        var clock = new FakeTimeProvider();
        await using var held = new BlockingTestHook(Watchdog);
        Action? pause = null;
        object? wheel = null;
        var scheduled = new List<int>();
        await using var engine = CreateEngine(
            clock,
            "variable",
            hooks: new LoadingCacheTestHooks
            {
                BeforePolicyMaintenance = () => Interlocked.Exchange(ref pause, null)?.Invoke(),
                BeforeVictimRetirement = _ => scheduled.Add(ReadProperty<int>(wheel!, "Count")),
            }
        );
        wheel = ReadField(engine, "_expirationWheel");
        for (int key = 0; key < capacity; key++)
            engine.Put(key, "original");
        engine.CleanUp();
        clock.Advance(Duration / 2);

        pause = held.Invoke;
        Task owner = Task.Run(engine.CleanUp);
        try
        {
            await held.Entered.WaitAsync(Watchdog);
            for (int key = capacity; key < capacity + 16; key++)
                engine.Put(key, "new");
        }
        finally
        {
            held.Release();
            await owner.WaitAsync(Watchdog);
        }
        held.TimedOut.Should().BeFalse();
        engine.CleanUp();
        scheduled.Should().HaveCount(16).And.OnlyContain(count => count <= capacity);
        engine.AssertInvariants();

        clock.Advance(Duration / 2);
        for (int pass = 0; pass < 5; pass++)
            engine.CleanUp();
        var remaining = engine.DictionarySnapshot();
        remaining.Should().NotBeEmpty().And.OnlyContain(pair => pair.Value == "new");
        engine.AssertInvariants();
        clock.Advance(Duration / 2);
        engine.CleanUp();
        engine.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [MatrixDataSource]
    public async Task OrphanedEntryCannotAttachItsNodeToTheWheelAfterLifecycleChange(
        [Matrix("bucket", "detached", "never-scheduled")] string nodeState,
        [Matrix("clear", "dispose", "dispose-async")] string operation
    )
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var expiry = new ConstantExpiry
        {
            Initial = nodeState == "never-scheduled" ? TimeSpan.MaxValue : Duration,
        };
        var engine = CreateEngine(clock, "variable", expiry: expiry);
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "old");
        cache.CleanUp();
        object gate = ReadField(engine, "_gate")!;
        object oldWheel;
        object entry;
        ITimerItem timer;
        lock (gate)
        {
            object entries = ReadField(engine, "_entries")!;
            entry = ((IEnumerable)Invoke(entries, "Snapshot")!).Cast<object>().Single();
            oldWheel = ReadField(engine, "_expirationWheel")!;
            timer = (ITimerItem)entry;
            if (nodeState == "detached")
                Invoke(oldWheel, "Deschedule", entry).Should().Be(true);

            // Keep an orphan outside the directory during teardown. Its
            // old slot may be in use in the replacement wheel.
            Invoke(entries, "TryExchangeExact", entry, null).Should().Be(true);
            (timer.TimerSlot > 0).Should().Be(nodeState == "bucket");
            timer.TimerSlot.Should().BeGreaterThanOrEqualTo(0);
        }

        switch (operation)
        {
            case "clear":
                cache.Clear();
                expiry.Initial = Duration;
                cache.Put(1, "new");
                cache.CleanUp();
                break;
            case "dispose":
                // Dispose at this phase to test orphan-node teardown; the using guard also cleans up failed assertions.
                // ReSharper disable once DisposeOnUsingVariable
                cache.Dispose();
                break;
            default:
                await engine.DisposeAsync();
                break;
        }

        lock (gate)
        {
            object newWheel = ReadField(engine, "_expirationWheel")!;
            newWheel.Should().NotBeSameAs(oldWheel);
            ReadProperty<int>(oldWheel, "Count").Should().Be(0);
            timer.TimerSlot.Should().Be(nodeState == "bucket" ? -1 : 0);

            ulong now = ReadProperty<ulong>(newWheel, "CurrentTime");
            Invoke(engine, "ScheduleExpirationNodeLocked", entry, now);

            timer.TimerSlot.Should().Be(-1);
            ReadProperty<int>(newWheel, "Count").Should().Be(operation == "clear" ? 1 : 0);
            Invoke(oldWheel, "AssertInvariants");
        }
        engine.AssertInvariants();

        if (operation == "clear")
        {
            cache.Policy.TryGetQuietly(1, out string? value).Should().BeTrue();
            value.Should().Be("new");
            clock.Advance(Duration);
            cache.CleanUp();
            cache.EstimatedCount.Should().Be(0);
            engine.AssertInvariants();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void LateFixedScheduleCannotAttachAnOrphanToANewGeneration(bool dispose)
    {
        var clock = new FakeTimeProvider();
        var engine = CreateEngine(clock, "both");
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "old");
        cache.CleanUp();
        object gate = ReadField(engine, "_gate")!;
        object entry;
        lock (gate)
        {
            object entries = ReadField(engine, "_entries")!;
            entry = ((IEnumerable)Invoke(entries, "Snapshot")!).Cast<object>().Single();
            Invoke(entries, "TryExchangeExact", entry, null).Should().Be(true);
        }

        if (dispose)
            cache.Dispose();
        else
        {
            cache.Clear();
            cache.Put(1, "new");
            cache.CleanUp();
        }

        lock (gate)
            Invoke(engine, "ScheduleExpirationNodeLocked", entry, 0UL);
        engine.AssertInvariants();
        if (!dispose)
        {
            cache.Policy.TryGetQuietly(1, out string? value).Should().BeTrue();
            value.Should().Be("new");
            clock.Advance(Duration);
            cache.CleanUp();
            cache.EstimatedCount.Should().Be(0);
        }
    }

    [Test]
    [MatrixDataSource]
    public void InfiniteThenFiniteDurationRecreatesAWorkingSchedule(
        [Matrix("write", "access", "variable")] string expiration,
        [Matrix(false, true)] bool scheduler
    )
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var engine = CreateEngine(clock, expiration, scheduler);
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "resident");
        SetDuration(cache, expiration, TimeSpan.MaxValue);
        clock.Advance(Duration + Duration);
        cache.CleanUp();
        cache.Policy.TryGetQuietly(1, out _).Should().BeTrue();
        engine.AssertInvariants();

        SetDuration(cache, expiration, TimeSpan.FromSeconds(30));
        TimeSpan remaining = expiration switch
        {
            "write" => cache.Policy.ExpireAfterWrite!.GetExpiresAfter(1)!.Value,
            "access" => cache.Policy.ExpireAfterAccess!.GetExpiresAfter(1)!.Value,
            _ => cache.Policy.VariableExpiration!.GetExpiresAfter(1)!.Value,
        };
        clock.Advance(remaining - TimeSpan.FromTicks(1));
        cache.Policy.TryGetQuietly(1, out _).Should().BeTrue();
        clock.Advance(TimeSpan.FromTicks(1));
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [Arguments("write")]
    [Arguments("access")]
    [Arguments("both")]
    [Arguments("variable")]
    public void ClearDropsAPartialAdvanceBeforeReinsertingTheSameKeys(string expiration)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var engine = CreateEngine(clock, expiration);
        using var cache = new Cache<int, string>(engine);
        for (int key = 0; key < 256; key++)
        {
            cache.Put(key, "old");
        }
        clock.Advance(Duration);
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(128);
        cache.Clear();
        engine.AssertInvariants();

        for (int key = 0; key < 256; key++)
        {
            cache.Put(key, "new");
        }
        clock.Advance(Duration / 2);
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(256);
        cache.Policy.TryGetQuietly(0, out string? value).Should().BeTrue();
        value.Should().Be("new");
        engine.AssertInvariants();
        clock.Advance(Duration / 2);
        cache.CleanUp();
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    [Test]
    [MatrixDataSource]
    public async Task PausedExpiredReadCannotAffectAnEntryAfterLifecycleChange(
        [Matrix("write", "access", "variable")] string expiration,
        [Matrix("clear", "invalidate", "dispose")] string operation
    )
    {
        await using var cleanup = new BlockingTestHook(Watchdog);
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var engine = CreateEngine(
            clock,
            expiration,
            hooks: new LoadingCacheTestHooks { BeforeExpiredReadCleanup = cleanup.Invoke }
        );
        using var cache = new Cache<int, string>(engine);
        cache.Put(1, "old");
        clock.Advance(Duration);
        // Keep this captured cache: the test disposes it while the read is paused, then joins the read in finally.
        // ReSharper disable once AccessToDisposedClosure
        Task<bool> read = Task.Run(() => cache.TryGet(1, out _));
        try
        {
            await cleanup.Entered.WaitAsync(Watchdog);
            if (operation == "dispose")
            {
                // Dispose while the expired read is paused to test late cleanup; retain the using guard for failure cleanup.
                // ReSharper disable once DisposeOnUsingVariable
                cache.Dispose();
            }
            else
            {
                if (operation == "clear")
                {
                    cache.Clear();
                }
                else
                {
                    cache.Invalidate(1).Should().BeTrue();
                }
                cache.Put(1, "new");
            }
        }
        finally
        {
            cleanup.Release();
            await read.WaitAsync(Watchdog);
        }
        (await read).Should().BeFalse();
        cleanup.TimedOut.Should().BeFalse();
        engine.AssertInvariants();

        if (operation == "dispose")
        {
            // Keep this post-disposal call: the synchronous assertion verifies the cache rejects a late write.
            // ReSharper disable once AccessToDisposedClosure
            Action put = () => cache.Put(1, "late");
            put.Should().ThrowExactly<ObjectDisposedException>();
        }
        else
        {
            cache.Policy.TryGetQuietly(1, out string? value).Should().BeTrue();
            value.Should().Be("new");
            clock.Advance(Duration);
            cache.CleanUp();
            cache.EstimatedCount.Should().Be(0);
            engine.AssertInvariants();
        }
    }

    [Test]
    [Arguments("write")]
    [Arguments("access")]
    [Arguments("variable")]
    public async Task RefreshRecreatesTheNodeAfterItsExpiredValueWasDetached(string expiration)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var engine = CreateEngine(clock, expiration);
        var completion = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cache = new AsyncLoadingCache<int, string>(
            engine,
            static (_, _) => throw new InvalidOperationException("Unexpected cold load."),
            (_, _, _) => completion.Task
        );
        cache.Put(1, "old");
        Task<string> refresh = cache.RefreshAsync(1).AsTask();
        try
        {
            clock.Advance(Duration);
            cache.CleanUp();
            cache.TryGet(1, out _).Should().BeFalse();
            engine.AssertInvariants();
        }
        finally
        {
            completion.TrySetResult("refreshed");
            await refresh.WaitAsync(Watchdog);
        }
        (await refresh).Should().Be("refreshed");
        cache.Policy.TryGetQuietly(1, out string? value).Should().BeTrue();
        value.Should().Be("refreshed");
        engine.AssertInvariants();
        clock.Advance(Duration);
        cache.CleanUp();
        cache.EstimatedCount.Should().Be(0);
        engine.AssertInvariants();
    }

    private static CacheEngine<int, string> CreateEngine(
        FakeTimeProvider clock,
        string expiration,
        bool scheduler = false,
        LoadingCacheTestHooks? hooks = null,
        IExpiry<int, string>? expiry = null
    ) =>
        new(
            new CacheEngineOptions<int, string>
            {
                MaximumSize = 512,
                MaxConcurrentLoads = 2,
                TimeProvider = clock,
                ExpireAfterWrite = expiration is "write" or "both" ? Duration : null,
                ExpireAfterAccess = expiration is "access" or "both" ? Duration : null,
                Expiry = expiry ?? (expiration == "variable" ? new ConstantExpiry() : null),
                EnableExpirationScheduler = scheduler,
                TestHooks = hooks,
            }
        );

    private static void SetDuration(Cache<int, string> cache, string expiration, TimeSpan duration)
    {
        if (expiration == "variable")
        {
            cache.Policy.VariableExpiration!.SetExpiresAfter(1, duration).Should().BeTrue();
        }
        else
        {
            IFixedExpirationPolicy<int> policy =
                expiration == "write"
                    ? cache.Policy.ExpireAfterWrite!
                    : cache.Policy.ExpireAfterAccess!;
            policy.SetDuration(duration);
        }
    }

    private const BindingFlags InstanceMembers =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static object? ReadField(object instance, string name) =>
        instance.GetType().GetField(name, InstanceMembers)!.GetValue(instance);

    private static T ReadProperty<T>(object instance, string name) =>
        (T)instance.GetType().GetProperty(name, InstanceMembers)!.GetValue(instance)!;

    private static object? Invoke(object instance, string name, params object?[] arguments) =>
        (
            instance.GetType().GetMethod(name, InstanceMembers)
            ?? throw new MissingMethodException(instance.GetType().Name, name)
        ).Invoke(instance, arguments);

    private sealed class ConstantExpiry : IExpiry<int, string>
    {
        internal TimeSpan Initial { get; set; } = Duration;

        public TimeSpan ExpireAfterCreate(int key, string value, TimeSpan currentDuration) =>
            Initial;

        public TimeSpan ExpireAfterUpdate(int key, string value, TimeSpan currentDuration) =>
            Duration;

        public TimeSpan ExpireAfterRead(int key, string value, TimeSpan currentDuration) =>
            currentDuration;
    }
}
