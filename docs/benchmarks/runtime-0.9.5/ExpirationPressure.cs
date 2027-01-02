using System.Globalization;
using System.Runtime;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 6)
    throw new ArgumentException("Expected capacity seeds firstSeed profiles traces ttl|tti|var.");
int n = int.Parse(args[0], CultureInfo.InvariantCulture);
int trials = int.Parse(args[1], CultureInfo.InvariantCulture);
int origin = int.Parse(args[2], CultureInfo.InvariantCulture);
if (n < 1024 || n % 256 != 0 || n > int.MaxValue / 32 || trials <= 0 || !GCSettings.IsServerGC)
    throw new ArgumentException("Unexpected workload.");
Console.WriteLine(
    "n,seed,profile,trace,reads,requested,miss,loaded,early,earlyWeight,late,lateWeight,retained,hot,expires,evicted,dropped"
);
foreach (string profile in args[3].Split(','))
foreach (string trace in args[4].Split(','))
    for (int ix = 0; ix < trials; ix++)
    {
        int seed = origin + 757 * ix;
        var random = new Random(seed);
        int Weight(int k) =>
            profile switch
            {
                "unit" => 2,
                "skew" => (k & 31) switch
                {
                    0 => 0,
                    1 => 34,
                    _ => 1,
                },
                "mixed" => (k & 7) switch
                {
                    0 => 0,
                    6 => 3,
                    7 => 8,
                    _ => 1,
                },
                "size" => 1,
                _ => throw new ArgumentException("Unexpected workload."),
            };
        var clock = new Clock();
        var b =
            profile == "size"
                ? CacheBuilder.Create<int, int>(n)
                : CacheBuilder.CreateWeighted<int, int>(n * 2, n, (k, _) => Weight(k));
        var duration = TimeSpan.FromSeconds(10);
        switch (args[5])
        {
            case "ttl":
                b.ExpireAfterWrite(duration);
                break;
            case "tti":
                b.ExpireAfterAccess(duration);
                break;
            case "var":
                b.ExpireAfter(new Rules());
                break;
            default:
                throw new ArgumentException(args[5]);
        }
        if (
            trace
            is not (
                "broad"
                or "short"
                or "scan"
                or "rotate"
                or "drain"
                or "spaced"
                or "return"
                or "grow"
                or "abandon"
                or "shrink"
                or "coldscan"
                or "coldbroad"
            )
        )
            throw new ArgumentException(trace);
        using var cache = b.TimeProvider(clock).RecordStatistics().Build();
        // Leave half the cache for training. Except on a cold start, expire
        // the oldest cohort first and settle it before replaying any hit.
        int resident = n / 2;
        bool prior = !trace.StartsWith("cold", StringComparison.Ordinal);
        if (prior)
            for (int j = 0; j < n / 4; j++)
                cache.Put(-1 - j, -1 - j);
        cache.CleanUp();
        clock.Value = 5;
        for (int j = 0; j < resident; j++)
            cache.Put(j, j);
        cache.CleanUp();
        clock.Value = 10;
        for (int i = 0; i < n && cache.EstimatedCount > resident; i += 64)
            cache.CleanUp();
        if (
            cache.EstimatedCount != resident
            || cache.Statistics.ExpiredRemovals != (prior ? n / 4 : 0)
        )
            throw new InvalidOperationException("Initial balance.");
        // Hold time fixed so an unexpected reload measures admission, not age.
        int[] seq = Enumerable.Range(0, resident).ToArray();
        random.Shuffle(seq);
        int hot = trace.EndsWith("broad", StringComparison.Ordinal) ? resident : resident / 2;
        bool moving = trace == "rotate";
        bool spaced = trace == "spaced";
        bool grow = trace == "grow";
        bool resize = trace == "shrink";
        bool scan = trace is "short" or "spaced" or "scan" or "coldscan";
        bool clean = trace == "drain" || spaced;
        int loops =
            trace == "short" ? 2
            : trace == "shrink" ? 4
            : 16;
        for (int pass = 0; pass < loops; pass++)
        {
            int shift = moving && pass < loops * 3 / 4 ? hot : 0;
            for (int j = 0; j < hot; j++)
            {
                int key = seq[shift + j];
                if (!cache.TryGet(key, out int v) || v != key)
                    throw new InvalidOperationException("Resident hit.");
                if (spaced && j % 32 == 0)
                    cache.CleanUp();
                if (grow && j % 32 == 0)
                    cache.Put(resident + (pass * hot + j) / 32, 17);
            }
            if (clean)
                cache.CleanUp();
        }
        if (resize)
            cache.Policy.Eviction!.SetMaximum(profile == "size" ? n / 4 : n / 2);
        // Count both miss traffic and its weight. The denominator covers
        // only requests after training, including the final return or switch.
        long early = 0,
            late = 0,
            earlyBytes = 0,
            lateBytes = 0,
            retained = 0,
            requested = 0;
        int pressure = resize ? 0 : 2 * n;
        int hitsBefore = loops * hot;
        int returning = resize ? n : 3 * n;
        for (int j = 0; j < pressure; j++)
        {
            int key = scan ? n + j : n + random.Next(7 * n / 8);
            requested += Weight(key);
            if (!cache.TryGet(key, out int value))
            {
                early++;
                earlyBytes += Weight(key);
                cache.Put(key, key);
            }
            else if (value != key)
                throw new InvalidOperationException("Wrong mapping.");
        }
        for (int j = 0; j < hot; j++)
            if (cache.Policy.TryGetQuietly(seq[j], out _))
                retained++;
        for (int j = 0; j < returning; j++)
        {
            int key = trace == "abandon" ? n + random.Next(7 * n / 8) : seq[random.Next(hot)];
            requested += Weight(key);
            if (!cache.TryGet(key, out int value))
            {
                late++;
                lateBytes += Weight(key);
                cache.Put(key, key);
            }
            else if (value != key)
                throw new InvalidOperationException("Wrong return.");
        }
        cache.CleanUp();
        var s = cache.Statistics;
        if (
            s.ExpiredRemovals != (prior ? n / 4 : 0)
            || s.Hits + s.Misses != hitsBefore + pressure + returning
            || s.Misses != early + late
            || s.WriteBufferBacklog != 0
            || s.MaintenanceFaults != 0
            || cache.EstimatedCount > n
            || cache.Policy.Eviction!.WeightedSize > cache.Policy.Eviction.Maximum
        )
            throw new InvalidOperationException("Final balance.");
        Console.WriteLine(
            $"{n},{seed},{profile},{trace},{pressure + returning},{requested},{early + late},{earlyBytes + lateBytes},{early},{earlyBytes},{late},{lateBytes},{retained},{hot},{s.ExpiredRemovals},{s.Evictions},{s.DroppedReadEvents}"
        );
    }

sealed class Clock : TimeProvider
{
    internal long Value;
    public override long TimestampFrequency => 1;

    public override long GetTimestamp() => Volatile.Read(ref Value);
}

sealed class Rules : IExpiry<int, int>
{
    public TimeSpan ExpireAfterCreate(int key, int value, TimeSpan currentDuration) =>
        TimeSpan.FromSeconds(10);

    public TimeSpan ExpireAfterUpdate(int key, int value, TimeSpan currentDuration) =>
        TimeSpan.FromSeconds(10);

    public TimeSpan ExpireAfterRead(int key, int value, TimeSpan currentDuration) =>
        currentDuration;
}
