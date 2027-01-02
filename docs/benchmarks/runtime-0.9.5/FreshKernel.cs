// Diagnostic only. Unique keys, valid callbacks and one caller. The extra
// monitor rounds model cost. They do not make this a concurrent cache.
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using LoadingCache;
using LoadingCache.Diagnostics;
using LoadingCache.Policy;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.Error.WriteLine(
    $"{RuntimeInformation.FrameworkDescription} server={GCSettings.IsServerGC}"
);
const int capacity = 65536,
    count = 524288;
var mode = Enum.Parse<Mode>(args[0]);
bool load = args[1] == "load";
int rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
var keys = Enumerable.Range(0, count).Select(i => new Key(i)).ToArray();
using var p = Process.GetCurrentProcess();
Console.WriteLine("round,ns,cpu,bytes,gc");
for (int round = 0; round < rounds; round++)
{
    for (int i = 0; i < count; i++)
        keys[i].Calls = 0;
    var test = mode == Mode.Product;
    using var actual = test
        ? CacheBuilder
            .CreateWeighted<Key, Key>(capacity * 2, capacity * 2, Weight)
            .ExpireAfterWrite(TimeSpan.FromHours(1))
            .RecordStatistics()
            .BuildLoading(Fetch)
        : null;
    var model = test ? null : new Kernel<Key, Key>(capacity, mode, Weight, Fetch);
    for (int i = 0; i < 2 * capacity; i++)
    {
        var key = new Key(~i);
        if (test)
            actual!.Put(key, key);
        else
            model!.Put(key, key);
    }
    actual?.CleanUp();
    var pause = GC.GetTotalPauseDuration();
    long before = GC.GetTotalAllocatedBytes(true);
    var cpu = p.TotalProcessorTime;
    long start = Stopwatch.GetTimestamp();
    if (test)
    {
        if (load)
        {
            foreach (var k in keys)
                if (!ReferenceEquals(actual!.Get(k), k))
                    throw new InvalidOperationException();
        }
        else
            foreach (var k in keys)
                actual!.Put(k, k);
        actual!.CleanUp();
    }
    else if (load)
    {
        foreach (var k in keys)
            if (!ReferenceEquals(model!.Get(k), k))
                throw new InvalidOperationException();
    }
    else
        foreach (var k in keys)
            model!.Put(k, k);
    double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / count;
    double cost = (p.TotalProcessorTime - cpu).TotalNanoseconds / count;
    double bytes = (GC.GetTotalAllocatedBytes(true) - before) / (double)count;
    double gc = (GC.GetTotalPauseDuration() - pause).TotalNanoseconds / count;
    if (keys.Any(k => k.Calls != (load ? 1 : 0)))
        throw new InvalidOperationException("load count");
    if (test)
    {
        if (
            actual!.EstimatedCount != capacity
            || actual.Statistics.Evictions != count + capacity
            || actual.Policy.Eviction!.WeightedSize != capacity * 2
        )
            throw new InvalidOperationException("product count");
    }
    else
        model!.Verify(load ? count : 0, count + capacity);
    Console.WriteLine($"{round},{ns:F4},{cost:F4},{bytes:F4},{gc:F4}");
}
static Key Fetch(Key k)
{
    k.Calls++;
    return k;
}
static long Weight(Key key, Key value) => 2;

enum Mode
{
    Product,
    Serial,
    Global,
    Split,
    NoChain,
    NoStats,
    NoTimer,
}

sealed class Key(int id)
{
    internal int Calls;

    public override int GetHashCode() => id;
}

