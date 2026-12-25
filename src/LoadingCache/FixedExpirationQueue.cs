using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // A minimum tree over recorded times, independent of the duration.
    // Stripe journals arrive out of order. Rollback may restore an older
    // timestamp. Each leaf covers at most 16 contiguous slots. Retiring a
    // mapping moves at most one other payload, even when it was the oldest.
    private sealed class FixedExpirationQueue(bool access)
    {
        private const int Width = 16;

        private readonly record struct Slot(TimedEntry Entry, long Timestamp);

        private Slot[] _items = [];
        private long?[] _times = [];
        internal int Count { get; private set; }
        internal long? OldestBound => Count == 0 ? null : _times[1];

        // One-based in the entry. Zero is the default, absent state.
        private ref int Index(TimedEntry entry) =>
            ref (access ? ref entry.AccessIndex : ref entry.WriteIndex);

        // Compare elapsed units, including a signed timestamp rollover.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Earlier(long a, long b) => unchecked(a - b) < 0;

        // Retirements and renewals can leave a conservative minimum.
        // Inspect a due block once, even when every record is due. A
        // stale block with no due records still costs one unit of work.
        internal bool SweepBlock(
            CacheEngine<TKey, TValue> owner,
            long now,
            long duration,
            bool opportunistic,
            ref int budget
        )
        {
            int node = 1;
            long time = _times[1]!.Value;
            while (node < _times.Length / 2)
            {
                node *= 2;
                if (_times[node] != time)
                    node++;
            }
            int block = node - _times.Length / 2;
            int first = block * Width;
            int initial = budget;
            int i = first;
            while (budget > 0 && i < Count && i < first + Width)
            {
                Slot slot = _items[i];
                if (owner.GetElapsedTime(slot.Timestamp, now).Ticks >= duration)
                {
                    if (!owner.TryExpireFixedLocked(slot.Entry, now, opportunistic))
                        return false;
                    budget--;
                    // Removal fills the hole with a different entry. A
                    // survivor has already been checked under its key.
                    if (Index(slot.Entry) == 0)
                        continue;
                }
                i++;
            }
            if (budget == initial)
                budget--;
            if (first < Count)
                SetTime(_times.Length / 2 + block, OldestInBlock(block));
            return true;
        }

        internal void Schedule(TimedEntry entry, long timestamp)
        {
            int index = Index(entry);
            if (index == 0)
            {
                if (Count == _items.Length)
                    Grow();
                index = ++Count;
                Index(entry) = index;
            }
            Place(index - 1, new Slot(entry, timestamp));
        }

        internal void Remove(TimedEntry entry)
        {
            int index = Index(entry) - 1;
            if (index < 0)
                return;
            Debug.Assert(_items[index].Entry == entry);
            Index(entry) = 0;
            int last = --Count;
            if (last != index)
            {
                var item = _items[last];
                Index(item.Entry) = index + 1;
                Place(index, item);
            }
            _items[last] = default;
            if (last % Width == 0)
                SetTime(_times.Length / 2 + last / Width, null);
        }

        private void Place(int index, Slot item)
        {
            _items[index] = item;
            int node = _times.Length / 2 + index / Width;
            if (_times[node] is not { } lower || Earlier(item.Timestamp, lower))
                SetTime(node, item.Timestamp);
        }

        private void SetTime(int node, long? time)
        {
            while (_times[node] != time)
            {
                _times[node] = time;
                if (node == 1)
                    break;
                if (
                    _times[node ^ 1] is { } sibling
                    && (time is null || Earlier(sibling, time.Value))
                )
                    time = sibling;
                node >>= 1;
            }
        }

        private long OldestInBlock(int block)
        {
            int first = block * Width;
            int end = Math.Min(first + Width, Count);
            long oldest = _items[first].Timestamp;
            for (int i = first + 1; i < end; i++)
                if (Earlier(_items[i].Timestamp, oldest))
                    oldest = _items[i].Timestamp;
            return oldest;
        }

        private void Grow()
        {
            // The existing tree becomes the left subtree of the new root.
            int capacity = _items.Length == 0 ? Width : checked(2 * _items.Length);
            var tree = new long?[2 * (capacity / Width)];
            for (int level = 1; level < _times.Length; level *= 2)
                Array.Copy(_times, level, tree, 2 * level, level);
            if (Count != 0)
                tree[1] = _times[1];
            Array.Resize(ref _items, capacity);
            _times = tree;
        }

        internal void Clear()
        {
            for (int i = 0; i < Count; i++)
                Index(_items[i].Entry) = 0;
            _items = [];
            _times = [];
            Count = 0;
        }

        internal void AssertInvariants()
        {
            int leaves = _times.Length / 2;
            for (int i = 0; i < Count; i++)
            {
                var slot = _items[i];
                if (
                    Index(slot.Entry) != i + 1
                    || _times[leaves + i / Width] is not { } lower
                    || Earlier(slot.Timestamp, lower)
                )
                    throw new InvalidOperationException("Inconsistent expiration slot.");
            }
            for (int i = leaves; i < _times.Length; i++)
                if (_times[i].HasValue != ((i - leaves) * Width < Count))
                    throw new InvalidOperationException("Inconsistent expiration block.");
            for (int i = 1; i < leaves; i++)
            {
                long? left = _times[2 * i];
                long? right = _times[2 * i + 1];
                var expected =
                    left is null || (right is not null && Earlier(right.Value, left.Value))
                        ? right
                        : left;
                if (_times[i] != expected)
                    throw new InvalidOperationException("Inconsistent expiration minimum.");
            }
        }
    }
}
