using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
Console.WriteLine("kind,mode,n,round,ns,bytes,cpu");
int size = int.Parse(args[0], CultureInfo.InvariantCulture);
int count = int.Parse(args[1], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
if (size <= 0 || count <= 0 || rounds <= 0 || count % (size * 2L) != 0)
    throw new ArgumentException("Each round must end on the original values.");
var first = Enumerable.Range(0, size).Select(id => new Item(id)).ToArray();
var second = Enumerable.Range(0, size).Select(id => new Item(~id)).ToArray();
using var proc = Process.GetCurrentProcess();
foreach (var kind in args[3].Split(','))
{
    var builder = CacheBuilder
        .CreateWeighted<Item, Item>(2 * size, size, static (_, _) => 2)
        .RecordStatistics();
    if (kind is not ("plain" or "ttl" or "tti" or "combined"))
        throw new ArgumentException("Unknown expiration policy.");
    if (kind is "ttl" or "combined")
        builder.ExpireAfterWrite(TimeSpan.FromHours(1));
    if (kind is "tti" or "combined")
        builder.ExpireAfterAccess(TimeSpan.FromHours(1));
    await using var c = builder.BuildAsyncLoading(static (k, _) => Task.FromResult(k));
    foreach (var k in first)
        c.Put(k, k);
    c.CleanUp();
    foreach (var mode in args[4].Split(','))
    {
        if (mode is not ("write" or "read" or "both"))
            throw new ArgumentException("Expected write, read or both.");
        for (int r = 0; r < rounds; r++)
        {
            long before = GC.GetTotalAllocatedBytes(true);
            var cpu = proc.TotalProcessorTime;
            long time = Stopwatch.GetTimestamp();
            for (int rep = 0; rep < count / size; rep++)
            {
                var values = (rep & 1) == 0 ? second : first;
                if (mode != "read")
                    for (int i = 0; i < size; i++)
                        c.Put(first[i], values[i]);
                if (mode != "write")
                    for (int i = 0; i < size; i++)
                        if (
                            !c.TryGet(first[i], out var v)
                            || !ReferenceEquals(v, mode == "read" ? first[i] : values[i])
                        )
                            throw new InvalidOperationException("inconsistent");
            }
            c.CleanUp();
            double elapsed = Stopwatch.GetElapsedTime(time).TotalNanoseconds;
            double spent = (proc.TotalProcessorTime - cpu).TotalNanoseconds;
            long alloc = GC.GetTotalAllocatedBytes(true) - before;
            if (
                c.EstimatedCount != size
                || !c.TryGetTask(first[0], out var task)
                || !ReferenceEquals(task.Result, first[0])
            )
                throw new InvalidOperationException("bad task");
            Console.WriteLine(
                $"{kind},{mode},{size},{r},{elapsed / count:F3},{(double)alloc / count:F3},{spent / count:F3}"
            );
        }
    }
}

sealed class Item(int id)
{
    public override int GetHashCode() => id;
}
