using LoadingCache.Diagnostics;
using LoadingCache.Policy;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    internal void Put(TKey key, TValue value)
    {
        PutCore(key, value, null);
    }

    internal void Put(TKey key, TValue value, TimeSpan duration)
    {
        PutCore(key, value, duration);
    }

    // A replacement can record both removal and publication. Coordinated
    // configurations can also need an immediate handoff to maintenance.
    private Mutation EnterPublication(uint hash, out bool force, bool sharedLoad = false)
    {
        force = false;
        if (HasKeyStripes)
            return EnterKey(hash, 2, sharedLoad);
        if (_deferWriteMaintenance)
        {
            if (Monitor.TryEnter(_gate))
                return new(this);
            force = _maintenanceCoordinator.IsIdle;
        }
        return EnterExclusive();
    }

    private void PutCore(TKey key, TValue value, TimeSpan? explicitDuration)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }
        ThrowIfDisposed();
        if (explicitDuration.HasValue && _expiry is null)
            throw new InvalidOperationException(
                "An explicit duration requires variable expiration to be configured."
            );

        long weight = ComputeWeight(key, value);
        if (_expiry is not null && !explicitDuration.HasValue)
        {
            PutWithVariableExpiry(key, value, weight);
            return;
        }
        TimeSpan variableDuration = explicitDuration ?? TimeSpan.MaxValue;

        uint hash = _entries.Hash(key);
        if (
            _canReplaceUnderEntry
            && _entries.TryGetReplacement(key, hash, out Entry? candidate)
            && Volatile.Read(ref candidate.IsReady)
            && TryReplaceResidentValueWithoutGate(key, candidate, value, weight)
        )
        {
            // Replacements in this partition publish only a read observation.
            _policy.OnAccess(candidate);
            return;
        }
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        if (
            _directPublication
            && !explicitDuration.HasValue
            && TryPutFresh(key, hash, value, weight, variableDuration, null)
        )
            return;
        if (
            explicitDuration.HasValue
            && HasKeyStripes
            && !_hasAutomaticRefresh
            && variableDuration > TimeSpan.Zero
            && variableDuration != TimeSpan.MaxValue
            && _entries.TryGetValue(key, hash, out Entry? found)
            && found is VariableOrRefreshEntry resident
            && TryRenewCoveredPublication(resident, key, value, weight, variableDuration, default)
        )
        {
            _policy.OnAccess(resident, renewal: true);
            return;
        }

        Entry? replacementPolicyToken;
        bool forceWriteMaintenance;
        using (EnterPublication(hash, out forceWriteMaintenance))
        {
            ThrowIfDisposedLocked();
            MarkDictionaryTransformMutation(key, hash);
            RecordBulkMutationLocked(key);
            _entries.TryGetLocked(key, hash, out Entry? existing);
            if (
                explicitDuration.HasValue
                && variableDuration > TimeSpan.Zero
                && existing is VariableOrRefreshEntry timed
                && TryReplaceVariableLocked(timed, value, weight, variableDuration)
            )
                replacementPolicyToken = timed;
            else if (
                !TryReplaceResidentValueLocked(existing, value, weight, out replacementPolicyToken)
            )
                PublishNewEntryLocked(key, hash, value, weight, variableDuration, existing);
        }

        if (replacementPolicyToken is not null)
            _policy.OnAccess(replacementPolicyToken);

        // Dispose completes the write boundary on return. An earlier dispatch
        // is needed only for a forced request or before rearming expiration.
        if (forceWriteMaintenance || _expirationTimer is not null)
        {
            evictionScope.Dispatch(force: forceWriteMaintenance);
        }
        if (_expirationTimer is not null)
        {
            RequestExpirationTimer();
        }
    }

    internal void PutTask(TKey key, Task<TValue> valueTask)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ArgumentNullException.ThrowIfNull(valueTask);
        ThrowIfDisposed();

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        AsyncFlight flight;
        uint hash = _entries.Hash(key);
        using (EnterKey(hash, 1))
        {
            ThrowIfDisposedLocked();
            MarkDictionaryTransformMutation(key, hash);
            RecordBulkMutationLocked(key);
            if (!TryReserveSingleLoadLocked())
            {
                RecordCounter(CacheCounterKind.LoadRejections);
                throw new CacheLoadRejectedException();
            }

            try
            {
                flight = new AsyncFlight(key, _epoch, null, valueTask);
                Entry entry = CreateLoadingEntry(key, flight);
                entry.InitializePolicyHash(hash);
                _entries.TryGetValue(key, hash, out Entry? existing);
                InstallMappingLocked(existing, entry);
                RegisterFlightLocked(flight, entry);
            }
            catch
            {
                ReleaseSingleLoadLocked();
                throw;
            }
        }

        evictionScope.Dispatch();
        if (_testHooks?.AfterFlightInstalled is { } afterInstall)
            InvokeInstallationHook(flight, afterInstall);

        StartAsyncFlight(flight);
    }

    internal bool Invalidate(TKey key)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ThrowIfDisposed();

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool removed;
        uint hash = _entries.Hash(key);
        using (EnterKey(hash, 1))
        {
            ThrowIfDisposedLocked();
            if (!_entries.TryGetValue(key, hash, out Entry? entry))
            {
                MarkDictionaryTransformMutation(key, hash);
                RecordBulkMutationLocked(key);
                return false;
            }

            MarkDictionaryTransformMutation(key, hash);
            RecordBulkMutationLocked(key);
            RemoveCurrentEntryLocked(entry, RemovalCause.Explicit);
            removed = true;
        }

        if (_expirationTimer is not null)
        {
            evictionScope.Dispatch();
            RequestExpirationTimer();
        }
        return removed;
    }

    internal int InvalidateAll(IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ThrowIfDisposed();
        TKey[] snapshot = SnapshotBulkKeys(keys, _fallbackInputLimit, out _);
        int count = 0;

        // Keep explicit invalidation: a LINQ predicate would allocate a delegate on each bulk call.
        // ReSharper disable once LoopCanBeConvertedToQuery
        foreach (TKey key in snapshot)
        {
            if (Invalidate(key))
            {
                count++;
            }
        }

        return count;
    }

    private void ClearEntriesLocked()
    {
        _quietBatches = 0;
        foreach (var stripe in _stripes)
        {
            // Clear releases the high-water capacity of a previous burst.
            // An active flight still owns its slot and reservation.
            if (stripe.Active is { Count: 0 })
                stripe.Active = null;
            if (HasKeyStripes)
                stripe.Clear();
        }
        _unclaimedSlots = _stripes.Length * SharedSlotsPerStripe;
        _policy.Clear(_epoch);
        // The epoch has advanced. Publish the empty directory once, before
        // retiring timers, revoking refreshes or handing values to listeners.
        int count = _entries.Count;
        bool aggregateRemovals =
            !_requiresReadTime
            && !_weakKeys
            && !_weakValues
            && !_observesRemovals
            && _onValueRetired is null
            && _testHooks?.BeforeEntryMutationCommit is null
            && ReservationCountLocked == 0
            && count == _entries.ResidentCount;
        var detached = _entries.DetachAll();
        if (count != 0 && aggregateRemovals)
            RecordCounter(CacheCounterKind.ClearedRemovals, count);

        // Always break the old hash links. An entry-only writer may have
        // validated the old epoch and still needs the ownership handoff.
        foreach (Entry entry in detached)
        {
            if (aggregateRemovals && !_useUntimedResidentWrites)
                continue;
            lock (entry.Sync)
            {
                _testHooks?.BeforeEntryMutationCommit?.Invoke(entry.Sync);
                RetireDetachedEntryLocked(entry);
                if (!aggregateRemovals && entry.IsReady)
                {
                    entry.PolicyDetached = false;
                    NotifyRemovalLocked(entry, RemovalCause.Cleared, collected: false);
                }
            }
        }
        ResetExpirationStateLocked();
    }

    internal void Clear()
    {
        ThrowIfDisposed();
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        using (EnterExclusive())
        {
            ThrowIfDisposedLocked();
            MarkAllDictionaryTransformsMutated();
            Volatile.Write(ref _epoch, new PolicyOwner());
            ClearEntriesLocked();
        }

        RequestExpirationTimer(refreshBounds: true);
    }

    private bool TryPutFresh(
        TKey key,
        uint hash,
        TValue value,
        long weight,
        TimeSpan duration,
        PolicyOwner? expectedEpoch
    )
    {
        // The key can be uncontended even when earlier writes are in
        // the journal. Check the hash under its lock before reserving
        // the single change that a fresh insertion can publish.
        var owners = Volatile.Read(ref _stripes);
        if (owners.Length == 0)
            return false;
        var stripe = owners[StripeIndex(hash, owners.Length)];
        if (!Monitor.TryEnter(stripe))
            return false;
        int tail = stripe.Tail;
        try
        {
            if (
                Volatile.Read(ref _disposed) != 0
                || (expectedEpoch is not null && _epoch != expectedEpoch)
                || _entries.HasHashLocked(hash)
                || TransformContext.Value is not null
                || !ReserveChanges(stripe, 1)
            )
                return false;
            RecordDictionaryMutationLocked(hash);
            PublishNewEntryLocked(key, hash, value, weight, duration, null);
            return true;
        }
        finally
        {
            ExitKey(stripe, tail);
        }
    }

    // The caller owns the key and has resolved the previous identity.
    private void PublishNewEntryLocked(
        TKey key,
        uint hash,
        TValue value,
        long weight,
        TimeSpan duration,
        Entry? existing
    )
    {
        Entry entry = existing is null ? RentEntry(key, hash) : CreateEntry(key);
        entry.InitializePolicyHash(hash);
        long timestamp = GetPublicationTimestamp();
        entry.SetPublication(value, _weakValues, weight, timestamp, duration);
        if (_useFixedWriteSnapshots)
            ((TimedEntry)entry).PublishInitialWriteSnapshot(value, timestamp);
        entry.MarkReady();
        if (HasKeyStripes && ForHash(entry.Hash).Buffered)
            entry.BeginObserving();
        entry.PublicationPending = true;
        if (
            (
                _useUntimedResidentWrites
                || (_directPublication && _expiry is null && existing is null)
            ) && _testHooks?.BeforeEntryPublicationCommit is null
        )
        {
            // Initial state precedes Insert's release. PublicationPending
            // excludes resident replacements until policy and expiration
            // agree. A fixed access touch already uses atomic timestamps.
            InstallMappingLocked(existing, entry);
            FinalizePublicationLocked(entry);
            return;
        }
        lock (entry.Sync)
        {
            InstallMappingLocked(existing, entry);
            FinalizePublicationLocked(entry);
        }
    }

    private void PublishReadyLocked(Entry entry, TValue value, long timestamp)
    {
        InvokeHook(_testHooks?.BeforeReadyPublish);
        if (_useFixedWriteSnapshots)
            ((TimedEntry)entry).PublishInitialWriteSnapshot(value, timestamp);
        // Publish the complete snapshot last. Task readers can still join
        // the original promise until the ready release is visible.
        if (HasKeyStripes && ForHash(entry.Hash).Buffered)
            entry.BeginObserving();
        _entries.PublishReady(entry);
        FinalizePublicationLocked(entry);
    }

    private void FinalizePublicationLocked(Entry entry)
    {
        _testHooks?.BeforeEntryPublicationCommit?.Invoke(entry.Sync);
        PublishPolicyWriteLocked(entry, entry.ResidentWeight);
        ScheduleDeadlineLocked(entry);
        Volatile.Write(ref entry.PublicationPending, false);
        // Admission can reject the new mapping itself. Its publication
        // kept retirement from parking it. The key is still ours and
        // the eviction payload has already been copied.
        if (entry.Retired && _spareCapacity != 0 && entry.IsEvicted)
            RecycleEntryLocked(entry, ForHash(entry.Hash));
    }

    private void InstallMappingLocked(Entry? existing, Entry replacement)
    {
        if (existing is null)
            _entries.Insert(replacement);
        else
            RemoveCurrentEntryLocked(existing, RemovalCause.Replaced, replacement: replacement);
    }

    // A same-weight resident replacement keeps this identity and has
    // no retirement callback. Offer policy feedback after release.
    private bool TryReplaceResidentValueWithoutGate(
        TKey key,
        Entry entry,
        TValue value,
        long weight
    )
    {
        lock (entry.Sync)
        {
            if (
                Volatile.Read(ref _disposed) != 0
                || entry.Epoch != Volatile.Read(ref _epoch)
                || !Volatile.Read(ref entry.IsReady)
                || entry.Retired
                || entry.PolicyDetached
                || Volatile.Read(ref entry.PublicationPending)
                || entry.Flight is not null
                || entry.ResidentWeight != weight
            )
            {
                return false;
            }

            // Every removal of an independently writable mapping marks it
            // retired under this monitor, including the directory-wide Clear.
            // Missing snapshots are fenced by structural-removal history. Preserve
            // logical same-key mutation detection without a global sequence write.
            if (_requiresReadTime)
            {
                // A transform's comparer can run user code. Fall back to
                // normal key ownership before checking its logical scope.
                if (TransformContext.Value is not null || !TryRenewFixedLocked(entry, value))
                    return false;
            }
            else
            {
                MarkDictionaryTransformScopeMutation(key);
                ReplaceStrongValueLocked(entry, value);
            }
        }

        RecordRemovalCounter(RemovalCause.Replaced);
        return true;
    }

    // A changed weight needs both the key and policy owners. Do not wait
    // here. In particular, when another pass has selected this entry, a
    // physical replacement must fence its outstanding retirement.
    private bool TryReplaceResidentValueLocked(
        Entry? entry,
        TValue value,
        long weight,
        out Entry? policyToken
    )
    {
        policyToken = null;
        if (entry is null || _weakKeys || _weakValues)
            return false;

        long previousWeight = entry.ResidentWeight;
        bool reweigh = previousWeight != weight;
        if (
            _requiresReadTime
            && (
                !_useFixedResidentReads
                || reweigh
                || (!_useFixedWriteSnapshots && !Entry.SupportsAtomicStrongValue)
            )
        )
            return false;
        if (reweigh && (!HasKeyStripes || !Monitor.TryEnter(_gate)))
            return false;
        try
        {
            if (reweigh && (entry.IsEvicted || weight > _policy.Maximum))
                return false;

            TValue retiredValue;
            lock (entry.Sync)
            {
                if (
                    !Volatile.Read(ref entry.IsReady)
                    || entry.Retired
                    || entry.PolicyDetached
                    || Volatile.Read(ref entry.PublicationPending)
                    || entry.Flight is not null
                )
                    return false;

                retiredValue = entry.ImmutableStrongValue;
                if (_requiresReadTime)
                {
                    if (!TryRenewFixedLocked(entry, value))
                        return false;
                }
                else
                {
                    if (reweigh)
                    {
                        // Keep a custom clock's failure ahead of the new value.
                        _ = GetPublicationTimestamp();
                        entry.PublicationPending = true;
                    }
                    ReplaceStrongValueLocked(entry, value);
                    if (reweigh)
                        entry.ResidentWeight = weight;
                }
            }

            QueueReplacementNotificationLocked(entry.StrongKey, retiredValue, previousWeight);
            _onValueRetired?.Invoke(retiredValue);
            if (reweigh)
            {
                PublishPolicyWriteLocked(entry, weight);
                Volatile.Write(ref entry.PublicationPending, false);
            }
            // Weight reconciliation already moves the node. A stable
            // replacement with no policy write still needs a read offer.
            if (!reweigh)
                policyToken = entry;
            return true;
        }
        finally
        {
            if (reweigh)
                Monitor.Exit(_gate);
        }
    }

    private bool TryRenewFixedLocked(Entry entry, TValue value)
    {
        var timed = (TimedEntry)entry;
        // Expiration can already have claimed this mapping without
        // unlinking it yet. A duration change cannot undo that decision.
        if (
            timed.DeadlineVersion <= 0
            || timed.PublicationRevision == long.MaxValue
            || timed.IsEvicted
        )
            return false;
        var sample = SampleExpiration();
        if (IsExpired(timed, sample))
            return false;

        // The previous timestamps remain safe lower bounds. Each visit
        // rechecks the current ages under the same entry monitor.
        timed.RenewFixed(value, sample.Now);
        if (!HasKeyStripes && _hasExpiration)
            AdvanceExpirationLocked(sample.Now);
        return true;
    }

    private void ReplaceStrongValueLocked(Entry entry, TValue value)
    {
        // Retire the task before the release store of the new value. A new task is
        // materialized lazily by the next task lookup under this same entry monitor.
        entry.SharedTask = null;
        InvokeHook(_testHooks?.BeforeResidentValuePublished);
        entry.SetValue(value, weak: false);
        entry.PublicationRevision++;
    }

    private void RemoveCurrentEntryLocked(Entry entry)
    {
        RemoveCurrentEntryLocked(entry, RemovalCause.Explicit, collected: false);
    }

    private RemovalNotification<TKey, TValue>? RemoveCurrentEntryLocked(Entry entry, bool collected)
    {
        return RemoveCurrentEntryLocked(
            entry,
            collected ? RemovalCause.Collected : RemovalCause.Explicit,
            collected
        );
    }

    private RemovalNotification<TKey, TValue>? RemoveCurrentEntryLocked(
        Entry entry,
        RemovalCause cause,
        bool collected = false,
        Entry? replacement = null
    )
    {
        lock (entry.Sync)
            return RemoveWithEntryLocked(entry, cause, collected, replacement);
    }

    private RemovalNotification<TKey, TValue>? RemoveWithEntryLocked(
        Entry entry,
        RemovalCause cause,
        bool collected = false,
        Entry? replacement = null
    )
    {
        System.Diagnostics.Debug.Assert(Monitor.IsEntered(entry.Sync));
        if (_testHooks?.BeforeEntryMutationCommit is { } beforeCommit)
        {
            if (!_entries.IsCurrent(entry))
            {
                return null;
            }
            beforeCommit(entry.Sync);
        }

        // Conditional removal validates both key and entry identity. Retire
        // metadata only for the mapping this operation actually removed.
        if (!TryRetireMappingLocked(entry, replacement))
        {
            if (replacement is not null)
                throw new InvalidOperationException("The mapping changed during replacement.");
            return null;
        }

        if (!Volatile.Read(ref entry.IsReady))
        {
            return null;
        }

        var notification = NotifyRemovalLocked(entry, cause, collected);
        if (entry.PolicyDetached)
        {
            Volatile.Write(ref entry.PolicyDetached, false);
        }
        else
        {
            RemovePolicyWriteLocked(entry);
        }

        return notification;
    }

    private RemovalNotification<TKey, TValue>? NotifyRemovalLocked(
        Entry entry,
        RemovalCause cause,
        bool collected
    )
    {
        RecordRemovalCounter(cause);
        bool hasSynchronousEviction = QueueRemovalNotificationLocked(
            entry,
            cause,
            IsEvictionCause(cause),
            out RemovalNotification<TKey, TValue> synchronousEviction,
            collected
        );

        // Trusted ownership bookkeeping only. It may enqueue bounded work but
        // must never invoke a user disposer on this thread or throw.
        if (_onValueRetired is not null && entry.TryGetValue(out TValue? retiredValue))
        {
            _onValueRetired(retiredValue);
        }

        return hasSynchronousEviction ? synchronousEviction : null;
    }

    // Caller owns both the structural and entry locks. Clear detaches
    // a whole directory and shares the same per-entry retirement.
    private bool TryRetireMappingLocked(Entry entry, Entry? replacement = null)
    {
        if (!_entries.TryExchangeExact(entry, replacement))
            return false;
        RecordDictionaryMutationLocked(entry.Hash);
        RetireDetachedEntryLocked(entry);
        return true;
    }

    private void RetireDetachedEntryLocked(Entry entry)
    {
        RetireExpirationNodeLocked(entry);
        RetireUnindexedEntryLocked(entry);
    }

    private void RetireUnindexedEntryLocked(Entry entry)
    {
        entry.MarkRetired();
        if (entry.Flight is not { } flight)
            return;
        if (flight.IsRefresh)
        {
            RevokeRefreshLocked(flight);
            entry.RefreshFlight = null;
        }
        else if (ReferenceEquals(MappingLocked(flight), entry))
        {
            // Only this placeholder has been detached. Retain the promise
            // and execution permit until its loader actually completes.
            ReleaseMappingLocked(flight);
        }
    }

    private void RemoveCurrentEntryLocked(Flight flight)
    {
        if (
            flight.Epoch == _epoch
            && MappingLocked(flight) is { } current
            && !Volatile.Read(ref current.IsReady)
            && ReferenceEquals(current.Flight, flight)
        )
        {
            RemoveCurrentEntryLocked(current, RemovalCause.Explicit, collected: false);
        }
    }

    // Expiration holds both the key and the entry from the final deadline
    // check through removal or detachment of the value under refresh.
    private RemovalNotification<TKey, TValue>? RemoveExpiredEntryLocked(Entry entry)
    {
        System.Diagnostics.Debug.Assert(Monitor.IsEntered(entry.Sync));
        Flight? refreshFlight = entry.RefreshFlight;
        if (
            refreshFlight is null
            || !Volatile.Read(ref entry.IsReady)
            || !IsCurrentRefreshFlightLocked(entry, refreshFlight)
        )
        {
            return RemoveWithEntryLocked(entry, RemovalCause.Expired);
        }

        RetireExpirationNodeLocked(entry);
        if (entry.PolicyDetached)
        {
            return null;
        }

        // Replay reads the latest state, so change it before recording it.
        _entries.SetPolicyDetached(entry, true);
        RemovePolicyWriteLocked(entry);
        return null;
    }

    private void RemoveEvictedEntry(PolicyEntry entryToken)
    {
        if (entryToken is not Entry entry)
        {
            return;
        }

        if (HasKeyStripes)
            RetireSelected(entry, null);
        else
            RetireVictim(entry);
    }

    // An inline exchange can reuse the victim's timer slot. Replay
    // retires victims in groups by stripe. Return true when the incoming
    // mapping's timer has also been reconciled.
    private bool RetireSelected(Entry entry, Entry? admission)
    {
        var stripe = ForHash(entry.Hash);
        entry.MarkEvicted();
        bool timerHandled = false;
        if (_expirationWheel is { } wheel)
        {
            var previous = (VariableOrRefreshEntry)entry;
            if (
                !_batchVictims
                && previous.TimerSlot > 0
                && admission is VariableOrRefreshEntry { Node: not null } next
            )
            {
                ReconcileVariableLocked(next, previous);
                timerHandled = true;
            }
            else
                wheel.Retire(previous);
        }
        else if (_fixedExpiration is { } index)
        {
            timerHandled =
                !_batchVictims
                && admission is { Node: not null }
                && index.TrySubstitute((TimedEntry)entry, (TimedEntry)admission);
            if (!timerHandled)
                index.Remove((TimedEntry)entry);
        }

        if (_batchVictims)
        {
            entry.Next = stripe.Victims;
            stripe.Victims = entry;
        }
        else if (!_observesRemovals && _testHooks?.BeforeVictimRetirement is null)
            RetireOneVictim(entry, stripe);
        else
        {
            stripe.Victims = entry;
            RetireVictims(stripe);
        }
        return timerHandled;
    }

    private void RetireOneVictim(Entry entry, KeyStripe stripe)
    {
        long weight;
        lock (stripe)
        {
            if (!TryRetireVictimLocked(entry))
                return;
            weight = entry.ResidentWeight;
            if (_spareCapacity != 0)
                RecycleEntryLocked(entry, stripe);
        }
        if (_weigher is null)
            RecordCounter(CacheCounterKind.SizeRemovals);
        else
        {
            RecordCounter(CacheCounterKind.WeightRemovals);
            RecordCounter(CacheCounterKind.EvictedWeight, weight);
        }
    }

    // One heavy admission can displace many residents. The policy owner
    // has unlinked them all and takes this key lock once for the list.
    private void RetireVictims(KeyStripe stripe)
    {
        var victims = stripe.Victims;
        stripe.Victims = null;
        if (_testHooks?.BeforeVictimRetirement is { } beforeRetirement)
            for (var entry = victims; entry is not null; entry = (Entry?)entry.Next)
                beforeRetirement(entry.StrongKey);
        int retired = 0;
        long weight = 0;
        bool weighted = _weigher is not null;
        var cause = weighted ? RemovalCause.Weight : RemovalCause.Size;
        // A captured victim bypasses recycling even if its stripe later
        // resumes inline writes. Timed, weighted and dual-listener paths
        // keep snapshots.
        var delivery =
            _evictionListener is not null
            && !weighted
            && !_hasExpiration
            && _listenerDispatcher is null
            && stripe.Buffered
            && (_spareCapacity == 0 || _reuseColdEntriesOnly)
            && ReferenceEquals(_currentEvictionScope?.Owner, this)
                ? _currentEvictionScope
                : null;
        lock (stripe)
        {
            while (victims is not null)
            {
                var entry = victims;
                victims = (Entry?)entry.Next;
                entry.Next = null;
                if (!TryRetireVictimLocked(entry))
                    continue;
                retired++;
                if (weighted)
                    weight = SaturatingAdd(weight, entry.ResidentWeight);
                if (delivery is not null && !entry.RemovalNotified && delivery.TryCapture(entry))
                    continue;
                if (_observesRemovals)
                    QueueRemovalNotificationLocked(entry, cause, eviction: true, out _);
                if (_spareCapacity != 0)
                    RecycleEntryLocked(entry, stripe);
            }
        }
        if (retired != 0)
        {
            RecordCounter(
                weighted ? CacheCounterKind.WeightRemovals : CacheCounterKind.SizeRemovals,
                retired
            );
            if (weighted)
                RecordCounter(CacheCounterKind.EvictedWeight, weight);
        }
    }

    // Selection has already unlinked the policy node. Exchange the exact
    // mapping once and revoke refresh under entry ownership. From then on
    // its strong key, value and weight are stable for notification capture.
    private bool TryRetireVictimLocked(Entry entry)
    {
        lock (entry.Sync)
        {
            if (_testHooks?.BeforeEntryMutationCommit is { } beforeCommit)
            {
                if (!_entries.IsCurrent(entry))
                    return false;
                beforeCommit(entry.Sync);
            }
            // Selection already removed this timer, possibly by handing
            // its slot to the incoming mapping. Only directory membership
            // and a concurrent refresh remain to be settled.
            if (!_entries.TryExchangeExact(entry, null))
                return false;
            RecordDictionaryMutationLocked(entry.Hash);
            RetireUnindexedEntryLocked(entry);
            Volatile.Write(ref entry.PolicyDetached, false);
            return true;
        }
    }

    private void RetireVictim(Entry entry)
    {
        RemovalCause cause = _weigher is null ? RemovalCause.Size : RemovalCause.Weight;
        if (_useUntimedResidentWrites && _testHooks?.BeforeEntryMutationCommit is null)
        {
            // The policy owner already unlinked this exact victim. Under
            // entry ownership revoke the current mapping and any refresh.
            // Concurrent resident writes have no wheel, listeners or leases.
            lock (entry.Sync)
            {
                if (!TryRetireMappingLocked(entry))
                    return;
            }
            RecordRemovalCounter(cause);
        }
        else
        {
            // The selection can race an explicit removal before this
            // owner reaches the key. Only a current victim is an eviction.
            if (!_entries.IsCurrent(entry))
                return;
            RemoveCurrentEntryLocked(entry, cause);
        }
        if (_weigher is not null)
            RecordCounter(CacheCounterKind.EvictedWeight, entry.ResidentWeight);
    }

    private static bool IsEvictionCause(RemovalCause cause) =>
        cause
            is RemovalCause.Size
                or RemovalCause.Weight
                or RemovalCause.Expired
                or RemovalCause.Collected
                or RemovalCause.MemoryPressure;

    // Untimed caches have no age view and cannot acquire expiration later.
    // Keep custom clock calls observable, including failures during publication.
    private long GetPublicationTimestamp() =>
        !_requiresReadTime && ReferenceEquals(_timeProvider, TimeProvider.System)
            ? 0
            : _timeProvider.GetTimestamp();

    private long ComputeWeight(TKey key, TValue value) => ComputeWeight(key, value, _weigher);

    private static long ComputeWeight(TKey key, TValue value, Func<TKey, TValue, long>? weigher)
    {
        if (weigher is null)
        {
            return 1;
        }

        long weight = weigher(key, value);
        if (weight < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                "A value weight cannot be negative."
            );
        }

        return weight;
    }
}
