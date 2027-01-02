using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime;
using System.Text.Json;
using System.Text.Json.Serialization;

// One arrival clock and two independent connection pools. Every scheduled
// request visits both servers, including warmup. Neither response gates a send.
if (
    args.Length is not (6 or 7)
    || args[3] is not ("0" or "1")
    || (args.Length == 7 && args[6] != "--paced")
)
    throw new ArgumentException("Use urlA urlB output reverse warmupSeconds seconds [--paced].");
bool paced = args.Length == 7;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
using var first = Open(args[0]);
using var second = Open(args[1]);
HttpClient[] clients = [first, second];
int reverse = int.Parse(args[3], CultureInfo.InvariantCulture);
int warmupSeconds = int.Parse(args[4], CultureInfo.InvariantCulture);
int seconds = int.Parse(args[5], CultureInfo.InvariantCulture);
const int rate = 2000;
if (warmupSeconds <= 0 || seconds <= 0 || first.BaseAddress == second.BaseAddress)
    throw new ArgumentException("Expected two hosts and positive durations.");

var ready = await Dispatch(1);
var warm = await Dispatch(checked(warmupSeconds * rate));
await Task.WhenAll(clients.Select(Begin));
var measured = await Dispatch(checked(seconds * rate));
var results = await Task.WhenAll(clients.Select(End));
await File.WriteAllTextAsync(
    args[2],
    JsonSerializer.Serialize(
        Enumerable
            .Range(0, 2)
            .Select(side => new
            {
                side,
                reverse,
                rate,
                warmupSeconds,
                seconds,
                maxPending = 256,
                timeoutMilliseconds = 5000,
                paced,
                runtime = Environment.Version.ToString(),
                serverGc = GCSettings.IsServerGC,
                stopwatchFrequency = Stopwatch.Frequency,
                readiness = ready[side],
                warmup = warm[side],
                measured = measured[side],
                server = results[side],
            })
    )
);

async Task<Phase[]> Dispatch(int count)
{
    var a = new Lane(first, count);
    var b = new Lane(second, count);
    long origin = Stopwatch.GetTimestamp();
    for (int i = 0; i < count; ++i)
    {
        long due = origin + (long)((double)i * Stopwatch.Frequency / rate);
        if (paced)
        {
            while (Stopwatch.GetTimestamp() < due)
                Thread.SpinWait(32);
        }
        else
        {
            while (Stopwatch.GetTimestamp() < due)
                await Task.Delay(1).ConfigureAwait(false);
        }
        // A first, B first, B first, A first. Invert on the middle repetition.
        if (((i ^ (i >> 1) ^ reverse) & 1) == 0)
        {
            a.Start(i, due);
            b.Start(i, due);
        }
        else
        {
            b.Start(i, due);
            a.Start(i, due);
        }
    }
    return await Task.WhenAll(a.Finish(origin), b.Finish(origin)).ConfigureAwait(false);
}

static HttpClient Open(string url)
{
    var endpoint = new Uri(url, UriKind.Absolute);
    if (!endpoint.IsLoopback || endpoint.Scheme != Uri.UriSchemeHttp)
        throw new ArgumentException(
            "Use the local HTTP endpoint supplied by the probe.",
            nameof(url)
        );
    return new HttpClient(
        new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 256 }
    )
    {
        BaseAddress = endpoint,
        Timeout = Timeout.InfiniteTimeSpan,
    };
}
static async Task Begin(HttpClient client)
{
    using var res = await client.PostAsync("/begin", null).ConfigureAwait(false);
    res.EnsureSuccessStatusCode();
}
static async Task<JsonElement> End(HttpClient client)
{
    using var res = await client.PostAsync("/end", null).ConfigureAwait(false);
    res.EnsureSuccessStatusCode();
    return await res.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
}

internal sealed record TenantConfig(int TenantId, string Value);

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

internal sealed class Lane(HttpClient client, int count)
{
    private readonly long[] _ticks = new long[count];
    private readonly long[] _dispatch = new long[count];
    private readonly int[] _inFlight = new int[count];
    private readonly string[] _outcomes = new string[count];
    private readonly Task[] _calls = new Task[count];
    private int _pending;

    public void Start(int index, long scheduled)
    {
        _dispatch[index] = Stopwatch.GetTimestamp() - scheduled;
        _inFlight[index] = Volatile.Read(ref _pending);
        if (_inFlight[index] >= 256)
        {
            _outcomes[index] = "rejected";
            _ticks[index] = Stopwatch.GetTimestamp() - scheduled;
            _calls[index] = Task.CompletedTask;
            return;
        }
        Interlocked.Increment(ref _pending);
        _calls[index] = Send(index, scheduled);
    }

    public async Task<Phase> Finish(long origin)
    {
        await Task.WhenAll(_calls).ConfigureAwait(false);
        long[] success = [.. _ticks.Where((_, i) => _outcomes[i] == "completed").Order()];
        return new Phase(
            count,
            success.Length,
            _outcomes.Count(x => x == "rejected"),
            _outcomes.Count(x => x == "timeout"),
            _outcomes.Count(x => x == "failed"),
            Percentile(success, 0.5),
            Percentile(success, 0.99),
            Stopwatch.GetElapsedTime(origin).TotalSeconds,
            _ticks,
            _outcomes,
            _dispatch,
            _inFlight
        );
    }

    private static double? Percentile(long[] samples, double percentile) =>
        samples.Length == 0
            ? null
            : samples[
                Math.Clamp(
                    (int)Math.Ceiling(samples.Length * percentile) - 1,
                    0,
                    samples.Length - 1
                )
            ] * (1_000_000d / Stopwatch.Frequency);

    private async Task Send(int index, long scheduled)
    {
        try
        {
            double remaining = 5000 - Stopwatch.GetElapsedTime(scheduled).TotalMilliseconds;
            if (remaining <= 0)
            {
                _outcomes[index] = "timeout";
                return;
            }
            using var cancellation = new CancellationTokenSource(
                TimeSpan.FromMilliseconds(remaining)
            );
            int key = index % 1024;
            using HttpResponseMessage response = await client
                .GetAsync(
                    new Uri(
                        $"/config/{key.ToString(CultureInfo.InvariantCulture)}",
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
                || value.Value.Length != 1024
                || value.Value.Any(character => character != 'x')
            )
                throw new InvalidOperationException("Response differs from the preloaded config.");
            _outcomes[index] = "completed";
        }
        catch (OperationCanceledException)
        {
            _outcomes[index] = "timeout";
        }
        catch (Exception exception)
            when (exception is HttpRequestException or JsonException or InvalidOperationException)
        {
            _outcomes[index] = "failed";
        }
        finally
        {
            _ticks[index] = Stopwatch.GetTimestamp() - scheduled;
            Interlocked.Decrement(ref _pending);
        }
    }
}
