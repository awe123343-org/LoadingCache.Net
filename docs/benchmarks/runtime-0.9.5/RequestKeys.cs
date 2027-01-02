using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using LoadingCache;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

if (!GCSettings.IsServerGC)
    throw new InvalidOperationException("Select Server GC.");
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
int count = int.Parse(args[0], CultureInfo.InvariantCulture);
int warmups = int.Parse(args[1], CultureInfo.InvariantCulture);
int parallel = int.Parse(args[2], CultureInfo.InvariantCulture);
const int Routes = 9;
int requests = Routes * (count + warmups);
const int limit = 65536;
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
        ActivitySamplingResult.AllDataAndRecorded,
};
ActivitySource.AddActivityListener(listener);
var builder = WebApplication.CreateSlimBuilder(
    new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }
);
builder.Logging.ClearProviders();
var logs = new RequestLogs();
builder.Logging.AddProvider(logs);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddHttpContextAccessor();
await using var app = builder.Build();
app.UseRequestLocalization("fr-FR");
var http = app.Services.GetRequiredService<IHttpContextAccessor>();
var split = Enumerable.Range(0, 11).Select(_ => new AsyncLocal<object>()).ToArray();
var grouped = new AsyncLocal<object[]>();
var probe = new AsyncLocal<object>();
var marker = new object();
var results = new Sample[requests];
long observed = 0;

void Check(Key key)
{
    var context = http.HttpContext ?? throw new InvalidOperationException("No request");
    if (
        Activity.Current is not { IsAllDataRequested: true } activity
        || !ReferenceEquals(key.Trace, activity)
        || !logs.Has(key)
        || CultureInfo.CurrentCulture.Name != "fr-FR"
        || CultureInfo.CurrentUICulture.Name != "fr-FR"
    )
        throw new InvalidOperationException("Lost trace, culture or logs");
    var request = (Request)context.Items[marker]!;
    if (!ReferenceEquals(key, request.Owner))
        throw new InvalidOperationException("Tenant leakage");
    int kind = key.Id % Routes / 3;
    if (!ReferenceEquals(grouped.Value, kind == 1 ? request.Values : null))
        throw new InvalidOperationException("Wrong grouped state");
    for (int i = 0; i < split.Length; i++)
        if (!ReferenceEquals(split[i].Value, kind == 2 ? request.Values[i] : null))
            throw new InvalidOperationException("Wrong field");
}
CacheBuilder<Key, Key> Config() =>
    CacheBuilder
        .CreateWeighted<Key, Key>(2 * limit, 2 * limit, static (_, _) => 2)
        .ExpireAfterWrite(TimeSpan.FromHours(1))
        .RecordStatistics();
Key Load(Key k)
{
    if (Interlocked.Increment(ref k.Calls) != 1)
        throw new InvalidOperationException("Duplicate loader");
    Check(k);
    return k;
}
async Task<Key> Suspend(Key k)
{
    Load(k);
    var req = (Request)http.HttpContext!.Items[marker]!;
    await req.Permit!.Task.ConfigureAwait(false);
    Check(k);
    return k;
}
using var sync = Config().BuildLoading(Load);
await using var asyncCache = Config()
    .BuildAsyncLoading((k, _) => k.Id % 3 == 1 ? Task.FromResult(Load(k)) : Suspend(k));
