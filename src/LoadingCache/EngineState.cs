using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using LoadingCache.Expiration;
using LoadingCache.ReferenceStorage;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private abstract class Flight(TKey key, long epoch) : LoadCompletion<TValue>
    {
        internal TKey Key { get; } = key;

        internal long Epoch { get; } = epoch;

        internal int Started;

        internal int StartRequested;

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

        // The key owner protects this reference. A cold load has one placeholder,
        // a refresh owns a resident, and a bulk group holds its own array.
        internal Entry? Mapping;

        internal FlightTimeoutState? Deadline;

        internal long LoadStartTimestamp;

        // Set only at the loader invocation boundary.  A timeout can fire
        // while the flight's timer is being armed, before the user callback
        // is invoked; such a flight must not fabricate duration or outcome
        // statistics from the default timestamp.
        internal int StatisticsStarted;

        internal int StatisticsRecorded;

        // A refresh reuses the resident entry object.  The old value version
        // therefore needs its own once-only replacement notification fence.
        internal int ReplacementNotificationRecorded;
    }

    private class AsyncFlight(
        TKey key,
        long epoch,
        Func<TKey, CancellationToken, Task<TValue>>? factory,
        Task<TValue>? suppliedTask = null
    ) : Flight(key, epoch)
    {
        internal Func<TKey, CancellationToken, Task<TValue>>? Factory { get; } = factory;
        internal Task<TValue>? SuppliedTask { get; } = suppliedTask;
    }

    private class SyncFlight(TKey key, long epoch, Func<TKey, TValue>? factory) : Flight(key, epoch)
    {
        internal Func<TKey, TValue>? Factory { get; } = factory;
    }

    private sealed class FixedWritePublication(TValue value, long timestamp, bool updating = false)
    {
        internal readonly TValue Value = value;
        internal readonly long Timestamp = timestamp;

        // Installed while a locked writer mutates the entry: value/write time stay valid,
        // but mutable access time may be torn, so access-expiring readers must lock.
        internal readonly bool Updating = updating;
    }

    private Entry CreateEntry(TKey key)
    {
        if (!_weakKeys && !_weakValues)
            return _requiresReadTime ? new TimedEntry(key, _epoch) : new Entry(key, _epoch);
        return _requiresReadTime
            ? new TimedWeakEntry(key, _epoch, _weakKeys)
            : new WeakEntry(key, _epoch, _weakKeys);
    }

    private Entry CreateLoadingEntry(TKey key, Flight flight)
    {
        Entry entry = CreateEntry(key);
        entry.Flight = flight;
        flight.Mapping = entry;
        return entry;
    }

    // Only clocks configured at construction have a mutable policy view.
    // Time state therefore has the same lifetime as its entry and costs no
    // additional object or pointer chase, including on the fixed expiry path.
    private class TimedEntry(TKey? key, long epoch) : Entry(key, epoch)
    {
        internal FixedWritePublication? PublishedWrite;
        internal IdentityTimerNode<Entry>? TimerNode;
        internal long WriteTimestamp;
        internal long AccessTimestamp;
        internal long VariableTimestamp;
        internal long VariableRevision;
        internal TimeSpan VariableDuration = TimeSpan.MaxValue;
        internal long RefreshFailureTimestamp;
        internal volatile bool HasRefreshFailure;

        internal void PublishWriteSnapshot(TValue value, long timestamp)
        {
            Volatile.Write(ref PublishedWrite, new FixedWritePublication(value, timestamp));
        }

        internal void PublishInitialWriteSnapshot(TValue value, long timestamp)
        {
            if (!SupportsAtomicStrongValue)
            {
                PublishWriteSnapshot(value, timestamp);
            }
        }

        internal void PrepareWriteSnapshotUpdate()
        {
            // Initial atomic fields are immutable until this full fence. Readers
            // validate the null marker after acquiring both fields; subsequent
            // mutations cannot become visible before the snapshot replaces it.
            // Every update installs a new identity because access time is mutable.
            Interlocked.Exchange(
                ref PublishedWrite,
                new FixedWritePublication(_strongValue, WriteTimestamp, updating: true)
            );
        }
    }

    // Only the two weak layouts have target handles. The directory and
    // policy can retain these entries without keeping their targets alive.
    private sealed class WeakEntry(TKey key, long epoch, bool weakKey)
        : Entry(weakKey ? default : key, epoch)
    {
        private protected override ReferenceKey<TKey>? WeakKey { get; } =
            weakKey ? ReferenceKey<TKey>.CreateWeak(key) : null;
        internal override ReferenceValue<TValue>? WeakValue { get; set; }
    }

    private sealed class TimedWeakEntry(TKey key, long epoch, bool weakKey)
        : TimedEntry(weakKey ? default : key, epoch)
    {
        private protected override ReferenceKey<TKey>? WeakKey { get; } =
            weakKey ? ReferenceKey<TKey>.CreateWeak(key) : null;
        internal override ReferenceValue<TValue>? WeakValue { get; set; }
    }

    private class Entry(TKey? key, long epoch) : PolicyEntry
    {
        private protected TValue _strongValue = default!;
        internal bool IsReady;

        // The private entry is its own monitor, saving one lock object per entry. Its field
        // hash avoids inflating that monitor when identity-based bookkeeping hashes it.
        internal object Sync => this;

        // Called once before publishing a ready mapping or a ready flag.
        internal void InitializePolicyHash(uint hash) => Hash = hash;

        private readonly TKey? _strongKey = key;
        internal TKey StrongKey => _strongKey!;
        private protected virtual ReferenceKey<TKey>? WeakKey => null;
        internal readonly long Epoch = epoch;

        // A completed strong task can itself serve as an immutable resident snapshot.
        // Replacements clear it before changing the value and publish any new task last.
        internal volatile Task<TValue>? SharedTask;
        internal bool Retired;
        internal bool PolicyDetached;

        // Set before publishing a new mapping or its initial ready flag.
        // Only a completed initial policy commit opens resident replacement.
        internal bool PublicationPending;
        internal bool RemovalNotified;

        // Only CLR primitives and enums use a matching-width volatile integer operation.
        // This preserves floating-point bits and never aliases a struct containing a reference.
        internal static bool SupportsAtomicStrongValue =>
            !typeof(TValue).IsValueType || typeof(TValue).IsPrimitive || typeof(TValue).IsEnum;
        internal virtual ReferenceValue<TValue>? WeakValue
        {
            get => null;
            set =>
                throw new InvalidOperationException("A strong entry cannot store a weak handle.");
        }
        internal long ResidentWeight
        {
            get => PublishedWeight;
            set => PublishedWeight = value;
        }

        // Monotonic identity for a value publication on this entry.  Unlike
        // VariableRevision it is not advanced by read-side expiry callbacks;
        // claimed terminal rollback uses it to distinguish a newer value or
        // refresh publication from the flight that is being completed.
        internal long PublicationRevision;
        internal bool HasInitialPublication => IsReady && PublicationRevision == 1;

        // Under key ownership a cold sync installation holds its factory,
        // then this entry while its caller executes. A join promotes either
        // state to a Flight. Other loads and refreshes start out shared.
        private object? _load;

        internal Func<TKey, TValue>? InstalledFactory
        {
            get => _load as Func<TKey, TValue>;
            set => _load = value;
        }

        internal void StartPrivateLoad() => _load = this;

        internal bool IsPrivateLoadRunning => ReferenceEquals(_load, this);

        internal Flight? Flight
        {
            get => _load as Flight;
            set => _load = value;
        }

        // A task reader that missed the ready write can still acquire
        // the original flight. Observing its release to null instead
        // publishes the complete ready snapshot to that reader.
        internal Flight? ReadPendingFlight() => Volatile.Read(ref _load) as Flight;

        internal void PublishReady()
        {
            Volatile.Write(ref IsReady, true);
            Volatile.Write(ref _load, null);
        }

        internal Flight? RefreshFlight
        {
            get => Flight is { IsRefresh: true } refresh ? refresh : null;
            set => Flight = value;
        }

        // Dictionary transforms also compare PublicationRevision, so untimed
        // entries need no separate mutable deadline revision.
        internal long DeadlineRevision => (this as TimedEntry)?.VariableRevision ?? 0;
        internal long DeadlineTimestamp => (this as TimedEntry)?.VariableTimestamp ?? 0;

        internal void RecordRefreshFailure(long timestamp)
        {
            if (this is TimedEntry timed)
            {
                timed.RefreshFailureTimestamp = timestamp;
                timed.HasRefreshFailure = true;
            }
        }

        // The immutable directory hash keeps the private monitor header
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
            SetValue(value, weak);
            ResidentWeight = weight;
            PublicationRevision++;
            if (this is TimedEntry timed)
            {
                timed.WriteTimestamp = timestamp;
                timed.AccessTimestamp = timestamp;
                timed.VariableTimestamp = timestamp;
                timed.VariableDuration = duration;
                timed.VariableRevision++;
                timed.HasRefreshFailure = false;
            }
        }

        internal bool TryGetKey([MaybeNullWhen(false)] out TKey key)
        {
            if (WeakKey is { } weak)
            {
                return weak.TryGetTarget(out key);
            }

            key = _strongKey!;
            return true;
        }

        internal bool TryGetValue([MaybeNullWhen(false)] out TValue value)
        {
            if (WeakValue is { } weak)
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
                WeakValue = ReferenceValue<TValue>.Weak(value);
                _strongValue = default!;
            }
            else
            {
                if (!typeof(TValue).IsValueType)
                {
                    Volatile.Write(ref Unsafe.As<TValue, object>(ref _strongValue), value);
                }
                else if (!SupportsAtomicStrongValue)
                {
                    _strongValue = value;
                }
                else if (Unsafe.SizeOf<TValue>() == sizeof(int))
                {
                    Volatile.Write(
                        ref Unsafe.As<TValue, int>(ref _strongValue),
                        Unsafe.As<TValue, int>(ref value)
                    );
                }
                else if (Unsafe.SizeOf<TValue>() == sizeof(long))
                {
                    Volatile.Write(
                        ref Unsafe.As<TValue, long>(ref _strongValue),
                        Unsafe.As<TValue, long>(ref value)
                    );
                }
                else if (Unsafe.SizeOf<TValue>() == sizeof(short))
                {
                    Volatile.Write(
                        ref Unsafe.As<TValue, short>(ref _strongValue),
                        Unsafe.As<TValue, short>(ref value)
                    );
                }
                else
                {
                    Volatile.Write(
                        ref Unsafe.As<TValue, byte>(ref _strongValue),
                        Unsafe.As<TValue, byte>(ref value)
                    );
                }
            }
        }

        internal TValue ImmutableStrongValue => _strongValue;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal TValue ReadStrongValueAtomic()
        {
            if (!typeof(TValue).IsValueType)
            {
                return (TValue)Volatile.Read(ref Unsafe.As<TValue, object>(ref _strongValue));
            }

            if (!SupportsAtomicStrongValue)
            {
                throw new InvalidOperationException(
                    "The value type requires a locked resident read."
                );
            }
            if (Unsafe.SizeOf<TValue>() == sizeof(int))
            {
                int value = Volatile.Read(ref Unsafe.As<TValue, int>(ref _strongValue));
                return Unsafe.As<int, TValue>(ref value);
            }

            if (Unsafe.SizeOf<TValue>() == sizeof(long))
            {
                long value = Volatile.Read(ref Unsafe.As<TValue, long>(ref _strongValue));
                return Unsafe.As<long, TValue>(ref value);
            }
            if (Unsafe.SizeOf<TValue>() == sizeof(short))
            {
                short value = Volatile.Read(ref Unsafe.As<TValue, short>(ref _strongValue));
                return Unsafe.As<short, TValue>(ref value);
            }
            byte singleByte = Volatile.Read(ref Unsafe.As<TValue, byte>(ref _strongValue));
            return Unsafe.As<byte, TValue>(ref singleByte);
        }

        /// <summary>
        /// Returns the stable task view for a strong resident value, creating it only when an
        /// asynchronous consumer actually asks for one. Synchronous Put operations otherwise do
        /// not need to allocate a completed Task for every value replacement.
        /// </summary>
        internal Task<TValue>? GetOrCreateSharedTaskLocked()
        {
            if (SharedTask is not null || WeakValue is not null)
            {
                return SharedTask;
            }

            if (!Volatile.Read(ref IsReady) || !TryGetValue(out TValue? value))
            {
                return null;
            }

            return SharedTask = Task.FromResult(value);
        }

        internal bool IsValueCollected => WeakValue?.IsCollected == true;
    }
}
