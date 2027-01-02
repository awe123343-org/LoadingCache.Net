using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Process control for RecoveryCycles. No cache, policy, expiry, or notifications.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 4)
    throw new ArgumentException("Use capacity workers cycles idleMs.");
int Number(int i) => int.Parse(args[i], CultureInfo.InvariantCulture);
int n = Number(0),
    workers = Number(1),
    cycles = Number(2),
    idle = Number(3);
if (n < 4096 || n % 1024 != 0 || workers is < 1 or > 128 || cycles < 1 || idle < 0)
    throw new ArgumentOutOfRangeException(nameof(args));
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} ServerGC={GCSettings.IsServerGC} processors={Environment.ProcessorCount}"
);
var values = new Wrapper?[n];
var totals = new long[workers];
using var rendezvous = new Barrier(workers + 1);
var writers = Enumerable
    .Range(0, workers)
    .Select(w => new Thread(() =>
    {
        int from = (int)((long)w * 3 * n / workers),
            to = (int)((w + 1L) * 3 * n / workers);
        for (int i = 0; i < cycles; i++)
        {
            rendezvous.SignalAndWait();
            totals[w] = Fill(from, to);
            rendezvous.SignalAndWait();
        }
    })
    {
        IsBackground = true,
    })
    .ToArray();
foreach (var writer in writers)
    writer.Start();
Console.WriteLine(
    "cycle,count,ops,wallMs,pauseMs,bytes,fullGC,available,heap,committed,fragmented,limit,current,peak"
);
for (int i = 0; i < cycles; i++)
{
    var now = Stopwatch.GetTimestamp();
    var pause = GC.GetTotalPauseDuration();
    int full = GC.CollectionCount(2);
    rendezvous.SignalAndWait();
    rendezvous.SignalAndWait();
    Task.Delay(idle).GetAwaiter().GetResult();
    long allocatedHere = Fill(0, n / 2);
    if ((i & 1) == 0)
    {
        Array.Clear(values, n / 64, n - n / 64);
        Task.Delay(idle).GetAwaiter().GetResult();
    }
    int count = values.Count(v => v != null);
    if (count != ((i & 1) == 0 ? n / 64 : n))
        throw new InvalidOperationException("Resident count mismatch.");
    Array.Clear(values);
    Task.Delay(idle).GetAwaiter().GetResult();
    long writes = 7L * n / 2;
    double allocated = (allocatedHere + totals.Sum()) / (double)writes;
    if (allocated < 936 || allocated >= 938)
        throw new InvalidOperationException($"Unexpected size {allocated} B/put.");
    var data = GC.GetGCMemoryInfo();
    Console.WriteLine(
        $"{i},{count},{writes},{Stopwatch.GetElapsedTime(now).TotalMilliseconds:F1},{(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:F1},{allocated:F3},{GC.CollectionCount(2) - full},{data.TotalAvailableMemoryBytes},{data.HeapSizeBytes},{data.TotalCommittedBytes},{data.FragmentedBytes},{Memory("max")},{Memory("current")},{Memory("peak")}"
    );
}
foreach (var writer in writers)
    writer.Join();
[MethodImpl(MethodImplOptions.NoInlining)]
long Fill(int from, int to)
{
    long start = GC.GetAllocatedBytesForCurrentThread();
    for (int i = from; i < to; i++)
    {
        var bytes = new byte[768];
        BitConverter.TryWriteBytes(bytes, i);
        bytes[^1] = 1;
        Volatile.Write(ref values[i % n], new Wrapper(bytes));
    }
    return GC.GetAllocatedBytesForCurrentThread() - start;
}
static long Memory(string name)
{
    var path = Path.Join("/sys/fs/cgroup", "memory." + name);
    return File.Exists(path) && long.TryParse(File.ReadAllText(path), out long n) ? n : -1;
}

sealed class Wrapper(byte[] bytes)
{
    public readonly byte[] Value = bytes;
    public Body Padding { get; }
}

[InlineArray(15)]
struct Body
{
    private long _first;
}
