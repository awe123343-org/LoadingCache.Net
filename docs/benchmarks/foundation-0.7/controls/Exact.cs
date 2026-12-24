using System.Diagnostics;
using LoadingCache;

bool listen = args[0] == "on";
const int capacity = 1024,
    n = 262144,
    warmups = 20,
    runs = 11;
var keys = Enumerable.Range(-2 * capacity, n + 2 * capacity).Select(i => new Key(i)).ToArray();
long callbacks = 0;
Console.WriteLine("round,warm,ns,callbacks,final,evictions");
for (int r = 0; r < warmups + runs; r++)
{
    var builder = CacheBuilder.Create<Key, Key>(capacity).RecordStatistics();
    if (listen)
        builder.EvictionListener(_ => Interlocked.Increment(ref callbacks));
    using var c = builder.Build();
    for (int i = 0; i < 2 * capacity; i++)
        c.Put(keys[i], keys[i]);
    c.CleanUp();
    long baseline = c.Statistics.Evictions;
    long before = Volatile.Read(ref callbacks);
    if (
        c.EstimatedCount != capacity
        || baseline != capacity
        || before != (listen ? (long)capacity * (r + 1) + (long)n * r : 0)
    )
        throw new InvalidOperationException("preload");
    long t = Stopwatch.GetTimestamp();
    for (int i = 2 * capacity; i < keys.Length; i++)
        c.Put(keys[i], keys[i]);
    c.CleanUp();
    var elapsed = Stopwatch.GetElapsedTime(t).TotalNanoseconds;
    long calls = Volatile.Read(ref callbacks) - before;
    long evictions = c.Statistics.Evictions - baseline;
    if (
        c.EstimatedCount != capacity
        || evictions != n
        || calls != (listen ? n : 0)
        || c.Statistics.WriteBufferBacklog != 0
    )
        throw new InvalidOperationException(
            $"accounting count={c.EstimatedCount} evictions={evictions} calls={calls}"
        );
    Console.WriteLine(
        $"{r},{(r < warmups ? 1 : 0)},{elapsed / n},{calls},{c.EstimatedCount},{evictions}"
    );
}
GC.KeepAlive(keys);

sealed class Key(int id)
{
    public int Id { get; } = id;
}
