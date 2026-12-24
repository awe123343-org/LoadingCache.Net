using System.Diagnostics.CodeAnalysis;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // Publication and retirement are already committed under the key
    // lock. Try the policy gate once, never wait for it here. From the
    // first failed attempt onward this stripe always appends, so a
    // later change can never overtake an earlier one for the same key.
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
                        // Advancing can expire this entry when a change
                        // shortened a deadline that the wheel already passed.
                        ReconcileLatestLocked(token, inline: true);
                        _policy.FinishChanges();
                    }
                }
                finally
                {
                    Monitor.Exit(_gate);
                }
                return;
            }
            stripe.Changes = new Entry?[_stripeCapacity];
        }
        stripe.Record(token);
        _testHooks?.AfterPolicyChangeRecorded?.Invoke();
    }

    // A change names an entry, never a transition. Follow its latest state, so
    // that a repeated or overtaken change does nothing.
    private void ReconcileLatestLocked(Entry entry, bool inline = false)
    {
        // Removal sets Retired, then clears PolicyDetached. Read them in the
        // other order, or a removed entry could look live between the two.
        bool detached = Volatile.Read(ref entry.PolicyDetached);
        _testHooks?.BetweenPolicyStateReads?.Invoke();
        ReconcileLocked(
            entry,
            detached || Volatile.Read(ref entry.Retired) || entry.IsEvicted,
            inline
        );
    }

    private void ReconcileLocked(Entry entry, bool retired, bool inline = false)
    {
        _policy.Reconcile(entry, retired);
        if (_expirationWheel is null)
            return;
        if (retired)
            RetireExpirationNodeLocked(entry);
        else if (inline && entry.PublicationPending && !entry.Retired && _useFixedResidentReads)
        {
            // Both owners still hold this initial, strong publication.
            // A concurrent access can only move its deadline later.
            ScheduleDeadlineLocked(
                _expirationWheel,
                entry,
                _expirationNow,
                GetEntryExpirationDuration(entry)
            );
        }
        else
            ScheduleExpirationNodeLocked(entry, _expirationNow);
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
                    && !IsExpired(entry, _timeProvider.GetTimestamp())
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
                engine._policy.SetMaximum(maximum, weighted);
                if (engine.HasKeyStripes)
                {
                    // Pairs with the fence in Record. A writer that missed the
                    // new maximum has already recorded its change.
                    Interlocked.MemoryBarrier();
                    engine.DrainChanges();
                }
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
                            || engine.IsExpired(entry, engine._timeProvider.GetTimestamp())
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
