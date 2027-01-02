using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // The directory and load registries are partitioned by key. Capacity
    // is global. Eviction takes only the selected victim's stripe in
    // addition to any key already held by an inline admission.
    private const int MinimumStripeCount = 16;
    private const int DefaultWriteCapacity = 256;
    private const int MaxConcurrentWriteCapacity = 2048;
    private const int FullJournalThreshold = 32;
    private const int ContendedRecheckMilliseconds = 20;
    private const int MaxAssistedBatches = 32;
    private const int QuietBatchesForReuse = 4;
    private static readonly TimeSpan RefillBudget = TimeSpan.FromMicroseconds(250);

    // More independent key owners reduce contention during replay. Divide
    // the existing journal budget, keeping at least 32 changes per stripe
    // when widening. Small caches and narrow machines stay at the floor.
    private static int KeyStripeCount(int capacity, int processorStripes) =>
        Math.Max(
            MinimumStripeCount,
            Math.Min(
                Math.Min(capacity, MaxConcurrentWriteCapacity) / FullJournalThreshold,
                processorStripes
            )
        );

    // At most 1/32 of the configured maximum above the small-cache
    // floor. The allocation is lazy, bounded, and fixed across resizes.
    private static int ConcurrentWriteCapacity(int maximum)
    {
        int capacity = DefaultWriteCapacity;
        while (capacity < MaxConcurrentWriteCapacity && (capacity << 1) <= maximum / 32)
            capacity <<= 1;
        return capacity;
    }

    // An empty array means independent writers have yet to start.
    // The configured stripe count and journal capacity never change.
    private KeyStripe[] _stripes = [];
    private int _coldExclusiveDepth;
    private readonly int _stripeCapacity;
    private volatile bool _assisting;
    private int _capacityWaiters;
    private int _unclaimedSlots;

    // Keep three quarters of each large journal for that key owner.
    // The remaining slots can follow skew without changing the bound
    // on unfinished publications or merging independent key locks.
    private int SharedSlotsPerStripe =>
        _stripeCapacity >= FullJournalThreshold ? _stripeCapacity / 4 : 0;

    // Written and read by the policy owner only.
    private bool _batchVictims;
    private byte _quietBatches;
    private bool HasKeyStripes => _stripeCapacity != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Spread(uint hash) => hash ^ (hash >> 16);

    private static int StripeIndex(uint hash, int length) =>
        (int)(Spread(hash) & (uint)(length - 1));

    private object KeyOwner(uint hash) => HasKeyStripes ? ForHash(hash) : _gate;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private KeyStripe ForHash(uint hash) => _stripes[StripeIndex(hash, _stripes.Length)];

    // A single policy owner advances all consumer cursors. Pack them
    // together and away from the producer tails on the key stripes.
    private struct PolicyCursors(int cursor)
    {
        internal long Applied;
        internal int Released = cursor;
        internal int Head = cursor;
        internal int Cut = cursor;
    }

    // This state outlives the table. Clearing membership must not release
    // outstanding work or lose the installer of a detached load.
    private sealed class KeyStripe(int cursor, PolicyCursors[] cursors, int index, int dedicated)
    {
        // Keep directory links here, on the engine side of the weak observer.
        // A suspended backend owns its flight, but must not root a hash bucket
        // or the resident policy queues via a pending entry or a refresh.
        internal List<(Flight Flight, object? Mappings)>? Active;
        internal PendingObserver? SpareObserver;
        internal int Reserved;
        internal int Executing;
        internal int Running;
        internal int Budget;
        internal int Count;
        internal int Ready;
        internal long Unlinks;
        internal object? MissingObservation;

        // Set and consumed under one key ownership. The writer that recorded
        // the change may not return before the policy has applied it.
        internal bool Urgent;

        // One producer (the key owner) and one consumer (policy).
        // [Head, Cut) awaits replay. [Cut, Tail) belongs to the next pass.
        // Applied changes in [Released, Head) can still have outstanding
        // victims. Cursor differences stay bounded across integer wrap.
        internal Entry?[] Changes = [];
        internal readonly int Dedicated = dedicated;
        internal int Borrowed;

        // Keep the ring for the next burst. Enter buffered mode under
        // the key lock and leave it only while holding both owners.
        internal bool Buffered;
        internal int Tail = cursor;
        internal long Offered;
        internal long Full;
        internal long Discarded;

        internal ref int Head => ref cursors[index].Head;
        internal ref int Released => ref cursors[index].Released;
        internal ref int Cut => ref cursors[index].Cut;
        internal ref long Applied => ref cursors[index].Applied;

        // The policy owner links the victims of one batch through their
        // retired policy nodes, then takes this key lock once for them all.
        internal Entry? Victims;
        internal Entry? Spare;
        internal int SpareCount;
        internal int Pending => unchecked(Volatile.Read(ref Tail) - Volatile.Read(ref Cut));
        internal int Backlog => unchecked(Volatile.Read(ref Tail) - Head);
        internal int Charged => unchecked(Volatile.Read(ref Tail) - Volatile.Read(ref Released));

        internal bool HasRoom(int needed)
        {
            int length = Changes.Length;
            if (length == 0)
                return true;
            // Small rings guarantee a second batch even during a slow
            // replay. Larger rings can use all slots outside the batch.
            if (length < FullJournalThreshold)
                return Pending <= length / 2 - needed;
            return Charged <= Dedicated + Volatile.Read(ref Borrowed) - needed;
        }

        // Freeze the prefix before replaying any stripe. On a small
        // journal this also grants the next half to the producer.
        internal bool Capture()
        {
            // Preserve the remainder of an interrupted pass.
            if (Head != Cut)
                return true;
            int tail = Volatile.Read(ref Tail);
            if (Head == tail)
                return false;
            Volatile.Write(ref Cut, tail);
            return true;
        }

        internal void Record(Entry entry)
        {
            Debug.Assert(Monitor.IsEntered(this) && HasRoom(1));
            int tail = Tail;
            Changes[tail & (Changes.Length - 1)] = entry;
            if (Offered < long.MaxValue)
                Offered++;
            // The full fence orders publication before this producer
            // observes an armed backstop. The callback disarms by CAS
            // before reading Tail, so it either sees this entry or the
            // producer can start the next deadline.
            Interlocked.Exchange(ref Tail, unchecked(tail + 1));
        }

        // The policy owner has applied a prefix of its captured batch.
        internal void Release(int count)
        {
            int from = Head & (Changes.Length - 1);
            int first = Math.Min(count, Changes.Length - from);
            Array.Clear(Changes, from, first);
            Array.Clear(Changes, 0, count - first);
            Applied = SaturatingAdd(Applied, count);
            Head = unchecked(Head + count);
        }

        internal void Clear()
        {
            Borrowed = 0;
            Spare = null;
            SpareCount = 0;
            Discarded = SaturatingAdd(Discarded, Backlog);
            Array.Clear(Changes);
            Head = Tail;
            Volatile.Write(ref Cut, Tail);
            Volatile.Write(ref Released, Tail);
        }
    }

    // Keep the ownership receipt on the stack. A negative index means
    // the caller owns the control gate and all configured key locks.
    private readonly struct Mutation : IDisposable
    {
        internal const int ColdExclusive = -2;
        private readonly CacheEngine<TKey, TValue> _owner;
        private readonly int _index;
        private readonly int _tail;

        internal Mutation(CacheEngine<TKey, TValue> owner, int index = -1, int tail = 0)
        {
            _owner = owner;
            _index = index;
            _tail = tail;
        }

        public void Dispose()
        {
            if (_index >= 0)
                _owner.ExitKey(_owner._stripes[_index], _tail);
            else if (_owner.HasKeyStripes)
                _owner.ExitExclusive(_index == ColdExclusive);
            else
                Monitor.Exit(_owner._gate);
        }
    }

    private readonly bool _directPublication;

    private void ExitKey(KeyStripe stripe, int tail)
    {
        bool changed = stripe.Tail != tail;
        bool grow = _entries.NeedsGrowth(stripe);
        bool urgent = stripe.Urgent;
        stripe.Urgent = false;
        int end = stripe.Tail;
        Monitor.Exit(stripe);
        if (grow)
            CheckCapacity(stripe);
        if (urgent)
            SettleChanges(stripe, end);
        else if (changed)
            AfterChange(stripe);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Mutation EnterKey(uint hash, int required = 0, bool sharedLoad = false)
    {
        var owners = Volatile.Read(ref _stripes);
        if (owners.Length == 0)
            owners = StartWriters();
        if (owners.Length == 1)
        {
            Monitor.Enter(_gate);
            return new(this);
        }

        int index = StripeIndex(hash, owners.Length);
        var stripe = owners[index];
        Monitor.Enter(stripe);
        if (
            Volatile.Read(ref _disposed) == 0
            && (required == 0 || ReserveChanges(stripe, required))
        )
            return new(this, index, stripe.Tail);
        return EnterUnderPressure(index, required, sharedLoad);
    }

    // Only the stripe owner changes a loan. Occupancy includes every captured
    // change until ALL its victims are retired. Repay on the next write
    // once there is a chunk of slack to avoid bouncing at the boundary.
    private bool ReserveChanges(KeyStripe stripe, int required)
    {
        Debug.Assert(Monitor.IsEntered(stripe) && required is 1 or 2);
        if (stripe.Changes.Length < FullJournalThreshold)
            return stripe.HasRoom(required);

        int needed = stripe.Charged + required;
        int chunk = _stripeCapacity / 8;
        int borrowed = stripe.Borrowed;
        if (needed <= stripe.Dedicated + borrowed)
        {
            if (borrowed != 0 && needed <= stripe.Dedicated - chunk)
                ReturnLoan(stripe);
            return true;
        }
        if (needed > stripe.Changes.Length)
            return false;
        if (Interlocked.Add(ref _unclaimedSlots, -chunk) < 0)
        {
            Interlocked.Add(ref _unclaimedSlots, chunk);
            return false;
        }
        stripe.Borrowed = borrowed + chunk;
        return true;
    }

    private void ReturnLoan(KeyStripe stripe)
    {
        Debug.Assert(Monitor.IsEntered(stripe));
        int slots = stripe.Borrowed;
        stripe.Borrowed = 0;
        Interlocked.Add(ref _unclaimedSlots, slots);
    }

    // First access synchronises with Clear, shutdown and engine-wide
    // snapshots. Subsequent writers take only the selected stripe.
    private KeyStripe[] StartWriters()
    {
        lock (_entries)
        {
            if (_stripes.Length == 0)
                InitializeStripes();
            return _stripes;
        }
    }

    private void InitializeStripes()
    {
        int cursor = _testHooks?.InitialWriteCursor ?? 0;
        var owners = new KeyStripe[_entries.WriterCount];
        var cursors = new PolicyCursors[owners.Length];
        _unclaimedSlots = owners.Length * SharedSlotsPerStripe;
        for (int i = 0; i < owners.Length; i++)
        {
            cursors[i] = new PolicyCursors(cursor);
            owners[i] = new KeyStripe(cursor, cursors, i, _stripeCapacity - SharedSlotsPerStripe);
        }
        // A custom clock can re-enter from a dictionary count. Preserve
        // every outstanding exclusive scope before publishing the owners.
        for (int level = 0; level < _coldExclusiveDepth; level++)
            foreach (var stripe in owners)
                Monitor.Enter(stripe);
        _entries.Attach(owners);
        Volatile.Write(ref _stripes, owners);
    }

    // Entered with one key lock. During shutdown the final flight can
    // close the shared cancellation source only with the whole registry
    // stable. At capacity, release the key before helping eviction, which
    // may select a victim from this stripe or any other stripe.
    private Mutation EnterUnderPressure(int index, int required, bool sharedLoad)
    {
        var stripe = _stripes[index];
        while (Volatile.Read(ref _disposed) == 0)
        {
            if (ReserveChanges(stripe, required))
                return new(this, index, stripe.Tail);
            if (stripe.Full < long.MaxValue)
                stripe.Full++;
            Monitor.Exit(stripe);
            _testHooks?.OnWriteStripeFull?.Invoke();
            if (TryEnterForCapacity(stripe, required, sharedLoad))
            {
                try
                {
                    if (_disposed == 0 && !stripe.HasRoom(required))
                        DrainChanges();
                }
                finally
                {
                    Monitor.Exit(_gate);
                }
            }
            Monitor.Enter(stripe);
        }
        Monitor.Exit(stripe);
        return EnterExclusive();
    }

    // An unlocked check can only suggest a retry. The stripe owner always
    // validates the reservation again before touching the journal.
    private bool TryEnterForCapacity(KeyStripe stripe, int required, bool sharedLoad)
    {
        if (stripe.HasRoom(required))
            return false;

        if (sharedLoad)
        {
            // A single parked completion can stall many independent callers.
            // Give the current batch a chance to make room, then recheck
            // once before joining the ordinary wait for the policy lock.
            if (Monitor.TryEnter(_gate, millisecondsTimeout: 1))
                return true;
            if (stripe.HasRoom(required))
                return false;
        }

        // Only writers about to block for space ask the current owner
        // to keep helping. A grant is still checked under the key.
        int waiters = Interlocked.Increment(ref _capacityWaiters);
        try
        {
            // Successive helpers can release this prefix many times
            // before a parked writer ever wins the policy monitor.
            // Leave one waiter on the normal path. A late contender
            // can use a grant once, without polling or waking the group.
            if (
                waiters > 1
                && !sharedLoad
                && _stripeCapacity >= FullJournalThreshold
                && _evictionListener is null
                && _assisting
            )
            {
                if (Monitor.TryEnter(_gate, ContendedRecheckMilliseconds))
                    return true;
                _testHooks?.BeforeCapacityRecheck?.Invoke();
                if (stripe.HasRoom(required))
                    return false;
            }
            Monitor.Enter(_gate);
            return true;
        }
        finally
        {
            Interlocked.Decrement(ref _capacityWaiters);
        }
    }

    private Mutation EnterFlight(Flight flight, int required = 0) =>
        EnterKey(flight.RegistryHash, required);

    private void CheckCapacity(KeyStripe stripe)
    {
        using (EnterExclusive())
        {
            if (stripe.Count <= stripe.Budget)
                return;
            try
            {
                _entries.CheckCapacity(
                    _testHooks?.BeforeDirectorySwap,
                    _policy.EstimateFullCount()
                );
            }
            catch (OutOfMemoryException)
            {
                // The change is already committed and may own a running
                // load. Longer chains stay correct. The next insertion
                // in this stripe retries the growth.
            }
        }
    }

    // Global changes take the policy gate, stripes in index order,
    // then individual entries. No stripe owner waits for the policy
    // gate. Growth, pressure relief and scheduling follow release.
    private Mutation EnterExclusive()
    {
        Monitor.Enter(_gate);
        if (!HasKeyStripes)
            return new(this);
        int held = 0;
        try
        {
            if (Volatile.Read(ref _stripes).Length == 0)
            {
                // A policy drain must never stall the first mutation. Only
                // global changes join initialisation on the directory.
                Monitor.Enter(_entries);
                if (_stripes.Length == 0)
                {
                    _coldExclusiveDepth++;
                    return new(this, Mutation.ColdExclusive);
                }
                Monitor.Exit(_entries);
            }
            for (; held < _stripes.Length; held++)
                Monitor.Enter(_stripes[held]);
            return new(this);
        }
        catch
        {
            while (held != 0)
                Monitor.Exit(_stripes[--held]);
            Monitor.Exit(_gate);
            throw;
        }
    }

    private void ExitExclusive(bool cold)
    {
        for (int i = _stripes.Length - 1; i >= 0; i--)
            Monitor.Exit(_stripes[i]);
        if (cold)
        {
            _coldExclusiveDepth--;
            Monitor.Exit(_entries);
        }
        Monitor.Exit(_gate);
    }

    private void AfterChange(KeyStripe stripe)
    {
        int pending = stripe.Pending;
        if (pending <= 0 || Volatile.Read(ref _disposed) != 0)
            return;
        // The hint avoids piling more contenders on a busy policy
        // monitor. Only that monitor authorizes a drain.
        if (pending >= _stripeCapacity / 4 && !_assisting && Monitor.TryEnter(_gate))
        {
            try
            {
                _assisting = true;
                // A refill tells us about new work on this stripe. Time
                // only the extra work after the initial batch. Return
                // space and finish each batch before deciding to continue.
                var clock = _testHooks?.WritePacingClock ?? TimeProvider.System;
                long started = 0;
                for (int pass = 1; pass <= MaxAssistedBatches; pass++)
                {
                    if (_disposed != 0 || !DrainChanges() || stripe.Pending <= 0)
                        break;
                    _policy.ObserveConcurrentWrites();
                    if (_stripeCapacity < FullJournalThreshold)
                        break;
                    if (_evictionListener is not null)
                    {
                        if (_currentEvictionScope?.CanContinue(this) != true)
                            break;
                    }
                    else if (pass == 1)
                        started = clock.GetTimestamp();
                    else if (
                        Volatile.Read(ref _capacityWaiters) == 0
                        && clock.GetElapsedTime(started) >= RefillBudget
                    )
                        break;
                }
            }
            finally
            {
                _assisting = false;
                Monitor.Exit(_gate);
            }
            return;
        }
        DeferPolicyWriteMaintenance();
    }

    // An empty queue does not prove that a change was applied. Another owner
    // may have captured it and still be replaying, so wait for the gate and
    // compare positions. An interrupted pass can leave more than one batch.
    private void SettleChanges(KeyStripe stripe, int end)
    {
        lock (_gate)
        {
            while (_disposed == 0 && unchecked(end - stripe.Head) > 0)
                DrainChanges();
        }
    }

    // Capture at most one batch per stripe, even under unending writes.
    // Changes for a key stay ordered. Admission is global and can pick
    // a victim from any stripe. No capacity is partitioned by hash.
    private bool DrainChanges()
    {
        Debug.Assert(Monitor.IsEntered(_gate));
        bool work = false;
        foreach (var stripe in Volatile.Read(ref _stripes))
            work |= stripe.Capture();
        if (!work)
            return false;
        _policy.BeginChanges();
        // Producers keep updating their stripe while this batch replays.
        _batchVictims = true;
        try
        {
            AdvanceExpirationForChangesLocked();
            foreach (var stripe in _stripes)
                Replay(stripe);
            _policy.FinishChanges(_hasExpiration);
        }
        finally
        {
            _batchVictims = false;
            try
            {
                foreach (var stripe in _stripes)
                    if (stripe.Victims is not null)
                        RetireVictims(stripe);
            }
            finally
            {
                // One admission may evict from any stripe. Keep its space
                // charged until all retirements finish, even across stripes.
                // An interrupted replay releases only the applied prefix.
                if (_stripeCapacity >= FullJournalThreshold)
                    foreach (var stripe in _stripes)
                        if (stripe.Released != stripe.Head)
                            Volatile.Write(ref stripe.Released, stripe.Head);
            }
        }
        ResumeInlineWrites();
        return true;
    }

    // A helper can briefly catch up even under sustained contention. Require
    // several batches without a refill before trying to restore entry reuse.
    private void ResumeInlineWrites()
    {
        if (!_reuseColdEntriesOnly || _spareCapacity == 0)
            return;
        if (!_policy.CanResumeInlineWrites)
        {
            _quietBatches = 0;
            return;
        }
        foreach (var stripe in _stripes)
        {
            if (stripe.Backlog != 0)
            {
                _quietBatches = 0;
                return;
            }
        }

        if (++_quietBatches < QuietBatchesForReuse)
            return;
        _quietBatches = 0;
        foreach (var stripe in _stripes)
        {
            if (!stripe.Buffered || !Monitor.TryEnter(stripe))
                continue;
            try
            {
                // The policy owner has finished all victim retirements.
                // Recheck the actual prefix while the producer is excluded.
                if (stripe.Head != stripe.Tail)
                    continue;
                // Inline publishers need never reserve journal space again.
                if (stripe.Borrowed != 0)
                    ReturnLoan(stripe);
                stripe.Buffered = false;
            }
            finally
            {
                Monitor.Exit(stripe);
            }
        }
    }

    // Keep a half ring of expiry work per contributing stripe and cover
    // a larger captured prefix up to the global candidate budget.
    // Head and Cut belong to the policy owner, even as Tail advances.
    private int ExpirationBudgetForBatch()
    {
        int budget = 0;
        foreach (var stripe in _stripes)
            if (stripe.Head != stripe.Cut)
                budget += Math.Max(_stripeCapacity / 2, unchecked(stripe.Cut - stripe.Head));
        return Math.Clamp(budget, ExpirationAdvanceBudget, MaxConcurrentWriteCapacity);
    }

    private void Replay(KeyStripe stripe)
    {
        var changes = stripe.Changes;
        int start = stripe.Head;
        int count = unchecked(stripe.Cut - start);
        if (count == 0)
            return;
        int applied = 0;
        try
        {
            while (applied < count)
            {
                var entry = changes[unchecked(start + applied) & (changes.Length - 1)]!;
                ReconcileLatestLocked(entry);
                applied++;
            }
        }
        finally
        {
            stripe.Release(applied);
        }
    }
}
