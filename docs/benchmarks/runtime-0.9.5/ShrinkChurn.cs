using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// Separate the cost of dropping the limit from the cost of continuing
// to operate at the smaller size. A fresh cache at the same limit is a control.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 5)
    throw new ArgumentException("Use initial target calls windows size|ttl|weighted.");
int initial = int.Parse(args[0], CultureInfo.InvariantCulture);
int target = int.Parse(args[1], CultureInfo.InvariantCulture);
int calls = int.Parse(args[2], CultureInfo.InvariantCulture);
int windows = int.Parse(args[3], CultureInfo.InvariantCulture);
if (target <= 0 || target > initial || calls < 10000 || windows < 2)
    throw new ArgumentOutOfRangeException(nameof(args));
_ = checked(initial + calls * windows);
int unit = args[4] switch
{
    "size" or "ttl" => 1,
    "weighted" => 2,
    _ => throw new ArgumentException("Unknown profile."),
};
var builder =
    unit == 1
        ? CacheBuilder.Create<int, int>(initial)
        : CacheBuilder.CreateWeighted<int, int>(initial * 2L, checked(2 * initial), static (_, _) =>
            2
        );
if (args[4] != "size")
    builder.ExpireAfterWrite(TimeSpan.FromHours(1));

using var cache = builder.RecordStatistics().Build();
var policy = cache.Policy.Eviction;
using var process = Process.GetCurrentProcess();
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} server={GCSettings.IsServerGC} frequency={Stopwatch.Frequency}"
);
var latencies = new long[calls];
Console.WriteLine(
    "round,initial,target,resizeUs,resizeCpuUs,resizeBytes,ns,cpu,bytes,pauseUs,p99,p999,p9999,maxUs,over10,over100,over1ms,over10ms,slowUs,cleanupUs,retainedMiB"
);

void Check(int expected, int next)
{
    var stats = cache.Statistics;
    if (
        cache.EstimatedCount != expected
        || policy.Maximum != expected * (long)unit
        || policy.WeightedSize != expected * (long)unit
        || stats.Evictions != next - expected
        || stats.ExpiredRemovals != 0
        || stats.MaintenanceFaults != 0
        || stats.WriteBufferBacklog != 0
    )
        throw new InvalidOperationException("Unexpected capacity or eviction count.");
}

for (int i = 0; i < initial; i++)
    cache.Put(i, i);
cache.CleanUp();
Check(initial, initial);

long TotalBytes() => GC.GetTotalAllocatedBytes(true);
double Us(long ticks) => ticks * (1e6 / Stopwatch.Frequency);
double Rank(double q) => Us(latencies[checked((int)Math.Ceiling(q * calls)) - 1]);
int Over(double us) => latencies.Count(t => Us(t) > us);

var baseCpu = process.TotalProcessorTime;
long baseBytes = TotalBytes();
long start = Stopwatch.GetTimestamp();
policy.SetMaximum(target * (long)unit);
cache.CleanUp();
double resizeUs = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
double resizeCpuUs = (process.TotalProcessorTime - baseCpu).TotalMicroseconds;
long resizeBytes = TotalBytes() - baseBytes;
Check(target, initial);
int key = initial;
for (int round = 0; round < windows; ++round)
{
    baseCpu = process.TotalProcessorTime;
    var paused = GC.GetTotalPauseDuration();
    baseBytes = TotalBytes();
    start = Stopwatch.GetTimestamp();
    for (int i = 0; i < calls; ++i, ++key)
    {
        long t = Stopwatch.GetTimestamp();
        cache.Put(key, key);
        latencies[i] = Stopwatch.GetTimestamp() - t;
    }
    long cleanup = Stopwatch.GetTimestamp();
    cache.CleanUp();
    long end = Stopwatch.GetTimestamp();
    var cpu = (process.TotalProcessorTime - baseCpu).TotalNanoseconds / calls;
    double pauseUs = (GC.GetTotalPauseDuration() - paused).TotalMicroseconds;
    var bytes = (TotalBytes() - baseBytes) / (double)calls;
    Check(target, key);
    Array.Sort(latencies);
    double elapsed = Us(end - start) * 1000 / calls;
    double slowUs = Us(latencies.Where(t => Us(t) > 100).Sum());
    double retained = round == windows - 1 ? GC.GetTotalMemory(true) / 1048576.0 : -1;
    Console.WriteLine(
        $"{round},{initial},{target},{resizeUs:F3},{resizeCpuUs:F3},{resizeBytes},{elapsed:F3},{cpu:F3},{bytes:F3},{pauseUs:F3},{Rank(.99):F3},{Rank(.999):F3},{Rank(.9999):F3},{Us(latencies[^1]):F3},{Over(10)},{Over(100)},{Over(1000)},{Over(10000)},{slowUs:F3},{Us(end - cleanup):F3},{retained:F3}"
    );
}
GC.KeepAlive(cache);
