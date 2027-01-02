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
foreach (string profile in args[3].Split(','))
foreach (string trace in args[4].Split(','))
    for (int round = 0; round < seeds; round++)
    {
        int seed = first + 3109 * round;
        var random = new Random(seed);
        var residents = Enumerable.Range(0, n).ToArray();
        random.Shuffle(residents);
        bool weighted = profile is "weight" or "both";
        int Weight(int key) => weighted ? 1 + (key & 3) : 1;
        var builder = weighted
            ? CacheBuilder.CreateWeighted<int, int>(n * 5 / 2, n * 2, (key, _) => Weight(key))
            : CacheBuilder.Create<int, int>(n);
        if (profile is "ttl" or "both")
            builder.ExpireAfterWrite(TimeSpan.FromHours(1));
        else if (profile == "var")
            builder.ExpireAfter(new Rules());
        else if (profile is not ("size" or "weight"))
            throw new ArgumentException(profile);
        using var cache = builder.RecordStatistics().Build();
        for (int k = 0; k < n; k++)
            cache.Put(k, k);
        cache.CleanUp();

        // All keys fit. Popularity can shift here without a write to wake the consumer.
        int hot = n / 2;
        for (int i = 0; i < 16 * n; i++)
        {
            int index = trace switch
            {
                "broad" or "rescue" or "recover" or "uniform" or "switch" => i % n,
                "stable" => random.Next(hot),
                "move" => i < 12 * n ? hot + random.Next(hot) : random.Next(hot),
                "late" => i < 15 * n ? i % n : i % hot,
                "skew" => (i & 3) != 0 ? random.Next(n / 8) : random.Next(n),
                "return" => random.Next(3 * n / 4),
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
        for (int i = 0; i < 2 * n; i++)
        {
            int key = trace switch
            {
                "broad" or "recover" or "switch" or "return" => n + random.Next(7 * n / 8),
                "uniform" => (i + n) % (9 * n / 8),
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
            trained.Hits != 16L * n
            || stats.Misses != pressure + returned
            || stats.Hits + stats.Misses != 22L * n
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
