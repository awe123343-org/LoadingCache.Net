using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (!GCSettings.IsServerGC)
    throw new InvalidOperationException("Use Server GC.");
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);
const int Count = 131_072;
Calibrate();
var keys = Enumerable.Range(0, Count).Select(i => new Key(i)).ToArray();
Console.WriteLine("case,round,allocated,retained");
foreach (
    var name in new[] { "one", "two", "mixed", "alternating", "zero", "65534", "65535", "wide" }
)
{
    for (int i = 0; i < keys.Length; i++)
        keys[i].Weight = name switch
        {
            "one" => 1,
            "two" => 2,
            "mixed" => (unchecked((uint)i * 0x9e3779b9u) >> 28) switch
            {
                0 => 0,
                <= 12 => 1,
                <= 14 => 4,
                _ => 12,
            },
            "alternating" => i & 1,
            "zero" => 0,
            "65534" => ushort.MaxValue - 1,
            "65535" => ushort.MaxValue,
            "wide" => 1L << 40,
            _ => throw new ArgumentException(name),
        };
    long total = keys.Sum(k => k.Weight);
    for (int round = 0; round < 4; round++)
    {
        var (allocated, retained) = Fill(keys, total);
        Console.WriteLine(
            $"{name},{round},{(double)allocated / Count:F3},{(double)retained / Count:F3}"
        );
    }
}
GC.KeepAlive(keys);

static long Live()
{
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
    return info.HeapSizeBytes - info.FragmentedBytes;
}

// The control retains all its allocations, including small objects
// and one large reference array. Check that both counters agree.
[MethodImpl(MethodImplOptions.NoInlining)]
static void Calibrate()
{
    long live = Live();
    long bytes = GC.GetTotalAllocatedBytes(true);
    var pool = new Key[Count];
    for (int i = 0; i < pool.Length; i++)
        pool[i] = new Key(i);
    long allocated = GC.GetTotalAllocatedBytes(true) - bytes;
    long retained = Live() - live;
    GC.KeepAlive(pool);
    Console.Error.WriteLine($"Control allocated {allocated}, retained {retained}.");
    if (Math.Abs(retained - allocated) > allocated / 100)
        throw new InvalidOperationException("Live heap calibration failed.");
}

[MethodImpl(MethodImplOptions.NoInlining)]
static (long Allocated, long Retained) Fill(Key[] keys, long total)
{
    long live = Live();
    long bytes = GC.GetTotalAllocatedBytes(true);
    using var cache = CacheBuilder
        .CreateWeighted<Key, Key>(Math.Max(1, total), keys.Length, static (k, _) => k.Weight)
        .Build();
    foreach (var key in keys)
        cache.Put(key, key);
    cache.CleanUp();
    long allocated = GC.GetTotalAllocatedBytes(true) - bytes;
    long retained = Live() - live;
    if (retained <= 0 || retained > allocated)
        throw new InvalidOperationException("Unexpected live heap delta.");
    if (cache.EstimatedCount != keys.Length || cache.Policy.Eviction!.WeightedSize != total)
        throw new InvalidOperationException("Wrong resident count or weight.");
    return (allocated, retained);
}

sealed class Key(int id)
{
    public long Weight { get; set; }

    public override int GetHashCode() => id;
}
