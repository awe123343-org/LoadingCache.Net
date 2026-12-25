using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

if (!GCSettings.IsServerGC)
    throw new InvalidOperationException("Server GC required.");
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
bool access = args[0] switch
{
    "ttl" => false,
    "tti" => true,
    _ => throw new ArgumentException("Choose ttl or tti."),
};
int residents = int.Parse(args[1], CultureInfo.InvariantCulture);
var shorter = TimeSpan.FromMinutes(1);
var longer = TimeSpan.FromMinutes(2);
var clock = new ManualClock();
var builder = CacheBuilder.Create<object, object>(65536).TimeProvider(clock).RecordStatistics();
if (access)
    builder.ExpireAfterAccess(longer);
else
    builder.ExpireAfterWrite(longer);
using var cache = builder.Build();
var policy = access ? cache.Policy.ExpireAfterAccess! : cache.Policy.ExpireAfterWrite!;
object[] keys = new object[residents];
for (int i = 0; i < residents; i++)
{
    var key = keys[i] = new object();
    cache.Put(key, key);
}
cache.CleanUp();

Console.WriteLine("round,warmup,change,calls,ns,bytes");
for (int round = 0; round < 17; round++)
{
    for (int phase = 0; phase < 2; phase++)
    {
        bool change = (round + phase) % 2 == 0;
        int calls = 0;
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();
        TimeSpan elapsed;
        do
        {
            if (change)
                policy.SetDuration(shorter);
            cache.CleanUp();
            if (change)
                policy.SetDuration(longer);
            cache.CleanUp();
            calls += 2;
            elapsed = Stopwatch.GetElapsedTime(start);
        } while (elapsed.TotalMilliseconds < 100);
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        if (
            cache.EstimatedCount != residents
            || policy.Duration != longer
            || cache.Statistics.Evictions != 0
            || cache.Statistics.ExpiredRemovals != 0
            || cache.Statistics.MaintenanceBacklog != 0
            || cache.Statistics.MaintenanceFaults != 0
        )
            throw new InvalidOperationException("Unexpected state after duration changes.");
        Console.WriteLine(
            $"{round},{round < 8},{change},{calls},{elapsed.TotalNanoseconds / calls:F5},{(double)allocated / calls:F5}"
        );
    }
}

clock.Advance(TimeSpan.FromSeconds(90));
cache.CleanUp();
foreach (object key in keys)
    if (!cache.Policy.TryGetQuietly(key, out var value) || !ReferenceEquals(value, key))
        throw new InvalidOperationException("Expired before the new deadline.");
policy.SetDuration(shorter);
cache.CleanUp();
foreach (object key in keys)
    if (cache.TryGet(key, out _))
        throw new InvalidOperationException("Visible past the shortened deadline.");
cache.CleanUp();
if (
    cache.EstimatedCount != 0
    || cache.Statistics.Evictions != 0
    || cache.Statistics.ExpiredRemovals != residents
)
    throw new InvalidOperationException("Expiration count mismatch.");

sealed class ManualClock : TimeProvider
{
    private long _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _now);

    public void Advance(TimeSpan duration) => Interlocked.Add(ref _now, duration.Ticks);
}
