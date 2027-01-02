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
bool skew = args[2] switch
{
    "spread" => false,
    "one-stripe" => true,
    _ => throw new ArgumentException("Use spread or one-stripe."),
};
bool load = args[3] switch
{
    "load" => true,
    "put" => false,
    _ => throw new ArgumentException("Use load or put."),
};
const int count = 65536;
var keys = Enumerable.Range(0, count).Select(id => new Key(id, skew)).ToArray();
new Random(81537).Shuffle(keys);
using var process = Process.GetCurrentProcess();
Console.WriteLine("round,ns,cpu,gc,bytes,waits,final");
for (int round = 0; round < rounds; round++)
{
    using var cache = CacheBuilder
        .CreateWeighted<Key, Key>(count * 2, count * 2, static (_, _) => 2)
        .ExpireAfterWrite(TimeSpan.FromHours(1))
        .RecordStatistics()
        .BuildLoading(static key =>
        {
            key.Calls++;
            return key;
        });
    using var ready = new CountdownEvent(workers);
    using var start = new ManualResetEventSlim();
    using var finish = new CountdownEvent(workers);
    var crew = Enumerable
        .Range(0, workers)
        .Select(worker => new Thread(() =>
        {
            ready.Signal();
            start.Wait();
            for (int i = worker; i < count; i += workers)
            {
                var key = keys[i];
                if (load)
                {
                    if (!ReferenceEquals(key, cache.Get(key)))
                        throw new InvalidOperationException("Wrong result.");
                }
                else
                    cache.Put(key, key);
            }
            finish.Signal();
        }))
        .ToArray();
    foreach (var t in crew)
        t.Start();
    ready.Wait();
    var pause = GC.GetTotalPauseDuration();
    long alloc = GC.GetTotalAllocatedBytes(true),
        locks = Monitor.LockContentionCount;
    var cpu = process.TotalProcessorTime;
    long begin = Stopwatch.GetTimestamp();
    start.Set();
    finish.Wait();
    cache.CleanUp();
    double ns = Stopwatch.GetElapsedTime(begin).TotalNanoseconds / count;
    double taken = (process.TotalProcessorTime - cpu).TotalNanoseconds / count;
    double allocated = (GC.GetTotalAllocatedBytes(true) - alloc) / (double)count;
    double gc = (GC.GetTotalPauseDuration() - pause).TotalNanoseconds / count;
    long waits = Monitor.LockContentionCount - locks;
    foreach (var t in crew)
        t.Join();
    int calls = load ? count : 0;
    var stats = cache.Statistics;
    if (
        stats.Misses != calls
        || stats.LoadsStarted != calls
        || stats.LoadSuccesses != calls
        || stats.InFlightLoads != 0
        || stats.MaintenanceFaults != 0
        || stats.WriteBufferBacklog != 0
        || cache.EstimatedCount != count
        || stats.Evictions != 0
        || cache.Policy.Eviction!.WeightedSize != count * 2
    )
        throw new InvalidOperationException("Incorrect fill.");
    foreach (var key in keys)
    {
        if (
            key.Calls != (load ? 1 : 0)
            || !cache.Policy.TryGetQuietly(key, out var hit)
            || !ReferenceEquals(key, hit)
        )
            throw new InvalidOperationException("Lost or duplicated mapping.");
        key.Calls = 0;
    }
    Console.WriteLine(
        $"{round},{ns:F4},{taken:F4},{gc:F4},{allocated:F4},{waits},{cache.EstimatedCount}"
    );
}

sealed class Key(int id, bool skew)
{
    internal int Calls;

    public override int GetHashCode()
    {
        uint hash = skew ? (uint)id << 8 : unchecked((uint)id * 2654435769u);
        return (int)(hash ^ (hash >> 16));
    }
}
