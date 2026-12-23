using System.Diagnostics.CodeAnalysis;
using LoadingCache.Diagnostics;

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
    private Mutation EnterPublication(uint hash, out bool force)
    {
        force = false;
        if (HasKeyStripes)
            return EnterKey(hash, 2);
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
            _useConcurrentResidentWrites
            && TryReplaceResidentValueWithoutGate(
                key,
                hash,
                value,
                weight,
                out Entry? replacementPolicyToken
            )
        )
        {
            // This partition has no listeners and publishes only a read observation.
            _policy.OnAccess(replacementPolicyToken!);
            return;
        }
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool replacedResidentValue;
        bool forceWriteMaintenance;
        using (EnterPublication(hash, out forceWriteMaintenance))
        {
            ThrowIfDisposedLocked();
            MarkDictionaryTransformMutation(key, hash);
            RecordBulkMutationLocked(key);
            _entries.TryGetValue(key, hash, out Entry? existing);
            replacedResidentValue = TryReplaceResidentValueLocked(
                existing,
                value,
                weight,
                out replacementPolicyToken
            );
            if (!replacedResidentValue)
                PublishNewEntryLocked(key, hash, value, weight, variableDuration, existing);
        }

        if (replacedResidentValue)
        {
            _policy.OnAccess(replacementPolicyToken!);
        }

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
                RegisterFlightLocked(flight);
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
        if (HasKeyStripes)
            foreach (var stripe in _stripes)
                stripe.Clear();
        _policy.Clear();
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
        if (count != 0)
        {
            if (aggregateRemovals)
                RecordCounter(CacheCounterKind.ClearedRemovals, count);
        }

        // An entry-only writer may have validated the old epoch. Finish
        // the ownership handoff even when a single counter delta suffices.
        if (!aggregateRemovals || _useConcurrentResidentWrites)
        {
            foreach (Entry entry in detached)
            {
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
            _epoch = ++_nextEpoch;
            ClearEntriesLocked();
        }

        RequestExpirationTimer();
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
        Entry entry = CreateEntry(key);
        entry.InitializePolicyHash(hash);
        long timestamp = GetPublicationTimestamp();
        entry.SetPublication(value, _weakValues, weight, timestamp, duration);
        if (_useFixedWriteSnapshots)
            ((TimedEntry)entry).PublishInitialWriteSnapshot(value, timestamp);
        entry.IsReady = true;
        if (HasKeyStripes && ForHash(entry.Hash).Buffered)
            entry.Observed = -1;
        entry.PublicationPending = true;
        if (_useConcurrentResidentWrites && _testHooks?.BeforeEntryPublicationCommit is null)
        {
            // Initial state precedes Insert's release. No expiry or reference
            // metadata can change here. A concurrent replacement either
            // observes the commit or retries under key ownership.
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
            entry.Observed = -1;
        _entries.PublishReady(entry);
        FinalizePublicationLocked(entry);
    }

    private void FinalizePublicationLocked(Entry entry)
    {
        _testHooks?.BeforeEntryPublicationCommit?.Invoke(entry.Sync);
        PublishPolicyWriteLocked(entry, entry.ResidentWeight);
        ScheduleDeadlineLocked(entry);
        Volatile.Write(ref entry.PublicationPending, false);
    }

    private void InstallMappingLocked(Entry? existing, Entry replacement)
    {
        if (existing is null)
            _entries.Insert(replacement);
        else
            RemoveCurrentEntryLocked(existing, RemovalCause.Replaced, replacement: replacement);
    }

    // This partition has no time/reference/listener/ownership or bulk-ledger work. Only
    // this entry is owned while committing; policy transport and counters run after release.
    private bool TryReplaceResidentValueWithoutGate(
        TKey key,
        uint hash,
        TValue value,
        long weight,
        [NotNullWhen(true)] out Entry? policyToken
    )
    {
        policyToken = null;
        if (!_entries.TryGetValue(key, hash, out Entry? entry) || !Volatile.Read(ref entry.IsReady))
        {
            return false;
        }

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
            MarkDictionaryTransformScopeMutation(key);
            ReplaceStrongValueLocked(entry, value);
            policyToken = entry;
        }

        RecordRemovalCounter(RemovalCause.Replaced);
        return true;
    }

    /// <summary>
    /// Replaces a stable, strong resident value in place when no policy metadata needs to be
    /// rebuilt. The entry and policy token remain the authoritative identity; the publication
    /// revision fences operations which captured the previous value version.
    /// </summary>
    private bool TryReplaceResidentValueLocked(
        Entry? entry,
        TValue value,
        long weight,
        [NotNullWhen(true)] out Entry? policyToken
    )
    {
        policyToken = null;
        if (entry is null || _weakKeys || _weakValues || _requiresReadTime)
        {
            return false;
        }

        TValue retiredValue;
        TKey residentKey;
        lock (entry.Sync)
        {
            if (
                !Volatile.Read(ref entry.IsReady)
                || entry.Retired
                || entry.PolicyDetached
                || Volatile.Read(ref entry.PublicationPending)
                || entry.Flight is not null
                || entry.ResidentWeight != weight
                || !entry.TryGetKey(out TKey? liveKey)
                || !entry.TryGetValue(out TValue? liveValue)
            )
            {
                return false;
            }

            residentKey = liveKey!;
            retiredValue = liveValue!;
            ReplaceStrongValueLocked(entry, value);
            policyToken = entry;
        }

        QueueReplacementNotificationLocked(residentKey, retiredValue, weight);
        _onValueRetired?.Invoke(retiredValue);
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
        {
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
    }

    private RemovalNotification<TKey, TValue>? NotifyRemovalLocked(
        Entry entry,
        RemovalCause cause,
        bool collected
    )
    {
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
        Volatile.Write(ref entry.Retired, true);
        if (entry.RefreshFlight is { } refresh)
        {
            Volatile.Write(ref refresh.PublishRevoked, 1);
            entry.RefreshFlight = null;
        }
    }

    private void RemoveCurrentEntryLocked(Flight flight)
    {
        if (
            flight.Epoch == _epoch
            && flight.Mapping is { } current
            && !Volatile.Read(ref current.IsReady)
            && ReferenceEquals(current.Flight, flight)
        )
        {
            RemoveCurrentEntryLocked(current, RemovalCause.Explicit, collected: false);
        }
    }

    private RemovalNotification<TKey, TValue>? RemoveExpiredEntryLocked(Entry entry)
    {
        Flight? refreshFlight = entry.RefreshFlight;
        if (
            !_entries.IsCurrent(entry)
            || !Volatile.Read(ref entry.IsReady)
            || refreshFlight is null
            || !IsCurrentRefreshFlightLocked(entry, refreshFlight)
        )
        {
            return RemoveCurrentEntryLocked(entry, RemovalCause.Expired);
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
        {
            var stripe = ForHash(entry.Hash);
            entry.MarkEvicted();
            if (_batchVictims)
            {
                entry.Next = stripe.Victims;
                stripe.Victims = entry;
                return;
            }
            stripe.Victims = entry;
            RetireVictims(stripe);
        }
        else
            RetireVictim(entry);
    }

    // The policy owner already unlinked these exact entries. The batch is
    // no larger than the changes it replayed, so directory occupancy keeps
    // the bound given by the journals.
    private void RetireVictims(KeyStripe stripe)
    {
        var victims = stripe.Victims;
        stripe.Victims = null;
        if (_testHooks?.BeforeVictimRetirement is { } beforeRetirement)
            for (var entry = victims; entry is not null; entry = (Entry?)entry.Next)
                beforeRetirement(entry.StrongKey);
        int retired = 0;
        lock (stripe)
        {
            while (victims is not null)
            {
                var entry = victims;
                victims = (Entry?)entry.Next;
                entry.Next = null;
                if (_weigher is not null || _observesRemovals)
                    RetireVictim(entry);
                else if (TryRetireVictimLocked(entry))
                    retired++;
            }
        }
        if (retired != 0)
            RecordVictims(retired);
    }

    // Under entry ownership revoke the current mapping and any refresh. A
    // caller may have removed or replaced this victim since its selection.
    private bool TryRetireVictimLocked(Entry entry)
    {
        lock (entry.Sync)
        {
            _testHooks?.BeforeEntryMutationCommit?.Invoke(entry.Sync);
            return TryRetireMappingLocked(entry);
        }
    }

    private void RecordVictims(int count)
    {
        RecordCounter(CacheCounterKind.SizeRemovals, count);
        RecordCounter(CacheCounterKind.Evictions, count);
        RecordCounter(CacheCounterKind.EvictedWeight, count);
    }

    private void RetireVictim(Entry entry)
    {
        RemovalCause cause = _weigher is null ? RemovalCause.Size : RemovalCause.Weight;
        if (_useConcurrentResidentWrites && _testHooks?.BeforeEntryMutationCommit is null)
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
        RecordCounter(CacheCounterKind.Evictions);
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
