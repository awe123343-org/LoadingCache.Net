using System.Reflection;
using LoadingCache;

// Hold the consumer before it can claim an item. Only this diagnostic
// depends on the private lock names of these two versions.
const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
static object Field(object owner, string name) =>
    owner.GetType().GetField(name, Fields)?.GetValue(owner)
    ?? throw new MissingFieldException(owner.GetType().FullName, name);

if (args is not (["transfer"] or ["exchange"]))
    throw new ArgumentException("Expected transfer or exchange.");
bool transfer = args[0] == "transfer";
TimeSpan timeout = TimeSpan.FromSeconds(10);
int callbacks = 0;
using var cache = CacheBuilder
    .Create<int, int>(256)
    .NotificationCapacity(32)
    .RemovalListener(n =>
    {
        if (n.Key != 17 || n.Value != 5 || n.Cause != RemovalCause.Explicit)
            throw new InvalidOperationException("Unexpected payload.");
        Interlocked.Increment(ref callbacks);
    })
    .Build();
var engine = Field(cache, "Engine");
var dispatcher = Field(engine, "_listenerDispatcher");
var delivery = Field(dispatcher, transfer ? "_gate" : "_delivery");
var inbox = transfer ? Field(engine, "_notificationGate") : Field(dispatcher, "_inbox");
cache.Put(17, 5);
lock (delivery)
{
    lock (inbox)
    {
        if (!cache.Invalidate(17) || cache.NotificationStatistics.Queued != 1)
            throw new InvalidOperationException("Expected one captured removal.");
    }
    // The old worker can take the payload out of capture without owning
    // delivery. The diagnostic thread can re-enter the delivery monitor.
    if (transfer && !SpinWait.SpinUntil(() => cache.NotificationStatistics.Queued == 0, timeout))
        throw new TimeoutException("Worker did not transfer the item.");
    cache.CleanUp();
    var paused = cache.NotificationStatistics;
    Console.WriteLine($"Paused {paused}");
    if (
        paused.Queued != (transfer ? 0 : 1)
        || paused.HandlerRunning
        || paused.Invoked != 0
        || paused.Delivered != 0
        || paused.Dropped != 0
        || Volatile.Read(ref callbacks) != 0
    )
        throw new InvalidOperationException("Unexpected accounting at the gate.");
}
if (!SpinWait.SpinUntil(() => cache.NotificationStatistics.Delivered == 1, timeout))
    throw new TimeoutException("Callback did not settle.");
var settled = cache.NotificationStatistics;
Console.WriteLine($"Settled {settled}");
if (
    settled.Queued != 0
    || settled.HandlerRunning
    || settled.Dropped != 0
    || settled.Invoked != 1
    || settled.Delivered != 1
    || Volatile.Read(ref callbacks) != 1
)
    throw new InvalidOperationException("Unexpected accounting after release.");
