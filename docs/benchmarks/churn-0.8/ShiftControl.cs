using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

if (!GCSettings.IsServerGC)
    throw new InvalidOperationException("Server GC required.");
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);

const int Size = 65536;
const int Workers = 10;
var ids = File.ReadLines(args[0]).Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
if (ids.Length != 16 * Size)
    throw new ArgumentException("Expected 16 blocks of 65,536 requests.");
var pool = new Key?[ids.Max() + 1];

// Use first-occurrence IDs and the same checksum as the original trace probes.
int next = 0;
var requests = ids.Select(i => pool[i] ??= new Key(next++)).ToArray();
long checksum = requests.Sum(key => (long)key.Id);
Console.WriteLine("round,hits,misses,checksum,residents,drops");
for (int round = 0; round < 11; ++round)
{
    var builder = args[1] switch
    {
        "ttl" => CacheBuilder.Create<Key, Key>(Size).ExpireAfterWrite(TimeSpan.FromHours(1)),
        "tti" => CacheBuilder.Create<Key, Key>(Size).ExpireAfterAccess(TimeSpan.FromHours(1)),
        "weight" => CacheBuilder.CreateWeighted<Key, Key>(2 * Size, 2 * Size, static (_, _) => 2),
        _ => throw new ArgumentException("Choose ttl, tti or weight."),
    };
    using var cache = builder.RecordStatistics().Build();
    using var barrier = new Barrier(Workers);
    long hits = 0;
    long sum = 0;
    var threads = Enumerable
        .Range(0, Workers)
        .Select(worker => new Thread(() =>
        {
            long successes = 0;
            long localSum = 0;
            for (int start = 0; start < requests.Length; start += Size)
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Missing worker.");
                int end = start + Size * (worker + 1) / Workers;
                for (int i = start + Size * worker / Workers; i < end; i++)
                {
                    var key = requests[i];
                    if (cache.TryGet(key, out var value))
                    {
                        if (!ReferenceEquals(key, value))
                            throw new InvalidOperationException("Wrong value.");
                        successes++;
                    }
                    else
                        cache.Put(key, key);
                    localSum += key.Id;
                }
            }
            Interlocked.Add(ref hits, successes);
            Interlocked.Add(ref sum, localSum);
        }))
        .ToArray();
    foreach (var thread in threads)
        thread.Start();
    foreach (var thread in threads)
        thread.Join();
    cache.CleanUp();
    var stats = cache.Statistics;
    long count = cache.EstimatedCount;
    long misses = requests.Length - hits;
    if (
        count is <= 0 or > Size
        || cache.Policy.Eviction!.WeightedSize != count * (args[1] == "weight" ? 2 : 1)
        || stats.Hits != hits
        || stats.Misses != misses
        || stats.MaintenanceFaults != 0
        || stats.WriteBufferBacklog != 0
        || stats.ExpiredRemovals != 0
        || sum != checksum
    )
        throw new InvalidOperationException("Replay mismatch.");
    Console.WriteLine($"{round},{hits},{misses},{sum},{count},{stats.DroppedReadEvents}");
}

sealed class Key(int id)
{
    internal readonly int Id = id;

    public override int GetHashCode() => Id;
}
