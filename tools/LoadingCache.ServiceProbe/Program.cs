using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LoadingCache;
using LoadingCache.ServiceProbe;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

if (args.Contains("--loading-profile", StringComparer.Ordinal))
{
    await LoadingProfile.RunAsync(args).ConfigureAwait(false);
    return;
}

const int capacity = 1024;
const int payloadCharacters = 1024;
string mode = Read("--mode", "server");
string backend = Read("--backend", "control");
string expiry = Read("--expiry", "ttl");
bool statistics = args.Contains("--statistics", StringComparer.Ordinal);
bool mixed = args.Contains("--mixed", StringComparer.Ordinal);
bool paced = args.Contains("--paced", StringComparer.Ordinal);
int pairs = ReadInt("--block-pairs", 0, 0, 64);
bool recordDispatch =
    mixed || paced || pairs != 0 || args.Contains("--record-dispatch", StringComparer.Ordinal);
int rate = ReadInt("--rate", 2000, 1, 100000);
int seconds = ReadInt("--seconds", 30, 1, 300);
int warmupSeconds = ReadInt("--warmup-seconds", 10, 1, 60);
int maxPending = ReadInt("--max-pending", 256, 1, 4096);
int timeoutMilliseconds = ReadInt("--timeout-ms", 5000, 1, 60000);
if (
    pairs > 0
    && (
        mixed
        || rate != 2000
        || maxPending != 256
        || timeoutMilliseconds != 5000
        || (mode == "client" && !paced)
    )
)
    throw new ArgumentException("The resident crossover requires its fixed paced profile.");
string output = Read("--output", "service-result.json");
if (mixed && mode == "server")
{
    await MixedTraffic
        .ServeAsync(
            backend,
            expiry,
            Read("--ready-file", "service-ready.txt"),
            Read("--origin", ""),
            checked(rate * seconds),
            DrainCache
        )
        .ConfigureAwait(false);
    return;
}
if (
    mode is not ("server" or "client")
    || backend is not ("control" or "cache")
    || expiry is not ("ttl" or "tti")
)
{
    throw new ArgumentException("Expected server/client, control/cache, and ttl/tti.");
}

if (mode == "client")
{
    await RunClient().ConfigureAwait(false);
    return;
}

TenantConfig[] values =
[
    .. Enumerable
        .Range(0, capacity)
        .Select(key => new TenantConfig(key, new string('x', payloadCharacters))),
];
long loads = 0;
IAsyncLoadingCache<int, TenantConfig>? cache = null;
if (backend == "cache")
{
    var cacheBuilder = CacheBuilder
        .Create<int, TenantConfig>(capacity)
        .MaxConcurrentLoads(16)
        .MaxPendingLoadKeys(16);
    if (expiry == "ttl")
        cacheBuilder.ExpireAfterWrite(TimeSpan.FromMinutes(30));
    else
        cacheBuilder.ExpireAfterAccess(TimeSpan.FromMinutes(10));
    if (statistics)
        cacheBuilder.RecordStatistics();
    cache = cacheBuilder.BuildAsyncLoading(
        (key, _) =>
        {
            Interlocked.Increment(ref loads);
            return Task.FromResult(values[key]);
        }
    );
    foreach (TenantConfig value in values)
        cache.Put(value.TenantId, value);
    cache.CleanUp();
}

var builder = WebApplication.CreateSlimBuilder(
    new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory }
);
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using WebApplication app = builder.Build();
using ProcessCpuClock cpuClock = new();
if (pairs > 0)
{
    ResidentBlocks.Map(
        app,
        values,
        cache,
        cpuClock,
        DrainCache,
        () => Interlocked.Read(ref loads),
        backend,
        expiry,
        statistics,
        pairs,
        args.Contains("--paired-requests", StringComparer.Ordinal),
        Hash(typeof(CacheBuilder).Assembly.Location),
        Hash(typeof(TenantConfig).Assembly.Location)
    );
    await ServeAsync().ConfigureAwait(false);
    return;
}

