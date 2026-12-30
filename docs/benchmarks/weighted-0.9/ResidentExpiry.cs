using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int size = int.Parse(args[0], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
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
    _ => throw new ArgumentException("Expected renew, edit, read, set or explicit."),
};
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);
var keys = Enumerable.Range(0, size).Select(i => new Key(i)).ToArray();
var first = Enumerable.Range(size, size).Select(i => new Key(i)).ToArray();
var second = Enumerable.Range(2 * size, size).Select(i => new Key(i)).ToArray();
var clock = new Clock();
var shortTime = TimeSpan.FromSeconds(10);
var longTime = TimeSpan.FromSeconds(20);
var expiry = new Rules(shortTime);
Console.WriteLine("round,ns,allocated,count,hits,finalSeconds");
for (int round = 0; round < rounds; round++)
{
    clock.Now = 0;
    using var cache = CacheBuilder
        .Create<Key, Key>(size)
        .TimeProvider(clock)
        .ExpireAfter(expiry)
        .RecordStatistics()
        .Build();
    var view = cache.Policy.VariableExpiration!;
    foreach (var key in keys)
        cache.Put(key, key);
    cache.CleanUp();
    var expected = keys;
    long bytes = GC.GetTotalAllocatedBytes(true);
    long start = Stopwatch.GetTimestamp();
    for (int pass = 0; pass < Operations / size; pass++)
    {
        clock.Now += TimeSpan.TicksPerSecond;
        expiry.Next = mode is 1 or 3 or 4 && pass % 2 == 0 ? longTime : shortTime;
        if (mode == 2)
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
        if (
            view.GetExpiresAfter(key) != expiry.Next
            || !cache.Policy.TryGetQuietly(key, out var value)
            || !ReferenceEquals(expected[key.Id], value)
        )
            throw new InvalidOperationException(
                $"Stale deadline {key.Id} {view.GetExpiresAfter(key)}."
            );
    var stats = cache.Statistics;
    if (
        stats.MaintenanceFaults != 0
        || stats.WriteBufferBacklog != 0
        || stats.Misses != 0
        || stats.Hits != (mode == 2 ? Operations : 0)
        || cache.EstimatedCount != size
    )
        throw new InvalidOperationException("Accounting mismatch.");
    Console.WriteLine(
        $"{round},{ns:F3},{allocated:F3},{cache.EstimatedCount},{stats.Hits},{expiry.Next.TotalSeconds}"
    );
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
