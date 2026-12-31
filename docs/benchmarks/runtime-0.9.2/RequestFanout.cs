using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is not [_, _, "free" or "distinct", "same" or "other"])
    throw new ArgumentException("Expected requests rounds free|distinct same|other.");
int requests = int.Parse(args[0], CultureInfo.InvariantCulture);
int rounds = int.Parse(args[1], CultureInfo.InvariantCulture);
ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requests);
ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rounds);
bool distinct = args[2] == "distinct";
bool sameStripe = args[3] == "same";
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);

var timeout = TimeSpan.FromSeconds(15);
var first = new Key(9);
var second = new Key(sameStripe ? 9 : 10);
var callers = distinct
    ? Enumerable.Range(0, requests).Select(_ => new CancellationTokenSource()).ToArray()
    : [];
Console.WriteLine("round,requests,distinct,sameStripe,wakeUs,putUs,deliveryUs,posted");
for (int round = 0; round < rounds; round++)
{
    using var armed = new ManualResetEventSlim();
    using var start = new ManualResetEventSlim();
    using var finished = new CountdownEvent(requests);
    int posts = 0,
        calls = 0;
    long sent = 0,
        submitted = 0,
        committed = 0;
    var backend = new TaskCompletionSource<Key>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var cache = CacheBuilder
        .Create<Key, Key>(1024)
        .RecordStatistics()
        .BuildAsyncLoading(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return backend.Task;
            }
        );
    var writer = new Thread(() =>
    {
        armed.Set();
        if (!start.Wait(timeout))
            return;
        submitted = Stopwatch.GetTimestamp();
        cache.Put(second, second);
        committed = Stopwatch.GetTimestamp();
    })
    {
        IsBackground = true,
    };

    // The first Post runs on the producer. Waking the writer here keeps
    // backend latency and request registration outside the measurement.
    var context = new RequestContext(() =>
    {
        if (Interlocked.Increment(ref posts) == 1)
        {
            sent = Stopwatch.GetTimestamp();
            start.Set();
        }
    });
    var tasks = new Task<Key>[requests];
    var previous = SynchronizationContext.Current;
    Action done = () => finished.Signal();
    try
    {
        SynchronizationContext.SetSynchronizationContext(context);
        for (int i = 0; i < requests; i++)
        {
            var token = distinct ? callers[i].Token : CancellationToken.None;
            tasks[i] = cache.GetAsync(first, token).AsTask();
            tasks[i].GetAwaiter().OnCompleted(done);
        }
    }
    finally
    {
        SynchronizationContext.SetSynchronizationContext(previous);
    }

    writer.Start();
    if (!armed.Wait(timeout))
        throw new TimeoutException("Writer did not start.");
    backend.SetResult(first);
    if (!finished.Wait(timeout))
        throw new TimeoutException("Waiters did not finish.");
    long delivered = Stopwatch.GetTimestamp();
    if (!writer.Join(timeout) || committed == 0)
        throw new TimeoutException("Writer did not finish.");
    if (
        tasks.Any(t => !t.IsCompletedSuccessfully || !ReferenceEquals(t.Result, first))
        || posts != requests
        || calls != 1
        || cache.Statistics.CoalescedWaiters != requests - 1
        || !cache.TryGet(second, out var stored)
        || !ReferenceEquals(stored, second)
    )
        throw new InvalidOperationException("Incomplete or duplicated delivery.");
    Console.WriteLine(
        $"{round},{requests},{distinct},{sameStripe},{Micros(sent, submitted):F3},{Micros(submitted, committed):F3},{Micros(sent, delivered):F3},{posts}"
    );
}
foreach (var caller in callers)
    caller.Dispose();

static double Micros(long start, long end) =>
    Stopwatch.GetElapsedTime(start, end).TotalMicroseconds;

sealed class RequestContext(Action posted) : SynchronizationContext
{
    public override void Post(SendOrPostCallback callback, object? state)
    {
        posted();
        base.Post(callback, state);
    }
}

sealed class Key(int hash)
{
    public override int GetHashCode() => hash;
}