sealed class Kernel<TKey, TValue>
    where TKey : class
    where TValue : class
{
    sealed class Node(PolicyOwner identity) : PolicyNode<Node>(1, 0, identity)
    {
        internal override Node Value => this;
        internal TKey Key = null!;
        internal TValue? Item;
        internal long Written;
        internal Node? Chain,
            Older,
            Newer;

        internal void Init(TKey key, uint hash)
        {
            if (Queue == PolicyQueue.Retired)
                ResetForReuse();
            Key = key;
            Item = null;
            Hash = hash;
        }
    }

    private readonly Mode _mode;
    private readonly PolicyOwner _owner = new();
    private readonly object _gate = new();
    private readonly object[] _keys = Enumerable.Range(0, 16).Select(_ => new object()).ToArray();
    private readonly WindowTinyLfuPolicy<Node> _policy;
    private readonly StripedCacheCounters _stats = new();
    private readonly Node?[] _table;
    private readonly Func<TKey, TValue, long> _weight;
    private readonly Func<TKey, TValue> _fetch;
    private readonly LoadChainContext<TKey> _chain = new(EqualityComparer<TKey>.Default);
    private readonly int _capacity;
    private Node? _free,
        _head,
        _tail;
    private long _evictions;

    internal Kernel(int cap, Mode mode, Func<TKey, TValue, long> weight, Func<TKey, TValue> fetch)
    {
        _capacity = cap;
        _mode = mode;
        _table = new Node?[2 * cap];
        _policy = new(
            2 * cap,
            maximumCount: 2 * cap,
            lazySketch: false,
            unitWeight: false,
            owner: _owner
        );
        _weight = weight;
        _fetch = fetch;
    }

    private int Index(uint hash) => (int)(hash ^ (hash >> 16)) & (_table.Length - 1);

    private object? Gate(uint hash) =>
        _mode == Mode.Global ? _gate
        : _mode == Mode.Split ? _keys[Index(hash) & 15]
        : null;

    private Node Rent(TKey key, uint hash)
    {
        Node n = _free ?? new Node(_owner);
        _free = null;
        n.Init(key, hash);
        return n;
    }

    private void Add(Node n)
    {
        ref Node? first = ref _table[Index(n.Hash)];
        n.Chain = first;
        Volatile.Write(ref first, n);
    }

    private void CheckMissing(TKey key, uint hash)
    {
        for (var n = Volatile.Read(ref _table[Index(hash)]); n != null; n = n.Chain)
            if (n.Hash == hash && EqualityComparer<TKey>.Default.Equals(key, n.Key))
                throw new InvalidOperationException("Fresh keys only.");
    }

    internal void Put(TKey key, TValue value)
    {
        var h = unchecked((uint)key.GetHashCode());
        long weight = _weight(key, value);
        var owner = Gate(h);
        if (owner != null)
            Monitor.Enter(owner);
        try
        {
            CheckMissing(key, h);
            Node n = Rent(key, h);
            Add(n);
            Publish(n, value, weight, Stopwatch.GetTimestamp());
        }
        finally
        {
            if (owner != null)
                Monitor.Exit(owner);
        }
    }

    internal TValue Get(TKey key)
    {
        var h = unchecked((uint)key.GetHashCode());
        CheckMissing(key, h);
        var owner = Gate(h);
        if (owner != null)
            Monitor.Enter(owner);
        Node n;
        try
        {
            if (owner != null)
                CheckMissing(key, h);
            n = Rent(key, h);
            Add(n);
            if (_mode != Mode.NoStats)
                _stats.Add(CacheCounterKind.Misses);
        }
        finally
        {
            if (owner != null)
                Monitor.Exit(owner);
        }
        long start = Stopwatch.GetTimestamp();
        if (_mode != Mode.NoStats)
            _stats.Add(CacheCounterKind.LoadsStarted);
        TValue value;
        if (_mode == Mode.NoChain)
            value = _fetch(key);
        else
            using (_chain.Enter(key))
                value = _fetch(key);
        if (value is null)
            throw new InvalidOperationException();
        long weight = _weight(key, value);
        long end = Stopwatch.GetTimestamp();
        if (owner != null)
            Monitor.Enter(owner);
        try
        {
            Publish(n, value, weight, end);
            if (_mode != Mode.NoStats)
            {
                _stats.Add(
                    CacheCounterKind.TotalLoadTimeTicks,
                    Stopwatch.GetElapsedTime(start, end).Ticks
                );
                _stats.Add(CacheCounterKind.LoadSuccesses);
            }
        }
        finally
        {
            if (owner != null)
                Monitor.Exit(owner);
        }
        return value;
    }

    private void Publish(Node n, TValue value, long weight, long now)
    {
        n.Written = now;
        n.SetWeight(weight);
        Volatile.Write(ref n.Item, value);
        bool split = _mode == Mode.Split;
        if (split)
            Monitor.Enter(_gate);
        try
        {
            if (_mode != Mode.NoTimer)
            {
                if (
                    _head != null
                    && Stopwatch.GetElapsedTime(_head.Written, now) >= TimeSpan.FromHours(1)
                )
                    throw new InvalidOperationException("Unexpected expiration.");
                if (_tail != null)
                    _tail.Newer = n;
                else
                    _head = n;
                n.Older = _tail;
                _tail = n;
            }
            if (_policy.AddDeferred(n).Count != 0)
                throw new InvalidOperationException("overflow");
            if (_policy.TryFinishWeightedAdmission(out var victim))
            {
                if (victim != null)
                    Remove(victim.Value);
            }
            else
                foreach (var v in _policy.EvictEntries())
                    Remove(v.Value);
            if (_policy.MaintenanceDue)
                foreach (var v in _policy.Maintain())
                    Remove(v.Value);
        }
        finally
        {
            if (split)
                Monitor.Exit(_gate);
        }
    }

    private void Remove(Node n)
    {
        var stripe = _mode == Mode.Split ? Gate(n.Hash) : null;
        if (stripe != null)
            Monitor.Enter(stripe);
        try
        {
            ref Node? first = ref _table[Index(n.Hash)];
            while (!ReferenceEquals(first, n))
                first = ref first!.Chain;
            Volatile.Write(ref first, n.Chain);
            if (_mode != Mode.NoTimer)
            {
                if (n.Older != null)
                    n.Older.Newer = n.Newer;
                else
                    _head = n.Newer;
                if (n.Newer != null)
                    n.Newer.Older = n.Older;
                else
                    _tail = n.Older;
                n.Older = n.Newer = null;
            }
            if (_mode != Mode.NoStats)
            {
                _stats.Add(CacheCounterKind.WeightRemovals);
                _stats.Add(CacheCounterKind.EvictedWeight, n.Weight);
            }
            _evictions++;
            n.Item = null;
            n.Key = null!;
            n.Chain = null;
            _free = n;
        }
        finally
        {
            if (stripe != null)
                Monitor.Exit(stripe);
        }
    }

    internal void Verify(int calls, int evictions)
    {
        _policy.AssertInvariants();
        int count = 0,
            scheduled = 0;
        for (int i = 0; i < _table.Length; i++)
        for (var p = _table[i]; p != null; p = p.Chain)
            if (p.Item == null || !p.IsAlive || Index(p.Hash) != i || ++count > _capacity)
                throw new InvalidOperationException("bucket");
        for (var n = _head; n != null; n = n.Newer)
            if (!n.IsAlive || ++scheduled > _capacity || n.Newer?.Older != n && n.Newer != null)
                throw new InvalidOperationException("queue");
        if (
            (_mode != Mode.NoTimer && scheduled != _capacity)
            || count != _capacity
            || _policy.WeightedSize != 2 * count
            || _policy.ResidentCount != count
            || _evictions != evictions
        )
            throw new InvalidOperationException("settlement");
        if (
            _mode != Mode.NoStats
            && (
                _stats.Read(CacheCounterKind.LoadSuccesses) != calls
                || _stats.Read(CacheCounterKind.EvictedWeight) != 2 * evictions
            )
        )
            throw new InvalidOperationException("statistics");
    }
}
