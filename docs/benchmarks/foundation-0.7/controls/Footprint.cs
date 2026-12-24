using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using LoadingCache;

// Measure the change in the live managed heap. Keep caller-owned data alive
// throughout, including after the caches release all their references.
int capacity = int.Parse(args[0], CultureInfo.InvariantCulture);
int workers = int.Parse(args[1], CultureInfo.InvariantCulture);
int copies = capacity switch
{
    <= 64 => 128,
    <= 1024 => 32,
    _ => 4,
};
var keys = Enumerable.Range(0, Math.Max(16384, 16 * capacity)).Select(i => new Key(i)).ToArray();
_ = Measure(keys, capacity, workers, 1);
long baseline = Live();
var (empty, full, cleared) = Measure(keys, capacity, workers, copies);
long released = Live();
Console.WriteLine("server,capacity,workers,copies,puts,baseline,empty,full,cleared,released");
Console.WriteLine(
    $"{GCSettings.IsServerGC},{capacity},{workers},{copies},{keys.Length},{baseline},{empty},{full},{cleared},{released}"
);
GC.KeepAlive(keys);

static long Live()
{
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    return GC.GetTotalMemory(forceFullCollection: true);
}

[MethodImpl(MethodImplOptions.NoInlining)]
static (long Empty, long Full, long Cleared) Measure(
    Key[] keys,
    int capacity,
    int workers,
    int copies
)
{
    long callbacks = 0;
    var caches = new ICache<Key, Key>[copies];
    for (int i = 0; i < copies; ++i)
        caches[i] = CacheBuilder
            .Create<Key, Key>(capacity)
            .RecordStatistics()
            .EvictionListener(_ => Interlocked.Increment(ref callbacks))
            .Build();
    long empty = Live();
    foreach (var cache in caches)
    {
        Populate(cache, keys, workers);
        cache.CleanUp();
        if (
            cache.EstimatedCount != capacity
            || cache.Statistics.Evictions != keys.Length - capacity
            || cache.Statistics.WriteBufferBacklog != 0
        )
            throw new InvalidOperationException("Incorrect occupancy or incomplete work.");
    }
    if (Volatile.Read(ref callbacks) != (long)copies * (keys.Length - capacity))
        throw new InvalidOperationException("Incorrect listener count.");
    long full = Live();
    foreach (var cache in caches)
    {
        cache.Clear();
        cache.CleanUp();
        if (cache.EstimatedCount != 0 || cache.Statistics.WriteBufferBacklog != 0)
            throw new InvalidOperationException("Clear left outstanding work.");
    }
    long cleared = Live();
    foreach (var cache in caches)
        cache.Dispose();
    return (empty, full, cleared);
}

static void Populate(ICache<Key, Key> cache, Key[] keys, int workers)
{
    if (workers == 1)
    {
        foreach (var key in keys)
            cache.Put(key, key);
        return;
    }
    using var ready = new CountdownEvent(workers);
    using var start = new ManualResetEventSlim();
    var threads = new Thread[workers];
    for (int i = 0; i < workers; ++i)
    {
        int worker = i;
        threads[i] = new Thread(() =>
        {
            ready.Signal();
            start.Wait();
            for (int j = worker; j < keys.Length; j += workers)
                cache.Put(keys[j], keys[j]);
        });
        threads[i].Start();
    }
    ready.Wait();
    start.Set();
    foreach (var thread in threads)
        thread.Join();
}

sealed class Key(int id)
{
    public int Id { get; } = id;
}
