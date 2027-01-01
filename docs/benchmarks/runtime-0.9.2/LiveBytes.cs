using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
int count = int.Parse(args[0], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[1], CultureInfo.InvariantCulture);
_ = Live();
Calibrate(Math.Max(count, 131072));
var keys = Enumerable.Range(0, count).Select(i => new Key(i)).ToArray();
if (args[2] == "reduce")
{
    Console.WriteLine(
        "case,count,round,remaining,full,high,before,after,empty,clear,allocated,reduceNs"
    );
    var scan = Enumerable.Range(count, count).Select(i => new Key(i)).ToArray();
    foreach (string kind in args.Skip(3))
        for (int i = 0; i < rounds; i++)
            Reduce(keys, scan, kind, i);
    GC.KeepAlive(scan);
    GC.KeepAlive(keys);
    return;
}
var waits = new Task<Key>[count];
Console.WriteLine("case,count,round,allocated,live,clear,disposed,loadAlloc,readyLive");
foreach (string kind in args.Skip(2))
{
    if (
        kind
        is not (
            "empty"
            or "instances"
            or "stats-instances"
            or "plain"
            or "weight"
            or "weight-ttl"
            or "ttl"
            or "tti"
            or "both"
            or "var"
            or "weight-var"
            or "infinite"
            or "task"
            or "completed"
            or "completed-eviction"
            or "completed-removal"
            or "pending"
            or "wait"
            or "wait8"
        )
    )
        throw new ArgumentException("Unknown memory profile.");
    for (int round = 0; round < rounds; round++)
    {
        var gates = kind is "pending" or "wait" or "wait8"
            ? keys.Select(_ => new TaskCompletionSource<Key>()).ToArray()
            : null;
        using var cancellation = new CancellationTokenSource();
        var bytes = Fill(keys, waits, kind, gates, cancellation.Token);
        Console.WriteLine(
            $"{kind},{count},{round},{bytes.Allocated},{bytes.Live},{bytes.Cleared},{bytes.Disposed},{bytes.LoadAlloc},{bytes.Ready}"
        );
        GC.KeepAlive(gates);
        GC.KeepAlive(waits);
        GC.KeepAlive(keys);
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long Live()
{
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
    return info.HeapSizeBytes - info.FragmentedBytes;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Calibrate(int count)
{
    long live = Live();
    long bytes = GC.GetTotalAllocatedBytes(true);
    var pool = new Key[count];
    for (int i = 0; i < pool.Length; i++)
        pool[i] = new Key(i);
    long allocated = GC.GetTotalAllocatedBytes(true) - bytes;
    long retained = Live() - live;
    GC.KeepAlive(pool);
    Console.Error.WriteLine($"Control allocated {allocated}, retained {retained}.");
    if (Math.Abs(retained - allocated) > allocated / 100)
        throw new InvalidOperationException("Live heap calibration failed.");
}

static CacheBuilder<Key, Key> Settings(string kind, int n)
{
    var builder = kind.StartsWith("weight", StringComparison.Ordinal)
        ? CacheBuilder.CreateWeighted<Key, Key>(n * 2, n, static (_, _) => 2)
        : CacheBuilder.Create<Key, Key>(n);
    if (kind is "ttl" or "weight-ttl" or "both")
        builder.ExpireAfterWrite(TimeSpan.FromHours(1));
    if (kind is "tti" or "both")
        builder.ExpireAfterAccess(TimeSpan.FromHours(1));
    if (kind is "var" or "weight-var" or "infinite")
        builder.ExpireAfter(
            new Rule(kind == "infinite" ? TimeSpan.MaxValue : TimeSpan.FromHours(1))
        );
    return builder;
}

// First replace an entire working set. In sparse mode invalidate down to
// the new limit before starting the clock to isolate compaction from eviction.
[MethodImpl(MethodImplOptions.NoInlining)]
static void Reduce(Key[] keys, Key[] scan, string mode, int round)
{
    int n = keys.Length;
    int remaining = n / 32;
    bool sparse = mode.StartsWith("sparse-", StringComparison.Ordinal);
    var kind = sparse ? mode[7..] : mode;
    if (remaining == 0 || kind is not ("plain" or "ttl" or "both" or "var" or "weight-ttl"))
        throw new ArgumentException("Invalid capacity or reduction profile.");
    long baseline = Live();
    using var cache = Settings(kind, n).RecordStatistics().Build();
    foreach (var key in keys)
        cache.Put(key, key);
    cache.CleanUp();
    long full = Live() - baseline;
    foreach (var key in scan)
        cache.Put(key, key);
    cache.CleanUp();
    if (cache.EstimatedCount != n)
        throw new InvalidOperationException();
    long high = Live() - baseline;
    if (sparse)
    {
        int remove = n - remaining;
        foreach (var key in keys.Concat(scan))
        {
            if (cache.Invalidate(key) && --remove == 0)
                break;
        }
        cache.CleanUp();
        if (cache.EstimatedCount != remaining)
            throw new InvalidOperationException();
    }
    long before = sparse ? Live() - baseline : high;
    long maximum = kind == "weight-ttl" ? 2L * remaining : remaining;
    var eviction = cache.Policy.Eviction!;
    long allocated = GC.GetTotalAllocatedBytes(true);
    long start = Stopwatch.GetTimestamp();
    eviction.SetMaximum(maximum);
    cache.CleanUp();
    long ns = (long)Stopwatch.GetElapsedTime(start).TotalNanoseconds;
    allocated = GC.GetTotalAllocatedBytes(true) - allocated;
    if (cache.EstimatedCount != remaining || eviction.WeightedSize != maximum)
        throw new InvalidOperationException();
    long after = Live() - baseline;
    foreach (var key in keys.Concat(scan))
        cache.Invalidate(key);
    cache.CleanUp();
    if (cache.EstimatedCount != 0 || cache.Statistics.MaintenanceFaults != 0)
        throw new InvalidOperationException();
    long empty = Live() - baseline;
    cache.Clear();
    cache.CleanUp();
    long clear = Live() - baseline;
    GC.KeepAlive(cache);
    Console.WriteLine(
        $"{mode},{n},{round},{remaining},{full},{high},{before},{after},{empty},{clear},{allocated},{ns}"
    );
}

[MethodImpl(MethodImplOptions.NoInlining)]
static (long Allocated, long Live, long Cleared, long Disposed, long LoadAlloc, long Ready) Fill(
    Key[] keys,
    Task<Key>[] waits,
    string kind,
    TaskCompletionSource<Key>[]? gates,
    CancellationToken token
)
{
    int n = keys.Length;
    if (kind is "instances" or "stats-instances")
    {
        // Amortise noise in the post-GC snapshot over independent caches.
        const int copies = 256;
        var caches = new ICache<Key, Key>[copies];
        long before = Live();
        long initial = GC.GetTotalAllocatedBytes(true);
        for (int i = 0; i < copies; i++)
        {
            var settings = CacheBuilder.Create<Key, Key>(n);
            if (kind == "stats-instances")
                settings.RecordStatistics();
            caches[i] = settings.Build();
        }
        long allocation = (GC.GetTotalAllocatedBytes(true) - initial) / copies;
        long kept = (Live() - before) / copies;
        foreach (var instance in caches)
            instance.Clear();
        long afterClear = (Live() - before) / copies;
        foreach (var instance in caches)
            instance.Dispose();
        long afterDispose = (Live() - before) / copies;
        GC.KeepAlive(caches);
        return (allocation, kept, afterClear, afterDispose, 0, kept);
    }
    var requests = kind == "wait8" ? new Task<Key>[n * 7] : [];
    long live = Live();
    long bytes = GC.GetTotalAllocatedBytes(true);
    var builder = Settings(kind, n);
    if (kind == "completed-eviction")
        builder.EvictionListener(static _ => { });
    if (kind == "completed-removal")
        builder.RemovalListener(static _ => { });
    var cache = builder
        .RecordStatistics()
        .BuildAsyncLoading((key, _) => gates is null ? Task.FromResult(key) : gates[key.Id].Task);
    long start = GC.GetTotalAllocatedBytes(true);
    if (kind != "empty")
        foreach (var key in keys)
        {
            if (gates is not null)
            {
                waits[key.Id] = cache.GetAsync(key, kind == "wait" ? token : default).AsTask();
                if (kind == "wait8")
                    for (int j = 0; j < 7; j++)
                        requests[7 * key.Id + j] = cache.GetAsync(key, token).AsTask();
            }
            else if (kind is "completed" or "completed-eviction" or "completed-removal")
            {
                var loaded = cache.GetAsync(key, CancellationToken.None);
                if (!loaded.IsCompletedSuccessfully || !ReferenceEquals(loaded.Result, key))
                    throw new InvalidOperationException();
            }
            else
            {
                cache.Put(key, key);
                if (kind == "task" && (!cache.TryGetTask(key, out var task) || task.Result != key))
                    throw new InvalidOperationException();
            }
        }
    cache.CleanUp();
    long total = GC.GetTotalAllocatedBytes(true);
    long retained = Live() - live;
    if (cache.ReservedLoadCount != (gates is null ? 0 : n))
        throw new InvalidOperationException();
    long ready = retained;
    if (gates is not null)
    {
        foreach (var key in keys)
            gates[key.Id].SetResult(key);
        foreach (var key in keys)
            if (waits[key.Id].GetAwaiter().GetResult() != key)
                throw new InvalidOperationException();
        for (int i = 0; i < requests.Length; i++)
            if (requests[i].GetAwaiter().GetResult() != keys[i / 7])
                throw new InvalidOperationException();
        Array.Clear(waits);
        Array.Clear(requests);
        cache.CleanUp();
        ready = Live() - live;
    }
    if (
        cache.EstimatedCount != (kind == "empty" ? 0 : n)
        || cache.ReservedLoadCount != 0
        || cache.Statistics.MaintenanceFaults != 0
    )
        throw new InvalidOperationException();
    cache.Clear();
    cache.CleanUp();
    if (
        kind == "completed-removal"
        && !SpinWait.SpinUntil(
            () =>
            {
                var stats = cache.NotificationStatistics;
                return !stats.HandlerRunning
                    && stats.Queued == 0
                    && stats.Delivered + stats.Dropped == n;
            },
            TimeSpan.FromSeconds(10)
        )
    )
        throw new InvalidOperationException("Removal dispatch did not settle.");
    long cleared = Live() - live;
    if (cache.EstimatedCount != 0)
        throw new InvalidOperationException();
    cache.DisposeAsync().AsTask().GetAwaiter().GetResult();
    long disposed = Live() - live;
    GC.KeepAlive(requests);
    GC.KeepAlive(keys);
    GC.KeepAlive(gates);
    GC.KeepAlive(cache);
    return (total - bytes, retained, cleared, disposed, total - start, ready);
}

sealed class Key(int id)
{
    public int Id { get; } = id;

    public override int GetHashCode() => Id;
}

sealed class Rule(TimeSpan duration) : IExpiry<Key, Key>
{
    public TimeSpan ExpireAfterCreate(Key key, Key value, TimeSpan currentDuration) => duration;

    public TimeSpan ExpireAfterUpdate(Key key, Key value, TimeSpan currentDuration) => duration;

    public TimeSpan ExpireAfterRead(Key key, Key value, TimeSpan currentDuration) => duration;
}
