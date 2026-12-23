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
        out Entry? readyEntry,
        out bool refreshEligible
    )
    {
        readyEntry = null;
        refreshEligible = false;
        if (!_entries.TryGetValue(key, hash, out Entry? entry) || !Volatile.Read(ref entry.IsReady))
        {
            value = default!;
            return false;
        }

        if (_useAtomicResidentReads)
        {
            // Dictionary publication, and the IsReady acquire for loading entries, make the
            // stable entry/token identity visible. Resident replacements, explicit refresh,
            // and rollback publish the strong value with a
            // matching release store. No mutable timestamp or Task participates in this read.
            // A removal overlapping this read may retire this identity; its policy event can
            // only refer to that old token and cannot affect a replacement entry.
            value = entry.ReadStrongValueAtomic();
            readyEntry = entry;
            RecordHit();
            _policy.OnAccess(entry);
            return true;
        }

        return TryReadTimedOrLocked(entry, key, out value, out readyEntry, out refreshEligible);
    }

    private bool TryReadTimedOrLocked(
        Entry entry,
        TKey key,
        out TValue value,
        out Entry? readyEntry,
        out bool refreshEligible
    )
    {
        if (!_useFixedResidentReads)
        {
            return TryReadReadyLocked(
                entry,
                key,
                out value,
                out _,
                out readyEntry,
                out refreshEligible,
                materializeSharedTask: false
            );
        }

        var timed = (TimedEntry)entry;
        FixedWritePublication? publication = _useFixedWriteSnapshots
            ? Volatile.Read(ref timed.PublishedWrite)
            : null;
        long writeBound = Volatile.Read(ref _writeFreshBound);
        long accessBound = Volatile.Read(ref _expireAfterAccessFreshBound);
        TValue snapshotValue;
        long writeTimestamp;
        if (!_useFixedWriteSnapshots)
        {
            // A manual cache cannot refresh. Fixed deadlines also exclude in-place
            // replacement. The ready acquire protects even a multi-word value here.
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
        // Writers replace the publication with a full fence before changing access time, so an
        // unchanged non-updating publication proves this access time belongs to its value.
        long accessTimestamp = accessBound < 0 ? 0 : Volatile.Read(ref timed.AccessTimestamp);
        long now = _coarseExpirationClock?.GetTimestamp() ?? _timeProvider.GetTimestamp();
        if (
            (writeBound >= 0 && unchecked(now - writeTimestamp) >= writeBound)
            // Failed explicit refreshes can be in backoff even before the automatic
            // deadline. Preserve the exact counter and eligibility checks in that case.
            || (
                _hasAutomaticRefresh
                && (publication is { Updating: true } || timed.HasRefreshFailure)
            )
            || (
                accessBound >= 0
                && (
                    publication is { Updating: true }
                    || unchecked(now - accessTimestamp) >= accessBound
                )
            )
            || (
                _useFixedWriteSnapshots
                && !ReferenceEquals(publication, Volatile.Read(ref timed.PublishedWrite))
            )
            || Volatile.Read(ref entry.Retired)
        )
        {
            return TryReadReadyLocked(
                entry,
                key,
                out value,
                out _,
                out readyEntry,
                out refreshEligible,
                materializeSharedTask: false
            );
        }

        // Duration was observed while this publication was current. Precise time
        // sampled afterwards is conservative; opt-in coarse TTL checks may detect
        // expiration late. Revalidation prevents combining an old value
        // with a duration extended only after refresh/replacement. Rollback always
        // publishes a new reference, so it cannot conceal an intervening version.
        // Coalesce nearby accesses only on this validated fixed-expiry path. The
        // recorded access may lag by this tolerance, capped at one millisecond;
        // locked touches remain exact, including the near-deadline fallback.
        if (
            accessBound >= 0
            && unchecked(now - accessTimestamp)
                > Math.Min(accessBound >> 20, _accessTouchToleranceCap)
        )
        {
            TouchPublished(timed, publication, accessTimestamp, now);
        }
        value = snapshotValue;
        readyEntry = entry;
        refreshEligible = false;
        RecordHit();
        _policy.OnAccess(entry);
        return true;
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
            // Only the fixed-write snapshot fallback needs mapping/configuration
            // coordination. Its ordinary fresh hit never enters either lock.
            if (_useFixedResidentReads && !_hasAutomaticRefresh)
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
            lock (entry.Sync)
            {
                // Sample the monotonic clock while holding the entry snapshot lock.
                // This keeps access/write timestamps and the freshness decision from
                // observing a torn value during replacement.
                long now = _requiresReadTime ? _timeProvider.GetTimestamp() : 0;
                if (!Volatile.Read(ref entry.IsReady) || IsExpired(entry, now))
                {
                    value = default!;
                    observedPublicationRevision = entry.PublicationRevision;
                    preserveForRefresh =
                        entry.RefreshFlight is not null
                        && IsCurrentRefreshFlightSnapshot(entry, entry.RefreshFlight);
                }
                else
                {
                    if (Volatile.Read(ref _expireAfterAccessTicks) >= 0)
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
                            var timed = (TimedEntry)entry;
                            variableTimestamp = timed.VariableTimestamp;
                            variableRevision = timed.VariableRevision;
                            variableDuration = GetRemainingDuration(
                                entry,
                                now,
                                ExpirationKind.Variable
                            );
                        }
                        readyEntry = entry;
                        refreshEligible = IsRefreshEligibleLocked(entry, now);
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
            if (preserveForRefresh)
            {
                return false;
            }

            if (!valueCollected)
            {
                InvokeHook(_testHooks?.BeforeExpiredReadCleanup);
            }

            // A nested lookup owns its expiration notification. It must not enqueue
            // into a surrounding loader's scope and defer delivery until that loader returns.
            using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
            RemovalNotification<TKey, TValue>? evictionNotification = null;
            using (EnterKey(entry.Hash, 1))
            {
                lock (entry.Sync)
                {
                    // Refresh publishes a new value into the same Entry. The earlier
                    // miss cannot remove that version, even though entry identity matches.
                    // A duration change can also make the observed value fresh again.
                    if (
                        entry.PublicationRevision == observedPublicationRevision
                        && _entries.IsCurrent(entry)
                    )
                    {
                        evictionNotification = valueCollected switch
                        {
                            true when !entry.TryGetValue(out _) => RemoveCurrentEntryLocked(
                                entry,
                                collected: true
                            ),
                            false when IsExpired(entry, _timeProvider.GetTimestamp()) =>
                                RemoveExpiredEntryLocked(entry),
                            _ => null,
                        };
                    }
                }
            }
            if (evictionNotification is { } notification)
            {
                DispatchSynchronousEviction(notification);
            }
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

    private void ApplyReadExpiryUpdate(
        Entry entry,
        TKey key,
        TValue value,
        long variableTimestamp,
        long variableRevision,
        TimeSpan currentDuration
    )
    {
        if (_expiry is null)
        {
            return;
        }

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();

        // The callback is user code and is deliberately invoked without either
        // the engine gate or the entry snapshot lock.  It may re-enter the
        // cache, block, or throw without corrupting the data plane.
        TimeSpan nextDuration = _expiry.ExpireAfterRead(key, value, currentDuration);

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
                        && entry is TimedEntry timed
                        && timed.VariableTimestamp == variableTimestamp
                        && timed.VariableRevision == variableRevision
                        && !entry.Retired
                    )
                    {
                        long commitTimestamp = _timeProvider.GetTimestamp();
                        if (IsExpired(entry, commitTimestamp))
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
                            timed.VariableTimestamp = commitTimestamp;
                            timed.VariableDuration = nextDuration;
                            timed.VariableRevision++;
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
