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

        // Slots are dense within each leaf. Link non-full leaves by index
        // so removal never has to move a survivor across clock bounds.
        // The index just past the array is also the first leaf after growth.
        private struct Block
        {
            internal int Count;
            internal int Next;
        }

        private Block[] _blocks = [];
        private int _firstOpen;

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
                int leaf = _firstOpen;
                ref var block = ref _blocks[leaf];
                index = leaf * Width + ++block.Count;
                if (block.Count == Width)
                    _firstOpen = block.Next;
                Count++;
                entry.ExpirationSlot = index;
                _items[index - 1] = entry;
            }
            Record(index - 1, entry);
        }

        // Transfer one occupied slot without moving its neighbor. Only lower a
        // bound here, just as on renewal. A later visit repairs a stale minimum.
        internal bool TrySubstitute(TimedEntry existing, TimedEntry incoming)
        {
            int index = existing.ExpirationSlot;
            if (index == 0 || incoming.ExpirationSlot != 0)
                return false;
            Debug.Assert(_items[index - 1] == existing);
            existing.ExpirationSlot = 0;
            incoming.ExpirationSlot = index;
            _items[index - 1] = incoming;
            Record(index - 1, incoming);
            return true;
        }

        internal void Remove(TimedEntry entry)
        {
            int index = entry.ExpirationSlot - 1;
            if (index < 0)
                return;
            Debug.Assert(_items[index] == entry);
            entry.ExpirationSlot = 0;
            Count--;
            int leaf = index / Width;
            ref var block = ref _blocks[leaf];
            if (block.Count == Width)
            {
                block.Next = _firstOpen;
                _firstOpen = leaf;
            }
            int last = leaf * Width + --block.Count;
            if (last != index)
            {
                TimedEntry moved = _items[last]!;
                moved.ExpirationSlot = index + 1;
                _items[index] = moved;
            }
            _items[last] = null;
            if (block.Count == 0)
            {
                if (_writes is { } writes)
                    SetTime(writes, writes.Length / 2 + leaf, null);
                if (_accesses is { } accesses)
                    SetTime(accesses, accesses.Length / 2 + leaf, null);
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
        internal bool Advance(
            CacheEngine<TKey, TValue> owner,
            long now,
            bool opportunistic,
            int limit
        )
        {
            Durations limits = Volatile.Read(ref owner._durations);
            bool written =
                OldestWrite is { } firstWrite
                && owner.GetElapsedTime(firstWrite, now).Ticks >= limits.Write;
            bool touched =
                OldestAccess is { } firstAccess
                && owner.GetElapsedTime(firstAccess, now).Ticks >= limits.Access;
            if (!written && !touched)
                return false;

            // Only inspect the captured prefixes after finding a due bound.
            int budget =
                opportunistic && owner._batchVictims ? owner.ExpirationBudgetForBatch() : limit;
            if (written)
                Visit(owner, _writes!, 1, now, false, limits.Write, opportunistic, ref budget);
            if (touched && budget > 0 && Count != 0)
                Visit(owner, _accesses!, 1, now, true, limits.Access, opportunistic, ref budget);
            return budget == 0;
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

        // Visit the older child first. A busy key keeps its lower bound,
        // but the rest of the pass can reach every other due subtree.
        // Leaf-local removal never moves an item behind this traversal.
        private void Visit(
            CacheEngine<TKey, TValue> owner,
            long?[] tree,
            int node,
            long now,
            bool afterAccess,
            long duration,
            bool opportunistic,
            ref int budget
        )
        {
            while (node < tree.Length / 2)
            {
                int firstChild = 2 * node;
                if (tree[firstChild] != tree[node])
                    firstChild++;
                int secondChild = firstChild ^ 1;
                if (
                    tree[secondChild] is { } bound
                    && owner.GetElapsedTime(bound, now).Ticks >= duration
                )
                {
                    Visit(
                        owner,
                        tree,
                        firstChild,
                        now,
                        afterAccess,
                        duration,
                        opportunistic,
                        ref budget
                    );
                    // A nested operation can clear or resize the index.
                    if (
                        budget == 0
                        || tree != (afterAccess ? _accesses : _writes)
                        || tree[secondChild] is null
                    )
                        return;
                    node = secondChild;
                }
                else
                    node = firstChild;
            }

            int first = (node - tree.Length / 2) * Width;
            int initial = budget;
            int i = first;
            // A removal can shorten this block. Nested operations may
            // also have cleared or compacted the whole index.
            while (budget > 0 && first < _items.Length && i < first + _blocks[first / Width].Count)
            {
                var entry = _items[i]!;
                if (owner.GetElapsedTime(Timestamp(entry, afterAccess), now).Ticks >= duration)
                {
                    budget--;
                    // A removal can bring a new entry into this slot.
                    if (
                        owner.TryExpireLocked(entry, now, opportunistic)
                        && entry.ExpirationSlot == 0
                    )
                        continue;
                }
                i++;
            }
            if (budget == initial)
                budget--;
            if (first < _items.Length && _blocks[first / Width].Count != 0)
                SetTime(tree, node, OldestInBlock(first, afterAccess));
        }

        private long OldestInBlock(int first, bool afterAccess)
        {
            int end = first + _blocks[first / Width].Count;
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
            // Allocate everything before changing a slot. A failed trim
            // can then leave the previous index in service.
            var items = new TimedEntry?[capacity];
            var blocks = new Block[capacity / Width];
            var writes = ResizeTree(_writes, capacity);
            var accesses = ResizeTree(_accesses, capacity);
            var previous = _items;
            bool compact = capacity < previous.Length;
            if (!compact)
            {
                // Growth only happens when every existing block is full.
                Array.Copy(previous, items, previous.Length);
                Array.Copy(_blocks, blocks, _blocks.Length);
            }
            _firstOpen = compact ? 0 : _blocks.Length;
            for (int i = _firstOpen; i < blocks.Length; i++)
                blocks[i].Next = i + 1;
            _items = items;
            _blocks = blocks;
            _writes = writes;
            _accesses = accesses;
            if (!compact)
                return;

            Count = 0;
            foreach (var entry in previous)
            {
                if (entry is null)
                    continue;
                entry.ExpirationSlot = 0;
                Schedule(entry);
            }
        }

        private static long?[]? ResizeTree(long?[]? old, int capacity)
        {
            if (old is null)
                return null;
            // Compaction rebuilds both trees. Growth moves the old tree
            // beneath a new root without rereading the entries.
            var tree = new long?[2 * (capacity / Width)];
            if (old.Length == 0 || old.Length > tree.Length)
                return tree;
            for (int level = 1; level < old.Length; level *= 2)
                Array.Copy(old, level, tree, 2 * level, level);
            tree[1] = old[1];
            return tree;
        }

        internal void Clear()
        {
            if (Count != 0)
                foreach (var entry in _items)
                    if (entry is not null)
                        entry.ExpirationSlot = 0;
            _items = [];
            _blocks = [];
            _firstOpen = 0;
            if (_writes is not null)
                _writes = [];
            if (_accesses is not null)
                _accesses = [];
            Count = 0;
        }

        internal void AssertInvariants()
        {
            int total = 0;
            int open = 0;
            foreach (var block in _blocks)
            {
                if ((uint)block.Count > Width)
                    throw new InvalidOperationException("Invalid expiration block size.");
                total += block.Count;
                if (block.Count < Width)
                    open++;
            }
            for (int i = _firstOpen; i != _blocks.Length; i = _blocks[i].Next)
                if ((uint)i >= _blocks.Length || _blocks[i].Count == Width || --open < 0)
                    throw new InvalidOperationException("Invalid open expiration block.");
            if (total != Count || open != 0)
                throw new InvalidOperationException("Inconsistent expiration block counts.");
            for (int i = 0; i < _items.Length; i++)
            {
                bool occupied = i % Width < _blocks[i / Width].Count;
                if (occupied ? _items[i]?.ExpirationSlot != i + 1 : _items[i] is not null)
                    throw new InvalidOperationException("Inconsistent expiration slot.");
            }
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
                    tree[i].HasValue != (_blocks[i - leaves].Count != 0)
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
