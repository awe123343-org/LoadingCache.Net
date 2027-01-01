using System.Globalization;
using System.Runtime;
using LoadingCache;

if (!GCSettings.IsServerGC)
    throw new InvalidOperationException();

// Exercise the public engine with the same request generator as PolicyReplay.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
bool cost = args is ["cost", ..];
bool sustained = cost || args is ["sustained", ..];
if (sustained)
    args = args[1..];
int blocks = sustained ? 12 : 3;
string[] features = sustained ? ["mixed", "wide"] : ["two", "mixed", "wide"];
string[] traces = sustained
    ? ["walk", "rotating", "core", "twoPass", "loopScan", "return", "steady"]
    :
    [
        "return",
        "halfOverlap",
        "pulse",
        "rotating",
        "steady",
        "tight",
        "growing",
        "core",
        "fringe",
        "skew",
        "walk",
        "hotScan",
        "pairs",
        "pairPollution",
        "loopScan",
        "cyclic",
        "flyby",
        "burst",
        "tinyCore",
        "oversized",
        "twoPass",
    ];
if (cost)
    traces = [.. traces, "cyclic"];
string? export = null;
if (args is ["export", var directory, ..])
{
    Directory.CreateDirectory(directory);
    export = directory;
    args = args[2..];
}
if (export is null)
    Console.WriteLine(
        "capacity,weight,trace,seed,hit,one,two,three,count,totalWeight"
            + (cost ? ",requested,loaded,evicted,samples,weightSum,weightPeak" : "")
    );
Run(
    int.Parse(args[0], CultureInfo.InvariantCulture),
    args.Skip(1).Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray()
);

void Run(int n, int[] seeds)
{
    if (export is not null)
    {
        using var shape = File.Open(Path.Combine(export, "shape.txt"), FileMode.CreateNew);
        using var writer = new StreamWriter(shape);
        writer.WriteLine($"{n} {blocks}" + (cost ? " cost" : ""));
    }
    foreach (string feature in features)
    foreach (string trace in traces)
    foreach (int seed in seeds)
    {
        if (export is null)
            Replay(n, feature, trace, seed, blocks);
        else if (feature == features[0])
        {
            // One identical stream per seed and workload for all weight functions.
            string file = Path.Combine(export, $"{trace}-{seed}.bin");
            using var writer = new BinaryWriter(File.Open(file, FileMode.CreateNew));
            var rng = new Random(seed);
            for (int i = 0; i < blocks * 4 * n; i++)
                writer.Write(Request(n, trace, i, rng));
        }
    }
}

void Replay(int n, string feature, string trace, int seed, int blocks)
{
    int budget = feature == "wide" ? 3 * n : 2 * n;
    using var cache = CacheBuilder
        .CreateWeighted<int, int>(budget, 2 * n, (id, _) => Weight(id, feature))
        .RecordStatistics()
        .Build();
    var rng = new Random(seed);
    int[] phase = new int[blocks];
    int length = n * 4;
    long requested = 0;
    long loaded = 0;
    long weightSum = 0;
    long weightPeak = 0;
    int samples = 0;
    for (int index = 0; index < length * blocks; index++)
    {
        int p = index / length;
        int id = Request(n, trace, index, rng);
        int weight = cost ? Weight(id, feature) : 0;
        requested += weight;
        if (cache.TryGet(id, out int found))
        {
            if (found != id)
                throw new InvalidOperationException();
            phase[p]++;
        }
        else
        {
            loaded += weight;
            cache.Put(id, id);
        }
        // After the cold block, sample weight still outstanding. This
        // includes evictions whose statistics have yet to be recorded.
        if (cost && p > 0 && (index & 1023) == 1023)
        {
            long outstanding = loaded - cache.Statistics.EvictedWeight;
            weightSum += outstanding;
            weightPeak = Math.Max(weightPeak, outstanding);
            samples++;
        }
    }
    cache.CleanUp();
    var current = cache.Policy.Eviction.Coldest(2 * n);
    long wt = current.Sum(x => (long)Weight(x.Key, feature));
    var stats = cache.Statistics;
    if (
        current.Count != cache.EstimatedCount
        || wt > budget
        || wt != cache.Policy.Eviction.WeightedSize
        || current.Any(x => x.Key != x.Value)
        || stats.Hits != phase.Sum()
        || stats.Hits + stats.Misses != blocks * length
        || stats.MaintenanceFaults != 0
        || stats.WriteBufferBacklog != 0
        || (cost && loaded - stats.EvictedWeight != wt)
    )
        throw new InvalidOperationException();
    int late = blocks == 3 ? 2 : 4;
    double rate = 100.0 / length;
    double middle = phase[1..late].Average() * rate;
    double last = phase[late..].Average() * rate;
    Console.WriteLine(
        $"{n},{feature},{trace},{seed},{phase.Average() * rate:F3},{phase[0] * rate:F3},{middle:F3},{last:F3},{current.Count},{wt}"
            + (
                cost
                    ? $",{requested},{loaded},{stats.EvictedWeight},{samples},{weightSum},{weightPeak}"
                    : ""
            )
    );
}

static int Request(int n, string trace, int index, Random rng)
{
    int length = n * 4;
    int j = index % length,
        p = index / length % 2;
    int small = n * 3 / 4;
    int start = p == 1 ? n : 0;
    return trace switch
    {
        "halfOverlap" => rng.Next(small) + start * 3 / 8,
        "pulse" => rng.Next(small) + (p == 1 && j < n / 2 ? n : 0),
        "rotating" => rng.Next(n * 5 / 8) + index / length * n,
        "steady" => rng.Next(n * 11 / 8),
        "tight" => rng.Next(n * 7 / 8) + start,
        "growing" => rng.Next(n / 2 + index / 12),
        "core" => rng.Next(10) < 3 ? rng.Next(n / 8) : n * 2 + start + rng.Next(small),
        "fringe" => rng.Next(20) == 0 ? rng.Next(n / 8) : n * 2 + start + rng.Next(small),
        "skew" => (int)(Math.Pow(rng.NextDouble(), 4) * n * 2) + start * 2,
        "walk" => rng.Next(n / 2) + index / 3,
        "hotScan" => p == 1 ? j + n : rng.Next(n * 3 / 4),
        "pairs" => p == 1 ? j / 2 + n : rng.Next(n * 3 / 4),
        "pairPollution" => j % 16 == 0 ? rng.Next(n / 4) : n + index / 2,
        "loopScan" => p == 1 ? j % (n * 5 / 4) + n : rng.Next(n * 3 / 4),
        "cyclic" => index % (n * 9 / 8),
        "flyby" => p == 1 ? j % (n * 3 / 2) + n + (j / n % 2) * n : rng.Next(n * 3 / 4),
        "return" => rng.Next(small) + start,
        "burst" => rng.Next(n / 4) + (index / (n / 2) % 16) * n / 4,
        "tinyCore" => rng.Next(20) == 0 ? rng.Next(32) : n * 2 + start + rng.Next(small),
        "oversized" => rng.Next(n * 5 / 4) + start * 2,
        "twoPass" => p == 1 ? j % (n * 3 / 4) + n : rng.Next(n * 3 / 4),
        _ => throw new ArgumentException("Unknown trace."),
    };
}

static int Weight(int id, string feature)
{
    uint x = unchecked((uint)id * 0x9E3779B9u);
    return feature switch
    {
        "two" => 2,
        "wide" => (x >> 25) == 0 ? 257 : 1,
        _ => (x >> 28) switch
        {
            0 => 0,
            <= 12 => 1,
            <= 14 => 4,
            _ => 12,
        },
    };
}
