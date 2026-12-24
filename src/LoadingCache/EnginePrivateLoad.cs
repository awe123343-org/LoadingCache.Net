using System.Diagnostics;
using LoadingCache.Diagnostics;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // A synchronous caller already owns its stack and the exact placeholder.
    // It installs and starts under one key lock, so no caller can observe a
    // private load that still needs a helper. Until another caller can
    // observe its result, it needs no wait object. Revocation can detach
    // the entry, so both counts outlive membership.
    private readonly bool _deferSyncFlight;

    private Flight JoinPendingLocked(Entry entry) => entry.Flight ?? SharePrivateLoadLocked(entry);

    private void StartPrivateLoadLocked(Entry entry)
    {
        entry.StartPrivateLoad();
        var stripe = ForHash(entry.Hash);
        stripe.Reserved++;
        stripe.Running++;
        stripe.Executing++;
    }

    // Transfer the running permit. No waiter may start the loader again.
    private SyncFlight SharePrivateLoadLocked(Entry entry)
    {
        if (entry.Flight is SyncFlight existing)
            return existing;

        Debug.Assert(entry.IsPrivateLoadRunning);
        entry.KeepIdentityLocked();
        var shared = new SyncFlight(entry.StrongKey, entry.Epoch, null)
        {
            Mapping = entry,
            Executing = true,
            Started = 1,
            StartRequested = 1,
        };
        entry.Flight = shared;
        var stripe = ForHash(entry.Hash);
        stripe.Executing--;
        stripe.Reserved--;
        RegisterFlightLocked(shared);
        // Shutdown may already have taken its snapshot of the shared registry.
        if (_disposed != 0)
            shared.SetDisposed();
        return shared;
    }

    private TValue RunPrivateLoad(Entry entry, Func<TKey, TValue> factory)
    {
        long start = 0;
        TValue value;
        long weight;
        long timestamp;
        TimeSpan duration;
        try
        {
            if (_counters is not null)
            {
                start = _timeProvider.GetTimestamp();
                RecordCounter(CacheCounterKind.LoadsStarted);
            }
            using (LoadChain.Enter(entry.StrongKey))
                value = factory(entry.StrongKey);
            if (value is null)
                throw new InvalidOperationException("The loading delegate returned a null value.");
            weight = ComputeWeight(entry.StrongKey, value);
            duration = ComputeCreateDuration(entry.StrongKey, value);
            timestamp = GetPublicationTimestamp();
        }
        catch (Exception error)
        {
            SyncFlight shared;
            using (EnterKey(entry.Hash))
                shared = ShareRunningLocked(entry, start);
            CompleteFailure(shared, error, error is OperationCanceledException);
            return shared.Wait();
        }

        return CompletePrivateLoad(entry, value, weight, timestamp, duration, start);
    }

    private TValue CompletePrivateLoad(
        Entry entry,
        TValue value,
        long weight,
        long timestamp,
        TimeSpan duration,
        long start
    )
    {
        SyncFlight? shared = null;
        bool force = false;
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope(
            completePolicyWrites: false
        );
        using (EnterPublication(entry.Hash, out force))
        {
            // All removals retire this identity. A helper may have taken
            // over its completion, even if the mapping has since changed.
            if (
                !entry.IsPrivateLoadRunning
                || _disposed != 0
                || entry.Retired
                || entry.Epoch != _epoch
                || _testHooks
                    is { BeforePublish: not null }
                        or { BeforeReadyPublish: not null }
                        or { BeforeEntryPublicationCommit: not null }
                        or { BeforeCompletion: not null }
            )
                shared = ShareRunningLocked(entry, start);
            else
            {
                // The same release stores as a ready Put guard the first
                // value and exclude resident writers until policy commit.
                try
                {
                    entry.PublicationPending = true;
                    entry.SetPublication(value, false, weight, timestamp, duration);
                    PublishReadyLocked(entry, value, timestamp);
                }
                catch
                {
                    FinishPrivateLocked(entry, start, CacheCounterKind.LoadFailures);
                    RemoveCurrentEntryLocked(entry);
                    throw;
                }

                // Key-stripe writes leave through ExitKey on return. Only
                // coordinated configurations can still own a FIFO handoff.
                if (HasKeyStripes || !_policy.HasPendingWrites)
                {
                    FinishPrivateLocked(entry, start, CacheCounterKind.LoadSuccesses);
                    ThrowIfDisposed();
                    return value;
                }
            }
        }

        if (shared is not null)
        {
            CompleteSuccess(shared, value, (weight, duration));
            return shared.Wait();
        }

        // No further join is possible. Keep the permit through the write
        // handoff and serialize final delivery against shutdown.
        bool disposed;
        try
        {
            CompletePolicyWriteBoundary(force);
        }
        finally
        {
            bool close;
            using (EnterKey(entry.Hash))
            {
                FinishPrivateLocked(entry, start, CacheCounterKind.LoadSuccesses);
                disposed = _disposed != 0;
                close = TryClaimShutdownSourceLocked();
            }
            if (close)
                _shutdownCts.Dispose();
        }
        ObjectDisposedException.ThrowIf(disposed, nameof(LoadingCache));
        return value;
    }

    private void FinishPrivateLocked(Entry entry, long start, CacheCounterKind outcome)
    {
        if (_counters is not null)
        {
            RecordDuration(start);
            RecordCounter(outcome);
        }
        var stripe = ForHash(entry.Hash);
        stripe.Reserved--;
        ReleaseSingleLoadLocked();
        stripe.Executing--;
        stripe.Running--;
    }

    private SyncFlight ShareRunningLocked(Entry entry, long timestamp)
    {
        var flight = SharePrivateLoadLocked(entry);
        if (_counters is not null)
        {
            flight.LoadStartTimestamp = timestamp;
            flight.StatisticsStarted = 1;
        }
        return flight;
    }
}
