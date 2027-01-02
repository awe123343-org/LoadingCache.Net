using System.Diagnostics.CodeAnalysis;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // Publication and retirement are already committed under the key
    // lock. Try the policy gate once, never wait for it here. A failed
    // attempt binds this stripe to its journal until the policy owner
    // observes an empty prefix under both locks.
    // The policy owner may lock a victim in another stripe. No other
    // stripe owner blocks for policy or takes a second stripe.
    private void CommitPolicyChange(Entry token, bool retired)
    {
        KeyStripe stripe = ForHash(token.Hash);
        _testHooks?.BeforePolicyChange?.Invoke();
        if (!stripe.Buffered)
        {
            if (Monitor.TryEnter(_gate))
            {
                try
                {
                    if (retired)
                        ReconcileLocked(token, true);
                    else
                    {
                        _policy.BeginPublication(token);
                        AdvanceExpirationForChangesLocked(token);
                        // An edit may already have made this entry due.
                        ReconcileLatestLocked(token);
                        _policy.FinishChanges(_hasExpiration);
                    }
                }
                finally
                {
                    Monitor.Exit(_gate);
                }
                return;
            }
            if (stripe.Changes.Length == 0)
            {
                // Index by a power-of-two mask even when the producer
                // borrows extra slots. Storage alone grants no capacity.
                int slots = _stripeCapacity;
                stripe.Changes = new Entry?[slots >= FullJournalThreshold ? 2 * slots : slots];
            }
            stripe.Buffered = true;
            if (_reuseColdEntriesOnly)
            {
                stripe.Spare = null;
                stripe.SpareCount = 0;
            }
        }
        stripe.Record(token);
        _testHooks?.AfterPolicyChangeRecorded?.Invoke();
    }

    // A change names an entry, never a transition. Follow its latest state, so
    // that a repeated or overtaken change does nothing.
    private void ReconcileLatestLocked(Entry entry)
    {
        // Removal sets Retired, then clears PolicyDetached. Read them in the
        // other order, or a removed entry could look live between the two.
        bool detached = Volatile.Read(ref entry.PolicyDetached);
        _testHooks?.BetweenPolicyStateReads?.Invoke();
        ReconcileLocked(entry, detached || Volatile.Read(ref entry.Retired) || entry.IsEvicted);
    }

    private void ReconcileLocked(Entry entry, bool retired)
    {
        if (_policy.ApplyChange(entry, retired) is Entry victim && RetireSelected(victim, entry))
            return;
        if (!_hasExpiration)
            return;
        if (retired)
            RetireExpirationNodeLocked(entry);
        else if (entry.Node is null)
            return; // Admission selected the new mapping itself.
        else if (_fixedExpiration is { } index)
        {
            // A stripe records the exact published mapping. Indexing
            // needs only its timestamps. A racing detach or rollback
            // follows in the journal. Expiration rechecks membership,
            // both clocks and the value version under the key owner.
            index.Schedule((TimedEntry)entry);
        }
        else
            ReconcileVariableLocked((VariableOrRefreshEntry)entry);
    }

    // The policy gate excludes Clear. The entry lock covers both the
    // observed deadline and its wheel position, including a slot handoff.
    private void ReconcileVariableLocked(
        VariableOrRefreshEntry entry,
        VariableOrRefreshEntry? previous = null
    )
    {
        lock (entry.Sync)
        {
            if (entry.Retired || entry.PolicyDetached || !entry.IsReady)
            {
                if (previous is not null)
                    _expirationWheel!.Retire(previous);
                _expirationWheel!.Retire(entry);
            }
            else
                ScheduleVariableVisitLocked(entry, _expirationNow, previous);
        }
    }

    private void PublishPolicyWriteLocked(Entry token, long weight)
    {
        if (HasKeyStripes)
        {
            CommitPolicyChange(token, false);
            // An oversized value is never retained until a batch fills up. Read
            // the maximum after recording: a lower one set meanwhile either
            // shows here or settles this change itself.
            if (weight > _policy.Maximum)
                ForHash(token.Hash).Urgent = true;
            return;
        }
        _policy.OnPublishLocked(token, weight);
        if (_evictionListener is not null || weight > _policy.Maximum)
        {
            // Capture this publication's evictions before another maintenance
            // owner can claim it. The operation scope dispatches after unlock.
            // Oversized values likewise cannot remain deferred after publication.
            _policy.FlushWrites();
        }
    }

    private void RemovePolicyWriteLocked(Entry token)
    {
        if (HasKeyStripes)
        {
            // The policy owner can retire a victim or a pressure
            // candidate directly. Other removals follow the key order.
            if (Monitor.IsEntered(_gate))
                ReconcileLocked(token, true);
            else
                CommitPolicyChange(token, true);
            return;
        }
        _policy.OnRemoveLocked(token);
        if (_evictionListener is not null)
        {
            _policy.FlushWrites();
        }
    }

    private bool TryGetQuietly(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ThrowIfDisposed();
        if (_useAtomicResidentReads)
        {
            // Same publication boundary as a plain hit, without counters or policy access.
            return TryReadReady(key, _entries.Hash(key), out value, out _, out _, record: false);
        }

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        RemovalNotification<TKey, TValue>? pendingEviction = null;
        if (_entries.TryGetValue(key, out Entry? entry))
        {
            bool collected;
            lock (entry.Sync)
            {
                if (
                    Volatile.Read(ref entry.IsReady)
                    && !IsExpired(entry, SampleExpiration())
                    && entry.TryGetValue(out value)
                )
                {
                    return true;
                }

                collected = Volatile.Read(ref entry.IsReady) && entry.IsValueCollected;
            }

            if (collected)
            {
                lock (_gate)
                {
                    if (_disposed == 0 && _entries.IsCurrent(entry) && entry.IsValueCollected)
                    {
                        pendingEviction = RemoveCurrentEntryLocked(entry, collected: true);
                    }
                }
            }
        }

        if (pendingEviction is { } evictionNotification)
        {
            DispatchSynchronousEviction(evictionNotification);
        }
        evictionScope.Dispatch();
        value = default;
        return false;
    }

    // A smaller limit can leave the directory and expiration trees at
    // their lifetime high-water marks. Only compact on explicit changes,
    // after applying evictions and draining their policy updates.
    private void TrimAfterReduction()
    {
        int estimate = _policy.EstimateFullCount();
        try
        {
            _fixedExpiration?.Trim(estimate);
            if (_entries.CanTrim(estimate))
            {
                using (EnterExclusive())
                    _entries.Trim(estimate, _testHooks?.BeforeDirectorySwap);
            }
        }
        catch (OutOfMemoryException)
        {
            // The reduction has already committed. An index that could
            // not allocate its smaller buffers can keep the originals.
        }
    }

    private sealed class EngineEvictionView(CacheEngine<TKey, TValue> engine, bool weighted)
        : IEvictionPolicy<TKey, TValue>
    {
        public long Maximum
        {
            get
            {
                lock (engine._gate)
                {
                    engine.ThrowIfDisposedLocked();
                    return engine._policy.Maximum;
                }
            }
        }

        public long WeightedSize
        {
            get
            {
                using SynchronousEvictionScope evictionScope = engine.BeginSynchronousEvictionScope(
                    completePolicyWrites: false
                );
                lock (engine._gate)
                {
                    engine.ThrowIfDisposedLocked();
                    engine.FlushPolicyChanges();
                    return engine._policy.WeightedSize;
                }
            }
        }

        public void SetMaximum(long maximum)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
            if (!weighted && maximum > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximum),
                    "A size maximum must fit in an Int32."
                );
            }

            using SynchronousEvictionScope evictionScope = engine.BeginSynchronousEvictionScope();
            lock (engine._gate)
            {
                engine.ThrowIfDisposedLocked();
                if (engine.HasKeyStripes)
                    engine.DrainChanges();
                long previous = engine._policy.Maximum;
                engine._policy.SetMaximum(maximum, weighted);
                if (engine.HasKeyStripes)
                {
                    // Pairs with the fence in Record. A writer that missed the
                    // new maximum has already recorded its change.
                    Interlocked.MemoryBarrier();
                    engine.DrainChanges();
                }
                if (maximum < previous)
                    engine.TrimAfterReduction();
            }

            evictionScope.Dispatch();
            engine.RequestExpirationTimer();
        }

        public IReadOnlyList<KeyValuePair<TKey, TValue>> Coldest(int limit) =>
            Snapshot(limit, false);

        public IReadOnlyList<KeyValuePair<TKey, TValue>> Hottest(int limit) =>
            Snapshot(limit, true);

        private System.Collections.ObjectModel.ReadOnlyCollection<
            KeyValuePair<TKey, TValue>
        > Snapshot(int limit, bool hottest)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(limit);
            using SynchronousEvictionScope evictionScope = engine.BeginSynchronousEvictionScope(
                completePolicyWrites: false
            );
            lock (engine._gate)
            {
                engine.ThrowIfDisposedLocked();
                engine.FlushPolicyChanges();
                var tokens = engine._policy.Snapshot(hottest, limit);
                var result = new List<KeyValuePair<TKey, TValue>>(tokens.Count);
                foreach (PolicyEntry token in tokens)
                {
                    if (
                        token is not Entry entry
                        || entry.Epoch != engine._epoch
                        || !engine._entries.IsCurrent(entry)
                    )
                    {
                        continue;
                    }

                    lock (entry.Sync)
                    {
                        if (
                            entry.Retired
                            || !Volatile.Read(ref entry.IsReady)
                            || entry.PolicyDetached
                            || engine.IsExpired(entry, engine.SampleExpiration())
                        )
                        {
                            continue;
                        }

                        if (entry.TryGetKey(out TKey? key) && entry.TryGetValue(out TValue? value))
                        {
                            result.Add(new KeyValuePair<TKey, TValue>(key, value));
                        }
                    }
                }

                return result.AsReadOnly();
            }
        }
    }
}
