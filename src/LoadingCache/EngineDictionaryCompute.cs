namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private enum DictionaryTransformState
    {
        Missing,
        Present,
        Pending,
    }

    private static readonly AsyncLocal<DictionaryTransformNode?> TransformContext = new();

    internal TValue DictionaryAddOrUpdate(
        TKey key,
        Func<TKey, TValue> addValueFactory,
        Func<TKey, TValue, TValue> updateValueFactory
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(addValueFactory);
        ArgumentNullException.ThrowIfNull(updateValueFactory);

        CacheMutation<TValue> mutation = DictionaryComputeCore(key, (currentKey, current) =>
            CacheMutation.Set(
                current.HasValue
                    ? updateValueFactory(currentKey, current.Value)
                    : addValueFactory(currentKey)
            )
        );
        return mutation.Value;
    }

    internal CacheMutation<TValue> DictionaryCompute(
        TKey key,
        Func<TKey, CacheValue<TValue>, CacheMutation<TValue>> transform
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(transform);

        return DictionaryComputeCore(key, transform);
    }

    internal CacheMutation<TValue> DictionaryComputeIfPresent(
        TKey key,
        Func<TKey, TValue, CacheMutation<TValue>> transform
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(transform);

        return DictionaryComputeCore(
            key,
            (currentKey, current) =>
                current.HasValue
                    ? transform(currentKey, current.Value)
                    : CacheMutation.Keep<TValue>(),
            onlyIfPresent: true
        );
    }

    internal TValue DictionaryMerge(
        TKey key,
        TValue value,
        Func<TValue, TValue, TValue> mergeFactory
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(mergeFactory);

        CacheMutation<TValue> mutation = DictionaryComputeCore(key, (_, current) =>
            CacheMutation.Set(current.HasValue ? mergeFactory(current.Value, value) : value)
        );
        return mutation.Value;
    }

    private CacheMutation<TValue> DictionaryComputeCore(
        TKey key,
        Func<TKey, CacheValue<TValue>, CacheMutation<TValue>> transform,
        bool onlyIfPresent = false
    )
    {
        DictionaryTransformNode? parent = EnterDictionaryTransform(key);
        DictionaryTransformNode scope = TransformContext.Value!;
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        try
        {
            while (true)
            {
                MutationSnapshot snapshot = CaptureMutationSnapshot(key);
                DictionaryTransformState state = snapshot.State;
                if (
                    onlyIfPresent
                    && state is DictionaryTransformState.Missing or DictionaryTransformState.Pending
                )
                {
                    return CacheMutation.Keep<TValue>();
                }

                CacheValue<TValue> current =
                    state == DictionaryTransformState.Present
                        ? CacheValue.Present(snapshot.Value!)
                        : CacheValue.Missing<TValue>();
                CacheMutation<TValue> mutation = transform(key, current);
                if (Volatile.Read(ref scope.SelfMutation) != 0)
                {
                    throw new LoadingCacheReentrancyException(
                        "A dictionary transform mutated its equivalent key before returning."
                    );
                }
                ValidateDictionaryMutation(mutation);

                long weight = 0;
                TimeSpan duration = TimeSpan.MaxValue;
                if (mutation.Kind == CacheMutationKind.Set)
                {
                    TValue nextValue = mutation.Value;
                    weight = ComputeWeight(key, nextValue);
                    duration =
                        state == DictionaryTransformState.Present
                            ? ComputeUpdateDuration(key, nextValue, snapshot.Duration)
                            : ComputeCreateDuration(key, nextValue);
                }

                if (Volatile.Read(ref scope.SelfMutation) != 0)
                {
                    throw new LoadingCacheReentrancyException(
                        "A dictionary transform mutated its equivalent key before publication."
                    );
                }

                if (TryApplyMutation(key, snapshot, mutation, weight, duration))
                    return mutation;
            }
        }
        finally
        {
            Volatile.Write(ref scope.Active, 0);
            TransformContext.Value = parent;
            evictionScope.Dispatch();
        }
    }

    private readonly record struct MutationSnapshot(
        DictionaryTransformState State,
        Entry? Entry,
        long Epoch,
        long PublicationRevision,
        long DeadlineRevision,
        uint Hash,
        object? MissingObservation,
        TValue? Value,
        TimeSpan Duration
    );

    // Capture an exact input for callbacks. The user code runs after both
    // locks are released. A pending load is distinct from an absent key.
    private MutationSnapshot CaptureMutationSnapshot(TKey key, bool requireMissingHistory = true)
    {
        ThrowIfDisposed();
        uint hash = _entries.Hash(key);
        if (!requireMissingHistory)
        {
            // A create duration depends on the proposed value. A directory
            // miss is enough to start its callback. Commit still checks the
            // epoch and absence under key ownership, including a racing load.
            long epoch = Volatile.Read(ref _epoch);
            if (!_entries.TryGetValue(key, hash, out Entry? observed))
                return new(
                    DictionaryTransformState.Missing,
                    null,
                    epoch,
                    0,
                    0,
                    hash,
                    null,
                    default,
                    TimeSpan.MaxValue
                );

            // An unconditional variable Put needs only a duration for its
            // callback. The commit checks membership and both revisions.
            // Weak, pending and expired values use the structural path.
            if (HasKeyStripes && observed is TimedEntry timed)
            {
                lock (timed.Sync)
                {
                    if (
                        timed.IsReady
                        && !timed.Retired
                        && !timed.PolicyDetached
                        && timed.Epoch == epoch
                    )
                    {
                        long now = _timeProvider.GetTimestamp();
                        var left = GetRemainingDuration(timed, now, ExpirationKind.Variable);
                        if (left > TimeSpan.Zero)
                            return Snapshot(
                                DictionaryTransformState.Present,
                                timed,
                                timed.ImmutableStrongValue,
                                left
                            );
                    }
                }
            }
        }
        using (EnterKey(hash, 1))
        {
            ThrowIfDisposedLocked();
            if (!_entries.TryGetValue(key, hash, out Entry? entry))
                return Snapshot(DictionaryTransformState.Missing);

            lock (entry.Sync)
            {
                if (!entry.IsReady)
                    return Snapshot(DictionaryTransformState.Pending, entry);

                if (IsExpiredForRemovalLocked(entry, out var sample))
                {
                    if (
                        entry.RefreshFlight is { } refresh
                        && IsCurrentRefreshFlightLocked(entry, refresh)
                    )
                        return Snapshot(DictionaryTransformState.Pending, entry);

                    RemoveCurrentEntryLocked(entry, RemovalCause.Expired);
                    return Snapshot(DictionaryTransformState.Missing);
                }
                if (!entry.TryGetValue(out TValue? value))
                {
                    RemoveCurrentEntryLocked(entry, collected: true);
                    return Snapshot(DictionaryTransformState.Missing);
                }
                return Snapshot(
                    DictionaryTransformState.Present,
                    entry,
                    value,
                    _expiry is null
                        ? TimeSpan.MaxValue
                        : GetRemainingDuration(entry, sample.Now, ExpirationKind.Variable)
                );
            }
        }

        MutationSnapshot Snapshot(
            DictionaryTransformState state,
            Entry? entry = null,
            TValue? value = default,
            TimeSpan? duration = null
        ) =>
            new(
                state,
                entry,
                entry?.Epoch ?? _epoch,
                entry?.PublicationRevision ?? 0,
                entry?.DeadlineRevision ?? 0,
                hash,
                requireMissingHistory && state == DictionaryTransformState.Missing
                    ? ForHash(hash).MissingObservation ??= new object()
                    : null,
                value,
                duration ?? TimeSpan.MaxValue
            );
    }

    private bool TryApplyMutation(
        TKey key,
        in MutationSnapshot snapshot,
        CacheMutation<TValue> mutation,
        long weight,
        TimeSpan duration
    )
    {
        bool scheduleExpiration = false;
        Entry? renewed = null;
        uint hash = snapshot.Hash;
        using (EnterKey(hash, 2))
        {
            ThrowIfDisposedLocked();
            if (_epoch != snapshot.Epoch)
                return false;

            Entry? current = snapshot.Entry;
            if (current is null)
            {
                // A map transform may depend on a missing key staying absent.
                // A create duration is independent of unrelated key history.
                if (
                    snapshot.MissingObservation is { } receipt
                    && !ReferenceEquals(ForHash(hash).MissingObservation, receipt)
                )
                    return false;
                if (_entries.TryGetValue(key, hash, out _))
                    return false;
            }
            else if (!_entries.IsCurrent(current))
                return false;

            bool entryLockTaken = false;
            try
            {
                if (current is not null)
                {
                    Monitor.Enter(current.Sync, ref entryLockTaken);
                    if (
                        current.Epoch != snapshot.Epoch
                        || current.PublicationRevision != snapshot.PublicationRevision
                        || current.DeadlineRevision != snapshot.DeadlineRevision
                        || (
                            snapshot.State == DictionaryTransformState.Present
                            && (!current.IsReady || IsExpired(current, SampleExpiration()))
                        )
                    )
                        return false;

                    _testHooks?.BeforeEntryMutationCommit?.Invoke(current.Sync);
                }

                switch (mutation.Kind)
                {
                    case CacheMutationKind.Keep:
                        return true;
                    case CacheMutationKind.Set:
                        if (
                            snapshot.State == DictionaryTransformState.Present
                            && _expiry is not null
                            && TryRenewVariableEntryLocked(
                                current!,
                                key,
                                mutation.Value,
                                weight,
                                duration
                            )
                        )
                        {
                            renewed = current;
                            break;
                        }
                        PublishDictionaryEntryLocked(
                            key,
                            hash,
                            mutation.Value,
                            weight,
                            duration,
                            current
                        );
                        scheduleExpiration = true;
                        break;
                    case CacheMutationKind.Remove:
                        MarkDictionaryTransformMutation(key, hash);
                        RecordBulkMutationLocked(key);
                        if (current is not null)
                        {
                            RemoveCurrentEntryLocked(current);
                            scheduleExpiration = true;
                        }
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(mutation));
                }
            }
            finally
            {
                if (entryLockTaken)
                {
                    Monitor.Exit(current!.Sync);
                }
            }
        }

        if (renewed is not null)
            _policy.OnAccess(renewed);
        if (scheduleExpiration)
        {
            RequestExpirationTimer();
        }

        return true;
    }

    private static void ValidateDictionaryMutation(CacheMutation<TValue> mutation)
    {
        if (mutation.Kind is CacheMutationKind.Set)
        {
            ArgumentNullException.ThrowIfNull(mutation.Value);
        }
        else if (mutation.Kind is not (CacheMutationKind.Keep or CacheMutationKind.Remove))
        {
            throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }

    private DictionaryTransformNode? EnterDictionaryTransform(TKey key)
    {
        for (
            DictionaryTransformNode? node = TransformContext.Value;
            node is not null;
            node = node.Parent
        )
        {
            if (
                Volatile.Read(ref node.Active) != 0
                && ReferenceEquals(node.Owner, this)
                && Comparer.Equals(node.Key, key)
            )
            {
                throw new LoadingCacheReentrancyException(
                    "A dictionary transform attempted to transform an equivalent key in its own logical transform chain."
                );
            }
        }

        DictionaryTransformNode? parent = TransformContext.Value;
        TransformContext.Value = new DictionaryTransformNode(this, key, parent);
        return parent;
    }

    private void MarkDictionaryTransformMutation(TKey key, uint hash)
    {
        RecordDictionaryMutationLocked(hash);
        MarkDictionaryTransformScopeMutation(key);
    }

    private void MarkDictionaryTransformScopeMutation(TKey key)
    {
        for (
            DictionaryTransformNode? node = TransformContext.Value;
            node is not null;
            node = node.Parent
        )
        {
            if (
                Volatile.Read(ref node.Active) != 0
                && ReferenceEquals(node.Owner, this)
                && Comparer.Equals(node.Key, key)
            )
            {
                Volatile.Write(ref node.SelfMutation, 1);
            }
        }
    }

    // Only a missing transform allocates a receipt. Invalidating it
    // fences insert/remove ABA without a global sequence on every write.
    private void RecordDictionaryMutationLocked(uint hash)
    {
        var stripe = ForHash(hash);
        if (stripe.MissingObservation is not null)
            stripe.MissingObservation = null;
    }

    private void MarkAllDictionaryTransformsMutated()
    {
        for (
            DictionaryTransformNode? node = TransformContext.Value;
            node is not null;
            node = node.Parent
        )
        {
            if (Volatile.Read(ref node.Active) != 0 && ReferenceEquals(node.Owner, this))
            {
                Volatile.Write(ref node.SelfMutation, 1);
            }
        }
    }

    private sealed class DictionaryTransformNode(
        CacheEngine<TKey, TValue> owner,
        TKey key,
        DictionaryTransformNode? parent
    )
    {
        internal CacheEngine<TKey, TValue> Owner { get; } = owner;

        internal TKey Key { get; } = key;

        internal DictionaryTransformNode? Parent { get; } = parent;

        internal int Active = 1;

        internal int SelfMutation;
    }
}
