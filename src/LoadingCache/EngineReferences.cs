using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using LoadingCache.Policy;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // A bucket and its entire chain belong to one stripe at every size.
    // Readers borrow links without retaining or locking the entries.
    private sealed class EntryStore
    {
        private const int InitialCapacity = 17;
        private readonly IEqualityComparer<TKey>? _comparer;
        private Entry?[] _buckets;
        private Entry?[]? _growing;
        private KeyStripe[] _writers = [];

        // Weak entries store their identity hash in the same directory.
        // Dead keys are removed by entry identity, never by a new key probe.
        private readonly bool _weakKeys;
        private readonly bool _reusable;

        internal EntryStore(
            bool weakKeys,
            IEqualityComparer<TKey> comparer,
            int stripes,
            bool reusable
        )
        {
            _weakKeys = weakKeys;
            _reusable = reusable;
            WriterCount = stripes;
            _buckets = new Entry?[InitialSize];
            if (!ReferenceEquals(comparer, EqualityComparer<TKey>.Default))
                _comparer = comparer;
        }

        internal int WriterCount { get; }

        private int InitialSize => WriterCount == 1 ? InitialCapacity : WriterCount;

        internal void Attach(KeyStripe[] stripes)
        {
            System.Diagnostics.Debug.Assert(_writers.Length == 0 && stripes.Length == WriterCount);
            int budget = FreeBudgetPerStripe(0);
            foreach (var stripe in stripes)
                stripe.Budget = budget;
            Volatile.Write(ref _writers, stripes);
        }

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

        // A collision can exhaust a stripe's allowance long before the
        // directory needs to grow. Its owner can renew that hint locally.
        // The table is stable under this stripe. Other counts can move,
        // so only a later exclusive recount can authorize a resize.
        internal bool NeedsGrowth(KeyStripe owner)
        {
            if (owner.Count <= owner.Budget)
                return false;
            int free = _buckets.Length - (_buckets.Length >> 2);
            foreach (var stripe in _writers)
                free -= Volatile.Read(ref stripe.Count);
            if (free < 0)
                return true;
            owner.Budget = owner.Count + Math.Max(1, free / _writers.Length);
            return false;
        }

        internal void CheckCapacity(Action? beforeSwap = null, int expectedCount = 0)
        {
            int count = Count;
            if (count <= _buckets.Length - (_buckets.Length >> 2))
            {
                SetBudgets();
                return;
            }

            // A grow holds every writer. Combine the last two transfers on
            // a sustained fill, while keeping sparse directories proportional
            // to actual occupancy. A poor estimate never limits admission.
            if (count >= 1024 && count < expectedCount && expectedCount <= 3L * count)
                Resize(expectedCount, beforeSwap, nearCapacity: true);
            else
                Resize(count, beforeSwap);
        }

        // Spend only currently unused space. A skewed stripe can ask
        // for more without permanently partitioning directory space.
        private int FreeBudgetPerStripe(int count) =>
            Math.Max(1, (_buckets.Length - (_buckets.Length >> 2) - count) / WriterCount);

        private void SetBudgets()
        {
            int extra = FreeBudgetPerStripe(Count);
            foreach (var stripe in _writers)
                stripe.Budget = stripe.Count + extra;
        }

        internal IEnumerable<Entry> Entries => Enumerate(Volatile.Read(ref _buckets));

        private static IEnumerable<Entry> Enumerate(Entry?[] table, bool detach = false)
        {
            foreach (Entry? head in table)
            {
                var entry = head;
                while (entry is not null)
                {
                    var next = entry.HashNext;
                    if (detach)
                        Volatile.Write(ref entry.HashNext, null);
                    yield return entry;
                    entry = next;
                }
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
                var writers = Volatile.Read(ref _writers);
                int count = 0;
                if (writers.Length <= MinimumStripeCount)
                {
                    foreach (var stripe in writers)
                        count += Volatile.Read(ref stripe.Ready);
                    return count;
                }

                // A count publishes no entry data. Bound the whole sample
                // with fences so the independent atomic int reads inside
                // it can overlap. Wide tables have a power of two owners.
                Interlocked.MemoryBarrier();
                for (int i = 0; i < writers.Length; i += 4)
                    count +=
                        writers[i].Ready
                        + writers[i + 1].Ready
                        + writers[i + 2].Ready
                        + writers[i + 3].Ready;
                Interlocked.MemoryBarrier();
                return count;
            }
        }

        // Exclusive access freezes map membership and readiness. An entry-only
        // replacement can still overlap the copy, so acquire each atomic value.
        internal KeyValuePair<TKey, TValue>[] SnapshotAtomicResidents(PolicyOwner epoch)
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

        internal long CountMaterialized()
        {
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

        internal void PublishReady(Entry entry, Action? afterReady = null)
        {
            entry.PublishReady(afterReady);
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

        // The caller holds the key stripe or the coordinated gate.
        // Growth and unlink cannot change this chain. A racing reader
        // can only retain the same identity.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetLocked(TKey key, uint hash, [NotNullWhen(true)] out Entry? entry)
        {
            entry = Search(_buckets, null, 0, key, hash, out _);
            entry?.KeepIdentityLocked();
            return entry is not null;
        }

        // A miss takes the key and probes again before it can publish.
        // A concurrent resize or unlink need not be retried here.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetReplacement(TKey key, uint hash, [NotNullWhen(true)] out Entry? entry)
        {
            var table = Volatile.Read(ref _buckets);
            entry = Search(table, null, 0, key, hash, out int generation);
            return entry is not null && entry.TryKeepIdentity(generation);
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
            var table = Volatile.Read(ref _buckets);
            var first = Volatile.Read(ref table[Index(hash, table.Length)]);
            generation = 0;
            if (first is null)
            {
                entry = null;
                return false;
            }
            if (Matches(first, key, hash, out generation))
            {
                entry = first;
                return true;
            }
            entry = FindInChain(first, generation, key, hash, out generation);
            return entry is not null;
        }

        // Sample the stripe only for collision walks. A detached entry can
        // lose its suffix or even be recycled while Equals is running.
        // Re-read the head after the stamp and retry a miss if that happened.
        private Entry? FindInChain(Entry first, int seen, TKey key, uint hash, out int generation)
        {
            var writer = Writer(hash);
            while (true)
            {
                long stamp = Volatile.Read(ref writer.Unlinks);
                var table = Volatile.Read(ref _buckets);
                var found = Search(table, first, seen, key, hash, out generation);
                if (found is null && Volatile.Read(ref _growing) is { } next)
                    found = Search(next, first, seen, key, hash, out generation);
                if (
                    found is not null
                    || (
                        ReferenceEquals(table, Volatile.Read(ref _buckets))
                        && stamp == Volatile.Read(ref writer.Unlinks)
                    )
                )
                    return found;
            }
        }

        private Entry? Search(
            Entry?[] table,
            Entry? first,
            int seen,
            TKey key,
            uint hash,
            out int generation
        )
        {
            var entry = Volatile.Read(ref table[Index(hash, table.Length)]);
            while (entry is not null)
            {
                if (
                    (!ReferenceEquals(entry, first) || (seen != 0 && entry.Generation != seen))
                    && Matches(entry, key, hash, out generation)
                )
                    return entry;
                entry = Volatile.Read(ref entry.HashNext);
            }
            generation = 0;
            return null;
        }

        // Under the stripe, prove absence without calling a comparer. An
        // equal hash, including a collision, needs the full key lookup.
        internal bool HasHashLocked(uint hash)
        {
            var table = _buckets;
            for (
                var item = table[Index(hash, table.Length)];
                item is not null;
                item = item.HashNext
            )
                if (item.Hash == hash)
                    return true;
            return false;
        }

        // The caller has excluded any earlier mapping for this key.
        // Bulk installation computes every user hash before the first insert.
        internal void Insert(Entry entry)
        {
            Entry?[] table = _buckets;
            var owner = Writer(entry.Hash);
            ref Entry? slot = ref table[Index(entry.Hash, table.Length)];
            Volatile.Write(ref entry.HashNext, slot);
            Volatile.Write(ref slot, entry);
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
            Resize((long)Count + count);
        }

        // Leave substantial headroom before stopping writers to rehash.
        internal bool CanTrim(int estimate) =>
            _buckets.Length >= 16384 && estimate <= _buckets.Length / 8;

        internal void Trim(int estimate, Action? beforeSwap)
        {
            // Weight mixes can change and pending loads also need slots.
            int count = Math.Max(Count, estimate);
            if (CanTrim(count))
                Resize(Math.Max(1, count), beforeSwap, nearCapacity: true);
        }

        private void Resize(long requested, Action? beforeSwap = null, bool nearCapacity = false)
        {
            // Keep a prime number of buckets per writer. The largest
            // usable count is capacity - floor(capacity / 4).
            int stripes = _writers.Length;
            long minimum = (requested - 1) * 4 / (3 * stripes) + 1;
            long perStripe = HashTableSizes.AtLeast(minimum, nearCapacity);
            int size = (int)Math.Min(Array.MaxLength & -stripes, perStripe * stripes);
            if (size == _buckets.Length)
            {
                foreach (var writer in _writers)
                    writer.Budget = int.MaxValue;
                return;
            }

            var next = new Entry?[size];
            // One stripe bounds every bin. Allocate before exposing any
            // partial transfer so a failed allocation leaves the old table intact.
            int capacity = 0;
            foreach (var writer in _writers)
                capacity = Math.Max(capacity, writer.Count);
            var bin = new Entry[capacity];

            // Transfer each bin tail first. When an old link changes, its
            // entire former suffix is already reachable from the new table.
            // Readers can finish in either table even if the grower pauses.
            Volatile.Write(ref _growing, next);
            foreach (var first in _buckets)
            {
                if (first is null)
                    continue;
                if (first.HashNext is null)
                {
                    ref var target = ref next[Index(first.Hash, size)];
                    if (target is not null)
                        Volatile.Write(ref first.HashNext, target);
                    Volatile.Write(ref target, first);
                    continue;
                }
                int depth = 0;
                for (var current = first; current is not null; current = current.HashNext)
                    bin[depth++] = current;
                while (depth != 0)
                {
                    var entry = bin[--depth];
                    ref var head = ref next[Index(entry.Hash, size)];
                    Volatile.Write(ref entry.HashNext, head);
                    Volatile.Write(ref head, entry);
                }
            }
            try
            {
                beforeSwap?.Invoke();
            }
            finally
            {
                Volatile.Write(ref _buckets, next);
                Volatile.Write(ref _growing, null);
                SetBudgets();
            }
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

        // Publish the replacement in place before invalidating the old
        // link. A retained token must not keep other mappings alive.
        private bool Splice(Entry entry, Entry? replacement)
        {
            ref var slot = ref _buckets[Index(entry.Hash, _buckets.Length)];
            while (slot is { } current)
            {
                if (ReferenceEquals(current, entry))
                {
                    if (replacement is not null)
                        replacement.HashNext = current.HashNext;
                    Volatile.Write(ref slot, replacement ?? current.HashNext);
                    var writer = Writer(entry.Hash);
                    Volatile.Write(ref writer.Unlinks, unchecked(writer.Unlinks + 1));
                    Volatile.Write(ref current.HashNext, null);
                    return true;
                }
                slot = ref current.HashNext;
            }
            return false;
        }

        // The caller owns the key or policy, either of which excludes growth.
        internal bool IsCurrent(Entry entry)
        {
            var writer = Writer(entry.Hash);
            ref var head = ref _buckets[Index(entry.Hash, _buckets.Length)];
            long stamp;
            do
            {
                stamp = Volatile.Read(ref writer.Unlinks);
                var current = Volatile.Read(ref head);
                while (current is not null)
                {
                    if (ReferenceEquals(current, entry))
                        return true;
                    current = Volatile.Read(ref current.HashNext);
                }
            } while (stamp != Volatile.Read(ref writer.Unlinks));
            return false;
        }

        // Capture the old buckets now, before returning the lazy traversal.
        // One release store removes all keys for new lookups. Older readers
        // and retirement can traverse the detached table without any splices.
        internal IEnumerable<Entry> DetachAll()
        {
            Entry?[] previous = _buckets;
            if (Count == 0 && previous.Length == InitialSize)
                return [];

            Volatile.Write(ref _buckets, new Entry?[InitialSize]);
            foreach (var stripe in _writers)
            {
                stripe.Count = 0;
                Volatile.Write(ref stripe.Ready, 0);
            }
            SetBudgets();
            return Enumerate(previous, detach: true);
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
