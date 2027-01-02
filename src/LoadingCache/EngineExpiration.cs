using System.Diagnostics;
using System.Runtime.CompilerServices;
using LoadingCache.Expiration;
using LoadingCache.Policy;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // A read needs a single version of both hard deadlines and the guard
    // bands derived from them. The refresh threshold shares the write clock.
    private sealed class Durations(
        long write,
        long access,
        long refresh,
        long writeBound,
        long accessBound
    )
    {
        internal static readonly Durations Disabled = new(-1, -1, -1, -1, -1);

        internal readonly long Write = write;
        internal readonly long Access = access;
        internal readonly long Refresh = refresh;
        internal readonly long WriteBound = writeBound;
        internal readonly long AccessBound = accessBound;

        internal long Ticks(ExpirationKind kind) =>
            kind switch
            {
                ExpirationKind.Write => Write,
                ExpirationKind.Access => Access,
                ExpirationKind.Refresh => Refresh,
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
    }

    private Durations CreateDurations(long write, long access, long refresh)
    {
        if (write < 0 && access < 0 && refresh < 0)
            return Durations.Disabled;
        long firstWrite =
            write < 0 ? refresh
            : refresh < 0 ? write
            : Math.Min(write, refresh);
        return new Durations(
            write,
            access,
            refresh,
            ToFreshTimestampBound(firstWrite),
            ToFreshTimestampBound(access)
        );
    }

    private void SetFixedDuration(ExpirationKind kind, TimeSpan duration)
    {
        ValidateDuration(duration, nameof(duration));
        while (true)
        {
            ThrowIfDisposed();
            Durations current = Volatile.Read(ref _durations);
            if (current.Ticks(kind) == duration.Ticks)
                break; // A retry can still owe a failed timer submission.
            Durations next = CreateDurations(
                kind == ExpirationKind.Write ? duration.Ticks : current.Write,
                kind == ExpirationKind.Access ? duration.Ticks : current.Access,
                kind == ExpirationKind.Refresh ? duration.Ticks : current.Refresh
            );
            if (Interlocked.CompareExchange(ref _durations, next, current) == current)
                break;
        }

        if (kind != ExpirationKind.Refresh && _fixedAlarm is { } alarm)
            RequestFixedTimer(alarm);
    }

    private readonly record struct ExpirationSample(long Now, Durations Limits);

    // Neither a key nor the policy gate excludes a limit change. An old
    // limit with a later timestamp can invent a miss. An earlier timestamp
    // with a new limit can invent a hit. Edits publish a fresh reference.
    private ExpirationSample SampleExpiration()
    {
        while (true)
        {
            var limits = Volatile.Read(ref _durations);
            long now = _timeProvider.GetTimestamp();
            if (limits == Volatile.Read(ref _durations))
                return new ExpirationSample(now, limits);
        }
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

            var sample = SampleExpiration();
            return IsExpired(entry, sample)
                ? TimeSpan.Zero
                : GetRemainingDuration(entry, sample.Now, kind, sample.Limits);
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
                _ => ((VariableOrRefreshEntry)timed).VariableTimestamp,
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
        uint hash = _entries.Hash(key);
        // The last wheel time is only a hint to skip an extra lock on
        // shortening. Recheck the actual visit and expiry under the entry
        // lock. Striped variable caches have no scheduler to rearm.
        if (
            HasKeyStripes
            && !_hasAutomaticRefresh
            && duration > TimeSpan.Zero
            && duration != TimeSpan.MaxValue
            && _entries.TryGetValue(key, hash, out Entry? current)
            && current is VariableOrRefreshEntry deadline
            && (
                duration >= deadline.VariableDuration
                || (
                    deadline.TimerSlot > 0
                    && deadline.TimerDeadline
                        <= Volatile.Read(ref _expirationNow)
                            + (ulong)(duration.Ticks / TimeSpan.TicksPerMillisecond)
                )
            )
        )
        {
            lock (deadline.Sync)
            {
                if (TryChangeCoveredDeadlineLocked(deadline, duration, default, observedAt: null))
                    return true;
            }
        }
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool reschedule = false;
        bool result;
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
                lock (entry.Sync)
                {
                    long now = _timeProvider.GetTimestamp();
                    result = !TryRetireVariableLocked(entry, now);
                    if (result)
                    {
                        var timed = (VariableOrRefreshEntry)entry;
                        reschedule =
                            duration > TimeSpan.Zero
                            && (
                                !HasKeyStripes
                                || duration == TimeSpan.MaxValue
                                || !IsVariableDeadlineCovered(timed, now, duration)
                            );
                        timed.ChangeDeadline(now, duration);
                        if (duration <= TimeSpan.Zero)
                        {
                            RemoveExpiredEntryLocked(entry);
                        }
                    }
                }

                if (reschedule)
                    RescheduleEntryLocked(entry);
            }
        }

        evictionScope.Dispatch();
        if (result)
        {
            RequestExpirationTimer();
        }
        return result;
    }

    // The next wheel visit can predate the live deadline after a renewal.
    // A subsequent reduction can still use that visit. Round both terms
    // down so a sub-millisecond reduction cannot be lost.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsVariableDeadlineCovered(
        VariableOrRefreshEntry entry,
        long now,
        TimeSpan duration
    )
    {
        var remaining = Remaining(entry.VariableTimestamp, now, entry.VariableDuration.Ticks);
        if (remaining <= TimeSpan.Zero)
            return false;
        if (duration >= remaining)
            return true;
        if (entry.TimerSlot <= 0 || remaining == TimeSpan.MaxValue)
            return false;

        long ticks = GetElapsedTime(_expirationOriginTimestamp, now).Ticks;
        return ticks >= 0
            && entry.TimerDeadline
                <= (ulong)(ticks / TimeSpan.TicksPerMillisecond)
                    + (ulong)(duration.Ticks / TimeSpan.TicksPerMillisecond);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryChangeCoveredDeadlineLocked(
        VariableOrRefreshEntry entry,
        TimeSpan duration,
        TimeSpan remaining,
        long? observedAt
    )
    {
        // Refresh validates its deadline revision under the key before
        // committing the result. During that interval keep edits on the key.
        if (
            !entry.IsReady
            || entry.Retired
            || entry.PolicyDetached
            || entry.Flight is not null
            || Volatile.Read(ref entry.PublicationPending)
            || entry.Epoch != Volatile.Read(ref _epoch)
            || Volatile.Read(ref _disposed) != 0
        )
            return false;
        long now = _timeProvider.GetTimestamp();
        // The sampled remaining lifetime is exact only if the clock has not
        // advanced during the callback. Shortening still checks wheel coverage.
        if (
            (now != observedAt || duration < remaining)
            && !IsVariableDeadlineCovered(entry, now, duration)
        )
            return false;
        entry.ChangeDeadline(now, duration);
        return true;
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
            ThrowIfDisposed();
            uint hash = _entries.Hash(key);
            PolicyOwner epoch = Volatile.Read(ref _epoch);
            TimeSpan duration;
            MutationSnapshot snapshot;
            if (!_entries.TryGetValue(key, hash, out Entry? current))
            {
                // A create duration depends on the proposed value. Check
                // absence and the epoch under the key after the callback.
                snapshot = new(
                    DictionaryTransformState.Missing,
                    null,
                    epoch,
                    0,
                    0,
                    hash,
                    null,
                    default,
                    TimeSpan.MaxValue
                );
                duration = ComputeCreateDuration(key, value);
                if (_directPublication && TryPutFresh(key, hash, value, weight, duration, epoch))
                    return;
            }
            else if (
                HasKeyStripes
                && !_hasAutomaticRefresh
                && current is VariableOrRefreshEntry entry
                && current.Epoch == epoch
                && !current.PolicyDetached
                && TryObserveVariable(entry, out var resident, out var observed)
                && observed.Remaining > TimeSpan.Zero
            )
            {
                duration = _expiry!.ExpireAfterUpdate(key, value, observed.Remaining);
                if (
                    duration > TimeSpan.Zero
                    && duration != TimeSpan.MaxValue
                    && TryRenewCoveredPublication(entry, key, value, weight, duration, observed)
                )
                {
                    _policy.OnAccess(entry, renewal: true);
                    return;
                }

                // A shorter deadline, weight change or concurrent mutation needs
                // key ownership. Do not repeat user code unless the input changed.
                snapshot = new(
                    DictionaryTransformState.Present,
                    entry,
                    epoch,
                    observed.Publication,
                    observed.Revision,
                    hash,
                    null,
                    resident,
                    observed.Remaining
                );
            }
            else
            {
                snapshot = CaptureMutationSnapshot(key, hash, requireMissingHistory: false);
                duration =
                    snapshot.State == DictionaryTransformState.Present
                        ? ComputeUpdateDuration(key, value, snapshot.Duration)
                        : ComputeCreateDuration(key, value);
            }

            if (TryApplyMutation(key, snapshot, CacheMutation.Set(value), weight, duration))
                return;
        }
    }

    // The next visit covers the new publication. All structural changes
    // retire this identity under the entry monitor or advance the epoch.
    // Explicit durations have no callback input to validate (revision zero).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryRenewCoveredPublication(
        VariableOrRefreshEntry entry,
        TKey key,
        TValue value,
        long weight,
        TimeSpan duration,
        in VariableSnapshot snapshot
    )
    {
        lock (entry.Sync)
        {
            if (
                Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _epoch) != entry.Epoch
                || entry.Retired
                || !entry.IsReady
                || entry.Flight is not null
                || entry.PolicyDetached
                || Volatile.Read(ref entry.PublicationPending)
                || entry.ResidentWeight != weight
                || entry.IsEvicted
                || (
                    snapshot.Revision != 0
                    && (
                        entry.PublicationRevision != snapshot.Publication
                        || entry.DeadlineVersion != snapshot.Revision
                    )
                )
            )
                return false;
            var now = GetPublicationTimestamp();
            if (
                (snapshot.Revision == 0 || now != snapshot.At || duration < snapshot.Remaining)
                && !IsVariableDeadlineCovered(entry, now, duration)
            )
                return false;
            _testHooks?.BeforeEntryMutationCommit?.Invoke(entry.Sync);
            MarkDictionaryTransformScopeMutation(key);
            ReplaceVariableValue(entry, value, weight, now, duration);
            return true;
        }
    }

    private void ReplaceVariableValue(
        VariableOrRefreshEntry entry,
        TValue value,
        long weight,
        long now,
        TimeSpan duration
    )
    {
        TValue old = entry.ImmutableStrongValue;
        entry.RenewVariable(value, now, duration);
        QueueReplacementNotificationLocked(entry.StrongKey, old, weight);
    }

    // A shorter explicit duration may require a wheel edit. The caller
    // owns the key and journal space. Revalidate the current value under
    // the same entry lock used by covered renewals and victim retirement.
    private bool TryReplaceVariableLocked(
        VariableOrRefreshEntry entry,
        TValue value,
        long weight,
        TimeSpan duration
    )
    {
        if (!HasKeyStripes)
            return false;
        lock (entry.Sync)
        {
            if (entry.Retired || !entry.IsReady || !CanRenewVariableEntryLocked(entry, weight))
                return false;
            long now = GetPublicationTimestamp();
            if (IsVariableExpired(entry, now))
                return false;
            _testHooks?.BeforeEntryMutationCommit?.Invoke(entry.Sync);
            RenewVariableEntryLocked(entry, value, weight, duration, now);
            return true;
        }
    }

    // A selected victim needs a new identity. A transform or explicit
    // duration update can otherwise retain the mapping and its weight.
    private bool CanRenewVariableEntryLocked(Entry entry, long weight) =>
        HasKeyStripes
        && !_hasAutomaticRefresh
        && entry.Flight is null
        && !entry.PolicyDetached
        && !entry.PublicationPending
        && entry.ResidentWeight == weight
        && !entry.IsEvicted;

    private void RenewVariableEntryLocked(
        VariableOrRefreshEntry entry,
        TValue value,
        long weight,
        TimeSpan duration,
        long now
    )
    {
        // A later selection must acquire this same key before retirement.
        // Keep an earlier visit. An uncovered reduction, immediate expiry
        // or cancellation goes through the reliable journal.
        bool reschedule =
            duration == TimeSpan.MaxValue
            || duration <= TimeSpan.Zero
            || !IsVariableDeadlineCovered(entry, now, duration);
        ReplaceVariableValue(entry, value, weight, now, duration);
        if (reschedule)
            RescheduleEntryLocked(entry);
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

    private bool IsVariableExpired(Entry entry, long now)
    {
        Debug.Assert(_expiry is not null);
        return IsExpired(entry, new ExpirationSample(now, Durations.Disabled));
    }

    private bool IsExpired(Entry entry, ExpirationSample sample) =>
        entry is TimedEntry timed
        && (
            timed.Retired
            || timed.DeadlineVersion < 0
            || IsFixedExpired(
                in timed.WriteTimestamp,
                in timed.AccessTimestamp,
                sample.Now,
                sample.Limits
            )
            || (_expiry is not null && IsVariableDue((VariableOrRefreshEntry)timed, sample.Now))
        );

    private bool IsVariableDue(VariableOrRefreshEntry entry, long now) =>
        entry.VariableDuration != TimeSpan.MaxValue
        && GetElapsedTime(entry.VariableTimestamp, now) >= entry.VariableDuration;

    private bool IsExpiredForRemovalLocked(Entry entry) => IsExpiredForRemovalLocked(entry, out _);

    private bool IsExpiredForRemovalLocked(Entry entry, out ExpirationSample sample)
    {
        sample = SampleExpiration();
        return TryClaimExpirationLocked(entry, ref sample);
    }

    // Called with the key and entry held, only for a decision that
    // retires the mapping. A live refresh instead keeps the mapping and
    // can still be joined or reattached. An extension may rescue a value
    // right up to the final check, but cannot reopen a committed removal.
    private bool TryClaimExpirationLocked(Entry entry, ref ExpirationSample sample)
    {
        Debug.Assert(Monitor.IsEntered(entry.Sync));
        if (!IsExpired(entry, sample))
            return false;
        if (
            _expiry is not null
            || entry.Retired
            || IsCurrentRefreshFlightSnapshot(entry, entry.RefreshFlight)
        )
            return true;

        var timed = (TimedEntry)entry;
        // Close the fast read path BEFORE validating the duration again.
        // Otherwise a reader could observe the extension as a fresh hit
        // between the expiration decision and the directory unlink.
        long revision = Interlocked.Exchange(ref timed.DeadlineVersion, -1);
        bool expired = false;
        try
        {
            bool changed = sample.Limits != Volatile.Read(ref _durations);
            if (changed)
                sample = SampleExpiration();
            expired =
                (!changed && sample.Limits.Access < 0)
                || IsFixedExpired(
                    in timed.WriteTimestamp,
                    in timed.AccessTimestamp,
                    sample.Now,
                    sample.Limits
                );
            return expired;
        }
        finally
        {
            if (!expired)
                Volatile.Write(ref timed.DeadlineVersion, revision);
        }
    }

    // A fixed access touch can advance even while a reader owns the entry.
    private bool IsFixedExpired(in long write, in long access, long now, Durations durations) =>
        (durations.Write >= 0 && GetElapsedTime(write, now).Ticks >= durations.Write)
        || (durations.Access >= 0 && GetElapsedTime(access, now).Ticks >= durations.Access);

    private TimeSpan GetRemainingDuration(
        Entry entry,
        long now,
        ExpirationKind kind,
        Durations? durations = null
    )
    {
        var timed = (TimedEntry)entry;
        if (kind == ExpirationKind.Variable)
        {
            var variable = (VariableOrRefreshEntry)timed;
            return Remaining(variable.VariableTimestamp, now, variable.VariableDuration.Ticks);
        }
        long timestamp =
            kind == ExpirationKind.Access ? timed.AccessTimestamp : timed.WriteTimestamp;
        return Remaining(timestamp, now, (durations ?? Volatile.Read(ref _durations)).Ticks(kind));
    }

    private TimeSpan Remaining(long timestamp, long now, long ticks)
    {
        if (ticks == long.MaxValue)
            return TimeSpan.MaxValue;
        long elapsed = GetElapsedTime(timestamp, now).Ticks;
        return TimeSpan.FromTicks(elapsed <= 0 ? ticks : Math.Max(0, ticks - elapsed));
    }

    private bool CleanUpExpirationLocked(bool opportunistic = false)
    {
        if (!_hasExpiration)
            return false;
        bool more = AdvanceExpirationLocked(_timeProvider.GetTimestamp(), opportunistic);
        // Cleanup can free space without a write batch to refresh the read policy.
        _policy.ObserveResidencyLocked();
        return more;
    }

    // The changes behind this pass are already visible to readers. A custom
    // clock that throws must not keep them from the policy, so follow them at
    // the last sample. The next pass samples the clock again.
    private void AdvanceExpirationForChangesLocked(Entry? publication = null)
    {
        if (!_hasExpiration)
            return;
        try
        {
            // An inline publication already sampled the system clock.
            // Another owner may have advanced further since that sample.
            long sample =
                publication is TimedEntry { PublicationPending: true } timed
                && ReferenceEquals(_timeProvider, TimeProvider.System)
                && unchecked(timed.WriteTimestamp - _expirationTimestamp) >= 0
                    ? timed.WriteTimestamp
                    : _timeProvider.GetTimestamp();
            if (publication is null)
            {
                AdvanceCapturedExpirationLocked(sample);
                return;
            }

            // Keep the rest of the pass for a heavy admission or stale
            // minima that left too little room for this publication.
            const int inlineBudget = 8;
            if (
                AdvanceExpirationLocked(sample, opportunistic: true, budget: inlineBudget)
                && !_policy.HasRoomFor(publication)
            )
                AdvanceExpirationLocked(
                    sample,
                    opportunistic: true,
                    budget: ExpirationAdvanceBudget - inlineBudget
                );
        }
        catch (Exception)
        {
            // Lookups and CleanUp read the same clock and report the failure.
        }
    }

    private void AdvanceCapturedExpirationLocked(long sample)
    {
        // The fixed index already budgets for the captured prefixes. The
        // wheel reuses a bounded list, so a large batch may need more slices.
        if (!AdvanceExpirationLocked(sample, opportunistic: true) || _expirationWheel is null)
            return;

        int remaining = ExpirationBudgetForBatch() - ExpirationAdvanceBudget;
        while (remaining > 0)
        {
            int slice = Math.Min(remaining, ExpirationAdvanceBudget);
            if (!AdvanceExpirationLocked(sample, opportunistic: true, budget: slice))
                break;
            remaining -= slice;
        }
    }

    // A true result allows the same owner to spend any remaining budget.
    private bool AdvanceExpirationLocked(
        long timestamp,
        bool opportunistic = false,
        int budget = ExpirationAdvanceBudget
    )
    {
        _expirationTimestamp = timestamp;
        TimerWheel<VariableOrRefreshEntry>? wheel = _expirationWheel;
        if (wheel is null)
            return _fixedExpiration!.Advance(this, timestamp, opportunistic, budget);

        ulong now = GetWheelTimeLocked(timestamp);
        if (now < wheel.CurrentTime)
        {
            now = wheel.CurrentTime;
        }

        var advanced = wheel.Advance(now, budget);
        if (advanced.DueNodes.Count == 0)
            return advanced.HasPending;
        // A nested eviction during the first visit can retire a later timer.
        // Retain the whole detached batch while the gate excludes recycling,
        // before a retired object can stand for a different key on this list.
        if (_spareCapacity != 0)
            for (int i = 0; i < advanced.DueNodes.Count; i++)
                advanced.DueNodes[i].KeepIdentityLocked();
        for (int i = 0; i < advanced.DueNodes.Count; i++)
        {
            var entry = advanced.DueNodes[i];
            // A nested operation may have explicitly retired this timer or
            // scheduled another visit on the very same mapping.
            if (entry.TimerSlot != 0)
                continue;
            if (HasKeyStripes && TryRearmLiveVariableLocked(wheel, entry, now))
                continue;
            // Advance detached this visit. If the key or entry is busy,
            // requeue its already due visit at the current tick. Keep the
            // original bound while an editor may be using it for coverage.
            if (!TryExpireLocked(entry, _expirationTimestamp, opportunistic))
                wheel.Schedule(entry, entry.TimerDeadline);
        }
        wheel.ReturnBatch(advanced);
        return advanced.HasPending;
    }

    // Striped entries are strong. The gate excludes Clear and the entry
    // lock fences removal and replacement. The unlocked hint can only
    // route us to the full key check, never decide freshness.
    private bool TryRearmLiveVariableLocked(
        TimerWheel<VariableOrRefreshEntry> wheel,
        VariableOrRefreshEntry entry,
        ulong now
    )
    {
        if (IsVariableDue(entry, _expirationTimestamp) || !Monitor.TryEnter(entry.Sync))
            return false;
        try
        {
            if (
                !entry.IsReady
                || entry.Retired
                || entry.PolicyDetached
                || entry.DeadlineVersion <= 0
            )
                return false;
            var remaining = GetRemainingDuration(
                entry,
                _expirationTimestamp,
                ExpirationKind.Variable
            );
            if (remaining <= TimeSpan.Zero)
                return false;
            ScheduleDeadlineLocked(wheel, entry, now, remaining);
            return true;
        }
        finally
        {
            Monitor.Exit(entry.Sync);
        }
    }

    private bool TryRetireVariableLocked(Entry entry, long now)
    {
        bool ready = Volatile.Read(ref entry.IsReady);
        if (
            ready
            && (
                (_weakKeys && !entry.TryGetKey(out _)) || (_weakValues && !entry.TryGetValue(out _))
            )
        )
            RemoveWithEntryLocked(entry, RemovalCause.Collected, collected: true);
        else if (!ready || IsVariableExpired(entry, now))
            RemoveExpiredEntryLocked(entry);
        else
            return false;
        return true;
    }

    private void RescheduleEntryLocked(Entry entry)
    {
        if (HasKeyStripes)
            CommitPolicyChange(entry, false);
        else
            ScheduleDeadlineLocked(entry);
    }

    // The journal owns indexing. A prompt alarm must also cover publications
    // that become visible before the policy owner replays them.
    private void ScheduleDeadlineLocked(Entry entry)
    {
        if (!_hasExpiration)
            return;
        if (HasKeyStripes)
        {
            _fixedAlarm?.Observe((TimedEntry)entry, Volatile.Read(ref _durations));
            return;
        }
        AdvanceExpirationLocked(_timeProvider.GetTimestamp());
        ScheduleExpirationNodeLocked(entry, _expirationNow);
    }

    private ulong GetWheelTimeLocked(long timestamp)
    {
        TimeSpan elapsed = _timeProvider.GetElapsedTime(_expirationOriginTimestamp, timestamp);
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
            if (!collected && _expiry is null)
            {
                _fixedExpiration!.Schedule((TimedEntry)entry);
                return;
            }
            if (!collected)
            {
                // Publish the wheel position with the exact deadline we
                // sampled. A concurrent edit can then rely on that visit.
                ScheduleVariableVisitLocked(entry, normalizedNow);
                return;
            }
        }

        RetireExpirationNodeLocked(entry);
        RemoveCurrentEntryLocked(entry, collected: true);
    }

    private void ScheduleVariableVisitLocked(
        Entry entry,
        ulong normalizedNow,
        VariableOrRefreshEntry? previous = null
    )
    {
        var wheel = _expirationWheel!;
        var remaining = GetRemainingDuration(entry, _expirationTimestamp, ExpirationKind.Variable);
        ulong now = Math.Max(normalizedNow, wheel.CurrentTime);
        if (previous is not null)
        {
            if (
                remaining > TimeSpan.Zero
                && remaining != TimeSpan.MaxValue
                && wheel.TrySubstitute(
                    previous,
                    (VariableOrRefreshEntry)entry,
                    AddExpirationTicks(now, remaining)
                )
            )
                return;
            wheel.Retire(previous);
        }
        ScheduleDeadlineLocked(wheel, entry, now, remaining);
    }

    private void ScheduleDeadlineLocked(
        TimerWheel<VariableOrRefreshEntry> wheel,
        Entry entry,
        ulong now,
        TimeSpan remaining
    )
    {
        var timed = (VariableOrRefreshEntry)entry;
        if (remaining == TimeSpan.MaxValue)
        {
            // The mapping is still live and may get a finite duration again.
            wheel.Deschedule(timed);
            return;
        }

        ulong deadline = AddExpirationTicks(now, remaining);
        if (timed.TimerSlot > 0)
        {
            // Keep the first two edits exact. On a frequently edited key,
            // an earlier visit can absorb further reductions down to half
            // the remaining lifetime. The live deadline never moves here.
            // A detached visit below always rearms at the exact deadline.
            if (HasKeyStripes && timed.DeadlineVersion > 3 && deadline < timed.TimerDeadline)
                deadline -= (deadline - now) / 2;
            wheel.Reschedule(timed, deadline);
        }
        else
        {
            // A detached refresh can rejoin after its earlier timer retired.
            // The caller has revalidated the current entry under the engine gate.
            timed.TimerSlot = 0;
            wheel.Schedule(timed, deadline);
        }
    }

    // Renewals and touches can advance without updating the index. Keep
    // both owners from the deadline check through removal or rescheduling.
    private bool TryExpireLocked(TimedEntry entry, long now, bool opportunistic)
    {
        // A writer can leave a busy candidate for a later pass. Explicit
        // cleanup and the scheduler still guarantee progress.
        object owner = KeyOwner(entry.Hash);
        if (!EnterExpirationLock(owner, opportunistic))
            return false;
        try
        {
            if (!EnterExpirationLock(entry.Sync, opportunistic))
                return false;
            try
            {
                if (_expirationWheel is { } wheel)
                {
                    if (!_entries.IsCurrent(entry))
                        wheel.Retire((VariableOrRefreshEntry)entry);
                    else if (!TryRetireVariableLocked(entry, now))
                        ScheduleExpirationNodeLocked(entry, wheel.CurrentTime);
                }
                else if (entry.Retired || entry.PolicyDetached || !_entries.IsCurrent(entry))
                    RetireExpirationNodeLocked(entry);
                else if (
                    (_weakKeys && !entry.TryGetKey(out _))
                    || (_weakValues && !entry.TryGetValue(out _))
                )
                    RemoveWithEntryLocked(entry, RemovalCause.Collected, collected: true);
                else
                {
                    // The pass time is a lower bound on the current age.
                    // An early sample can defer removal, never force it.
                    var sample = new ExpirationSample(now, Volatile.Read(ref _durations));
                    if (TryClaimExpirationLocked(entry, ref sample))
                        RemoveExpiredEntryLocked(entry);
                    else
                        _fixedExpiration!.Schedule(entry);
                }
                return true;
            }
            finally
            {
                Monitor.Exit(entry.Sync);
            }
        }
        finally
        {
            Monitor.Exit(owner);
        }
    }

    private static bool EnterExpirationLock(object owner, bool opportunistic)
    {
        if (opportunistic)
            return Monitor.TryEnter(owner);
        Monitor.Enter(owner);
        return true;
    }

    private void RetireExpirationNodeLocked(Entry entry)
    {
        // The key owner records structural changes for policy replay.
        if (
            !_hasExpiration
            || (HasKeyStripes && !Monitor.IsEntered(_gate))
            || entry is not TimedEntry timed
        )
            return;

        if (_expirationWheel is not { } wheel)
        {
            _fixedExpiration!.Remove(timed);
            return;
        }
        wheel.Retire((VariableOrRefreshEntry)timed);
    }

    private void ResetExpirationStateLocked()
    {
        _fixedExpiration?.Clear();
        TimerWheel<VariableOrRefreshEntry>? wheel = _expirationWheel;
        if (wheel is null)
        {
            return;
        }

        // Clear and disposal have detached the directory and retired its timers.
        // Drain any remaining bucket links and continuation work independently.
        // Due batches are consumed synchronously under this same engine gate.
        wheel.RetireAll();
        ulong now = GetWheelTimeLocked(_timeProvider.GetTimestamp());
        _expirationWheel = new TimerWheel<VariableOrRefreshEntry>(now);
    }

    private void AssertExpirationInvariantsLocked(bool quiescent)
    {
        _fixedExpiration?.AssertInvariants();
        _expirationWheel?.AssertInvariants();
        int indexed = 0;
        int scheduled = 0;
        foreach (Entry entry in _entries.Snapshot())
        {
            if (_fixedExpiration is not null && entry is TimedEntry timed)
            {
                if (timed.ExpirationSlot != 0)
                    indexed++;
                else if (quiescent && entry.IsReady && !entry.PolicyDetached)
                    throw new InvalidOperationException("Missing fixed expiration index.");
            }
            if (entry is VariableOrRefreshEntry { TimerSlot: > 0 } && _expirationWheel is not null)
                scheduled++;
        }

        if (
            quiescent
            && (
                scheduled != (_expirationWheel?.Count ?? 0)
                || indexed != (_fixedExpiration?.Count ?? 0)
            )
        )
        {
            throw new InvalidOperationException("Entry and expiration index membership differ.");
        }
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

    // Writers fence changes to the access clock with a snapshot or a closed
    // revision. Retry a touch only while both still name the validated hit.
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
