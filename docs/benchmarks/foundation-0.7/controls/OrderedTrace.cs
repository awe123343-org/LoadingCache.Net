using System.Reflection;
using LoadingCache;

// Compare policy decisions at equal capacity. No timing.
const int limit = 65_536;
var ids = new Dictionary<int, int>();
var trace = File.ReadLines(args[0])
    .Select(line =>
    {
        int raw = int.Parse(line, System.Globalization.CultureInfo.InvariantCulture);
        if (!ids.TryGetValue(raw, out int id))
            ids.Add(raw, id = ids.Count);
        return id;
    })
    .ToArray();
var keys = Enumerable.Range(0, ids.Count).Select(id => new Key(id)).ToArray();
var values = Enumerable.Range(0, ids.Count).Select(id => new Value(id)).ToArray();
if (trace.Length != 16 * limit)
    throw new InvalidOperationException("Unexpected input length.");

Console.WriteLine("mode,round,block,hits,misses,checksum,observations,entries,peak,window");
foreach (bool strict in new[] { false, true })
{
    string mode = strict ? "strict" : "default";
    for (int round = 1; round <= 4; ++round)
    {
        using var cache = CacheBuilder
            .Create<Key, Value>(limit)
            .MaxConcurrentLoads(1)
            .RecordStatistics()
            .Build();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object engine = cache.GetType().BaseType!.GetField("Engine", flags)!.GetValue(cache)!;
        var window = engine.GetType().GetProperty("WindowMaximumForTesting", flags)!;
        long total = 0;
        for (int block = 0; block < 16; ++block)
        {
            long hits = 0,
                sum = 0,
                samples = 0,
                entries = 0,
                peak = 0;
            foreach (int id in trace.AsSpan(block * limit, limit))
            {
                if (cache.TryGet(keys[id], out var value))
                {
                    if (!ReferenceEquals(value, values[id]))
                        throw new InvalidOperationException("Value mismatch.");
                    ++hits;
                }
                else
                    cache.Put(keys[id], values[id]);
                sum += id;
                if (strict)
                    cache.CleanUp();
                if ((++samples & 255) == 0)
                {
                    long count = cache.EstimatedCount;
                    entries += count;
                    peak = Math.Max(peak, count);
                }
            }
            if (strict && peak > limit)
                throw new InvalidOperationException("Capacity mismatch.");
            total += hits;
            Console.WriteLine(
                $"{mode},{round},{block},{hits},{limit - hits},{sum},{samples / 256},{entries},{peak},{window.GetValue(engine)}"
            );
        }
        cache.CleanUp();
        var stats = cache.Statistics;
        Console.Error.WriteLine($"{mode},{round},{total},{stats.DroppedReadEvents}");
        if (
            cache.EstimatedCount > limit
            || stats.Hits != total
            || stats.Misses != trace.Length - total
            || stats.Evictions + cache.EstimatedCount != stats.Misses
            || stats.MaintenanceFaults != 0
        )
            throw new InvalidOperationException("Invalid totals.");
    }
}

sealed class Key(int id)
{
    public override int GetHashCode() => id;
}

sealed record Value(int Id);
