using System.Diagnostics;
using System.Runtime.CompilerServices;
using LoadingCache.Expiration;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private void SetRefreshAfterWrite(TimeSpan duration)
    {
        ValidateDuration(duration, nameof(duration));
        ThrowIfDisposed();
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            long bound = WriteFreshBound(_expireAfterWriteTicks, duration.Ticks);
            Volatile.Write(ref _refreshAfterWriteTicks, duration.Ticks);
            Volatile.Write(ref _writeFreshBound, bound);
        }
    }

    // Publish a single limit for the value/write-time snapshot. Crossing either
    // deadline returns to the exact locked expiry and refresh decisions.
    private long WriteFreshBound(long write, long refresh) =>
        ToFreshTimestampBound(
            write < 0 ? refresh
            : refresh < 0 ? write
            : Math.Min(write, refresh)
        );

    private void SetFixedDuration(ExpirationKind kind, TimeSpan duration)
    {
        ValidateDuration(duration, nameof(duration));
        ThrowIfDisposed();
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        using (EnterExclusive())
        {
            ThrowIfDisposedLocked();
            if (kind == ExpirationKind.Write)
            {
                long bound = WriteFreshBound(duration.Ticks, _refreshAfterWriteTicks);
                Volatile.Write(ref _expireAfterWriteTicks, duration.Ticks);
                Volatile.Write(ref _writeFreshBound, bound);
            }
            else
            {
                long bound = ToFreshTimestampBound(duration.Ticks);
                Volatile.Write(ref _expireAfterAccessTicks, duration.Ticks);
                Volatile.Write(ref _expireAfterAccessFreshBound, bound);
            }
            RescheduleAllExpirationNodesLocked();
        }

        evictionScope.Dispatch();
        RequestExpirationTimer();
    }

    private TimeSpan? GetExpiresAfter(TKey key, ExpirationKind kind)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ThrowIfDisposed();
        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            return null;
        }

        lock (entry.Sync)
        {
            if (!Volatile.Read(ref entry.IsReady))
            {
                return null;
            }

            if ((_weakKeys && !entry.TryGetKey(out _)) || !entry.TryGetValue(out _))
            {
                return null;
            }

            long now = _timeProvider.GetTimestamp();
            return IsExpired(entry, now) ? TimeSpan.Zero : GetRemainingDuration(entry, now, kind);
        }
    }

    private TimeSpan? GetAgeOf(TKey key, ExpirationKind kind)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ThrowIfDisposed();
        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            return null;
        }

        lock (entry.Sync)
        {
            if (!Volatile.Read(ref entry.IsReady))
            {
                return null;
            }

            if ((_weakKeys && !entry.TryGetKey(out _)) || !entry.TryGetValue(out _))
            {
                return null;
            }

            long now = _timeProvider.GetTimestamp();
            var timed = (TimedEntry)entry;
            long timestamp = kind switch
            {
                ExpirationKind.Access => timed.AccessTimestamp,
                ExpirationKind.Write => timed.WriteTimestamp,
                ExpirationKind.Refresh => timed.WriteTimestamp,
                _ => timed.VariableTimestamp,
            };
            TimeSpan age = _timeProvider.GetElapsedTime(timestamp, now);
            return age < TimeSpan.Zero ? TimeSpan.Zero : age;
        }
    }

    private bool SetVariableExpiresAfter(TKey key, TimeSpan duration)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ThrowIfDisposed();
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool reschedule = false;
        bool result;
        uint hash = _entries.Hash(key);
        using (EnterKey(hash, 1))
        {
            ThrowIfDisposedLocked();
            if (
                !_entries.TryGetValue(key, hash, out Entry? entry)
                || !Volatile.Read(ref entry.IsReady)
            )
            {
                result = false;
            }
            else
            {
                long now = _timeProvider.GetTimestamp();
                bool expired;
                bool collected;
                lock (entry.Sync)
                {
                    bool ready = Volatile.Read(ref entry.IsReady);
                    collected =
                        ready
                        && (
                            (_weakKeys && !entry.TryGetKey(out _))
                            || (_weakValues && !entry.TryGetValue(out _))
                        );
                    expired = !ready || (!collected && IsExpired(entry, now));
                    if (expired || collected)
                    {
                        // The cleanup below runs after the entry snapshot lock so
                        // an ongoing refresh can retain its exact flight owner.
                    }
                    else
                    {
                        var timed = (TimedEntry)entry;
                        timed.VariableTimestamp = now;
                        timed.VariableDuration = duration;
                        timed.DeadlineVersion++;
                        if (duration <= TimeSpan.Zero)
                        {
                            RemoveExpiredEntryLocked(entry);
                        }
                        else
                        {
                            reschedule = true;
                        }
                    }
                }

                if (collected)
                {
                    RemoveCurrentEntryLocked(entry, collected: true);
                    result = false;
                }
                else if (expired)
                {
                    RemoveExpiredEntryLocked(entry);
                    result = false;
                }
                else
                {
                    result = true;
                    if (reschedule)
                        RescheduleEntryLocked(entry);
                }
            }
        }

        evictionScope.Dispatch();
        if (result)
        {
            RequestExpirationTimer();
        }
        return result;
    }

    // User callbacks can themselves change the deadline. Bound retries
    // so a perpetual conflict cannot strand a caller or a load reservation.
    private const int MaxExpiryAttempts = 32;

    private static void CheckExpiryAttempt(int attempt)
    {
        if (attempt >= MaxExpiryAttempts)
            throw new InvalidOperationException(
                "The expiration callback could not commit because the entry kept changing."
            );
    }

    private void PutWithVariableExpiry(TKey key, TValue value, long weight)
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        for (int attempt = 0; ; ++attempt)
        {
            CheckExpiryAttempt(attempt);
            MutationSnapshot snapshot = CaptureMutationSnapshot(key, requireMissingHistory: false);
            TimeSpan duration =
                snapshot.State == DictionaryTransformState.Present
                    ? ComputeUpdateDuration(key, value, snapshot.Duration)
                    : ComputeCreateDuration(key, value);
            if (TryApplyMutation(key, snapshot, CacheMutation.Set(value), weight, duration))
                return;
        }
    }

    // The transform still owns the validated key and entry. Keep the
    // existing schedule on extension: the old deadline rechecks the
    // current publication. A selected victim needs a new identity.
    private bool TryRenewVariableEntryLocked(
        Entry entry,
        TKey key,
        TValue value,
        long weight,
        TimeSpan duration
    )
    {
        if (
            !HasKeyStripes
            || _hasAutomaticRefresh
            || entry.Flight is not null
            || entry.PolicyDetached
            || entry.PublicationPending
            || entry.ResidentWeight != weight
            || !Monitor.TryEnter(_gate)
        )
            return false;

        try
        {
            if (entry.IsEvicted)
                return false;

            MarkDictionaryTransformMutation(key, entry.Hash);
            TValue old = entry.ImmutableStrongValue;
            long now = GetPublicationTimestamp();
            bool reschedule =
                duration == TimeSpan.MaxValue
                || duration < GetRemainingDuration(entry, now, ExpirationKind.Variable);
            entry.SharedTask = null;
            entry.SetPublication(value, weak: false, weight, now, duration);
            QueueReplacementNotificationLocked(entry.StrongKey, old, weight);
            if (reschedule)
                RescheduleEntryLocked(entry);
            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private TimeSpan ComputeCreateDuration(TKey key, TValue value) =>
        ComputeCreateDuration(key, value, _expiry);

    private static TimeSpan ComputeCreateDuration(
        TKey key,
        TValue value,
        IExpiry<TKey, TValue>? expiry
    )
    {
        return expiry is null
            ? TimeSpan.MaxValue
            : expiry.ExpireAfterCreate(key, value, TimeSpan.MaxValue);
    }

    private TimeSpan ComputeUpdateDuration(TKey key, TValue value, TimeSpan currentDuration)
    {
        return _expiry is null
            ? TimeSpan.MaxValue
            : _expiry.ExpireAfterUpdate(key, value, currentDuration);
    }

    private bool IsExpired(Entry entry, long now) =>
        entry is TimedEntry timed
        && (
            IsFixedExpired(in timed.WriteTimestamp, in timed.AccessTimestamp, now)
            || (
                _expiry is not null
                && timed.VariableDuration != TimeSpan.MaxValue
                && GetElapsedTime(timed.VariableTimestamp, now) >= timed.VariableDuration
            )
        );

    // Keep the duration acquire before the corresponding timestamp read.
    // A fixed access touch can advance even while a reader owns the entry.
    private bool IsFixedExpired(in long write, in long access, long now)
    {
        long writeTicks = Volatile.Read(ref _expireAfterWriteTicks);
        if (writeTicks >= 0 && GetElapsedTime(write, now) >= TimeSpan.FromTicks(writeTicks))
        {
            return true;
        }

        long accessTicks = Volatile.Read(ref _expireAfterAccessTicks);
        return accessTicks >= 0 && GetElapsedTime(access, now) >= TimeSpan.FromTicks(accessTicks);
    }

    private TimeSpan GetRemainingDuration(Entry entry, long now, ExpirationKind kind)
    {
        var timed = (TimedEntry)entry;
        TimeSpan duration;
        long timestamp;
        switch (kind)
        {
            case ExpirationKind.Access:
                duration = GetConfiguredDuration(ref _expireAfterAccessTicks) ?? TimeSpan.MaxValue;
                timestamp = timed.AccessTimestamp;
                break;
            case ExpirationKind.Write:
                duration = GetConfiguredDuration(ref _expireAfterWriteTicks) ?? TimeSpan.MaxValue;
                timestamp = timed.WriteTimestamp;
                break;
            case ExpirationKind.Refresh:
                duration = GetConfiguredDuration(ref _refreshAfterWriteTicks) ?? TimeSpan.MaxValue;
                timestamp = timed.WriteTimestamp;
                break;
            case ExpirationKind.Variable:
                duration = timed.VariableDuration;
                timestamp = timed.VariableTimestamp;
                break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(kind),
                    kind,
                    "Unknown expiration kind."
                );
        }

        if (duration == TimeSpan.MaxValue)
        {
            return TimeSpan.MaxValue;
        }

        TimeSpan elapsed = _timeProvider.GetElapsedTime(timestamp, now);
        if (elapsed <= TimeSpan.Zero)
        {
            return duration;
        }

        return elapsed >= duration ? TimeSpan.Zero : duration - elapsed;
    }

    private ITimer CreateExpirationTimer()
    {
        static void OnTimer(object? state)
        {
            ((CacheEngine<TKey, TValue>)state!).OnExpirationTimer();
        }

        if (ExecutionContext.IsFlowSuppressed())
        {
            // The provider reference is readonly; its thread-safe clock/timer API is used in both lock contexts.
            // ReSharper disable once InconsistentlySynchronizedField
            return _timeProvider.CreateTimer(
                OnTimer,
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );
        }

        using (ExecutionContext.SuppressFlow())
        {
            // The provider reference is readonly; its thread-safe clock/timer API is used in both lock contexts.
            // ReSharper disable once InconsistentlySynchronizedField
            return _timeProvider.CreateTimer(
                OnTimer,
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );
        }
    }

    private void RequestExpirationTimer()
    {
        // Mutations already own an eviction scope. Only advancing the wheel
        // during an actual rearm can create a second batch of notifications.
        ITimer? timer = _expirationTimer;
        if (timer is null)
        {
            return;
        }

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        try
        {
            lock (_expirationTimerGate)
            {
                if (_disposed != 0)
                {
                    return;
                }

                TimeSpan delay;
                long armRevision;
                lock (_gate)
                {
                    if (_disposed != 0 || _expirationWheel is null)
                    {
                        return;
                    }

                    AdvanceExpirationLocked(GetExpirationNowLocked());
                    delay = GetTimerDelay(_expirationWheel);
                    armRevision = ++_expirationArmRevision;
                }

                if (Volatile.Read(ref _expirationTimerRunning) != 0)
                {
                    Volatile.Write(ref _expirationTimerRearmRequested, 1);
                    return;
                }

                // All timer arm submissions are serialized by _expirationTimerGate.
                // The revision is captured while holding _gate, so a later request
                // cannot submit an older delay after a newer request has changed the
                // wheel.
                if (armRevision != Volatile.Read(ref _expirationArmRevision))
                {
                    return;
                }

                InvokeHook(_testHooks?.BeforeExpirationTimerArm);
                if (_disposed != 0)
                {
                    return;
                }

                try
                {
                    timer.Change(delay, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                    // Disposal wins the race with a prompt re-arm.  The cache is
                    // already fenced and no late timer callback may publish state.
                }
            }
        }
        finally
        {
            // Expiration advancement may detach entries while holding the gate;
            // reliable eviction callbacks run only after this method has left
            // every internal lock and before its caller observes completion.
            evictionScope.Dispatch();
        }
    }

    private void OnExpirationTimer()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _expirationTimerRunning, 1) != 0)
        {
            Volatile.Write(ref _expirationTimerRearmRequested, 1);
            return;
        }

        try
        {
            // A maintenance pass can discover a new earlier deadline while a
            // write races with the timer callback.  Re-arm at most once in the
            // same callback; the next timer tick handles another bounded pass.
            for (int pass = 0; pass < 2; pass++)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                Volatile.Write(ref _expirationTimerRearmRequested, 0);
                try
                {
                    CleanUp();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (Volatile.Read(ref _expirationTimerRearmRequested) == 0)
                {
                    break;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _expirationTimerRunning, 0);
            if (Volatile.Read(ref _disposed) == 0)
            {
                RequestExpirationTimer();
            }
        }
    }

    private void AdvanceExpirationLocked()
    {
        if (_expirationWheel is not null)
            AdvanceExpirationLocked(GetExpirationNowLocked());
    }

    // The changes behind this pass are already visible to readers. A custom
    // clock that throws must not keep them from the policy, so follow them at
    // the last sample. The next pass advances the wheel.
    private void AdvanceExpirationForChangesLocked(Entry? publication = null)
    {
        if (_expirationWheel is null)
            return;
        try
        {
            // An inline publication already sampled the system clock.
            // Another owner may have advanced further since that sample.
            long? sample =
                publication is TimedEntry { PublicationPending: true } timed
                && ReferenceEquals(_timeProvider, TimeProvider.System)
                && timed.WriteTimestamp >= _expirationTimestamp
                    ? timed.WriteTimestamp
                    : null;
            AdvanceExpirationLocked(GetExpirationNowLocked(sample));
        }
        catch (Exception)
        {
            // Lookups and CleanUp read the same clock and report the failure.
        }
    }

    private void AdvanceExpirationLocked(ulong now)
    {
        TimerWheel<Entry>? wheel = _expirationWheel;
        if (wheel is null)
        {
            return;
        }

        if (now < wheel.CurrentTime)
        {
            now = wheel.CurrentTime;
        }

        TimerAdvanceResult<Entry> advanced = wheel.Advance(now, ExpirationAdvanceBudget);
        if (advanced.DueNodes.Count == 0)
        {
            return;
        }
        foreach (IdentityTimerNode<Entry> node in advanced.DueNodes)
        {
            var entry = (TimedEntry)node.Value;
            if (!ReferenceEquals(entry.TimerNode, node) || !_entries.IsCurrent(entry))
            {
                if (!node.IsRetired)
                {
                    wheel.Retire(node);
                }

                // A stale due node must not clear a newer schedule on the same entry.
                if (ReferenceEquals(entry.TimerNode, node))
                {
                    entry.TimerNode = null;
                }
                continue;
            }

            // Hold the key from the check to the removal. A refresh could
            // otherwise publish a fresh value in between.
            lock (KeyOwner(entry.Hash))
            {
                bool expired;
                bool collected;
                lock (entry.Sync)
                {
                    bool ready = Volatile.Read(ref entry.IsReady);
                    collected =
                        ready
                        && (
                            (_weakKeys && !entry.TryGetKey(out _))
                            || (_weakValues && !entry.TryGetValue(out _))
                        );
                    expired = !ready || (!collected && IsExpired(entry, _expirationTimestamp));
                }

                if (collected)
                {
                    RemoveCurrentEntryLocked(entry, collected: true);
                }
                else if (expired)
                {
                    RemoveExpiredEntryLocked(entry);
                }
                else
                {
                    ScheduleExpirationNodeLocked(entry, now);
                }
            }
        }
    }

    private void RescheduleEntryLocked(Entry entry)
    {
        if (HasKeyStripes)
            CommitPolicyChange(entry, false);
        else
            ScheduleDeadlineLocked(entry);
    }

    // With key stripes the policy owner follows the recorded change instead.
    private void ScheduleDeadlineLocked(Entry entry)
    {
        if (_expirationWheel is null || HasKeyStripes)
            return;
        ulong now = GetExpirationNowLocked();
        AdvanceExpirationLocked(now);
        ScheduleExpirationNodeLocked(entry, now);
    }

    private static TimeSpan GetTimerDelay(TimerWheel<Entry> wheel)
    {
        ulong delay = wheel.GetNextDelay();
        if (delay == ulong.MaxValue)
        {
            return Timeout.InfiniteTimeSpan;
        }

        TimeSpan duration =
            delay > long.MaxValue
                ? TimeSpan.MaxValue
                : TimeSpan.FromMilliseconds((long)delay * NormalizedExpirationTickMilliseconds);
        return ClampTimerDueTime(duration);
    }

    private ulong GetExpirationNowLocked(long? sample = null)
    {
        if (!_expirationClockInitialized)
        {
            // The provider reference is readonly; its thread-safe clock/timer API is used in both lock contexts.
            // ReSharper disable once InconsistentlySynchronizedField
            _expirationOriginTimestamp = _timeProvider.GetTimestamp();
            _expirationClockInitialized = true;
            _expirationNow = 0;
        }

        // The provider reference is readonly; its thread-safe clock/timer API is used in both lock contexts.
        // ReSharper disable once InconsistentlySynchronizedField
        _expirationTimestamp = sample ?? _timeProvider.GetTimestamp();
        TimeSpan elapsed = _timeProvider.GetElapsedTime(
            _expirationOriginTimestamp,
            _expirationTimestamp
        );
        if (elapsed <= TimeSpan.Zero)
        {
            return _expirationNow;
        }

        ulong candidate = (ulong)(elapsed.Ticks / TimeSpan.TicksPerMillisecond);
        if (candidate > _expirationNow)
        {
            _expirationNow = candidate;
        }

        return _expirationNow;
    }

    private void ScheduleExpirationNodeLocked(Entry entry, ulong normalizedNow)
    {
        TimerWheel<Entry>? wheel = _expirationWheel;
        if (wheel is null)
        {
            return;
        }

        ulong now = normalizedNow < wheel.CurrentTime ? wheel.CurrentTime : normalizedNow;

        if (!_entries.IsCurrent(entry) || !Volatile.Read(ref entry.IsReady))
        {
            RetireExpirationNodeLocked(entry);
            return;
        }

        Flight? refreshFlight = entry.RefreshFlight;
        if (
            entry.PolicyDetached
            && refreshFlight is not null
            && IsCurrentRefreshFlightLocked(entry, refreshFlight)
        )
        {
            RetireExpirationNodeLocked(entry);
            return;
        }

        TimeSpan remaining;
        bool collected;
        lock (entry.Sync)
        {
            if (!Volatile.Read(ref entry.IsReady))
            {
                RetireExpirationNodeLocked(entry);
                return;
            }

            collected =
                (_weakKeys && !entry.TryGetKey(out _))
                || (_weakValues && !entry.TryGetValue(out _));
            remaining = collected ? TimeSpan.Zero : GetEntryExpirationDuration(entry);
        }

        if (collected)
        {
            RetireExpirationNodeLocked(entry);
            RemoveCurrentEntryLocked(entry, collected: true);
            return;
        }

        ScheduleDeadlineLocked(wheel, entry, now, remaining);
    }

    private void ScheduleDeadlineLocked(
        TimerWheel<Entry> wheel,
        Entry entry,
        ulong now,
        TimeSpan remaining
    )
    {
        if (remaining == TimeSpan.MaxValue)
        {
            RetireExpirationNodeLocked(entry);
            return;
        }

        ulong deadline = AddExpirationTicks(now, remaining);
        var timed = (TimedEntry)entry;
        IdentityTimerNode<Entry>? node = timed.TimerNode;
        if (node is null || node.IsRetired)
        {
            node = new IdentityTimerNode<Entry>(entry);
            timed.TimerNode = node;
            wheel.Schedule(node, deadline);
        }
        else if (node.IsScheduled)
        {
            wheel.Reschedule(node, deadline);
        }
        else
        {
            wheel.Schedule(node, deadline);
        }
    }

    private void RescheduleAllExpirationNodesLocked()
    {
        if (_expirationWheel is null)
        {
            return;
        }

        ulong normalizedNow = GetExpirationNowLocked();
        AdvanceExpirationLocked(normalizedNow);

        foreach (Entry entry in _entries.Snapshot())
        {
            ScheduleExpirationNodeLocked(entry, normalizedNow);
        }
    }

    private void RetireExpirationNodeLocked(Entry entry)
    {
        // The wheel belongs to the policy owner. A key owner has recorded, or
        // is about to record, the change that brings it here.
        TimerWheel<Entry>? wheel = _expirationWheel;
        if (
            wheel is null
            || (HasKeyStripes && !Monitor.IsEntered(_gate))
            || entry is not TimedEntry { TimerNode: { } node } timed
        )
        {
            return;
        }

        // Only a linked node belongs exclusively to the wheel. An advance
        // can still hold a detached due node, which must retire for good.
        if (entry.Generation > 0 && entry.IsEvicted && wheel.Deschedule(node))
            return;

        timed.TimerNode = null;
        if (!node.IsRetired)
        {
            wheel.Retire(node);
        }
    }

    private void ResetExpirationStateLocked()
    {
        TimerWheel<Entry>? wheel = _expirationWheel;
        if (wheel is null)
        {
            return;
        }

        // Clear and disposal have detached the directory and retired its timers.
        // Drain any remaining bucket links and continuation work independently.
        // Due batches are consumed synchronously under this same engine gate.
        wheel.RetireAll();
        ulong now = GetExpirationNowLocked();
        _expirationWheel = new TimerWheel<Entry>(now);
    }

    private void AssertExpirationInvariantsLocked(bool quiescent)
    {
        _expirationWheel?.AssertInvariants();
        int scheduled = 0;
        foreach (Entry entry in _entries.Snapshot())
        {
            if (entry is not TimedEntry { TimerNode: { } node })
            {
                continue;
            }

            if (node.IsRetired || !ReferenceEquals(node.Value, entry))
            {
                throw new InvalidOperationException(
                    "An entry retained an invalid expiration node."
                );
            }

            if (node.IsScheduled)
            {
                scheduled++;
            }
        }

        if (quiescent && scheduled != (_expirationWheel?.Count ?? 0))
        {
            throw new InvalidOperationException("Entry and timer wheel membership differ.");
        }
    }

    private TimeSpan GetEntryExpirationDuration(Entry entry)
    {
        long timestamp = _expirationTimestamp;
        TimeSpan minimum = TimeSpan.MaxValue;
        long writeTicks = Volatile.Read(ref _expireAfterWriteTicks);
        if (writeTicks >= 0)
        {
            minimum = GetRemainingDuration(entry, timestamp, ExpirationKind.Write);
        }

        long accessTicks = Volatile.Read(ref _expireAfterAccessTicks);
        if (accessTicks >= 0)
        {
            TimeSpan access = GetRemainingDuration(entry, timestamp, ExpirationKind.Access);
            minimum = access < minimum ? access : minimum;
        }

        if (
            _expiry is not null
            && entry is TimedEntry timed
            && timed.VariableDuration != TimeSpan.MaxValue
        )
        {
            TimeSpan variable = GetRemainingDuration(entry, timestamp, ExpirationKind.Variable);
            minimum = variable < minimum ? variable : minimum;
        }

        return minimum;
    }

    private static ulong AddExpirationTicks(ulong now, TimeSpan remaining)
    {
        long ticks = remaining.Ticks;
        if (ticks <= 0)
        {
            return now;
        }

        const ulong tickUnit = TimeSpan.TicksPerMillisecond;
        ulong delta = (ulong)ticks / tickUnit;
        if ((ulong)ticks % tickUnit != 0)
        {
            delta++;
        }
        ulong maximum = ulong.MaxValue - now;
        return delta > maximum ? ulong.MaxValue : now + delta;
    }

    private static TimeSpan ClampTimerDueTime(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        // System.Threading.Timer and the TimeProvider timer implementations
        // accept a finite due time only up to UInt32.MaxValue - 1 ms.
        TimeSpan bclMaximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1d);
        return duration > bclMaximum ? bclMaximum : duration;
    }

    private void StopExpirationTimer()
    {
        ITimer? timer = _expirationTimer;
        if (!_enableExpirationScheduler || timer is null)
        {
            return;
        }

        lock (_expirationTimerGate)
        {
            try
            {
                timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException) { }

            timer.Dispose();
        }
    }

    private static TimeSpan? GetConfiguredDuration(ref long ticks)
    {
        long value = Volatile.Read(ref ticks);
        return value < 0 ? null : TimeSpan.FromTicks(value);
    }

    private static void TouchWithoutLock(Entry entry, long now)
    {
        if (entry is not TimedEntry timed)
            return;
        // Compare timestamp units before TimeSpan truncation: a negative fraction of a tick
        // must not move access time backwards. Subtraction preserves signed wraparound.
        // Lock-free fixed-expiry hits also advance it, so only a forward CAS publishes.
        long observed = Volatile.Read(ref timed.AccessTimestamp);
        while (unchecked(now - observed) > 0)
        {
            long current = Interlocked.CompareExchange(ref timed.AccessTimestamp, now, observed);
            if (current == observed)
            {
                return;
            }
            observed = current;
        }
    }

    // Advances access time for a validated lock-free hit. A writer changes access time only
    // after replacing the publication with a full fence, so retry only while it is unchanged.
    private void TouchPublished(
        TimedEntry timed,
        FixedWritePublication? publication,
        long revision,
        long observed,
        long now
    )
    {
        while (unchecked(now - observed) > 0)
        {
            long current = Interlocked.CompareExchange(ref timed.AccessTimestamp, now, observed);
            if (current == observed || !IsCurrentFixedWrite(timed, publication, revision))
            {
                return;
            }
            observed = current;
        }
    }

    // Largest raw timestamp delta that is certainly below the duration. The 2^-20 guard band
    // absorbs double rounding in GetElapsedTime; reads inside it take the exact locked path.
    private long ToFreshTimestampBound(long ticks)
    {
        if (ticks < 0)
        {
            return -1;
        }

        Int128 raw = (Int128)ticks * _timeProvider.TimestampFrequency / TimeSpan.TicksPerSecond;
        long bound = raw >= long.MaxValue ? long.MaxValue : (long)raw;
        return bound - (bound >> 20);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TimeSpan GetElapsedTime(long start, long end) =>
        ReferenceEquals(_timeProvider, TimeProvider.System)
            ? Stopwatch.GetElapsedTime(start, end)
            : _timeProvider.GetElapsedTime(start, end);

    internal static void ValidateDuration(TimeSpan? duration, string parameterName)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                "The expiration duration must be finite and positive."
            );
        }
    }
}
