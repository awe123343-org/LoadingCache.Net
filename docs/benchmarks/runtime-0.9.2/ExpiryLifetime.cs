using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// Charge an editing burst for extra work at the old and final deadlines.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int size = int.Parse(args[0], CultureInfo.InvariantCulture);
string operation = args[1];
int rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
if (!GCSettings.IsServerGC || size != 65_536 || operation is not ("set" or "put"))
    throw new ArgumentException("Expected 65536, set or put, and rounds on Server GC.");

var keys = Enumerable.Range(0, size).Select(i => new Key(i)).ToArray();
var replacements = Enumerable.Range(0, size).Select(i => new Key(i + size)).ToArray();
var clock = new Clock();
var rule = new Rules();
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);
Console.WriteLine("round,case,updates,editNs,alloc,earlyNs,dueNs,totalNs,turns");
for (int round = 0; round < rounds; round++)
{
    // The negative case extends on the last pass.
    foreach (int updates in new[] { 1, 2, 3, 4, 16, -4 })
    {
        clock.Now = 0;
        using var cache = CacheBuilder
            .Create<Key, Key>(size)
            .TimeProvider(clock)
            .ExpireAfter(rule)
            .RecordStatistics()
            .Build();
        var view = cache.Policy.VariableExpiration!;
        foreach (var key in keys)
            cache.Put(key, key);
        cache.CleanUp();

        long baseline = GC.GetTotalAllocatedBytes(true);
        long start = Stopwatch.GetTimestamp();
        for (int j = 1; j <= Math.Abs(updates); j++)
        {
            rule.Duration = TimeSpan.FromSeconds(j == -updates ? 160 : 128 - 4 * j);
            for (int i = 0; i < size; i++)
            {
                if (operation == "put")
                    cache.Put(keys[i], replacements[i], rule.Duration);
                else if (!view.SetExpiresAfter(keys[i], rule.Duration))
                    throw new InvalidOperationException("No such resident.");
            }
        }
        cache.CleanUp();
        long changed = Stopwatch.GetTimestamp();
        double bytes =
            (double)(GC.GetTotalAllocatedBytes(true) - baseline) / Math.Abs(updates) / size;

        // Visit every finite slot before the final deadline, allowing for
        // both a cascade and a recheck at 128 visits per cleanup.
        clock.Now = rule.Duration.Ticks - TimeSpan.TicksPerMillisecond;
        long before = Stopwatch.GetTimestamp();
        for (int i = 0; i < 2 * size / 128 + 1; i++)
            cache.CleanUp();
        long middle = Stopwatch.GetTimestamp();
        if (cache.EstimatedCount != size)
            throw new InvalidOperationException("Early removal.");
        var expected = operation == "put" ? replacements : keys;
        foreach (var key in keys)
        {
            if (
                view.GetExpiresAfter(key) != TimeSpan.FromMilliseconds(1)
                || !cache.Policy.TryGetQuietly(key, out var value)
                || !ReferenceEquals(value, expected[key.Id])
            )
                throw new InvalidOperationException("Wrong deadline or publication.");
        }

        clock.Now = rule.Duration.Ticks;
        long due = Stopwatch.GetTimestamp();
        int turns = 0;
        do
        {
            cache.CleanUp();
            if (++turns > 4 * size / 128)
                throw new InvalidOperationException("Deadline was lost.");
        } while (cache.EstimatedCount != 0);
        long end = Stopwatch.GetTimestamp();
        var stats = cache.Statistics;
        if (stats.MaintenanceFaults != 0 || stats.WriteBufferBacklog != 0)
            throw new InvalidOperationException("Maintenance did not settle.");

        double edit = Stopwatch.GetElapsedTime(start, changed).TotalNanoseconds / size;
        double early = Stopwatch.GetElapsedTime(before, middle).TotalNanoseconds / size;
        double expiry = Stopwatch.GetElapsedTime(due, end).TotalNanoseconds / size;
        Console.WriteLine(
            $"{round},{operation},{updates},{edit / Math.Abs(updates):F2},{bytes:F2},{early:F2},{expiry:F2},{edit + early + expiry:F2},{turns}"
        );
    }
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

sealed class Rules : IExpiry<Key, Key>
{
    public TimeSpan Duration { get; set; }

    public TimeSpan ExpireAfterCreate(Key key, Key value, TimeSpan currentDuration) =>
        TimeSpan.FromSeconds(128);

    public TimeSpan ExpireAfterRead(Key key, Key value, TimeSpan currentDuration) =>
        throw new InvalidOperationException("Unexpected read callback.");

    public TimeSpan ExpireAfterUpdate(Key key, Key value, TimeSpan currentDuration) =>
        throw new InvalidOperationException(
            "An explicit duration must bypass the update callback."
        );
}
