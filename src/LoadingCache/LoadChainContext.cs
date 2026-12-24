namespace LoadingCache;

// An AsyncLocal slot identifies one cache. A captured context holds the slot
// and its keys. Neither the slot nor its values refer back to this object,
// the comparer or the cache.
internal sealed class LoadChainContext<TKey>(IEqualityComparer<TKey> comparer)
    where TKey : notnull
{
    private readonly AsyncLocal<object?> _flow = new();

    internal object? Current => _flow.Value;

    internal Scope Enter(TKey key)
    {
        object? parent = Current;
        if (parent is not null && Contains(key, parent))
            throw RecursiveLoad();

        // The root key needs no link. Only nesting within the same cache
        // needs a parent. Other cache slots flow with the execution context.
        object value = parent is null && key is not Frame ? key : new Single(key, parent);
        return Push(value, parent);
    }

    internal Scope EnterBulk(TKey[] keys, BulkKeyIndex<TKey> index)
    {
        object? parent = Current;
        // A helper can start this flight from a different logical parent.
        // Validate every owned key before installing the new context.
        if (parent is not null)
            foreach (var key in keys)
                if (Contains(key, parent))
                    throw RecursiveLoad();
        return Push(new Bulk(keys, index, parent), parent);
    }

    private static LoadingCacheReentrancyException RecursiveLoad() =>
        new(
            "A loading delegate attempted to start an equivalent key in its own logical load chain."
        );

    private Scope Push(object value, object? parent)
    {
        var outer = ExecutionContext.Capture();
        _flow.Value = value;
        return new Scope(_flow, outer, ExecutionContext.Capture(), parent);
    }

    // Restore the caller without allocating unless the loader changed its
    // context or suppressed flow. In that case undo only this cache's change.
    internal readonly struct Scope(
        AsyncLocal<object?> flow,
        ExecutionContext? outer,
        ExecutionContext? entered,
        object? parent
    ) : IDisposable
    {
        public void Dispose()
        {
            if (outer is not null && ReferenceEquals(ExecutionContext.Capture(), entered))
                ExecutionContext.Restore(outer);
            else
                flow.Value = parent;
        }
    }

    internal bool Contains(TKey key) => Contains(key, Current);

    private bool Contains(TKey key, object? value)
    {
        while (value is Frame frame)
        {
            if (
                frame is Bulk group
                    ? group.Matches(comparer, key)
                    : comparer.Equals(((Single)frame).Key, key)
            )
                return true;
            value = frame.Parent;
        }
        return value is not null && comparer.Equals((TKey)value, key);
    }

    internal bool Overlaps(BulkKeyIndex<TKey> keys)
    {
        object? value = Current;
        while (value is Frame frame)
        {
            if (frame is Bulk group ? group.Overlaps(keys) : keys.ContainsKey(((Single)frame).Key))
                return true;
            value = frame.Parent;
        }
        return value is not null && keys.ContainsKey((TKey)value);
    }

    private abstract class Frame(object? parent)
    {
        internal object? Parent { get; } = parent;
    }

    private sealed class Single(TKey key, object? parent) : Frame(parent)
    {
        internal TKey Key { get; } = key;
    }

    // The active group owns the index. A captured context must still see
    // all siblings after collection without rooting a user comparer.
    private sealed class Bulk(TKey[] keys, BulkKeyIndex<TKey> index, object? parent) : Frame(parent)
    {
        private readonly WeakReference<BulkKeyIndex<TKey>> _index = new(index);

        internal bool Overlaps(BulkKeyIndex<TKey> requested)
        {
            // The incoming request also owns an index. It can check the saved
            // siblings even if a captured context outlived its group's index.
            if (requested.Count < keys.Length && _index.TryGetTarget(out var active))
            {
                foreach (TKey key in requested.Keys)
                    if (active.ContainsKey(key))
                        return true;
            }
            else
            {
                foreach (var sibling in keys)
                    if (requested.ContainsKey(sibling))
                        return true;
            }
            return false;
        }

        internal bool Matches(IEqualityComparer<TKey> comparer, TKey key)
        {
            if (_index.TryGetTarget(out BulkKeyIndex<TKey>? active))
            {
                return active.ContainsKey(key);
            }
            foreach (TKey sibling in keys)
            {
                if (comparer.Equals(sibling, key))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
