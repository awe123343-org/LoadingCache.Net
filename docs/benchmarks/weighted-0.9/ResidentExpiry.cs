using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int size = int.Parse(args[0], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
bool system = args is [_, _, _, "system"];
if (!system && args.Length != 3)
    throw new ArgumentException("Expected size, workload, rounds and optional system.");
const int Operations = 1 << 20;
if (!GCSettings.IsServerGC || size <= 0 || Operations % size != 0)
    throw new ArgumentException("Use Server GC and a power-of-two resident count.");
int mode = args[1] switch
{
    "renew" => 0,
    "edit" => 1,
    "read" => 2,
    "set" => 3,
    "explicit" => 4,
    "read-2s" when !system => 5,
    "read-edit" => 6,
    _ => throw new ArgumentException("Unknown expiry workload or clock."),
};
bool read = mode is 2 or 5 or 6;
long step = (mode == 5 ? 2L : 1L) * TimeSpan.TicksPerSecond;
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);
var keys = Enumerable.Range(0, size).Select(i => new Key(i)).ToArray();
var first = Enumerable.Range(size, size).Select(i => new Key(i)).ToArray();
var second = Enumerable.Range(2 * size, size).Select(i => new Key(i)).ToArray();
var clock = new Clock();
var shortTime = TimeSpan.FromSeconds(10);
var longTime = TimeSpan.FromSeconds(20);
var expiry = new Rules(shortTime);
Console.WriteLine("round,ns,allocated,count,hits,finalSeconds,earlyCount,maxEarlyUs");
for (int round = 0; round < rounds; round++)
{
    clock.Now = 0;
    using var cache = CacheBuilder
        .Create<Key, Key>(size)
        .TimeProvider(system ? TimeProvider.System : clock)
        .ExpireAfter(expiry)
        .RecordStatistics()
        .Build();
    var view = cache.Policy.VariableExpiration!;
    foreach (var key in keys)
        cache.Put(key, key);
    cache.CleanUp();
    var expected = keys;
    long lastSweep = 0;
    long bytes = GC.GetTotalAllocatedBytes(true);
    long start = Stopwatch.GetTimestamp();
    for (int pass = 0; pass < Operations / size; pass++)
    {
        if (system)
            lastSweep = Stopwatch.GetTimestamp();
        else
            clock.Now += step;
        expiry.Next = mode is 1 or 3 or 4 or 6 && pass % 2 == 0 ? longTime : shortTime;
        if (read)
        {
            foreach (var key in keys)
                if (!cache.TryGet(key, out var value) || !ReferenceEquals(key, value))
                    throw new InvalidOperationException("Read missed a live resident.");
        }
        else if (mode == 3)
        {
            foreach (var key in keys)
                if (!view.SetExpiresAfter(key, expiry.Next))
                    throw new InvalidOperationException("No such resident.");
        }
        else
        {
            expected = pass % 2 == 0 ? first : second;
            for (int i = 0; i < size; i++)
                if (mode == 4)
                    cache.Put(keys[i], expected[i], expiry.Next);
                else
                    cache.Put(keys[i], expected[i]);
        }
    }
    cache.CleanUp();
    double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / Operations;
    double allocated = (double)(GC.GetTotalAllocatedBytes(true) - bytes) / Operations;
    foreach (var key in keys)
    {
        var remaining = view.GetExpiresAfter(key);
        // The last renewal must have happened during the last sweep.
        // Round the elapsed bound outwards by one TimeSpan tick.
        var minimum = system
            ? expiry.Next - Stopwatch.GetElapsedTime(lastSweep) - TimeSpan.FromTicks(1)
            : expiry.Next;
        if (
            remaining is null
            || remaining <= TimeSpan.Zero
            || remaining < minimum
            || remaining > expiry.Next
            || !cache.Policy.TryGetQuietly(key, out var value)
            || !ReferenceEquals(expected[key.Id], value)
        )
            throw new InvalidOperationException($"Stale deadline {key.Id} {remaining}.");
    }
    var stats = cache.Statistics;
    if (
        stats.MaintenanceFaults != 0
        || stats.WriteBufferBacklog != 0
        || stats.Misses != 0
        || stats.Hits != (read ? Operations : 0)
        || cache.EstimatedCount != size
    )
        throw new InvalidOperationException("Accounting mismatch.");
    Console.WriteLine(
        $"{round},{ns:F3},{allocated:F3},{cache.EstimatedCount},{stats.Hits},{expiry.Next.TotalSeconds},0,0"
    );
    if (system)
        continue;
    clock.Now += expiry.Next.Ticks;
    cache.CleanUp();
    foreach (var key in keys)
        if (cache.Policy.TryGetQuietly(key, out _))
            throw new InvalidOperationException("Deadline was lost.");
}

sealed class Key(int id)
{
    public int Id { get; } = id;

    public override int GetHashCode() => Id;
}

sealed class Clock : TimeProvider
{
    public long Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Volatile.Read(ref Now);
}

sealed class Rules(TimeSpan initial) : IExpiry<Key, Key>
{
    public TimeSpan Next { get; set; }

    public TimeSpan ExpireAfterCreate(Key key, Key value, TimeSpan currentDuration) => initial;

    public TimeSpan ExpireAfterUpdate(Key key, Key value, TimeSpan currentDuration) => Next;

    public TimeSpan ExpireAfterRead(Key key, Key value, TimeSpan currentDuration) => Next;
}
