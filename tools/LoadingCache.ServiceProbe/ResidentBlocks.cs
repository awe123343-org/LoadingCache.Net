using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LoadingCache.ServiceProbe;

// Short, adjacent blocks share a warmed host and client. This diagnostic
// keeps scheduling delay in the measurement. It cannot qualify the gate.
internal static class ResidentBlocks
{
    private const int Requests = 4 * 1024;

    private sealed class Block(bool right, int count, bool paired)
    {
        internal bool Right => right;
        internal long[] Reads { get; } = Enumerable.Repeat(-1L, count).ToArray();

        // Adjacent requests each take one arm. Reverse ABBA in the
        // paired block so every key takes both arms equally often.
        internal bool[]? Arms { get; } = paired ? new bool[count] : null;
        internal TimeSpan CpuStart;

        internal bool Select(int index)
        {
            if (Arms is null)
                return Right;
            bool selected = Right ^ ((index & 3) is 1 or 2);
            Arms[index] = selected;
            return selected;
        }
    }

    internal static void Map(
        WebApplication app,
        TenantConfig[] values,
        IAsyncLoadingCache<int, TenantConfig>? cache,
        ProcessCpuClock clock,
        Func<IAsyncLoadingCache<int, TenantConfig>, Task<DrainEvidence>> drain,
        Func<long> loads,
        string backend,
        string expiry,
        bool statistics,
        int pairs,
        bool paired,
        string cacheHash,
        string probeHash
    )
    {
        Block? active = null;
        int opened = 0;
        app.MapPost("/open/{arm:int}/{count:int}", (int arm, int count) =>
        {
            int sequence = Volatile.Read(ref opened);
            if (
                arm is not (0 or 1)
                || count is < 1 or > 120_000
                || sequence >= 2 * pairs + 3
                || (sequence >= 3 && count != Requests)
            )
                return Results.BadRequest();
            var b = new Block(arm == 1, count, paired);
            b.CpuStart = clock.Read();
            if (Interlocked.CompareExchange(ref active, b, null) is not null)
                return Results.Conflict();
            if (Interlocked.CompareExchange(ref opened, sequence + 1, sequence) != sequence)
            {
                Interlocked.CompareExchange(ref active, null, b);
                return Results.Conflict();
            }
            return Results.Ok();
        });
        app.MapGet(
            "/sample/{key:int}/{index:int}",
            async (int key, int index, HttpContext context) =>
            {
                var b = Volatile.Read(ref active);
                if (
                    b is null
                    || (uint)index >= (uint)b.Reads.Length
                    || key != index % values.Length
                )
                    return Results.BadRequest();
                var selected = b.Select(index) ? cache : null;
                long start = Stopwatch.GetTimestamp();
                var value = selected is null
                    ? values[key]
                    : await selected.GetAsync(key, context.RequestAborted).ConfigureAwait(false);
                long elapsed = Stopwatch.GetTimestamp() - start;
                if (Interlocked.CompareExchange(ref b.Reads[index], elapsed, -1) != -1)
                    return Results.Conflict();
                return Results.Json(value);
            }
        );
        app.MapPost("/close", async () =>
        {
            var b = Volatile.Read(ref active);
            if (b is null)
                return Results.BadRequest();
            DrainEvidence? settled =
                (b.Right || (paired && b.Reads.Length > 1)) && cache is not null
                    ? await drain(cache).ConfigureAwait(false)
                    : null;
            double cpuUs = (clock.Read() - b.CpuStart).TotalMicroseconds;
            if (
                Array.IndexOf(b.Reads, -1L) >= 0
                || Interlocked.CompareExchange(ref active, null, b) != b
            )
                return Results.Conflict();
            return Results.Json(
                new
                {
                    b.Right,
                    b.Arms,
                    b.Reads,
                    pid = Environment.ProcessId,
                    cacheHash,
                    probeHash,
                    cpuUs,
                    backend,
                    expiry,
                    statistics,
                    settled,
                    loads = loads(),
                    frequency = Stopwatch.Frequency,
                    runtime = RuntimeInformation.FrameworkDescription,
                    serverGc = GCSettings.IsServerGC,
                }
            );
        });
    }

    internal static async Task RunAsync(
        HttpClient client,
        Func<HttpClient, int, Task<Phase>> run,
        string output,
        int rate,
        int warmupSeconds,
        int pairs,
        bool paced,
        bool reverse
    )
    {
        var blocks = new List<object>();
        async Task Measure(int pair, int side, int count)
        {
            using var open = await client
                .PostAsync(FormattableString.Invariant($"/open/{side}/{count}"), null)
                .ConfigureAwait(false);
            open.EnsureSuccessStatusCode();
            var phase = await run(client, count).ConfigureAwait(false);
            using var close = await client.PostAsync("/close", null).ConfigureAwait(false);
            close.EnsureSuccessStatusCode();
            var host = await close.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
            blocks.Add(
                new
                {
                    pair,
                    side,
                    phase,
                    host,
                }
            );
        }
        await Measure(-2, 0, 1).ConfigureAwait(false);
        int first = reverse ? 1 : 0;
        for (int i = 0; i < 2; i++)
            await Measure(-1, first ^ i, checked(rate * warmupSeconds)).ConfigureAwait(false);
        for (int i = 0; i < pairs; i++)
        {
            int side = first ^ (i & 1);
            await Measure(i, side, Requests).ConfigureAwait(false);
            await Measure(i, 1 - side, Requests).ConfigureAwait(false);
        }
        await File.WriteAllTextAsync(
                output,
                JsonSerializer.Serialize(
                    new
                    {
                        diagnostic = "resident-blocks",
                        rate,
                        warmupSeconds,
                        pairs,
                        paced,
                        reverse,
                        frequency = Stopwatch.Frequency,
                        blocks,
                    }
                )
            )
            .ConfigureAwait(false);
    }
}
