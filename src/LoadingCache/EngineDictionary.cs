using System.Diagnostics.CodeAnalysis;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    internal bool DictionaryTryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        return TryGet(key, out value);
    }

    internal KeyValuePair<TKey, TValue>[] DictionarySnapshot()
    {
        ThrowIfDisposed();
        using (EnterExclusive())
        {
            ThrowIfDisposedLocked();
            if (_useAtomicResidentReads && ReferenceEquals(_timeProvider, TimeProvider.System))
                return _entries.SnapshotAtomicResidents(_epoch);

            var durations = Volatile.Read(ref _durations);
            var entries = _entries.Snapshot();
            var snapshot = new List<KeyValuePair<TKey, TValue>>(entries.Length);
            foreach (Entry entry in entries)
            {
                lock (entry.Sync)
                {
                    if (
                        entry.Epoch == _epoch
                        && Volatile.Read(ref entry.IsReady)
                        && !IsExpired(entry, _timeProvider.GetTimestamp(), durations)
                        && entry.TryGetKey(out TKey? key)
                        && entry.TryGetValue(out TValue? value)
                    )
                    {
                        snapshot.Add(new KeyValuePair<TKey, TValue>(key, value));
                    }
                }
            }

            return [.. snapshot];
        }
    }

    internal int DictionaryCount()
    {
        ThrowIfDisposed();
        using (EnterExclusive())
        {
            ThrowIfDisposedLocked();
            if (!_weakKeys && !_weakValues)
            {
                if (!_hasExpiration)
                    return _entries.ResidentCount;

                // A published refresh can still roll back its timestamps until
                // the flight retires. Pending and detached mappings also need
                // the exact per-entry checks below.
                if (
                    _expiry is null
                    && (
                        ReferenceEquals(_timeProvider, TimeProvider.System)
                        || _testHooks?.MonotonicCountClock == true
                    )
                    && ReservationCountLocked == 0
                    && _entries.Count == _entries.ResidentCount
                )
                    return CountFixedResidentsLocked();
            }

            var durations = Volatile.Read(ref _durations);
            int count = 0;
            foreach (Entry entry in _entries.Snapshot())
            {
                lock (entry.Sync)
                {
                    if (
                        entry.Epoch == _epoch
                        && Volatile.Read(ref entry.IsReady)
                        && !IsExpired(entry, _timeProvider.GetTimestamp(), durations)
                        && entry.TryGetKey(out _)
                        && entry.TryGetValue(out _)
                    )
                        count++;
                }
            }

            return count;
        }
    }

    // Lower bounds under the engine gate. Later publications start no earlier
    // than this scan. Removals and forward-only touches can only raise a minimum.
    // Test the current durations every time, including after a policy change.
    private long _oldestDictionaryWrite;
    private long _oldestDictionaryAccess;

    private int CountFixedResidentsLocked()
    {
        var durations = Volatile.Read(ref _durations);
        long now = _timeProvider.GetTimestamp();
        if (!IsFixedExpired(_oldestDictionaryWrite, _oldestDictionaryAccess, now, durations))
            return _entries.ResidentCount;

        int count = 0;
        long oldestWrite = now;
        long oldestAccess = now;
        foreach (Entry entry in _entries.Entries)
        {
            var timed = (TimedEntry)entry;
            long write = timed.WriteTimestamp;
            long access = Volatile.Read(ref timed.AccessTimestamp);
            if (!IsFixedExpired(write, access, now, durations))
                count++;

            // Include physically retained expired entries. An extension of
            // the duration can make them visible to the dictionary again.
            if (unchecked(write - oldestWrite) < 0)
                oldestWrite = write;
            if (unchecked(access - oldestAccess) < 0)
                oldestAccess = access;
        }
        _oldestDictionaryWrite = oldestWrite;
        _oldestDictionaryAccess = oldestAccess;
        return count;
    }

    internal void DictionarySet(TKey key, TValue value)
    {
        Put(key, value);
    }

    internal bool DictionaryTryAdd(TKey key, TValue value)
    {
        ValidateDictionaryArguments(key, value);
        ThrowIfDisposed();
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        uint hash = _entries.Hash(key);
        using (EnterKey(hash, 1))
        {
            ThrowIfDisposedLocked();
            if (!IsVacantLocked(key, hash))
                return false;
        }

        long weight = ComputeWeight(key, value);
        TimeSpan duration = ComputeCreateDuration(key, value);
        using (EnterKey(hash, 2))
        {
            ThrowIfDisposedLocked();
            if (!IsVacantLocked(key, hash))
                return false;
            PublishDictionaryEntryLocked(key, hash, value, weight, duration, null);
        }
        evictionScope.Dispatch();
        RequestExpirationTimer();
        return true;
    }

    // A pending load and an active refresh both exclude TryAdd. The
    // weigher and expiry callback run between two checks of this key.
    private bool IsVacantLocked(TKey key, uint hash)
    {
        if (!_entries.TryGetValue(key, hash, out Entry? current))
            return true;
        lock (current.Sync)
        {
            if (!current.IsReady)
                return false;
            bool collected =
                (_weakKeys && !current.TryGetKey(out _))
                || (_weakValues && !current.TryGetValue(out _));
            if (
                !collected
                && (
                    (
                        current.RefreshFlight is { } refresh
                        && IsCurrentRefreshFlightLocked(current, refresh)
                    ) || !IsExpiredForRemovalLocked(current, _timeProvider.GetTimestamp())
                )
            )
                return false;
            RemoveCurrentEntryLocked(
                current,
                collected ? RemovalCause.Collected : RemovalCause.Expired
            );
            return true;
        }
    }

    internal bool DictionaryTryUpdate(TKey key, TValue value, TValue comparisonValue)
    {
        ValidateDictionaryArguments(key, value);
        ArgumentNullException.ThrowIfNull(comparisonValue);

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        MutationSnapshot snapshot = CaptureMutationSnapshot(key);
        if (
            snapshot.State != DictionaryTransformState.Present
            || !DictionaryValuesEqual(snapshot.Value!, comparisonValue)
        )
            return false;

        long weight = ComputeWeight(key, value);
        TimeSpan duration = ComputeUpdateDuration(key, value, snapshot.Duration);
        return TryApplyMutation(key, snapshot, CacheMutation.Set(value), weight, duration);
    }

    internal bool DictionaryTryRemove(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ThrowIfDisposed();
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();

        uint hash = _entries.Hash(key);
        try
        {
            using (EnterKey(hash, 1))
            {
                ThrowIfDisposedLocked();
                MarkDictionaryTransformMutation(key, hash);
                RecordBulkMutationLocked(key);
                if (
                    !_entries.TryGetValue(key, hash, out Entry? current)
                    || !Volatile.Read(ref current.IsReady)
                )
                {
                    value = default;
                    return false;
                }

                lock (current.Sync)
                {
                    if (
                        !Volatile.Read(ref current.IsReady)
                        || IsExpired(current, _timeProvider.GetTimestamp())
                    )
                    {
                        value = default;
                        return false;
                    }

                    if (!current.TryGetValue(out value))
                    {
                        RemoveCurrentEntryLocked(current, collected: true);
                        value = default;
                        return false;
                    }
                    _testHooks?.BeforeEntryMutationCommit?.Invoke(current.Sync);
                    RemoveCurrentEntryLocked(current);
                }
            }

            RequestExpirationTimer();
            return true;
        }
        finally
        {
            evictionScope.Dispatch();
        }
    }

    internal bool DictionaryTryRemove(TKey key, TValue comparisonValue)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (comparisonValue is null)
        {
            throw new ArgumentNullException(nameof(comparisonValue));
        }

        ThrowIfDisposed();
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();

        uint hash = _entries.Hash(key);
        try
        {
            Entry? expectedEntry;
            long expectedRevision;
            TValue expectedValue;
            using (EnterKey(hash, 1))
            {
                ThrowIfDisposedLocked();
                MarkDictionaryTransformMutation(key, hash);
                RecordBulkMutationLocked(key);
                if (
                    !_entries.TryGetValue(key, hash, out expectedEntry)
                    || !Volatile.Read(ref expectedEntry.IsReady)
                )
                {
                    return false;
                }

                lock (expectedEntry.Sync)
                {
                    if (!Volatile.Read(ref expectedEntry.IsReady))
                    {
                        return false;
                    }

                    bool expired = IsExpiredForRemovalLocked(
                        expectedEntry,
                        _timeProvider.GetTimestamp()
                    );
                    if (expired)
                    {
                        if (
                            expectedEntry.RefreshFlight is null
                            || !IsCurrentRefreshFlightLocked(
                                expectedEntry,
                                expectedEntry.RefreshFlight
                            )
                        )
                        {
                            RemoveCurrentEntryLocked(expectedEntry, RemovalCause.Expired);
                        }

                        return false;
                    }

                    expectedRevision = expectedEntry.PublicationRevision;
                    if (!expectedEntry.TryGetValue(out TValue? liveValue))
                    {
                        RemoveCurrentEntryLocked(expectedEntry, collected: true);
                        return false;
                    }
                    expectedValue = liveValue!;
                }
            }

            if (!DictionaryValuesEqual(expectedValue, comparisonValue))
            {
                return false;
            }

            using (EnterKey(hash, 1))
            {
                ThrowIfDisposedLocked();
                if (
                    !_entries.TryGetValue(key, hash, out Entry? current)
                    || !ReferenceEquals(current, expectedEntry)
                )
                {
                    return false;
                }

                lock (current.Sync)
                {
                    if (
                        current.Epoch != _epoch
                        || current.PublicationRevision != expectedRevision
                        || !Volatile.Read(ref current.IsReady)
                        || IsExpired(current, _timeProvider.GetTimestamp())
                    )
                    {
                        return false;
                    }
                    _testHooks?.BeforeEntryMutationCommit?.Invoke(current.Sync);
                    RemoveCurrentEntryLocked(current);
                }
            }
            RequestExpirationTimer();
            return true;
        }
        finally
        {
            evictionScope.Dispatch();
        }
    }

    internal bool DictionaryContains(TKey key, TValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        return DictionaryTryGet(key, out TValue? current) && DictionaryValuesEqual(current, value);
    }

    internal TValue DictionaryGetOrAdd(TKey key, Func<TKey, TValue> valueFactory)
    {
        return GetOrAdd(key, valueFactory);
    }

    private bool DictionaryValuesEqual(TValue left, TValue right) =>
        _weakValues
            ? ReferenceEquals(left, right)
            : EqualityComparer<TValue>.Default.Equals(left, right);

    private void PublishDictionaryEntryLocked(
        TKey key,
        uint hash,
        TValue value,
        long weight,
        TimeSpan variableDuration,
        Entry? existing
    )
    {
        MarkDictionaryTransformMutation(key, hash);
        RecordBulkMutationLocked(key);
        PublishNewEntryLocked(key, hash, value, weight, variableDuration, existing);
    }

    private static void ValidateDictionaryArguments(TKey key, TValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
    }
}
