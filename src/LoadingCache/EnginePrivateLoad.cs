using System.Diagnostics;
using LoadingCache.Diagnostics;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // A synchronous caller already owns its stack and the exact placeholder.
    // Until another caller can observe its result, it needs no wait object.
    // Revocation can detach the entry, so both counts outlive membership.
    private readonly bool _deferSyncFlight;

    private Flight JoinPendingLocked(Entry entry) => entry.Flight ?? ShareInstallationLocked(entry);

    private SyncFlight ShareInstallationLocked(Entry entry)
    {
        if (entry.Flight is SyncFlight existing)
            return existing;

        var factory = entry.InstalledFactory;
        var shared = new SyncFlight(entry.StrongKey, entry.Epoch, factory) { Mapping = entry };
        if (factory is null)
        {
            Debug.Assert(entry.IsPrivateLoadRunning);
            // Transfer the running permit. No waiter may start the loader again.
            shared.Executing = true;
            shared.Started = shared.StartRequested = 1;
            ForHash(entry.Hash).Executing--;
        }
        else if (!entry.Retired && entry.Epoch == _epoch)
        {
            // A helper can finish and a refresh can start before the installer
            // resumes. Keep the old placeholder as the installer's receipt.
            var live = CreateLoadingEntry(entry.StrongKey, shared);
            live.InitializePolicyHash(entry.Hash);
            if (!_entries.TryExchangeExact(entry, live))
                throw new InvalidOperationException("Lost the installed load.");
            Volatile.Write(ref entry.Retired, true);
        }
        entry.Flight = shared;
        ForHash(entry.Hash).Reserved--;
        RegisterFlightLocked(shared);
        // Shutdown may already have taken its snapshot of the shared registry.
        if (_disposed != 0)
            shared.SetDisposed();
        return shared;
    }

    private TValue RunInstalledLoad(Entry entry, Func<TKey, TValue> factory)
    {
        SyncFlight? shared;
        using (EnterKey(entry.Hash))
        {
            shared = entry.Flight as SyncFlight;
            if (shared is null && _disposed != 0)
                shared = ShareInstallationLocked(entry);
            if (shared is null)
            {
                entry.StartPrivateLoad();
                var stripe = ForHash(entry.Hash);
                stripe.Running++;
                stripe.Executing++;
            }
        }

        if (shared is not null)
        {
            StartSyncFlight(shared);
            return shared.Wait();
        }

        long start = 0;
        TValue value;
        try
        {
            if (_counters is not null)
            {
                start = _timeProvider.GetTimestamp();
                RecordCounter(CacheCounterKind.LoadsStarted);
            }
            value = InvokeSyncFactory(factory, entry.StrongKey);
            if (value is null)
                throw new InvalidOperationException("The loading delegate returned a null value.");
        }
        catch (Exception error)
        {
            using (EnterKey(entry.Hash))
                shared = ShareRunningLocked(entry, start);
            CompleteFailure(shared, error, error is OperationCanceledException);
            return shared.Wait();
        }

        return CompletePrivateLoad(entry, value, start);
    }

    private TValue CompletePrivateLoad(Entry entry, TValue value, long start)
    {
        SyncFlight? shared = null;
        bool force = false;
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
                    entry.SetPublication(value, false, 1, 0, TimeSpan.MaxValue);
                    PublishReadyLocked(entry, value, 0);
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
            CompleteSuccess(shared, value);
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
        var flight = ShareInstallationLocked(entry);
        if (_counters is not null)
        {
            flight.LoadStartTimestamp = timestamp;
            flight.StatisticsStarted = 1;
        }
        return flight;
    }
}
