using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// Fire the first alarm punctually after a cohort becomes due. Use the real
// timer queue for every rearm. No manual cleanup inside the measured interval.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is not (3 or 4))
    throw new ArgumentException("Use capacity ttl|variable rounds [mixedOpsPerSecond].");
int n = int.Parse(args[0], CultureInfo.InvariantCulture),
    rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
int rate = args.Length == 4 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 0;
const int Requests = 32_768;
int hot = rate > 0 ? 256 : 0;
if (n < 1 || rounds < 1 || rate < 0)
    throw new ArgumentOutOfRangeException(nameof(args));
using var process = Process.GetCurrentProcess();
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} ServerGC={GCSettings.IsServerGC} processors={Environment.ProcessorCount}"
);
Console.WriteLine(
    "round,n,alarms,wallUs,cpuUs,allocated,pauseUs,busyUs,maxAlarmUs,expired,backlog,rate,allUs,p99,p999,p9999,write999,total999,total9999,lateMs,maxUs"
);
for (int round = 0; round < rounds; round++)
{
    var clock = new CohortClock();
    var builder = CacheBuilder
        .CreateWeighted<int, int>(2L * (n + hot), checked(2 * (n + hot)), static (_, _) => 2)
        .TimeProvider(clock)
        .RecordStatistics()
        .EnableExpirationScheduler();
    if (args[1] == "ttl")
        builder.ExpireAfterWrite(CohortClock.Duration);
    else if (args[1] == "variable")
        builder.ExpireAfter(new Rules());
    else
        throw new ArgumentException("Invalid expiration mode.");
    using var cache = builder.Build();
    for (int i = 0; i < n; i++)
        cache.Put(i, i);
    cache.CleanUp();
    if (cache.EstimatedCount != n || cache.Statistics.WriteBufferBacklog != 0)
        throw new InvalidOperationException("Prefill failed.");
    var alarm = clock.Alarm ?? throw new InvalidOperationException("Missing alarm.");
    if (rate > 0)
    {
        clock.Halfway();
        for (int key = n; key < n + hot; key++)
            cache.Put(key, key);
        cache.CleanUp();
    }
    var calls = rate > 0 ? new long[Requests] : [];
    var totals = rate > 0 ? new long[Requests] : [];
    var writes = rate > 0 ? new long[Requests / 8] : [];
    long drained = 0;
    void Check()
    {
        if (Volatile.Read(ref drained) == 0 && cache.EstimatedCount == hot)
            Interlocked.CompareExchange(ref drained, Stopwatch.GetTimestamp(), 0);
    }
    alarm.Measure(() =>
    {
        Check();
        return Volatile.Read(ref drained) != 0;
    });
    long bytes = GC.GetTotalAllocatedBytes(true);
    var pause = GC.GetTotalPauseDuration();
    var cpu = process.TotalProcessorTime;
    clock.Expire();
    var start = Stopwatch.GetTimestamp();
    alarm.Launch();
    if (rate > 0)
    {
        // One caller, seven reads per replacement. A deterministic schedule
        // retains queuing behind a previous call, even across a long alarm.
        for (int i = 0; i < Requests; i++)
        {
            long due = start + i * Stopwatch.Frequency / rate;
            long begin;
            while ((begin = Stopwatch.GetTimestamp()) < due)
                Thread.SpinWait(1);
            int key = n + ((i + (i >> 3)) & 255);
            if ((i & 7) == 0)
                cache.Put(key, key);
            else if (!cache.TryGet(key, out int v) || v != key)
                throw new InvalidOperationException("Lost a non-expired key.");
            long now = Stopwatch.GetTimestamp();
            calls[i] = now - begin;
            totals[i] = now - due;
            if ((i & 7) == 0)
                writes[i >> 3] = calls[i];
            if ((i & 15) == 15)
                Check();
        }
        Check();
    }
    if (Volatile.Read(ref drained) == 0 && !alarm.Done.Task.Wait(TimeSpan.FromSeconds(10)))
        throw new TimeoutException($"Remaining {cache.EstimatedCount}, alarms {alarm.Count}.");
    var wall = Stopwatch.GetElapsedTime(start, Volatile.Read(ref drained)).TotalMicroseconds;
    if (rate > 0)
        cache.CleanUp();
    var all = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    var cpuUs = (process.TotalProcessorTime - cpu).TotalMicroseconds;
    var pauseUs = (GC.GetTotalPauseDuration() - pause).TotalMicroseconds;
    long allocated = GC.GetTotalAllocatedBytes(true) - bytes;
    var s = cache.Statistics;
    if (
        cache.EstimatedCount != hot
        || s.ExpiredRemovals != n
        || s.MaintenanceFaults != 0
        || cache.Policy.Eviction.WeightedSize != 2 * hot
        || s.WriteBufferBacklog != 0
        || cache.TryGet(0, out _)
    )
        throw new InvalidOperationException("Unsettled expiration.");
    Array.Sort(calls);
    Array.Sort(totals);
    Array.Sort(writes);
    static double Rank(long[] values, double p) =>
        values.Length == 0
            ? 0
            : Stopwatch
                .GetElapsedTime(0, values[(int)Math.Ceiling(p * values.Length) - 1])
                .TotalMicroseconds;
    Console.WriteLine(
        $"{round},{n},{alarm.Count},{wall:F1},{cpuUs:F1},{allocated},{pauseUs:F1},{alarm.BusyUs:F1},{alarm.MaxAlarmUs:F1},{s.ExpiredRemovals},{s.WriteBufferBacklog},{rate},{all:F1},{Rank(calls, 0.99):F3},{Rank(calls, 0.999):F3},{Rank(calls, 0.9999):F3},{Rank(writes, 0.999):F3},{Rank(totals, 0.999):F3},{Rank(totals, 0.9999):F3},{totals.Count(t => t > Stopwatch.Frequency / 1000)},{Rank(calls, 1):F3}"
    );
}

