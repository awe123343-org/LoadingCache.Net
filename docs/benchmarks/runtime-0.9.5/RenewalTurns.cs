using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
int rounds = int.Parse(args[0], CultureInfo.InvariantCulture);
int workers = int.Parse(args[1], CultureInfo.InvariantCulture);
string mode = args[2];
bool timing = args[3] switch
{
    "rate" => false,
    "sample" => true,
    _ => throw new ArgumentException("Expected sample or rate."),
};
bool manual = args[4] switch
{
    "clock" => true,
    "system" => false,
    _ => throw new ArgumentException("Expected clock or system."),
};
bool write = mode == "put",
    shared = mode == "shared";
if (workers is < 2 or > 64 || (!write && !shared && mode != "read"))
    throw new ArgumentException("Check workers and operation.");
const int Size = 65536,
    Phase = 8 * Size,
    Ramp = 8192;
int[] counts = [Phase, Phase, Ramp, Phase - Ramp];
var keys = Enumerable.Range(0, Size).Select(i => new Key(i)).ToArray();
var updates = Enumerable
    .Range(0, 4)
    .Select(p => Enumerable.Range(0, Size).Select(i => new Key(i)).ToArray())
    .ToArray();
long[] samples = timing ? new long[3 * Phase] : [];
var rules = new Rules();
var clock = new Clock();
using var process = Process.GetCurrentProcess();
Console.WriteLine("round,phase,n,ns,cpu,gc,bytes,waits,drops,p999,p9999,p99999,max,cleanupUs");
for (int round = 0; round < rounds; round++)
{
    clock.Now = 0;
    rules.Next = TimeSpan.FromMinutes(1);
    using var cache = CacheBuilder
        .Create<Key, Key>(Size)
        .TimeProvider(manual ? clock : TimeProvider.System)
        .ExpireAfter(rules)
        .RecordStatistics()
        .Build();
    var expiry = cache.Policy.VariableExpiration!;
    for (int i = 0; i < Size; i++)
        cache.Put(keys[i], keys[i]);
    cache.CleanUp();
    using var ready = new CountdownEvent(workers);
    using var launch = new ManualResetEventSlim();
    using var done = new CountdownEvent(workers);
    using var stop = new ManualResetEventSlim();
    var records = new (double ns, double cpu, double gc, double bytes, long waits, long drops)[4];
    void Operate(int phase, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            int index = i & (Size - 1);
            Key k = keys[index];
            long mark = timing ? Stopwatch.GetTimestamp() : 0;
            if (write)
                cache.Put(k, updates[phase][index]);
            else if (!cache.TryGet(k, out var value) || !ReferenceEquals(value, k))
                throw new InvalidOperationException("Stale mapping.");
            if (timing)
                samples[i] = Stopwatch.GetTimestamp() - mark;
        }
    }
    var crew = Enumerable
        .Range(0, workers)
        .Select(id => new Thread(() =>
        {
            int start = Phase + (int)((long)id * Phase / workers);
            int end = Phase + (int)((long)(id + 1) * Phase / workers);
            int lo = id * Size / workers,
                hi = (id + 1) * Size / workers;
            ready.Signal();
            launch.Wait();
            // Give every worker exactly one disjoint segment per sweep, or overlap the keys.
            if (shared)
                Operate(1, start, end);
            else
                for (int s = Phase; s < 2 * Phase; s += Size)
                    Operate(1, s + lo, s + hi);
            done.Signal();
            stop.Wait();
        }))
        .ToArray();
    foreach (var t in crew)
        t.Start();
    ready.Wait();
    int pos = 0;
    double cleanupUs = 0;
    long last = 0;
    long previousDrops = cache.Statistics.DroppedReadEvents;
    for (int phase = 0; phase < counts.Length; phase++)
    {
        int n = counts[phase];
        clock.Now += TimeSpan.TicksPerSecond;
        rules.Next = TimeSpan.FromSeconds(phase is 1 or 3 ? 90 : 120);
        var gc = GC.GetTotalPauseDuration();
        long waits = Monitor.LockContentionCount;
        long bytes = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        last = Stopwatch.GetTimestamp();
        if (phase == 1)
        {
            launch.Set();
            done.Wait();
        }
        else
            Operate(phase, pos, pos + n);
        if (phase == 3)
        {
            long mark = Stopwatch.GetTimestamp();
            cache.CleanUp();
            cleanupUs = Stopwatch.GetElapsedTime(mark).TotalMicroseconds;
        }
        double ns = Stopwatch.GetElapsedTime(last).TotalNanoseconds / n;
        double cost = (process.TotalProcessorTime - cpu).TotalNanoseconds / n;
        long dropped = cache.Statistics.DroppedReadEvents;
        records[phase] = (
            ns,
            cost,
            (GC.GetTotalPauseDuration() - gc).TotalNanoseconds / n,
            (GC.GetTotalAllocatedBytes(true) - bytes) / (double)n,
            Monitor.LockContentionCount - waits,
            dropped - previousDrops
        );
        previousDrops = dropped;
        pos += n;
        if (!manual)
            continue;
        for (int i = 0; i < Size; i++)
        {
            bool prior = phase == 2 && i >= Ramp;
            int turn = prior ? phase - 1 : phase;
            TimeSpan expected = prior ? TimeSpan.FromSeconds(89) : rules.Next;
            if (
                expiry.GetExpiresAfter(keys[i]) != expected
                || !cache.Policy.TryGetQuietly(keys[i], out var actual)
                || !ReferenceEquals(actual, write ? updates[turn][i] : keys[i])
            )
                throw new InvalidOperationException($"Incorrect deadline or value at {phase} {i}.");
        }
    }
    stop.Set();
    foreach (var t in crew)
        t.Join();
    var stats = cache.Statistics;
    if (
        stats.Hits != (write ? 0 : 3 * Phase)
        || stats.Misses != 0
        || stats.MaintenanceFaults != 0
        || cache.EstimatedCount != Size
        || stats.WriteBufferBacklog != 0
        || stats.Evictions != 0
    )
        throw new InvalidOperationException("Unexpected accounting.");
    for (int i = 0; i < Size; i++)
    {
        TimeSpan? left = expiry.GetExpiresAfter(keys[i]);
        TimeSpan lower = manual
            ? rules.Next
            : rules.Next - Stopwatch.GetElapsedTime(last) - TimeSpan.FromTicks(1);
        if (
            left is null
            || left < lower
            || left > rules.Next
            || !cache.Policy.TryGetQuietly(keys[i], out var actual)
            || !ReferenceEquals(actual, write ? updates[3][i] : keys[i])
        )
            throw new InvalidOperationException("Lost final renewal.");
    }
    if (manual)
    {
        clock.Now += rules.Next.Ticks;
        // Visibility must end at equality, even if the wheel has not visited this bucket.
        foreach (var k in keys)
            if (cache.Policy.TryGetQuietly(k, out _))
                throw new InvalidOperationException("Stale read at equality.");
        clock.Now += TimeSpan.TicksPerMinute;
        for (int i = 0; i < Size / 8 && cache.EstimatedCount != 0; i++)
            cache.CleanUp();
        if (cache.EstimatedCount != 0 || cache.Statistics.MaintenanceFaults != 0)
            throw new InvalidOperationException(
                $"Failed to retire {cache.EstimatedCount} entries."
            );
    }
    pos = 0;
    for (int phase = 0; phase < counts.Length; phase++)
    {
        var rec = records[phase];
        int n = counts[phase];
        if (timing)
            Array.Sort(samples, pos, n);
        double Tail(double q) =>
            timing ? samples[pos + (int)Math.Ceiling(n * q) - 1] * 1e6 / Stopwatch.Frequency : 0;
        Console.WriteLine(
            $"{round},{phase},{n},{rec.ns:F3},{rec.cpu:F3},{rec.gc:F3},{rec.bytes:F3},{rec.waits},{rec.drops},{Tail(.999):F3},{Tail(.9999):F3},{Tail(.99999):F3},{Tail(1):F3},{(phase == 3 ? cleanupUs : 0):F3}"
        );
        pos += n;
    }
}

sealed class Key(int id)
{
    public override int GetHashCode() => id;
}

sealed class Clock : TimeProvider
{
    public long Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Volatile.Read(ref Now);
}

sealed class Rules : IExpiry<Key, Key>
{
    public TimeSpan Next;

    public TimeSpan ExpireAfterRead(Key key, Key value, TimeSpan remaining) => Next;

    public TimeSpan ExpireAfterUpdate(Key key, Key value, TimeSpan remaining) => Next;

    public TimeSpan ExpireAfterCreate(Key key, Key value, TimeSpan remaining) => Next;
}
