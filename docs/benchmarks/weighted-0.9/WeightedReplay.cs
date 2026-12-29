using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// Each miss adds one Put. Compare request cost alongside the hit rate.
const int Size = 65_536;
const int Budget = 2 * Size;
const int Blocks = 16;
int workers = int.Parse(args[1], CultureInfo.InvariantCulture);
int rounds = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 11;
bool expires = args[2] switch
{
    "weight" => false,
    "weight-ttl" => true,
    _ => throw new ArgumentException("Expected weight or weight-ttl."),
};
if (!GCSettings.IsServerGC || workers is < 1 or > 128)
    throw new ArgumentException("Use Server GC and 1 to 128 workers.");
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);

var pool = new Dictionary<int, Key>();
Key Map(string line)
{
    int id = int.Parse(line, CultureInfo.InvariantCulture);
    if (!pool.TryGetValue(id, out var key))
        pool.Add(id, key = new Key(pool.Count));
    return key;
}
var requests = File.ReadLines(args[0]).Select(Map).ToArray();
if (requests.Length != Blocks * Size)
    throw new ArgumentException("Expected 16 blocks of 65,536 requests.");
long checksum = requests.Sum(key => (long)key.Id);

Console.WriteLine(
    "round,hits,misses,checksum,residents,weight,drops,expired,elapsedNs,extraDrains"
);
for (int round = 0; round < rounds; round++)
{
    var clock = new BlockClock();
    var builder = CacheBuilder.CreateWeighted<Key, Key>(Budget, Budget, static (k, _) => k.Weight);
    if (expires)
        builder.TimeProvider(clock).ExpireAfterWrite(TimeSpan.FromSeconds(4));
    using var cache = builder.RecordStatistics().Build();
    using var barrier = new Barrier(workers, _ => clock.Advance());
    long hits = 0;
    long sum = 0;

    void Replay(int worker)
    {
        long localHits = 0;
        long localSum = 0;
        for (int block = 0; block < Blocks; block++)
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Missing worker.");
            int first = block * Size + Size * worker / workers;
            int end = block * Size + Size * (worker + 1) / workers;
            for (int i = first; i < end; i++)
            {
                var key = requests[i];
                if (cache.TryGet(key, out var value))
                {
                    key.Check(value, expires, block);
                    localHits++;
                }
                else
                    cache.Put(key, expires ? new Key(key.Id, block) : key);
                localSum += key.Id;
            }
        }
        Interlocked.Add(ref hits, localHits);
        Interlocked.Add(ref sum, localSum);
    }

    var threads = Enumerable.Range(0, workers).Select(i => new Thread(() => Replay(i))).ToArray();
    long start = Stopwatch.GetTimestamp();
    foreach (var thread in threads)
        thread.Start();
    foreach (var thread in threads)
        thread.Join();
    cache.CleanUp();
    double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
    var policy = cache.Policy.Eviction;
    var residents = policy.Coldest(Budget);
    // A snapshot hides expired entries immediately. Physical cleanup is
    // bounded per pass. Finish it with no producers and the clock frozen.
    int extraDrains = 0;
    while (expires && residents.Count < cache.EstimatedCount && extraDrains < Budget / 64)
    {
        cache.CleanUp();
        extraDrains++;
    }
    var stats = cache.Statistics;
    long misses = requests.Length - hits;
    long weight = residents.Sum(pair => (long)pair.Key.Weight);
    foreach (var pair in residents)
        pair.Key.Check(pair.Value, expires, Blocks - 1);
    if (
        residents.Count is <= 0 or >= Budget
        || residents.Count != cache.EstimatedCount
        || weight > Budget
        || weight != policy.WeightedSize
        || stats.Hits != hits
        || stats.Misses != misses
        || stats.MaintenanceFaults != 0
        || stats.WriteBufferBacklog != 0
        || (stats.ExpiredRemovals > 0) != expires
        || sum != checksum
    )
        throw new InvalidOperationException(
            $"Replay mismatch. Residents {residents.Count}/{cache.EstimatedCount}, weight {weight}/{policy.WeightedSize}, hits {hits}/{stats.Hits}, misses {misses}/{stats.Misses}, expired {stats.ExpiredRemovals}, faults {stats.MaintenanceFaults}, backlog {stats.WriteBufferBacklog}."
        );
    Console.WriteLine(
        $"{round},{hits},{misses},{sum},{residents.Count},{weight},{stats.DroppedReadEvents},{stats.ExpiredRemovals},{elapsed:F0},{extraDrains}"
    );
}

sealed class BlockClock : TimeProvider
{
    private long _block = -1;
    public override long TimestampFrequency => 1;

    public override long GetTimestamp() => Volatile.Read(ref _block);

    public void Advance() => Interlocked.Increment(ref _block);
}

sealed class Key(int id, int written = -1)
{
    public int Id => id;
    private int Written => written;

    public override int GetHashCode() => id;

    public int Weight =>
        (unchecked((uint)id * 0x9E3779B9u) >> 28) switch
        {
            0 => 0,
            <= 12 => 1,
            <= 14 => 4,
            _ => 12,
        };

    public void Check(Key value, bool expires, int block)
    {
        if (
            expires
                ? value.Id != Id || (uint)(block - value.Written) >= 4
                : !ReferenceEquals(value, this)
        )
            throw new InvalidOperationException("Wrong or stale value.");
    }
}
