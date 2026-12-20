using System.Buffers;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using LoadingCache.Diagnostics;
using LoadingCache.ReferenceStorage;

namespace LoadingCache;

/// <summary>
/// Bulk population support for the shared engine.  A bulk operation owns one
/// execution flight and exposes one completion per key to normal cache
/// callers.  This keeps the backend call and execution permit counts separate
/// from the number of keys represented by the operation.
/// </summary>
internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private int _bulkPendingKeyCount;
    private int _bulkGroupCount;
    private readonly int _bulkPendingKeyLimit;
    private readonly int _bulkInputKeyLimit;
    private readonly int _fallbackInputLimit;
    private Dictionary<TKey, long>? _strongBulkMutationVersions;
    private Dictionary<object, long>? _weakBulkMutationVersions;
    private long _bulkMutationSequence;
    private object _bulkMutationLedgerToken = new();
    private const int FallbackBulkInputKeyLimit = 1024;
    private const int MaximumBulkMutationKeys = FallbackBulkInputKeyLimit;

    private int PendingLoadKeyCountLocked() =>
        ReservationCountLocked - _bulkGroupCount + _bulkPendingKeyCount;

    private bool CanReserveFlightsLocked(int pendingKeyCount)
    {
        if (pendingKeyCount <= 0 || pendingKeyCount > _bulkPendingKeyLimit)
        {
            return false;
        }

        if (
            !_supportsBulkLoading
            && _maxConcurrentLoads == int.MaxValue
            && _bulkPendingKeyLimit == int.MaxValue
        )
            return true;
        return ReservationCountLocked < _maxConcurrentLoads
            && PendingLoadKeyCountLocked() <= _bulkPendingKeyLimit - pendingKeyCount;
    }

    private static (int Pending, int Input, int Fallback) ValidateBulkLimits(
        int concurrentLoads,
        int? maxPendingLoadKeys,
        int? maximumBulkKeys
    )
    {
        int pending = maxPendingLoadKeys ?? concurrentLoads;
        int input = maximumBulkKeys ?? pending;
        if (maxPendingLoadKeys is null && maximumBulkKeys.HasValue)
        {
            pending = Math.Max(pending, input);
        }

        if (
            pending <= 0
            || input <= 0
            || (maxPendingLoadKeys.HasValue && maximumBulkKeys.HasValue && input > pending)
        )
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingLoadKeys));
        }

        return (pending, input, maximumBulkKeys ?? FallbackBulkInputKeyLimit);
    }

    /// <summary>
    /// Rotates the bounded mutation ledger after it can no longer represent
    /// every distinct key. Groups attached to the previous token fail closed;
    /// newer groups can continue recording mutations without waiting for an
    /// old non-cooperative loader to retire.
    /// </summary>
    private void RotateBulkMutationLedgerLocked()
    {
        _strongBulkMutationVersions?.Clear();
        _weakBulkMutationVersions?.Clear();
        _bulkMutationSequence = 0;
        _bulkMutationLedgerToken = new object();
    }

    /// <summary>
    /// Sets the mutation sequence for an adversarial overflow test. The test
    /// only uses this seam while a bulk group is active; production paths never
    /// need to manufacture a sequence value.
    /// </summary>
    internal void SetBulkMutationSequenceForTesting(long sequence)
    {
        lock (_gate)
        {
            _bulkMutationSequence = sequence;
        }
    }

    /// <summary>
    /// Records an explicit mutation for exact-key prefetch fencing. The caller
    /// holds the engine gate. Tracking exists only while a bulk group is active
    /// and is bounded so mutation history cannot retain an unbounded key set.
    /// </summary>
    private void RecordBulkMutationLocked(TKey key)
    {
        if (_bulkGroupCount == 0)
        {
            return;
        }

        if (_bulkMutationSequence == long.MaxValue)
        {
            RotateBulkMutationLedgerLocked();
            return;
        }

        long sequence = ++_bulkMutationSequence;
        if (_weakKeys)
        {
            _weakBulkMutationVersions ??= new Dictionary<object, long>(
                WeakKeyObjectComparer<TKey>.Instance
            );
            if (_weakBulkMutationVersions.ContainsKey(key))
            {
                _weakBulkMutationVersions[ReferenceKey<TKey>.CreateWeak(key)] = sequence;
                return;
            }

            if (_weakBulkMutationVersions.Count >= MaximumBulkMutationKeys)
            {
                RotateBulkMutationLedgerLocked();
                return;
            }

            _weakBulkMutationVersions.Add(ReferenceKey<TKey>.CreateWeak(key), sequence);
            return;
        }

        _strongBulkMutationVersions ??= new Dictionary<TKey, long>(Comparer);
        if (_strongBulkMutationVersions.ContainsKey(key))
        {
            _strongBulkMutationVersions[key] = sequence;
            return;
        }

        if (_strongBulkMutationVersions.Count >= MaximumBulkMutationKeys)
        {
            RotateBulkMutationLedgerLocked();
            return;
        }

        _strongBulkMutationVersions.Add(key, sequence);
    }

    private bool IsBulkPrefetchFencedLocked(BulkGroup group, TKey key)
    {
        if (!ReferenceEquals(group.MutationLedgerToken, _bulkMutationLedgerToken))
        {
            return true;
        }

        if (_weakKeys)
        {
            return _weakBulkMutationVersions is not null
                && _weakBulkMutationVersions.TryGetValue(key, out long weakSequence)
                && weakSequence > group.MutationSequence;
        }

        return _strongBulkMutationVersions is not null
            && _strongBulkMutationVersions.TryGetValue(key, out long strongSequence)
            && strongSequence > group.MutationSequence;
    }

    internal IReadOnlyDictionary<TKey, TValue> GetAll(
        IEnumerable<TKey> keys,
        Func<TKey, TValue> singleLoader,
        Func<TKey, TValue, TValue>? reloadFactory,
        Func<IReadOnlyCollection<TKey>, IReadOnlyDictionary<TKey, TValue>>? bulkLoader
    )
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(singleLoader);
        ThrowIfDisposed();
        TKey[] requested = SnapshotBulkKeys(
            keys,
            bulkLoader is null ? _fallbackInputLimit : _bulkInputKeyLimit,
            out BulkKeyIndex<TKey> distinct
        );
        EnsureBulkReentrancy(distinct);

        var result = new BulkSnapshot(requested, distinct);
        if (bulkLoader is null)
        {
            for (int i = 0; i < requested.Length; i++)
                result.Items[i] = GetOrAdd(requested[i], singleLoader, reloadFactory);
            return result;
        }

        BulkPlan plan = InstallBulk(result, bulkLoader, null);
        if (plan.SingleGroup is { } group)
        {
            var owner = (SyncFlight)group.Owner;
            StartSyncFlight(owner);
            owner.Wait();
            return result;
        }

        ApplyBulkReads(plan, reloadFactory, null);
        if (plan.Pending is { } pending)
        {
            StartPendingFlights(plan);
            for (int i = 0; i < pending.Length; i++)
                if (pending[i] is { } flight)
                    result.Items[i] = WaitForBulkSync((SyncFlight)flight, requested[i]);
        }
        return result;
    }

    internal IReadOnlyDictionary<TKey, TValue> GetAllPresent(IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ThrowIfDisposed();
        TKey[] requested = SnapshotBulkKeys(keys, _fallbackInputLimit, out _);
        var result = new Dictionary<TKey, TValue>(
            Math.Min(requested.Length, _entries.ResidentCount),
            Comparer
        );
        foreach (TKey key in requested)
        {
            if (TryGet(key, out TValue? value))
            {
                result[key] = value!;
            }
        }

        return result;
    }

    internal void PutAll(IEnumerable<KeyValuePair<TKey, TValue>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ThrowIfDisposed();
        var snapshot = new List<KeyValuePair<TKey, TValue>>();
        int examined = 0;
        foreach (KeyValuePair<TKey, TValue> pair in values)
        {
            if (++examined > _fallbackInputLimit)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(values),
                    $"A bulk operation cannot examine more than {_fallbackInputLimit} input values."
                );
            }

            ArgumentNullException.ThrowIfNull(pair.Key);
            ArgumentNullException.ThrowIfNull(pair.Value);
            snapshot.Add(pair);
        }

        foreach (KeyValuePair<TKey, TValue> pair in snapshot)
        {
            Put(pair.Key, pair.Value);
        }
    }

    internal ValueTask<IReadOnlyDictionary<TKey, TValue>> GetAllAsync(
        Func<TKey, CancellationToken, Task<TValue>> singleLoader,
        Func<TKey, TValue, CancellationToken, Task<TValue>>? reloadFactory,
        Func<
            IReadOnlyCollection<TKey>,
            CancellationToken,
            Task<IReadOnlyDictionary<TKey, TValue>>
        >? bulkLoader,
        IEnumerable<TKey> keys,
        CancellationToken cancellationToken
    )
    {
        // Only sequential fallback needs the engine to issue future loads.
        // Once a real batch starts, waiters retain their own result and tasks.
        try
        {
            ArgumentNullException.ThrowIfNull(singleLoader);
            ArgumentNullException.ThrowIfNull(keys);
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            TKey[] requested = SnapshotBulkKeys(
                keys,
                bulkLoader is null ? _fallbackInputLimit : _bulkInputKeyLimit,
                out BulkKeyIndex<TKey> distinct
            );
            EnsureBulkReentrancy(distinct);
            var result = new BulkSnapshot(requested, distinct);
            if (bulkLoader is null)
                return LoadIndividuallyAsync(
                    result,
                    singleLoader,
                    reloadFactory,
                    cancellationToken
                );

            var plan = InstallBulk(result, null, bulkLoader);
            if (plan.SingleGroup is { } group)
            {
                var owner = (AsyncFlight)group.Owner;
                StartAsyncFlight(owner);
                return owner.TryGetResult(out _)
                    ? new(result)
                    : WaitForGroupAsync(result, owner.SharedTask, cancellationToken);
            }

            ApplyBulkReads(plan, null, reloadFactory);
            if (plan.Pending is null)
                return new(result);

            StartPendingFlights(plan);
            return WaitForKeysAsync(plan, cancellationToken);
        }
        catch (OperationCanceledException canceled)
        {
            return ValueTask.FromCanceled<IReadOnlyDictionary<TKey, TValue>>(
                LoadCompletion<TValue>.CancellationTokenFor(canceled)
            );
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<IReadOnlyDictionary<TKey, TValue>>(exception);
        }
    }

    private async ValueTask<IReadOnlyDictionary<TKey, TValue>> LoadIndividuallyAsync(
        BulkSnapshot result,
        Func<TKey, CancellationToken, Task<TValue>> loader,
        Func<TKey, TValue, CancellationToken, Task<TValue>>? reloadFactory,
        CancellationToken cancellationToken
    )
    {
        for (int i = 0; i < result.Count; i++)
            result.Items[i] = await GetAsync(
                    result.OrderedKeys[i],
                    loader,
                    reloadFactory,
                    cancellationToken
                )
                .ConfigureAwait(false);
        return result;
    }

    private static async ValueTask<IReadOnlyDictionary<TKey, TValue>> WaitForGroupAsync(
        BulkSnapshot result,
        Task<TValue> owner,
        CancellationToken cancellationToken
    )
    {
        await owner.WaitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static async ValueTask<IReadOnlyDictionary<TKey, TValue>> WaitForKeysAsync(
        BulkPlan plan,
        CancellationToken cancellationToken
    )
    {
        var result = plan.Request;
        var pending = plan.Pending!;
        var waits = new Task<TValue>[plan.PendingCount];
        int next = 0;
        for (int i = 0; i < pending.Length; i++)
            if (pending[i] is { } flight)
                waits[next++] = GetBulkTask((AsyncFlight)flight, result.OrderedKeys[i]);

        // Do not leave a cancelled aggregate attached to shared work.
        if (cancellationToken.CanBeCanceled)
            for (int i = 0; i < waits.Length; i++)
                waits[i] = waits[i].WaitAsync(cancellationToken);

        TValue[] values = await Task.WhenAll(waits).ConfigureAwait(false);
        next = 0;
        for (int i = 0; i < pending.Length; ++i)
            if (pending[i] is not null)
                result.Items[i] = values[next++];
        return result;
    }

    private TKey[] SnapshotBulkKeys(IEnumerable<TKey> keys, int limit, out BulkKeyIndex<TKey> seen)
    {
        seen = BulkKeyIndex<TKey>.Capture(keys, limit, Comparer);
        return seen.Keys;
    }

    private BulkPlan InstallBulk(
        BulkSnapshot request,
        Func<IReadOnlyCollection<TKey>, IReadOnlyDictionary<TKey, TValue>>? sync,
        Func<
            IReadOnlyCollection<TKey>,
            CancellationToken,
            Task<IReadOnlyDictionary<TKey, TValue>>
        >? asyncLoader
    )
    {
        if (!_supportsBulkLoading)
            throw new InvalidOperationException(
                "This cache was constructed without a bulk loader capability."
            );

        var plan = new BulkPlan(request);
        try
        {
            using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                CollectBulkStateLocked(plan);
                if (plan.OwnedCount == 0)
                    return plan;

                EnsureBulkCapacityLocked(plan.OwnedCount);
                var (owned, index) = plan.PrepareOwnedKeys();
                var group = new BulkGroup(
                    owned,
                    _epoch,
                    _bulkMutationSequence,
                    _bulkMutationLedgerToken,
                    index
                );
                group.Owner = sync is not null
                    ? new BulkSyncFlight(group, sync)
                    : new BulkAsyncFlight(group, asyncLoader!);

                // All fallible user hashes precede installation. Even a late
                // comparer exception cannot leave a partially installed batch.
                for (int i = 0; i < owned.Length; ++i)
                {
                    Entry entry = CreateEntry(owned[i]);
                    entry.Flight = group.Owner;
                    entry.InitializePolicyHash(_entries.Hash(owned[i]));
                    group.Entries[i] = entry;
                }

                plan.AssignOwner(group);
                _entries.Reserve(owned.Length);
                foreach (Entry entry in group.Entries)
                    _entries.Insert(entry);
                RegisterFlightLocked(group.Owner);
                _bulkPendingKeyCount += owned.Length;
                _bulkGroupCount++;
                return plan;
            }
        }
        catch
        {
            plan.ReturnAccesses();
            throw;
        }
    }

    private void CollectBulkStateLocked(BulkPlan plan)
    {
        TKey[] requested = plan.Request.OrderedKeys;
        int hits = 0;
        try
        {
            for (int i = 0; i < requested.Length; i++)
            {
                TKey key = requested[i];
                if (_entries.TryGetValue(key, out Entry? current))
                {
                    if (Volatile.Read(ref current.IsReady))
                    {
                        if (_useAtomicResidentReads)
                        {
                            // Exact map membership is stable under the engine gate. Retain
                            // only the token needed for policy replay outside that gate.
                            plan.AtomicAccesses ??= ArrayPool<Entry>.Shared.Rent(
                                Math.Min(requested.Length, _entries.ResidentCount)
                            );
                            plan.Request.Items[i] = current.ReadStrongValueAtomic();
                            plan.AtomicAccesses[plan.AccessCount++] = current;
                            hits++;
                            continue;
                        }
                        if (
                            TryCaptureReadyLocked(
                                current,
                                key,
                                out ReadyRead read,
                                out var staleCause
                            )
                        )
                        {
                            plan.Request.Items[i] = read.Value;
                            (plan.ReadyReads ??= []).Add(read);
                            hits++;
                            continue;
                        }
                        if (
                            current.RefreshFlight is { } refresh
                            && IsCurrentRefreshFlightLocked(current, refresh)
                        )
                        {
                            plan.Join(i, refresh);
                            continue;
                        }

                        RemoveCurrentEntryLocked(current, staleCause);
                    }
                    else
                    {
                        plan.Join(i, JoinPendingLocked(current));
                        continue;
                    }
                }

                // The leading cold prefix is already present in the private
                // request array. Record only cold keys after the first gap.
                if (plan.OwnedCount != i)
                    (plan.OwnedTail ??= []).Add(i);
                plan.OwnedCount++;
            }
        }
        finally
        {
            if (_counters is not null)
            {
                if (hits > 0)
                    RecordCounter(CacheCounterKind.Hits, hits);
                if (plan.PendingCount + plan.OwnedCount > 0)
                    RecordCounter(CacheCounterKind.Misses, plan.PendingCount + plan.OwnedCount);
                if (plan.PendingCount > 0)
                    RecordCounter(CacheCounterKind.CoalescedWaiters, plan.PendingCount);
            }
        }
    }

    private void ApplyBulkReads(
        BulkPlan plan,
        Func<TKey, TValue, TValue>? sync,
        Func<TKey, TValue, CancellationToken, Task<TValue>>? asyncLoader
    )
    {
        try
        {
            if (plan.AtomicAccesses is { } entries)
            {
                _policy.OnBulkAccess(entries, plan.AccessCount);
                return;
            }
            if (plan.ReadyReads is null)
                return;

            foreach (ReadyRead read in plan.ReadyReads)
            {
                ApplyReadExpiryUpdate(
                    read.Entry,
                    read.Key,
                    read.Value,
                    read.VariableTimestamp,
                    read.VariableRevision,
                    read.VariableDuration
                );
                _policy.OnAccess(read.Entry);
                if (!read.RefreshEligible)
                    continue;
                if (sync is not null)
                    StartAutomaticRefresh(read.Entry, sync);
                else if (asyncLoader is not null)
                    StartAutomaticRefresh(read.Entry, asyncLoader);
            }
        }
        catch
        {
            StartPendingFlights(plan);
            throw;
        }
        finally
        {
            plan.ReturnAccesses();
        }
    }

    private void StartPendingFlights(BulkPlan plan)
    {
        if (plan.Pending is not { } pending)
            return;

        // Help earlier owners before invoking a newly reserved loader. A
        // start CAS already arbitrates all helpers for the same flight.
        foreach (Flight? flight in pending)
            if (
                flight is not null
                && !ReferenceEquals(flight, plan.Owner)
                && Volatile.Read(ref flight.Started) == 0
            )
                Start(flight);
        if (plan.Owner is not null)
            Start(plan.Owner);

        void Start(Flight flight)
        {
            if (flight is SyncFlight sync)
                StartSyncFlight(sync);
            else
                StartAsyncFlight((AsyncFlight)flight);
        }
    }

    private void EnsureBulkReentrancy(BulkKeyIndex<TKey> requested)
    {
        if (LoadChainContext.Overlaps(this, requested, LoadChainContext.Current))
        {
            throw new LoadingCacheReentrancyException(
                "A bulk loading delegate attempted to await an equivalent key in its own logical load chain."
            );
        }
    }

    private void EnsureBulkCapacityLocked(int ownedKeyCount)
    {
        if (!CanReserveFlightsLocked(ownedKeyCount))
        {
            throw new CacheLoadRejectedException();
        }
    }

    private TValue InvokeSyncBulk(BulkSyncFlight flight)
    {
        BulkGroup group = flight.Group;
        var parent = EnterBulkLoadChain(group);
        try
        {
            RecordCounter(CacheCounterKind.BulkLoads);
            var values = flight.Loader(group.LoaderKeys)
                ?? throw new InvalidOperationException("The bulk loading delegate returned null.");
            return PrepareBulkResult(group, values, _bulkInputKeyLimit, _weigher, _expiry);
        }
        finally
        {
            LoadChainContext.Current = parent;
        }
    }

    private Task<TValue> InvokeAsyncBulk(
        BulkAsyncFlight flight,
        CancellationToken cancellationToken
    )
    {
        var parent = EnterBulkLoadChain(flight.Group);
        try
        {
            RecordCounter(CacheCounterKind.BulkLoads);
            return ExecuteAsyncBulk(
                flight,
                _bulkInputKeyLimit,
                _weigher,
                _expiry,
                cancellationToken
            );
        }
        finally
        {
            LoadChainContext.Current = parent;
        }
    }

    // The backend may never finish. Carry only the validation inputs across
    // the await. A live waiter can still receive its own key after collection.
    private static async Task<TValue> ExecuteAsyncBulk(
        BulkAsyncFlight flight,
        int limit,
        Func<TKey, TValue, long>? weigher,
        IExpiry<TKey, TValue>? expiry,
        CancellationToken cancellationToken
    )
    {
        var operation = flight.Loader(flight.Group.LoaderKeys, cancellationToken)
            ?? throw new InvalidOperationException("The bulk loading delegate returned null.");
        var values = await operation.ConfigureAwait(false);
        return PrepareBulkResult(flight.Group, values, limit, weigher, expiry);
    }

    private LoadChainContext.Node? EnterBulkLoadChain(BulkGroup group)
    {
        var parent = LoadChainContext.Current;
        // A helper can start this flight from a different logical parent.
        // Validate every owned key before installing the new context.
        if (parent is not null)
            foreach (var key in group.OwnedKeys)
                if (LoadChainContext.Contains(this, key, parent))
                    throw new LoadingCacheReentrancyException(
                        "A loading delegate attempted to start an equivalent key in its own logical load chain."
                    );
        LoadChainContext.Current = new LoadChainContext.BulkNode<TKey>(
            LoadChainIdentity,
            group.OwnedKeys,
            group.Positions,
            parent
        );
        return parent;
    }

    private static TValue PrepareBulkResult(
        BulkGroup group,
        IReadOnlyDictionary<TKey, TValue> values,
        int limit,
        Func<TKey, TValue, long>? weigher,
        IExpiry<TKey, TValue>? expiry
    )
    {
        // The loader can enumerate once and in any order. Validate everything
        // before running callbacks. Even a cancelled owner cannot expose this
        // array until the group successfully signals completion.
        int count = 0;
        int matched = 0;
        bool[]? seen = null;
        HashSet<TKey>? extras = null;
        TValue[] output = group.Values;
        List<BulkPublication>? publications =
            weigher is not null || expiry is not null ? new(output.Length) : null;
        foreach (var (key, value) in values)
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(value);
            if (count == limit)
                throw new InvalidOperationException(
                    $"A bulk loader returned more than {limit} distinct keys."
                );

            if (group.Positions.TryGetValue(key, out int index))
            {
                // Until the first permutation, [0, matched) is exactly the
                // set of owned keys seen so far, including across prefetches.
                if (seen is null && index != matched)
                {
                    seen = new bool[output.Length];
                    Array.Fill(seen, true, 0, matched);
                }
                if (seen is not null)
                {
                    if (seen[index])
                        throw DuplicateBulkKey();
                    seen[index] = true;
                }
                output[index] = value;
                matched++;
            }
            else
            {
                if (!(extras ??= new HashSet<TKey>(group.Positions.Comparer)).Add(key))
                    throw DuplicateBulkKey();
                index = -1;
            }

            // The ordered prefix needs only the final value array. Record
            // the suffix in loader order once it differs, or the entire
            // sequence when a callback needs the loader's actual key.
            if (publications is null && index == count)
                group.OrderedPrefix++;
            else
                (publications ??= new(output.Length - count)).Add(new(key, value, index));
            count++;
        }

        if (matched != output.Length)
            throw new InvalidOperationException(
                "A bulk loader did not return every requested cold key."
            );

        foreach (ref var item in CollectionsMarshal.AsSpan(publications))
        {
            item.Weight = ComputeWeight(item.Key, item.Value, weigher);
            item.Duration = ComputeCreateDuration(item.Key, item.Value, expiry);
        }
        group.Publications = publications;
        return output[0];

        static InvalidOperationException DuplicateBulkKey() =>
            new("A bulk loader returned duplicate comparer-equivalent keys.");
    }

    /// <summary>
    /// Handles the final publication for a bulk owner.  It is called by the
    /// ordinary completion path before that path computes a single-key weight,
    /// so each bulk result invokes user callbacks once.
    /// </summary>
    private bool TryCompleteBulkSuccess(Flight flight, TValue leaderValue) =>
        GetBulkGroup(flight) is { } group && CompleteBulkSuccessCore(group, leaderValue);

    private bool CompleteBulkSuccessCore(BulkGroup group, TValue leaderValue)
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool claimed = Interlocked.CompareExchange(ref group.Owner.TerminalClaimed, 1, 0) == 0;
        if (!claimed)
        {
            RetireFlight(group.Owner, underlyingCompleted: true);
            return true;
        }

        try
        {
            lock (_gate)
            {
                bool canPublish =
                    _disposed == 0
                    && group.Epoch == _epoch
                    && Volatile.Read(ref group.Owner.PublishRevoked) == 0;
                if (canPublish)
                {
                    // No other structural writer can consume this capacity
                    // before the group releases the gate. A prefetch may
                    // replace an absent key and therefore takes the normal path.
                    WindowTinyLfuEnginePolicy? fill =
                        group.OrderedPrefix + (group.Publications?.Count ?? 0)
                            == group.Entries.Length
                        && _deferWriteMaintenance
                        && !_requiresReadTime
                        && !_weakKeys
                        && !_weakValues
                        && _testHooks?.BeforeReadyPublish is null
                        && _testHooks?.BeforeEntryPublicationCommit is null
                        && _policy.TryBeginFillLocked(group.Entries.Length)
                            ? _policy
                            : null;
                    for (int i = 0; i < group.OrderedPrefix; i++)
                        PublishBulkEntryLocked(
                            group,
                            i,
                            group.Values[i],
                            1,
                            TimeSpan.MaxValue,
                            fill
                        );
                    foreach (ref var publication in CollectionsMarshal.AsSpan(group.Publications))
                    {
                        if (publication.OwnedIndex >= 0)
                            PublishBulkEntryLocked(
                                group,
                                publication.OwnedIndex,
                                publication.Value,
                                publication.Weight,
                                publication.Duration,
                                fill
                            );
                        else if (!IsBulkPrefetchFencedLocked(group, publication.Key))
                            PublishBulkPrefetchLocked(ref publication);
                    }
                }

                RecordFlightResult(group.Owner, CacheCounterKind.LoadSuccesses);
            }

            RequestExpirationTimer();
            evictionScope.Dispatch();
            CompleteBulkResults(group, leaderValue);
            CompletePromise(group.Owner, leaderValue);
            return true;
        }
        catch (Exception exception)
        {
            evictionScope.Dispatch();
            RecordFlightResult(group.Owner, CacheCounterKind.LoadFailures);
            FailBulkGroup(group, exception);
            CompletePromise(group.Owner, default!, exception);
            return true;
        }
    }

    private void PublishBulkEntryLocked(
        BulkGroup group,
        int index,
        TValue value,
        long weight,
        TimeSpan duration,
        WindowTinyLfuEnginePolicy? fill
    )
    {
        Entry entry = group.Entries[index];
        if (
            entry.Retired
            || !ReferenceEquals(entry.Flight, group.Owner)
            || !_entries.IsCurrent(entry)
        )
            return;
        long timestamp = GetPublicationTimestamp();
        if (fill is not null)
        {
            // A placeholder has never been ready. The ready release publishes
            // its first complete snapshot. Bulk-capable replacements take the
            // engine gate, and this group has no mutable time metadata.
            entry.SetPublication(value, false, 1, timestamp, duration);
            _entries.PublishReady(entry);
            fill.FillOneLocked(entry);
            return;
        }
        lock (entry.Sync)
        {
            entry.PublicationPending = true;
            entry.SetPublication(value, _weakValues, weight, timestamp, duration);
            // Clear the owner's leader task before publication. The first
            // resident task lookup creates a stable task for this key's value.
            entry.SharedTask = null;
            PublishReadyLocked(entry, value, timestamp);
        }
    }

    private void PublishBulkPrefetchLocked(ref BulkPublication publication)
    {
        uint hash = _entries.Hash(publication.Key);
        if (!_entries.TryGetValue(publication.Key, hash, out _))
            PublishNewEntryLocked(
                publication.Key,
                hash,
                publication.Value,
                publication.Weight,
                publication.Duration,
                null
            );
    }

    private static void CompleteBulkResults(BulkGroup group, TValue leaderValue)
    {
        lock (group)
        {
            if (group.PromisesCompleted)
                return;

            // Positions refer to validated, engine-owned arrays. There is
            // no user comparer, enumeration, or other external work here.
            if (group.Waiters is { } waiters)
            {
                foreach (var (position, promise) in waiters)
                    promise.TrySetResult(group.Values[position]);
            }

            group.Owner.SetResult(leaderValue);
            group.PromisesCompleted = true;
        }
    }

    private void FailBulkGroup(BulkGroup group, Exception exception)
    {
        lock (group)
        {
            if (group.PromisesCompleted)
            {
                return;
            }
        }

        // Never nest the group completion gate with the engine gate. The backend
        // terminal claim still excludes competing backend outcomes; disposal may
        // independently complete the group while this exact-owner cleanup runs.
        lock (_gate)
        {
            for (int i = 0; i < group.Entries.Length; ++i)
            {
                Entry entry = group.Entries[i];
                if (entry.Retired || !_entries.IsCurrent(entry))
                    continue;

                lock (entry.Sync)
                {
                    // This group created each placeholder and can publish it
                    // only once. Every replacement or refresh on the same
                    // mapping has advanced past that initial value revision.
                    if (!ReferenceEquals(entry.Flight, group.Owner) && !entry.HasInitialPublication)
                        continue;

                    _testHooks?.BeforeEntryPublicationCommit?.Invoke(entry.Sync);
                    RemoveCurrentEntryLocked(entry);
                }
            }
        }

        CompleteBulkFailure(group, exception);
    }

    private static void CompleteBulkFailure(BulkGroup group, Exception exception)
    {
        lock (group)
        {
            if (group.PromisesCompleted)
            {
                return;
            }

            if (group.Waiters is { } waiters)
            {
                foreach (var promise in waiters.Values)
                {
                    if (exception is OperationCanceledException canceled)
                    {
                        promise.TrySetCanceled(
                            LoadCompletion<TValue>.CancellationTokenFor(canceled)
                        );
                    }
                    else
                    {
                        promise.TrySetException(exception);
                        _ = promise.Task.Exception;
                    }
                }
            }

            group.Owner.SetError(
                exception,
                exception is OperationCanceledException && group.Owner is AsyncFlight
            );
            group.PromisesCompleted = true;
        }
    }

    private static Task<TValue> GetBulkTask(AsyncFlight flight, TKey key)
    {
        if (
            flight is BulkAsyncFlight { Group: var group }
            && group.Positions.TryGetValue(key, out int index)
        )
        {
            // A complete batch caller needs only the owner. Create per-key
            // tasks on demand for overlapping reads and mixed requests.
            lock (group)
            {
                if (group.Waiters is { } waiters && waiters.TryGetValue(index, out var pending))
                    return pending.Task;
                if (group.PromisesCompleted && !flight.SharedTask.IsCompletedSuccessfully)
                    return flight.SharedTask;

                var source = new TaskCompletionSource<TValue>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                (group.Waiters ??= []).Add(index, source);
                if (group.PromisesCompleted)
                    source.SetResult(group.Values[index]);
                return source.Task;
            }
        }

        return flight.SharedTask;
    }

    private static ValueTask<TValue> WaitForFlight(
        AsyncFlight flight,
        TKey key,
        CancellationToken cancellationToken
    )
    {
        if (flight is not BulkAsyncFlight && flight.TryGetResult(out TValue? value))
            return flight.ExistingTask is { } shared
                ? new ValueTask<TValue>(shared)
                : new ValueTask<TValue>(value);
        Task<TValue> task = GetBulkTask(flight, key);
        return cancellationToken.CanBeCanceled
            ? new ValueTask<TValue>(task.WaitAsync(cancellationToken))
            : new ValueTask<TValue>(task);
    }

    private static TValue WaitForBulkSync(SyncFlight flight, TKey key)
    {
        TValue leaderValue = flight.Wait();
        if (
            flight is BulkSyncFlight { Group: var group }
            && group.Positions.TryGetValue(key, out int index)
        )
        {
            return group.Values[index];
        }

        return leaderValue;
    }

    private static BulkGroup? GetBulkGroup(Flight flight) =>
        flight switch
        {
            BulkAsyncFlight asyncOwner => asyncOwner.Group,
            BulkSyncFlight syncOwner => syncOwner.Group,
            _ => null,
        };

    private void FailBulkFlight(Flight flight, Exception exception)
    {
        if (GetBulkGroup(flight) is { } group)
            FailBulkGroup(group, exception);
    }

    // Only TryRetireFlightLocked calls this. The registry slot is the once
    // fence and the last active group releases all mutation history.
    private void RetireBulkFlightLocked(Flight flight)
    {
        if (GetBulkGroup(flight) is not { } group)
            return;

        _bulkPendingKeyCount -= group.OwnedKeys.Length;
        if (--_bulkGroupCount != 0)
            return;
        _strongBulkMutationVersions?.Clear();
        _weakBulkMutationVersions?.Clear();
        _bulkMutationSequence = 0;
    }

    private static bool CompleteBulkDisposed(Flight flight)
    {
        BulkGroup? group = GetBulkGroup(flight);
        if (group is null)
        {
            return false;
        }

        // Backend arbitration does not mean its promises are already terminal:
        // a successful owner can still be inside a slow eviction callback.
        // Disposal terminates any unfinished group without waiting for that code.
        Interlocked.CompareExchange(ref flight.TerminalClaimed, 1, 0);
        Volatile.Write(ref flight.PublishRevoked, 1);
        CompleteBulkFailure(group, new ObjectDisposedException(nameof(LoadingCache)));
        return true;
    }

    private sealed class BulkSyncFlight(
        BulkGroup group,
        Func<IReadOnlyCollection<TKey>, IReadOnlyDictionary<TKey, TValue>> loader
    ) : SyncFlight(group.OwnedKeys[0], group.Epoch, null)
    {
        internal BulkGroup Group { get; } = group;
        internal Func<
            IReadOnlyCollection<TKey>,
            IReadOnlyDictionary<TKey, TValue>
        > Loader { get; } = loader;
    }

    private sealed class BulkAsyncFlight(
        BulkGroup group,
        Func<
            IReadOnlyCollection<TKey>,
            CancellationToken,
            Task<IReadOnlyDictionary<TKey, TValue>>
        > loader
    ) : AsyncFlight(group.OwnedKeys[0], group.Epoch, null)
    {
        internal BulkGroup Group { get; } = group;
        internal Func<
            IReadOnlyCollection<TKey>,
            CancellationToken,
            Task<IReadOnlyDictionary<TKey, TValue>>
        > Loader { get; } = loader;
    }

    // Return only immutable request data and the values in caller order.
    // Do not expose the arrays, mutable index, flights or publication records.
    private sealed class BulkSnapshot(TKey[] keys, BulkKeyIndex<TKey> positions)
        : IReadOnlyDictionary<TKey, TValue>
    {
        internal readonly TKey[] OrderedKeys = keys;
        internal readonly BulkKeyIndex<TKey> Positions = positions;
        internal readonly TValue[] Items = new TValue[keys.Length];

        public int Count => OrderedKeys.Length;
        public TValue this[TKey key] => Items[Positions[key]];

        public bool ContainsKey(TKey key) => Positions.ContainsKey(key);

        public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
        {
            if (Positions.TryGetValue(key, out int index))
            {
                value = Items[index];
                return true;
            }
            value = default;
            return false;
        }

        public IEnumerable<TKey> Keys
        {
            get
            {
                foreach (TKey key in OrderedKeys)
                    yield return key;
            }
        }

        public IEnumerable<TValue> Values
        {
            get
            {
                foreach (TValue value in Items)
                    yield return value;
            }
        }

        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
        {
            for (int i = 0; i < OrderedKeys.Length; ++i)
                yield return new(OrderedKeys[i], Items[i]);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class BulkPlan(BulkSnapshot request)
    {
        internal readonly BulkSnapshot Request = request;
        internal Entry[]? AtomicAccesses;
        internal int AccessCount;

        internal void ReturnAccesses()
        {
            if (AtomicAccesses is not { } entries)
                return;
            AtomicAccesses = null;
            ArrayPool<Entry>.Shared.Return(entries, clearArray: true);
        }

        internal List<ReadyRead>? ReadyReads;
        internal Flight?[]? Pending;
        internal int PendingCount;
        internal int OwnedCount;
        internal List<int>? OwnedTail;
        internal BulkGroup? SingleGroup;
        internal Flight? Owner;

        internal void Join(int index, Flight flight)
        {
            (Pending ??= new Flight?[Request.Count])[index] = flight;
            PendingCount++;
        }

        internal void AssignOwner(BulkGroup group)
        {
            if (OwnedCount == Request.Count)
            {
                group.Values = Request.Items;
                SingleGroup = group;
                return;
            }
            group.Values = new TValue[OwnedCount];
            Owner = group.Owner;
            int prefix = OwnedCount - (OwnedTail?.Count ?? 0);
            for (int i = 0; i < prefix; ++i)
                Join(i, group.Owner);
            if (OwnedTail is not null)
                foreach (int i in OwnedTail)
                    Join(i, group.Owner);
        }

        internal (TKey[] Keys, BulkKeyIndex<TKey> Index) PrepareOwnedKeys()
        {
            if (OwnedCount == Request.Count)
                return (Request.OrderedKeys, Request.Positions);

            int prefix = OwnedCount - (OwnedTail?.Count ?? 0);
            var owned = new TKey[OwnedCount];
            Array.Copy(Request.OrderedKeys, owned, prefix);
            if (OwnedTail is not null)
                foreach (int position in OwnedTail)
                    owned[prefix++] = Request.OrderedKeys[position];

            var index = BulkKeyIndex<TKey>.FromDistinct(owned, Request.Positions.Comparer);
            return (owned, index);
        }
    }

    private struct BulkPublication(TKey key, TValue value, int ownedIndex)
    {
        internal int OwnedIndex { get; } = ownedIndex;
        internal TKey Key { get; } = key;
        internal TValue Value { get; } = value;
        internal long Weight;
        internal TimeSpan Duration;
    }

    // A loader may retain its input. Expose neither the backing array nor
    // the dictionary with its comparer or a reference to the loading group.
    private sealed class LoaderInput(TKey[] keys) : IReadOnlyCollection<TKey>, ICollection
    {
        // LINQ can pre-size a result dictionary from ICollection.Count.
        // Never expose the input array through the collection's SyncRoot.
        public int Count => keys.Length;
        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => this;

        void ICollection.CopyTo(Array array, int index) => keys.CopyTo(array, index);

        public IEnumerator<TKey> GetEnumerator() => ((IEnumerable<TKey>)keys).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class BulkGroup(
        TKey[] ownedKeys,
        long epoch,
        long mutationSequence,
        object mutationLedgerToken,
        BulkKeyIndex<TKey> index
    )
    {
        internal TKey[] OwnedKeys { get; } = ownedKeys;
        internal BulkKeyIndex<TKey> Positions { get; } = index;
        internal IReadOnlyCollection<TKey> LoaderKeys { get; } = new LoaderInput(ownedKeys);
        internal Entry[] Entries { get; } = new Entry[ownedKeys.Length];
        internal long Epoch { get; } = epoch;
        internal long MutationSequence { get; } = mutationSequence;
        internal object MutationLedgerToken { get; } = mutationLedgerToken;

        // Installed together with the owner before publication of the
        // first placeholder. Only the backend writes until completion.
        internal TValue[] Values = null!;
        internal int OrderedPrefix;
        internal List<BulkPublication>? Publications;
        internal bool PromisesCompleted;
        internal Flight Owner { get; set; } = null!;
        internal Dictionary<int, TaskCompletionSource<TValue>>? Waiters;
    }
}
