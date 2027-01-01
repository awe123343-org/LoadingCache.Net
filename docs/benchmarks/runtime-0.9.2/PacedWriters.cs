using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using LoadingCache;

// All work assigned to a lane keeps its original arrival time even when
// the previous burst is still being processed. Count every request.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int Capacity = 65_536;
const int Workers = 10;
const int Width = 64;
const int PerWorker = 32_768;
const int Length = PerWorker * Workers;
const int Rounds = 12;
const int Warmups = 4;
if (
    args.Length is < 2 or > 3
    || !int.TryParse(args[0], CultureInfo.InvariantCulture, out int rate)
    || rate < 1
    || args[1] is not ("load" or "put" or "idle")
    || !GCSettings.IsServerGC
)
    throw new ArgumentException(
        "Use Server GC. Supply requests per second, load, put or idle, and an optional tail file."
    );
string mode = args[1];
Console.Error.WriteLine(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
using var cache = CacheBuilder
    .CreateWeighted<Key, Key>(Capacity * 2, Capacity * 2, static (_, _) => 2)
    .ExpireAfterWrite(TimeSpan.FromMinutes(20))
    .RecordStatistics()
    .BuildLoading(static k => k);
for (int i = 0; i < Capacity * 2; i++)
{
    var key = new Key();
    cache.Put(key, key);
}
cache.CleanUp();
var calls = new long[Length];
var total = new long[Length];
var queued = new long[Length];
var offsets = new long[Length / Width];

// In the worst case one window contains every sample above the
// pooled p99.9 of four processes. Retain that many plus the boundary.
static int Keep(int n) => (n * (Rounds - Warmups) * 4 + 999) / 1000 + 1;
long[] tails =
    args.Length == 3
        ? new long[(Rounds - Warmups) * (Keep(offsets.Length) + 3 * Keep(Length))]
        : [];
int saved = 0;
for (int j = 0; j < offsets.Length; j++)
    offsets[j] = (long)j * Width * Stopwatch.Frequency / rate;

double Us(long dt) => dt * (1e6 / Stopwatch.Frequency);
void Report(int round, string part, long[] samples, long pressure, double pause, double elapsed)
{
    Array.Sort(samples);
    if (tails.Length != 0 && round >= Warmups)
    {
        int count = Keep(samples.Length);
        samples.AsSpan(^count..).CopyTo(tails.AsSpan(saved));
        saved += count;
    }
    double Quantile(double f) => Us(samples[(int)(f * (samples.Length - 1))]);
    long large = 0,
        severe = 0;
    foreach (var x in samples)
    {
        if (x > Stopwatch.Frequency / 1000)
            large++;
        if (x > Stopwatch.Frequency / 100)
            severe++;
    }
    Console.WriteLine(
        $"{round},{mode},{rate},{part},{elapsed:F3},{pressure},{pause:F3},{Quantile(.5):F3},{Quantile(.99):F3},{Quantile(.999):F3},{Quantile(.9999):F3},{Us(samples[^1]):F3},{large},{severe},{Us(samples.Sum()) / samples.Length:F3}"
    );
}
Console.WriteLine(
    "round,mode,rate,part,elapsedMs,pressure,gcMs,medUs,p99us,p999us,p9999us,maxUs,over1ms,over10ms,meanUs"
);
for (int round = 0; round < Rounds; round++)
{
    using var ready = new CountdownEvent(Workers);
    using var start = new ManualResetEventSlim();
    long epoch = 0;
    var queues = Enumerable.Range(0, Workers).Select(_ => new SemaphoreSlim(0)).ToArray();
    long[] dispatch = new long[offsets.Length];
    void Run(int w)
    {
        ready.Signal();
        start.Wait();
        for (int j = w; j < offsets.Length; j += Workers)
        {
            queues[w].Wait();
            long target = epoch + offsets[j];
            int first = w * PerWorker + j / Workers * Width;
            for (int i = first; i < first + Width; i++)
            {
                var key = new Key();
                long t0 = Stopwatch.GetTimestamp();
                if (mode == "load")
                {
                    if (!ReferenceEquals(cache.Get(key), key))
                        throw new InvalidOperationException("Wrong value.");
                }
                else if (mode == "put")
                    cache.Put(key, key);
                else
                    GC.KeepAlive(key);
                long t1 = Stopwatch.GetTimestamp();
                calls[i] = t1 - t0;
                queued[i] = t0 - target;
                total[i] = t1 - target;
            }
        }
    }
    var threads = Enumerable.Range(0, Workers).Select(w => new Thread(() => Run(w))).ToArray();
    foreach (var thread in threads)
        thread.Start();
    ready.Wait();
    var before = cache.Statistics;
    var pause0 = GC.GetTotalPauseDuration();
    epoch = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
    start.Set();
    // The coordinator only signals availability. A late notification
    // leaves both this deadline and all subsequent deadlines unchanged.
    for (int j = 0; j < dispatch.Length; j++)
    {
        long target = epoch + offsets[j];
        long clock;
        while ((clock = Stopwatch.GetTimestamp()) < target)
            Thread.SpinWait(1);
        dispatch[j] = clock - target;
        queues[j % Workers].Release();
    }
    foreach (var thread in threads)
        thread.Join();
    double elapsed = Stopwatch.GetElapsedTime(epoch).TotalMilliseconds;
    double pause = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds;
    cache.CleanUp();
    var after = cache.Statistics;
    int expectedCalls = mode == "load" ? Length : 0;
    int expectedEvictions = mode == "idle" ? 0 : Length;
    if (
        cache.EstimatedCount != Capacity
        || cache.Policy.Eviction.WeightedSize != Capacity * 2
        || after.Misses - before.Misses != expectedCalls
        || after.Hits != before.Hits
        || after.LoadSuccesses - before.LoadSuccesses != expectedCalls
        || after.LoadsStarted - before.LoadsStarted != expectedCalls
        || after.Evictions - before.Evictions != expectedEvictions
        || after.InFlightLoads != 0
        || after.MaintenanceBacklog != 0
        || after.MaintenanceFaults != 0
        || calls.Min() < 0
        || queued.Min() < 0
        || calls.Sum() + queued.Sum() != total.Sum()
    )
        throw new InvalidOperationException("Invalid sample.");
    long pressure = after.WriteBufferPressure - before.WriteBufferPressure;
    foreach (var queue in queues)
        queue.Dispose();
    Report(round, "dispatch", dispatch, pressure, pause, elapsed);
    Report(round, "call", calls, pressure, pause, elapsed);
    Report(round, "queue", queued, pressure, pause, elapsed);
    Report(round, "total", total, pressure, pause, elapsed);
}

if (tails.Length != 0)
{
    if (saved != tails.Length)
        throw new InvalidOperationException("Incomplete tail.");
    using var file = new BinaryWriter(File.Open(args[2], FileMode.CreateNew));
    file.Write(Stopwatch.Frequency);
    foreach (long sample in tails)
        file.Write(sample);
}

sealed class Key;
