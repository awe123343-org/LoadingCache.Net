using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 6 || args[4] is not ("load" or "put"))
    throw new ArgumentException(
        "Expected capacity waves rounds ttl|tti|var|wttl|wtti|wvar load|put workers."
    );
int capacity = int.Parse(args[0], CultureInfo.InvariantCulture);
int waves = int.Parse(args[1], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
int workers = int.Parse(args[5], CultureInfo.InvariantCulture);
if (capacity <= 0 || capacity % 4 != 0 || rounds < 1 || waves < 1 || capacity > int.MaxValue / 2)
    throw new ArgumentOutOfRangeException(nameof(args));
string kind = args[3];
bool load = args[4] == "load";
bool weight = kind.StartsWith('w');
int width = capacity / 4;
if (workers < 1 || workers > width)
    throw new ArgumentOutOfRangeException(nameof(args), "Workers must fit in one cohort.");
int Offset(int worker) => (int)((long)worker * width / workers);
int calls = checked(width * waves);
var keys = Enumerable.Range(0, checked(capacity + calls)).Select(i => new Item(i)).ToArray();
var ticks = new long[calls];
var peaks = new long[waves];
using var process = Process.GetCurrentProcess();
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC} frequency={Stopwatch.Frequency}"
);
Console.WriteLine(
    "round,ns,cpu,bytes,expirations,victims,residents,cleanupUs,waveUs,p99,p999,p9999,p99999,over10,over50,over100,over1ms,maxUs,gcMs,missing"
);
var duration = TimeSpan.FromSeconds(4);
for (int r = 0; r < rounds; r++)
{
    var clock = new Stepper();
    var builder = weight
        ? CacheBuilder.CreateWeighted<Item, Item>(capacity * 2, capacity * 2, static (_, _) => 2)
        : CacheBuilder.Create<Item, Item>(capacity);
    builder.TimeProvider(clock);
    switch (weight ? kind[1..] : kind)
    {
        case "ttl":
            builder.ExpireAfterWrite(duration);
            break;
        case "tti":
            builder.ExpireAfterAccess(duration);
            break;
        case "var":
            builder.ExpireAfter(new Rules(duration));
            break;
        default:
            throw new ArgumentException(kind);
    }
    using var cache = builder.RecordStatistics().BuildLoading(static key => key);
    for (int j = 0; j < 4; j++)
    {
        clock.At = j;
        for (int i = j * width; i < (j + 1) * width; i++)
            cache.Put(keys[i], keys[i]);
    }
    cache.CleanUp();
    if (cache.EstimatedCount != capacity)
        throw new InvalidOperationException("Incomplete prefill.");
    using var next = workers > 1 ? new Barrier(workers, _ => clock.At++) : null;
    void Run(int worker)
    {
        int first = Offset(worker);
        int last = Offset(worker + 1);
        for (int w = 0; w < waves; w++)
        {
            if (next is null)
                clock.At = 4 + w;
            else if (!next.SignalAndWait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("A writer missed the clock step.");
            int end = w * width + last;
            for (int i = w * width + first; i < end; i++)
            {
                Item key = keys[capacity + i];
                long before = Stopwatch.GetTimestamp();
                if (load)
                {
                    if (!ReferenceEquals(key, cache.Get(key)))
                        throw new InvalidOperationException("Incorrect load.");
                }
                else
                    cache.Put(key, key);
                ticks[i] = Stopwatch.GetTimestamp() - before;
            }
        }
    }
    using var ready = new CountdownEvent(workers - 1);
    using var startSignal = new ManualResetEventSlim();
    var threads = new Thread[workers - 1];
    for (int i = 0; i < threads.Length; i++)
    {
        int worker = i + 1;
        threads[i] = new Thread(() =>
        {
            ready.Signal();
            startSignal.Wait();
            Run(worker);
        });
        threads[i].Start();
    }
    ready.Wait();
    long bytes = GC.GetTotalAllocatedBytes(true);
    var pause = GC.GetTotalPauseDuration();
    var cpu = process.TotalProcessorTime;
    long start = Stopwatch.GetTimestamp();
    startSignal.Set();
    Run(0);
    foreach (var thread in threads)
        thread.Join();
    long cleanup = Stopwatch.GetTimestamp();
    cache.CleanUp();
    long stop = Stopwatch.GetTimestamp();
    cpu = process.TotalProcessorTime - cpu;
    pause = GC.GetTotalPauseDuration() - pause;
    bytes = GC.GetTotalAllocatedBytes(true) - bytes;
    var stats = cache.Statistics;
    if (
        stats.LoadSuccesses != (load ? calls : 0)
        || stats.MaintenanceFaults != 0
        || stats.WriteBufferBacklog != 0
        || cache.EstimatedCount > capacity
        || stats.ExpiredRemovals + stats.Evictions + cache.EstimatedCount != keys.Length
    )
        throw new InvalidOperationException("Inconsistent completion.");
    // Last clock is waves + 3. Cohorts written before waves are due.
    int missing = 0;
    for (int i = 0; i < keys.Length; i++)
    {
        bool exists = cache.Policy.TryGetQuietly(keys[i], out var v);
        if (i >= calls && !exists)
            missing++;
        if (exists && (i < calls || v!.Id != i))
            throw new InvalidOperationException("Stale or incorrect value.");
    }
    if (capacity - missing > cache.EstimatedCount)
        throw new InvalidOperationException("Inconsistent live count.");
    // Slowest initial call across writers at each clock step.
    for (int w = 0; w < waves; w++)
    {
        peaks[w] = ticks[w * width];
        for (int worker = 1; worker < workers; worker++)
            peaks[w] = Math.Max(peaks[w], ticks[w * width + Offset(worker)]);
    }
    Array.Sort(ticks);
    Array.Sort(peaks);
    double Us(long t) => t * 1e6 / Stopwatch.Frequency;
    double P(double q) => Us(ticks[(int)Math.Ceiling(calls * q) - 1]);
    int Over(long us) => ticks.Count(t => Us(t) > us);
    Console.WriteLine(
        $"{r},{Us(stop - start) * 1000 / calls:F2},{cpu.TotalNanoseconds / calls:F2},{(double)bytes / calls:F2},{stats.ExpiredRemovals},{stats.Evictions},{cache.EstimatedCount},{Us(stop - cleanup):F3},{Us(peaks[waves / 2]):F3},{P(.99):F3},{P(.999):F3},{P(.9999):F3},{P(.99999):F3},{Over(10)},{Over(50)},{Over(100)},{Over(1000)},{Us(ticks[^1]):F3},{pause.TotalMilliseconds:F2},{missing}"
    );
}

sealed class Item(int id)
{
    internal int Id { get; } = id;
}

sealed class Stepper : TimeProvider
{
    public volatile int At;
    public override long TimestampFrequency => 1;

    public override long GetTimestamp() => At;
}

sealed class Rules(TimeSpan duration) : IExpiry<Item, Item>
{
    public TimeSpan ExpireAfterCreate(Item key, Item value, TimeSpan currentDuration) => duration;

    public TimeSpan ExpireAfterRead(Item key, Item value, TimeSpan currentDuration) =>
        currentDuration;

    public TimeSpan ExpireAfterUpdate(Item key, Item value, TimeSpan currentDuration) => duration;
}
