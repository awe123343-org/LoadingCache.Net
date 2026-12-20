using LoadingCache.Diagnostics;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // A single-key reservation occupies one load and one pending key.
    // Only a finite configured limit needs a cache-wide atomic claim.
    // Promotion from a private placeholder to a shared Flight simply
    // transfers the claim. Removal and Clear never return it.
    private readonly int _singleLoadLimit;
    private int _claimedLoads;

    private bool TryReserveSingleLoadLocked()
    {
        if (!HasKeyStripes)
            return CanReserveFlightsLocked(1);
        if (_singleLoadLimit == int.MaxValue)
            return true;
        int used = Volatile.Read(ref _claimedLoads);
        while (used < _singleLoadLimit)
        {
            int observed = Interlocked.CompareExchange(ref _claimedLoads, used + 1, used);
            if (observed == used)
                return true;
            used = observed;
        }
        return false;
    }

    private void ReleaseSingleLoadLocked()
    {
        if (_singleLoadLimit != int.MaxValue)
            Interlocked.Decrement(ref _claimedLoads);
    }

    private int ReservationCountLocked
    {
        get
        {
            int result = 0;
            foreach (var stripe in _stripes)
                result += stripe.Active.Count + stripe.Reserved;
            return result;
        }
    }

    private void RegisterFlightLocked(Flight flight)
    {
        flight.RegistryHash = flight.Mapping?.Hash ?? 0;
        var active = ForHash(flight.RegistryHash).Active;
        flight.RegistryIndex = active.Count;
        active.Add(flight);
    }

    private void InvokeInstallationHook(
        Flight? flight,
        Action afterInstall,
        Entry? installed = null
    )
    {
        try
        {
            afterInstall();
        }
        catch (Exception exception)
        {
            // Only an unstarted reservation belongs to the installer. A
            // helper may already be running a backend that still needs it.
            if (installed is not null)
            {
                using (EnterKey(installed.Hash))
                    flight = ShareInstallationLocked(installed);
            }
            RejectUnstartedFlight(flight!, exception);
        }
    }

    private void RejectUnstartedFlight(Flight flight, Exception exception)
    {
        if (Interlocked.CompareExchange(ref flight.Started, 1, 0) == 0)
            CompleteFailure(flight, exception);
    }

    // Start is independent of installation. A helper can win this CAS if
    // the installer is paused. The loader runs outside all locks.
    private bool TryStartFlight(Flight flight, out CancellationToken token)
    {
        token = default;
        if (Interlocked.CompareExchange(ref flight.Started, 1, 0) != 0)
            return false;

        bool disposed;
        using (EnterFlight(flight))
        {
            disposed = _disposed != 0;
            if (!disposed)
            {
                flight.Executing = true;
                ForHash(flight.RegistryHash).Running++;
                token = _shutdownCts.Token;
            }
        }

        if (disposed)
        {
            if (!CompleteBulkDisposed(flight))
                flight.SetDisposed();
            RetireFlight(flight, underlyingCompleted: true);
            return false;
        }

        if (_loadTimeoutTicks >= 0 && !PrepareDeadline(flight, ref token))
            return false;
        if (Volatile.Read(ref flight.TerminalClaimed) == 0)
            return true;

        // A custom timer can fire synchronously before invocation.
        RetireFlight(flight, underlyingCompleted: true);
        return false;
    }

    private void StartAsyncFlight(AsyncFlight flight)
    {
        if (!TryStartFlight(flight, out CancellationToken loadCancellationToken))
            return;

        Task<TValue>? load = flight.SuppliedTask;
        if (load is null)
        {
            try
            {
                RecordFlightStarted(flight);
                load = flight is BulkAsyncFlight bulk
                    ? InvokeAsyncBulk(bulk, loadCancellationToken)
                    : InvokeAsyncFactory(flight.Factory!, flight.Key, loadCancellationToken);
            }
            catch (OperationCanceledException exception)
            {
                CompleteCancellation(flight, exception);
                return;
            }
            catch (Exception exception)
            {
                CompleteFailure(flight, exception);
                return;
            }
        }

        ScheduleObservation(flight, load);
    }

    private void StartSyncFlight(SyncFlight flight)
    {
        Interlocked.Exchange(ref flight.StartRequested, 1);
        if (!TryStartFlight(flight, out _))
            return;

        try
        {
            RecordFlightStarted(flight);
            TValue value = flight is BulkSyncFlight bulk
                ? InvokeSyncBulk(bulk)
                : InvokeSyncFactory(flight.Factory!, flight.Key);
            if (value is null)
            {
                throw new InvalidOperationException("The loading delegate returned a null value.");
            }

            CompleteSuccess(flight, value);
        }
        catch (OperationCanceledException exception)
        {
            CompleteCancellation(flight, exception);
        }
        catch (Exception exception)
        {
            CompleteFailure(flight, exception);
        }
    }

    private Task<TValue> InvokeAsyncFactory(
        Func<TKey, CancellationToken, Task<TValue>> factory,
        TKey key,
        CancellationToken cancellationToken
    )
    {
        var parent = EnterLoadChain(key);
        try
        {
            return factory(key, cancellationToken)
                ?? throw new InvalidOperationException(
                    "The loading delegate returned a null Task."
                );
        }
        finally
        {
            LoadChainContext.Current = parent;
        }
    }

    private TValue InvokeSyncFactory(Func<TKey, TValue> factory, TKey key)
    {
        var parent = EnterLoadChain(key);
        try
        {
            return factory(key);
        }
        finally
        {
            LoadChainContext.Current = parent;
        }
    }

    private LoadChainContext.Node? EnterLoadChain(TKey key)
    {
        var parent = LoadChainContext.Current;
        if (parent is not null && LoadChainContext.Contains(this, key, parent))
        {
            throw new LoadingCacheReentrancyException(
                "A loading delegate attempted to start an equivalent key in its own logical load chain."
            );
        }

        LoadChainContext.Current = new LoadChainContext.SingleNode<TKey>(
            LoadChainIdentity,
            key,
            parent
        );
        return parent;
    }

    private void ScheduleObservation(AsyncFlight flight, Task<TValue> load)
    {
        // Snapshot the weak owner before scheduling; do not extend this engine's strong lifetime with a later field read.
        // ReSharper disable once InlineTemporaryVariable
        WeakReference<CacheEngine<TKey, TValue>> owner = _observationOwner;
        if (ExecutionContext.IsFlowSuppressed())
        {
            _ = ObserveAsync(owner, flight, load);
            return;
        }

        using (ExecutionContext.SuppressFlow())
        {
            _ = ObserveAsync(owner, flight, load);
        }
    }

    private static async Task ObserveAsync(
        WeakReference<CacheEngine<TKey, TValue>> owner,
        AsyncFlight flight,
        Task<TValue> load
    )
    {
        try
        {
            TValue value = await load.ConfigureAwait(false);
            if (value is null)
            {
                throw new InvalidOperationException("The loading delegate returned a null value.");
            }

            if (owner.TryGetTarget(out CacheEngine<TKey, TValue>? cache))
            {
                cache.CompleteSuccess(flight, value);
            }
            else if (flight is BulkAsyncFlight bulk)
            {
                CompleteBulkResults(bulk.Group, value);
            }
            else
            {
                flight.SetResult(value);
            }
        }
        catch (OperationCanceledException exception)
        {
            if (owner.TryGetTarget(out CacheEngine<TKey, TValue>? cache))
            {
                cache.CompleteCancellation(flight, exception);
            }
            else if (flight is BulkAsyncFlight bulk)
            {
                CompleteBulkFailure(bulk.Group, exception);
            }
            else
            {
                flight.SetError(exception, canceled: true);
            }
        }
        catch (Exception exception)
        {
            if (owner.TryGetTarget(out CacheEngine<TKey, TValue>? cache))
            {
                cache.CompleteFailure(flight, exception);
            }
            else if (flight is BulkAsyncFlight bulk)
            {
                CompleteBulkFailure(bulk.Group, exception);
            }
            else
            {
                flight.SetError(exception);
            }
        }
    }

    private void CompleteSuccess(Flight flight, TValue value)
    {
        if (flight.IsRefresh)
        {
            CompleteRefreshSuccess(flight, value);
            return;
        }

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool claimed = false;
        bool delivered = false;
        bool forceWriteMaintenance = false;
        Entry? publishedEntry = null;
        long publishedRevision = 0;
        try
        {
            InvokeHook(_testHooks?.BeforePublish);
            if (TryCompleteBulkSuccess(flight, value))
            {
                evictionScope.Dispatch();
                return;
            }

            long weight = ComputeWeight(flight.Key, value);
            TimeSpan variableDuration = ComputeCreateDuration(flight.Key, value);

            using (EnterPublication(flight.RegistryHash, out forceWriteMaintenance))
            {
                claimed = Interlocked.CompareExchange(ref flight.TerminalClaimed, 1, 0) == 0;
                if (
                    claimed
                    && _disposed == 0
                    && flight.Epoch == _epoch
                    && flight.Mapping is { } entry
                    && _entries.IsCurrent(entry)
                    && !Volatile.Read(ref entry.IsReady)
                    && ReferenceEquals(entry.Flight, flight)
                )
                {
                    // Capture the exact node before any field is changed.
                    // Rollback must also handle a failure after ready publication.
                    publishedEntry = entry;
                    long timestamp = GetPublicationTimestamp();
                    lock (entry.Sync)
                    {
                        entry.PublicationPending = true;
                        entry.SetPublication(
                            value,
                            _weakValues,
                            weight,
                            timestamp,
                            variableDuration
                        );
                        publishedRevision = entry.PublicationRevision;
                        PublishReadyLocked(entry, value, timestamp);
                        // Publication can enqueue a write. Hand it to maintenance
                        // (including arming a new backstop) before releasing waiters.
                        // Timer providers and schedulers run outside both locks.
                        bool inline =
                            (!HasKeyStripes || !ForHash(entry.Hash).Buffered)
                            && !_policy.HasPendingWrites
                            && _loadTimeoutTicks < 0
                            && _expirationTimer is null
                            && _evictionListener is null
                            && _testHooks?.BeforeCompletion is null;
                        // Until entry.Sync is released, a ready task reader
                        // cannot create a different task for this publication.
                        if (!_weakValues && flight is AsyncFlight && !inline)
                            entry.SharedTask = flight.SharedTask;
                        RecordFlightResult(flight, CacheCounterKind.LoadSuccesses);
                        if (inline && _disposed == 0)
                        {
                            FinishExecutionLocked(flight);
                            flight.SetResult(value);
                            // Ready task readers acquire entry.Sync when no
                            // completed task is visible. Transfer any mirror
                            // observed by a pending reader before releasing it.
                            if (!_weakValues && flight is AsyncFlight)
                                entry.SharedTask = flight.ExistingTask;
                            // Shutdown cannot finish while we own the key.
                            TryRetireFlightLocked(flight);
                            delivered = true;
                        }
                    }
                }

                if (claimed && publishedEntry is null)
                    RecordFlightResult(flight, CacheCounterKind.LoadSuccesses);
            }

            if (delivered)
            {
                if (forceWriteMaintenance)
                    evictionScope.Dispatch(force: true);
                return;
            }

            if (!claimed)
            {
                evictionScope.Dispatch(force: forceWriteMaintenance);
                RetireFlight(flight, underlyingCompleted: true);
                return;
            }

            if (_expirationTimer is not null)
            {
                RequestExpirationTimer();
            }
        }
        catch (Exception exception)
        {
            evictionScope.Dispatch(force: forceWriteMaintenance);
            if (claimed)
            {
                CompleteClaimedFailure(flight, exception, publishedEntry, publishedRevision);
            }
            else
            {
                CompleteFailure(flight, exception);
            }
            return;
        }

        evictionScope.Dispatch(force: forceWriteMaintenance);
        CompletePromise(flight, value);
    }

    private void CompleteCancellation(Flight flight, OperationCanceledException exception) =>
        CompleteFailure(flight, exception, canceled: true);

    private void CompleteFailure(Flight flight, Exception exception, bool canceled = false)
    {
        if (flight.IsRefresh)
        {
            CompleteRefreshFailure(flight, exception);
            return;
        }

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool claimed;
        using (EnterFlight(flight))
        {
            claimed = Interlocked.CompareExchange(ref flight.TerminalClaimed, 1, 0) == 0;
            if (claimed)
            {
                RemoveCurrentEntryLocked(flight);
                RecordFlightResult(
                    flight,
                    canceled ? CacheCounterKind.LoadCancellations : CacheCounterKind.LoadFailures
                );
            }
        }

        evictionScope.Dispatch();
        if (!claimed)
        {
            RetireFlight(flight, underlyingCompleted: true);
            return;
        }

        FailBulkFlight(flight, exception);
        CompletePromise(flight, default!, exception, canceled);
    }

    private void CompleteClaimedFailure(
        Flight flight,
        Exception exception,
        Entry? publishedEntry = null,
        long publishedRevision = 0
    )
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        // CompleteSuccess claims terminal ownership before policy and
        // expiration maintenance.  If one of those operations fails, the
        // generic failure path cannot claim the flight a second time and
        // would otherwise leave every waiter pending.  Remove only the exact
        // publication candidate.  A Set, refresh, expiry update, or a
        // replacement entry that committed after this candidate has a newer
        // identity/revision and must survive this late failure.
        using (EnterFlight(flight, 1))
        {
            bool removedPublication = false;
            if (publishedEntry is not null)
            {
                lock (publishedEntry.Sync)
                {
                    if (
                        publishedEntry.Epoch == _epoch
                        && publishedEntry.PublicationRevision == publishedRevision
                        && _entries.IsCurrent(publishedEntry)
                    )
                    {
                        _testHooks?.BeforeEntryPublicationCommit?.Invoke(publishedEntry.Sync);
                        RemoveCurrentEntryLocked(publishedEntry);
                        removedPublication = true;
                    }
                    else if (
                        flight is AsyncFlight asyncFlight
                        && publishedEntry.Epoch == _epoch
                        && _entries.IsCurrent(publishedEntry)
                    )
                    {
                        // A newer refresh may have fenced this cold flight from
                        // rollback while the entry still points at the cold
                        // completion task. The ready value is authoritative at
                        // this point, so replace only that exact failed promise
                        // with a completed snapshot task. Normal successful
                        // publication and the stable Task identity contract are
                        // unchanged.
                        if (
                            Volatile.Read(ref publishedEntry.IsReady)
                            && publishedEntry.Flight is not { IsRefresh: false }
                            && publishedEntry.SharedTask is { } snapshot
                            && ReferenceEquals(snapshot, asyncFlight.ExistingTask)
                        )
                        {
                            if (publishedEntry.TryGetValue(out TValue? liveValue))
                            {
                                publishedEntry.SharedTask = Task.FromResult(liveValue);
                            }
                        }
                    }
                }
            }

            if (!removedPublication)
            {
                RemoveCurrentEntryLocked(flight);
            }
        }

        evictionScope.Dispatch();
        CompletePromise(flight, default!, exception);
    }

    private void CompletePromise(
        Flight flight,
        TValue value,
        Exception? error = null,
        bool canceled = false
    )
    {
        try
        {
            InvokeHook(_testHooks?.BeforeCompletion);
        }
        catch (Exception hookError)
        {
            error = hookError;
            canceled = false;
        }

        // Blocking cleanup stays outside cache locks. Keep the registration
        // visible to disposal until delivery and any deadline cleanup finish.
        if (_loadTimeoutTicks >= 0)
            RetireFlight(flight, underlyingCompleted: true);

        bool disposeSource;
        using (EnterFlight(flight))
        {
            if (_loadTimeoutTicks < 0)
                FinishExecutionLocked(flight);
            if (error is null)
                flight.SetResult(value);
            else
                flight.SetError(error, canceled && flight is AsyncFlight);
            disposeSource = TryRetireFlightLocked(flight);
        }
        if (disposeSource)
            _shutdownCts.Dispose();
    }

    private void FinishExecutionLocked(Flight flight)
    {
        flight.UnderlyingCompleted = true;
        if (flight.Executing)
        {
            flight.Executing = false;
            ForHash(flight.RegistryHash).Running--;
        }
    }

    private void RetireFlight(Flight flight, bool underlyingCompleted = false)
    {
        FlightTimeoutState? cleanup = null;
        ITimer? timer = null;
        bool disposeSource = false;
        using (EnterFlight(flight))
        {
            if (flight.IsRetired)
                return;

            if (underlyingCompleted)
                FinishExecutionLocked(flight);
            if (!flight.UnderlyingCompleted)
                return;

            // Execution, cancellation callbacks and signalling are independent.
            // Keep the reservation visible to disposal until all three finish.
            if (flight.Deadline is { CleanupCompleted: false } deadline)
            {
                if (
                    deadline.CleanupStarted
                    || deadline.CancellationPending
                    || deadline.NotificationPending
                )
                    return;
                deadline.CleanupStarted = true;
                cleanup = deadline;
                timer = deadline.DetachTimer();
            }
            else
            {
                disposeSource = TryRetireFlightLocked(flight);
            }
        }

        if (cleanup is not null)
        {
            try
            {
                DisposeFlightTimeoutTimer(timer);
                cleanup.WorkCancellation?.Dispose();
            }
            finally
            {
                using (EnterFlight(flight))
                {
                    cleanup.CleanupCompleted = true;
                    disposeSource = TryRetireFlightLocked(flight);
                }
                if (disposeSource)
                    _shutdownCts.Dispose();
            }
        }
        else if (disposeSource)
        {
            _shutdownCts.Dispose();
        }
    }

    // The caller owns the flight registry. All potentially blocking cleanup
    // has already completed; no group completion gate or user callback is entered.
    private bool TryRetireFlightLocked(Flight flight)
    {
        if (
            flight.IsRetired
            || !flight.UnderlyingCompleted
            || flight.Deadline is { CleanupCompleted: false }
            || !flight.IsCompleted
        )
        {
            return false;
        }

        RetireBulkFlightLocked(flight);
        int slot = flight.RegistryIndex;
        var active = ForHash(flight.RegistryHash).Active;
        int last = active.Count - 1;
        if (slot != last)
        {
            Flight moved = active[last];
            active[slot] = moved;
            moved.RegistryIndex = slot;
        }
        active.RemoveAt(last);
        ReleaseSingleLoadLocked();
        flight.RegistryIndex = -1;
        flight.Deadline = null;
        flight.Mapping = null;
        return TryClaimShutdownSourceLocked();
    }

    private bool TryClaimShutdownSourceLocked()
    {
        if (
            _disposed == 0
            || _shutdownCancellationCompleted == 0
            || ReservationCountLocked != 0
            || _shutdownSourceDisposed != 0
        )
        {
            return false;
        }

        _shutdownSourceDisposed = 1;
        return true;
    }

    private static Task<TValue> WaitForSyncFlight(
        SyncFlight flight,
        CancellationToken cancellationToken
    )
    {
        return cancellationToken.CanBeCanceled
            ? flight.SharedTask.WaitAsync(cancellationToken)
            : flight.SharedTask;
    }
}
