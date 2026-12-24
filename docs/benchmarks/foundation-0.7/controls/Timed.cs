using System.Diagnostics;
using LoadingCache;

const int capacity = 1024;
const int changes = 263168;
int warmup = int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
int runs = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
var keys = Enumerable.Range(0, capacity * 2).Select(i => new Key(i)).ToArray();
Console.WriteLine("sample,warmup,ns,bytes,count");
for (int sample = 0; sample < warmup + runs; sample++)
{
    var builder = CacheBuilder.Create<Key, Key>(capacity).RecordStatistics();
    if (args[0] == "ttl")
        builder.ExpireAfterWrite(TimeSpan.FromHours(1));
    else if (args[0] == "tti")
        builder.ExpireAfterAccess(TimeSpan.FromHours(1));
    else
        throw new ArgumentException("Use ttl or tti.");
    using var cache = builder.Build();
    for (int i = 0; i < capacity; ++i)
        cache.Put(keys[i], keys[i]);
    cache.CleanUp();

    long before = GC.GetTotalAllocatedBytes(true);
    long start = Stopwatch.GetTimestamp();
    for (int update = 0; update < changes; ++update)
        cache.Put(keys[update & (capacity - 1)], keys[(update + capacity) & (capacity * 2 - 1)]);
    cache.CleanUp();
    double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
    long bytes = GC.GetTotalAllocatedBytes(true) - before;

    if (
        cache.EstimatedCount != capacity
        || cache.Statistics.Evictions != 0
        || cache.Statistics.ReplacedRemovals != changes
        || cache.Statistics.WriteBufferBacklog != 0
    )
        throw new InvalidOperationException("Incorrect replacement accounting.");
    for (int i = 0; i < capacity; ++i)
        if (!cache.TryGet(keys[i], out var value) || !ReferenceEquals(keys[capacity + i], value))
            throw new InvalidOperationException("Incorrect final version.");
    Console.WriteLine(
        $"{sample},{(sample < warmup ? 1 : 0)},{ns / changes},{bytes / (double)changes},{cache.EstimatedCount}"
    );
}

sealed class Key(int id)
{
    public override int GetHashCode() => id;
}
