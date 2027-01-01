using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// Measure Clear per mapping with cold and promoted entries, and allocation per Clear.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
int n = int.Parse(args[0], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[1], CultureInfo.InvariantCulture);
if (n <= 0 || rounds <= 0 || args.Length < 3)
    throw new ArgumentException("Expected count, rounds and at least one mode.");
var keys = Enumerable.Range(0, n).Select(i => new Key(i)).ToArray();
Console.WriteLine("mode,n,round,ns,bytes");
foreach (string mode in args.Skip(2))
{
    int iterations = Math.Max(1, 65536 / n);
    if (mode is not ("weight" or "ttl" or "plain"))
        throw new ArgumentException(mode);
    bool weighted = mode == "weight";
    var builder = weighted
        ? CacheBuilder.CreateWeighted<Key, Key>(checked(n * 2), n, static (k, _) => k.Id % 4)
        : CacheBuilder.Create<Key, Key>(n);
    if (mode == "ttl")
        builder.ExpireAfterWrite(TimeSpan.FromHours(1));
    builder.RecordStatistics();
    using var cache = builder.Build();
    for (int r = 0; r < rounds; r++)
    {
        long time = 0,
            alloc = 0;
        for (int i = 0; i < iterations; i++)
        {
            foreach (var k in keys)
                cache.Put(k, k);
            for (int j = 0; j < n; j += 3)
                if (!cache.TryGet(keys[j], out var v) || !ReferenceEquals(v, keys[j]))
                    throw new InvalidOperationException();
            cache.CleanUp();
            if (cache.EstimatedCount != n)
                throw new InvalidOperationException();

            long a = GC.GetAllocatedBytesForCurrentThread();
            long t = Stopwatch.GetTimestamp();
            cache.Clear();
            time += Stopwatch.GetTimestamp() - t;
            alloc += GC.GetAllocatedBytesForCurrentThread() - a;

            cache.CleanUp();
            if (
                cache.EstimatedCount != 0
                || cache.Statistics.ClearedRemovals != ((long)r * iterations + i + 1) * n
            )
                throw new InvalidOperationException();
        }
        Console.WriteLine(
            $"{mode},{n},{r},{time * 1e9 / Stopwatch.Frequency / iterations / n:F3},{alloc / (double)iterations:F2}"
        );
    }
}

sealed class Key(int id)
{
    public int Id { get; } = id;

    public override int GetHashCode() => Id;
}
