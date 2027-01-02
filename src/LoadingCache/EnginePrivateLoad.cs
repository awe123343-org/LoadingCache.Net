using System.Diagnostics;
using LoadingCache.Diagnostics;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // The installer owns the placeholder until it returns, suspends or
    // gains a waiter. Installation also claims the only start. Revocation
    // can detach the entry, so both counts outlive membership.
    private readonly bool _deferSyncFlight;
    private readonly bool _deferAsyncFlight;
    private readonly bool _publishUnderKey;

    private Flight JoinPendingLocked(Entry entry) => entry.Flight ?? SharePrivateLoadLocked(entry);

    private Entry InstallPrivateLocked(TKey key, uint hash, bool asynchronous)
    {
        var entry = RentEntry(key, hash);
        entry.InitializePolicyHash(hash);
        entry.StartPrivateLoad(asynchronous);
        _entries.Insert(entry);
        var stripe = ForHash(hash);
        stripe.Reserved++;
        stripe.Running++;
        stripe.Executing++;
        return entry;
    }

    // Transfer the running permit. No waiter may start the loader again.
    private Flight SharePrivateLoadLocked(Entry entry)
    {
        if (entry.Flight is { } existing)
            return existing;

        Debug.Assert(entry.IsPrivateLoadRunning);
        entry.KeepIdentityLocked();
        Flight shared = entry.IsAsyncPrefix
            ? new AsyncFlight(entry.StrongKey, entry.Epoch, null)
            : new SyncFlight(entry.StrongKey, entry.Epoch, null);
        RegisterPrivateObserverLocked(entry, shared);
        entry.Flight = shared;
        return shared;
    }

    private void RegisterPrivateObserverLocked(Entry entry, Flight shared)
    {
        shared.Executing = true;
        shared.Started = 1;
        if (shared is SyncFlight sync)
            sync.StartRequested = 1;
        var stripe = ForHash(entry.Hash);
        RegisterFlightLocked(shared, entry);
        stripe.Executing--;
        stripe.Reserved--;
        // If shutdown already took its snapshot, finish the new promise
        // before a reader can attach a continuation to it.
        if (_disposed != 0)
            shared.SetDisposed();
    }

    private long StartPrivateTimer()
    {
        if (_counters is null)
            return 0;
        long start = _timeProvider.GetTimestamp();
        RecordCounter(CacheCounterKind.LoadsStarted);
        return start;
    }

    // Sample when the loader and its value callbacks are done. On the
    // system clock this ends the measurement before publication can block
    // on a key or eviction. The same sample starts the new entry's age.
    private long FinishLoadTimestamp() =>
        _counters is null ? GetPublicationTimestamp() : _timeProvider.GetTimestamp();

    private TValue RunPrivateLoad(Entry entry, Func<TKey, TValue> factory)
    {
        long start = 0;
        bool started = false;
        TValue value;
        long weight;
        long timestamp;
        TimeSpan duration;
        try
        {
            start = StartPrivateTimer();
            started = true;
            using (LoadChain.Enter(entry.StrongKey))
                value = factory(entry.StrongKey);
            if (value is null)
                throw new InvalidOperationException("The loading delegate returned a null value.");
            weight = ComputeWeight(entry.StrongKey, value);
            duration = ComputeCreateDuration(entry.StrongKey, value);
            timestamp = FinishLoadTimestamp();
        }
        catch (Exception error)
        {
            return FailPrivate(entry, error, start, started, error is OperationCanceledException)
                .Wait();
        }

        var joined = CompletePrivateLoad(entry, value, weight, timestamp, duration, start);
        return joined is null ? value : joined.Wait();
    }

    // A caller can observe the prefix before the loader even returns a
    // Task. Preserve that observer's promise across invalidation and Clear.
    // Suspension transfers ownership before attaching the weak observer.
    private ValueTask<TValue> RunPrivateAsyncLoad(
        Entry entry,
        Func<TKey, CancellationToken, Task<TValue>> factory,
        CancellationToken cancellationToken
    )
    {
        TKey key = entry.StrongKey;
        long start = 0;
        bool started = false;
        Task<TValue> load;
        try
        {
            start = StartPrivateTimer();
            started = true;
            using var scope = LoadChain.Enter(key);
            load = factory(key, _shutdownCts.Token)
                ?? throw new InvalidOperationException(
                    "The loading delegate returned a null Task."
                );
        }
        catch (Exception error)
        {
            var failed = FailPrivate(
                entry,
                error,
                start,
                started,
                error is OperationCanceledException
            );
            return WaitForFlight((AsyncFlight)failed, key, cancellationToken);
        }

        if (!load.IsCompletedSuccessfully || load.Result is not { } value)
        {
            AsyncFlight pending;
            using (EnterKey(entry.Hash))
                pending = (AsyncFlight)ShareRunningLocked(entry, start);
            ScheduleObservation(pending, load);
            return WaitForFlight(pending, key, cancellationToken);
        }

        try
        {
            Flight? joined;
            if (
                _weigher is null
                && _expiry is null
                && _evictionListener is null
                && ReferenceEquals(_timeProvider, TimeProvider.System)
            )
            {
                joined = CompletePrivateLoad(
                    entry,
                    value,
                    1,
                    FinishLoadTimestamp(),
                    TimeSpan.MaxValue,
                    start
                );
            }
            else
            {
                var publication = PublishCompletedAsync(entry, load, start);
                if (!publication.IsCompleted)
                    throw new InvalidOperationException("A completed backend changed state.");
                joined = publication.Result;
            }
            return joined is null
                ? new ValueTask<TValue>(value)
                : WaitForFlight((AsyncFlight)joined, key, cancellationToken);
        }
        catch (Exception error)
        {
            return ValueTask.FromException<TValue>(error);
        }
    }

    // Only a successfully completed task reaches this boundary. It cannot
    // suspend, but restores the caller's execution context even when user
    // code in a weigher, expiry rule or clock changes it before throwing.
    private async ValueTask<Flight?> PublishCompletedAsync(
        Entry entry,
        Task<TValue> backend,
        long start
    )
    {
        var value = await backend.ConfigureAwait(false);
        // The async method builder restores the exact caller context on
        // return, including its flow flag. Suppress inside this boundary
        // so undoing suppression needs no second context copy. Nothing
        // below this point may suspend.
        if (!ExecutionContext.IsFlowSuppressed())
            _ = ExecutionContext.SuppressFlow();
        long weight;
        TimeSpan duration;
        long timestamp;
        try
        {
            weight = ComputeWeight(entry.StrongKey, value);
            duration = ComputeCreateDuration(entry.StrongKey, value);
            timestamp = FinishLoadTimestamp();
        }
        catch (Exception error)
        {
            return FailPrivate(entry, error, start, started: true, canceled: false);
        }
        return CompletePrivateLoad(entry, value, weight, timestamp, duration, start);
    }

    private Flight FailPrivate(
        Entry entry,
        Exception error,
        long start,
        bool started,
        bool canceled
    )
    {
        Flight shared;
        using (EnterKey(entry.Hash))
            shared = started ? ShareRunningLocked(entry, start) : SharePrivateLoadLocked(entry);
        CompleteFailure(shared, error, canceled);
        return shared;
    }

    private Flight? CompletePrivateLoad(
        Entry entry,
        TValue value,
        long weight,
        long timestamp,
        TimeSpan duration,
        long start
    )
    {
        // Either route validates the identity under the key after the loader returns.
        return _publishUnderKey
            ? CompleteUnderKey(entry, value, weight, timestamp, duration, start)
            : CompleteWithDelivery(entry, value, weight, timestamp, duration, start);
    }

    // Reserve room for publication and for removal on rollback.
    private Flight? CompleteUnderKey(
        Entry entry,
        TValue value,
        long weight,
        long timestamp,
        TimeSpan duration,
        long start
    )
    {
        Flight shared;
        uint hash = entry.Hash;
        using (EnterKey(hash, 2))
        {
            if (CanPublishPrivate(entry))
            {
                PublishPrivateLocked(entry, value, weight, timestamp, duration, start, null);
                RecordPrivateSuccess(start, timestamp);
                ReleasePrivateLocked(hash);
                ThrowIfDisposed();
                return null;
            }
            shared = ShareRunningLocked(entry, start);
        }
        CompleteSuccess(shared, value, (weight, duration), false);
        return shared;
    }

    // Even a detached private load can have gained an observer. A shared
    // flight owns completion in that case, regardless of current membership.
    private bool CanPublishPrivate(Entry entry) =>
        entry.IsPrivateLoadRunning
        && _disposed == 0
        && !entry.Retired
        && entry.Epoch == _epoch
        && _testHooks
            is not (
                { BeforePublish: not null }
                or { BeforeReadyPublish: not null }
                or { BeforeEntryPublicationCommit: not null }
                or { BeforeCompletion: not null }
            );

    private long PublishPrivateLocked(
        Entry entry,
        TValue value,
        long weight,
        long timestamp,
        TimeSpan duration,
        long start,
        EvictionScope? delivery
    )
    {
        uint hash = entry.Hash;
        try
        {
            entry.PublicationPending = true;
            entry.SetPublication(value, false, weight, timestamp, duration);
            long revision = entry.PublicationRevision;
            if (delivery is not null)
                entry.CaptureDelivery(delivery);
            PublishReadyLocked(entry, value, timestamp);
            return revision;
        }
        catch
        {
            if (delivery is not null)
                entry.EndPrivateDelivery(delivery);
            RecordPrivateFailure(start);
            ReleasePrivateLocked(hash);
            RemoveCurrentEntryLocked(entry);
            throw;
        }
    }

    private Flight? CompleteWithDelivery(
        Entry entry,
        TValue value,
        long weight,
        long timestamp,
        TimeSpan duration,
        long start
    )
    {
        Flight? shared = null;
        bool force = false;
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope(
            completePolicyWrites: false
        );
        uint hash = entry.Hash;
        EvictionScope? delivery = null;
        long rollbackRevision = 0;
        using (EnterPublication(hash, out force))
        {
            if (!CanPublishPrivate(entry))
                shared = ShareRunningLocked(entry, start);
            else
            {
                if (entry.IsAsyncPrefix)
                    delivery = evictionScope.PendingDelivery;
                long revision = PublishPrivateLocked(
                    entry,
                    value,
                    weight,
                    timestamp,
                    duration,
                    start,
                    delivery
                );
                if (delivery is not null)
                    RecordPrivateSuccess(start, timestamp);
                else if (HasKeyStripes || !_policy.HasPendingWrites)
                {
                    // Confirm only after publishing the journal record
                    // and lowering any earlier alarm bound.
                    if (_fixedAlarm is not { } alarm || IsAlarmConfirmed(alarm))
                    {
                        RecordPrivateSuccess(start, timestamp);
                        ReleasePrivateLocked(hash);
                        ThrowIfDisposed();
                        return null;
                    }

                    // An uncovered publication can still fail outside
                    // the stripe. Pin only that identity for rollback.
                    if (!entry.Retired)
                    {
                        entry.KeepIdentityLocked();
                        rollbackRevision = revision;
                    }
                    RecordPrivateSuccess(start, timestamp);
                }
            }
        }

        if (shared is not null)
        {
            CompleteSuccess(shared, value, (weight, duration), force);
            return shared;
        }

        // Keep the permit through delivery. A listener can access
        // the task view or replace the ready value before returning.
        // A rejected mapping without a view may already be recycled.
        bool disposed;
        try
        {
            if (delivery is not null)
                evictionScope.Dispatch();
            else if (_fixedAlarm is { } pending)
            {
                RequestFixedTimer(pending, committingFlight: true);
                rollbackRevision = 0;
            }
            else
                CompletePolicyWriteBoundary(force);
        }
        finally
        {
            bool close;
            using (EnterKey(hash, rollbackRevision == 0 ? 0 : 1))
            {
                if (delivery is not null)
                {
                    entry.EndPrivateDelivery(delivery);
                    shared = delivery.Observer;
                }
                else if (_fixedAlarm is null)
                    RecordPrivateSuccess(start, timestamp);
                if (shared is null)
                    ReleasePrivateLocked(hash);
                if (rollbackRevision != 0)
                {
                    lock (entry.Sync)
                        TryRollbackPublicationLocked(entry, rollbackRevision);
                }
                disposed = _disposed != 0;
                close = TryClaimShutdownSourceLocked();
            }
            if (close)
                _shutdownCts.Dispose();
        }
        if (shared is not null)
        {
            CompletePromise(shared, value);
            return shared;
        }
        ObjectDisposedException.ThrowIf(disposed, nameof(LoadingCache));
        return null;
    }

    private void RecordPrivateSuccess(long start, long publishedAt)
    {
        if (_counters is null)
            return;
        // Retain custom providers' sample order and fault isolation.
        RecordDuration(
            start,
            ReferenceEquals(_timeProvider, TimeProvider.System) ? publishedAt : null
        );
        RecordCounter(CacheCounterKind.LoadSuccesses);
    }

    private void RecordPrivateFailure(long start)
    {
        if (_counters is not null)
        {
            RecordDuration(start);
            RecordCounter(CacheCounterKind.LoadFailures);
        }
    }

    private void ReleasePrivateLocked(uint hash)
    {
        var stripe = ForHash(hash);
        stripe.Reserved--;
        ReleaseSingleLoadLocked();
        stripe.Executing--;
        stripe.Running--;
    }

    private Flight ShareRunningLocked(Entry entry, long timestamp)
    {
        var flight = SharePrivateLoadLocked(entry);
        if (_counters is not null)
        {
            flight.LoadStartTimestamp = timestamp;
            flight.StatisticsStarted = true;
        }
        return flight;
    }
}
