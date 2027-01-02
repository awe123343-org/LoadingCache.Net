using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

// One process per profile. Every real waiter attaches a continuation before
// the result is available. Dedicated producer threads also work with a full pool.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
bool tasks = args is [_, _, _, _, _, _, _, "tasks"];
if (args.Length != 7 && !tasks)
    throw new ArgumentException(
        "Use joins workers keys free|shared|worker|distinct deliver|cancel blockedMs rounds [tasks]."
    );
int Number(int i) => int.Parse(args[i], CultureInfo.InvariantCulture);
int perWorker = Number(0),
    workers = Number(1),
    width = Number(2),
    blocked = Number(5),
    rounds = Number(6);
int count = checked(perWorker * workers);
int sources = args[3] switch
{
    "free" => 0,
    "shared" => 1,
    "worker" => workers,
    "distinct" => count,
    _ => throw new ArgumentException("Unknown token mode."),
};
bool cancel = args[4] switch
{
    "deliver" => false,
    "cancel" when sources > 0 => true,
    _ => throw new ArgumentException("Cancellation requires a source."),
};
if (perWorker <= 0 || workers <= 0 || width < 1 || width > perWorker || rounds <= 0 || blocked < 0)
    throw new ArgumentOutOfRangeException(nameof(args));

int poolSize = Environment.ProcessorCount;
if (blocked > 0)
{
    // Limit only this standalone process. The calling thread never occupies a worker.
    ThreadPool.GetMaxThreads(out _, out int io);
    if (Thread.CurrentThread.IsThreadPoolThread || !ThreadPool.SetMaxThreads(poolSize, io))
        throw new InvalidOperationException("Cannot set up the pool control.");
}
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} ServerGC={GCSettings.IsServerGC} workers={poolSize} frequency={Stopwatch.Frequency}"
);
Console.WriteLine(
    "round,group,n,joins,loads,locks,bytes,cpuNs,allocToSignal,pausedUs,registeredUs,cancelUs,releaseUs,blockedUs,sentinelUs,throughLastUs,throughOwnerUs,join99,join999,joinMax,total50,total99,total999,totalMax,signal99,signal999,signalMax,ready99,ready999,readyMax,over1ms,over10ms,beforeOpen,inline"
);
var keys = Enumerable.Range(0, width).Select(i => new Key(i)).ToArray();
var timeout = TimeSpan.FromSeconds(60);
using var process = Process.GetCurrentProcess();
for (int round = 0; round < rounds; ++round)
{
    int loads = 0;
    var gates = keys.Select(_ => new TaskCompletionSource<Key>(
            TaskCreationOptions.RunContinuationsAsynchronously
        ))
        .ToArray();
    var cache = tasks
        ? null
        : CacheBuilder
            .Create<Key, Key>(Math.Max(4096, width))
            .ExpireAfterWrite(TimeSpan.FromMinutes(10))
            .RecordStatistics()
            .BuildAsyncLoading(
                (key, _) =>
                {
                    Interlocked.Increment(ref loads);
                    return gates[key.Id].Task;
                }
            );
    var owners = cache is null
        ? gates.Select(g => g.Task).ToArray()
        : keys.Select(k => cache.GetAsync(k).AsTask()).ToArray();
    if (tasks)
        loads = owners.Length;
    if (loads != width || owners.Any(t => t.IsCompleted))
        throw new InvalidOperationException("Single-flight setup failed.");

    var clients = Enumerable.Range(0, sources).Select(_ => new CancellationTokenSource()).ToArray();
    var observations = new Sample[count];
    var receivers = new Task[count];
    using var ready = new CountdownEvent(workers);
    using var begin = new ManualResetEventSlim();
    using var parked = new CountdownEvent(blocked > 0 ? poolSize : 0);
    using var open = new ManualResetEventSlim();
    using var pulse = new ManualResetEventSlim();
    using var returned = new CountdownEvent(blocked > 0 ? poolSize : 0);
    if (blocked > 0)
    {
        for (int k = 0; k < poolSize; ++k)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                parked.Signal();
                open.Wait();
                returned.Signal();
            });
        if (!parked.Wait(timeout))
            throw new TimeoutException("Cannot fill the pool.");
    }
    var producers = Enumerable
        .Range(0, workers)
        .Select(w => new Thread(() =>
        {
            ready.Signal();
            begin.Wait();
            for (int i = 0; i < perWorker; ++i)
            {
                int index = w * perWorker + i;
                var key = keys[i % width];
                int source = sources == count ? index : w % Math.Max(1, sources);
                var token = sources == 0 ? CancellationToken.None : clients[source].Token;
                ref Sample sample = ref observations[index];
                sample.Canceled = cancel && (source & 1) == 0;
                sample.Start = Stopwatch.GetTimestamp();
                var result = cache is null
                    ? new ValueTask<Key>(owners[key.Id].WaitAsync(token))
                    : cache.GetAsync(key, token);
                sample.Registered = Stopwatch.GetTimestamp();
                receivers[index] = Observe(result, key, token, observations, index);
            }
        }))
        .ToArray();
    foreach (var producer in producers)
        producer.Start();
    if (!ready.Wait(timeout))
        throw new TimeoutException();
    var cpu = process.TotalProcessorTime;
    long allocated = GC.GetTotalAllocatedBytes(true);
    long contention = Monitor.LockContentionCount;
    var pause = GC.GetTotalPauseDuration();
    long start = Stopwatch.GetTimestamp();
    begin.Set();
    foreach (var producer in producers)
        if (!producer.Join(timeout))
            throw new TimeoutException("Producer did not finish.");
    long armed = Stopwatch.GetTimestamp();
    if (receivers.Any(t => t.IsCompleted))
        throw new InvalidOperationException("An observer returned early.");
    long beforeSignal = GC.GetTotalAllocatedBytes(true);
    long sentinelAt = 0;
    long sent = Stopwatch.GetTimestamp();
    ThreadPool.UnsafeQueueUserWorkItem(
        _ =>
        {
            Volatile.Write(ref sentinelAt, Stopwatch.GetTimestamp());
            pulse.Set();
        },
        null
    );
    int signalThread = Environment.CurrentManagedThreadId;
    long canceledAt = Stopwatch.GetTimestamp();
    if (cancel)
        for (int i = 0; i < sources; i += 2)
            clients[i].Cancel();
    long release = Stopwatch.GetTimestamp();
    foreach (var key in keys)
        gates[key.Id].SetResult(key);
    long posted = Stopwatch.GetTimestamp();
    // Hold the pool for the requested workload interval after dispatch.
    // Countdown and release events, independent of that interval, enforce order.
    if (blocked > 0)
        Thread.Sleep(blocked);
    long unblocked = Stopwatch.GetTimestamp();
    open.Set();
    if (
        !pulse.Wait(timeout)
        || !returned.Wait(timeout)
        || !Task.WaitAll(receivers, timeout)
        || !Task.WaitAll(owners, timeout)
    )
        throw new TimeoutException("A caller was not released.");
    long done = Stopwatch.GetTimestamp();
    var allocatedAll = GC.GetTotalAllocatedBytes(true) - allocated;
    var locks = Monitor.LockContentionCount - contention;
    var gc = (GC.GetTotalPauseDuration() - pause).TotalMicroseconds;
    double cpuNs = (process.TotalProcessorTime - cpu).TotalNanoseconds / count;
    long pulseAt = Volatile.Read(ref sentinelAt);
    if (
        (blocked > 0 && pulseAt < unblocked)
        || keys.Any(k => !ReferenceEquals(k, owners[k.Id].Result))
    )
        throw new InvalidOperationException("Invalid sentinel or owner result.");

    if (cache is not null)
    {
        cache.CleanUp();
        var stats = cache.Statistics;
        if (
            loads != width
            || stats.LoadsStarted != width
            || stats.LoadSuccesses != width
            || stats.InFlightLoads != 0
            || stats.MaintenanceFaults != 0
            || stats.WriteBufferBacklog != 0
            || stats.CoalescedWaiters != count
            || cache.EstimatedCount != width
            || keys.Any(k =>
                !cache.Policy.TryGetQuietly(k, out var val) || !ReferenceEquals(k, val)
            )
        )
            throw new InvalidOperationException(
                "Lost result, duplicate execution or accounting mismatch."
            );
        cache.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    foreach (var client in clients)
        client.Dispose();
    static double Us(long ticks) => ticks * (1e6 / Stopwatch.Frequency);
    long last = observations.Max(s => s.Received);
    foreach (bool group in new[] { false, true })
    {
        var subset = observations.Where(s => s.Canceled == group).ToArray();
        if (subset.Length == 0)
            continue;
        long signal = group ? canceledAt : release;
        long eligible = blocked > 0 ? unblocked : signal;
        if (
            subset.Any(s =>
                s.Start < start
                || s.Registered < s.Start
                || s.Registered > armed
                || s.Received < signal
                || (!tasks && s.Received < eligible)
                || s.Received > done
            )
        )
            throw new InvalidOperationException("Timestamp outside expected interval.");
        var joins = subset.Select(s => s.Registered - s.Start).Order().ToArray();
        var total = subset.Select(s => s.Received - s.Start).Order().ToArray();
        var post = subset.Select(s => s.Received - signal).Order().ToArray();
        // Task.WaitAsync cancellation can run the observer inline, even when every pool worker is blocked.
        // Report those separately. Time still owed when the pool opens is zero for an earlier completion.
        var resumed = subset.Select(s => Math.Max(0, s.Received - eligible)).Order().ToArray();
        double Q(long[] v, int q) => Us(v[(int)((q * (long)v.Length + 999) / 1000) - 1]);
        Console.WriteLine(
            $"{round},{(group ? "cancel" : "result")},{subset.Length},{count},{loads},{locks},{allocatedAll / (double)count:F3},{cpuNs:F3},{(beforeSignal - allocated) / (double)count:F3},{gc:F3},{Us(armed - start):F3},{Us(release - canceledAt):F3},{Us(posted - release):F3},{(blocked > 0 ? Us(unblocked - posted) : 0):F3},{Us(pulseAt - sent):F3},{Us(last - start):F3},{Us(done - start):F3},"
                + $"{Q(joins, 990):F3},{Q(joins, 999):F3},{Q(joins, 1000):F3},{Q(total, 500):F3},{Q(total, 990):F3},{Q(total, 999):F3},{Q(total, 1000):F3},{Q(post, 990):F3},{Q(post, 999):F3},{Q(post, 1000):F3},{Q(resumed, 990):F3},{Q(resumed, 999):F3},{Q(resumed, 1000):F3},{resumed.Count(t => Us(t) > 1000)},{resumed.Count(t => Us(t) > 10000)},{subset.Count(s => s.Received < eligible)},{subset.Count(s => s.Observer == signalThread)}"
        );
    }
}

static async Task Observe(
    ValueTask<Key> pending,
    Key expected,
    CancellationToken token,
    Sample[] samples,
    int index
)
{
    try
    {
        var actual = await pending.ConfigureAwait(false);
        samples[index].Received = Stopwatch.GetTimestamp();
        samples[index].Observer = Environment.CurrentManagedThreadId;
        if (samples[index].Canceled || !ReferenceEquals(actual, expected))
            throw new InvalidOperationException("Incorrect value or cancellation.");
    }
    catch (OperationCanceledException e)
        when (samples[index].Canceled
            && e.CancellationToken == token
            && token.IsCancellationRequested
        )
    {
        samples[index].Received = Stopwatch.GetTimestamp();
        samples[index].Observer = Environment.CurrentManagedThreadId;
    }
}

struct Sample
{
    public long Start,
        Registered,
        Received;
    public bool Canceled;
    public int Observer;
}

sealed class Key(int id)
{
    internal int Id => id;

    public override int GetHashCode() => Id;
}
