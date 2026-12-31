using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// Measure registration against known unresolved keys. Allocate cancellation
// sources before the workers start and time backend completion separately.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
int n = int.Parse(args[0], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[1], CultureInfo.InvariantCulture);
int workers = int.Parse(args[2], CultureInfo.InvariantCulture);
int span = int.Parse(args[3], CultureInfo.InvariantCulture);
int sources = args[4] switch
{
    "free" => 0,
    "shared" => 1,
    "token" => workers,
    "distinct" => checked(workers * n),
    _ => throw new ArgumentException("Expected free, shared, token or distinct."),
};
bool tokens = sources != 0;
bool distinct = args[4] == "distinct";
bool ttl = args[5] switch
{
    "ttl" => true,
    "no" => false,
    _ => throw new ArgumentException("Expected ttl or no."),
};
if (workers <= 0 || rounds <= 0 || span < 1 || n < span || (span & (span - 1)) != 0)
    throw new ArgumentException("Invalid span.");
var keys = Enumerable.Range(0, span).Select(i => new Key(i)).ToArray();
using var process = Process.GetCurrentProcess();
Console.WriteLine(
    "workers,span,n,round,token,ttl,ns,bytes,cpu,p99,p999,p9999,max,finish,contended,loads,joins"
);
for (int round = 0; round < rounds; round++)
{
    var builder = CacheBuilder.Create<Key, Key>(Math.Max(4096, span)).RecordStatistics();
    if (ttl)
        builder.ExpireAfterWrite(TimeSpan.FromHours(2));
    int calls = 0;
    var gates = keys.Select(_ => new TaskCompletionSource<Key>(
            TaskCreationOptions.RunContinuationsAsynchronously
        ))
        .ToArray();
    await using var cache = builder.BuildAsyncLoading(
        (key, _) =>
        {
            Interlocked.Increment(ref calls);
            return gates[key.Id].Task;
        }
    );
    var owners = keys.Select(k => cache.GetAsync(k).AsTask()).ToArray();
    if (calls != span || owners.Any(t => t.IsCompleted))
        throw new InvalidOperationException();

    var views = new Task<Key>[checked(workers * n)];
    var latency = new long[views.Length];
    var clients = Enumerable.Range(0, sources).Select(_ => new CancellationTokenSource()).ToArray();
    using var ready = new CountdownEvent(workers);
    using var go = new ManualResetEventSlim();
    var threads = Enumerable
        .Range(0, workers)
        .Select(w => new Thread(() =>
        {
            int offset = w * n;
            var token = tokens ? clients[sources == 1 ? 0 : w].Token : default;
            ready.Signal();
            go.Wait();
            for (int i = 0; i < n; ++i)
            {
                Key k = keys[i & (span - 1)];
                if (distinct)
                    token = clients[offset + i].Token;
                long begin = Stopwatch.GetTimestamp();
                var waiter = cache.GetAsync(k, token).AsTask();
                latency[offset + i] = Stopwatch.GetTimestamp() - begin;
                views[offset + i] = waiter;
            }
        }))
        .ToArray();
    foreach (var t in threads)
        t.Start();
    ready.Wait();

    long allocation = GC.GetTotalAllocatedBytes(true);
    long contended = Monitor.LockContentionCount;
    var cpu = process.TotalProcessorTime;
    long start = Stopwatch.GetTimestamp();
    go.Set();
    foreach (var t in threads)
        t.Join();
    long stop = Stopwatch.GetTimestamp();
    double cpuNs = (process.TotalProcessorTime - cpu).TotalNanoseconds;
    contended = Monitor.LockContentionCount - contended;
    allocation = GC.GetTotalAllocatedBytes(true) - allocation;

    if (views.Any(t => t.IsCompleted))
        throw new InvalidOperationException();
    long close = Stopwatch.GetTimestamp();
    foreach (var key in keys)
        gates[key.Id].SetResult(key);
    foreach (var owner in owners)
        await owner;
    foreach (var view in views)
        await view;
    long done = Stopwatch.GetTimestamp();
    for (int w = 0; w < workers; w++)
    for (int i = 0; i < n; i++)
        if (!ReferenceEquals(await views[w * n + i], keys[i & (span - 1)]))
            throw new InvalidOperationException();
    foreach (var k in keys)
        if (!ReferenceEquals(await owners[k.Id], k))
            throw new InvalidOperationException();
    cache.CleanUp();
    long joins = cache.Statistics.CoalescedWaiters;
    if (
        joins != views.Length
        || calls != span
        || cache.Statistics.LoadsStarted != span
        || cache.EstimatedCount != span
    )
        throw new InvalidOperationException();
    foreach (var c in clients)
        c.Dispose();

    Array.Sort(latency);
    double Microseconds(double q) =>
        latency[(int)Math.Floor((latency.Length - 1) * q)] * 1e6 / Stopwatch.Frequency;
    Console.WriteLine(
        $"{workers},{span},{n},{round},{tokens},{ttl},{Stopwatch.GetElapsedTime(start, stop).TotalNanoseconds / views.Length:F3},{allocation / (double)views.Length:F2},{cpuNs / views.Length:F2},{Microseconds(.99):F3},{Microseconds(.999):F3},{Microseconds(.9999):F3},{Microseconds(1):F3},{Stopwatch.GetElapsedTime(close, done).TotalMilliseconds:F3},{contended},{calls},{joins}"
    );
}

sealed class Key(int id)
{
    public int Id { get; } = id;

    public override int GetHashCode() => Id;
}
