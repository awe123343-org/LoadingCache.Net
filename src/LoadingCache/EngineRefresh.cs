using LoadingCache.Diagnostics;
using LoadingCache.Policy;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private bool IsRefreshEligibleLocked(Entry entry, ExpirationSample sample)
    {
        long now = sample.Now;
        long refreshTicks = sample.Limits.Refresh;
        if (
            refreshTicks < 0
            || !Volatile.Read(ref entry.IsReady)
            || entry.RefreshFlight is not null
        )
        {
            return false;
        }

        var timed = (RefreshEntry)entry;
        bool inFailureBackoff =
            timed.HasRefreshFailure
            && _refreshFailureBackoffTicks > 0
            && _timeProvider.GetElapsedTime(timed.RefreshFailureTimestamp, now)
                < TimeSpan.FromTicks(_refreshFailureBackoffTicks);
        if (!inFailureBackoff)
        {
            return _timeProvider.GetElapsedTime(timed.WriteTimestamp, now)
                >= TimeSpan.FromTicks(refreshTicks);
        }

        RecordCounter(CacheCounterKind.RefreshBackoff);
        return false;
    }

    private bool IsCurrentRefreshFlightLocked(Entry entry, Flight flight)
    {
        return IsCurrentRefreshFlightSnapshot(entry, flight)
            && flight.Epoch == _epoch
            && _entries.IsCurrent(entry);
    }

    private static bool IsCurrentRefreshFlightSnapshot(Entry entry, Flight? flight)
    {
        return flight is not null
            && ReferenceEquals(entry.RefreshFlight, flight)
            && Volatile.Read(ref flight.PublishRevoked) == 0;
    }

    private void StartAutomaticRefresh(
        Entry entry,
        Func<TKey, TValue, CancellationToken, Task<TValue>> reloadFactory
    )
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        AsyncFlight? flight = null;
        bool collected = false;
        using (EnterKey(entry.Hash))
        {
            if (_disposed != 0 || !_entries.IsCurrent(entry))
            {
                return;
            }

            lock (entry.Sync)
            {
                if (
                    !IsRefreshEligibleLocked(entry, SampleExpiration())
                    || !TryReserveSingleLoadLocked()
                )
                {
                    RecordCounter(CacheCounterKind.RefreshSkipped);
                    return;
                }

                if (!entry.TryGetValue(out TValue? oldValue))
                {
                    RemoveCurrentEntryLocked(entry, collected: true);
                    collected = true;
                }
                else
                {
                    flight = CreateRefreshFlightLocked(entry, reloadFactory, oldValue);
                }
            }
        }

        evictionScope.Dispatch();
        if (collected)
        {
            return;
        }

        QueueAutomaticRefresh(flight!);
    }

    private void StartAutomaticRefresh(Entry entry, Func<TKey, TValue, TValue> reloadFactory)
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        SyncFlight? flight = null;
        bool collected = false;
        using (EnterKey(entry.Hash))
        {
            if (_disposed != 0 || !_entries.IsCurrent(entry))
            {
                return;
            }

            lock (entry.Sync)
            {
                if (
                    !IsRefreshEligibleLocked(entry, SampleExpiration())
                    || !TryReserveSingleLoadLocked()
                )
                {
                    RecordCounter(CacheCounterKind.RefreshSkipped);
                    return;
                }

                if (!entry.TryGetValue(out TValue? oldValue))
                {
                    RemoveCurrentEntryLocked(entry, collected: true);
                    collected = true;
                }
                else
                {
                    flight = CreateRefreshFlightLocked(entry, reloadFactory, oldValue);
                }
            }
        }

        evictionScope.Dispatch();
        if (collected)
        {
            return;
        }

        QueueSyncFlight(flight!);
    }

    private AsyncReload CreateRefreshFlightLocked(
        Entry entry,
        Func<TKey, TValue, CancellationToken, Task<TValue>> reload,
        TValue previous
    )
    {
        if (!entry.TryGetKey(out TKey? entryKey))
        {
            throw new InvalidOperationException("A refresh entry no longer has a live key.");
        }

        var flight = new AsyncReload(entryKey, _epoch, reload, previous) { IsRefresh = true };
        // A refresh reservation is itself a new publication generation for
        // rollback fencing.  This prevents a late failure from an earlier
        // refresh from restoring over a newer refresh that has already
        // started and then failed without publishing a value.
        InstallRefreshLocked(entry, flight);
        return flight;
    }

    private SyncReload CreateRefreshFlightLocked(
        Entry entry,
        Func<TKey, TValue, TValue> reload,
        TValue previous
    )
    {
        if (!entry.TryGetKey(out TKey? entryKey))
        {
            throw new InvalidOperationException("A refresh entry no longer has a live key.");
        }

        var flight = new SyncReload(entryKey, _epoch, reload, previous) { IsRefresh = true };
        InstallRefreshLocked(entry, flight);
        return flight;
    }

    private void InstallRefreshLocked(Entry entry, Flight flight)
    {
        try
        {
            _testHooks?.BeforeEntryPublicationCommit?.Invoke(entry.Sync);
            RegisterFlightLocked(flight, entry);
        }
        catch
        {
            ReleaseSingleLoadLocked();
            throw;
        }
        entry.PublicationRevision++;
        entry.RefreshFlight = flight;
    }

    private void QueueAutomaticRefresh(AsyncFlight flight)
    {
        if (
            !ThreadPool.UnsafeQueueUserWorkItem(
                static state => state.Owner.StartAsyncFlight(state.Value),
                (Owner: this, Value: flight),
                preferLocal: true
            )
        )
        {
            RejectUnstartedFlight(
                flight,
                new InvalidOperationException("The refresh scheduler rejected work.")
            );
        }
    }

    internal ValueTask<TValue> RefreshAsync(
        TKey key,
        Func<TKey, CancellationToken, Task<TValue>> loadFactory,
        Func<TKey, TValue, CancellationToken, Task<TValue>> reloadFactory,
        CancellationToken cancellationToken = default
    )
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ArgumentNullException.ThrowIfNull(loadFactory);
        ArgumentNullException.ThrowIfNull(reloadFactory);
        ThrowIfDisposed();
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<TValue>(cancellationToken);
        }
        if (LoadChain.Contains(key))
        {
            return ValueTask.FromException<TValue>(
                new LoadingCacheReentrancyException(
                    "A refresh delegate attempted to await an equivalent key in its own logical load chain."
                )
            );
        }

        AsyncFlight? flight = null;
        bool start = false;
        bool cold = false;
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        uint hash = _entries.Hash(key);
        using (EnterKey(hash))
        {
            ThrowIfDisposedLocked();
            if (_entries.TryGetValue(key, hash, out Entry? current))
            {
                if (!Volatile.Read(ref current.IsReady))
                {
                    flight = (AsyncFlight)JoinPendingLocked(current);
                    RecordMiss();
                    RecordCoalescedWaiter();
                }
                else if (current.RefreshFlight is AsyncFlight existing)
                {
                    flight = existing;
                    RecordMiss();
                    RecordCoalescedWaiter();
                }
                else
                {
                    if (!TryReserveSingleLoadLocked())
                    {
                        RecordCounter(CacheCounterKind.LoadRejections);
                        throw new CacheLoadRejectedException();
                    }

                    lock (current.Sync)
                    {
                        if (!current.TryGetValue(out TValue? oldValue))
                        {
                            RemoveCurrentEntryLocked(current, collected: true);
                            cold = true;
                        }
                        else
                        {
                            flight = CreateRefreshFlightLocked(current, reloadFactory, oldValue);
                            start = true;
                        }
                    }
                }
            }
            else
            {
                cold = true;
            }
        }

        evictionScope.Dispatch();
        if (cold)
        {
            return GetAsync(key, loadFactory, reloadFactory, cancellationToken);
        }

        AsyncFlight sharedFlight = flight
            ?? throw new InvalidOperationException("The refresh flight was not installed.");
        if (start)
        {
            StartAsyncFlight(sharedFlight);
        }

        if (Volatile.Read(ref sharedFlight.Started) == 0)
        {
            StartAsyncFlight(sharedFlight);
        }

        return WaitForFlight(sharedFlight, key, cancellationToken);
    }

    internal Task<TValue> RefreshSyncAsync(
        TKey key,
        Func<TKey, TValue> loadFactory,
        Func<TKey, TValue, TValue> reloadFactory,
        CancellationToken cancellationToken = default
    )
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ArgumentNullException.ThrowIfNull(loadFactory);
        ArgumentNullException.ThrowIfNull(reloadFactory);
        ThrowIfDisposed();
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<TValue>(cancellationToken);
        }
        if (LoadChain.Contains(key))
        {
            return Task.FromException<TValue>(
                new LoadingCacheReentrancyException(
                    "A refresh delegate attempted to await an equivalent key in its own logical load chain."
                )
            );
        }

        try
        {
            return RefreshSyncCoreAsync(key, loadFactory, reloadFactory, cancellationToken);
        }
        catch (Exception exception)
        {
            return Task.FromException<TValue>(exception);
        }
    }

    private Task<TValue> RefreshSyncCoreAsync(
        TKey key,
        Func<TKey, TValue> loadFactory,
        Func<TKey, TValue, TValue> reloadFactory,
        CancellationToken cancellationToken
    )
    {
        SyncFlight flight = null!;
        bool start = false;
        bool cold = false;
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        uint hash = _entries.Hash(key);
        using (EnterKey(hash))
        {
            ThrowIfDisposedLocked();
            if (_entries.TryGetValue(key, hash, out Entry? current))
            {
                if (!Volatile.Read(ref current.IsReady))
                {
                    flight = (SyncFlight)JoinPendingLocked(current);
                    RecordMiss();
                    RecordCoalescedWaiter();
                }
                else if (current.RefreshFlight is SyncFlight existing)
                {
                    flight = existing;
                    RecordMiss();
                    RecordCoalescedWaiter();
                }
                else
                {
                    if (!TryReserveSingleLoadLocked())
                    {
                        RecordCounter(CacheCounterKind.LoadRejections);
                        throw new CacheLoadRejectedException();
                    }

                    lock (current.Sync)
                    {
                        if (!current.TryGetValue(out TValue? oldValue))
                        {
                            RemoveCurrentEntryLocked(current, collected: true);
                            cold = true;
                        }
                        else
                        {
                            flight = CreateRefreshFlightLocked(current, reloadFactory, oldValue);
                            start = true;
                        }
                    }
                }
            }
            else
            {
                if (!TryReserveSingleLoadLocked())
                {
                    RecordCounter(CacheCounterKind.LoadRejections);
                    throw new CacheLoadRejectedException();
                }

                flight = new SyncFlight(key, _epoch, loadFactory);
                Entry entry = CreateLoadingEntry(key, flight);
                entry.InitializePolicyHash(hash);
                _entries.Insert(entry);
                RegisterFlightLocked(flight, entry);
                start = true;
            }
        }

        evictionScope.Dispatch();
        if (cold)
        {
            return Task.FromResult(GetOrAdd(key, loadFactory, cancellationToken));
        }

        if (start || Volatile.Read(ref flight.Started) == 0)
        {
            QueueSyncFlight(flight);
        }

        return WaitForSyncFlight(flight, cancellationToken);
    }

    private void QueueSyncFlight(SyncFlight flight)
    {
        if (Interlocked.CompareExchange(ref flight.StartRequested, 1, 0) != 0)
        {
            return;
        }

        if (
            !ThreadPool.UnsafeQueueUserWorkItem(
                static state => state.Owner.StartSyncFlight(state.Value),
                (Owner: this, Value: flight),
                preferLocal: true
            )
        )
        {
            RejectUnstartedFlight(
                flight,
                new InvalidOperationException("The sync load scheduler rejected work.")
            );
        }
    }

    // A read or policy operation can replace the duration while the loader
    // or update callback is running. The refresh reservation owns the value,
    // but changing that duration does not require a new reservation.
    private TimeSpan PrepareRefreshDuration(Flight flight, TValue value, out long revision)
    {
        revision = 0;
        if (_expiry is null)
            return TimeSpan.MaxValue;

        TimeSpan remaining;
        using (EnterFlight(flight))
        {
            if (
                _disposed != 0
                || MappingLocked(flight) is not { } entry
                || !IsCurrentRefreshFlightLocked(entry, flight)
            )
                return TimeSpan.MaxValue;
            lock (entry.Sync)
            {
                revision = entry.DeadlineRevision;
                remaining = GetRemainingDuration(
                    entry,
                    _timeProvider.GetTimestamp(),
                    ExpirationKind.Variable
                );
            }
        }
        return ComputeUpdateDuration(flight.Key, value, remaining);
    }

    private void CompleteRefreshSuccess(Flight flight, TValue value)
    {
        if (
            Volatile.Read(ref flight.TerminalClaimed) != 0
            && Volatile.Read(ref flight.PublishRevoked) != 0
        )
        {
            RetireFlight(flight, underlyingCompleted: true);
            return;
        }

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool claimed = false;
        bool published = false;
        Entry? publishedEntry = null;
        RefreshPublicationSnapshot previousSnapshot = default;
        bool previousSnapshotCaptured = false;
        long publishedRevision = 0;
        try
        {
            long weight = ComputeWeight(flight.Key, value);
            for (int attempt = 0; ; ++attempt)
            {
                CheckExpiryAttempt(attempt);
                TimeSpan variableDuration = PrepareRefreshDuration(
                    flight,
                    value,
                    out long revision
                );
                using (EnterFlight(flight, 1))
                {
                    // A refresh forces deadline edits through the same key.
                    // Validate before claiming terminal ownership so a timeout
                    // or shutdown can still win during the next callback.
                    if (
                        _expiry is not null
                        && _disposed == 0
                        && MappingLocked(flight) is { } current
                        && IsCurrentRefreshFlightLocked(current, flight)
                        && current.DeadlineRevision != revision
                    )
                        continue;
                    claimed = Interlocked.CompareExchange(ref flight.TerminalClaimed, 1, 0) == 0;
                    if (claimed)
                    {
                        Entry? entry = MappingLocked(flight);
                        if (
                            _disposed == 0
                            && entry is not null
                            && IsCurrentRefreshFlightLocked(entry, flight)
                        )
                        {
                            // Capture the identity before any timestamp or
                            // callback can fail.  A claimed refresh failure must
                            // either restore this exact snapshot or clear only
                            // this flight's ownership.
                            publishedEntry = entry;
                            long timestamp = _timeProvider.GetTimestamp();
                            lock (entry.Sync)
                            {
                                if (IsCurrentRefreshFlightSnapshot(entry, flight))
                                {
                                    previousSnapshot = new RefreshPublicationSnapshot(entry);
                                    previousSnapshotCaptured = true;
                                    entry.PublicationPending = true;
                                    if (_useFixedWriteSnapshots)
                                    {
                                        ((TimedEntry)entry).PrepareWriteSnapshotUpdate();
                                    }
                                    entry.SharedTask = null;
                                    entry.SetPublication(
                                        value,
                                        _weakValues,
                                        weight,
                                        timestamp,
                                        variableDuration
                                    );
                                    publishedRevision = entry.PublicationRevision;
                                    _entries.SetPolicyDetached(entry, false);
                                    // The old task belonged to the previous value. As
                                    // for a Put, the first task reader installs a new
                                    // stable snapshot under this same entry lock.
                                    entry.RefreshFlight = null;
                                    InvokeHook(_testHooks?.BeforeRefreshSnapshotPublished);
                                    if (_useFixedWriteSnapshots)
                                    {
                                        ((TimedEntry)entry).PublishWriteSnapshot(value, timestamp);
                                    }
                                    published = true;
                                }

                                if (published)
                                {
                                    _testHooks?.BeforeEntryPublicationCommit?.Invoke(entry.Sync);
                                    if (RefreshChangesPolicy)
                                        PublishPolicyWriteLocked(entry, entry.ResidentWeight);
                                    ScheduleDeadlineLocked(entry);
                                    entry.PublicationPending = false;
                                }
                            }
                        }
                    }
                }
                break;
            }

            if (!claimed)
            {
                evictionScope.Dispatch();
                RetireFlight(flight, underlyingCompleted: true);
                return;
            }

            evictionScope.Dispatch();

            // A refresh may publish a shorter expiration than the previous
            // value.  Arm the single cache timer after publication, outside
            // the gate.  If arming fails, the claimed-failure path restores
            // the previous snapshot and its deadline before completing the
            // shared promise.
            if (published)
            {
                // This readonly, init-only hook deliberately runs after releasing the publication lock.
                // ReSharper disable once InconsistentlySynchronizedField
                InvokeHook(_testHooks?.AfterRefreshPublished);
            }
            RequestExpirationTimer(committingFlight: true);

            if (published && publishedEntry is not null && previousSnapshotCaptured)
            {
                using (EnterFlight(flight))
                {
                    QueueReplacementNotificationLocked(flight, previousSnapshot);
                }
            }

            if (RecordFlightResult(flight, CacheCounterKind.RefreshSuccesses))
            {
                RecordCounter(CacheCounterKind.LoadSuccesses);
            }

            CompletePromise(flight, value);
        }
        catch (Exception exception)
        {
            evictionScope.Dispatch();
            if (claimed)
            {
                CompleteClaimedRefreshFailure(
                    flight,
                    exception,
                    publishedEntry,
                    previousSnapshot,
                    previousSnapshotCaptured,
                    publishedRevision
                );
            }
            else
            {
                CompleteRefreshFailure(flight, exception);
            }
        }
    }

    private void CompleteClaimedRefreshFailure(
        Flight flight,
        Exception exception,
        Entry? publishedEntry = null,
        RefreshPublicationSnapshot previousSnapshot = default,
        bool previousSnapshotCaptured = false,
        long publishedRevision = 0
    )
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool requestTimer = false;
        using (EnterFlight(flight, 2))
        {
            Entry? entry = publishedEntry ?? MappingLocked(flight);
            if (entry is not null && entry.Epoch == _epoch && _entries.IsCurrent(entry))
            {
                bool restored = false;
                lock (entry.Sync)
                {
                    if (
                        previousSnapshotCaptured
                        && entry.PublicationRevision == publishedRevision
                        && entry.RefreshFlight is null
                    )
                    {
                        entry.PublicationPending = true;
                        previousSnapshot.Restore(
                            entry,
                            _useFixedWriteSnapshots,
                            _testHooks?.BeforeRefreshSnapshotRestored
                        );
                        _entries.SetPolicyDetached(entry, previousSnapshot.PolicyDetached);
                        restored = true;
                    }
                    else if (ReferenceEquals(entry.RefreshFlight, flight))
                    {
                        // The failure happened before the new value was
                        // mutated.  Clear only the exact refresh owner and
                        // leave the previous value and hard expiration intact.
                        entry.RefreshFlight = null;
                        try
                        {
                            entry.RecordRefreshFailure(_timeProvider.GetTimestamp());
                        }
                        catch
                        {
                            // A failing time provider must not strand the
                            // claimed flight.  The value remains governed by
                            // its original expiration timestamps.
                            if (entry is RefreshEntry timed)
                                timed.HasRefreshFailure = false;
                        }
                    }

                    if (restored)
                    {
                        _testHooks?.BeforeEntryPublicationCommit?.Invoke(entry.Sync);
                        bool policyRestored =
                            !RefreshChangesPolicy
                            || RestoreRefreshPolicyLocked(entry, previousSnapshot);
                        if (!policyRestored)
                        {
                            // A policy exception must not leave a resident value
                            // with an untracked node. Remove this exact entry;
                            // the shared promise is completed below regardless of
                            // any infrastructure exception.
                            try
                            {
                                RemoveCurrentEntryLocked(entry);
                            }
                            catch
                            {
                                RetireExpirationNodeLocked(entry);
                                if (_entries.TryExchangeExact(entry, null))
                                {
                                    RecordDictionaryMutationLocked(entry.Hash);
                                }

                                entry.MarkRetired();
                                entry.RefreshFlight = null;
                            }
                        }
                        try
                        {
                            bool expired = IsExpiredForRemovalLocked(entry);

                            if (!expired && policyRestored)
                                ReattachPolicyLocked(entry);
                            if (expired)
                            {
                                RemoveExpiredEntryLocked(entry);
                            }
                            else if (policyRestored && _hasExpiration && _entries.IsCurrent(entry))
                            {
                                ScheduleDeadlineLocked(entry);
                                requestTimer = true;
                            }
                            if (policyRestored)
                            {
                                entry.PublicationPending = false;
                            }
                        }
                        catch
                        {
                            // Freshness is rechecked by the next lookup. Do not
                            // let a secondary clock failure strand the promise.
                        }
                    }
                }
            }
        }

        evictionScope.Dispatch();
        if (requestTimer)
            RearmAfterRefreshFailure();

        if (RecordFlightResult(flight, CacheCounterKind.RefreshFailures))
        {
            RecordCounter(
                exception is OperationCanceledException
                    ? CacheCounterKind.LoadCancellations
                    : CacheCounterKind.LoadFailures
            );
        }

        CompletePromise(flight, default!, exception, exception is OperationCanceledException);
    }

    // An untimed, unit-weight refresh changes only the value. With key
    // stripes its earlier admission already follows the same identity.
    private bool RefreshChangesPolicy =>
        !HasKeyStripes || _requiresReadTime || _weigher is not null;

    // The refresh kept an expired entry in the directory but not in the policy.
    // A longer duration can revive the old value before that refresh fails.
    private bool ReattachPolicyLocked(Entry entry)
    {
        if (!entry.PolicyDetached)
            return false;
        _entries.SetPolicyDetached(entry, false);
        PublishPolicyWriteLocked(entry, entry.ResidentWeight);
        ScheduleDeadlineLocked(entry);
        return true;
    }

    private void RearmAfterRefreshFailure()
    {
        try
        {
            RequestExpirationTimer();
        }
        catch
        {
            // The original failure is the shared terminal result. A
            // secondary timer-arm failure must not strand the promise.
        }
    }

    private bool RestoreRefreshPolicyLocked(
        Entry entry,
        RefreshPublicationSnapshot previousSnapshot
    )
    {
        try
        {
            if (HasKeyStripes)
            {
                CommitPolicyChange(entry, entry.PolicyDetached);
                return true;
            }

            // OnPublish may have updated an existing node or admitted a node
            // that was detached while the value was hard-expired.  Reconcile
            // the exact token before exposing the restored snapshot.
            RemovePolicyWriteLocked(entry);
            if (!previousSnapshot.PolicyDetached)
            {
                PublishPolicyWriteLocked(entry, previousSnapshot.Weight);
            }

            return true;
        }
        catch
        {
            try
            {
                RemovePolicyWriteLocked(entry);
            }
            catch
            {
                // The exact entry is removed by the caller if this cleanup
                // path also fails; never leave a resident ghost relying on a
                // future policy rebuild.
            }

            return false;
        }
    }

    private void CompleteRefreshFailure(Flight flight, Exception exception)
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool claimed;
        bool removeExpired = false;
        bool reattached = false;
        using (EnterFlight(flight, 1))
        {
            claimed = Interlocked.CompareExchange(ref flight.TerminalClaimed, 1, 0) == 0;
            if (claimed)
            {
                Entry? entry = MappingLocked(flight);
                if (entry is not null && IsCurrentRefreshFlightLocked(entry, flight))
                {
                    lock (entry.Sync)
                    {
                        if (IsCurrentRefreshFlightSnapshot(entry, flight))
                        {
                            entry.RefreshFlight = null;
                            entry.RecordRefreshFailure(_timeProvider.GetTimestamp());
                            removeExpired = IsExpiredForRemovalLocked(entry);
                            if (removeExpired)
                                RemoveExpiredEntryLocked(entry);
                        }
                    }

                    if (!removeExpired)
                        reattached = ReattachPolicyLocked(entry);
                }
            }
        }

        evictionScope.Dispatch();
        if (reattached)
            RearmAfterRefreshFailure();
        if (!claimed)
        {
            RetireFlight(flight, underlyingCompleted: true);
            return;
        }

        if (RecordFlightResult(flight, CacheCounterKind.RefreshFailures))
        {
            RecordCounter(
                exception is OperationCanceledException
                    ? CacheCounterKind.LoadCancellations
                    : CacheCounterKind.LoadFailures
            );
        }

        CompletePromise(flight, default!, exception, exception is OperationCanceledException);
    }

    private readonly struct RefreshPublicationSnapshot
    {
        internal RefreshPublicationSnapshot(Entry entry)
        {
            if (!entry.TryGetValue(out TValue? liveValue))
            {
                throw new InvalidOperationException("A refresh snapshot lost its live value.");
            }

            Value = liveValue!;
            _weakValue = entry.WeakValue.IsWeak;
            Weight = entry.ResidentWeight;
            _sharedTask = entry.SharedTask;
            PolicyDetached = entry.PolicyDetached;
            if (entry is TimedEntry timed)
            {
                _writeTimestamp = timed.WriteTimestamp;
                _accessTimestamp = timed.AccessTimestamp;
                if (timed is VariableOrRefreshEntry variable)
                    _variableDuration = variable.VariableDuration;
                if (timed is RefreshEntry extended)
                {
                    _refreshFailureTimestamp = extended.RefreshFailureTimestamp;
                    _hasRefreshFailure = extended.HasRefreshFailure;
                }
            }
        }

        internal TValue Value { get; }
        private readonly bool _weakValue;
        internal readonly long Weight;
        private readonly long _writeTimestamp;
        private readonly long _accessTimestamp;
        private readonly TimeSpan _variableDuration;
        private readonly Task<TValue>? _sharedTask;
        internal readonly bool PolicyDetached;
        private readonly long _refreshFailureTimestamp;
        private readonly bool _hasRefreshFailure;

        internal void Restore(Entry entry, bool protectReaders, Action? beforeSnapshotRestored)
        {
            var timed = entry as TimedEntry;
            if (protectReaders)
                timed!.PrepareWriteSnapshotUpdate();
            entry.SharedTask = null;
            long previous = entry.BeginPublication();
            entry.SetValue(Value, _weakValue);
            InvokeHook(beforeSnapshotRestored);
            entry.ResidentWeight = Weight;
            // A reader of the failed value may still be computing outside
            // our locks. Rollback advances both applicable revisions.
            Volatile.Write(ref entry.PublicationRevision, entry.PublicationRevision + 1);
            if (timed is not null)
            {
                Volatile.Write(ref timed.WriteTimestamp, _writeTimestamp);
                Volatile.Write(ref timed.AccessTimestamp, _accessTimestamp);
                if (timed is VariableOrRefreshEntry variable)
                    variable.VariableDuration = _variableDuration;
                Volatile.Write(ref timed.DeadlineVersion, unchecked(previous + 1));
                if (timed is RefreshEntry extended)
                {
                    extended.RefreshFailureTimestamp = _refreshFailureTimestamp;
                    extended.HasRefreshFailure = _hasRefreshFailure;
                }
            }
            // A refresh can snapshot a cold completion while that cold flight
            // is concurrently claimed-failed.  Its task may still be pending
            // when this rollback runs, so checking IsFaulted is too late.  A
            // claimed-failure rollback may therefore expose the retained
            // value through a completed snapshot unless the old promise has
            // already completed successfully.  Normal successful publication
            // keeps the original shared-task identity.
            entry.SharedTask =
                _weakValue ? null
                : _sharedTask is { IsCompletedSuccessfully: true } ? _sharedTask
                : Task.FromResult(Value);
            entry.RefreshFlight = null;
            if (protectReaders)
                timed!.PublishWriteSnapshot(Value, _writeTimestamp);
        }
    }

    // The reservation owns the old value even if a later write replaces
    // the mapping before the worker starts. Ordinary loads need no such field.
    private sealed class AsyncReload(
        TKey key,
        PolicyOwner epoch,
        Func<TKey, TValue, CancellationToken, Task<TValue>> reload,
        TValue previous
    ) : AsyncFlight(key, epoch, null)
    {
        internal override Task<TValue> Load(CancellationToken token)
        {
            var invoke = reload;
            var value = previous;
            reload = null!;
            previous = default!;
            return invoke(Key, value, token);
        }
    }

    private sealed class SyncReload(
        TKey key,
        PolicyOwner epoch,
        Func<TKey, TValue, TValue> reload,
        TValue previous
    ) : SyncFlight(key, epoch, null)
    {
        internal override TValue Load() => reload(Key, previous);
    }
}
