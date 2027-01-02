using System.Diagnostics.CodeAnalysis;
using LoadingCache.Diagnostics;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    internal bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ThrowIfDisposed();

        if (TryReadReady(key, out value))
        {
            return true;
        }

        RecordMiss();
        value = default;
        return false;
    }

    internal ValueTask<TValue> GetAsync(
        TKey key,
        Func<TKey, CancellationToken, Task<TValue>> factory,
        CancellationToken cancellationToken = default
    ) => GetAsync(key, factory, null, cancellationToken);

    internal ValueTask<TValue> GetAsync(
        TKey key,
        Func<TKey, CancellationToken, Task<TValue>> factory,
        Func<TKey, TValue, CancellationToken, Task<TValue>>? reloadFactory,
        CancellationToken cancellationToken = default
    )
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ArgumentNullException.ThrowIfNull(factory);
        ThrowIfDisposed();
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<TValue>(cancellationToken);
        }

        uint hash = _entries.Hash(key);
        if (
            TryReadReady(
                key,
                hash,
                out TValue readyValue,
                out Entry? observed,
                out bool refreshEligible
            )
        )
        {
            if (refreshEligible && reloadFactory is not null)
            {
                StartAutomaticRefresh(observed!, reloadFactory);
            }

            return new ValueTask<TValue>(readyValue!);
        }

        if (observed is not null && TryJoinStarted<AsyncFlight>(observed) is { } joined)
            return WaitForFlight(joined, key, cancellationToken);
        return GetAsyncMiss(key, hash, factory, reloadFactory, cancellationToken);
    }

    // The start claim is irrevocable. A shared flight can be joined at
    // the pending read once we verify membership and the cache epoch.
    // Helpers for a paused installer and recursion checks use the key path.
    private TFlight? TryJoinStarted<TFlight>(Entry entry)
        where TFlight : Flight
    {
        if (
            entry.ReadPendingFlight() is not TFlight { IsRefresh: false } flight
            || Volatile.Read(ref flight.Started) == 0
            || Volatile.Read(ref flight.TerminalClaimed) != 0
            || Volatile.Read(ref entry.Retired)
            || !ReferenceEquals(flight.Epoch, Volatile.Read(ref _epoch))
            || LoadChain.Current is not null
        )
            return null;
        RecordMiss();
        RecordCoalescedWaiter();
        return flight;
    }

    // Keep the flight, fallback and eviction-scope state off a successful hit's stack.
    private ValueTask<TValue> GetAsyncMiss(
        TKey key,
        uint hash,
        Func<TKey, CancellationToken, Task<TValue>> factory,
        Func<TKey, TValue, CancellationToken, Task<TValue>>? reloadFactory,
        CancellationToken cancellationToken
    )
    {
        if (
            !TryResolveMiss(
                key,
                hash,
                null,
                factory,
                out Flight? flight,
                out Entry? installed,
                out ReadyRead read
            )
        )
            return ValueTask.FromException<TValue>(new CacheLoadRejectedException());
        if (installed is not null)
            return RunPrivateAsyncLoad(installed, factory, cancellationToken);
        if (flight is null)
        {
            if (read.RefreshEligible && reloadFactory is not null)
                StartAutomaticRefresh(read.Entry, reloadFactory);
            return new ValueTask<TValue>(read.Value);
        }

        var owner = (AsyncFlight)flight;
        StartAsyncFlight(owner);
        return WaitForFlight(owner, key, cancellationToken);
    }

    internal bool TryGetTask(TKey key, [NotNullWhen(true)] out Task<TValue>? valueTask)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ThrowIfDisposed();

        if (_entries.TryGetValue(key, out Entry? entry))
        {
            // Only a loading mapping can be unready. PublishReady clears
            // Flight with release ordering after the ready snapshot. A
            // lookup that straddles that handoff can use this same entry.
            if (
                !Volatile.Read(ref entry.IsReady)
                && entry.ReadTaskOwner(this) is { IsRefresh: false } pending
            )
            {
                RecordMiss();
                valueTask = pending is AsyncFlight flight ? GetBulkTask(flight, key) : null;
                return valueTask is not null;
            }

            // The task carries its own immutable value. Never pair a task read here
            // with a second value read that could belong to a different publication.
            if (
                _useAtomicResidentReads
                && entry.SharedTask is { IsCompletedSuccessfully: true } task
            )
            {
                valueTask = task;
                RecordHit();
                _policy.OnAccess(entry);
                return true;
            }

            if (
                TryReadReadyLocked(
                    entry,
                    key,
                    out TValue value,
                    out Task<TValue>? sharedTask,
                    out _,
                    out _,
                    materializeSharedTask: true
                )
            )
            {
                valueTask = sharedTask ?? Task.FromResult(value!);
                return true;
            }
        }

        RecordMiss();
        valueTask = null;
        return false;
    }

    internal TValue GetOrAdd(
        TKey key,
        Func<TKey, TValue> factory,
        CancellationToken cancellationToken = default
    ) => GetOrAdd(key, factory, null, cancellationToken);

    internal TValue GetOrAdd(
        TKey key,
        Func<TKey, TValue> factory,
        Func<TKey, TValue, TValue>? reloadFactory,
        CancellationToken cancellationToken = default
    )
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        ArgumentNullException.ThrowIfNull(factory);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        uint hash = _entries.Hash(key);
        if (
            TryReadReady(
                key,
                hash,
                out TValue readyValue,
                out Entry? observed,
                out bool refreshEligible
            )
        )
        {
            if (refreshEligible && reloadFactory is not null)
            {
                StartAutomaticRefresh(observed!, reloadFactory);
            }

            return readyValue!;
        }

        if (observed is not null && TryJoinStarted<SyncFlight>(observed) is { } joined)
            return WaitForBulkSync(joined, key);
        if (_directPublication && observed is null && TryStartPrivate(key, hash) is { } started)
            return RunPrivateLoad(started, factory);
        return GetOrAddMiss(key, hash, factory, reloadFactory);
    }

    // Installing an absent key cannot retire a timed value. The pending
    // identity needs load admission but consumes no policy slots. Claim
    // journal capacity on publication, after user code has returned.
    private Entry? TryStartPrivate(TKey key, uint hash)
    {
        var owners = Volatile.Read(ref _stripes);
        if (owners.Length == 0)
            return null;
        var stripe = owners[StripeIndex(hash, owners.Length)];
        Monitor.Enter(stripe);
        bool grow = false;
        try
        {
            if (
                Volatile.Read(ref _disposed) != 0
                || _entries.HasHashLocked(hash)
                || !TryReserveSingleLoadLocked()
            )
                return null;
            try
            {
                RecordMiss();
                Entry entry = InstallPrivateLocked(key, hash, asynchronous: false);
                grow = _entries.NeedsGrowth(stripe);
                return entry;
            }
            catch
            {
                ReleaseSingleLoadLocked();
                throw;
            }
        }
        finally
        {
            Monitor.Exit(stripe);
            if (grow)
                CheckCapacity(stripe);
        }
    }

    private TValue GetOrAddMiss(
        TKey key,
        uint hash,
        Func<TKey, TValue> factory,
        Func<TKey, TValue, TValue>? reloadFactory
    )
    {
        if (
            !TryResolveMiss(
                key,
                hash,
                factory,
                null,
                out Flight? flight,
                out Entry? installed,
                out ReadyRead read
            )
        )
            throw new CacheLoadRejectedException();
        if (installed is not null)
            return RunPrivateLoad(installed, factory);
        if (flight is null)
        {
            if (read.RefreshEligible && reloadFactory is not null)
                StartAutomaticRefresh(read.Entry, reloadFactory);
            return read.Value;
        }

        var owner = (SyncFlight)flight;
        StartSyncFlight(owner);
        return WaitForBulkSync(owner, key);
    }

    // Both personalities recheck and reserve under the same key owner.
    // Return a ready snapshot, an exact flight to help start, or
    // the entry of a private load already started for this caller. Only a
    // new load can be rejected.
    private bool TryResolveMiss(
        TKey key,
        uint hash,
        Func<TKey, TValue>? syncFactory,
        Func<TKey, CancellationToken, Task<TValue>>? asyncFactory,
        out Flight? flight,
        out Entry? installed,
        out ReadyRead read
    )
    {
        // Strong untimed keys can only return, join, or install a placeholder.
        // None of those operations writes a policy record or evicts an entry.
        // Reserve journal room at publication, after the loader has run.
        int required = HasKeyStripes && !_hasExpiration ? 0 : 1;
        using SynchronousEvictionScope evictionScope =
            required == 0 ? default : BeginSynchronousEvictionScope();
        flight = null;
        installed = null;
        read = default;
        bool created = false;
        bool hit = false;
        RemovalNotification<TKey, TValue>? pendingEviction = null;
        using (EnterKey(hash, required))
        {
            ThrowIfDisposedLocked();
            if (_entries.TryGetLocked(key, hash, out Entry? current))
            {
                if (!current.IsReady)
                    flight = JoinPendingLocked(current);
                else if (TryCaptureReadyLocked(current, key, out read, out var staleCause))
                    hit = true;
                else if (
                    current.RefreshFlight is { } refresh
                    && IsCurrentRefreshFlightLocked(current, refresh)
                )
                    flight = refresh;
                else
                    pendingEviction = RemoveCurrentEntryLocked(current, staleCause);
            }

            if (flight is not null)
            {
                if (LoadChain.Contains(key))
                    throw new LoadingCacheReentrancyException(
                        "A loading delegate attempted to join a flight in its own logical load chain."
                    );
                RecordMiss();
                RecordCoalescedWaiter();
            }
            else if (!hit)
            {
                RecordMiss();
                if (TryReserveSingleLoadLocked())
                {
                    try
                    {
                        // A private load is already started. Listeners run before
                        // its loader and may load this key, so leave them a
                        // flight that they can start.
                        if (
                            (syncFactory is not null ? _deferSyncFlight : _deferAsyncFlight)
                            && !evictionScope.HasPending
                        )
                        {
                            installed = InstallPrivateLocked(key, hash, syncFactory is null);
                        }
                        else
                        {
                            flight = syncFactory is not null
                                ? new SyncFlight(key, _epoch, syncFactory)
                                : new AsyncFlight(key, _epoch, asyncFactory);
                            Entry entry = CreateLoadingEntry(key, flight);
                            entry.InitializePolicyHash(hash);
                            _entries.Insert(entry);
                            RegisterFlightLocked(flight, entry);
                        }
                        created = true;
                    }
                    catch
                    {
                        ReleaseSingleLoadLocked();
                        throw;
                    }
                }
                else
                    RecordCounter(CacheCounterKind.LoadRejections);
            }
        }

        if (pendingEviction is { } notification)
            DispatchSynchronousEviction(notification);
        if (hit)
        {
            evictionScope.Dispatch();
            ApplyReadExpiryUpdate(
                read.Entry,
                key,
                read.Value,
                read.VariableTimestamp,
                read.VariableRevision,
                read.VariableDuration
            );
            RecordHit();
            _policy.OnAccess(read.Entry);
            return true;
        }
        if (created && _testHooks?.AfterFlightInstalled is { } afterInstall)
        {
            evictionScope.Dispatch();
            InvokeInstallationHook(flight!, afterInstall);
        }
        return flight is not null || installed is not null;
    }

    private bool TryCaptureReadyLocked(
        Entry entry,
        TKey key,
        out ReadyRead read,
        out RemovalCause staleCause
    )
    {
        lock (entry.Sync)
        {
            if (
                !IsExpiredForRemovalLocked(entry, out var sample)
                && entry.TryGetValue(out TValue? value)
            )
            {
                if (_fixedExpiration is { TracksAccess: true })
                    TouchWithoutLock(entry, sample.Now);
                read = new ReadyRead(
                    key,
                    entry,
                    value,
                    entry.DeadlineTimestamp,
                    entry.DeadlineRevision,
                    _expiry is null
                        ? TimeSpan.MaxValue
                        : GetRemainingDuration(entry, sample.Now, ExpirationKind.Variable),
                    IsRefreshEligibleLocked(entry, sample)
                );
                staleCause = default;
                return true;
            }
            read = default;
            staleCause =
                (_weakKeys && !entry.TryGetKey(out _)) || (_weakValues && !entry.TryGetValue(out _))
                    ? RemovalCause.Collected
                    : RemovalCause.Expired;
            return false;
        }
    }

    private readonly record struct ReadyRead(
        TKey Key,
        Entry Entry,
        TValue Value,
        long VariableTimestamp,
        long VariableRevision,
        TimeSpan VariableDuration,
        bool RefreshEligible
    );
}