for (int i = -2 * limit; i < 0; i++)
{
    var key = new Key(i, null);
    sync.Put(key, key);
    asyncCache.Put(key, key);
}
sync.CleanUp();
asyncCache.CleanUp();
app.MapGet("/lookup/{id:int}", async (int id, HttpContext ctx) =>
{
    try
    {
        int kind = id % Routes / 3;
        int method = id % 3;
        var key = new Key(id, Activity.Current);
        using var scope = app.Logger.BeginScope(key);
        var request = new Request(
            key,
            Enumerable.Range(0, 11).Select(_ => new object()).ToArray(),
            method == 2
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                : null
        );
        ctx.Items[marker] = request;
        long baseBytes = GC.GetAllocatedBytesForCurrentThread();
        if (kind == 1)
            grouped.Value = request.Values;
        else if (kind == 2)
            for (int i = 0; i < split.Length; i++)
                split[i].Value = request.Values[i];
        long setup = GC.GetAllocatedBytesForCurrentThread() - baseBytes;
        Check(key);
        var outer = ExecutionContext.Capture()!;
        long start = GC.GetAllocatedBytesForCurrentThread();
        probe.Value = marker;
        long next = GC.GetAllocatedBytesForCurrentThread() - start;
        ExecutionContext.Restore(outer);
        long before = GC.GetAllocatedBytesForCurrentThread();
        long time = Stopwatch.GetTimestamp();
        ValueTask<Key> result =
            method == 0 ? ValueTask.FromResult(sync.Get(key)) : asyncCache.GetAsync(key);
        long charged = GC.GetAllocatedBytesForCurrentThread() - before;
        bool changed = !ReferenceEquals(outer, ExecutionContext.Capture());
        if (changed)
        {
            var current = ExecutionContext.Capture()
                ?? throw new InvalidOperationException("Flow suppressed.");
            Check(key);
            long offset = GC.GetAllocatedBytesForCurrentThread();
            probe.Value = marker;
            long after = GC.GetAllocatedBytesForCurrentThread() - offset;
            ExecutionContext.Restore(current);
            if (after != next)
                throw new InvalidOperationException($"Slot count changed {next}/{after}");
        }
        if ((method == 2) == result.IsCompleted)
            throw new InvalidOperationException(
                $"Wrong prefix {method}, completed={result.IsCompleted}, same={ReferenceEquals(outer, ExecutionContext.Capture())}"
            );
        request.Permit?.SetResult();
        var obtained = await result.ConfigureAwait(false);
        double ns = Stopwatch.GetElapsedTime(time).TotalNanoseconds;
        if (!ReferenceEquals(key, obtained) || key.Calls != 1)
            throw new InvalidOperationException("Wrong publication");
        Check(key);
        key.Trace = null;
        if (
            Interlocked.CompareExchange(
                ref results[id],
                new Sample(id, setup, next, charged, ns, changed),
                null!
            )
            is not null
        )
            throw new InvalidOperationException("Duplicate request");
        Interlocked.Increment(ref observed);
        return Results.NoContent();
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"request {id} {id % 3} failed {error}");
        throw;
    }
});
await app.StartAsync();
try
{
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri(app.Urls.Single()),
        Timeout = TimeSpan.FromSeconds(45),
    };
    var random = new Random(995);
    async Task Batch(int first, int last)
    {
        int[] ids = Enumerable.Range(first, last - first).ToArray();
        random.Shuffle(ids);
        await Parallel.ForEachAsync(
            ids,
            new ParallelOptions { MaxDegreeOfParallelism = parallel },
            async (id, token) =>
            {
                using var response = await client
                    .GetAsync("/lookup/" + id.ToString(CultureInfo.InvariantCulture), token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
            }
        );
    }
    await Batch(0, warmups * Routes);
    var watch = Stopwatch.StartNew();
    await Batch(warmups * Routes, requests);
    sync.CleanUp();
    asyncCache.CleanUp();
    watch.Stop();
    if (
        observed != requests
        || sync.Statistics.Misses != requests / 3
        || asyncCache.Statistics.Misses != 2 * requests / 3
        || sync.EstimatedCount != limit
        || asyncCache.EstimatedCount != limit
    )
        throw new InvalidOperationException("Accounting");
    Console.WriteLine(
        JsonSerializer.Serialize(
            new
            {
                count,
                warmups,
                parallel,
                observed,
                milliseconds = watch.Elapsed.TotalMilliseconds,
                results,
            }
        )
    );
}
finally
{
    await app.StopAsync();
}

sealed class Key(int id, Activity? trace)
{
    internal readonly int Id = id;
    internal Activity? Trace = trace;
    internal int Calls;

    public override int GetHashCode() => Id;
}

sealed record Request(Key Owner, object[] Values, TaskCompletionSource? Permit);

sealed record Sample(int Id, long Setup, long Next, long Charged, double Ns, bool Changed);

sealed class RequestLogs : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _external;

    public void SetScopeProvider(IExternalScopeProvider provider) => _external = provider;

    public bool Has(object marker)
    {
        bool ok = false;
        _external!.ForEachScope(
            (item, m) =>
            {
                if (ReferenceEquals(item, m))
                    ok = true;
            },
            marker
        );
        return ok;
    }

    public ILogger CreateLogger(string categoryName) => NullLogger.Instance;

    public void Dispose() { }
}
