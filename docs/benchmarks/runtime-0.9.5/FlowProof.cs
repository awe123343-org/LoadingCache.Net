using System.Runtime.CompilerServices;
using LoadingCache;

var watchdog = TimeSpan.FromSeconds(15);
var local = new AsyncLocal<string> { Value = "host" };
var stamp = new object();
var tokens = Enumerable
    .Range(0, 15)
    .Select(_ => new AsyncLocal<object> { Value = stamp })
    .ToArray();
var initial = ExecutionContext.Capture();
var caller = Environment.CurrentManagedThreadId;
T Handoff<T>(Func<T> read)
{
    using var ready = new ManualResetEventSlim();
    var task = Task.Run(() =>
    {
        try
        {
            if (Environment.CurrentManagedThreadId == caller)
                throw new InvalidOperationException("The child must be on a different thread.");
            return read();
        }
        finally
        {
            ready.Set();
        }
    });
    if (!ready.Wait(watchdog))
        throw new TimeoutException("Self wait.");
    return task.GetAwaiter().GetResult();
}

// A later loader must not change the answer for a previously captured context.
foreach (string kind in new[] { "thread", "box", "identity", "snapshot" })
{
    var model = new Parent(kind);
    var ambient = ExecutionContext.Capture()!;
    model.Push("A");
    string? direct = Handoff(model.Current);
    var old = ExecutionContext.Capture()!;
    local.Value = "tenant";
    string? changed = Handoff(model.Current);
    ExecutionContext.Restore(ambient);
    model.Push("B");
    string? delayed = Handoff(() =>
    {
        string? seen = null;
        ExecutionContext.Run(old, _ => seen = model.Current(), null);
        return seen;
    });
    ExecutionContext.Restore(ambient);
    var answer = string.Join("/", new[] { direct, changed, delayed }.Select(s => s ?? "-"));
    Console.WriteLine($"{kind} {answer}");
    string expected = kind switch
    {
        "thread" => "-/-/-",
        "box" => "A/A/B",
        "identity" => "A/-/A",
        _ => "A/A/A",
    };
    if (answer != expected)
        throw new InvalidOperationException(answer);
}
if (!ReferenceEquals(initial, ExecutionContext.Capture()))
    throw new InvalidOperationException();
using var left = CacheBuilder
    .Create<string, string>(4096)
    .Comparer(StringComparer.OrdinalIgnoreCase)
    .Build();
using var right = CacheBuilder
    .Create<string, string>(4096)
    .Comparer(StringComparer.OrdinalIgnoreCase)
    .Build();
using var middle = CacheBuilder.Create<int, string>(4096).Build();

bool Reject(string key)
{
    try
    {
        _ = left.GetOrAdd(key, static k => k);
    }
    catch (LoadingCacheReentrancyException)
    {
        return true;
    }
    return false;
}

int rejected = 0;
for (int round = 0; round < 4; round++)
{
    left.Clear();
    right.Clear();
    middle.Clear();
    if (round == 2)
    {
        tokens[0].Value = new object();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
    object? current = tokens[0].Value;
    var entered = ExecutionContext.Capture()!;
    ExecutionContext? old = null;
    string result = left.GetOrAdd("Key", k =>
    {
        if (!Handoff(() => Reject("KEY")))
            throw new InvalidOperationException("Child joined.");
        rejected++;
        var first = ExecutionContext.Capture()!;
        local.Value = "tenant";
        if (!Handoff(() => local.Value == "tenant" && Reject("kEy")))
            throw new InvalidOperationException("Lost on mutation.");
        rejected++;
        old = ExecutionContext.Capture()!;
        ExecutionContext.Restore(first);
        if (!ReferenceEquals(current, tokens[0].Value) || local.Value != "host")
            throw new InvalidOperationException("Request changed.");
        return middle.GetOrAdd(3, _ =>
            right.GetOrAdd("key", other =>
            {
                if (!Handoff(() => Reject("keY")))
                    throw new InvalidOperationException("Lost ancestor.");
                rejected++;
                return "value";
            })
        );
    });
    if (result != "value" || !ReferenceEquals(entered, ExecutionContext.Capture()))
        throw new InvalidOperationException("Outer lost.");
    ExecutionContext.Run(
        old!,
        _ =>
        {
            if (left.GetOrAdd("KEY", static _ => throw new InvalidOperationException()) != "value")
                throw new InvalidOperationException();
        },
        null
    );
    if (!left.Invalidate("Key"))
        throw new InvalidOperationException("Invalidation failed.");
    left.GetOrAdd("other", k =>
    {
        bool rejectedOld = false;
        ExecutionContext.Run(
            old!,
            _ =>
            {
                rejectedOld = Handoff(() => local.Value == "tenant" && Reject("KEY"));
            },
            null
        );
        if (!rejectedOld)
            throw new InvalidOperationException("The first context lost its key.");
        rejected++;
        return "ok";
    });
    if (left.GetOrAdd("KEY", static _ => "new") != "new")
        throw new InvalidOperationException("Poisoned.");
    if (ExecutionContext.Capture() != entered)
        throw new InvalidOperationException("Outer changed.");
    left.GetOrAdd("mutate", k =>
    {
        local.Value = "persist";
        return k;
    });
    if (local.Value != "persist")
        throw new InvalidOperationException("User mutation lost.");
    ExecutionContext.Restore(entered);
    // Same owner, key and caller context. The second load may reuse an immutable snapshot.
    for (int i = 0; i < 2; i++)
    {
        left.Invalidate("repeat");
        left.GetOrAdd("repeat", key =>
        {
            if (!Handoff(() => Reject("REPEAT")))
                throw new InvalidOperationException("Repetition lost guard.");
            rejected++;
            return key;
        });
    }
    try
    {
        left.GetOrAdd("bad", static _ => throw new ArgumentException("fail"));
        throw new InvalidOperationException("Expected failure.");
    }
    catch (ArgumentException e) when (e.Message == "fail") { }
    if (!ReferenceEquals(entered, ExecutionContext.Capture()))
        throw new InvalidOperationException("Fault context changed.");
    if (left.GetOrAdd("bad", static _ => "recovered") != "recovered")
        throw new InvalidOperationException("Poisoned.");
}
if (rejected != 24)
    throw new InvalidOperationException();
Console.WriteLine(
    $"actual guard {rejected} rejections, hits, writes to user context and retries verified"
);

sealed class Parent(string kind)
{
    [ThreadStatic]
    static string? _thread;
    private readonly AsyncLocal<Holder> _slot = new();
    private readonly Holder _shared = new("");
    private readonly ConditionalWeakTable<ExecutionContext, Holder> _lookup = new();

    internal void Push(string value)
    {
        switch (kind)
        {
            case "thread":
                _thread = value;
                break;
            case "box":
                _shared.Key = value;
                _slot.Value = _shared;
                break;
            case "identity":
                using (ExecutionContext.SuppressFlow()) { }
                _lookup.Add(ExecutionContext.Capture()!, new Holder(value));
                break;
            default:
                _slot.Value = new Holder(value);
                break;
        }
    }

    internal string? Current() =>
        kind switch
        {
            "thread" => _thread,
            "identity" => _lookup.TryGetValue(ExecutionContext.Capture()!, out var found)
                ? found.Key
                : null,
            _ => _slot.Value?.Key,
        };

    private sealed class Holder(string value)
    {
        internal string Key = value;
    }
}
