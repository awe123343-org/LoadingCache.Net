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
int group = int.Parse(args[1], CultureInfo.InvariantCulture);
bool load = args[2] switch
{
    "load" => true,
    "put" => false,
    _ => throw new ArgumentException("Expected load or put."),
};
int reads = int.Parse(args[3], CultureInfo.InvariantCulture);
bool time = args[4] switch
{
    "sample" => true,
    "rate" => false,
    _ => throw new ArgumentException("Use rate or sample."),
};
string profile = args[5];
const int C = 65536,
    Segment = 262144,
    Ramp = 8192;
if (reads is < 0 or > 7 || group is < 2 or > 64)
    throw new ArgumentException("Check the worker and read counts.");
var keys = Enumerable.Range(0, 2 * C + 3 * Segment).Select(i => new Key(i)).ToArray();
var ticks = time ? new long[3 * Segment] : Array.Empty<long>();
using var process = Process.GetCurrentProcess();
Console.WriteLine(
    "round,phase,adds,reads,ns,cpu,gc,bytes,waits,hits,p999,p9999,p99999,worst,cleanupUs"
);
for (int round = 0; round < rounds; round++)
{
    var builder = profile switch
    {
        "weight" or "weight-ttl" => CacheBuilder.CreateWeighted<Key, Key>(
            2 * C,
            2 * C,
            static (_, _) => 2
        ),
        "size" or "ttl" => CacheBuilder.Create<Key, Key>(C),
        _ => throw new ArgumentException("Unknown profile."),
    };
    if (profile is "weight-ttl" or "ttl")
        builder.ExpireAfterWrite(TimeSpan.FromHours(1));
    using var cache = builder
        .RecordStatistics()
        .BuildLoading(static k =>
        {
            k.Calls++;
            return k;
        });
    for (int i = 0; i < 2 * C; i++)
        cache.Put(keys[i], keys[i]);
    cache.CleanUp();
    using var ready = new CountdownEvent(group);
    using var more = new ManualResetEventSlim();
    using var finish = new CountdownEvent(group);
    using var final = new ManualResetEventSlim();
    long total = 0;
    var reports = new (double ns, double cpu, double gc, double bytes, long waits, long hits)[4];
    int[] lengths = [Segment, Segment, Ramp, Segment - Ramp];
    var crew = Enumerable
        .Range(0, group)
        .Select(worker => new Thread(() =>
        {
            int first = Segment + worker * Segment / group;
            int end = Segment + (worker + 1) * Segment / group;
            ready.Signal();
            more.Wait();
            Operate(first, end);
            finish.Signal();
            final.Wait();
        }))
        .ToArray();
    void Operate(int start, int end)
    {
        uint r = unchecked(738821u + (uint)start);
        long hits = 0;
        for (int index = start; index < end; index++)
        {
            int id = 2 * C + index;
            Key key = keys[id];
            long begin = time ? Stopwatch.GetTimestamp() : 0;
            if (load)
            {
                if (!ReferenceEquals(cache.Get(key), key))
                    throw new InvalidOperationException("Wrong value.");
            }
            else
                cache.Put(key, key);
            for (int j = 0; j < reads; j++)
            {
                r = unchecked(r * 1664525 + 1013904223);
                var recent = keys[id - Math.Min(index - start, (int)(r >> 27))];
                if (cache.TryGet(recent, out var existing))
                {
                    if (!ReferenceEquals(existing, recent))
                        throw new InvalidOperationException("Wrong hit.");
                    hits++;
                }
            }
            if (time)
                ticks[index] = Stopwatch.GetTimestamp() - begin;
        }
        Interlocked.Add(ref total, hits);
    }
    foreach (var t in crew)
        t.Start();
    ready.Wait();
    int from = 0;
    double cleanup = 0;
    for (int step = 0; step < lengths.Length; step++)
    {
        int n = lengths[step],
            end = from + n;
        long previous = total;
        long locks = Monitor.LockContentionCount;
        var pause = GC.GetTotalPauseDuration();
        long bytes = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        long start = Stopwatch.GetTimestamp();
        if (step == 1)
        {
            more.Set();
            finish.Wait();
        }
        else
            Operate(from, end);
        if (step == 3)
        {
            long mark = Stopwatch.GetTimestamp();
            cache.CleanUp();
            cleanup = Stopwatch.GetElapsedTime(mark).TotalMicroseconds;
        }
        double units = n * (1d + reads);
        reports[step] = (
            Stopwatch.GetElapsedTime(start).TotalNanoseconds / units,
            (process.TotalProcessorTime - cpu).TotalNanoseconds / units,
            (GC.GetTotalPauseDuration() - pause).TotalNanoseconds / units,
            (GC.GetTotalAllocatedBytes(true) - bytes) / units,
            Monitor.LockContentionCount - locks,
            total - previous
        );
        from = end;
    }
    final.Set();
    foreach (var t in crew)
        t.Join();
    var stats = cache.Statistics;
    int loads = load ? 3 * Segment : 0;
    if (
        stats.Hits != total
        || stats.Misses != loads + 3 * Segment * reads - total
        || stats.LoadsStarted != loads
        || stats.LoadSuccesses != loads
        || stats.InFlightLoads != 0
        || stats.WriteBufferBacklog != 0
        || stats.MaintenanceFaults != 0
        || stats.Evictions != C + 3 * Segment
        || cache.EstimatedCount != C
        || cache.Policy.Eviction!.WeightedSize != (profile is "weight" or "weight-ttl" ? 2 * C : C)
    )
        throw new InvalidOperationException("Incorrect cycle settlement.");
    for (int i = 2 * C; i < keys.Length; i++)
    {
        if (keys[i].Calls != (load ? 1 : 0))
            throw new InvalidOperationException("Wrong backend count.");
        keys[i].Calls = 0;
    }
    int pos = 0;
    for (int i = 0; i < lengths.Length; i++)
    {
        int n = lengths[i];
        if (time)
            Array.Sort(ticks, pos, n);
        double Tail(double quantile) =>
            time ? ticks[pos + (int)Math.Ceiling(quantile * n) - 1] * 1e6 / Stopwatch.Frequency : 0;
        var v = reports[i];
        Console.WriteLine(
            $"{round},{i},{n},{reads},{v.ns:F4},{v.cpu:F4},{v.gc:F4},{v.bytes:F4},{v.waits},{v.hits},{Tail(.999):F4},{Tail(.9999):F4},{Tail(.99999):F4},{Tail(1):F4},{(i == 3 ? cleanup : 0):F4}"
        );
        pos += n;
    }
}

sealed class Key(int id)
{
    public int Calls;

    public override int GetHashCode() => id;
}
