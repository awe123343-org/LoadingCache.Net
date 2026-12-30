namespace LoadingCache;

// The ordered snapshot already stores each key once. Bins hold one-based
// positions into that array. Allocate links only when keys share a bin.
// No mutation occurs after the input has been captured.
internal sealed class BulkKeyIndex<TKey>
    where TKey : notnull
{
    private TKey[] _keys;
    private int[] _heads;
    private int[]? _links;
    private int _count;

    private BulkKeyIndex(TKey[] keys, IEqualityComparer<TKey> comparer)
    {
        _keys = keys;
        _heads = keys.Length == 0 ? [] : new int[HashTableSizes.AtLeast(keys.Length)];
        Comparer = comparer;
    }

    internal IEqualityComparer<TKey> Comparer { get; }
    internal TKey[] Keys => _keys;
    internal int Count => _count;

    internal static BulkKeyIndex<TKey> FromDistinct(TKey[] keys, IEqualityComparer<TKey> comparer)
    {
        var index = new BulkKeyIndex<TKey>(keys, comparer);
        index.IndexPrefix(keys.Length);
        return index;
    }

    internal static BulkKeyIndex<TKey> Capture(
        IEnumerable<TKey> keys,
        int limit,
        IEqualityComparer<TKey> comparer
    )
    {
        // The input bound counts repetitions. Do not call a user collection's
        // Count or allocate the advertised maximum for a short enumeration.
        int bound = keys is TKey[] array ? Math.Min(limit, array.Length) : limit;
        int initial = keys is TKey[] ? Math.Min(bound, 1024) : 0;
        var index = new BulkKeyIndex<TKey>(new TKey[initial], comparer);
        int examined = 0;
        foreach (TKey key in keys)
        {
            if (examined++ >= limit)
                throw new ArgumentOutOfRangeException(
                    nameof(keys),
                    $"A bulk operation cannot examine more than {limit} input keys."
                );
            Validate(key);
            index.Add(key, bound, initial != 0);
        }
        if (index._count != index._keys.Length)
            Array.Resize(ref index._keys, index._count);
        return index;
    }

    private static void Validate(TKey key)
    {
        if (key is null)
            throw new ArgumentNullException(nameof(key));
    }

    internal int this[TKey key] =>
        TryGetValue(key, out int position) ? position : throw new KeyNotFoundException();

    internal bool ContainsKey(TKey key) => TryGetValue(key, out _);

    internal bool TryGetValue(TKey key, out int position)
    {
        Validate(key);
        position = _count == 0 ? -1 : Find(key, Bin(key));
        return position >= 0;
    }

    private int Find(TKey key, int bin)
    {
        int position = _heads[bin] - 1;
        while (position >= 0)
        {
            if (Comparer.Equals(_keys[position], key))
                return position;
            position = _links is null ? -1 : _links[position] - 1;
        }
        return -1;
    }

    private int Bin(TKey key)
    {
        uint hash = unchecked((uint)Comparer.GetHashCode(key));
        return (int)(hash % (uint)_heads.Length);
    }

    private void Add(TKey key, int bound, bool knownLength)
    {
        int bin = _heads.Length == 0 ? 0 : Bin(key);
        if (_count != 0 && Find(key, bin) >= 0)
            return;
        if (_count == _keys.Length)
        {
            // A large array with a dense prefix can grow toward its known
            // length. Iterators and heavily duplicated inputs stay incremental.
            long growth = knownLength && _count >= 1024 ? 8 : 2;
            int next = (int)Math.Min(bound, Math.Max(4, _count * growth));
            Array.Resize(ref _keys, next);
            _heads = new int[HashTableSizes.AtLeast(next)];
            _links = null;
            IndexPrefix(_count);
            bin = Bin(key);
        }
        _keys[_count] = key;
        Link(bin);
    }

    private void IndexPrefix(int count)
    {
        for (_count = 0; _count < count; )
            Link(Bin(_keys[_count]));
    }

    private void Link(int bin)
    {
        if (_heads[bin] != 0)
            (_links ??= new int[_keys.Length])[_count] = _heads[bin];
        _heads[bin] = ++_count;
    }
}
