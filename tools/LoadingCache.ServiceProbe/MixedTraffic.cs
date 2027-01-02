using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace LoadingCache.ServiceProbe;

// The client, service and HTTP origin are separate processes. The client
// reuses the resident probe's open-loop schedule and outcome accounting.
internal static class MixedTraffic
{
    private const int Keys = 8192;
    private const int Hot = 256;
    private const int Capacity = 1024;
    private const int Units = 2304;
    private const int Limit = 64;
    private const int OriginMilliseconds = 4;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(4);

    // Keep timestamps on the exact response shared by the owner and its
    // waiters. The internal fields never enter the JSON response.
    internal sealed record Fetch(int TenantId, string Value)
    {
        internal long Started;
        internal long Finished;
    }

    // Each group has a four-way fan-in, eight new keys and 52 hot lookups.
    internal static int Key(int index)
    {
        int slot = index % 64;
        return slot < 12
            ? Hot + (index / 64 * 9 + Math.Max(0, slot - 3)) % (Keys - Hot)
            : (int)(unchecked((uint)index * 2654435769U) >> 24);
    }

    internal static int Length(int key) => 512 * (1 + key % 4);

    internal static async Task ServeAsync(
        string role,
        string expiry,
        string ready,
        string origin,
        int offered,
        Func<IAsyncLoadingCache<int, Fetch>, Task<DrainEvidence>> drain
    )
    {
        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory }
        );
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication app = builder.Build();
        if (role == "origin")
        {
            MapOrigin(app);
            await RunAsync(app, ready).ConfigureAwait(false);
            return;
        }

        if (role != "cache" || expiry is not ("ttl" or "variable"))
            throw new ArgumentException("Expected cache or origin and ttl or variable.");
        var address = new Uri(origin, UriKind.Absolute);
        if (!address.IsLoopback || address.Scheme != Uri.UriSchemeHttp)
            throw new ArgumentException("The origin must be a loopback HTTP service.");
        using var http = new HttpClient(
            new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }
        )
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(5),
        };
        var policy = CacheBuilder
            .CreateWeighted<int, Fetch>(Units, Capacity, static (_, value) =>
                value.Value.Length / 512
            )
            .MaxConcurrentLoads(Limit)
            .MaxPendingLoadKeys(Limit)
            .RecordStatistics();
        if (expiry == "ttl")
            policy.ExpireAfterWrite(Lifetime);
        else
            policy.ExpireAfter(new Renew());

        long loads = 0;
        int state = 0;
        int backendCount = 0;
        var backend = new long[offered];
        await using var cache = policy.BuildAsyncLoading(
            async (key, token) =>
            {
                Interlocked.Increment(ref loads);
                long started = Stopwatch.GetTimestamp();
                var route = new Uri(
                    "/config/" + key.ToString(CultureInfo.InvariantCulture),
                    UriKind.Relative
                );
                var value = await http.GetFromJsonAsync<Fetch>(route, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Missing configuration.");
                value.Started = started;
                value.Finished = Stopwatch.GetTimestamp();
                if (Volatile.Read(ref state) == 1)
                    backend[Interlocked.Increment(ref backendCount) - 1] = value.Finished - started;
                return value;
            }
        );

        using var cpu = new ProcessCpuClock();
        TimeSpan cpuStart = default;
        TimeSpan pauseStart = default;
        int gen0 = 0,
            gen1 = 0,
            gen2 = 0;
        long allocated = 0;
        long[] lookups = new long[offered];
        long[] beforeOrigin = new long[offered];
        long[] originOverlap = new long[offered];
        bool[] immediate = new bool[offered];
        int count = 0;
        long loadsBefore = 0;
        CacheStatistics before = default;
        app.MapGet(
            "/config/{key:int}/{index:int}",
            async (int key, int index, HttpContext context) =>
            {
                int phase = Volatile.Read(ref state);
                if (
                    (uint)key >= Keys
                    || phase == 2
                    || (uint)index >= (uint)offered
                    || key != Key(index)
                )
                    return Results.BadRequest();
                long start = Stopwatch.GetTimestamp();
                var pending = cache.GetAsync(key, context.RequestAborted);
                bool completed = pending.IsCompletedSuccessfully;
                var result = await pending.ConfigureAwait(false);
                long finish = Stopwatch.GetTimestamp();
                if (phase == 1)
                {
                    Interlocked.Increment(ref count);
                    lookups[index] = finish - start;
                    // A joiner can arrive during the fetch or after it ends.
                    // Partition this request using the same four timestamps.
                    beforeOrigin[index] = Math.Clamp(result.Started - start, 0, finish - start);
                    originOverlap[index] = Math.Max(
                        0,
                        Math.Min(finish, result.Finished) - Math.Max(start, result.Started)
                    );
                    immediate[index] = completed;
                }
                return Results.Json(result);
            }
        );
        app.MapPost("/begin", async () =>
        {
            if (Volatile.Read(ref state) != 0)
                throw new InvalidOperationException("Measurement already started.");
            before = (await drain(cache).ConfigureAwait(false)).Final;
            loadsBefore = Interlocked.Read(ref loads);
            gen0 = GC.CollectionCount(0);
            gen1 = GC.CollectionCount(1);
            gen2 = GC.CollectionCount(2);
            allocated = GC.GetTotalAllocatedBytes(true);
            pauseStart = GC.GetTotalPauseDuration();
            cpuStart = cpu.Read();
            Volatile.Write(ref state, 1);
            return Results.Ok();
        });
        app.MapPost("/end", async () =>
        {
            if (Interlocked.CompareExchange(ref state, 2, 1) != 1)
                throw new InvalidOperationException("Measurement is not active.");
            var end = await drain(cache).ConfigureAwait(false);
            long residents = cache.EstimatedCount;
            long weight = cache.Policy.Eviction!.WeightedSize;
            int reserved = cache.ReservedLoadCount;
            await cache.DisposeAsync().ConfigureAwait(false);
            double cpuSeconds = (cpu.Read() - cpuStart).TotalSeconds;
            double pauseSeconds = (GC.GetTotalPauseDuration() - pauseStart).TotalSeconds;
            long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
            gen2 = GC.CollectionCount(2) - gen2;
            gen1 = GC.CollectionCount(1) - gen1;
            gen0 = GC.CollectionCount(0) - gen0;
            long originLoads = await http.GetFromJsonAsync<long>(
                    new Uri("/count", UriKind.Relative)
                )
                .ConfigureAwait(false);
            return Results.Json(
                new
                {
                    expiry,
                    capacity = Capacity,
                    units = Units,
                    maxLoads = Limit,
                    ttlSeconds = Lifetime.TotalSeconds,
                    originMilliseconds = OriginMilliseconds,
                    residents,
                    weight,
                    reserved,
                    before,
                    end,
                    loadsBefore,
                    loads,
                    originLoads,
                    backend = backend[..backendCount],
                    count,
                    cpuSeconds,
                    pauseSeconds,
                    gen0,
                    gen1,
                    gen2,
                    bytes,
                    lookups,
                    beforeOrigin,
                    originOverlap,
                    immediate,
                    frequency = Stopwatch.Frequency,
                    serverGc = GCSettings.IsServerGC,
                    runtime = RuntimeInformation.FrameworkDescription,
                    assembly = Convert.ToHexString(
                        SHA256.HashData(File.ReadAllBytes(typeof(CacheBuilder).Assembly.Location))
                    ),
                }
            );
        });
        await RunAsync(app, ready).ConfigureAwait(false);
    }

    private static void MapOrigin(WebApplication app)
    {
        var values = Enumerable
            .Range(0, Keys)
            .Select(key => new TenantConfig(key, new string('x', Length(key))))
            .ToArray();
        long count = 0;
        app.MapGet("/config/{key:int}", async (int key, HttpContext context) =>
        {
            if ((uint)key >= Keys)
                return Results.BadRequest();
            Interlocked.Increment(ref count);
            await Task.Delay(OriginMilliseconds, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(values[key]);
        });
        app.MapGet("/count", () => Interlocked.Read(ref count));
    }

    private static async Task RunAsync(WebApplication app, string ready)
    {
        await app.StartAsync().ConfigureAwait(false);
        string address = app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        await File.WriteAllTextAsync(ready, address).ConfigureAwait(false);
        await app.WaitForShutdownAsync().ConfigureAwait(false);
    }

    private sealed class Renew : IExpiry<int, Fetch>
    {
        public TimeSpan ExpireAfterCreate(int key, Fetch value, TimeSpan currentDuration) =>
            Lifetime;

        public TimeSpan ExpireAfterUpdate(int key, Fetch value, TimeSpan currentDuration) =>
            Lifetime;

        public TimeSpan ExpireAfterRead(int key, Fetch value, TimeSpan currentDuration) => Lifetime;
    }
}
