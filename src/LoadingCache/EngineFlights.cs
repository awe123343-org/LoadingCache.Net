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
                result += (stripe.Active?.Count ?? 0) + stripe.Reserved;
            return result;
        }
    }

    private void RegisterFlightLocked(Flight flight, Entry entry) =>
        RegisterFlightLocked(flight, entry.Hash, entry.Retired ? null : entry);

    private void RegisterFlightLocked(Flight flight, uint hash, object? mappings)
    {
        var active = ForHash(hash).Active ??= [];
        flight.RegistryHash = hash;
        flight.RegistryIndex = active.Count;
        active.Add((flight, mappings));
    }

    // Single flights own one mapping, bulk flights own an array under the
    // coordinated gate. A late completion may already have been retired.
    private object? MappingsLocked(Flight flight)
    {
        System.Diagnostics.Debug.Assert(Monitor.IsEntered(KeyOwner(flight.RegistryHash)));
        if (flight.IsRetired)
            return null;
        var registration = ForHash(flight.RegistryHash).Active![flight.RegistryIndex];
        System.Diagnostics.Debug.Assert(ReferenceEquals(registration.Flight, flight));
        return registration.Mappings;
    }

    private Entry? MappingLocked(Flight flight) => MappingsLocked(flight) as Entry;

    // Publication can end long before a non-cooperative reload returns.
    // Keep its reservation, but release the previous value and task view.
    private void RevokeRefreshLocked(Flight flight)
    {
        System.Diagnostics.Debug.Assert(flight.IsRefresh && MappingLocked(flight) is not null);
        Volatile.Write(ref flight.PublishRevoked, 1);
        ReleaseMappingLocked(flight);
    }

    private void ReleaseMappingLocked(Flight flight)
    {
        ForHash(flight.RegistryHash).Active![flight.RegistryIndex] = (flight, null);
    }

    private void InvokeInstallationHook(Flight flight, Action afterInstall)
    {
        try
        {
            afterInstall();
        }
        catch (Exception exception)
        {
            // Only an unstarted reservation belongs to the installer. A
            // helper may already be running a backend that still needs it.
            RejectUnstartedFlight(flight, exception);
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
                    : InvokeAsyncFactory(flight, loadCancellationToken);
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
                : InvokeSyncFactory(flight);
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

    private Task<TValue> InvokeAsyncFactory(AsyncFlight flight, CancellationToken cancellationToken)
    {
        using var scope = LoadChain.Enter(flight.Key);
        return flight.Load(cancellationToken)
            ?? throw new InvalidOperationException("The loading delegate returned a null Task.");
    }

    private TValue InvokeSyncFactory(SyncFlight flight)
    {
        using var scope = LoadChain.Enter(flight.Key);
        return flight.Load();
    }

    private void ScheduleObservation(AsyncFlight flight, Task<TValue> load)
    {
        WeakReference<CacheEngine<TKey, TValue>> owner = _observationOwner;
        if (!load.IsCompleted)
        {
            var stripe = ForHash(flight.RegistryHash);
            var observer = Interlocked.Exchange(ref stripe.SpareObserver, null);
            (observer ?? new PendingObserver(owner)).Register(flight, load);
            return;
        }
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

    // Only the backend owns a registered observer. An idle observer keeps
    // the delegate and the engine's weak handle across requests.
    private sealed class PendingObserver
    {
        private readonly WeakReference<CacheEngine<TKey, TValue>> _owner;
        private readonly Action _completed;
        private AsyncFlight? _flight;
        private Task<TValue>? _load;

        internal PendingObserver(WeakReference<CacheEngine<TKey, TValue>> owner)
        {
            _owner = owner;
            _completed = Complete;
        }

        internal void Register(AsyncFlight flight, Task<TValue> load)
        {
            _flight = flight;
            _load = load;
            load.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_completed);
        }

        private void Complete()
        {
            // A task invokes its continuation once. Release both payloads
            // before reuse, even if publication starts another load inline.
            var flight = _flight!;
            var load = _load!;
            _flight = null;
            _load = null;
            if (_owner.TryGetTarget(out var cache))
                Interlocked.CompareExchange(
                    ref cache.ForHash(flight.RegistryHash).SpareObserver,
                    this,
                    null
                );
            _ = ObserveAsync(_owner, flight, load);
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
                CompleteBulk(bulk.Group, null);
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
                CompleteBulk(bulk.Group, exception);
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
                CompleteBulk(bulk.Group, exception);
            }
            else
            {
                flight.SetError(exception);
            }
        }
    }

    // A private load that gained waiters has already run the user's weigher and
    // expiry callback. They run once per loaded value, so take those results.
    private void CompleteSuccess(
        Flight flight,
        TValue value,
        (long Weight, TimeSpan Duration)? prepared = null,
        bool waitedForPublication = false
    )
    {
        if (flight.IsRefresh)
        {
            CompleteRefreshSuccess(flight, value);
            return;
        }

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool claimed = false;
        bool retiredHere = false;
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

            var (weight, variableDuration) = prepared
                ?? (ComputeWeight(flight.Key, value), ComputeCreateDuration(flight.Key, value));

            using (
                EnterPublication(flight.RegistryHash, out forceWriteMaintenance, sharedLoad: true)
            )
            {
                // A private installer can encounter contention before finding
                // that a waiter has promoted it. Retain that earlier request
                // for immediate maintenance across the ownership transfer.
                forceWriteMaintenance |= waitedForPublication;
                claimed = Interlocked.CompareExchange(ref flight.TerminalClaimed, 1, 0) == 0;
                if (
                    claimed
                    && _disposed == 0
                    && flight.Epoch == _epoch
                    && MappingLocked(flight) is { } entry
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
                        if (!inline && !_weakValues && flight is AsyncFlight source)
                            entry.BeginTaskDelivery(source);
                        RecordFlightResult(flight, CacheCounterKind.LoadSuccesses);
                        if (inline && _disposed == 0)
                        {
                            FinishExecutionLocked(flight);
                            // A caller can supply a SynchronizationContext whose Post
                            // runs synchronously even for asynchronous continuations.
                            // Transfer an existing task while we own this publication
                            // and release the permit before notifying any caller.
                            TryRetireFlightLocked(flight, completing: true);
                            flight.Commit(value);
                            if (!_weakValues && flight is AsyncFlight)
                                entry.SharedTask = flight.ExistingTask;
                            retiredHere = true;
                        }
                    }
                }

                if (claimed && publishedEntry is null)
                    RecordFlightResult(flight, CacheCounterKind.LoadSuccesses);
            }

            if (retiredHere)
            {
                flight.Deliver();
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
                RequestExpirationTimer(committingFlight: true);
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
        CompletePromise(flight, value, publication: publishedEntry);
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

    // Both shared and private loads can fail after making the value
    // visible. The key and entry owners protect the exact publication.
    private bool TryRollbackPublicationLocked(Entry entry, long revision)
    {
        if (
            entry.Epoch != _epoch
            || entry.PublicationRevision != revision
            || !_entries.IsCurrent(entry)
        )
            return false;
        _testHooks?.BeforeEntryPublicationCommit?.Invoke(entry.Sync);
        RemoveCurrentEntryLocked(entry);
        return true;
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
                    publishedEntry.EndTaskDelivery(flight);
                    removedPublication = TryRollbackPublicationLocked(
                        publishedEntry,
                        publishedRevision
                    );
                    if (
                        !removedPublication
                        && flight is AsyncFlight asyncFlight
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
        bool canceled = false,
        Entry? publication = null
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

        // Finish any blocking cleanup before detaching the reservation.
        if (_loadTimeoutTicks >= 0)
            RetireFlight(flight, underlyingCompleted: true);

        bool disposeSource;
        using (EnterFlight(flight))
        {
            if (_loadTimeoutTicks < 0)
                FinishExecutionLocked(flight);
            disposeSource = TryRetireFlightLocked(flight, completing: true);
            flight.Commit(value, error, canceled && flight is AsyncFlight);
            if (flight is AsyncFlight && publication is not null)
                publication.EndTaskDelivery(flight);
        }
        try
        {
            flight.Deliver();
        }
        finally
        {
            if (disposeSource)
                _shutdownCts.Dispose();
        }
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
    // A completing caller returns the permit first: its waiters may start a
    // load of another key, which does not wait for this key's owner.
    private bool TryRetireFlightLocked(Flight flight, bool completing = false)
    {
        if (
            flight.IsRetired
            || !flight.UnderlyingCompleted
            || flight.Deadline is { CleanupCompleted: false }
            || !(completing || flight.IsCompleted)
        )
        {
            return false;
        }

        RetireBulkFlightLocked(flight);
        int slot = flight.RegistryIndex;
        var active = ForHash(flight.RegistryHash).Active!;
        int last = active.Count - 1;
        if (slot != last)
        {
            var moved = active[last];
            active[slot] = moved;
            moved.Flight.RegistryIndex = slot;
        }
        active.RemoveAt(last);
        if (last == 0 && (_disposed != 0 || flight.Epoch != _epoch))
            active.Capacity = 0;
        ReleaseSingleLoadLocked();
        flight.RegistryIndex = -1;
        flight.Deadline = null;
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
        return flight.WaitAsync(cancellationToken);
    }
}
