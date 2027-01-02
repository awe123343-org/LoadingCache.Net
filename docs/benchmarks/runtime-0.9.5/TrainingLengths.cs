using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    RuntimeInformation.FrameworkDescription + " server=" + GCSettings.IsServerGC
);
int n = int.Parse(args[0], CultureInfo.InvariantCulture);
int seeds = int.Parse(args[1], CultureInfo.InvariantCulture);
int first = int.Parse(args[2], CultureInfo.InvariantCulture);
if (n < 1024 || (n & (n - 1)) != 0 || seeds <= 0)
    throw new ArgumentException("Use a power of two of at least 1024 and a positive seed count.");

Console.WriteLine(
    "profile,trace,seed,n,trainingHits,trainingDrops,pressureMiss,pressureWeight,returnMiss,returnWeight,lateMiss,retained,remaining,drops"
);
int pressurePasses = args.Length switch
{
    5 or 6 => 2,
    7 when args[6] == "long" => 8,
    _ => throw new ArgumentException("Use capacity seeds first profiles traces [passes [long]]."),
};
int[] lengths = args.Length == 5 ? [16] : Array.ConvertAll(args[5].Split(','), Number);
static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);
if (
    Array.Exists(lengths, x =>
        x < 1 || x > 128 || (long)(x + pressurePasses + 4) * n > int.MaxValue
    )
)
    throw new ArgumentOutOfRangeException(nameof(args));
