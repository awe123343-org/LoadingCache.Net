using System.Diagnostics;
using System.Globalization;
using LoadingCache;

// Count replacement deliveries and drops through the final notification.
// Arguments are queue capacity, writers, total puts, rounds and optional per-writer burst length.
if (args.Length is < 4 or > 5)
    throw new ArgumentException("Expected capacity writers puts rounds [burst].");
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var timeout = TimeSpan.FromSeconds(15);
int capacity = int.Parse(args[0], CultureInfo.InvariantCulture);
int workers = int.Parse(args[1], CultureInfo.InvariantCulture);
int puts = int.Parse(args[2], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[3], CultureInfo.InvariantCulture);
int burst = args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 0;
if (
    capacity < 1
    || workers < 1
    || puts < 1
    || rounds < 1
    || burst < 0
    || puts % workers != 0
    || (burst > 0 && puts / workers % burst != 0)
)
    throw new ArgumentException("Use equal partitions and complete bursts.");

using var process = Process.GetCurrentProcess();
Console.WriteLine("iter,capacity,workers,puts,batch,ns,cpu,bytes,callbacks,dropped,tail");
for (int round = 0; round < rounds; ++round)
{
    int callbacks = 0,
        failed = 0;
    using var cache = CacheBuilder
        .Create<int, int>(1024)
        .NotificationCapacity(capacity)
        .RecordStatistics()
        .RemovalListener(evt =>
        {
            if (evt.Cause != RemovalCause.Replaced || evt.Key != evt.Value)
                Interlocked.Increment(ref failed);
            Interlocked.Increment(ref callbacks);
        })
        .Build();
    for (int key = 0; key < 128; key++)
        cache.Put(key, key);
    using var ready = new CountdownEvent(workers);
    using var start = new ManualResetEventSlim(false);
    using var barrier = burst > 0 ? new Barrier(workers) : null;

    bool Settled(int expected)
    {
        var stop = Stopwatch.GetTimestamp();
        do
        {
            var stats = cache.NotificationStatistics;
            if (
                stats.Delivered + stats.Dropped == expected
                && stats.Queued == 0
                && !stats.HandlerRunning
            )
                return true;
            Thread.Yield();
        } while (Stopwatch.GetElapsedTime(stop) < timeout);
        return false;
    }

    var writers = Enumerable
        .Range(0, workers)
        .Select(worker => new Thread(() =>
        {
            int state = unchecked(7919 * worker + round);
            ready.Signal();
            start.Wait();
            for (int i = 0; i < puts / workers; i++)
            {
                state = unchecked(1664525 * state + 1013904223);
                int key = (int)((uint)state >> 25);
                cache.Put(key, key);
                if (burst > 0 && (i + 1) % burst == 0)
                {
                    barrier!.SignalAndWait();
                    if (worker == 0 && !Settled((i + 1) * workers))
                        throw new TimeoutException();
                    barrier.SignalAndWait();
                }
            }
        }))
        .ToArray();

    foreach (var thread in writers)
        thread.Start();
    ready.Wait();
    var cpu = process.TotalProcessorTime;
    long allocatedBefore = GC.GetTotalAllocatedBytes(true);
    long stamp = Stopwatch.GetTimestamp();
    start.Set();
    foreach (var thread in writers)
        thread.Join();
    cache.CleanUp();
    var ended = Stopwatch.GetTimestamp();
    if (!Settled(puts))
        throw new TimeoutException(cache.NotificationStatistics.ToString());
    double ns = Stopwatch.GetElapsedTime(stamp).TotalNanoseconds / puts;
    var tail = Stopwatch.GetElapsedTime(ended).TotalNanoseconds / puts;
    double bytes = (GC.GetTotalAllocatedBytes(true) - allocatedBefore) / (double)puts;
    process.Refresh();
    double cpuNs = (process.TotalProcessorTime - cpu).TotalNanoseconds / puts;

    var snapshot = cache.NotificationStatistics;
    if (
        failed != 0
        || callbacks != snapshot.Delivered
        || snapshot.Dropped != cache.Statistics.ListenerDrops
        || snapshot.HandlerFailures != 0
        || puts != cache.Statistics.ReplacedRemovals
        || puts != callbacks + snapshot.DroppedFull
        || cache.EstimatedCount != 128
    )
        throw new InvalidOperationException(snapshot.ToString());
    Console.WriteLine(
        $"{round},{capacity},{workers},{puts},{burst},{ns:F3},{cpuNs:F3},{bytes:F3},{callbacks},{snapshot.DroppedFull},{tail:F3}"
    );
}
