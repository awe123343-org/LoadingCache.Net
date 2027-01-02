using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// Isolate a capacity change from the concurrent burst in RecoveryCycles.
// Refill the same cache with disjoint keys. No explicit collections.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 3)
    throw new ArgumentException("Use capacity size|ttl|variable rounds.");
int n = int.Parse(args[0], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
if (n < 1024 || n % 64 != 0 || rounds < 1)
    throw new ArgumentOutOfRangeException(nameof(args));
_ = checked(n * (rounds + 1));
int small = n / 64;
int weight = args[1] == "size" ? 1 : 2;
var duration = TimeSpan.FromHours(1);
var builder =
    weight == 1
        ? CacheBuilder.Create<int, int>(n)
        : CacheBuilder.CreateWeighted<int, int>(n * 2L, checked(2 * n), static (_, _) => 2);
if (args[1] == "ttl")
    builder.ExpireAfterWrite(duration);
else if (args[1] == "variable")
    builder.ExpireAfter(new Rules(duration));
else if (weight != 1)
    throw new ArgumentException("Unknown profile.");
using var cache = builder.RecordStatistics().Build();
var policy = cache.Policy.Eviction;
using var process = Process.GetCurrentProcess();
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} ServerGC={GCSettings.IsServerGC}"
);
Console.WriteLine(
    "round,n,shrinkUs,shrinkCpuUs,shrinkBytes,shrinkPauseUs,refillUs,refillCpuUs,refillBytes,refillPauseUs"
);
void Verify(int expected)
{
    var stats = cache.Statistics;
    if (
        cache.EstimatedCount != expected
        || policy.Maximum != (long)expected * weight
        || policy.WeightedSize != (long)expected * weight
        || stats.WriteBufferBacklog != 0
        || stats.ExpiredRemovals != 0
        || stats.MaintenanceFaults != 0
    )
        throw new InvalidOperationException("Unsettled reduction or refill.");
}
void Fill(int first, int end)
{
    for (int i = first; i < end; i++)
        cache.Put(i, i);
    cache.CleanUp();
    Verify(n);
}
Fill(0, n);
int next = n;
for (int round = 0; round < rounds; round++)
{
    var cpu = process.TotalProcessorTime;
    var pauses = GC.GetTotalPauseDuration();
    long bytes = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    policy.SetMaximum((long)small * weight);
    cache.CleanUp();
    var us = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
    var pause = (GC.GetTotalPauseDuration() - pauses).TotalMicroseconds;
    var spent = (process.TotalProcessorTime - cpu).TotalMicroseconds;
    Verify(small);
    if (cache.Statistics.Evictions != (round + 1L) * (n - small))
        throw new InvalidOperationException("Lost eviction.");
    cpu = process.TotalProcessorTime;
    pauses = GC.GetTotalPauseDuration();
    bytes = GC.GetAllocatedBytesForCurrentThread();
    start = Stopwatch.GetTimestamp();
    policy.SetMaximum((long)n * weight);
    Fill(next, next + n - small);
    var refill = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    long refillBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
    var refillPause = (GC.GetTotalPauseDuration() - pauses).TotalMicroseconds;
    var refillCpu = (process.TotalProcessorTime - cpu).TotalMicroseconds;
    next += n - small;
    Console.WriteLine(
        $"{round},{n},{us:F2},{spent:F2},{allocated},{pause:F2},{refill:F2},{refillCpu:F2},{refillBytes},{refillPause:F2}"
    );
}

sealed class Rules(TimeSpan ttl) : IExpiry<int, int>
{
    public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration) => ttl;

    public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration) => ttl;

    public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration) =>
        currentDuration;
}
