using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
var mode = args[0];
if (
    mode
    is not (
        "sync"
        or "sync-hit"
        or "async-hit"
        or "ready"
        or "instant"
        or "instantC"
        or "request"
        or "pending"
        or "fan"
        or "fanC"
    )
)
    throw new ArgumentException("Unknown load phase.");
int rounds = int.Parse(args[1], CultureInfo.InvariantCulture);
int n = int.Parse(args[2], CultureInfo.InvariantCulture);
int capacity = int.Parse(args[3], CultureInfo.InvariantCulture);
int fanIn = mode.StartsWith("fan", StringComparison.Ordinal) ? 8 : 1;
if (n < capacity || capacity < 1 || rounds < 1)
    throw new ArgumentException("Invalid key range.");
var keys = Enumerable.Range(0, n).Select(i => new Key(i)).ToArray();
var jobs = keys.Select(Task.FromResult).ToArray();
bool hit = mode.EndsWith("hit", StringComparison.Ordinal);
bool sync = mode is "sync" or "sync-hit";
bool gated = mode is "pending" or "request" or "fan" or "fanC";
bool canceled = mode is "request" or "fanC" or "instantC";
bool weighted = args.Contains("weighted", StringComparer.Ordinal);
bool expiry = args.Contains("ttl", StringComparer.Ordinal);
bool scheduled = args.Contains("pool", StringComparer.Ordinal);
bool removal = args.Contains("removal", StringComparer.Ordinal);
bool eviction = args.Contains("eviction", StringComparer.Ordinal);
if ((removal && eviction) || ((removal || eviction) && hit))
    throw new ArgumentException("Select one listener on a churn workload.");
bool stats = !args.Contains("nostats", StringComparer.Ordinal);
using var p = Process.GetCurrentProcess();
using var source = new CancellationTokenSource();
var scope = new AsyncLocal<object>();
if (args.Contains("ambient", StringComparer.Ordinal))
    scope.Value = new object();
Console.WriteLine("mode,capacity,round,unique,fan,ns,bytes,cpu,pause,collections,waiters,loads");
for (int r = 0; r < rounds; r++)
{
    var token = canceled ? source.Token : default;
    var pending = gated
        ? keys.Select(_ => new TaskCompletionSource<Key>(
                scheduled
                    ? TaskCreationOptions.RunContinuationsAsynchronously
                    : TaskCreationOptions.None
            ))
            .ToArray()
        : null;
    Task<Key> Factory(Key key, CancellationToken t) =>
        pending is null
            ? mode == "instant" || mode == "instantC"
                ? Task.FromResult(key)
                : jobs[key.Id]
            : pending[key.Id].Task;
    var builder = weighted
        ? CacheBuilder.CreateWeighted<Key, Key>(capacity * 2L, capacity, static (_, _) => 2)
        : CacheBuilder.Create<Key, Key>(capacity);
    int delivered = 0;
    var warm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void Receive(RemovalNotification<Key, Key> notification)
    {
        if (!ReferenceEquals(notification.Key, notification.Value))
            throw new InvalidOperationException("Wrong eviction payload.");
        int count = Interlocked.Increment(ref delivered);
        if (count == capacity)
            warm.SetResult();
        if (count == capacity + n)
            done.SetResult();
    }
    void Drain(Task signal, int target)
    {
        if (
            (removal || eviction)
            && (!signal.Wait(TimeSpan.FromSeconds(10)) || Volatile.Read(ref delivered) != target)
        )
            throw new InvalidOperationException($"Delivered {delivered} of {target} callbacks.");
    }
    if (removal)
        builder.NotificationCapacity(n + capacity).RemovalListener(Receive);
    if (eviction)
        builder.EvictionListener(Receive);
    if (expiry)
        builder.ExpireAfterWrite(TimeSpan.FromHours(1));
    if (stats)
        builder.RecordStatistics();
    ICacheEntries<Key, Key> cache = sync
        ? builder.BuildLoading(static k => k)
        : builder.BuildAsyncLoading(Factory);
    for (int i = 0; i < 2 * capacity; i++)
    {
        var key = hit ? keys[i % capacity] : new Key(~i);
        cache.Put(key, key);
    }
    cache.CleanUp();
    Drain(warm.Task, capacity);
    Task<Key>[] waits = new Task<Key>[fanIn];
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long allocated = GC.GetTotalAllocatedBytes(true);
    int gc = GC.CollectionCount(0);
    TimeSpan pause = GC.GetTotalPauseDuration();
    TimeSpan cpu = p.TotalProcessorTime;
    long start = Stopwatch.GetTimestamp();
    if (cache is ILoadingCache<Key, Key> c)
    {
        for (int i = 0; i < n; i++)
        {
            var key = keys[hit ? i % capacity : i];
            if (!ReferenceEquals(c.Get(key), key))
                throw new InvalidOperationException();
        }
    }
    else
    {
        var a = (IAsyncLoadingCache<Key, Key>)cache;
        if (!gated)
        {
            for (int i = 0; i < n; i++)
            {
                var key = keys[hit ? i % capacity : i];
                var result = a.GetAsync(key, token);
                if (!result.IsCompletedSuccessfully || !ReferenceEquals(result.Result, key))
                    throw new InvalidOperationException();
            }
        }
        else
        {
            foreach (var key in keys)
            {
                for (int j = 0; j < fanIn; j++)
                    waits[j] = a.GetAsync(key, token).AsTask();
                pending![key.Id].SetResult(key);
                for (int j = 0; j < fanIn; j++)
                {
                    var result = waits[j];
                    if (
                        (
                            result.IsCompletedSuccessfully
                                ? result.Result
                                : await result.ConfigureAwait(false)
                        ) != key
                    )
                        throw new InvalidOperationException();
                }
            }
        }
    }
    cache.CleanUp();
    Drain(done.Task, capacity + n);
    double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / n;
    cpu = p.TotalProcessorTime - cpu;
    pause = GC.GetTotalPauseDuration() - pause;
    gc = GC.CollectionCount(0) - gc;
    allocated = GC.GetTotalAllocatedBytes(true) - allocated;
    var counters = cache.Statistics;
    if (
        cache.ReservedLoadCount != 0
        || cache.EstimatedCount != capacity
        || counters.MaintenanceFaults != 0
        || counters.ListenerFailures != 0
        || (
            stats
            && (
                counters.LoadSuccesses != (hit ? 0 : n)
                || counters.Hits != (hit ? n : 0)
                || counters.Misses != (hit ? 0 : n * fanIn)
                || counters.CoalescedWaiters != (fanIn - 1) * n
                || counters.Evictions != (hit ? 0 : n + capacity)
                || counters.LoadFailures != 0
                || counters.WriteBufferBacklog != 0
            )
        )
    )
        throw new InvalidOperationException($"Counts {cache.EstimatedCount} {counters}");
    Console.WriteLine(
        $"{mode},{capacity},{r},{n},{fanIn},{ns:F2},{(double)allocated / n:F2},{cpu.TotalNanoseconds / n:F2},{pause.TotalNanoseconds / n:F2},{gc},{counters.CoalescedWaiters},{counters.LoadSuccesses}"
    );
    if (cache is IDisposable disposable)
        disposable.Dispose();
    else
        await ((IAsyncDisposable)cache).DisposeAsync().ConfigureAwait(false);
    GC.KeepAlive(pending);
}
GC.KeepAlive(scope);

sealed class Key(int id)
{
    public int Id { get; } = id;

    public override int GetHashCode() => Id;
}
