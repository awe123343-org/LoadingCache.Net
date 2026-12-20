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
        if (!stripe.Buffered)
        {
            if (Monitor.TryEnter(_gate))
            {
                try
                {
                    if (retired)
                        _policy.Reconcile(token, true);
                    else
                        _policy.PublishUnit(token);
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
    }

    private void PublishPolicyWriteLocked(Entry token, long weight)
    {
        if (HasKeyStripes)
        {
            CommitPolicyChange(token, false);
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
                _policy.Reconcile(token, true);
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
            if (_entries.TryGetValue(key, out Entry? current) && Volatile.Read(ref current.IsReady))
            {
                value = current.ReadStrongValueAtomic();
                return true;
            }
            value = default;
            return false;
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