sealed class Rules : IExpiry<int, int>
{
    public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration) =>
        CohortClock.Duration;

    public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration) =>
        CohortClock.Duration;

    public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration) =>
        currentDuration;
}

sealed class CohortClock : TimeProvider
{
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(1);
    private long _now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Volatile.Read(ref _now);

    public void Halfway() => Volatile.Write(ref _now, Duration.Ticks / 2);

    public void Expire() => Volatile.Write(ref _now, Duration.Ticks);

    public Wake? Alarm;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        var timer = new Wake(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public sealed class Wake : ITimer
    {
        private readonly CohortClock _clock;
        private readonly ITimer _timer;
        private readonly object _sync = new();
        private Func<bool>? _empty;
        private int _active;
        public readonly TaskCompletionSource Done = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public int Count { get; private set; }
        public double BusyUs { get; private set; }
        public double MaxAlarmUs { get; private set; }

        public Wake(CohortClock clock, TimerCallback callback, object? state)
        {
            _clock = clock;
            _timer = TimeProvider.System.CreateTimer(
                s =>
                {
                    var empty = Volatile.Read(ref _empty);
                    if (empty == null)
                    {
                        callback(s);
                        return;
                    }
                    lock (_sync)
                        _active++;
                    var start = Stopwatch.GetTimestamp();
                    callback(s);
                    var us = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                    lock (_sync)
                    {
                        Count++;
                        BusyUs += us;
                        MaxAlarmUs = Math.Max(MaxAlarmUs, us);
                        if (--_active == 0 && empty())
                            Done.TrySetResult();
                    }
                },
                state,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime >= TimeSpan.FromSeconds(1))
            {
                if (_clock.Alarm is not null && !ReferenceEquals(this, _clock.Alarm))
                    throw new InvalidOperationException("Ambiguous alarms.");
                _clock.Alarm = this;
            }
            return _timer.Change(dueTime, period);
        }

        public void Measure(Func<bool> empty) => Volatile.Write(ref _empty, empty);

        public void Launch() => _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);

        public void Dispose() => _timer.Dispose();

        public ValueTask DisposeAsync() => _timer.DisposeAsync();
    }
}
