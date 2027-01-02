using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int Capacity = 65_536;
const int Block = 262_144;
const int Batch = 8_192;
if (
    args.Length is < 4 or > 6
    || !int.TryParse(args[0], CultureInfo.InvariantCulture, out int rounds)
    || rounds < 1
    || (args.Length == 6 && args[5] != "clean")
)
    throw new ArgumentException("Use rounds feature operation recentReads [burstWriters [clean]].");
bool settle = args.Length >= 6 && args[5] == "clean";
int burst = args.Length >= 5 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 10;
if (burst < 2 || burst > 64)
    throw new ArgumentException("Use 2 to 64 warmup writers.");
bool weighted = args[1] is "weight" or "weight-ttl";
bool load = args[2] switch
{
    "load" => true,
    "put" => false,
    _ => throw new ArgumentException("Use load or put."),
};
int readers = int.Parse(args[3], CultureInfo.InvariantCulture);
if (readers < 0 || readers > 32)
    throw new ArgumentException("Specify 0 to 32 recent reads per insertion.");
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
var keys = Enumerable.Range(0, 3 * Block + 2 * Capacity).Select(id => new Key(id)).ToArray();
using var process = Process.GetCurrentProcess();
Console.WriteLine(
    "round,prior,part,elapsedNs,cpuNs,bytes,gcNs,full,locks,peak,hits,drops,unsettled,remaining"
);
for (int round = 0; round < rounds; round++)
{
    for (int arm = 0; arm < 2; arm++)
    {
        int prior = (round + arm) % 2 == 0 ? 1 : burst;
        var builder = args[1] switch
        {
            "weight" or "weight-ttl" => CacheBuilder.CreateWeighted<Key, Key>(
                2 * Capacity,
                2 * Capacity,
                static (_, _) => 2
            ),
            "size" or "ttl" or "tti" => CacheBuilder.Create<Key, Key>(Capacity),
            _ => throw new ArgumentException("Expected size, weight, weight-ttl, ttl or tti."),
        };
        if (args[1] is "ttl" or "weight-ttl")
            builder.ExpireAfterWrite(TimeSpan.FromMinutes(20));
        if (args[1] == "tti")
            builder.ExpireAfterAccess(TimeSpan.FromMinutes(20));
        using var cache = builder.RecordStatistics().BuildLoading(static k => k);
        for (int i = 0; i < 2 * Capacity; i++)
            cache.Put(keys[i], keys[i]);
        cache.CleanUp();

        void Populate(int w, CountdownEvent ready, ManualResetEventSlim start)
        {
            int first = 2 * Capacity + w * Block / prior;
            int end = 2 * Capacity + (w + 1) * Block / prior;
            ready.Signal();
            start.Wait();
            for (int i = first; i < end; i++)
                cache.Put(keys[i], keys[i]);
        }

        using var ready = new CountdownEvent(prior);
        using var start = new ManualResetEventSlim();
        var threads = Enumerable
            .Range(0, prior)
            .Select(i => new Thread(() => Populate(i, ready, start)))
            .ToArray();
        foreach (var t in threads)
            t.Start();
        ready.Wait();
        start.Set();
        foreach (var t in threads)
            t.Join();
        if (settle)
        {
            cache.CleanUp();
            if (cache.EstimatedCount != Capacity || cache.Statistics.Evictions != Block + Capacity)
                throw new InvalidOperationException(
                    "Wrong starting occupancy or retirement count."
                );
        }

        // Fresh single-writer keys and elapsed work are identical in both arms.
        // Report the first segment and steady state separately. Include final cleanup.
        int a = Block + 2 * Capacity;
        uint random = 81337;
        for (int part = 0; part < 2; part++)
        {
            int n = part == 0 ? 4 * Batch : 2 * Block - 4 * Batch;
            long hits = 0;
            int peak = 0;
            var before = cache.Statistics;
            var gc = GC.GetTotalPauseDuration();
            long bytes = GC.GetTotalAllocatedBytes(true);
            long locks = Monitor.LockContentionCount;
            var cpu = process.TotalProcessorTime;
            long begin = Stopwatch.GetTimestamp();
            for (int i = a; i < a + n; i++)
            {
                var key = keys[i];
                if (load)
                {
                    if (!ReferenceEquals(cache.Get(key), key))
                        throw new InvalidOperationException("Bad load.");
                }
                else
                    cache.Put(key, key);
                for (int j = 0; j < readers; j++)
                {
                    random = unchecked(1664525 * random + 1013904223);
                    var recent = keys[i - Math.Min(i - a, (int)(random >> 27))];
                    if (!cache.TryGet(recent, out var got))
                        continue;
                    if (!ReferenceEquals(got, recent))
                        throw new InvalidOperationException("Bad hit.");
                    hits++;
                }
                if ((i & 1023) == 1023)
                    peak = Math.Max(peak, checked((int)cache.EstimatedCount));
            }
            if (part == 1 || settle)
                cache.CleanUp();
            double ops = n * (1 + readers);
            double elapsed = Stopwatch.GetElapsedTime(begin).TotalNanoseconds / ops;
            double cpuNs = (process.TotalProcessorTime - cpu).TotalNanoseconds / ops;
            locks = Monitor.LockContentionCount - locks;
            double alloc = (GC.GetTotalAllocatedBytes(true) - bytes) / ops;
            double pause = (GC.GetTotalPauseDuration() - gc).TotalNanoseconds / ops;
            var after = cache.Statistics;
            if (
                after.Hits - before.Hits != hits
                || after.Misses - before.Misses != (load ? n : 0) + n * readers - hits
                || after.LoadsStarted - before.LoadsStarted != (load ? n : 0)
                || after.LoadSuccesses - before.LoadSuccesses != (load ? n : 0)
                || after.InFlightLoads != 0
                || after.MaintenanceFaults != 0
                || (part == 1 || settle)
                    && (
                        after.Evictions != a + n - Capacity
                        || after.WriteBufferBacklog != 0
                        || cache.Policy.Eviction.WeightedSize
                            != (weighted ? 2 * Capacity : Capacity)
                        || cache.EstimatedCount != Capacity
                    )
            )
                throw new InvalidOperationException("Bad settlement.");
            long pressure = after.WriteBufferPressure - before.WriteBufferPressure;
            long drops = after.DroppedReadEvents - before.DroppedReadEvents;
            Console.WriteLine(
                $"{round},{prior},{part},{elapsed:F3},{cpuNs:F3},{alloc:F3},{pause:F3},{pressure},{locks},{peak},{hits},{drops},{before.WriteBufferBacklog},{after.WriteBufferBacklog}"
            );
            a += n;
        }
    }
}

sealed class Key(int id)
{
    public override int GetHashCode() => id;
}