Func<TimeSpan> readCpuTime = cpuClock.Read;
TimeSpan cpuStart = TimeSpan.Zero;
long wallStart = 0;
long requestCount = 0;
long requestsAtStart = 0;
int state = 0;
app.MapGet("/config/{key:int}", async (int key, HttpContext context) =>
{
    if ((uint)key >= capacity || Volatile.Read(ref state) == 2)
        return Results.BadRequest();
    TenantConfig value = cache is null
        ? values[key]
        : await cache.GetAsync(key, context.RequestAborted).ConfigureAwait(false);
    Interlocked.Increment(ref requestCount);
    return Results.Json(value);
});
app.MapPost("/begin", async () =>
{
    if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
        throw new InvalidOperationException("Measurement already started.");
    if (cache is not null)
        await DrainCache(cache).ConfigureAwait(false);
    requestsAtStart = Interlocked.Read(ref requestCount);
    cpuStart = readCpuTime();
    wallStart = Stopwatch.GetTimestamp();
    return Results.Ok();
});
app.MapPost("/end", async () =>
{
    if (Interlocked.CompareExchange(ref state, 2, 1) != 1)
        throw new InvalidOperationException("Measurement is not active.");
    long drainStart = Stopwatch.GetTimestamp();
    DrainEvidence? drain = null;
    if (cache is not null)
    {
        drain = await DrainCache(cache).ConfigureAwait(false);
        await cache.DisposeAsync().ConfigureAwait(false);
    }
    double cpuSeconds = (readCpuTime() - cpuStart).TotalSeconds;
    return Results.Json(
        new
        {
            schemaVersion = 1,
            backend,
            expiry,
            statistics,
            capacity,
            payloadCharacters,
            lookupsPerRequest = 1,
            loaderServiceTimeMilliseconds = 0,
            expectedLoads = 0,
            actualLoads = Interlocked.Read(ref loads),
            requestsBeforeMeasurement = requestsAtStart,
            measuredRequests = Interlocked.Read(ref requestCount) - requestsAtStart,
            cpuSeconds,
            wallSecondsIncludingDrain = Stopwatch.GetElapsedTime(wallStart).TotalSeconds,
            drainSeconds = Stopwatch.GetElapsedTime(drainStart).TotalSeconds,
            drain,
            runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            os = RuntimeInformation.OSDescription,
            logicalProcessors = Environment.ProcessorCount,
            serverGc = System.Runtime.GCSettings.IsServerGC,
            argv = Environment.GetCommandLineArgs(),
            cacheAssemblySha256 = Hash(typeof(CacheBuilder).Assembly.Location),
            probeAssemblySha256 = Hash(typeof(TenantConfig).Assembly.Location),
            coreLibrarySha256 = Hash(typeof(object).Assembly.Location),
            aspNetCoreAssemblySha256 = Hash(typeof(WebApplication).Assembly.Location),
        }
    );
});
await ServeAsync().ConfigureAwait(false);
return;

async Task ServeAsync()
{
    await app.StartAsync().ConfigureAwait(false);
    try
    {
        string address = app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        await File.WriteAllTextAsync(Read("--ready-file", "service-ready.txt"), address)
            .ConfigureAwait(false);
        await app.WaitForShutdownAsync().ConfigureAwait(false);
    }
    finally
    {
        if (cache is not null)
            await cache.DisposeAsync().ConfigureAwait(false);
    }
}

async Task RunClient()
{
    using var handler = new SocketsHttpHandler();
    if (mixed || pairs > 0)
        handler.UseProxy = false;
    handler.MaxConnectionsPerServer = maxPending;
    using var client = new HttpClient(handler);
    client.BaseAddress = new Uri(Read("--url", "http://127.0.0.1:5000"), UriKind.Absolute);
    client.Timeout = Timeout.InfiniteTimeSpan;
    if (pairs > 0)
    {
        await ResidentBlocks
            .RunAsync(
                client,
                RunPhase,
                output,
                rate,
                warmupSeconds,
                pairs,
                paced,
                ReadInt("--reverse", 0, 0, 1) != 0
            )
            .ConfigureAwait(false);
        return;
    }
    // A bound port does not establish that the first complete HTTP/JSON
    // exchange can finish before a full arrival window. Validate one request
    // on this connection pool, then start the entire fixed warmup schedule.
    Phase readiness = await RunPhase(client, 1).ConfigureAwait(false);
    Phase warmup = await RunPhase(client, checked(rate * warmupSeconds)).ConfigureAwait(false);
    using (HttpResponseMessage begin = await client.PostAsync("/begin", null).ConfigureAwait(false))
        begin.EnsureSuccessStatusCode();
    Phase measured = await RunPhase(client, checked(rate * seconds)).ConfigureAwait(false);
    using HttpResponseMessage end = await client.PostAsync("/end", null).ConfigureAwait(false);
    end.EnsureSuccessStatusCode();
    JsonElement server = await end.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
    await File.WriteAllTextAsync(
            output,
            JsonSerializer.Serialize(
                new
                {
                    schemaVersion = 1,
                    argv = Environment.GetCommandLineArgs(),
                    rate,
                    seconds,
                    warmupSeconds,
                    maxPending,
                    timeoutMilliseconds,
                    mixed,
                    paced,
                    stopwatchFrequency = Stopwatch.Frequency,
                    model = "fixed open-loop arrival; latency from scheduled arrival through complete response validation; failed outcomes retained",
                    readiness,
                    warmup,
                    measured,
                    server,
                }
            )
        )
        .ConfigureAwait(false);
}

