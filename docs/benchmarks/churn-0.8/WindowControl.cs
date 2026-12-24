using System.Diagnostics;
using System.Globalization;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
bool reuse = args.Single() switch
{
    "fresh" => false,
    "continuous" => true,
    _ => throw new ArgumentException("Choose fresh or continuous."),
};
const int Capacity = 65536;
const int Length = 524288;
const int Warmups = 6;
const int Rounds = Warmups + 8;
var keys = new Key[Length * Rounds];
for (int i = 0; i < keys.Length; i++)
    keys[i] = new Key(i);

using var process = Process.GetCurrentProcess();
ILoadingCache<Key, Key>? cache = null;
Console.WriteLine("round,warmup,ns,cpuNs,allocatedBytes,pauseNs,gen0,gen1,gen2");
for (int i = 0; i < Rounds; i++)
{
    if (cache is null || !reuse)
    {
        cache?.Dispose();
        cache = CacheBuilder
            .Create<Key, Key>(Capacity)
            .RecordStatistics()
            .ExpireAfterWrite(TimeSpan.FromHours(1))
            .BuildLoading(static key =>
            {
                key.Calls++;
                return key;
            });
        for (int k = 0; k < 2 * Capacity; k++)
        {
            var seed = new Key(~k);
            cache.Put(seed, seed);
        }
        cache.CleanUp();
    }

    var before = cache.Statistics;
    if (cache.EstimatedCount != Capacity)
        throw new InvalidOperationException("Incorrect starting size.");
    int begin = i * Length;
    int end = begin + Length;
    int g0 = GC.CollectionCount(0);
    int g1 = GC.CollectionCount(1);
    int g2 = GC.CollectionCount(2);
    var pause = GC.GetTotalPauseDuration();
    long allocated = GC.GetTotalAllocatedBytes(precise: true);
    var cpu = process.TotalProcessorTime;
    long start = Stopwatch.GetTimestamp();
    for (int j = begin; j < end; j++)
    {
        var key = keys[j];
        if (!ReferenceEquals(cache.Get(key), key))
            throw new InvalidOperationException("Incorrect value.");
    }
    cache.CleanUp();
    var elapsed = Stopwatch.GetElapsedTime(start);
    cpu = process.TotalProcessorTime - cpu;
    allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
    pause = GC.GetTotalPauseDuration() - pause;
    g0 = GC.CollectionCount(0) - g0;
    g1 = GC.CollectionCount(1) - g1;
    g2 = GC.CollectionCount(2) - g2;
    var after = cache.Statistics;
    if (
        cache.EstimatedCount != Capacity
        || cache.Policy.Eviction!.WeightedSize != Capacity
        || after.Hits != before.Hits
        || after.Misses - before.Misses != Length
        || after.LoadsStarted - before.LoadsStarted != Length
        || after.LoadSuccesses - before.LoadSuccesses != Length
        || after.Evictions - before.Evictions != Length
        || after.InFlightLoads != 0
        || after.MaintenanceBacklog != 0
        || after.MaintenanceFaults != 0
    )
        throw new InvalidOperationException("Invalid sample.");
    for (int j = begin; j < end; j++)
        if (keys[j].Calls != 1)
            throw new InvalidOperationException("Incorrect loader count.");
    Console.WriteLine(
        $"{i},{i < Warmups},{elapsed.TotalNanoseconds / Length:F5},{cpu.TotalNanoseconds / Length:F5},{(double)allocated / Length:F5},{pause.TotalNanoseconds / Length:F5},{g0},{g1},{g2}"
    );
}
cache?.Dispose();
GC.KeepAlive(keys);

sealed class Key(int id)
{
    public int Calls;

    public override int GetHashCode() => id;
}
