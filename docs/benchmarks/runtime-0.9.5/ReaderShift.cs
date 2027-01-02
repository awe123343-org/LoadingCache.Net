using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 3 || !GCSettings.IsServerGC)
    throw new ArgumentException("Expected rounds, workers and seed under Server GC.");
int rounds = int.Parse(args[0], CultureInfo.InvariantCulture);
int workers = int.Parse(args[1], CultureInfo.InvariantCulture);
int origin = int.Parse(args[2], CultureInfo.InvariantCulture);
if (rounds < 1 || workers < 1 || workers > 64)
    throw new ArgumentOutOfRangeException(nameof(args));

const int capacity = 16384;
const int hot = capacity / 8;
const int attempts = 128 * hot;
using var process = Process.GetCurrentProcess();
Console.WriteLine(
    "round,seed,workers,returning,firstNs,firstCpu,burstNs,burstCpu,lastNs,lastCpu,cutUs,retained,hits,expired,evicted,drops"
);
for (int round = 0; round < rounds; round++)
    foreach (bool returning in new[] { false, true })
    {
        var clock = new Clock();
        using var cache = CacheBuilder
            .CreateWeighted<int, int>(2 * capacity, capacity, static (_, _) => 2)
            .ExpireAfterWrite(TimeSpan.FromSeconds(10))
            .RecordStatistics()
            .TimeProvider(clock)
            .Build();
        for (int i = -capacity / 4; i < 0; i++)
            cache.Put(i, i);
        cache.CleanUp();
        clock.Now = 5;
        for (int i = 0; i < capacity / 2; i++)
            cache.Put(i, i);
        cache.CleanUp();
        clock.Now = 10;
        for (int pass = 0; pass < 64 && cache.EstimatedCount > capacity / 2; pass++)
            cache.CleanUp();
        if (cache.EstimatedCount != capacity / 2)
            throw new InvalidOperationException("Cohort failed to expire.");

        // Disjoint sets isolate new promotions from hits on already protected keys.
        var keys = Enumerable.Range(0, capacity / 2).ToArray();
        int seed = origin + round;
        new Random(seed).Shuffle(keys);
        void Visit(int group, int first, int end)
        {
            for (int i = first; i < end; i++)
            {
                int key = keys[group * hot + (i % hot)];
                if (!cache.TryGet(key, out int value) || value != key)
                    throw new InvalidOperationException("Bad resident.");
            }
        }

        // The same caller runs the first and last phases. Start the other
        // workers ahead of time. Include their wakeup in the middle phase.
        using var ready = new CountdownEvent(workers - 1);
        using var start = new ManualResetEventSlim();
        using var done = new CountdownEvent(workers - 1);
        var crew = new Thread[workers - 1];
        for (int i = 1; i < workers; i++)
        {
            int lane = i;
            crew[i - 1] = new Thread(() =>
            {
                ready.Signal();
                start.Wait();
                Visit(1, attempts * lane / workers, attempts * (lane + 1) / workers);
                done.Signal();
            });
            crew[i - 1].Start();
        }
        ready.Wait();
        int group = returning ? 0 : 2;
        var cpu0 = process.TotalProcessorTime;
        long a = Stopwatch.GetTimestamp();
        Visit(0, 0, attempts);
        long b = Stopwatch.GetTimestamp();
        var cpu1 = process.TotalProcessorTime;
        long burstStart = Stopwatch.GetTimestamp();
        start.Set();
        Visit(1, 0, attempts / workers);
        done.Wait();
        long c = Stopwatch.GetTimestamp();
        var cpu2 = process.TotalProcessorTime;
        long lastStart = Stopwatch.GetTimestamp();
        Visit(group, 0, hot * 4);
        long d = Stopwatch.GetTimestamp();
        var cpu3 = process.TotalProcessorTime;
        long cutStart = Stopwatch.GetTimestamp();
        cache.Policy.Eviction!.SetMaximum(2 * hot);
        long e = Stopwatch.GetTimestamp();
        foreach (var thread in crew)
            thread.Join();

        int retained = 0;
        for (int j = group * hot; j < (group + 1) * hot; j++)
            if (cache.Policy.TryGetQuietly(keys[j], out int value))
            {
                if (value != keys[j])
                    throw new InvalidOperationException("Unexpected survivor.");
                retained++;
            }
        cache.CleanUp();
        var stats = cache.Statistics;
        if (
            cache.EstimatedCount != hot
            || stats.Hits != 2 * attempts + 4 * hot
            || stats.ExpiredRemovals != capacity / 4
            || stats.Misses != 0
            || stats.MaintenanceFaults != 0
            || stats.WriteBufferBacklog != 0
            || cache.Policy.Eviction.WeightedSize != 2 * hot
        )
            throw new InvalidOperationException("Counts after shrink.");
        Console.WriteLine(
            $"{round},{seed},{workers},{returning},{Ns(a, b) / attempts:F3},{(cpu1 - cpu0).TotalNanoseconds / attempts:F3},{Ns(burstStart, c) / attempts:F3},{(cpu2 - cpu1).TotalNanoseconds / attempts:F3},{Ns(lastStart, d) / (4 * hot):F3},{(cpu3 - cpu2).TotalNanoseconds / (4 * hot):F3},{Ns(cutStart, e) / 1000:F3},{retained},{stats.Hits},{stats.ExpiredRemovals},{stats.Evictions},{stats.DroppedReadEvents}"
        );
    }

static double Ns(long a, long b) => Stopwatch.GetElapsedTime(a, b).TotalNanoseconds;

sealed class Clock : TimeProvider
{
    internal long Now;
    public override long TimestampFrequency => 1;

    public override long GetTimestamp() => Volatile.Read(ref Now);
}