foreach (string profile in args[3].Split(','))
foreach (int passes in lengths)
foreach (string trace in args[4].Split(','))
    for (int round = 0; round < seeds; round++)
    {
        int seed = first + 3109 * round;
        var random = new Random(seed);
        var residents = Enumerable.Range(0, n).ToArray();
        random.Shuffle(residents);
        bool weighted = profile is "weight" or "both" or "var-weight";
        int Weight(int key) => weighted ? 1 + (key & 3) : 1;
        var builder = weighted
            ? CacheBuilder.CreateWeighted<int, int>(n * 5 / 2, n * 2, (key, _) => Weight(key))
            : CacheBuilder.Create<int, int>(n);
        if (profile is "ttl" or "both")
            builder.ExpireAfterWrite(TimeSpan.FromHours(1));
        else if (profile is "var" or "var-weight")
            builder.ExpireAfter(new Rules());
        else if (profile is not ("size" or "weight"))
            throw new ArgumentException(profile);
        using var cache = builder.RecordStatistics().Build();
        for (int k = 0; k < n; k++)
            cache.Put(k, k);
        cache.CleanUp();

        // All keys fit. Popularity can shift here without a write to wake the consumer.
        int hot = n / 2;
        for (int i = 0; i < passes * n; i++)
        {
            int index = trace switch
            {
                "broad" or "rescue" or "recover" or "uniform" or "switch" => i % n,
                "stable" => random.Next(hot),
                "move" => i < 12 * n ? hot + random.Next(hot) : random.Next(hot),
                "late" => i < 15 * n ? i % n : i % hot,
                "skew" => (i & 3) != 0 ? random.Next(n / 8) : random.Next(n),
                "return" => random.Next(3 * n / 4),
                "lite"
                or "rare"
                or "late-hit"
                or "false-set"
                or "change-again"
                or "two-scans"
                or "scan8"
                or "twice"
                or "pulse"
                or "revisit"
                or "stripe"
                or "churn"
                or "ghost" when pressurePasses == 8 => random.Next(hot),
                "recover8"
                or "move8"
                or "switch8"
                or "small"
                or "large"
                or "blend"
                or "bursty" when pressurePasses == 8 => i % n,
                _ => throw new ArgumentException(trace),
            };
            int key = residents[index];
            if (!cache.TryGet(key, out int value) || key != value)
                throw new InvalidOperationException("Lost resident during training.");
        }
        var trained = cache.Statistics;
        long pressure = 0,
            pressureWeight = 0,
            returned = 0,
            returnWeight = 0,
            late = 0;
        // Expose the cache to a new working set or a one-pass scan, then check
        // whether the previous popular keys survive and whether the new ones fit.
        int Request(int key)
        {
            if (!cache.TryGet(key, out int value))
            {
                cache.Put(key, key);
                return 1;
            }
            if (value != key)
                throw new InvalidOperationException("Wrong mapping.");
            return 0;
        }
        for (int i = 0; i < pressurePasses * n; i++)
        {
            int key = trace switch
            {
                "broad" or "recover" or "switch" or "return" => n + random.Next(7 * n / 8),
                "uniform" => (i + n) % (9 * n / 8),
                "lite" => n + (i - i % 16 + i % 16 / 2),
                "rare" => n + (i % 32 == 0 ? i + 1 : i) % (4 * n),
                "late-hit" => n + (i == 6 * n ? i + 1 : i) % (4 * n),
                "false-set" => n + (i % 64 == 0 ? i + 1 : i) % (2 * n),
                "change-again" => n + (i < 4 * n ? random.Next(7 * n / 8) : n + i),
                "two-scans" => n + (i / 2) % (2 * n),
                "twice" => n + i % (4 * n),
                "pulse" => n + (i != 0 && i % 64 == 0 ? i - 1 : i),
                "revisit" => n + i / 2,
                "stripe" => (i & 3) == 0 ? residents[random.Next(hot)] : n + i,
                "churn" => n + random.Next(8 * n),
                "ghost" => i % 16 == 0 ? residents[random.Next(hot)] : n + random.Next(7 * n / 8),
                "switch8" or "recover8" => n + random.Next(7 * n / 8),
                "blend" => (i & 15) == 0 ? residents[random.Next(n)] : n + random.Next(7 * n / 8),
                "small" => n + random.Next(n / 2),
                "large" => n + random.Next(2 * n),
                "move8" => n + (i / (4 * n)) * n + random.Next(n * 3 / 4),
                "bursty" => (i / n & 1) == 1 ? n + random.Next(n) : residents[random.Next(n)],
                _ => n + i,
            };
            long missed = Request(key);
            pressure += missed;
            pressureWeight += missed * Weight(key);
        }
        int retained = 0;
        for (int i = 0; i < hot; i++)
            if (cache.Policy.TryGetQuietly(residents[i], out _))
                retained++;
        for (int i = 0; i < 4 * n; i++)
        {
            int key = trace switch
            {
                "switch8" or "blend" => n + random.Next(7 * n / 8),
                "recover8" or "bursty" => residents[random.Next(n)],
                "move8" => 2 * n + random.Next(n * 3 / 4),
                "small" => n + random.Next(n / 2),
                "large" => n + random.Next(2 * n),
                "switch" => n + random.Next(7 * n / 8),
                "uniform" => (i + 3 * n) % (9 * n / 8),
                "broad" => residents[random.Next(n)],
                "recover" or "rescue" or "return" => residents[random.Next(3 * n / 4)],
                "skew" => residents[random.Next(n / 8)],
                _ => residents[random.Next(hot)],
            };
            long missed = Request(key);
            returned += missed;
            returnWeight += missed * Weight(key);
            if (i >= 2 * n)
                late += missed;
        }
        cache.CleanUp();
        var stats = cache.Statistics;
        if (
            trained.Hits != (long)passes * n
            || stats.Misses != pressure + returned
            || stats.Hits + stats.Misses != (long)(passes + pressurePasses + 4) * n
            || stats.MaintenanceFaults != 0
            || stats.WriteBufferBacklog != 0
            || cache.EstimatedCount > (weighted ? 2L * n : n)
            || cache.Policy.Eviction.WeightedSize > (weighted ? 5L * n / 2 : n)
        )
            throw new InvalidOperationException("Accounting or occupancy mismatch.");
        Console.WriteLine(
            $"{profile},{trace},{seed},{n},{trained.Hits},{trained.DroppedReadEvents},{pressure},{pressureWeight},{returned},{returnWeight},{late},{retained},{cache.EstimatedCount},{stats.DroppedReadEvents}"
        );
    }

sealed class Rules : IExpiry<int, int>
{
    public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration) =>
        TimeSpan.FromMinutes(10);

    public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration) =>
        TimeSpan.FromMinutes(10);

    public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration) =>
        TimeSpan.FromMinutes(10);
}
