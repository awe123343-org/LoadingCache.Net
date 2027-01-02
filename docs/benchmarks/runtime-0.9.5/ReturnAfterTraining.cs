using System.Globalization;
using System.Runtime;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (!GCSettings.IsServerGC)
    throw new InvalidOperationException();
int n = int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture),
    seeds = int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
Console.WriteLine("feature,trace,seed,size,miss,weight,exposed,trained,adapted,drop");
foreach (string feature in args[2].Split(','))
foreach (string trace in args[3].Split(','))
    for (int round = 0; round < seeds; round++)
    {
        int seed = 41319 + 3109 * round;
        var rng = new Random(seed);
        int anchor = rng.Next(n);
        int Weight(int i) => feature == "weight" ? 1 + (i & 3) : 1;
        var builder =
            feature == "weight"
                ? CacheBuilder.CreateWeighted<int, int>(n * 5 / 2, n * 2, (k, v) => Weight(k))
                : CacheBuilder.Create<int, int>(n);
        if (feature == "var")
            builder.ExpireAfter(new Rules());
        if (feature == "ttl")
            builder.ExpireAfterWrite(TimeSpan.FromHours(1));
        using var c = builder.RecordStatistics().Build();
        for (int j = 0; j < n; j++)
            c.Put(j, j);
        c.CleanUp();
        var keys = Enumerable.Range(0, n).ToArray();
        rng.Shuffle(keys);
        for (int j = 0; j < n * 16; j++)
        {
            int key = trace switch
            {
                "scan" or "switch" => keys[j % n],
                "local" => (rng.Next(n / 2) + anchor) % n,
                "narrow" => (rng.Next(7 * n / 8) + anchor) % n,
                "wide" => rng.Next(n),
                _ => (j & 7) == 0 ? (rng.Next(n / 8) + anchor) % n : keys[j % n],
            };
            if (!c.TryGet(key, out var v) || v != key)
                throw new InvalidOperationException("lost resident");
        }
        int exposed = c.Statistics.Hits == (long)n * 16 ? 1 : 0;
        long trained = 0,
            lost = 0,
            weight = 0,
            adapt = 0;
        int start = rng.Next(n);
        for (int j = 0; j < 6 * n; j++)
        {
            int k = trace switch
            {
                "switch" => n + rng.Next(n * 7 / 8),
                "scan" => (j + start) % (n * 9 / 8),
                "moving" => (j / 4 + anchor + rng.Next(n / 2)) % (3 * n),
                "return" => j < n ? n + j : rng.Next(n * 3 / 4),
                _ => (j & 7) == 0 ? n + j : (rng.Next(n / 8) + anchor) % n,
            };
            if (!c.TryGet(k, out var v))
            {
                c.Put(k, k);
                lost++;
                weight += Weight(k);
                if (j < n)
                    trained++;
                if (j >= 4 * n)
                    adapt++;
            }
            else if (v != k)
                throw new InvalidOperationException("incorrect key");
        }
        c.CleanUp();
        if (
            exposed == 0
            || c.Statistics.Misses != lost
            || c.Statistics.WriteBufferBacklog != 0
            || c.Statistics.MaintenanceFaults != 0
        )
            throw new InvalidOperationException("unsettled");
        Console.WriteLine(
            $"{feature},{trace},{seed},{n},{lost},{weight},{exposed},{trained},{adapt},{c.Statistics.DroppedReadEvents}"
        );
    }

sealed class Rules : IExpiry<int, int>
{
    public TimeSpan ExpireAfterCreate(int k, int v, TimeSpan before) => TimeSpan.FromHours(1);

    public TimeSpan ExpireAfterUpdate(int k, int v, TimeSpan before) => TimeSpan.FromHours(1);

    public TimeSpan ExpireAfterRead(int k, int v, TimeSpan before) => TimeSpan.FromHours(1);
}
