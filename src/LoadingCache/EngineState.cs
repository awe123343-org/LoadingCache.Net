using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using LoadingCache.Expiration;
using LoadingCache.Policy;
using LoadingCache.ReferenceStorage;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private abstract class Flight(TKey key, PolicyOwner epoch) : LoadCompletion<TValue>
    {
        internal TKey Key { get; } = key;

        internal PolicyOwner Epoch { get; } = epoch;

        internal int Started;

        // The owning stripe protects the registry slot. It is never a key or
        // identity. Swapping in the last active flight keeps removal O(1).
        internal uint RegistryHash;
        internal int RegistryIndex = -1;
        internal bool IsRetired => RegistryIndex < 0;
        internal bool Executing;
        internal bool UnderlyingCompleted;

        internal int TerminalClaimed;

        internal int PublishRevoked;

        internal bool IsRefresh;

        // A refresh is the only flight that can coexist with a resident
        // task. The task still identifies the old value until publication.
        internal volatile Task<TValue>? ResidentTask;

        internal FlightTimeoutState? Deadline;

        internal long LoadStartTimestamp;

        // Set only at the loader invocation boundary.  A timeout can fire
        // while the flight's timer is being armed, before the user callback
        // is invoked; such a flight must not fabricate duration or outcome
        // statistics from the default timestamp.
        internal bool StatisticsStarted;

        internal int StatisticsRecorded;

        // A refresh reuses the resident entry object.  The old value version
        // therefore needs its own once-only replacement notification fence.
        internal int ReplacementNotificationRecorded;
    }

    private class AsyncFlight(
        TKey key,
        PolicyOwner epoch,
        Func<TKey, CancellationToken, Task<TValue>>? factory,
        Task<TValue>? suppliedTask = null
    ) : Flight(key, epoch)
    {
        internal Task<TValue>? SuppliedTask { get; } = suppliedTask;

        internal virtual Task<TValue> Load(CancellationToken token)
        {
            // Only the start claimant invokes the factory. A manual caller
            // can capture an entire request that the backend never uses.
            var invoke = factory!;
            factory = null;
            return invoke(Key, token);
        }
    }

    private class SyncFlight(TKey key, PolicyOwner epoch, Func<TKey, TValue>? factory)
        : Flight(key, epoch)
    {
        internal int StartRequested;

        internal virtual TValue Load() => factory!(Key);
    }

    private sealed class FixedWritePublication(TValue value, long timestamp, bool updating = false)
    {
        internal readonly TValue Value = value;
        internal readonly long Timestamp = timestamp;

        // Installed while a locked writer mutates the entry: value/write time stay valid,
        // but mutable access time may be torn, so access-expiring readers must lock.
        internal readonly bool Updating = updating;
    }

    // A shared flight gets a permanent entry from the outset. A private
    // caller can still hand off its identity before a waiter joins.
    private readonly int _spareCapacity;

    private readonly bool _reuseColdEntriesOnly;

    private void RecycleEntryLocked(Entry entry, KeyStripe stripe)
    {
        if (!_reuseColdEntriesOnly || !stripe.Buffered)
            entry.ReturnToStripe(stripe, _spareCapacity);
    }

    private Entry RentEntry(TKey key, uint hash)
    {
        if (_spareCapacity == 0)
            return CreateEntry(key);

        KeyStripe stripe = ForHash(hash);
        if (_reuseColdEntriesOnly && (stripe.Buffered || !_policy.ColdWindow))
            return CreateEntry(key);
        if (stripe.Spare is not { } entry)
        {
            var fresh = CreateEntry(key);
            fresh.Generation = 1;
            return fresh;
        }

        stripe.Spare = (Entry?)entry.Next;
        stripe.SpareCount--;
        entry.Reuse(key);
        return entry;
    }

    private Entry CreateEntry(TKey key)
    {
        if (!_weakKeys && !_weakValues)
        {
            if (!_requiresReadTime)
                return new Entry(key, _epoch);
            if (_hasAutomaticRefresh)
                return new RefreshEntry(key, _epoch);
            return _expiry is not null
                ? new VariableOrRefreshEntry(key, _epoch)
                : new TimedEntry(key, _epoch);
        }
        return _requiresReadTime
            ? new TimedWeakEntry(key, _epoch, _weakKeys)
            : new WeakEntry(key, _epoch, _weakKeys);
    }

    private Entry CreateLoadingEntry(TKey key, Flight flight)
    {
        Entry entry = CreateEntry(key);
        entry.Flight = flight;
        return entry;
    }

    // Only clocks configured at construction have a mutable policy view.
    // Time state therefore has the same lifetime as its entry and costs no
    // additional object or pointer chase, including on the fixed expiry path.
    private class TimedEntry(TKey? key, PolicyOwner epoch) : Entry(key, epoch)
    {
        internal FixedWritePublication? PublishedWrite;
        internal int ExpirationSlot;

        // Pair the indices here so the wheel needs only two links and
        // an item reference. Fixed expiration only uses the slot.
        public int TimerBucket { get; set; }
        internal long WriteTimestamp;
        internal long AccessTimestamp;

        // Zero until the ready release and after retirement. A variable
        // deadline can change independently of the value. A manual fixed
        // deadline changes only with the value, so its positive version
        // also identifies the publication. A negative version blocks fast
        // hits during an update or a committed expiration.
        internal long DeadlineVersion;

        internal void PublishWriteSnapshot(TValue value, long timestamp)
        {
            // The revision now names the complete publication. An
            // atomic reader can validate the value and timestamp directly.
            Volatile.Write(
                ref PublishedWrite,
                SupportsAtomicStrongValue ? null : new FixedWritePublication(value, timestamp)
            );
        }

        internal void PublishInitialWriteSnapshot(TValue value, long timestamp)
        {
            if (!SupportsAtomicStrongValue)
            {
                PublishWriteSnapshot(value, timestamp);
            }
        }

        internal void RenewFixed(TValue value, long timestamp)
        {
            SharedTask = null;
            if (!SupportsAtomicStrongValue)
            {
                PrepareWriteSnapshotUpdate();
                SetPublication(value, false, ResidentWeight, timestamp, TimeSpan.MaxValue);
                PublishWriteSnapshot(value, timestamp);
                return;
            }

            // This ordinary replacement cannot roll back. Close the revision
            // before dropping a previous refresh snapshot or changing any
            // payload. Readers validate both the marker and the revision.
            Interlocked.Exchange(ref DeadlineVersion, -1);
            if (PublishedWrite is not null)
                Volatile.Write(ref PublishedWrite, null);
            SetValue(value, weak: false);
            Volatile.Write(ref WriteTimestamp, timestamp);
            Volatile.Write(ref AccessTimestamp, timestamp);
            if (this is RefreshEntry refresh)
                refresh.HasRefreshFailure = false;
            Volatile.Write(ref DeadlineVersion, ++PublicationRevision);
        }

        internal void PrepareWriteSnapshotUpdate()
        {
            // A refresh or rollback can pause with a partially updated value.
            // Keep the last complete publication readable across that interval.
            Interlocked.Exchange(
                ref PublishedWrite,
                new FixedWritePublication(_strongValue, WriteTimestamp, updating: true)
            );
        }
    }

    // Variable deadlines and automatic refresh need extra clock state.
    // Explicit refresh alone cannot enable automatic backoff.
    private class VariableOrRefreshEntry(TKey? key, PolicyOwner epoch)
        : TimedEntry(key, epoch),
            ITimerItem
    {
        // A mapping can have either a fixed index position or a wheel slot.
        public int TimerSlot
        {
            get => ExpirationSlot;
            set => ExpirationSlot = value;
        }
        public ulong TimerDeadline { get; set; }

        // Access expiry and variable expiry cannot coexist. Both use the
        // time of the most recent successful deadline edit.
        internal long VariableTimestamp => Volatile.Read(ref AccessTimestamp);

        private long _durationTicks = long.MaxValue;

        internal TimeSpan VariableDuration
        {
            get => TimeSpan.FromTicks(Volatile.Read(ref _durationTicks));
            set => Volatile.Write(ref _durationTicks, value.Ticks);
        }

        // Only one writer can own Sync. Release the marker before the first
        // payload release and publish a new revision after the last one.
        internal long BeginEdit()
        {
            long previous = DeadlineVersion;
            Volatile.Write(ref DeadlineVersion, -1);
            return previous;
        }

        // A covered replacement keeps its weight, mapping and wheel visit.
        // There is no refresh to preserve. Discard only the old task view.
        internal void RenewVariable(TValue value, long now, TimeSpan duration)
        {
            SharedTask = null;
            long revision = BeginEdit();
            Atomic<TValue>.Write(ref _strongValue, value);
            Volatile.Write(ref PublicationRevision, PublicationRevision + 1);
            Volatile.Write(ref WriteTimestamp, now);
            FinishEdit(revision, now, duration);
        }

        internal void ChangeDeadline(long timestamp, TimeSpan duration) =>
            FinishEdit(BeginEdit(), timestamp, duration);

        private void FinishEdit(long revision, long timestamp, TimeSpan duration)
        {
            Volatile.Write(ref AccessTimestamp, timestamp);
            VariableDuration = duration;
            Volatile.Write(ref DeadlineVersion, unchecked(revision + 1));
        }
    }

    private class RefreshEntry(TKey? key, PolicyOwner epoch) : VariableOrRefreshEntry(key, epoch)
    {
        internal long RefreshFailureTimestamp;
        internal volatile bool HasRefreshFailure;
    }

    // Only the two weak layouts have target handles. The directory and
    // policy can retain these entries without keeping their targets alive.
    private sealed class WeakEntry(TKey key, PolicyOwner epoch, bool weakKey)
        : Entry(weakKey ? default : key, epoch)
    {
        private protected override WeakTarget<TKey> WeakKey { get; } =
            weakKey ? new WeakTarget<TKey>(key) : default;
        internal override WeakTarget<TValue> WeakValue { get; set; }
    }

    private sealed class TimedWeakEntry(TKey key, PolicyOwner epoch, bool weakKey)
        : RefreshEntry(weakKey ? default : key, epoch)
    {
        private protected override WeakTarget<TKey> WeakKey { get; } =
            weakKey ? new WeakTarget<TKey>(key) : default;
        internal override WeakTarget<TValue> WeakValue { get; set; }
    }

    // Only CLR primitives and enums use a matching-width integer operation.
    // Structs containing references are never reinterpreted or recycled.
    private static class Atomic<T>
        where T : notnull
    {
        internal static bool Supported =>
            !typeof(T).IsValueType || typeof(T).IsPrimitive || typeof(T).IsEnum;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write(ref T location, T value)
        {
            if (!typeof(T).IsValueType)
            {
                Volatile.Write(ref Unsafe.As<T, object>(ref location), value);
            }
            else if (!Supported)
            {
                location = value;
            }
            else if (Unsafe.SizeOf<T>() == sizeof(int))
            {
                Volatile.Write(ref Unsafe.As<T, int>(ref location), Unsafe.As<T, int>(ref value));
            }
            else if (Unsafe.SizeOf<T>() == sizeof(long))
            {
                Volatile.Write(ref Unsafe.As<T, long>(ref location), Unsafe.As<T, long>(ref value));
            }
            else if (Unsafe.SizeOf<T>() == sizeof(short))
            {
                Volatile.Write(
                    ref Unsafe.As<T, short>(ref location),
                    Unsafe.As<T, short>(ref value)
                );
            }
            else
            {
                Volatile.Write(ref Unsafe.As<T, byte>(ref location), Unsafe.As<T, byte>(ref value));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static T Read(ref T location)
        {
            if (!typeof(T).IsValueType)
            {
                // The slot is a T reference throughout. Only its acquire
                // load needs the object overload, with no downcast per hit.
                object? reference = Volatile.Read(ref Unsafe.As<T, object?>(ref location));
                return Unsafe.As<object?, T>(ref reference);
            }

            if (!Supported)
            {
                throw new InvalidOperationException(
                    "The value type requires a locked resident read."
                );
            }
            if (Unsafe.SizeOf<T>() == sizeof(int))
            {
                int value = Volatile.Read(ref Unsafe.As<T, int>(ref location));
                return Unsafe.As<int, T>(ref value);
            }

            if (Unsafe.SizeOf<T>() == sizeof(long))
            {
                long value = Volatile.Read(ref Unsafe.As<T, long>(ref location));
                return Unsafe.As<long, T>(ref value);
            }
            if (Unsafe.SizeOf<T>() == sizeof(short))
            {
                short value = Volatile.Read(ref Unsafe.As<T, short>(ref location));
                return Unsafe.As<short, T>(ref value);
            }
            byte singleByte = Volatile.Read(ref Unsafe.As<T, byte>(ref location));
            return Unsafe.As<byte, T>(ref singleByte);
        }
    }

    private class Entry(TKey? key, PolicyOwner epoch) : PolicyEntry(owner: epoch)
    {
        private protected TValue _strongValue = default!;
        internal bool IsReady;

        // The private entry is its own monitor, saving one lock object per entry. Its field
        // hash avoids inflating that monitor when identity-based bookkeeping hashes it.
        internal object Sync => this;
        internal Entry? HashNext;

        // Called once before publishing a ready mapping or a ready flag.
        internal void InitializePolicyHash(uint hash) => Hash = hash;

        private TKey _strongKey = key!;
        internal TKey StrongKey => _strongKey;

        internal TKey ReadKey(int generation) =>
            generation == 0 ? _strongKey : Atomic<TKey>.Read(ref _strongKey);

        // Both owners have removed the victim. Only its publishing write
        // could name an unretained entry, and replay has consumed that write.
        // Outstanding recent slots keep their negative observation until replay.
        internal void ReturnToStripe(KeyStripe stripe, int limit)
        {
            int generation = Generation;
            if (
                generation <= 0
                || generation >= MaxGeneration
                || stripe.SpareCount >= limit
                || PublicationPending
                || Observed < 0
                || this is VariableOrRefreshEntry { TimerSlot: not -1 }
                || !TryReserveNextGeneration(generation)
            )
                return;

            // The CAS invalidates snapshots before either payload is cleared.
            // No user references may survive in a spare, even for a quiet cache.
            System.Diagnostics.Debug.Assert(
                Retired && IsEvicted && HashNext is null && _load is null
            );
            // Capacity eviction retired this timer. Only a new generation
            // may use the slot again, with its own first visit.
            if (this is VariableOrRefreshEntry variable)
            {
                variable.TimerSlot = 0;
                variable.TimerDeadline = 0;
            }
            Atomic<TKey>.Write(ref _strongKey, default!);
            Atomic<TValue>.Write(ref _strongValue, default!);
            Next = stripe.Spare;
            stripe.Spare = this;
            stripe.SpareCount++;
        }

        internal bool IsEmptySpare =>
            Generation < 0
            && Retired
            && !IsAlive
            && IsEvicted
            && HashNext is null
            && this is not TimedEntry { PublishedWrite: not null }
            && this is not TimedEntry { ExpirationSlot: not 0 }
            && this is not TimedEntry { DeadlineVersion: not 0 }
            && this is not VariableOrRefreshEntry { TimerDeadline: not 0 }
            && _load is null
            && (typeof(TKey).IsValueType || _strongKey is null)
            && (typeof(TValue).IsValueType || _strongValue is null);

        internal void Reuse(TKey key)
        {
            // Generation stays negative until the new directory link is visible.
            ResetForReuse();
            LatestWeight = 1;
            Node = null;
            Atomic<TKey>.Write(ref _strongKey, key);
            PublicationRevision = 0;
            Observed = 0;
            Retired = false;
            IsReady = false;
            RemovalNotified = false;
        }

        private protected virtual WeakTarget<TKey> WeakKey => default;

        // Bound at construction, even for a pending load. Installing wide
        // weights or recycling a slot preserves this identity until Clear.
        internal PolicyOwner Epoch => Owner!;

        internal bool PolicyDetached;

        // Set before publishing a new mapping or its initial ready flag.
        // Only a completed initial policy commit opens resident replacement.
        internal bool PublicationPending;
        internal bool RemovalNotified;

        internal static bool SupportsAtomicStrongValue => Atomic<TValue>.Supported;
        internal virtual WeakTarget<TValue> WeakValue
        {
            get => default;
            set =>
                throw new InvalidOperationException("A strong entry cannot store a weak handle.");
        }
        internal long ResidentWeight
        {
            get => LatestWeight;
            set => LatestWeight = value;
        }

        // Monotonic identity for a value publication on this entry.  Unlike
        // DeadlineVersion it is not advanced by read-side expiry callbacks;
        // claimed terminal rollback uses it to distinguish a newer value or
        // refresh publication from the flight that is being completed.
        internal long PublicationRevision;
        internal bool HasInitialPublication => IsReady && PublicationRevision == 1;

        // Cold: self for a sync owner, the shared marker for an async
        // prefix, Flight after a join, suspension or a shared start.
        // Ready: a cold async source awaiting delivery, its optional task,
        // or a refresh carrying that task alongside the previous value.
        private object? _load;

        internal Task<TValue>? SharedTask
        {
            get
            {
                var state = Volatile.Read(ref _load);
                return state is Flight { IsRefresh: true } refresh
                    ? refresh.ResidentTask
                    : state as Task<TValue>;
            }
            set
            {
                System.Diagnostics.Debug.Assert(Monitor.IsEntered(Sync));
                if (_load is { } owner && owner is Flight { IsRefresh: true } refresh)
                    refresh.ResidentTask = value;
                else
                    Volatile.Write(ref _load, value);
            }
        }

        // An async publication may still owe a synchronous eviction
        // callback. Keep the source available until completion commits,
        // but materialize the promise only for an actual task observer.
        internal void BeginTaskDelivery(AsyncFlight source) =>
            Volatile.Write(ref _load, (object?)source.ExistingTask ?? source);

        internal void EndTaskDelivery(Flight source)
        {
            if (!ReferenceEquals(Volatile.Read(ref _load), source))
                return;
            lock (Sync)
            {
                // An observer may have materialized the task, or a write
                // or refresh may have superseded this publication.
                if (IsReady && ReferenceEquals(_load, source))
                    SharedTask = source.ExistingTask;
            }
        }

        // A bulk owner can still be visible during its ready handoff.
        // Its result belongs to the leader, not an arbitrary sibling.
        private Task<TValue>? TaskViewLocked() =>
            _load is EvictionScope delivery ? delivery.GetTaskLocked(this)
            : _load is AsyncFlight { IsRefresh: false } view and not BulkAsyncFlight
                ? view.SharedTask
            : SharedTask;

        private static readonly object AsyncPrefix = new();

        internal void StartPrivateLoad(bool asynchronous) =>
            _load = asynchronous ? AsyncPrefix : this;

        internal bool IsAsyncPrefix => ReferenceEquals(_load, AsyncPrefix);

        internal bool HasPrivateDelivery => Volatile.Read(ref _load) is EvictionScope;

        internal void CaptureDelivery(EvictionScope scope)
        {
            KeepIdentityLocked();
            Volatile.Write(ref _load, scope);
        }

        // Only clear our own marker. A replacement can change _load
        // under the entry monitor without taking the key. The scope is
        // recycled only after the publisher has detached it.
        internal void EndPrivateDelivery(EvictionScope scope) =>
            Interlocked.CompareExchange(ref _load, scope.Observer?.ExistingTask, scope);

        internal bool IsPrivateLoadRunning => ReferenceEquals(_load, this) || IsAsyncPrefix;

        internal Flight? ReadTaskOwner(CacheEngine<TKey, TValue> cache)
        {
            object? state = Volatile.Read(ref _load);
            if (!ReferenceEquals(state, AsyncPrefix))
                return state as Flight;
            // The factory has started but has yet to return a task. A task
            // observer needs the same promise as a concurrent GetAsync.
            using (cache.EnterKey(Hash))
            {
                if (IsAsyncPrefix && !Retired && Epoch == cache._epoch && cache._disposed == 0)
                    return cache.SharePrivateLoadLocked(this);
                return Flight;
            }
        }

        internal Flight? Flight
        {
            get => _load is Flight owner && (owner.IsRefresh || !IsReady) ? owner : null;
            set => Volatile.Write(ref _load, value);
        }

        internal void MarkReady()
        {
            Volatile.Write(ref IsReady, true);
            if (this is TimedEntry timed)
                Volatile.Write(ref timed.DeadlineVersion, PublicationRevision);
        }

        internal void MarkRetired()
        {
            if (this is TimedEntry timed)
                Volatile.Write(ref timed.DeadlineVersion, 0);
            Volatile.Write(ref Retired, true);
        }

        // A task reader that missed the ready write can still acquire
        // the original flight. Observing its release to null or replacement
        // by a resident task publishes the complete ready snapshot.
        internal Flight? ReadPendingFlight() => Volatile.Read(ref _load) as Flight;

        internal void PublishReady(Action? afterReady)
        {
            object? pending = _load;
            MarkReady();
            afterReady?.Invoke();
            // A bulk fill can publish without taking the entry monitor.
            // Preserve a task a reader just installed for this key. The
            // outgoing flight can belong to a whole group of other keys.
            if (pending is not EvictionScope)
                Interlocked.CompareExchange(ref _load, null, pending);
        }

        internal Flight? RefreshFlight
        {
            get => Flight is { IsRefresh: true } refresh ? refresh : null;
            set
            {
                System.Diagnostics.Debug.Assert(Monitor.IsEntered(Sync));
                if (value is not null)
                {
                    System.Diagnostics.Debug.Assert(value.IsRefresh && Flight is null);
                    value.ResidentTask = TaskViewLocked();
                    Volatile.Write(ref _load, value);
                }
                else if (_load is Flight { IsRefresh: true } current)
                {
                    // A reader following the old pointer either finds the
                    // same task or falls back to the entry monitor.
                    Volatile.Write<object?>(ref _load, current.ResidentTask);
                    current.ResidentTask = null;
                }
            }
        }

        // Dictionary transforms also compare PublicationRevision, so untimed
        // entries need no separate mutable deadline revision.
        internal long DeadlineRevision => (this as TimedEntry)?.DeadlineVersion ?? 0;
        internal long DeadlineTimestamp => (this as VariableOrRefreshEntry)?.VariableTimestamp ?? 0;

        internal void RecordRefreshFailure(long timestamp)
        {
            if (this is RefreshEntry timed)
            {
                timed.RefreshFailureTimestamp = timestamp;
                timed.HasRefreshFailure = true;
            }
        }

        // The hash for this directory membership keeps the private monitor header
        // free of CLR identity hashes. Equality is still reference identity.
        public override int GetHashCode() => (int)Hash;

        internal void SetPublication(
            TValue value,
            bool weak,
            long weight,
            long timestamp,
            TimeSpan duration
        )
        {
            long previous = BeginPublication();
            SetValue(value, weak);
            ResidentWeight = weight;
            Volatile.Write(ref PublicationRevision, PublicationRevision + 1);
            if (this is TimedEntry timed)
            {
                // The fixed expiration index can sample either clock
                // without the entry monitor, including on 32-bit hosts.
                Volatile.Write(ref timed.WriteTimestamp, timestamp);
                Volatile.Write(ref timed.AccessTimestamp, timestamp);
                if (timed is VariableOrRefreshEntry variable)
                    variable.VariableDuration = duration;
                if (timed is RefreshEntry automatic)
                    automatic.HasRefreshFailure = false;
                // An initial publication is still pending until MarkReady.
                if (IsReady)
                    Volatile.Write(ref timed.DeadlineVersion, unchecked(previous + 1));
            }
        }

        internal long BeginPublication()
        {
            if (this is not TimedEntry timed || !IsReady)
                return 0;
            return timed is VariableOrRefreshEntry variable
                ? variable.BeginEdit()
                : timed.DeadlineVersion;
        }

        internal bool TryGetKey([MaybeNullWhen(false)] out TKey key)
        {
            if (WeakKey is { IsWeak: true } weak)
            {
                return weak.TryGetValue(out key);
            }

            key = _strongKey!;
            return true;
        }

        internal bool TryGetValue([MaybeNullWhen(false)] out TValue value)
        {
            if (WeakValue is { IsWeak: true } weak)
            {
                return weak.TryGetValue(out value);
            }

            value = _strongValue;
            return true;
        }

        internal void SetValue(TValue value, bool weak)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (weak)
            {
                WeakValue = new WeakTarget<TValue>(value);
                _strongValue = default!;
            }
            else
                Atomic<TValue>.Write(ref _strongValue, value);
        }

        internal TValue ImmutableStrongValue => _strongValue;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal TValue ReadStrongValueAtomic() => Atomic<TValue>.Read(ref _strongValue);

        /// <summary>
        /// Returns the stable task view for a strong resident value, creating it only when an
        /// asynchronous consumer actually asks for one. Synchronous Put operations otherwise do
        /// not need to allocate a completed Task for every value replacement.
        /// </summary>
        internal Task<TValue>? GetOrCreateSharedTaskLocked()
        {
            var task = TaskViewLocked();
            if (task is not null || WeakValue.IsWeak)
            {
                return task;
            }

            if (!Volatile.Read(ref IsReady) || !TryGetValue(out TValue? value))
            {
                return null;
            }

            return SharedTask = Task.FromResult(value);
        }

        internal bool IsValueCollected => WeakValue.IsCollected;
    }
}