async Task<Phase> RunPhase(HttpClient client, int offered)
{
    long[] elapsedTicks = new long[offered];
    long[]? dispatch = recordDispatch ? new long[offered] : null;
    int[]? pending = recordDispatch ? new int[offered] : null;
    string[] outcomes = new string[offered];
    Task[] requests = new Task[offered];
    PhaseConcurrency concurrency = new();
    long origin = Stopwatch.GetTimestamp();
    for (int index = 0; index < offered; index++)
    {
        long scheduled = origin + (long)((double)index * Stopwatch.Frequency / rate);
        if (paced)
        {
            // Diagnostic client only. The published gate keeps its original
            // pacing and includes all dispatch time in both modes.
            while (Stopwatch.GetTimestamp() < scheduled)
                Thread.SpinWait(32);
        }
        else
        {
            while (Stopwatch.GetTimestamp() < scheduled)
                await Task.Delay(1).ConfigureAwait(false);
        }
        if (dispatch is not null)
            dispatch[index] = Stopwatch.GetTimestamp() - scheduled;
        int active = Volatile.Read(ref concurrency.Pending);
        if (pending is not null)
            pending[index] = active;
        if (active >= maxPending)
        {
            outcomes[index] = "rejected";
            elapsedTicks[index] = Stopwatch.GetTimestamp() - scheduled;
            requests[index] = Task.CompletedTask;
            continue;
        }
        Interlocked.Increment(ref concurrency.Pending);
        requests[index] = Send(index, scheduled);
    }
    await Task.WhenAll(requests).ConfigureAwait(false);
    long[] successfulTicks =
    [
        .. elapsedTicks.Where((_, index) => outcomes[index] == "completed").Order(),
    ];
    return new Phase(
        offered,
        outcomes.Count(value => value == "completed"),
        outcomes.Count(value => value == "rejected"),
        outcomes.Count(value => value == "timeout"),
        outcomes.Count(value => value == "failed"),
        Percentile(successfulTicks, 0.5),
        Percentile(successfulTicks, 0.99),
        Stopwatch.GetElapsedTime(origin).TotalSeconds,
        elapsedTicks,
        outcomes,
        dispatch,
        pending
    );

    async Task Send(int index, long scheduled)
    {
        try
        {
            double remaining =
                timeoutMilliseconds - Stopwatch.GetElapsedTime(scheduled).TotalMilliseconds;
            if (remaining <= 0)
            {
                outcomes[index] = "timeout";
                return;
            }
            using var cancellation = new CancellationTokenSource(
                TimeSpan.FromMilliseconds(remaining)
            );
            int key = mixed ? MixedTraffic.Key(index) : index % capacity;
            using HttpResponseMessage response = await client
                .GetAsync(
                    new Uri(
                        mixed ? FormattableString.Invariant($"/config/{key}/{index}")
                            : pairs > 0 ? FormattableString.Invariant($"/sample/{key}/{index}")
                            : $"/config/{key.ToString(CultureInfo.InvariantCulture)}",
                        UriKind.Relative
                    ),
                    cancellation.Token
                )
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            TenantConfig? value = await response
                .Content.ReadFromJsonAsync<TenantConfig>(cancellation.Token)
                .ConfigureAwait(false);
            if (
                value is null
                || value.TenantId != key
                || value.Value.Length != (mixed ? MixedTraffic.Length(key) : payloadCharacters)
                || value.Value.Any(character => character != 'x')
            )
                throw new InvalidOperationException("Response differs from the preloaded config.");
            outcomes[index] = "completed";
        }
        catch (OperationCanceledException)
        {
            outcomes[index] = "timeout";
        }
        catch (Exception exception)
            when (exception is HttpRequestException or JsonException or InvalidOperationException)
        {
            outcomes[index] = "failed";
        }
        finally
        {
            elapsedTicks[index] = Stopwatch.GetTimestamp() - scheduled;
            Interlocked.Decrement(ref concurrency.Pending);
        }
    }
}

