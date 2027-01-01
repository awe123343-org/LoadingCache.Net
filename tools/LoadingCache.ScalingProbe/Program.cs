using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace LoadingCache.ScalingProbe;

// One case per process. Keep validation, input creation and serialization out
// of both timings. The second time includes the final public CleanUp call.
internal static class Program
{
    private const string Usage =
        "Usage: nested keys warmups runs fanout warm|cold on|off OR "
        + "stream-get|stream-put capacity warmups runs workers additions [readsPerAddition [ttl|tti|weight|weight-ttl|eviction] [shared]] OR "
        + "shift warmups runs processIndex OR "
        + "await-miss|task-miss cycles warmups runs on|off OR "
        + "count|observed residents warmups runs durationMs loadingcache|memorycache OR "
        + "count|dict|dict-ttl|dict-tti|dict-both|copy|observed|observed-ttl|get|async|task|quiet|refresh|put residents warmups runs durationMs";

    private static async Task Main(string[] args)
    {
        if (args is ["shift", _, _, _])
        {
            Shift(args, Number(args[1], 0, 100), Number(args[2], 1, 100), Number(args[3], 0, 1000));
            return;
        }
        if (args.Length < 5)
            throw new ArgumentException(Usage);
        string scenario = args[0];
        int size = Number(args[1], 1, 1 << 20);
        int warmups = Number(args[2], 0, 100);
        int runs = Number(args[3], 1, 100);
        var samples = new List<Sample>(warmups + runs);
        if (args is ["nested", _, _, _, _, "warm" or "cold", "on" or "off"])
        {
            int fanout = Number(args[4], 1, 16);
            Nested(size, warmups, runs, fanout, args[5] == "cold", args[6] == "on", samples);
        }
        else if (scenario is "stream-get" or "stream-put" && args.Length is >= 6 and <= 9)
        {
            int workers = Number(args[4], 1, 128);
            bool shared = args[^1] == "shared";
            int length = shared ? args.Length - 1 : args.Length;
            if (length > 8)
                throw new ArgumentException(Usage);
            Stream(
                size,
                warmups,
                runs,
                workers,
                Number(args[5], workers, 1 << 24),
                scenario == "stream-get",
                length >= 7 ? Number(args[6], 0, 1024) : null,
                length == 8 ? args[7] : null,
                shared,
                samples
            );
        }
        else if (args is ["await-miss" or "task-miss", _, _, _, "on" or "off"])
        {
            await CompletedMiss(
                    size,
                    warmups,
                    runs,
                    scenario == "task-miss",
                    args[4] == "on",
                    samples
                )
                .ConfigureAwait(false);
        }
        else if (
            args is ["observed" or "count", _, _, _, _, "loadingcache" or "memorycache"]
            && BitOperations.IsPow2(size)
        )
        {
            int ms = Number(args[4], 1, 10_000);
            if (args[5] == "loadingcache")
            {
                using var cache = CacheBuilder.Create<object, int>(size).Build();
                Observe(
                    new LoadingReader(cache),
                    scenario == "count",
                    size,
                    warmups,
                    runs,
                    ms,
                    samples
                );
            }
            else
            {
                using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = size });
                Observe(
                    new MemoryReader(cache),
                    scenario == "count",
                    size,
                    warmups,
                    runs,
                    ms,
                    samples
                );
            }
        }
        else if (args.Length == 5 && BitOperations.IsPow2(size))
        {
            await Resident(scenario, size, warmups, runs, Number(args[4], 1, 10_000), samples)
                .ConfigureAwait(false);
        }
        else
        {
            throw new ArgumentException(Usage);
        }

        Emit(args, scenario, size, warmups, runs, samples);
    }

    private static void Emit<T>(
        string[] args,
        string scenario,
        int size,
        int warmups,
        int runs,
        List<T> samples
    )
    {
        Console.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    scenario,
                    size,
                    warmups,
                    runs,
                    arguments = args,
                    runtime = RuntimeInformation.FrameworkDescription,
                    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    serverGc = System.Runtime.GCSettings.IsServerGC,
                    cacheSha256 = Hash(typeof(CacheBuilder).Assembly.Location),
                    probeSha256 = Hash(typeof(Program).Assembly.Location),
                    memoryCacheVersion = typeof(MemoryCache).Assembly.GetName().Version?.ToString(),
                    samples,
                }
            )
        );
    }

    private static int Number(string value, int minimum, int maximum) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
        && n >= minimum
        && n <= maximum
            ? n
            : throw new ArgumentException(Usage);

    private static string Hash(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Check(bool valid, string message)
    {
        if (!valid)
            throw new InvalidOperationException(message);
    }

    private sealed record Sample(
        bool Warmup,
        long Operations,
        long Checksum,
        double ForegroundMs,
        double InclusiveMs,
        long AllocatedBytes,
        double? ChildrenMs = null,
        int? BackendCalls = null,
        long? Hits = null,
        long? Misses = null,
        long? Evictions = null,
        long? DroppedReadEvents = null,
        long? LockContentions = null,
        double? GcPauseMs = null
    );

    private static double Milliseconds(long ticks) => 1000.0 * ticks / Stopwatch.Frequency;

    // Give each worker disjoint, preallocated keys. Track loads on the key itself
    // so the timed loop has no shared checksum or measurement counter.
    private sealed class StreamKey(int id)
    {
        internal readonly int Id = id;
        internal int Calls;

        public override int GetHashCode() => Id;
    }

    private static void Stream(
        int capacity,
        int warmups,
        int runs,
        int workers,
        int additions,
        bool load,
        int? readsPerAddition,
        string? feature,
        bool sharedReads,
        List<Sample> samples
    )
    {
        int reads = readsPerAddition.GetValueOrDefault();
        int calls = load ? additions : 0;
        long lookups = (long)reads * additions;
        bool weighted = feature is "weight" or "weight-ttl";
        if (sharedReads && (reads == 0 || capacity < 8 || !BitOperations.IsPow2(capacity)))
            throw new ArgumentException(Usage);
        var keys = new StreamKey[additions];
        for (int i = 0; i < additions; i++)
            keys[i] = new(i);
        for (int round = 0; round < warmups + runs; round++)
        {
            long callbacks = 0;
            var builder = weighted
                ? CacheBuilder.CreateWeighted<StreamKey, StreamKey>(
                    2L * capacity,
                    2 * capacity,
                    static (_, _) => 2
                )
                : CacheBuilder.Create<StreamKey, StreamKey>(capacity);
            switch (feature)
            {
                case "ttl" or "weight-ttl":
                    builder.ExpireAfterWrite(TimeSpan.FromHours(1));
                    break;
                case "tti":
                    builder.ExpireAfterAccess(TimeSpan.FromHours(1));
                    break;
                case "eviction":
                    builder.EvictionListener(_ => Interlocked.Increment(ref callbacks));
                    break;
                case null or "weight":
                    break;
                default:
                    throw new ArgumentException(Usage);
            }
            if (readsPerAddition.HasValue)
                builder.RecordStatistics();
            using var cache = builder.BuildLoading(static key =>
            {
                key.Calls++;
                return key;
            });
            // The shared stream needs the same hot set at the start on both runtimes.
            var shared = sharedReads ? new StreamKey[capacity / 8] : null;
            int prefill = shared is null ? 2 * capacity : capacity;
            for (int i = 0; i < prefill; i++)
            {
                var key = new StreamKey(~i);
                cache.Put(key, key);
                if (shared is not null && i < shared.Length)
                    shared[i] = key;
            }
            cache.CleanUp();
            if (shared is not null)
            {
                for (int i = 0; i < shared.Length * 2; i++)
                {
                    var key = shared[i & (shared.Length - 1)];
                    Check(
                        cache.TryGet(key, out var hit) && ReferenceEquals(key, hit),
                        "Cold seed."
                    );
                    // Fit both read buffers so the timed run starts with a hot set.
                    if ((i & 15) == 15)
                        cache.CleanUp();
                }
                cache.CleanUp();
                Check(cache.Statistics.Hits == (long)shared.Length * 2, "Wrong seed hit count.");
            }
            Check(cache.EstimatedCount == capacity, "Wrong starting resident count.");
            using var ready = new CountdownEvent(workers);
            using var start = new ManualResetEventSlim();
            var tasks = new Task<(long Sum, long Hits, long Misses)>[workers];
            for (int i = 0; i < workers; i++)
            {
                uint seed = 20261219u + (uint)i;
                int from = (int)((long)i * additions / workers);
                int to = (int)((i + 1L) * additions / workers);
                tasks[i] = Task.Factory.StartNew(
                    () =>
                    {
                        long sum = 0,
                            hits = 0,
                            misses = 0;
                        int mask = 0;
                        uint state = seed;
                        ready.Signal();
                        start.Wait();
                        for (int index = from; index < to; index++)
                        {
                            var key = keys[index];
                            if (load)
                                Check(ReferenceEquals(cache.Get(key), key), "Wrong stream value.");
                            else
                                cache.Put(key, key);
                            sum += key.Id;
                            if (reads == 0)
                                continue;

                            // The default range grows with this worker's history, up to 32.
                            if (mask < 31 && index - from >= mask * 2 + 1)
                                mask = mask * 2 + 1;
                            for (int j = 0; j < reads; j++)
                            {
                                state = unchecked(state * 1664525 + 1013904223);
                                var lookup = shared is null
                                    ? keys[index - ((int)(state >> 20) & mask)]
                                    : shared[(int)(state >> 8) & (shared.Length - 1)];
                                if (cache.TryGet(lookup, out var value))
                                {
                                    Check(ReferenceEquals(value, lookup), "Wrong lookup value.");
                                    hits++;
                                }
                                else
                                    misses++;
                            }
                        }
                        return (sum, hits, misses);
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                );
            }
            ready.Wait();
            var before = readsPerAddition.HasValue ? cache.Statistics : default;
            long contentions = Monitor.LockContentionCount;
            TimeSpan paused = GC.GetTotalPauseDuration();
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long begin = Stopwatch.GetTimestamp();
            start.Set();
            Task.WaitAll(tasks);
            long end = Stopwatch.GetTimestamp();
            cache.CleanUp();
            // A timer can have retired the last victims and still be dispatching
            // their callbacks outside the policy lock. Include delivery in drain time.
            if (feature == "eviction")
            {
                long expected = (long)prefill - capacity + additions;
                if (Volatile.Read(ref callbacks) < expected)
                    SpinWait.SpinUntil(
                        () => Volatile.Read(ref callbacks) >= expected,
                        TimeSpan.FromSeconds(5)
                    );
                Check(Volatile.Read(ref callbacks) == expected, "Wrong eviction listener count.");
            }
            long drained = Stopwatch.GetTimestamp();
            allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            contentions = Monitor.LockContentionCount - contentions;
            long checksum = tasks.Sum(static task => task.Result.Sum);
            long totalHits = tasks.Sum(static task => task.Result.Hits);
            long totalMisses = tasks.Sum(static task => task.Result.Misses);
            Check(totalHits + totalMisses == lookups, "Wrong lookup count.");
            long? evictions = null,
                dropped = null;
            if (readsPerAddition.HasValue)
            {
                var after = cache.Statistics;
                evictions = after.Evictions - before.Evictions;
                dropped = after.DroppedReadEvents - before.DroppedReadEvents;
                Check(
                    after.Hits - before.Hits == totalHits
                        && after.Misses - before.Misses == calls + totalMisses
                        && after.LoadsStarted - before.LoadsStarted == calls
                        && after.LoadSuccesses - before.LoadSuccesses == calls
                        && evictions == additions
                        && after.InFlightLoads == 0
                        && after.WriteBufferBacklog == 0
                        && after.MaintenanceFaults == 0,
                    "Stream statistics or cleanup mismatch."
                );
            }
            Check(checksum == (additions - 1L) * additions / 2, "Wrong stream checksum.");
            long expectedWeight = weighted ? 2L * capacity : capacity;
            Check(
                cache.EstimatedCount == capacity
                    && cache.Policy.Eviction!.WeightedSize == expectedWeight,
                "Wrong final resident count or weight."
            );
            foreach (var key in keys)
            {
                Check(key.Calls == (load ? 1 : 0), "Wrong number of loads.");
                key.Calls = 0;
            }
            samples.Add(
                new Sample(
                    round < warmups,
                    additions + lookups,
                    checksum,
                    Milliseconds(end - begin),
                    Milliseconds(drained - begin),
                    allocated,
                    BackendCalls: calls,
                    Hits: totalHits,
                    Misses: calls + totalMisses,
                    Evictions: evictions,
                    DroppedReadEvents: dropped,
                    LockContentions: contentions,
                    GcPauseMs: (GC.GetTotalPauseDuration() - paused).TotalMilliseconds
                )
            );
        }
    }

    private interface IResidentReader
    {
        void Put(object key, int value);
        int Read(object key);
        long Count { get; }
        void Drain();
    }

    private readonly struct LoadingReader(ICache<object, int> cache) : IResidentReader
    {
        public void Put(object key, int value) => cache.Put(key, value);

        public int Read(object key) =>
            cache.TryGet(key, out int value)
                ? value
                : throw new InvalidOperationException("Unexpected LoadingCache miss.");

        public long Count => cache.EstimatedCount;

        public void Drain() => cache.CleanUp();
    }

    private readonly struct MemoryReader(MemoryCache cache) : IResidentReader
    {
        public void Put(object key, int value) =>
            cache.Set(key, value, new MemoryCacheEntryOptions { Size = 1 });

        public int Read(object key) =>
            cache.TryGetValue(key, out object? value)
                ? (int)value!
                : throw new InvalidOperationException("Unexpected MemoryCache miss.");

        public long Count => cache.Count;

        public void Drain() { }
    }

    // Match the JVM loop with preboxed keys and manual lookups. The native-int
    // loading personality below remains a separate reference comparison.
    private static void Observe<TCache>(
        TCache cache,
        bool countOnly,
        int size,
        int warmups,
        int runs,
        int durationMs,
        List<Sample> samples
    )
        where TCache : struct, IResidentReader
    {
        object[] keys = [.. Enumerable.Range(0, size).Select(i => (object)i)];
        for (int i = 0; i < size; i++)
            cache.Put(keys[i], i + 1);
        cache.Drain();
        Check(cache.Count == size, "Incomplete population.");
        int batch = countOnly ? 64 : 4096;
        for (int iteration = 0; iteration < warmups + runs; iteration++)
        {
            long sum = 0,
                operations = 0;
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            long deadline = start + Stopwatch.Frequency * durationMs / 1000;
            do
            {
                int offset = (int)operations;
                if (countOnly)
                {
                    for (int i = 0; i < batch; i++)
                        sum += cache.Count;
                }
                else
                {
                    for (int i = 0; i < batch; i++)
                    {
                        if ((i & 255) == 0)
                            sum += cache.Count;
                        sum += cache.Read(keys[(offset + i) & (size - 1)]);
                    }
                }
                operations += batch;
            } while (Stopwatch.GetTimestamp() < deadline);
            long end = Stopwatch.GetTimestamp();
            cache.Drain();
            long drained = Stopwatch.GetTimestamp();
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            long tail = operations % size;
            long expected = countOnly
                ? operations * size
                : operations / size * size * (size + 1L) / 2
                    + tail * (tail + 1) / 2
                    + operations / 256 * size;
            Check(
                sum == expected && cache.Count == size,
                "Observation checksum or count mismatch."
            );
            samples.Add(
                new Sample(
                    iteration < warmups,
                    operations,
                    sum,
                    Milliseconds(end - start),
                    Milliseconds(drained - start),
                    bytes,
                    BackendCalls: 0,
                    Hits: countOnly ? 0 : operations,
                    Misses: 0
                )
            );
        }
        for (int i = 0; i < size; i++)
            Check(cache.Read(keys[i]) == i + 1, "Invalid resident.");
    }

    // A high aggregate hit rate can hide a short phase that was invisible to
    // admission. Count survivors without re-inserting them or refreshing recency.
    private static void Shift(string[] args, int warmups, int runs, int processIndex)
    {
        const int capacity = 1024;
        const int width = 128;
        int[] shifts = [0, 256, 512, 1024, 4096, 8192, 32768, 131072];
        int[] hot = [.. Enumerable.Range(0, 262144).Select(i => (i * 67) & (width - 1))];
        var samples = new List<ShiftSample>((warmups + runs) * shifts.Length);
        for (int i = 0; i < warmups + runs; i++)
        {
            for (int j = 0; j < shifts.Length; j++)
            {
                int shift = shifts[(i + j + processIndex) % shifts.Length];
                using var cache = CacheBuilder
                    .Create<int, int>(capacity)
                    .RecordStatistics()
                    .Build();
                for (int k = 0; k < capacity; k++)
                    cache.Put(k, k + 1);
                cache.CleanUp();
                Check(cache.EstimatedCount == capacity, "Wrong priming count.");

                int offset = width * (1 + (i + processIndex) % 5);
                int first = 196608 + (i * 1351 + processIndex * 6767) % 65536;
                long checksum = 0;
                for (int k = 0; k < first; k++)
                {
                    int key = hot[k];
                    Check(cache.TryGet(key, out int value) && value == key + 1, "First region.");
                    checksum += value;
                }
                for (int k = 0; k < shift; k++)
                {
                    int key = offset + hot[k];
                    Check(cache.TryGet(key, out int value) && value == key + 1, "Second region.");
                    checksum += value;
                }

                for (int pass = 0; pass < 3; pass++)
                {
                    for (int k = capacity; k < capacity * 2; k++)
                        cache.Put(k, k + 1);
                    cache.CleanUp();
                }
                Check(
                    cache.EstimatedCount <= capacity
                        && cache.Policy.Eviction!.WeightedSize == cache.EstimatedCount,
                    "Final capacity."
                );

                int firstKept = CountSurvivors(cache.Policy, 0, width);
                int nextKept = CountSurvivors(cache.Policy, offset, width);
                int idleKept = CountSurvivors(cache.Policy, 7 * width, width);
                var stats = cache.Statistics;
                Check(
                    stats.Hits == first + shift
                        && stats.Misses == 0
                        && stats.MaintenanceFaults == 0
                        && stats.DroppedReadEvents <= stats.Hits + stats.ReplacedRemovals,
                    "Read accounting."
                );
                samples.Add(
                    new ShiftSample(
                        i < warmups,
                        i,
                        first,
                        shift,
                        offset,
                        checksum,
                        firstKept,
                        nextKept,
                        idleKept,
                        stats.ReplacedRemovals,
                        stats.DroppedReadEvents
                    )
                );
            }
        }
        Emit(args, "shift", capacity, warmups, runs, samples);
    }

    private static int CountSurvivors(ICachePolicy<int, int> policy, int offset, int width)
    {
        int count = 0;
        for (int key = offset; key < offset + width; key++)
        {
            if (!policy.TryGetQuietly(key, out int value))
                continue;
            Check(value == key + 1, "Survivor value.");
            count++;
        }
        return count;
    }

    private sealed record ShiftSample(
        bool Warmup,
        int Round,
        int First,
        int Shift,
        int Offset,
        long Checksum,
        int FirstKept,
        int NextKept,
        int IdleKept,
        long Replacements,
        long Dropped
    );

    private static void Nested(
        int size,
        int warmups,
        int runs,
        int fanout,
        bool cold,
        bool statistics,
        List<Sample> samples
    )
    {
        int capacity = (fanout + 1) * size;
        int[] parents = [.. Enumerable.Range(0, size)];
        var loader = new Loader(size, fanout);
        var builder = CacheBuilder
            .Create<int, int>(capacity)
            .MaxConcurrentLoads(4)
            .MaxPendingLoadKeys(2 * size)
            .MaximumBulkKeys(size);
        if (statistics)
            builder.RecordStatistics();
        using var cache = builder.BuildLoading(loader);
        loader.Cache = cache;
        if (!cold)
            for (int k = size; k < capacity; k++)
                cache.Put(k, k + 1);
        cache.CleanUp();

        for (int iteration = 0; iteration < warmups + runs; iteration++)
        {
            if (iteration != 0)
            {
                for (int k = 0; k < (cold ? capacity : size); k++)
                    Check(cache.Invalidate(k), "Missing key between samples.");
                cache.CleanUp();
            }
            Check(cache.EstimatedCount == (cold ? 0 : capacity - size), "Wrong starting count.");
            int calls = loader.Calls;
            var previous = cache.Statistics;
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            var results = cache.GetAll(parents);
            long end = Stopwatch.GetTimestamp();
            cache.CleanUp();
            long drained = Stopwatch.GetTimestamp();
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;

            var stats = cache.Statistics;
            int actualCalls = loader.Calls - calls;
            long hits = stats.Hits - previous.Hits;
            long misses = stats.Misses - previous.Misses;
            int expectedHits = cold ? 0 : fanout * size;
            Check(
                actualCalls == (cold ? fanout + 1 : 1) && results.Count == size,
                "Unexpected backend work or result count."
            );
            Check(
                cache.EstimatedCount == capacity && cache.Policy.Eviction!.WeightedSize == capacity,
                "Unexpected final residency."
            );
            Check(
                !statistics
                    || (
                        hits == expectedHits
                        && misses == capacity - expectedHits
                        && stats.BulkLoads - previous.BulkLoads == actualCalls
                    ),
                "Incorrect counters."
            );
            long checksum = 0;
            for (int k = 0; k < size; k++)
            {
                int expected = fanout * (k + 1) + size * fanout * (fanout + 1) / 2;
                Check(
                    results[k] == expected
                        && cache.Policy.TryGetQuietly(k, out int value)
                        && value == expected,
                    "Invalid parent."
                );
                checksum += results[k];
            }
            for (int k = size; k < capacity; k++)
                Check(
                    cache.Policy.TryGetQuietly(k, out int value) && value == k + 1,
                    "Invalid child."
                );
            samples.Add(
                new Sample(
                    iteration < warmups,
                    size,
                    checksum,
                    Milliseconds(end - start),
                    Milliseconds(drained - start),
                    bytes,
                    Milliseconds(loader.ChildrenTicks),
                    actualCalls,
                    statistics ? hits : null,
                    statistics ? misses : null
                )
            );
        }
    }

    private sealed class Loader(int size, int fanout) : IBulkSyncCacheLoader<int, int>
    {
        private readonly int[][] _children =
        [
            .. Enumerable.Range(1, fanout).Select(i => Enumerable.Range(i * size, size).ToArray()),
        ];
        internal ILoadingCache<int, int> Cache { private get; set; } = null!;
        internal int Calls { get; private set; }
        internal long ChildrenTicks { get; private set; }

        public int Load(int key) =>
            throw new InvalidOperationException("Unexpected single-key load.");

        public IReadOnlyDictionary<int, int> LoadAll(IReadOnlyCollection<int> keys)
        {
            Calls++;
            Check(keys.Count == size, "Wrong batch size.");
            if (keys.First() >= size)
                return keys.ToDictionary(k => k, k => k + 1);

            var sums = new int[size];
            long start = Stopwatch.GetTimestamp();
            foreach (int[] group in _children)
            {
                var data = Cache.GetAll(group);
                Check(data.Count == size, "Incomplete child batch.");
                for (int i = 0; i < size; i++)
                    sums[i] += data[group[i]];
            }
            ChildrenTicks = Stopwatch.GetTimestamp() - start;
            return keys.ToDictionary(k => k, k => sums[k]);
        }
    }

    private static async Task CompletedMiss(
        int cycles,
        int warmups,
        int runs,
        bool materializeTask,
        bool statistics,
        List<Sample> samples
    )
    {
        const int key = 1024;
        var builder = CacheBuilder.Create<int, int>(1024).MaxConcurrentLoads(1);
        if (statistics)
            builder.RecordStatistics();
        int calls = 0;
        await using var cache = builder.BuildAsyncLoading(
            (id, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(id + 1);
            }
        );
        _ = await cache.GetAsync(key).ConfigureAwait(false);
        cache.CleanUp();
        for (int iteration = 0; iteration < warmups + runs; iteration++)
        {
            int previous = calls;
            var before = cache.Statistics;
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            int removed = 0;
            long checksum = 0;
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < cycles; ++i)
            {
                if (cache.Invalidate(key))
                    removed++;
                checksum += materializeTask
                    ? await cache.GetAsync(key).AsTask().ConfigureAwait(false)
                    : await cache.GetAsync(key).ConfigureAwait(false);
            }
            long end = Stopwatch.GetTimestamp();
            cache.CleanUp();
            long drained = Stopwatch.GetTimestamp();
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            var after = cache.Statistics;
            Check(removed == cycles && calls - previous == cycles, "Wrong number of cold loads.");
            Check(checksum == (key + 1L) * cycles && cache.EstimatedCount == 1, "Wrong result.");
            Check(after.InFlightLoads == 0 && after.MaintenanceFaults == 0, "Incomplete drain.");
            Check(after.Misses - before.Misses == (statistics ? cycles : 0), "Wrong miss count.");
            samples.Add(
                new Sample(
                    iteration < warmups,
                    cycles,
                    checksum,
                    Milliseconds(end - start),
                    Milliseconds(drained - start),
                    bytes,
                    BackendCalls: calls - previous,
                    Misses: after.Misses - before.Misses
                )
            );
        }
    }

    private static async Task Resident(
        string scenario,
        int size,
        int warmups,
        int runs,
        int durationMs,
        List<Sample> samples
    )
    {
        var builder = CacheBuilder.Create<int, int>(size);
        if (scenario == "refresh")
            builder.RefreshAfterWrite(TimeSpan.FromHours(1));
        if (scenario is "dict-ttl" or "dict-both" or "observed-ttl")
            builder.ExpireAfterWrite(TimeSpan.FromHours(1));
        if (scenario is "dict-tti" or "dict-both")
            builder.ExpireAfterAccess(TimeSpan.FromHours(1));
        using var cache = builder.BuildLoading(static _ =>
            throw new InvalidOperationException("Miss.")
        );
        await using var asyncCache = builder.BuildAsyncLoading(
            static (_, _) => throw new InvalidOperationException("Async miss.")
        );
        bool useAsync = scenario is "async" or "task";
        var dictionary = cache.AsDictionary();
        var policy = cache.Policy;
        for (int i = 0; i < size; i++)
        {
            if (useAsync)
                asyncCache.Put(i, i + 1);
            else
                cache.Put(i, i + 1);
        }
        cache.CleanUp();
        asyncCache.CleanUp();
        KeyValuePair<int, int>[] copy = scenario == "copy" ? new KeyValuePair<int, int>[size] : [];
        int batch = scenario switch
        {
            "count" or "dict" or "dict-ttl" or "dict-tti" or "dict-both" => 64,
            "copy" => 8,
            "observed" or "observed-ttl" => 4096,
            _ => 16384,
        };
        for (int iteration = 0; iteration < warmups + runs; iteration++)
        {
            long sum = 0;
            long operations = 0;
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            long deadline = start + Stopwatch.Frequency * durationMs / 1000;
            do
            {
                int offset = (int)operations;
                switch (scenario)
                {
                    case "count":
                        for (int i = 0; i < batch; i++)
                            sum += cache.EstimatedCount;
                        break;
                    case "dict" or "dict-ttl" or "dict-tti" or "dict-both":
                        for (int i = 0; i < batch; i++)
                            sum += dictionary.Count;
                        break;
                    case "copy":
                        for (int i = 0; i < batch; i++)
                        {
                            dictionary.CopyTo(copy, 0);
                            var pair = copy[(offset + i) & (size - 1)];
                            Check(pair.Value == pair.Key + 1, "Invalid copy.");
                            sum += copy.Length;
                        }
                        break;
                    case "observed" or "observed-ttl":
                        for (int i = 0; i < batch; i++)
                        {
                            if ((i & 255) == 0)
                                sum +=
                                    scenario == "observed-ttl"
                                        ? dictionary.Count
                                        : cache.EstimatedCount;
                            sum += cache.Get((offset + i) & (size - 1));
                        }
                        break;
                    case "get" or "refresh":
                        for (int i = 0; i < batch; i++)
                            sum += cache.Get((offset + i) & (size - 1));
                        break;
                    case "async":
                        for (int i = 0; i < batch; i++)
                        {
                            var pending = asyncCache.GetAsync((offset + i) & (size - 1));
                            Check(pending.IsCompletedSuccessfully, "Pending hit.");
                            sum += await pending.ConfigureAwait(false);
                        }
                        break;
                    case "task":
                        for (int i = 0; i < batch; i++)
                        {
                            if (
                                !asyncCache.TryGetTask((offset + i) & (size - 1), out var task)
                                || !task.IsCompletedSuccessfully
                            )
                                throw new InvalidOperationException("Missing completed task.");
                            sum += task.Result;
                        }
                        break;
                    case "quiet":
                        for (int i = 0; i < batch; i++)
                            sum += policy.TryGetQuietly((offset + i) & (size - 1), out int value)
                                ? value
                                : throw new InvalidOperationException("Quiet miss.");
                        break;
                    case "put":
                        for (int i = 0; i < batch; i++)
                        {
                            int key = (offset + i) & (size - 1);
                            cache.Put(key, key + 1 + (((offset + i) / size + 1) & 1));
                            sum += key + 1;
                        }
                        break;
                    default:
                        throw new ArgumentException(Usage, nameof(scenario));
                }
                operations += batch;
            } while (Stopwatch.GetTimestamp() < deadline);
            long end = Stopwatch.GetTimestamp();
            if (useAsync)
                asyncCache.CleanUp();
            else
                cache.CleanUp();
            long drained = Stopwatch.GetTimestamp();
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            long tail = operations % size;
            long expected = scenario
                is "count"
                    or "dict"
                    or "dict-ttl"
                    or "dict-tti"
                    or "dict-both"
                    or "copy"
                ? operations * size
                : operations / size * size * (size + 1L) / 2 + tail * (tail + 1) / 2;
            if (scenario is "observed" or "observed-ttl")
                expected += operations / 256 * size;
            Check(sum == expected, "Checksum mismatch.");
            if (scenario == "copy")
                Check(
                    copy.ToDictionary().Count == size
                        && copy.All(p => (uint)p.Key < (uint)size && p.Value == p.Key + 1),
                    "Copy contents differ from the resident set."
                );
            Check(
                (useAsync ? asyncCache.EstimatedCount : cache.EstimatedCount) == size
                    && (useAsync ? asyncCache.Policy : policy).Eviction!.WeightedSize == size,
                "Wrong residency."
            );
            if (scenario == "put")
            {
                for (int i = 0; i < size; i++)
                {
                    int extra = (int)(((operations + size - 1 - i) / size) & 1);
                    Check(
                        policy.TryGetQuietly(i, out int value) && value == i + 1 + extra,
                        "Replacement was lost."
                    );
                    cache.Put(i, i + 1);
                }
                cache.CleanUp();
            }
            samples.Add(
                new Sample(
                    iteration < warmups,
                    operations,
                    sum,
                    Milliseconds(end - start),
                    Milliseconds(drained - start),
                    bytes
                )
            );
        }
    }
}
