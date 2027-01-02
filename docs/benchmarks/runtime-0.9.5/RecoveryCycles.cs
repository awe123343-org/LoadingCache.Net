using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LoadingCache;

// Standalone probe. Keep the same live cache throughout the run.
// An idle interval is part of the workload. No assertion relies on its duration.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 7)
    throw new ArgumentException(
        "Use ttl|variable capacity workers cycles idleMs payload live|retained."
    );
int Parse(int index) => int.Parse(args[index], CultureInfo.InvariantCulture);
int capacity = Parse(1),
    workers = Parse(2),
    cycles = Parse(3),
    idleMs = Parse(4),
    payload = Parse(5);
bool retained = args[6] switch
{
    "retained" => true,
    "live" => false,
    _ => throw new ArgumentException("Expected live or retained."),
};
if (
    capacity < 4096
    || capacity % 1024 != 0
    || cycles < 1
    || workers < 1
    || workers > 128
    || idleMs < 0
    || payload < 8
)
    throw new ArgumentOutOfRangeException(nameof(args));
int high = checked(3 * capacity),
    low = capacity / 2,
    small = capacity / 64;
_ = checked(cycles * (high + low));
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} ServerGC={GCSettings.IsServerGC} processors={Environment.ProcessorCount}"
);
var clock = new Clock();
var builder = CacheBuilder
    .CreateWeighted<int, byte[]>(capacity * 2L, capacity * 2, static (_, _) => 2)
    .TimeProvider(clock)
    .RecordStatistics();
var duration = TimeSpan.FromSeconds(5);
if (args[0] == "ttl")
    builder.ExpireAfterWrite(duration);
else if (args[0] == "variable")
    builder.ExpireAfter(new Rules(duration));
else
    throw new ArgumentException("Invalid expiration mode.");
using var cache = builder.Build();
var eviction = cache.Policy.Eviction;
using var process = Process.GetCurrentProcess();
var samples = new WeakReference<byte[]>[(high + low) / 1024];
int seen = 0;
Console.WriteLine(
    "cycle,phase,count,backlog,expired,evicted,passes,wallUs,cpuUs,allocated,pauseUs,gen0,gen1,gen2,used,heap,committed,fragmented,available,rss,limit,current,peak,samples,alive"
);
long start = 0,
    allocated = 0,
    workerBytes = 0;
int gen0 = 0,
    gen1 = 0,
    gen2 = 0;
TimeSpan cpu = default,
    pause = default;
void Begin()
{
    process.Refresh();
    cpu = process.TotalProcessorTime;
    workerBytes = 0;
    allocated = GC.GetAllocatedBytesForCurrentThread();
    pause = GC.GetTotalPauseDuration();
    gen0 = GC.CollectionCount(0);
    gen1 = GC.CollectionCount(1);
    gen2 = GC.CollectionCount(2);
    start = Stopwatch.GetTimestamp();
}
static long Cgroup(string name)
{
    string path = Path.Join("/sys/fs/cgroup", "memory." + name);
    return File.Exists(path) && long.TryParse(File.ReadAllText(path), out long value) ? value : -1;
}

void End(int cycle, string phase, int passes = 0, bool audit = false)
{
    double elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated + workerBytes;
    if (bytes < 0)
        throw new InvalidOperationException("Invalid allocation delta.");
    process.Refresh();
    double cpuUs = (process.TotalProcessorTime - cpu).TotalMicroseconds;
    double pauseUs = (GC.GetTotalPauseDuration() - pause).TotalMicroseconds;
    int g0 = GC.CollectionCount(0) - gen0,
        g1 = GC.CollectionCount(1) - gen1,
        g2 = GC.CollectionCount(2) - gen2;
    long used = GC.GetTotalMemory(false);
    var info = GC.GetGCMemoryInfo();
    var s = cache.Statistics;
    int checkedCount = audit ? samples.Length : 0;
    int alive = audit ? CheckSamples(samples, cache, seen - high - low) : 0;
    if (s.MaintenanceFaults != 0 || s.InFlightLoads != 0 || s.LoadsStarted != 0)
        throw new InvalidOperationException("Unexpected maintenance fault or load.");
    Console.WriteLine(
        $"{cycle},{phase},{cache.EstimatedCount},{s.WriteBufferBacklog},{s.ExpiredRemovals},{s.WeightRemovals},{passes},{elapsed:F1},{cpuUs:F1},{bytes},{pauseUs:F1},{g0},{g1},{g2},{used},{info.HeapSizeBytes},{info.TotalCommittedBytes},{info.FragmentedBytes},{info.TotalAvailableMemoryBytes},{process.WorkingSet64},{Cgroup("max")},{Cgroup("current")},{Cgroup("peak")},{checkedCount},{alive}"
    );
}