static async Task<DrainEvidence> DrainCache<T>(IAsyncLoadingCache<int, T> valueCache)
    where T : class
{
    CacheStatistics initial = valueCache.Statistics;
    var watch = Stopwatch.StartNew();
    int attempts = 0;
    while (true)
    {
        valueCache.CleanUp();
        attempts++;
        CacheStatistics snapshot = valueCache.Statistics;
        if (IsQuiescent(snapshot))
        {
            // There are no producers after the client has awaited every response. A worker
            // can consume its final queue slot before applying it. This second CleanUp takes
            // the engine coordination lock after that observation, joining any such policy
            // application before the final zero-backlog snapshot. Dispose is not the drain.
            valueCache.CleanUp();
            snapshot = valueCache.Statistics;
            CacheNotificationStatistics notifications = valueCache.NotificationStatistics;
            if (IsQuiescent(snapshot) && notifications is { Queued: 0, HandlerRunning: false })
                return new DrainEvidence(initial, snapshot, attempts, watch.Elapsed.TotalSeconds);
        }
        if (watch.Elapsed.TotalSeconds >= 30)
            throw new TimeoutException("Cache maintenance did not quiesce before CPU sampling.");
        await Task.Yield();
    }

    static bool IsQuiescent(CacheStatistics snapshot) =>
        snapshot
            is {
                InFlightLoads: 0,
                MaintenanceBacklog: 0,
                WriteBufferBacklog: 0,
                MaintenanceFaults: 0,
            };
}

static double? Percentile(long[] samples, double percentile) =>
    samples.Length == 0
        ? null
        : samples[
            Math.Clamp((int)Math.Ceiling(samples.Length * percentile) - 1, 0, samples.Length - 1)
        ] * (1_000_000d / Stopwatch.Frequency);
static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
string Read(string option, string fallback)
{
    int index = Array.IndexOf(args, option);
    return index < 0 ? fallback
        : index + 1 < args.Length ? args[index + 1]
        : throw new ArgumentException($"Missing value after {option}.");
}
int ReadInt(string option, int fallback, int minimum, int maximum)
{
    if (
        !int.TryParse(
            Read(option, fallback.ToString(CultureInfo.InvariantCulture)),
            CultureInfo.InvariantCulture,
            out int value
        )
        || value < minimum
        || value > maximum
    )
        throw new ArgumentOutOfRangeException(option, $"Expected {minimum} through {maximum}.");
    return value;
}

internal sealed record TenantConfig(int TenantId, string Value);

internal sealed record DrainEvidence(
    [property: JsonInclude] CacheStatistics Initial,
    [property: JsonInclude] CacheStatistics Final,
    [property: JsonInclude] int Attempts,
    [property: JsonInclude] double Seconds
);

internal sealed record Phase(
    [property: JsonInclude] int Offered,
    [property: JsonInclude] int Completed,
    [property: JsonInclude] int Rejected,
    [property: JsonInclude] int Timeout,
    [property: JsonInclude] int Failed,
    [property: JsonInclude] double? P50Microseconds,
    [property: JsonInclude] double? P99Microseconds,
    [property: JsonInclude] double WallSecondsIncludingDrain,
    [property: JsonInclude] long[] LatencyTicks,
    [property: JsonInclude] string[] Outcomes,
    [property: JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        long[]? DispatchTicks,
    [property: JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int[]? PendingAtDispatch
);

internal sealed class ProcessCpuClock : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();

    internal TimeSpan Read()
    {
        _process.Refresh();
        return _process.TotalProcessorTime;
    }

    public void Dispose() => _process.Dispose();
}

internal sealed class PhaseConcurrency
{
    internal int Pending;
}
