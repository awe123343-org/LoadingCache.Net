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
var mode = args[0];
int rounds = int.Parse(args[1], CultureInfo.InvariantCulture);
int size = int.Parse(args[2], CultureInfo.InvariantCulture);
var work = args[3].Split(',');
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
var costs = new int[24];
var calibrate = new Thread(() =>
{
    var locals = new AsyncLocal<object>[costs.Length];
    for (int i = 0; i < costs.Length; i++)
    {
        _ = Meter.Next();
        costs[i] = Meter.Next();
        locals[i] = new AsyncLocal<object> { Value = new object() };
    }
    GC.KeepAlive(locals);
});
using (ExecutionContext.SuppressFlow())
    calibrate.Start();
calibrate.Join();
Console.Error.WriteLine("calibration=" + string.Join(',', costs));
bool sample = mode == "sample";
bool trace = mode != "slim" && !sample;
bool logging = trace && mode != "trace";
bool localize = logging && mode != "log";
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
        ActivitySamplingResult.AllDataAndRecorded,
};
var options = new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory };
var builder = sample
    ? WebApplication.CreateBuilder(options)
    : WebApplication.CreateSlimBuilder(options);
var provider = new RequestLogs();
if (!sample)
    builder.Logging.ClearProviders();
if (trace)
{
    ActivitySource.AddActivityListener(listener);
    builder.Services.AddHttpContextAccessor();
}
if (logging)
    builder.Logging.AddProvider(provider);
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using var app = builder.Build();
if (localize)
    app.UseRequestLocalization("fr-FR");
var accessor = app.Services.GetService<IHttpContextAccessor>();
int requests = 0;
app.MapGet("/scope", (HttpContext context) =>
{
    var identity = new object();
    var activity = Activity.Current;
    using var logger = logging ? app.Logger.BeginScope(identity) : null;
    if (trace && (activity is not { IsAllDataRequested: true } || accessor is null))
        throw new InvalidOperationException("No hosting trace");
    if (logging && !provider.Has(identity))
        throw new InvalidOperationException("No logging scope");
    if (
        localize
        && (
            CultureInfo.CurrentCulture.Name != "fr-FR"
            || CultureInfo.CurrentUICulture.Name != "fr-FR"
        )
    )
        throw new InvalidOperationException("No request culture");
    if (trace && !ReferenceEquals(accessor!.HttpContext, context))
        throw new InvalidOperationException("No HTTP context");
    int priorBytes = Meter.Next();
    int before = Array.IndexOf(costs, priorBytes);
    if (before < 0 || before > 14)
        throw new InvalidOperationException("Uncalibrated context.");
    int extras = mode switch
    {
        "sample" or "slim" or "trace" or "log" or "local" => 0,
        "group" => 1,
        "split" => 11,
        "near" => 15 - before,
        "edge" => 16 - before,
        "past" => 17 - before,
        _ => throw new InvalidOperationException(mode),
    };
    var state = Enumerable.Range(0, 11).Select(_ => new object()).ToArray();
    var fields = Enumerable
        .Range(0, extras)
        .Select(i => new AsyncLocal<object> { Value = mode == "group" ? state : state[i % 11] })
        .ToArray();
    var outer = ExecutionContext.Capture()!;
    int bytes = Meter.Next();
    int finalCount = before + extras;
    if (bytes != costs[finalCount])
        throw new InvalidOperationException($"Unexpected size {bytes}/{costs[finalCount]}");
    void Verify()
    {
        if (
            !ReferenceEquals(outer, ExecutionContext.Capture())
            || !ReferenceEquals(activity, Activity.Current)
        )
            throw new InvalidOperationException("Scope changed.");
        if (trace && !ReferenceEquals(context, accessor!.HttpContext))
            throw new InvalidOperationException("Lost context.");
        if (logging && !provider.Has(identity))
            throw new InvalidOperationException("Lost logging.");
        if (localize && CultureInfo.CurrentCulture.Name != "fr-FR")
            throw new InvalidOperationException("Lost culture.");
        for (int i = 0; i < extras; i++)
            if (!ReferenceEquals(fields[i].Value, mode == "group" ? state : state[i % 11]))
                throw new InvalidOperationException("Lost field.");
    }
    int serial = Interlocked.Increment(ref requests);
    Console.WriteLine(
        "REQUEST "
            + JsonSerializer.Serialize(
                new
                {
                    mode,
                    serial,
                    before,
                    extras,
                    finalCount,
                    bytes,
                    activity = activity is not null,
                    http = accessor is not null,
                    logging,
                    localize,
                }
            )
    );
    foreach (var test in work)
    {
        if (test == "check")
            continue;
        foreach (var row in Meter.Run(rounds, size, test, Verify))
            Console.WriteLine("RESULT " + JsonSerializer.Serialize(row));
    }
    Verify();
    return Results.NoContent();
});
await app.StartAsync();
try
{
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromMinutes(4),
    };
    int count = rounds == 0 ? 4 : 1;
    for (int i = 0; i < count; i++)
    {
        using var resp = await client.GetAsync(app.Urls.Single() + "/scope").ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }
    if (requests != count)
        throw new InvalidOperationException("Wrong request count.");
}
finally
{
    await app.StopAsync();
}

