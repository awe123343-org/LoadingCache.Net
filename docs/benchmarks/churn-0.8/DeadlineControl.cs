using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

if (!GCSettings.IsServerGC)
    throw new InvalidOperationException("Server GC required.");
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
bool access = args[0] switch
{
    "ttl" => false,
    "tti" => true,
    _ => throw new ArgumentException("Choose ttl or tti."),
};
int size = int.Parse(args[1], CultureInfo.InvariantCulture);
bool shorten = args[2] == "shorten";
bool prompt = shorten || args[2] == "prompt";
string mode = prompt ? "edit" : args[2];
int rounds = int.Parse(args[3], CultureInfo.InvariantCulture);
if (size < 1 || rounds < 1)
    throw new ArgumentException("Positive sizes required.");
int keep = mode switch
{
    "half" => size / 2,
    "last" => size - 1,
    "all" or "edit" => 0,
    _ => throw new ArgumentException("Choose all, half, last, edit, prompt or shorten."),
};
bool ShouldRetain(int index) => mode == "half" ? index % 2 == 1 : index < keep;
var clock = new ProbeClock();
var keys = new object[size];
for (int i = 0; i < size; i++)
    keys[i] = new object();
var longDuration = shorten ? TimeSpan.FromDays(30) : TimeSpan.FromSeconds(12);
var shortDuration = TimeSpan.FromSeconds(2);
long ticks = longDuration.Ticks;
var builder = CacheBuilder.Create<object, object>(size).TimeProvider(clock).RecordStatistics();
if (access)
    builder.ExpireAfterAccess(longDuration);
else
    builder.ExpireAfterWrite(longDuration);
if (prompt)
    builder.EnableExpirationScheduler();
using var cache = builder.Build();
var policy = access ? cache.Policy.ExpireAfterAccess! : cache.Policy.ExpireAfterWrite!;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription},ServerGC={GCSettings.IsServerGC}"
);
Console.WriteLine(
    "round,edits,nsPerEdit,bytesPerEdit,firstNs,remaining,passes,drainNs,evictions,prepNs,totalNs"
);
for (int round = 0; round < rounds; round++)
{
    if (round == 0 || mode != "edit")
    {
        policy.SetDuration(longDuration);
        for (int i = 0; i < size; i++)
        {
            clock.Now += 10;
            cache.Put(keys[i], keys[i]);
        }
        cache.CleanUp();
        if (cache.EstimatedCount != size || cache.Statistics.Evictions != 0)
            throw new InvalidOperationException("Incorrect population.");
    }

    if (mode == "edit")
    {
        int edits = 0;
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        TimeSpan elapsed;
        do
        {
            if (shorten)
            {
                for (int i = 0; i < 64; i++)
                {
                    ticks -= TimeSpan.TicksPerMillisecond;
                    policy.SetDuration(TimeSpan.FromTicks(ticks));
                }
            }
            else
            {
                for (int i = 0; i < 32; i++)
                {
                    policy.SetDuration(shortDuration);
                    policy.SetDuration(longDuration);
                }
            }
            edits += 64;
            elapsed = Stopwatch.GetElapsedTime(start);
        } while (elapsed.TotalMilliseconds < 60);
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        if (
            cache.EstimatedCount != size
            || policy.Duration.Ticks != ticks
            || cache.Statistics.ExpiredRemovals != 0
        )
            throw new InvalidOperationException("Edit changed the population.");
        Console.WriteLine(
            $"{round},{edits},{elapsed.TotalNanoseconds / edits:F3},{(double)bytes / edits:F3},0,{size},0,0,0,,"
        );
        continue;
    }

    clock.Now += TimeSpan.FromSeconds(4).Ticks;
    long renewed = Stopwatch.GetTimestamp();
    if (keep != 0)
    {
        for (int i = 0; i < size; i++)
        {
            if (!ShouldRetain(i))
                continue;
            if (access)
            {
                if (!cache.TryGet(keys[i], out var current) || !ReferenceEquals(current, keys[i]))
                    throw new InvalidOperationException("Unexpected miss.");
            }
            else
                cache.Put(keys[i], keys[i]);
        }
        cache.CleanUp();
    }

    long prior = cache.Statistics.ExpiredRemovals;
    long allocated = GC.GetAllocatedBytesForCurrentThread();
    long before = Stopwatch.GetTimestamp();
    policy.SetDuration(shortDuration);
    long set = Stopwatch.GetTimestamp();
    long bytesUsed = GC.GetAllocatedBytesForCurrentThread() - allocated;
    cache.CleanUp();
    long first = Stopwatch.GetTimestamp();
    long remaining = cache.EstimatedCount;
    int passes = 1;
    while (cache.EstimatedCount > keep && passes <= size + 10)
    {
        cache.CleanUp();
        passes++;
    }
    long drained = Stopwatch.GetTimestamp();
    long expired = cache.Statistics.ExpiredRemovals - prior;
    if (
        cache.EstimatedCount != keep
        || expired != size - keep
        || cache.Statistics.MaintenanceFaults != 0
    )
        throw new InvalidOperationException(
            $"Unexpected result {cache.EstimatedCount}, {expired}, {passes}."
        );
    policy.SetDuration(longDuration);
    for (int i = 0; i < size; i++)
    {
        bool hit = cache.Policy.TryGetQuietly(keys[i], out var current);
        if (hit != ShouldRetain(i) || (hit && !ReferenceEquals(current, keys[i])))
            throw new InvalidOperationException("Expired or missed the wrong identity.");
    }
    Console.WriteLine(
        $"{round},1,{Stopwatch.GetElapsedTime(before, set).TotalNanoseconds:F3},{bytesUsed},{Stopwatch.GetElapsedTime(set, first).TotalNanoseconds:F3},{remaining},{passes},{Stopwatch.GetElapsedTime(set, drained).TotalNanoseconds:F3},{expired},{Stopwatch.GetElapsedTime(renewed, before).TotalNanoseconds:F3},{Stopwatch.GetElapsedTime(renewed, drained).TotalNanoseconds:F3}"
    );
    cache.Clear();
}

sealed class ProbeClock : TimeProvider
{
    public long Now;

    public override long GetTimestamp() => Now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}
