using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // Each mapping occupies a single slot. Only the minima depend on
    // which clock we are checking. Each tree stores lower bounds on
    // timestamps across out-of-order journals and refresh rollback.
    private sealed class FixedExpirationIndex(bool write, bool access)
    {
        private const int Width = 16;
        private const int RepairBlockLimit = 16;

        // The entry owns the timestamps. Recheck them before spending
        // the removal budget, including hits omitted from policy replay.
        private TimedEntry?[] _items = [];
        private long?[]? _writes = write ? [] : null;
        private long?[]? _accesses = access ? [] : null;

        internal int Count { get; private set; }
        internal long? OldestWrite => Count == 0 ? null : _writes?[1];
        internal long? OldestAccess => Count == 0 ? null : _accesses?[1];
        internal bool TracksAccess => _accesses is not null;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Earlier(long a, long b) => unchecked(a - b) < 0;

        private static long Timestamp(TimedEntry entry, bool afterAccess) =>
            afterAccess
                ? Volatile.Read(ref entry.AccessTimestamp)
                : Volatile.Read(ref entry.WriteTimestamp);

        // One-based in the entry. Zero means the entry has no slot.
        internal void Schedule(TimedEntry entry)
        {
            int index = entry.ExpirationSlot;
            if (index == 0)
            {
                if (Count == _items.Length)
                    Grow();
                index = ++Count;
                entry.ExpirationSlot = index;
                _items[index - 1] = entry;
            }
            Record(index - 1, entry);
        }

        internal void Remove(TimedEntry entry)
        {
            int index = entry.ExpirationSlot - 1;
            if (index < 0)
                return;
            Debug.Assert(_items[index] == entry);
            entry.ExpirationSlot = 0;
            int last = --Count;
            if (last != index)
            {
                TimedEntry moved = _items[last]!;
                moved.ExpirationSlot = index + 1;
                _items[index] = moved;
                Record(index, moved);
            }
            _items[last] = null;
            if (last % Width == 0)
            {
                if (_writes is { } writes)
                    SetTime(writes, writes.Length / 2 + last / Width, null);
                if (_accesses is { } accesses)
                    SetTime(accesses, accesses.Length / 2 + last / Width, null);
            }
        }

        // A renewal or touch can leave a minimum early. A rollback
        // that restores an older timestamp records a change as well.
        private void Record(int index, TimedEntry entry)
        {
            if (_writes is { } writes)
                Lower(writes, index, Volatile.Read(ref entry.WriteTimestamp));
            if (_accesses is { } accesses)
                Lower(accesses, index, Volatile.Read(ref entry.AccessTimestamp));
        }

        private static void Lower(long?[] tree, int index, long timestamp)
        {
            int node = tree.Length / 2 + index / Width;
            if (tree[node] is not { } lower || Earlier(timestamp, lower))
                SetTime(tree, node, timestamp);
        }

        private static void SetTime(long?[] tree, int node, long? time)
        {
            while (tree[node] != time)
            {
                tree[node] = time;
                if (node == 1)
                    break;
                if (tree[node ^ 1] is { } sibling && (time is null || Earlier(sibling, time.Value)))
                    time = sibling;
                node >>= 1;
            }
        }

        // Both roots bound all live deadlines. Spend one unit for each
        // retirement attempt or block repaired without a due candidate.
        internal void Advance(CacheEngine<TKey, TValue> owner, long now, bool opportunistic)
        {
            int budget = 0;
            while (true)
            {
                Durations limits = Volatile.Read(ref owner._durations);
                bool afterAccess;
                if (
                    OldestWrite is { } firstWrite
                    && owner.GetElapsedTime(firstWrite, now).Ticks >= limits.Write
                )
                    afterAccess = false;
                else if (
                    OldestAccess is { } firstAccess
                    && owner.GetElapsedTime(firstAccess, now).Ticks >= limits.Access
                )
                    afterAccess = true;
                else
                    break;
                // Check the journals only once, after finding a due bound.
                if (budget == 0)
                    budget =
                        opportunistic && owner._batchVictims
                            ? owner.ExpirationBudgetForBatch()
                            : ExpirationAdvanceBudget;
                long duration = afterAccess ? limits.Access : limits.Write;
                if (
                    !SweepBlock(owner, now, afterAccess, duration, opportunistic, ref budget)
                    || budget == 0
                )
                    return;
            }
        }

        // Touches and in-place renewals can move a whole block beyond its
        // old minimum. Repair the leading blocks during read maintenance
        // so a subsequent shrink can reach a lone old key quickly.
        internal void RepairAfterReads(int reads)
        {
            if (Count == 0)
                return;
            int budget = Math.Min(reads, RepairBlockLimit);
            if (_writes is { } writes)
                Repair(writes, false, budget);
            if (_accesses is { } accesses)
                Repair(accesses, true, budget);
        }

        private void Repair(long?[] tree, bool afterAccess, int budget)
        {
            while (budget-- > 0)
            {
                int node = OldestLeaf(tree);
                int first = (node - tree.Length / 2) * Width;
                long actual = OldestInBlock(first, afterAccess);
                if (tree[node] == actual)
                    break;
                SetTime(tree, node, actual);
            }
        }

        private static int OldestLeaf(long?[] tree)
        {
            int node = 1;
            long time = tree[1]!.Value;
            while (node < tree.Length / 2)
            {
                node *= 2;
                if (tree[node] != time)
                    node++;
            }
            return node;
        }

        private bool SweepBlock(
            CacheEngine<TKey, TValue> owner,
            long now,
            bool afterAccess,
            long duration,
            bool opportunistic,
            ref int budget
        )
        {
            var tree = (afterAccess ? _accesses : _writes)!;
            int node = OldestLeaf(tree);
            int first = (node - tree.Length / 2) * Width;
            int initial = budget;
            int i = first;
            while (budget > 0 && i < Count && i < first + Width)
            {
                var entry = _items[i]!;
                if (owner.GetElapsedTime(Timestamp(entry, afterAccess), now).Ticks >= duration)
                {
                    if (!owner.TryExpireFixedLocked(entry, now, opportunistic))
                        return false;
                    budget--;
                    // A removal can bring a new entry into this slot.
                    if (entry.ExpirationSlot == 0)
                        continue;
                }
                i++;
            }
            if (budget == initial)
                budget--;
            if (first < Count)
                SetTime(tree, node, OldestInBlock(first, afterAccess));
            return true;
        }

        private long OldestInBlock(int first, bool afterAccess)
        {
            int end = Math.Min(first + Width, Count);
            long oldest = Timestamp(_items[first]!, afterAccess);
            for (int i = first + 1; i < end; i++)
            {
                long timestamp = Timestamp(_items[i]!, afterAccess);
                if (Earlier(timestamp, oldest))
                    oldest = timestamp;
            }
            return oldest;
        }

        // Only an explicit reduction in maximum triggers compaction.
        // Account for a refill even if the index currently has fewer items.
        internal void Trim(int estimate)
        {
            int count = Math.Max(estimate, Count);
            if (_items.Length < 8192 || count > _items.Length / 4)
                return;
            int capacity = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(Width, count));
            Resize(capacity);
        }

        private void Grow()
        {
            int capacity = _items.Length == 0 ? Width : checked(2 * _items.Length);
            Resize(capacity);
        }

        private void Resize(int capacity)
        {
            var writes = ResizeTree(_writes, capacity);
            var accesses = ResizeTree(_accesses, capacity);
            Array.Resize(ref _items, capacity);
            _writes = writes;
            _accesses = accesses;
        }

        private static long?[]? ResizeTree(long?[]? old, int capacity)
        {
            if (old is null)
                return null;
            // Occupied blocks form a prefix. On a shrink the new tree is
            // the old left subtree. Growth places it beneath a new root.
            var tree = new long?[2 * (capacity / Width)];
            if (old.Length == 0)
                return tree;
            int limit = Math.Min(old.Length, tree.Length);
            for (int level = 1; level < limit; level *= 2)
                Array.Copy(
                    old,
                    (old.Length / limit) * level,
                    tree,
                    (tree.Length / limit) * level,
                    level
                );
            tree[1] = old[1];
            return tree;
        }

        internal void Clear()
        {
            for (int i = 0; i < Count; i++)
                _items[i]!.ExpirationSlot = 0;
            _items = [];
            if (_writes is not null)
                _writes = [];
            if (_accesses is not null)
                _accesses = [];
            Count = 0;
        }

        internal void AssertInvariants()
        {
            for (int i = 0; i < Count; i++)
                if (_items[i]!.ExpirationSlot != i + 1)
                    throw new InvalidOperationException("Inconsistent expiration slot.");
            if (_writes is not null)
                AssertTree(_writes, false);
            if (_accesses is not null)
                AssertTree(_accesses, true);
        }

        private void AssertTree(long?[] tree, bool afterAccess)
        {
            int leaves = tree.Length / 2;
            for (int i = leaves; i < tree.Length; i++)
            {
                int first = (i - leaves) * Width;
                if (
                    tree[i].HasValue != (first < Count)
                    || (tree[i] is { } time && Earlier(OldestInBlock(first, afterAccess), time))
                )
                    throw new InvalidOperationException("Inconsistent expiration block.");
            }
            for (int i = 1; i < leaves; i++)
            {
                long? left = tree[2 * i];
                long? right = tree[2 * i + 1];
                var expected =
                    left is null || (right is not null && Earlier(right.Value, left.Value))
                        ? right
                        : left;
                if (tree[i] != expected)
                    throw new InvalidOperationException("Inconsistent expiration minimum.");
            }
        }
    }
}