static class Meter
{
    static readonly AsyncLocal<object> Probe = new();
    static readonly object Marker = new();

    internal static int Next()
    {
        var outer = ExecutionContext.Capture()!;
        var start = GC.GetAllocatedBytesForCurrentThread();
        Probe.Value = Marker;
        var delta = GC.GetAllocatedBytesForCurrentThread() - start;
        ExecutionContext.Restore(outer);
        return checked((int)delta);
    }

    internal static IEnumerable<object> Run(int rounds, int size, string test, Action verify)
    {
        bool same = test == "same",
            put = test == "put";
        int depth = test == "nested" ? 4 : 1;
        int n = size / depth;
        int cap = 65536;
        var keys = Enumerable.Range(0, 2 * cap + n).Select(i => new Key(i)).ToArray();
        using var process = Process.GetCurrentProcess();
        for (int round = 0; round < rounds; round++)
        {
            var caches = new ILoadingCache<Key, Key>[depth];
            for (int layer = depth - 1; layer >= 0; layer--)
            {
                int level = layer;
                var c = CacheBuilder
                    .CreateWeighted<Key, Key>(2 * cap, 2 * cap, static (_, _) => 2)
                    .RecordStatistics()
                    .ExpireAfterWrite(TimeSpan.FromHours(1))
                    .BuildLoading(
                        level == depth - 1
                            ? static k =>
                            {
                                k.Calls++;
                                return k;
                            }
                            : k =>
                            {
                                k.Calls++;
                                return caches[level + 1].Get(k);
                            }
                    );
                caches[layer] = c;
                for (int i = 0; i < 2 * cap; i++)
                    c.Put(keys[i], keys[i]);
                c.CleanUp();
            }
            var first = caches[0];
            var repeated = keys[2 * cap];
            verify();
            long misses = 0;
            var cpu = process.TotalProcessorTime;
            var gc = GC.GetTotalPauseDuration();
            long total = GC.GetTotalAllocatedBytes(false);
            long start = GC.GetAllocatedBytesForCurrentThread();
            long t = Stopwatch.GetTimestamp();
            if (put)
                for (int i = 2 * cap; i < 2 * cap + n; i++)
                    first.Put(keys[i], keys[i]);
            else if (same)
            {
                for (int i = 0; i < n; i++)
                {
                    if (
                        !ReferenceEquals(first.Get(repeated), repeated)
                        || !first.Invalidate(repeated)
                    )
                        throw new InvalidOperationException("Repeat");
                }
            }
            else
                for (int i = 2 * cap; i < 2 * cap + n; i++)
                    if (!ReferenceEquals(first.Get(keys[i]), keys[i]))
                        throw new InvalidOperationException("Value");
            foreach (var c in caches)
                c.CleanUp();
            double ns = Stopwatch.GetElapsedTime(t).TotalNanoseconds / size;
            double alloc = (double)(GC.GetAllocatedBytesForCurrentThread() - start) / size;
            double all = (double)(GC.GetTotalAllocatedBytes(false) - total) / size;
            double pause = (GC.GetTotalPauseDuration() - gc).TotalNanoseconds / size;
            double cycles = (process.TotalProcessorTime - cpu).TotalNanoseconds / size;
            verify();
            foreach (var c in caches)
            {
                if (c.EstimatedCount > cap || (!same && c.EstimatedCount != cap))
                    throw new InvalidOperationException("Weight");
                misses += c.Statistics.Misses;
            }
            if (misses != (put ? 0 : size))
                throw new InvalidOperationException("Miss count.");
            for (int i = 2 * cap; i < 2 * cap + n; i++)
            {
                int expected =
                    put ? 0
                    : same ? (i == 2 * cap ? n : 0)
                    : depth;
                if (keys[i].Calls != expected)
                    throw new InvalidOperationException("Call count.");
                keys[i].Calls = 0;
            }
            foreach (var c in caches)
                c.Dispose();
            verify();
            yield return new
            {
                test,
                round,
                depth,
                size,
                misses,
                ns,
                cpu = cycles,
                alloc,
                all,
                pause,
            };
        }
    }
}

sealed class Key(int id)
{
    public override int GetHashCode() => id;

    internal int Calls;
}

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
