using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
int n = int.Parse(args[0], CultureInfo.InvariantCulture),
    workers = int.Parse(args[1], CultureInfo.InvariantCulture),
    rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
if (n < 1 || workers < 1 || workers > n || rounds < 1)
    throw new ArgumentException("Invalid fill size.");
var keys = Enumerable.Range(0, n).Select(i => new Key(i)).ToArray();
long[] time = new long[n];
if (!GCSettings.IsServerGC)
    throw new InvalidOperationException();
Console.WriteLine(
    "round,count,workers,ns,cpu,bytes,ms,p99,p999,p9999,max,over100,over1ms,over10ms,gc,checks"
);
for (int round = 0; round < rounds; round++)
{
    using var cache = CacheBuilder
        .CreateWeighted<Key, Key>(n * 2, n, static (_, _) => 2)
        .RecordStatistics()
        .Build();
    using var start = new ManualResetEventSlim();
    using var ready = new CountdownEvent(workers);
    int checks = 0;
    var threads = Enumerable
        .Range(0, workers)
        .Select(worker => new Thread(() =>
        {
            int from = (int)((long)n * worker / workers);
            int to = (int)((long)n * (worker + 1) / workers);
            ready.Signal();
            start.Wait();
            int h = 0;
            for (int i = from; i < to; i++)
            {
                long begin = Stopwatch.GetTimestamp();
                var k = keys[i];
                cache.Put(k, k);
                time[i] = Stopwatch.GetTimestamp() - begin;
                if ((i & 31) == 0)
                {
                    var k2 = keys[from + ((i - from) >> 1)];
                    if (!cache.TryGet(k2, out var v) || !ReferenceEquals(k2, v))
                        throw new InvalidOperationException($"concurrent mismatch {i}");
                    h++;
                }
            }
            Interlocked.Add(ref checks, h);
        }))
        .ToArray();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    foreach (var t in threads)
        t.Start();
    ready.Wait();
    using var proc = Process.GetCurrentProcess();
    long bytes = GC.GetTotalAllocatedBytes(true);
    TimeSpan pause = GC.GetTotalPauseDuration(),
        cpu = proc.TotalProcessorTime;
    long t0 = Stopwatch.GetTimestamp();
    start.Set();
    foreach (var t in threads)
        t.Join();
    cache.CleanUp();
    var elapsed = Stopwatch.GetElapsedTime(t0);
    cpu = proc.TotalProcessorTime - cpu;
    pause = GC.GetTotalPauseDuration() - pause;
    bytes = GC.GetTotalAllocatedBytes(true) - bytes;
    if (cache.EstimatedCount != n || cache.Statistics.Misses != 0)
        throw new InvalidOperationException("count");
    foreach (var k in keys)
        if (!cache.TryGet(k, out var stored) || !ReferenceEquals(k, stored))
            throw new InvalidOperationException("lost key");
    Array.Sort(time);
    double Tail(double p) => time[(int)Math.Ceiling(p * n) - 1] * 1e6 / Stopwatch.Frequency;
    int Over(long us) => time.Count(t => t * 1e6 / Stopwatch.Frequency > us);
    Console.WriteLine(
        $"{round},{n},{workers},{elapsed.TotalNanoseconds / n:F2},{cpu.TotalNanoseconds / n:F2},{(double)bytes / n:F2},{elapsed.TotalMilliseconds:F2},{Tail(.99):F2},{Tail(.999):F2},{Tail(.9999):F2},{Tail(1):F2},{Over(100)},{Over(1000)},{Over(10000)},{pause.TotalMilliseconds:F3},{checks}"
    );
}

sealed class Key(int i)
{
    public override int GetHashCode() => unchecked((int)((uint)i * 2654435769u));
}
