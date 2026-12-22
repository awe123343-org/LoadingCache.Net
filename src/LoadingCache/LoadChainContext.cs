namespace LoadingCache;

internal static class LoadChainContext
{
    // A loader can wait for its own key from any thread that it starts work on.
    private static readonly AsyncLocal<Node?> Flow = new();

    internal static Node? Current => Flow.Value;

    internal static Scope Enter(Node node)
    {
        var outer = ExecutionContext.Capture();
        var parent = Flow.Value;
        Flow.Value = node;
        return new Scope(outer, ExecutionContext.Capture(), parent);
    }

    // Reinstating the outer context allocates nothing. If the loader changed the
    // context, or flow is suppressed, clear only this value and keep the rest.
    internal readonly struct Scope(ExecutionContext? outer, ExecutionContext? entered, Node? parent)
        : IDisposable
    {
        public void Dispose()
        {
            if (outer is not null && ReferenceEquals(ExecutionContext.Capture(), entered))
                ExecutionContext.Restore(outer);
            else
                Flow.Value = parent;
        }
    }

    internal static bool Contains<TKey, TValue>(CacheEngine<TKey, TValue> owner, TKey key)
        where TKey : notnull
        where TValue : notnull => Current is { } parent && Contains(owner, key, parent);

    internal static bool Contains<TKey, TValue>(
        CacheEngine<TKey, TValue> owner,
        TKey key,
        Node? node
    )
        where TKey : notnull
        where TValue : notnull
    {
        for (; node is not null; node = node.Parent)
        {
            if (!ReferenceEquals(node.Owner, owner.LoadChainIdentity))
                continue;
            if (
                node is BulkNode<TKey> group
                    ? group.Matches(owner.Comparer, key)
                    : owner.Comparer.Equals(((SingleNode<TKey>)node).Key, key)
            )
                return true;
        }
        return false;
    }

    // Both indexes use the owning cache's comparer. Check each ancestor once,
    // without boxing every key or reacquiring its weak links per request key.
    internal static bool Overlaps<TKey, TValue>(
        CacheEngine<TKey, TValue> owner,
        BulkKeyIndex<TKey> keys,
        Node? node
    )
        where TKey : notnull
        where TValue : notnull
    {
        for (; node is not null; node = node.Parent)
        {
            if (!ReferenceEquals(node.Owner, owner.LoadChainIdentity))
                continue;

            if (
                node is BulkNode<TKey> group
                    ? group.Overlaps(keys)
                    : keys.ContainsKey(((SingleNode<TKey>)node).Key)
            )
                return true;
        }
        return false;
    }

    // Check the owner before casting a node. A parent may use another key type.
    // A captured ExecutionContext retains the identity token and keys only.
    internal abstract class Node(object owner, Node? parent)
    {
        internal object Owner { get; } = owner;
        internal Node? Parent { get; } = parent;
    }

    internal sealed class SingleNode<TKey>(object owner, TKey key, Node? parent)
        : Node(owner, parent)
        where TKey : notnull
    {
        internal TKey Key { get; } = key;
    }

    // The active group owns the immutable index. ExecutionContext can outlive that
    // group, so keep the keys but never root a user comparer (which can capture the
    // cache), a loader, promises or prepared values through the index.
    internal sealed class BulkNode<TKey>(
        object owner,
        TKey[] keys,
        BulkKeyIndex<TKey> index,
        Node? parent
    ) : Node(owner, parent)
        where TKey : notnull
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
