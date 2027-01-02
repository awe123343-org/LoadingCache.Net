using System.Runtime.CompilerServices;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReadReady(TKey key, out TValue value) =>
        TryReadReady(key, _entries.Hash(key), out value, out _, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReadReady(
        TKey key,
        uint hash,
        out TValue value,
        out Entry? observedEntry,
        out bool refreshEligible,
        bool record = true
    )
    {
        observedEntry = null;
        refreshEligible = false;
        while (_entries.TryPeek(key, hash, out var entry, out int generation))
        {
            if (!_useAtomicResidentReads)
            {
                // A deadline check can touch the entry or schedule its
                // removal. Keep the identity before reading any time state.
                if (!entry.TryKeepIdentity(generation))
                    continue;
                return TryReadTimedOrLocked(
                    entry,
                    key,
                    out value,
                    out observedEntry,
                    out refreshEligible
                );
            }

            bool ready = Volatile.Read(ref entry.IsReady);
            value = ready ? entry.ReadStrongValueAtomic() : default!;
            // Validate after the acquire reads of key, readiness and value.
            // The caller gets only the snapshot. A later policy observation
            // must still match the same generation.
            if (generation != 0 && entry.Generation != generation)
                continue;
            // A shared load has permanently claimed its identity. Never
            // export a reusable, possibly still private placeholder.
            if (!ready && generation == 0)
                observedEntry = entry;
            if (ready && record)
            {
                RecordHit();
                _policy.OnAccess(entry, generation);
            }
            return ready;
        }
        value = default!;
        return false;
    }

    private bool TryReadTimedOrLocked(
        Entry entry,
        TKey key,
        out TValue value,
        out Entry? observedEntry,
        out bool refreshEligible
    )
    {
        // A fixed deadline publishes readiness, renewal and
        // retirement with one version. Other modes retain the ready flag.
        long revision = _useFixedResidentReads
            ? Volatile.Read(ref ((TimedEntry)entry).DeadlineVersion)
            : 0;
        if (revision == 0 && !Volatile.Read(ref entry.IsReady))
        {
            value = default!;
            observedEntry = entry;
            refreshEligible = false;
            return false;
        }
        if (_immutableWeakReads && entry.TryGetValue(out var live))
        {
            // The directory has matched the exact key, and IsReady
            // publishes both handles. Keep the target in this read.
            // A failed weak read still needs identity-checked cleanup.
            value = live;
            observedEntry = entry;
            refreshEligible = false;
            RecordHit();
            _policy.OnAccess(entry);
            return true;
        }
        if (!_useFixedResidentReads)
        {
            if (
                _expiry is not null
                && HasKeyStripes
                && !_hasAutomaticRefresh
                && TryObserveVariable((VariableOrRefreshEntry)entry, out value, out var observed)
            )
            {
                refreshEligible = false;
                if (observed.Remaining > TimeSpan.Zero)
                {
                    observedEntry = entry;
                    ApplyReadExpiryUpdate(
                        entry,
                        key,
                        value,
                        observed.Timestamp,
                        observed.Revision,
                        observed.Remaining,
                        observed.At
                    );
                    RecordHit();
                    _policy.OnAccess(entry, renewal: true);
                    return true;
                }
                if (entry.RefreshFlight is null)
                {
                    value = default!;
                    observedEntry = null;
                    CleanUpStaleRead(entry, observed.Publication, valueCollected: false);
                    return false;
                }
            }
            return TryReadReadyLocked(
                entry,
                key,
                out value,
                out _,
                out observedEntry,
                out refreshEligible,
                materializeSharedTask: false
            );
        }

        var timed = (TimedEntry)entry;
        FixedWritePublication? publication = _useFixedWriteSnapshots
            ? Volatile.Read(ref timed.PublishedWrite)
            : null;
        Durations durations = Volatile.Read(ref _durations);
        long writeBound = durations.WriteBound;
        long accessBound = durations.AccessBound;
        TValue snapshotValue;
        long writeTimestamp;
        if (!_useFixedWriteSnapshots && !Entry.SupportsAtomicStrongValue)
        {
            // This configuration physically replaces the mapping. The ready
            // acquire protects even a multi-word value here.
            snapshotValue = entry.ImmutableStrongValue;
            writeTimestamp = timed.WriteTimestamp;
        }
        else if (publication is null)
        {
            snapshotValue = entry.ReadStrongValueAtomic();
            writeTimestamp = Volatile.Read(ref timed.WriteTimestamp);
        }
        else
        {
            snapshotValue = publication.Value;
            writeTimestamp = publication.Timestamp;
        }
        // The writer closes the revision or replaces the snapshot before
        // changing access time. Validate the same version after both reads.
        long accessTimestamp = accessBound < 0 ? 0 : Volatile.Read(ref timed.AccessTimestamp);
        long now = _coarseExpirationClock?.GetTimestamp() ?? _timeProvider.GetTimestamp();
        if (
            (writeBound >= 0 && unchecked(now - writeTimestamp) >= writeBound)
            // Failed explicit refreshes can be in backoff even before the automatic
            // deadline. Preserve the exact counter and eligibility checks in that case.
            || (
                _hasAutomaticRefresh
                && (publication is { Updating: true } || ((RefreshEntry)timed).HasRefreshFailure)
            )
            || (
                accessBound >= 0
                && (
                    publication is { Updating: true }
                    // A delayed sample must not touch under an old TTI
                    // once a shorter duration has already taken effect.
                    || durations != Volatile.Read(ref _durations)
                    || unchecked(now - accessTimestamp) >= accessBound
                )
            )
            || !IsCurrentFixedWrite(timed, publication, revision)
        )
        {
            // Confirm expiration against the same publication. Only cleanup
            // needs key ownership. A renewal, an access touch or a longer
            // duration can still rescue the mapping before that cleanup.
            long observed = _useFixedWriteSnapshots ? entry.PublicationRevision : revision;
            if (
                !_hasAutomaticRefresh
                && publication is not { Updating: true }
                && _coarseExpirationClock is null
                && durations == Volatile.Read(ref _durations)
                && IsFixedExpired(in writeTimestamp, in timed.AccessTimestamp, now, durations)
                && IsCurrentFixedWrite(timed, publication, revision)
                && (!_useFixedWriteSnapshots || entry.ReadPendingFlight() is null)
            )
            {
                CleanUpStaleRead(entry, observed, valueCollected: false);
                value = default!;
                observedEntry = null;
                refreshEligible = false;
                return false;
            }

            return TryReadReadyLocked(
                entry,
                key,
                out value,
                out _,
                out observedEntry,
                out refreshEligible,
                materializeSharedTask: false
            );
        }

        // Duration was observed while this publication was current. Precise time
        // sampled afterwards is conservative; opt-in coarse TTL checks may detect
        // expiration late. Revalidation prevents combining an old value
        // with a duration extended only after refresh/replacement. Even if
        // a later Put restores the null marker, the revision has advanced.
        // Coalesce nearby accesses only on this validated fixed-expiry path. The
        // recorded access may lag by this tolerance, capped at one millisecond;
        // locked touches remain exact, including the near-deadline fallback.
        if (
            accessBound >= 0
            && unchecked(now - accessTimestamp)
                > Math.Min(accessBound >> 20, _accessTouchToleranceCap)
        )
        {
            TouchPublished(timed, publication, revision, accessTimestamp, now);
        }
        value = snapshotValue;
        observedEntry = entry;
        refreshEligible = false;
        RecordHit();
        _policy.OnAccess(entry);
        return true;
    }

    private bool IsCurrentFixedWrite(
        TimedEntry entry,
        FixedWritePublication? publication,
        long revision
    ) =>
        revision > 0
        && (
            !_useFixedWriteSnapshots
            || ReferenceEquals(publication, Volatile.Read(ref entry.PublishedWrite))
        )
        && revision == Volatile.Read(ref entry.DeadlineVersion);

    // Strong variable reads and unconditional writes both call user code with
    // a remaining duration. Capture its timestamp, value and both revisions
    // together. The writer releases each payload field after closing the
    // revision. Acquiring a changed field therefore invalidates the final check.
    private readonly record struct VariableSnapshot(
        long Revision,
        long Publication,
        long Timestamp,
        long At,
        TimeSpan Remaining
    );

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryObserveVariable(
        VariableOrRefreshEntry entry,
        out TValue value,
        out VariableSnapshot observed
    )
    {
        long revision = Volatile.Read(ref entry.DeadlineVersion);
        if (Entry.SupportsAtomicStrongValue && revision > 0)
        {
            long timestamp = entry.VariableTimestamp;
            long duration = entry.VariableDuration.Ticks;
            value = entry.ReadStrongValueAtomic();
            long publication = Volatile.Read(ref entry.PublicationRevision);
            long now = _timeProvider.GetTimestamp();
            if (revision == Volatile.Read(ref entry.DeadlineVersion))
            {
                observed = new(
                    revision,
                    publication,
                    timestamp,
                    now,
                    Remaining(timestamp, now, duration)
                );
                return true;
            }
        }
        value = default!;
        observed = default;
        return false;
    }

    private bool TryReadReadyLocked(
        Entry entry,
        TKey key,
        out TValue value,
        out Task<TValue>? sharedTask,
        out Entry? readyEntry,
        out bool refreshEligible,
        bool materializeSharedTask
    )
    {
        sharedTask = null;
        readyEntry = null;
        refreshEligible = false;
        long variableTimestamp = 0;
        long variableRevision = 0;
        TimeSpan variableDuration = TimeSpan.MaxValue;
        bool preserveForRefresh = false;
        bool valueCollected = false;
        long observedPublicationRevision = 0;
        object? coordination = null;
        bool coordinationTaken = false;
        try
        {
            // A failed snapshot can mean an explicit Put swapped the mapping
            // while the clock was sampled. Resolve it again under key ownership
            // so retiring the old identity cannot introduce a spurious miss.
            if (
                !_hasAutomaticRefresh
                && (_useFixedResidentReads || (_expiry is not null && HasKeyStripes))
            )
            {
                coordination = KeyOwner(entry.Hash);
                Monitor.Enter(coordination, ref coordinationTaken);
                if (
                    !_entries.TryGetValue(key, out Entry? currentEntry)
                    || !Volatile.Read(ref currentEntry.IsReady)
                )
                {
                    value = default!;
                    return false;
                }
                entry = currentEntry;
            }
            else if (materializeSharedTask && entry.HasPrivateDelivery)
            {
                // The task observer can transfer a private reservation. Take
                // the key before the entry, as for a refresh installation.
                coordination = KeyOwner(entry.Hash);
                Monitor.Enter(coordination, ref coordinationTaken);
            }
            lock (entry.Sync)
            {
                // Sample the monotonic clock while holding the entry snapshot lock.
                // This keeps access/write timestamps and the freshness decision from
                // observing a torn value during replacement.
                var sample = _requiresReadTime
                    ? SampleExpiration()
                    : new ExpirationSample(0, Durations.Disabled);
                long now = sample.Now;
                if (!Volatile.Read(ref entry.IsReady) || IsExpired(entry, sample))
                {
                    value = default!;
                    observedPublicationRevision = entry.PublicationRevision;
                    preserveForRefresh =
                        entry.RefreshFlight is not null
                        && IsCurrentRefreshFlightSnapshot(entry, entry.RefreshFlight);
                }
                else
                {
                    if (_fixedExpiration is { TracksAccess: true })
                    {
                        TouchWithoutLock(entry, now);
                    }
                    if (!entry.TryGetValue(out TValue? liveValue))
                    {
                        preserveForRefresh = false;
                        valueCollected = true;
                        value = default!;
                        observedPublicationRevision = entry.PublicationRevision;
                    }
                    else
                    {
                        value = liveValue!;
                        if (materializeSharedTask)
                        {
                            sharedTask = entry.GetOrCreateSharedTaskLocked();
                        }
                        if (_expiry is not null)
                        {
                            var timed = (VariableOrRefreshEntry)entry;
                            variableTimestamp = timed.VariableTimestamp;
                            variableRevision = timed.DeadlineVersion;
                            variableDuration = GetRemainingDuration(
                                entry,
                                now,
                                ExpirationKind.Variable
                            );
                        }
                        readyEntry = entry;
                        refreshEligible = IsRefreshEligibleLocked(entry, sample);
                    }
                }
            }
        }
        finally
        {
            if (coordinationTaken)
            {
                Monitor.Exit(coordination!);
            }
        }

        if (readyEntry is null)
        {
            if (!preserveForRefresh)
                CleanUpStaleRead(entry, observedPublicationRevision, valueCollected);
            return false;
        }

        if (_expiry is not null)
        {
            ApplyReadExpiryUpdate(
                entry,
                key,
                value,
                variableTimestamp,
                variableRevision,
                variableDuration
            );
        }
        RecordHit();
        // Access recording is a bounded, lossy policy event.  It intentionally
        // runs after releasing the entry lock and never takes the engine gate.
        _policy.OnAccess(readyEntry);
        return true;
    }

    private void CleanUpStaleRead(Entry entry, long revision, bool valueCollected)
    {
        if (!valueCollected)
            InvokeHook(_testHooks?.BeforeExpiredReadCleanup);

        // A nested lookup must deliver its own eviction before returning.
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        RemovalNotification<TKey, TValue>? notification;
        using (EnterKey(entry.Hash, 1))
        {
            if (!_entries.IsCurrent(entry))
                return;

            lock (entry.Sync)
            {
                // A refresh or variable replacement can publish in place.
                // A duration edit can make this exact publication fresh.
                if (entry.Retired || entry.PublicationRevision != revision)
                    return;
                notification = valueCollected switch
                {
                    true when !entry.TryGetValue(out _) => RemoveWithEntryLocked(
                        entry,
                        RemovalCause.Collected,
                        collected: true
                    ),
                    false when IsExpiredForRemovalLocked(entry) => RemoveExpiredEntryLocked(entry),
                    _ => null,
                };
            }
        }
        if (notification is { } eviction)
            DispatchSynchronousEviction(eviction);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ApplyReadExpiryUpdate(
        Entry entry,
        TKey key,
        TValue value,
        long variableTimestamp,
        long variableRevision,
        TimeSpan currentDuration,
        long? observedAt = null
    )
    {
        if (_expiry is null)
        {
            return;
        }

        // The callback is user code and is deliberately invoked without either
        // the engine gate or the entry snapshot lock.  It may re-enter the
        // cache, block, or throw without corrupting the data plane.
        TimeSpan nextDuration = _expiry.ExpireAfterRead(key, value, currentDuration);

        if (HasKeyStripes && nextDuration > TimeSpan.Zero)
        {
            // The callback can run past the previous deadline or change
            // the entry itself. Revalidate the publication and clock.
            var current = (VariableOrRefreshEntry)entry;
            bool updated;
            lock (entry.Sync)
            {
                if (
                    current.DeadlineVersion != variableRevision
                    || current.VariableTimestamp != variableTimestamp
                )
                    return;
                updated = TryChangeCoveredDeadlineLocked(
                    current,
                    nextDuration,
                    currentDuration,
                    observedAt
                );
            }
            if (updated)
            {
                InvokeHook(_testHooks?.AfterReadExpiryUpdate);
                return;
            }
        }

        ApplyUncoveredExpiry(entry, variableTimestamp, variableRevision, nextDuration);
    }

    private void ApplyUncoveredExpiry(
        Entry entry,
        long variableTimestamp,
        long variableRevision,
        TimeSpan nextDuration
    )
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool changed = false;
        bool reschedule = false;
        using (EnterKey(entry.Hash, 1))
        {
            if (_disposed == 0 && _entries.IsCurrent(entry))
            {
                lock (entry.Sync)
                {
                    if (
                        Volatile.Read(ref entry.IsReady)
                        && entry is VariableOrRefreshEntry timed
                        && timed.VariableTimestamp == variableTimestamp
                        && timed.DeadlineVersion == variableRevision
                        && !entry.Retired
                    )
                    {
                        long commitTimestamp = _timeProvider.GetTimestamp();
                        if (IsVariableExpired(entry, commitTimestamp))
                        {
                            RemoveExpiredEntryLocked(entry);
                        }
                        else
                        {
                            // The wheel visits an extended entry at its old
                            // deadline and follows it from there. Only an
                            // earlier one needs a change of its own.
                            reschedule =
                                !HasKeyStripes
                                || nextDuration
                                    < GetRemainingDuration(
                                        entry,
                                        commitTimestamp,
                                        ExpirationKind.Variable
                                    );
                            // Use the completion timestamp so a slow callback
                            // cannot extend a value from an old read instant.
                            timed.ChangeDeadline(commitTimestamp, nextDuration);
                            if (nextDuration <= TimeSpan.Zero)
                            {
                                RemoveExpiredEntryLocked(entry);
                                reschedule = false;
                            }
                        }

                        changed = true;
                    }
                }

                if (reschedule)
                    RescheduleEntryLocked(entry);
            }
        }

        evictionScope.Dispatch();

        if (!changed)
        {
            return;
        }

        // The variable revision is visible before this hook.  Keeping the
        // seam outside the engine/entry locks lets race tests release a
        // competing read without introducing a production lock edge.
        InvokeHook(_testHooks?.AfterReadExpiryUpdate);
        RequestExpirationTimer();
    }
}
