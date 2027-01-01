using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
var n = int.Parse(args[0], CultureInfo.InvariantCulture);
var rounds = int.Parse(args[1], CultureInfo.InvariantCulture);
var workers = int.Parse(args[2], CultureInfo.InvariantCulture);
var width = int.Parse(args[3], CultureInfo.InvariantCulture);
var fan = int.Parse(args[4], CultureInfo.InvariantCulture);
var queued = args[5] switch
{
    "pool" => true,
    "inline" => false,
    _ => throw new ArgumentException("Expected pool or inline."),
};
var different = args[6] switch
{
    "distinct" => true,
    "shared" => false,
    _ => throw new ArgumentException("Expected distinct or shared."),
};
if (n <= 0 || workers <= 0 || fan <= 0 || width <= 0 || rounds <= 0)
    throw new ArgumentException("Invalid fan-out.");
var keys = Enumerable.Range(0, n).Select(i => new Key(i)).ToArray();
var elapsed = new long[n];
var tokens = Enumerable
    .Range(0, workers * fan)
    .Select(_ => new CancellationTokenSource())
    .ToArray();
var capacity = Math.Min(n, 8192);
if (n % (workers * width) != 0)
    throw new ArgumentException("Invalid group size.");
using var p = Process.GetCurrentProcess();
Console.WriteLine(
    "round,workers,width,fan,distinct,scheduled,loads,joins,ns,bytes,cpu,pause,p50,p99,p999,max"
);
for (int r = 0; r < rounds; r++)
{
    var gates = keys.Select(_ => new TaskCompletionSource<Key>(
            queued ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None
        ))
        .ToArray();
    int actual = 0;
    Task<Key> Factory(Key key, CancellationToken t)
    {
        Interlocked.Increment(ref actual);
        return gates[key.Id].Task;
    }
    await using var cache = CacheBuilder
        .CreateWeighted<Key, Key>(capacity * 2L, capacity, static (_, _) => 2)
        .ExpireAfterWrite(TimeSpan.FromHours(1))
        .RecordStatistics()
        .BuildAsyncLoading(Factory);
    for (int i = 0; i < capacity; i++)
    {
        var resident = new Key(~i);
        cache.Put(resident, resident);
    }
    cache.CleanUp();
    var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task Worker(int index)
    {
        var waits = new Task<Key>[width * fan];
        int token = index * fan;
        await go.Task.ConfigureAwait(false);
        for (int i = index * width; i < n; i += width * workers)
        {
            for (int a = 0; a < width; a++)
            for (int j = 0; j < fan; j++)
            {
                var work = cache.GetAsync(keys[i + a], tokens[token + (different ? j : 0)].Token);
                waits[a * fan + j] = work.AsTask();
            }
            for (int a = width - 1; a >= 0; a--)
            {
                elapsed[i + a] = Stopwatch.GetTimestamp();
                gates[i + a].SetResult(keys[i + a]);
            }
            for (int a = width - 1; a >= 0; a--)
            {
                for (int j = 0; j < fan; j++)
                    if (
                        !ReferenceEquals(
                            await waits[a * fan + j].ConfigureAwait(false),
                            keys[i + a]
                        )
                    )
                        throw new InvalidOperationException("identity");
                elapsed[i + a] = Stopwatch.GetTimestamp() - elapsed[i + a];
            }
        }
    }
    var all = Task.WhenAll(Enumerable.Range(0, workers).Select(Worker));
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long allocated = GC.GetTotalAllocatedBytes(true);
    var pause = GC.GetTotalPauseDuration();
    var cpu = p.TotalProcessorTime;
    var start = Stopwatch.GetTimestamp();
    go.SetResult();
    await all.ConfigureAwait(false);
    cache.CleanUp();
    var ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / n;
    cpu = p.TotalProcessorTime - cpu;
    pause = GC.GetTotalPauseDuration() - pause;
    allocated = GC.GetTotalAllocatedBytes(true) - allocated;
    var stats = cache.Statistics;
    if (
        actual != n
        || stats.LoadSuccesses != n
        || stats.Misses != (long)n * fan
        || stats.Hits != 0
        || stats.CoalescedWaiters != (fan - 1L) * n
        || stats.Evictions != n
        || stats.MaintenanceFaults != 0
        || stats.LoadFailures != 0
        || cache.EstimatedCount != capacity
        || cache.ReservedLoadCount != 0
        || stats.WriteBufferBacklog != 0
    )
        throw new InvalidOperationException(
            $"accounting {stats} resident={cache.EstimatedCount} active={cache.ReservedLoadCount}"
        );
    Array.Sort(elapsed);
    double Us(double q) => elapsed[(int)Math.Ceiling(q * n) - 1] * (1e6 / Stopwatch.Frequency);
    Console.WriteLine(
        $"{r},{workers},{width},{fan},{different},{queued},{actual},{stats.CoalescedWaiters},{ns:F2},{(double)allocated / n:F2},{cpu.TotalNanoseconds / n:F2},{pause.TotalNanoseconds / n:F2},{Us(.5):F2},{Us(.99):F2},{Us(.999):F2},{Us(1):F2}"
    );
    GC.KeepAlive(gates);
}
foreach (var token in tokens)
    token.Dispose();

sealed class Key(int id)
{
    public int Id { get; } = id;

    public override int GetHashCode() => Id;
}
