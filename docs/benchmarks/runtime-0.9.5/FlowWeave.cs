using System.Collections.Concurrent;
using LoadingCache;

const int Width = 8,
    Owners = 12,
    Depth = 9,
    Rounds = 48;
var owners = Enumerable
    .Range(0, Owners)
    .Select(_ => new LoadChainContext<string>(StringComparer.OrdinalIgnoreCase))
    .ToArray();
var tokens = Enumerable
    .Range(0, 16)
    .Select(_ => new AsyncLocal<object> { Value = new object() })
    .ToArray();
string[] names = Enumerable.Range(0, Depth * 2).Select(i => "item" + i).ToArray();
string[] upper = names.Select(k => k.ToUpperInvariant()).ToArray();
var index = upper
    .Select(k => BulkKeyIndex<string>.FromDistinct([k], StringComparer.OrdinalIgnoreCase))
    .ToArray();
var gate = new Barrier(Width);
var errors = new ConcurrentQueue<Exception>();
var saved = new Capture[Width, Rounds];
int checks = 0,
    rejected = 0;
void Verify(uint[] expected)
{
    for (int i = 0; i < owners.Length; i++)
    {
        var domain = owners[i];
        if ((domain.Current == null) != (expected[i] == 0))
            throw new InvalidOperationException("Presence");
        for (int j = 0; j < names.Length; j++)
        {
            bool requested = (expected[i] & (1u << j)) != 0;
            if (domain.Contains(upper[j]) != requested || domain.Overlaps(index[j]) != requested)
                throw new InvalidOperationException($"Ownership {i}/{j}");
        }
    }
    Interlocked.Increment(ref checks);
}
void Recurse(int thread, int round, int depth, uint[] state, Random random)
{
    int id =
        depth == 0 ? thread
        : depth == 1 ? Width
        : random.Next(Owners);
    var target = owners[id];
    int key = depth * 2;
    bool bulk = (round + depth) % 3 == 0;
    string[] input = [names[key], names[key + 1]];
    using (
        bulk
            ? target.EnterBulk(
                input,
                BulkKeyIndex<string>.FromDistinct(input, StringComparer.OrdinalIgnoreCase)
            )
            : target.Enter(input[0])
    )
    {
        if (depth == 0 && round == 0 && !gate.SignalAndWait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("Owner barrier.");
        state[id] |= (bulk ? 3u : 1u) << key;
        Verify(state);
        try
        {
            using var duplicate = target.Enter(upper[key]);
            throw new InvalidOperationException("Recursion was allowed.");
        }
        catch (LoadingCacheReentrancyException)
        {
            Interlocked.Increment(ref rejected);
        }
        if (depth % 3 == 1)
            tokens[thread].Value = new object();
        if (depth < Depth - 1)
            Recurse(thread, round, depth + 1, state, random);
        else
            saved[thread, round] = new(
                ExecutionContext.Capture()!,
                (uint[])state.Clone(),
                tokens[thread].Value!
            );
        Verify(state);
        state[id] &= ~(3u << key);
    }
    Verify(state);
}
void Together(Action<int> test)
{
    var threads = Enumerable
        .Range(0, Width)
        .Select(i => new Thread(() =>
        {
            try
            {
                test(i);
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        }))
        .ToArray();
    foreach (var thread in threads)
        thread.Start();
    foreach (var thread in threads)
        if (!thread.Join(TimeSpan.FromSeconds(45)))
            throw new TimeoutException();
    if (!errors.IsEmpty)
        throw new AggregateException(errors);
}
Together(i =>
{
    var random = new Random(2101927 + i);
    uint[] expected = new uint[Owners];
    for (int r = 0; r < Rounds; r++)
        Recurse(i, r, 0, expected, random);
});
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
Together(i =>
{
    var active = (i + 1) % Owners;
    using var other = owners[active].Enter(names[0]);
    var current = ExecutionContext.Capture();
    uint[] expected = new uint[Owners];
    expected[active] = 1;
    for (int r = 0; r < Rounds; r++)
    {
        int from = (i + 3) % Width;
        Capture old = saved[from, Rounds - 1 - r];
        ExecutionContext.Run(
            old.Context,
            _ =>
            {
                Verify(old.State);
                if (!ReferenceEquals(tokens[from].Value, old.Expected))
                    throw new InvalidOperationException("Expired tenant");
                using var nested = owners[Width].Enter("additional");
                if (!owners[Width].Contains("ADDITIONAL"))
                    throw new InvalidOperationException("Missing nested");
                Verify(old.State);
            },
            null
        );
        if (!ReferenceEquals(current, ExecutionContext.Capture()))
            throw new InvalidOperationException("Restore");
        Verify(expected);
    }
});
if (rejected != Width * Rounds * Depth || checks != Width * Rounds * (3 * Depth + 3))
    throw new InvalidOperationException("Counts");
Console.WriteLine(
    $"Replayed {Width * Rounds} contexts, {checks} model checks, {rejected} rejections"
);

sealed record Capture(ExecutionContext Context, uint[] State, object Expected);
