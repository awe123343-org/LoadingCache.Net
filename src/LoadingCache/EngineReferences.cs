using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // Adjacent hashes stay together. Every bucket belongs to exactly
    // one writer stripe at every capacity. A new directory or growth
    // publishes one fresh array while all writers are excluded.
    // A slot is null, a resident/placeholder Entry, or a collision chain
    // ending in an Entry. An entry never retains neighbours in its hash bin.
    private sealed class EntryStore
    {
        private const int InitialCapacity = 17;
        private readonly IEqualityComparer<TKey>? _comparer;
        private object?[] _buckets;
        private readonly KeyStripe[] _writers;

        // Weak entries store their identity hash in the same directory.
        // Dead keys are removed by entry identity, never by a new key probe.
        private readonly bool _weakKeys;
        private readonly bool _reusable;

        private sealed class Collision(Entry entry, object next)
        {
            internal readonly Entry Head = entry;

            // Always a live suffix. The nullable ref matches a bucket slot
            // so the writer can splice either location through a single ref.
            internal object? Next = next;
        }

        internal EntryStore(
            bool weakKeys,
            IEqualityComparer<TKey> comparer,
            KeyStripe[] stripes,
            bool reusable
        )
        {
            _weakKeys = weakKeys;
            _reusable = reusable;
            _writers = stripes;
            _buckets = new object?[InitialSize];
            SetBudgets();
            if (!ReferenceEquals(comparer, EqualityComparer<TKey>.Default))
                _comparer = comparer;
        }

        private int InitialSize => _writers.Length == 1 ? InitialCapacity : StripeCount;

        private KeyStripe Writer(uint hash) => _writers[StripeIndex(hash, _writers.Length)];

        internal int Count
        {
            get
            {
                int total = 0;
                foreach (var stripe in _writers)
                    total += stripe.Count;
                return total;
            }
        }

        internal void CheckCapacity()
        {
            int count = Count;
            if (count > _buckets.Length - (_buckets.Length >> 2))
                Grow(count);
            else
                SetBudgets();
        }

        // Spend only currently unused space. A skewed stripe can ask
        // for more without permanently partitioning directory space.
        private void SetBudgets()
        {
            int free = _buckets.Length - (_buckets.Length >> 2) - Count;
            int extra = Math.Max(1, free / _writers.Length);
            foreach (var stripe in _writers)
                stripe.Budget = stripe.Count + extra;
        }

        internal IEnumerable<Entry> Entries => Enumerate(Volatile.Read(ref _buckets));

        private static IEnumerable<Entry> Enumerate(object?[] table)
        {
            for (int i = 0; i < table.Length; ++i)
            {
                object? slot = Volatile.Read(ref table[i]);
                while (slot is Collision link)
                {
                    yield return link.Head;
                    slot = Volatile.Read(ref link.Next);
                }
                if (slot is Entry last)
                    yield return last;
            }
        }

        // Exclusive access freezes membership during the copy. Callers
        // can retire entries while traversing the result.
        internal Entry[] Snapshot()
        {
            int count = Count;
            if (count == 0)
                return [];
            var snapshot = new Entry[count];
            int index = 0;
            foreach (Entry entry in Entries)
                snapshot[index++] = entry;
            return snapshot;
        }

        internal int ResidentCount
        {
            get
            {
                int count = 0;
                foreach (var stripe in _writers)
                    count += Volatile.Read(ref stripe.Ready);
                return count;
            }
        }

        // Exclusive access freezes map membership and readiness. An entry-only
        // replacement can still overlap the copy, so acquire each atomic value.
        internal KeyValuePair<TKey, TValue>[] SnapshotAtomicResidents(long epoch)
        {
            int count = ResidentCount;
            if (count == 0)
                return [];
            var snapshot = new KeyValuePair<TKey, TValue>[count];
            int copied = 0;
            foreach (Entry entry in Entries)
            {
                if (
                    entry.Epoch == epoch
                    && entry.IsReady
                    && !entry.PolicyDetached
                    && entry.TryGetKey(out TKey? key)
                )
                    snapshot[copied++] = new(key, entry.ReadStrongValueAtomic());
            }
            if (copied != snapshot.Length)
                Array.Resize(ref snapshot, copied);
            return snapshot;
        }

        internal long CountMaterialized(bool weakValues)
        {
            if (!_weakKeys && !weakValues)
                return ResidentCount;
            long count = 0;
            foreach (Entry entry in Entries)
                if (IsMaterialized(entry))
                    ++count;
            return count;
        }

        private static bool IsMaterialized(Entry entry) =>
            Volatile.Read(ref entry.IsReady)
            && !Volatile.Read(ref entry.PolicyDetached)
            && entry.TryGetKey(out _)
            && !entry.IsValueCollected;

        internal void PublishReady(Entry entry)
        {
            entry.PublishReady();
            var writer = Writer(entry.Hash);
            Volatile.Write(ref writer.Ready, writer.Ready + 1);
        }

        internal void SetPolicyDetached(Entry entry, bool detached)
        {
            if (entry.PolicyDetached == detached || entry.Retired)
            {
                return;
            }

            entry.PolicyDetached = detached;
            var writer = Writer(entry.Hash);
            Volatile.Write(ref writer.Ready, writer.Ready + (detached ? -1 : 1));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal uint Hash(TKey key) =>
            unchecked((uint)(_comparer is null ? key.GetHashCode() : _comparer.GetHashCode(key)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Index(uint hash, int length) => (int)(Spread(hash) % (uint)length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Matches(Entry entry, TKey key, uint hash, out int generation)
        {
            while (true)
            {
                generation = _reusable ? entry.Generation : 0;
                if (generation < 0 || entry.Hash != hash)
                    return false;
                if (_weakKeys)
                    return entry.TryGetKey(out TKey? target) && ReferenceEquals(target, key);
                TKey stored = entry.ReadKey(generation);
                if (!typeof(TKey).IsValueType && ReferenceEquals(stored, key))
                    return true;

                // Keep cleared keys out of user code. Retaining an identity
                // can also change the generation without removing the key.
                if (generation != 0 && entry.Generation != generation)
                    continue;
                return _comparer is null
                    ? EqualityComparer<TKey>.Default.Equals(stored, key)
                    : _comparer.Equals(stored, key);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetValue(TKey key, [NotNullWhen(true)] out Entry? entry)
        {
            // The object overload boxes value-type keys in .NET 8 Tier 0.
            if (key is null)
                throw new ArgumentNullException(nameof(key));
            return TryGetValue(key, Hash(key), out entry);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetValue(TKey key, uint hash, [NotNullWhen(true)] out Entry? entry)
        {
            // Every caller that takes the entry itself gets a permanent
            // identity, including transforms, task views and refreshes.
            while (TryPeek(key, hash, out entry, out int generation))
                if (entry.TryKeepIdentity(generation))
                    return true;
            return false;
        }

        // The caller must validate the snapshot or retain this generation
        // before letting an entry escape. Both read modes share one probe.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryPeek(
            TKey key,
            uint hash,
            [NotNullWhen(true)] out Entry? entry,
            out int generation
        )
        {
            object?[] table = Volatile.Read(ref _buckets);
            object? slot = Volatile.Read(ref table[Index(hash, table.Length)]);
            generation = 0;
            if (slot is null)
            {
                entry = null;
                return false;
            }
            if (slot is Entry last)
                entry = Matches(last, key, hash, out generation) ? last : null;
            else
                entry = FindCollision(slot, key, hash, out generation);
            return entry is not null;
        }

        private Entry? FindCollision(object slot, TKey key, uint hash, out int generation)
        {
            while (slot is Collision link)
            {
                if (Matches(link.Head, key, hash, out generation))
                    return link.Head;
                slot = Volatile.Read(ref link.Next)!;
            }
            var last = (Entry)slot;
            return Matches(last, key, hash, out generation) ? last : null;
        }

        // The caller has excluded any earlier mapping for this key.
        // Bulk installation computes every user hash before the first insert.
        internal void Insert(Entry entry)
        {
            object?[] table = _buckets;
            var owner = Writer(entry.Hash);
            ref object? slot = ref table[Index(entry.Hash, table.Length)];
            Volatile.Write(ref slot, slot is null ? entry : new Collision(entry, slot));
            // A paused reader may still have this object via an old
            // directory. Open the next generation only after insertion.
            int generation = entry.Generation;
            if (generation < 0)
                entry.Generation = -generation;
            ++owner.Count;
            if (entry.IsReady)
                Volatile.Write(ref owner.Ready, owner.Ready + 1);
            if (_writers.Length == 1 && owner.Count > owner.Budget)
                CheckCapacity();
        }

        internal void Reserve(int count)
        {
            if (count <= _buckets.Length - (_buckets.Length >> 2) - Count)
                return;
            Grow((long)Count + count);
        }

        private object?[] Grow(long requested)
        {
            // The largest usable count is capacity - floor(capacity / 4).
            int size = HashTableSizes.AtLeast((requested - 1) * 4 / 3 + 1);
            if (_writers.Length > 1)
            {
                // Keep a prime number of buckets per writer so that
                // regular strides still distribute inside each stripe.
                long perStripe = HashTableSizes.AtLeast(
                    (requested - 1) * 4 / (3 * StripeCount) + 1
                );
                size = (int)Math.Min(Array.MaxLength & -StripeCount, perStripe * StripeCount);
            }
            if (size <= _buckets.Length)
            {
                foreach (var writer in _writers)
                    writer.Budget = int.MaxValue;
                return _buckets;
            }
            var next = new object?[size];
            // Old readers own the old links until they finish. Build a
            // separate directory, then publish it in one release operation.
            foreach (Entry entry in Entries)
            {
                ref object? slot = ref next[Index(entry.Hash, next.Length)];
                slot = slot is null ? entry : new Collision(entry, slot);
            }
            Volatile.Write(ref _buckets, next);
            SetBudgets();
            return next;
        }

        internal bool TryExchangeExact(Entry entry, Entry? replacement)
        {
            if (!Splice(entry, replacement))
                return false;
            var owner = Writer(entry.Hash);
            if (replacement is null)
                owner.Count--;
            bool before = entry.IsReady && !entry.PolicyDetached;
            bool after = replacement is { IsReady: true };
            if (before != after)
                Volatile.Write(ref owner.Ready, owner.Ready + (after ? 1 : -1));
            return true;
        }

        // Commit a replacement at its original position in one release
        // store. Unlinking and then prepending would skip both versions for
        // a reader that already passed the head. Old links retain a complete
        // suffix for readers traversing an earlier version of this bin.
        private bool Splice(Entry entry, Entry? replacement)
        {
            ref object? slot = ref _buckets[Index(entry.Hash, _buckets.Length)];
            if (ReferenceEquals(slot, entry))
            {
                Volatile.Write<object?>(ref slot, replacement);
                return true;
            }
            while (slot is Collision link)
            {
                if (ReferenceEquals(link.Head, entry))
                {
                    Volatile.Write(
                        ref slot,
                        replacement is null ? link.Next : new Collision(replacement, link.Next!)
                    );
                    return true;
                }
                if (ReferenceEquals(link.Next, entry))
                {
                    if (replacement is null)
                        Volatile.Write(ref slot, link.Head);
                    else
                        Volatile.Write(ref link.Next, replacement);
                    return true;
                }
                slot = ref link.Next;
            }
            return false;
        }

        internal bool IsCurrent(Entry entry)
        {
            object?[] table = Volatile.Read(ref _buckets);
            object? slot = Volatile.Read(ref table[Index(entry.Hash, table.Length)]);
            while (slot is Collision link)
            {
                if (ReferenceEquals(link.Head, entry))
                    return true;
                slot = Volatile.Read(ref link.Next);
            }
            return ReferenceEquals(slot, entry);
        }

        // Capture the old buckets now, before returning the lazy traversal.
        // One release store removes all keys for new lookups. Older readers
        // and retirement can traverse the detached table without any splices.
        internal IEnumerable<Entry> DetachAll()
        {
            object?[] previous = _buckets;
            if (Count == 0 && previous.Length == InitialSize)
                return [];

            Volatile.Write(ref _buckets, new object?[InitialSize]);
            foreach (var stripe in _writers)
            {
                stripe.Count = 0;
                Volatile.Write(ref stripe.Ready, 0);
            }
            SetBudgets();
            return Enumerate(previous);
        }
    }

    private readonly bool _weakKeys;
    private readonly bool _weakValues;

    private void CleanUpCollectedReferencesLocked()
    {
        if (!_weakKeys && !_weakValues)
        {
            return;
        }

        foreach (Entry entry in _entries.Snapshot())
        {
            if (
                (_weakKeys && !entry.TryGetKey(out _))
                || (_weakValues && Volatile.Read(ref entry.IsReady) && entry.IsValueCollected)
            )
            {
                RemoveCurrentEntryLocked(entry, collected: true);
            }
        }
    }
}