void Idle(int cycle, string name)
{
    Begin();
    Task.Delay(idleMs).GetAwaiter().GetResult();
    End(cycle, name);
}
void Collect(int cycle, string name)
{
    if (!retained)
        return;
    Begin();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    End(cycle, name, audit: cycle >= 0 && name != "full-gc");
}
void Reconcile(int expected)
{
    var s = cache.Statistics;
    if (
        cache.EstimatedCount != expected
        || eviction.WeightedSize != 2L * expected
        || s.WeightRemovals + s.ExpiredRemovals + expected != seen
        || s.WriteBufferBacklog != 0
    )
        throw new InvalidOperationException(
            $"Unsettled. Expected {expected}, actual {cache.EstimatedCount}, weight {eviction.WeightedSize}, removed {s.WeightRemovals}+{s.ExpiredRemovals}, writes {seen}."
        );
}
Begin();
End(-1, "start");
Collect(-1, "base-gc");
for (int cycle = 0; cycle < cycles; cycle++)
{
    int first = seen;
    if (eviction.Maximum != 2L * capacity)
    {
        Begin();
        eviction.SetMaximum(2L * capacity);
        End(cycle, "grow");
    }
    Begin();
    workerBytes = Burst(cache, workers, first, high, payload, samples);
    seen += high;
    End(cycle, "burst");
    Idle(cycle, "idle");
    Begin();
    cache.CleanUp();
    End(cycle, "settle", 1);
    Reconcile(capacity);
    Collect(cycle, "full-gc");
    Begin();
    Write(cache, first, high, high + low, payload, samples);
    seen += low;
    cache.CleanUp();
    End(cycle, "single", 1);
    Reconcile(capacity);

    if ((cycle & 1) == 0)
    {
        Begin();
        eviction.SetMaximum(2L * small);
        cache.CleanUp();
        End(cycle, "shrink", 1);
        Reconcile(small);
        Idle(cycle, "small-idle");
        Collect(cycle, "small-gc");
    }
    long before = cache.EstimatedCount;
    long expired = cache.Statistics.ExpiredRemovals;
    clock.Advance(duration);
    Begin();
    int passes = 0;
    do
    {
        cache.CleanUp();
        ++passes;
    } while (cache.EstimatedCount > 0 && passes < before + 1);
    End(cycle, "expire", passes);
    Reconcile(0);
    if (cache.Statistics.ExpiredRemovals - expired != before)
        throw new InvalidOperationException("Expired removal count differs.");
    Idle(cycle, "empty-idle");
    Collect(cycle, "empty-gc");
}
GC.KeepAlive(cache);

[MethodImpl(MethodImplOptions.NoInlining)]
static long Burst(
    ICache<int, byte[]> cache,
    int workers,
    int first,
    int count,
    int size,
    WeakReference<byte[]>[] samples
)
{
    using var ready = new CountdownEvent(workers);
    using var start = new ManualResetEventSlim();
    long total = 0;
    var writers = new Thread[workers];
    for (int w = 0; w < workers; w++)
    {
        int from = (int)((long)w * count / workers),
            to = (int)((long)(w + 1) * count / workers);
        writers[w] = new Thread(() =>
        {
            ready.Signal();
            start.Wait();
            long before = GC.GetAllocatedBytesForCurrentThread();
            Write(cache, first, from, to, size, samples);
            Interlocked.Add(ref total, GC.GetAllocatedBytesForCurrentThread() - before);
        });
        writers[w].Start();
    }
    ready.Wait();
    start.Set();
    foreach (var writer in writers)
        writer.Join();
    return total;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Write(
    ICache<int, byte[]> cache,
    int first,
    int from,
    int to,
    int size,
    WeakReference<byte[]>[] samples
)
{
    for (int i = from; i < to; i++)
    {
        var value = new byte[size];
        BitConverter.TryWriteBytes(value, first + i);
        value[^1] = 1;
        cache.Put(first + i, value);
        if ((i & 1023) == 0)
            samples[i >> 10] = new WeakReference<byte[]>(value);
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int CheckSamples(WeakReference<byte[]>[] samples, ICache<int, byte[]> cache, int first)
{
    int alive = 0;
    for (int i = 0; i < samples.Length; ++i)
    {
        int key = first + i * 1024;
        bool present = cache.Policy.TryGetQuietly(key, out var current);
        if (
            samples[i].TryGetTarget(out var value) != present
            || !ReferenceEquals(current, value)
            || (present && (BitConverter.ToInt32(value!) != key || value![^1] != 1))
        )
            throw new InvalidOperationException($"Retained or missing payload {key}.");
        alive += present ? 1 : 0;
    }
    return alive;
}

sealed class Clock : TimeProvider
{
    private long _timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Volatile.Read(ref _timestamp);

    public void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
}

sealed class Rules(TimeSpan lifetime) : IExpiry<int, byte[]>
{
    public TimeSpan ExpireAfterCreate(int key, byte[] value, TimeSpan currentDuration) => lifetime;

    public TimeSpan ExpireAfterUpdate(int key, byte[] value, TimeSpan currentDuration) => lifetime;

    public TimeSpan ExpireAfterRead(int key, byte[] value, TimeSpan currentDuration) =>
        currentDuration;
}
