using System.Globalization;
using System.Runtime;
using LoadingCache.Policy;

if (!GCSettings.IsServerGC)
    throw new InvalidOperationException();

// Replay every observation on one policy owner. No directory, journal or clock.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
string[] traces =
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
Console.WriteLine("capacity,weight,trace,seed,hit,one,two,three,count,totalWeight");
Run(8192, [98063, 347, 10931]);
Run(16384, [11971, 1745, 7901, 1977, 5797]);

void Run(int n, int[] seeds)
{
    foreach (string feature in new[] { "plain", "mixed", "wide" })
    foreach (string trace in traces)
    foreach (int seed in seeds)
        Replay(n, feature, trace, seed);
}

static void Replay(int n, string feature, string trace, int seed)
{
    var budget = feature switch
    {
        "plain" => n,
        "wide" => 3 * n,
        _ => 2 * n,
    };
    var policy = new WindowTinyLfuPolicy<int>(
        budget,
        (uint)seed,
        maximumCount: feature == "plain" ? n : 2 * n,
        lazySketch: true,
        unitWeight: feature == "plain"
    );
    PolicyNode<int>?[] data = new PolicyNode<int>?[12 * n];
    var rng = new Random(seed);
    int[] phase = new int[3];
    int length = n * 4;
    for (int index = 0; index < length * 3; index++)
    {
        int j = index % length,
            p = index / length;
        int small = n * 3 / 4;
        int start = p == 1 ? n : 0;
        int id = trace switch
        {
            "halfOverlap" => rng.Next(small) + start * 3 / 8,
            "pulse" => rng.Next(small) + (p == 1 && j < n / 2 ? n : 0),
            "rotating" => rng.Next(n * 5 / 8) + p * n,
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
        if (data[id] is { IsAlive: true } node)
        {
            phase[p]++;
            policy.RecordAccess(node);
        }
        else
        {
            var fresh = new PolicyNode<int>.Standalone(
                id,
                Weight(id, feature),
                unchecked((uint)id * 0x9E3779B9u)
            );
            policy.Add(fresh);
            data[id] = fresh;
        }
        if (policy.MaintenanceDue)
            policy.Maintain();
    }
    policy.AssertInvariants();
    var current = policy.Snapshot(false, 2 * n);
    long wt = current.Sum(x => Weight(x.Value, feature));
    if (
        current.Count != policy.ResidentCount
        || wt > budget
        || wt != policy.WeightedSize
        || current.Count != data.Count(x => x is { IsAlive: true })
    )
        throw new InvalidOperationException();
    Console.WriteLine(
        $"{n},{feature},{trace},{seed},{phase.Sum() * 100.0 / (length * 3):F3},{phase[0] * 100.0 / length:F3},{phase[1] * 100.0 / length:F3},{phase[2] * 100.0 / length:F3},{current.Count},{wt}"
    );
}

static int Weight(int id, string feature)
{
    uint x = unchecked((uint)id * 0x9E3779B9u);
    return feature switch
    {
        "plain" => 1,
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
