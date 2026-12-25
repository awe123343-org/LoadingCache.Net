using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

if (!GCSettings.IsServerGC)
    throw new InvalidOperationException("Server GC required.");
Console.Error.WriteLine(RuntimeInformation.FrameworkDescription);
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int size = 65_536;
const int batch = 64;
const int edits = 40;
if (args is not ([_] or [_, "prompt"]))
    throw new ArgumentException("Usage: writers [prompt]", nameof(args));
int workers = int.Parse(args[0], CultureInfo.InvariantCulture);
if (workers < 1 || workers > size / batch)
    throw new ArgumentException("Choose 1 to 1024 writers.", nameof(args));
var longer = TimeSpan.FromMinutes(2);
var shorter = TimeSpan.FromMinutes(1);
var builder = CacheBuilder
    .Create<object, object>(size)
    .RecordStatistics()
    .ExpireAfterWrite(longer)
    .ExpireAfterAccess(longer);
if (args.Length == 2)
    builder.EnableExpirationScheduler();
using var cache = builder.Build();
var write = cache.Policy.ExpireAfterWrite!;
var access = cache.Policy.ExpireAfterAccess!;
var keys = new object[size];
var values = new object[size];
for (int i = 0; i < size; i++)
{
    keys[i] = new object();
    values[i] = new object();
    cache.Put(keys[i], keys[i]);
}
cache.CleanUp();
Console.WriteLine(
    "pair,edit,writers,puts,workerNs,slowBatches,maxBatchNs,edits,p50SetNs,p95SetNs,lateStarts"
);
var totals = new long[workers];
for (int pair = 0; pair < 5; pair++)
{
    for (int arm = 0; arm < 2; arm++)
    {
        bool edit = (pair + arm) % 2 == 0;
        long start = 0;
        using var ready = new CountdownEvent(workers);
        using var go = new ManualResetEventSlim();
        var threads = new Thread[workers];
        var stats = new (long Puts, long End, int Slow, long Max)[workers];
        for (int w = 0; w < workers; w++)
        {
            int id = w;
            threads[w] = new Thread(() =>
            {
                int offset = id * batch;
                int slow = 0;
                long count = 0,
                    longest = 0;
                ready.Signal();
                go.Wait();
                long last = Stopwatch.GetTimestamp();
                do
                {
                    var source = ((totals[id] + count) & 1) == 0 ? values : keys;
                    for (int i = offset; i < offset + batch; i++)
                        cache.Put(keys[i], source[i]);
                    long current = Stopwatch.GetTimestamp();
                    longest = Math.Max(longest, current - last);
                    if (current - last >= Stopwatch.Frequency / 1000)
                        slow++;
                    last = current;
                    count++;
                } while (last - start < Stopwatch.Frequency);
                totals[id] += count;
                stats[id] = (count * batch, last, slow, longest);
            });
            threads[w].Start();
        }
        var elapsed = new long[edits];
        int late = 0;
        ready.Wait();
        start = Stopwatch.GetTimestamp();
        go.Set();
        for (int i = 0; i < edits; i++)
        {
            long due = start + (2 * i + 1) * Stopwatch.Frequency / (2 * edits);
            long wait;
            while ((wait = due - Stopwatch.GetTimestamp()) > 0)
                Thread.Sleep((int)Math.Ceiling(wait * 1000.0 / Stopwatch.Frequency));
            long before = Stopwatch.GetTimestamp();
            if (before - start >= Stopwatch.Frequency)
                late++;
            if (edit)
                ((i & 1) == 0 ? write : access).SetDuration((i & 2) == 0 ? shorter : longer);
            elapsed[i] = Stopwatch.GetTimestamp() - before;
        }
        foreach (var thread in threads)
            thread.Join();
        cache.CleanUp();
        if (cache.EstimatedCount != size || write.Duration != longer || access.Duration != longer)
            throw new InvalidOperationException("Incorrect population or final duration.");
        for (int i = 0; i < size; i++)
        {
            var expected =
                i / batch < workers && (totals[i / batch] & 1) == 1 ? values[i] : keys[i];
            if (
                !cache.Policy.TryGetQuietly(keys[i], out var value)
                || !ReferenceEquals(value, expected)
            )
                throw new InvalidOperationException("Lost a write.");
        }
        Array.Sort(elapsed);
        static double Ns(long ticks) => ticks * 1e9 / Stopwatch.Frequency;
        Console.WriteLine(
            $"{pair},{(edit ? 1 : 0)},{workers},{stats.Sum(x => x.Puts)},{Ns(stats.Max(x => x.End) - start):F0},{stats.Sum(x => x.Slow)},{Ns(stats.Max(x => x.Max)):F0},{(edit ? edits : 0)},{(edit ? Ns(elapsed[19]) : 0):F0},{(edit ? Ns(elapsed[37]) : 0):F0},{late}"
        );
    }
}
