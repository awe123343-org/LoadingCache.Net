using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// Separate diagnostic lane. Every load pays for two timestamps.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int Capacity = 65_536;
const int Length = 524_288;
const int Rounds = 14;
int workers = int.Parse(args[0], CultureInfo.InvariantCulture);
if (workers is < 1 or > 128 || !GCSettings.IsServerGC)
    throw new ArgumentException("Use Server GC and 1 to 128 workers.");
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);
Console.Error.WriteLine(Stopwatch.Frequency);

long callbacks = 0;
bool weighted = args[1] is "weight" or "weight-ttl";
var builder = args[1] switch
{
    "weight" or "weight-ttl" => CacheBuilder.CreateWeighted<Key, Key>(
        Capacity * 2,
        Capacity * 2,
        static (_, _) => 2
    ),
    "plain" => CacheBuilder.Create<Key, Key>(Capacity),
    "listener" => CacheBuilder
        .Create<Key, Key>(Capacity)
        .EvictionListener(_ => Interlocked.Increment(ref callbacks)),
    _ => throw new ArgumentException("Expected weight, weight-ttl, plain or listener."),
};
if (args[1] == "weight-ttl")
    builder.ExpireAfterWrite(TimeSpan.FromMinutes(20));
using var cache = builder.RecordStatistics().BuildLoading(static key => key);
using var process = Process.GetCurrentProcess();
for (int i = 0; i < 2 * Capacity; i++)
{
    var key = new Key();
    cache.Put(key, key);
}
cache.CleanUp();
AwaitCallbacks(Capacity);

// The last batch may already be with a timer dispatching outside the policy lock.
void AwaitCallbacks(long expected)
{
    if (args[1] != "listener")
        return;
    if (Volatile.Read(ref callbacks) < expected)
        SpinWait.SpinUntil(() => Volatile.Read(ref callbacks) >= expected, TimeSpan.FromSeconds(5));
    if (Volatile.Read(ref callbacks) != expected)
        throw new InvalidOperationException("Wrong eviction listener count.");
}

var ticks = new long[Length];
var peaks = new long[workers];
double Micros(double p) =>
    Stopwatch.GetElapsedTime(0, ticks[(int)((Length - 1) * p)]).TotalMicroseconds;

Console.WriteLine("round,ns,cpuNs,bytes,pauseNs,peak,pressure,locks,p99us,p999us,p9999us,over1ms");
for (int round = 0; round < Rounds; round++)
{
    using var ready = new CountdownEvent(workers);
    using var start = new ManualResetEventSlim();
    void Load(int worker)
    {
        int first = worker * Length / workers;
        int end = (worker + 1) * Length / workers;
        long peak = 0;
        ready.Signal();
        start.Wait();
        for (int i = first; i < end; i++)
        {
            var key = new Key();
            long t0 = Stopwatch.GetTimestamp();
            var result = cache.Get(key);
            ticks[i] = Stopwatch.GetTimestamp() - t0;
            if (!ReferenceEquals(key, result))
                throw new InvalidOperationException("Wrong value.");
            if ((i & 1023) == 0)
                peak = Math.Max(peak, cache.EstimatedCount);
        }
        peaks[worker] = peak;
    }
    var threads = Enumerable.Range(0, workers).Select(w => new Thread(() => Load(w))).ToArray();
    foreach (var thread in threads)
        thread.Start();
    ready.Wait();
    var before = cache.Statistics;
    long delivered = Volatile.Read(ref callbacks);
    long locks = Monitor.LockContentionCount;
    var pause = GC.GetTotalPauseDuration();
    long allocated = GC.GetTotalAllocatedBytes(true);
    var cpu = process.TotalProcessorTime;
    long begin = Stopwatch.GetTimestamp();
    start.Set();
    foreach (var thread in threads)
        thread.Join();
    cache.CleanUp();
    AwaitCallbacks(delivered + Length);
    double ns = Stopwatch.GetElapsedTime(begin).TotalNanoseconds / Length;
    double cpuNs = (process.TotalProcessorTime - cpu).TotalNanoseconds / Length;
    double bytes = (double)(GC.GetTotalAllocatedBytes(true) - allocated) / Length;
    double pauseNs = (GC.GetTotalPauseDuration() - pause).TotalNanoseconds / Length;
    locks = Monitor.LockContentionCount - locks;
    var after = cache.Statistics;
    if (
        cache.EstimatedCount != Capacity
        || cache.Policy.Eviction.WeightedSize != Capacity * (weighted ? 2 : 1)
        || after.Misses - before.Misses != Length
        || after.Hits != before.Hits
        || after.LoadSuccesses - before.LoadSuccesses != Length
        || after.LoadsStarted - before.LoadsStarted != Length
        || after.Evictions - before.Evictions != Length
        || after.InFlightLoads != 0
        || after.MaintenanceBacklog != 0
        || after.MaintenanceFaults != 0
        || Volatile.Read(ref callbacks) - delivered != (args[1] == "listener" ? Length : 0)
    )
        throw new InvalidOperationException("Invalid window.");

    Array.Sort(ticks);
    if (args.Length == 3)
    {
        using var file = File.Create($"{args[2]}-{round}.bin");
        file.Write(MemoryMarshal.AsBytes(ticks.AsSpan(Length - 8192)));
    }
    long pressure = after.WriteBufferPressure - before.WriteBufferPressure;
    int slow = ticks.Count(t => t > Stopwatch.Frequency / 1000);
    Console.WriteLine(
        $"{round},{ns:F3},{cpuNs:F3},{bytes:F3},{pauseNs:F3},{peaks.Max()},{pressure},{locks},{Micros(.99):F3},{Micros(.999):F3},{Micros(.9999):F3},{slow}"
    );
}

sealed class Key;
