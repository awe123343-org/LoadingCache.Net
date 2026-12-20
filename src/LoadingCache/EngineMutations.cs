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
    private const int StripeCount = 16;
    private const int DefaultWriteCapacity = 256;
    private const int MaxConcurrentWriteCapacity = 2048;

    // At most 1/32 of the configured maximum above the small-cache
    // floor. The allocation is lazy, bounded, and fixed across resizes.
    private static int ConcurrentWriteCapacity(int maximum)
    {
        int capacity = DefaultWriteCapacity;
        while (capacity < MaxConcurrentWriteCapacity && (capacity << 1) <= maximum / 32)
            capacity <<= 1;
        return capacity;
    }

    private readonly KeyStripe[] _stripes;
    private readonly int _stripeCapacity;
    private volatile bool _assisting;
    private bool HasKeyStripes => _stripes.Length > 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Spread(uint hash) => hash ^ (hash >> 16);

    private static int StripeIndex(uint hash, int length) =>
        (int)(Spread(hash) & (uint)(length - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private KeyStripe ForHash(uint hash) => _stripes[StripeIndex(hash, _stripes.Length)];

    // This state outlives the table. Clearing membership must not release
    // outstanding work or lose the installer of a detached load.
    private sealed class KeyStripe(int cursor)
    {
        internal readonly List<Flight> Active = [];
        internal int Reserved;
        internal int Executing;
        internal int Running;
        internal int Budget;
        internal int Count;
        internal int Ready;
        internal object? MissingObservation;

        // One producer (the key owner) and one consumer (policy). At
        // most half a ring is granted to either side. [Head, Cut) is
        // being applied and [Cut, Tail) is ready for the next pass.
        // Monotone cursors can wrap. Their differences stay bounded.
        internal Entry?[] Changes = [];
        internal bool Buffered => Changes.Length != 0;
        internal int Head = cursor;
        internal int Cut = cursor;
        internal int Tail = cursor;
        internal long Offered;
        internal long Applied;
        internal long Full;
        internal long Discarded;

        internal int Pending => unchecked(Volatile.Read(ref Tail) - Volatile.Read(ref Cut));
        internal int Backlog => unchecked(Volatile.Read(ref Tail) - Head);

        internal bool HasRoom(int needed) => !Buffered || Pending <= Changes.Length / 2 - needed;

        // Announce the captured batch before replaying any stripe. A
        // producer may immediately use the next half, without wrapping
        // into the entries this policy owner is about to consume.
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

        internal void Clear()
        {
            Discarded = SaturatingAdd(Discarded, Backlog);
            Array.Clear(Changes);
            Head = Tail;
            Volatile.Write(ref Cut, Tail);
        }
    }

    // Keep the ownership receipt on the stack. A negative index means
    // the caller owns the control gate and all configured key locks.
    private readonly struct Mutation : IDisposable
    {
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
                _owner.ExitExclusive();
            else
                Monitor.Exit(_owner._gate);
        }
    }

    private void ExitKey(KeyStripe stripe, int tail)
    {
        bool changed = stripe.Tail != tail;
        bool grow = stripe.Count > stripe.Budget;
        Monitor.Exit(stripe);
        if (grow)
            CheckCapacity(stripe);
        if (changed)
            AfterChange(stripe);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Mutation EnterKey(uint hash, int required = 0)
    {
        if (!HasKeyStripes)
        {
            Monitor.Enter(_gate);
            return new(this);
        }

        int index = StripeIndex(hash, _stripes.Length);
        var stripe = _stripes[index];
        Monitor.Enter(stripe);
        if (Volatile.Read(ref _disposed) == 0 && (required == 0 || stripe.HasRoom(required)))
            return new(this, index, stripe.Tail);
        return EnterUnderPressure(index, required);
    }

    // Entered with one key lock. During shutdown the final flight can
    // close the shared cancellation source only with the whole registry
    // stable. At capacity, release the key before helping eviction, which
    // may select a victim from this stripe or any other stripe.
    private Mutation EnterUnderPressure(int index, int required)
    {
        var stripe = _stripes[index];
        while (Volatile.Read(ref _disposed) == 0)
        {
            if (stripe.HasRoom(required))
                return new(this, index, stripe.Tail);
            if (stripe.Full < long.MaxValue)
                stripe.Full++;
            Monitor.Exit(stripe);
            _testHooks?.OnWriteStripeFull?.Invoke();
            lock (_gate)
            {
                if (_disposed == 0 && !stripe.HasRoom(required))
                    DrainChanges();
            }
            Monitor.Enter(stripe);
        }
        Monitor.Exit(stripe);
        return EnterExclusive();
    }

    private Mutation EnterFlight(Flight flight, int required = 0) =>
        EnterKey(flight.RegistryHash, required);

    private void CheckCapacity(KeyStripe stripe)
    {
        using (EnterExclusive())
        {
            if (stripe.Count > stripe.Budget)
                _entries.CheckCapacity();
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

    private void ExitExclusive()
    {
        for (int i = _stripes.Length - 1; i >= 0; i--)
            Monitor.Exit(_stripes[i]);
        Monitor.Exit(_gate);
    }

    private void AfterChange(KeyStripe stripe)
    {
        int pending = stripe.Pending;
        if (pending <= 0 || Volatile.Read(ref _disposed) != 0)
            return;
        // The hint avoids piling more contenders on a busy policy
        // monitor. Only that monitor authorizes a drain.
        if (pending >= stripe.Changes.Length / 4 && !_assisting && Monitor.TryEnter(_gate))
        {
            try
            {
                _assisting = true;
                if (_disposed == 0)
                    DrainChanges();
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

    // Capture at most one batch per stripe, even under unending writes.
    // Changes for a key stay ordered. Admission is global and can pick
    // a victim from any stripe. No capacity is partitioned by hash.
    private void DrainChanges()
    {
        Debug.Assert(Monitor.IsEntered(_gate));
        bool work = false;
        foreach (var stripe in _stripes)
            work |= stripe.Capture();
        if (!work)
            return;
        _policy.BeginChanges();
        foreach (var stripe in _stripes)
        {
            int end = stripe.Cut;
            while (stripe.Head != end)
            {
                int index = stripe.Head & (stripe.Changes.Length - 1);
                var entry = stripe.Changes[index]!;
                _policy.Reconcile(entry, Volatile.Read(ref entry.Retired));
                stripe.Changes[index] = null;
                if (stripe.Applied < long.MaxValue)
                    stripe.Applied++;
                stripe.Head = unchecked(stripe.Head + 1);
            }
        }
        _policy.FinishChanges();
    }
}
