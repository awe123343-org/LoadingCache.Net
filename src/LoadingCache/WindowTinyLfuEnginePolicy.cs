using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using LoadingCache.Diagnostics;
using LoadingCache.Maintenance;
using LoadingCache.Policy;

namespace LoadingCache;

/// <summary>
/// Adapter for the policy module.  The engine owns the authoritative map; the
/// policy only owns identity-bearing resident nodes and reports evictions back
/// through exact <see cref="CacheEngine{TKey, TValue}.Entry"/> tokens.
/// </summary>
internal sealed class WindowTinyLfuEnginePolicy : IDisposable
{
    private int? _maximumResidentCount;
    private readonly uint _policySeed = CreatePolicySeed();
    private WindowTinyLfuPolicy<PolicyEntry> _policy;

    // Engine-owned bookkeeping under _policyGate; this is not a user callback and must remain
    // non-reentrant.
    private readonly Action<PolicyEntry> _evicted;
    private readonly Func<bool> _requestMaintenance;
    private readonly Action? _beforeMaintenance;
    private readonly Action? _beforeMaintenanceSignalClear;
    private readonly bool _coldStartEnabled;
    private readonly bool _unitWeight;
    private readonly Action<PolicyEntry> _accessConsumer;
    private readonly StripedReadBuffer<PolicyEntry> _pendingAccesses;
    private readonly BoundedWriteBuffer<PolicyWriteEvent> _pendingWrites;
    private const int MaximumReadDrainPerPass = 256;
    private const int MinimumReadSample = 4 * MaximumReadDrainPerPass;
    private const int MaximumWriteDrainPerPass = 256;
    private readonly object _policyGate;

    // A single request may cover many passes. Producers can use spare
    // stripes while waiting for the first pass. After that, the worker
    // frees slots continuously and producers stay on their own stripes.
    private const int ReadWorkerRequested = 2;
    private const int ReadWorkerActive = 1;
    private int _maintenanceSignal;

    // Two full rings on the same thread turn a negative candidate id
    // into a positive hint. Only the policy lock grants access.
    private int _directReader;
    private int _writeMaintenanceSignal;
    private readonly int _writeMaintenanceThreshold;
    private int _writeCapacityPressure;
    private bool _readDrainRequested;
    private long _readBurstStart;
    private readonly TimeProvider? _readPacingClock;
    private long _burstReads;
    private bool _sustainedBurst;
    private const int FirstObservationWindow = PolicyEntry.MaxDeferredRenewals + 1;
    private int _observationWindow = FirstObservationWindow;
    private long _windowReads;
    private bool _evictionPending;
    private List<PolicyNode<PolicyEntry>>? _writeVictims;
    private int _bulkCursor;

    // Keep the ordinary hit down to the same single mode check as cold start.
    private const int Buffered = 0;
    private const int Cold = 1;
    private const int Recent = 2;
    private int _readMode;

    // Publish the sampling decision here so ordinary hits need neither
    // the policy nor the stripe table to decide whether to offer a read.
    private volatile RepeatSampling _repeatSampling;

    private enum RepeatSampling : byte
    {
        None,
        WhileDraining,
        ExpirationHeadroom,
        Turnover,
    }

    // Under mixed traffic a few new entries can account for most reads.
    // Only the writer changes these references. Readers already have their
    // exact token and need neither a slot reservation nor a shared cursor.
    private const int RecentCapacity = MaximumReadDrainPerPass / 2;
    private PolicyEntry?[]? _recent;
    private int _nextRecent;
    private ProtectedReadWindow? _protectedReads;
    private bool _observeProtected;
    private bool _windowTailHit;
    private int _establishedReads;

    internal WindowTinyLfuEnginePolicy(
        long maximum,
        int? maximumResidentCount,
        Action<PolicyEntry> evicted,
        Func<bool> requestMaintenance,
        Action? beforeMaintenance,
        Action? beforeMaintenanceSignalClear,
        int readStripeCount,
        int readStripeCapacity,
        int writeBufferCapacity = 256,
        object? coordinationGate = null,
        bool enableColdStart = false,
        StripedCacheCounters? counters = null,
        bool deferWriteMaintenance = false,
        TimeProvider? readPacingClock = null,
        bool unitWeight = false,
        PolicyOwner? owner = null
    )
    {
        Maximum = maximum;
        _maximumResidentCount = maximumResidentCount;
        _policyGate = coordinationGate ?? new object();
        _evicted = evicted;
        _requestMaintenance = requestMaintenance;
        _beforeMaintenance = beforeMaintenance;
        _beforeMaintenanceSignalClear = beforeMaintenanceSignalClear;
        _unitWeight = unitWeight;
        _coldStartEnabled = enableColdStart;
        _readPacingClock = readPacingClock;
        _accessConsumer = ConsumeAccess;
        _policy = CreatePolicy(owner);
        _readMode = _coldStartEnabled ? Cold : Buffered;
        _pendingAccesses = new StripedReadBuffer<PolicyEntry>(
            readStripeCount,
            readStripeCapacity,
            counters
        );
        _pendingWrites = new BoundedWriteBuffer<PolicyWriteEvent>(writeBufferCapacity, _policyGate);
        _writeMaintenanceThreshold = deferWriteMaintenance
            ? Math.Max(1, writeBufferCapacity / 4)
            : 1;
    }

    public long Maximum { get; private set; }

    // Estimate index capacity under the policy gate.
    // A weight bound may fill long before the resident count limit.
    internal int EstimateFullCount()
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        int limit = _maximumResidentCount.GetValueOrDefault();
        if (_unitWeight || _policy.WeightedSize == 0)
            return limit;
        return (int)Math.Min(limit, (double)_policy.ResidentCount * Maximum / _policy.WeightedSize);
    }

    internal bool IsSketchInitialized => Volatile.Read(ref _policy).IsSketchInitialized;

    // Charge the whole publication. Counting an existing mapping again
    // can only request more expiry work before reconciliation.
    internal bool HasRoomFor(PolicyEntry entry)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        return (_maximumResidentCount is not int limit || _policy.ResidentCount < limit)
            && (_unitWeight ? 1 : entry.LatestWeight) <= Maximum - _policy.WeightedSize;
    }

    public int ResidentCount
    {
        get
        {
            lock (_policyGate)
            {
                FlushWritesLocked();
                return _policy.ResidentCount;
            }
        }
    }

    public void SetMaximum(long maximum, bool weighted)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        if (!weighted && maximum > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximum),
                "A size maximum must fit in an Int32."
            );
        }

        lock (_policyGate)
        {
            ResetReadBurstLocked();
            FlushRecentLocked();
            _establishedReads = 0;
            _protectedReads?.Replay();
            FlushWritesLocked();
            DrainAccessesLocked(MaximumReadDrainPerPass);
            var victims = new WindowTinyLfuPolicy<PolicyEntry>.ResizeVictims();
            if (!weighted)
            {
                _maximumResidentCount = checked((int)maximum);
                _policy.SetMaximumCount(_maximumResidentCount, victims);
            }

            try
            {
                _policy.SetMaximum(maximum, victims);
            }
            finally
            {
                EnableReadRecordingIfInitializedLocked();
            }
            Maximum = maximum;
            UpdateRepeatSamplingLocked();
            // Detach each link before the engine can reuse the node.
            Exception? firstFailure = null;
            while (victims.Take() is { } node)
                ProcessVictim(node, ref firstFailure);
            if (firstFailure is not null)
                ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    public IReadOnlyList<PolicyEntry> Snapshot(bool hottest, int limit)
    {
        lock (_policyGate)
        {
            FlushWritesLocked();
            FlushRecentLocked();
            _protectedReads?.Replay();
            var nodes = _policy.Snapshot(hottest, limit);
            var entries = new PolicyEntry[nodes.Count];
            for (int i = 0; i < nodes.Count; ++i)
                entries[i] = nodes[i].Value;
            return entries;
        }
    }

    public long WeightedSize
    {
        get
        {
            lock (_policyGate)
            {
                FlushWritesLocked();
                return _policy.WeightedSize;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void OnAccess(PolicyEntry entryToken, int generation = 0, bool renewal = false)
    {
        if (Volatile.Read(ref _readMode) == Cold)
            return;

        int observed = Volatile.Read(ref entryToken.Observed);
        if (observed < 0 && TryCountRecentHit(entryToken, generation, observed))
            return;
        if (!entryToken.TryKeepIdentity(generation))
            return;

        // Give a returning key one unsampled observation after it has
        // missed a full window. Only positive locality stamps can age.
        RepeatSampling sampling = _repeatSampling;
        if (
            sampling == RepeatSampling.ExpirationHeadroom
            && observed >= FirstObservationWindow
            && !IsRecentObservation(observed)
        )
            observed = 0;

        // Preserve probation promotions and first observations.
        if (
            observed > 0
            && sampling != RepeatSampling.None
            && (
                sampling != RepeatSampling.WhileDraining
                || Volatile.Read(ref _maintenanceSignal) != 0
            )
            && entryToken.Queue is PolicyQueue.Window or PolicyQueue.Protected
        )
        {
            if (!ReadBufferThreadProbe.SampleRepeat())
                return;
            // A hit selected for replay must not be sampled a second time.
            observed = 0;
        }

        // After a cohort expires, the next capacity cut can precede
        // the worker. Give first hits and selected samples a chance
        // to update recency before then.
        bool local = renewal || (observed == 0 && sampling == RepeatSampling.ExpirationHeadroom);
        if (local)
        {
            int reader = Volatile.Read(ref _directReader);
            if (reader > 0 && TryRecordLocalAccess(entryToken, observed, reader))
                return;
        }

        // A resident hit only needs to publish a best-effort policy observation. Keep the common
        // accepted path unscheduled; a later write/explicit cleanup will drain it. A full stripe
        // is the bounded backpressure signal that asks the maintenance coordinator for a worker.
        // This mirrors Caffeine's delayable read-buffer scheduling without dropping the signal
        // recovery path when a previously requested worker was rejected.
        if (_pendingAccesses.TryOffer(entryToken) == ReadBufferOfferResult.Full)
        {
            if (Volatile.Read(ref _maintenanceSignal) == 0)
            {
                if (local)
                    ObserveReader();
                RequestReadMaintenance();
            }
            else if (_readPacingClock is not null && ReadBufferThreadProbe.SampleFull())
                CheckLocalityChange(entryToken);
        }
    }

    private void ObserveReader()
    {
        int id = Environment.CurrentManagedThreadId;
        int last = Volatile.Read(ref _directReader);
        if (last <= 0)
            Interlocked.CompareExchange(ref _directReader, last == -id ? id : -id, last);
    }

    // The value and deadline are settled before this call. Only policy
    // observations can be coalesced. A new reader restores buffered replay.
    private bool TryRecordLocalAccess(PolicyEntry entry, int observed, int reader)
    {
        int id = Environment.CurrentManagedThreadId;
        if (id != reader)
        {
            Interlocked.CompareExchange(ref _directReader, -id, reader);
            return false;
        }
        if (Volatile.Read(ref _readMode) != Buffered)
            return false;

        // Only renewals arrive with a positive stamp. A deadline edit changes
        // the revision without providing any evidence of reuse.
        if (observed > 0 && observed != PolicyEntry.MaxDeferredRenewals)
        {
            int next = observed < PolicyEntry.MaxDeferredRenewals ? observed + 1 : 1;
            Interlocked.CompareExchange(ref entry.Observed, next, observed);
            return true;
        }

        if (Volatile.Read(ref _maintenanceSignal) != 0 || !Monitor.TryEnter(_policyGate))
            return false;
        try
        {
            if (_directReader != id || _readMode != Buffered || entry.Node is null)
                return false;
            ConsumeAccess(entry);
            AgeObservationsLocked(1);
            if (!_policy.MaintenanceDue)
                return true;
        }
        finally
        {
            Monitor.Exit(_policyGate);
        }
        RequestReadMaintenance();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCountRecentHit(PolicyEntry token, int generation, int observed)
    {
        // An already hot, protected mapping can absorb repeated hits
        // without bouncing its cache line between readers.
        if (
            generation == 0
            && PolicyEntry.IsCapped(observed)
            && (~observed & PolicyEntry.ProtectedHitMask) >= ProtectedReadWindow.ConcurrentHitLimit
        )
            return true;

        return (observed & PolicyEntry.HitMask(observed)) != 0
            && (generation == 0 || (~observed >> PolicyEntry.RecentBits) == generation)
            && Interlocked.CompareExchange(ref token.Observed, observed - 1, observed) == observed;
    }

    // A bulk snapshot is one producer offer. Stop at the first full
    // stripe, account for its entire suffix and request one drain.
    // Rotate large offers so the same prefix cannot monopolise the sample.
    internal void OnBulkAccess(PolicyEntry[] entries, int count)
    {
        if (Volatile.Read(ref _readMode) == Cold)
            return;

        int index = 0;
        if (count > _pendingAccesses.StripeCapacity)
            index = (int)(unchecked((uint)Volatile.Read(ref _bulkCursor)) % (uint)count);
        for (int i = 0; i < count; ++i)
        {
            PolicyEntry token = entries[index];
            if (_pendingAccesses.TryOffer(token) == ReadBufferOfferResult.Full)
            {
                // Advance only past positions already offered. The stripe may
                // have been partly full, or full before this batch started.
                if (i != 0 && count > _pendingAccesses.StripeCapacity)
                    Interlocked.Add(ref _bulkCursor, i);
                _pendingAccesses.RecordFullSuffix(count - i - 1);
                if (Volatile.Read(ref _maintenanceSignal) == 0)
                    RequestReadMaintenance();
                else if (_readPacingClock is not null)
                    CheckLocalityChange(token);
                return;
            }
            if (++index == count)
                index = 0;
        }
    }

    private bool IsRecentObservation(int stamp) =>
        unchecked((uint)(Volatile.Read(ref _observationWindow) - stamp)) <= 1;

    private void CheckLocalityChange(PolicyEntry token)
    {
        // A large sequential scan can look like a constant change of
        // locality. Let a draining consumer make progress without sending
        // every producer across the same ring counters looking for space.
        bool pending = Volatile.Read(ref _maintenanceSignal) == ReadWorkerRequested;
        bool paced = Volatile.Read(ref _sustainedBurst);
        if (!pending && !paced)
            return;
        if (IsRecentObservation(Volatile.Read(ref token.Observed)))
            return;
        bool wake = paced && _pendingAccesses.TryResumeConsumer();
        if (pending || wake)
            _pendingAccesses.TryChangeStripe();
        if (wake)
            ScheduleReadMaintenance();
    }

    private void RequestReadMaintenance()
    {
        // One signal covers the current bounded batch.
        if (Interlocked.CompareExchange(ref _maintenanceSignal, ReadWorkerRequested, 0) != 0)
        {
            return;
        }

        _pendingAccesses.TryRememberFull();
        ScheduleReadMaintenance();
    }

    private void ScheduleReadMaintenance()
    {
        if (!_requestMaintenance())
        {
            return;
        }

        // The bounded synchronous fallback could not schedule the
        // remaining best-effort reads. Let a future producer retry.
        Volatile.Write(ref _maintenanceSignal, 0);
    }

    internal bool TryBeginFillLocked(int count)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (
            _evictionPending
            || _pendingWrites.Queued != 0
            || _pendingWrites.IsDisposed
            || !_policy.CanFill(count)
        )
            return false;
        ResetReadBurstLocked();
        if (_pendingAccesses.HasPublished)
            DrainAccessesLocked(MaximumReadDrainPerPass);
        return true;
    }

    internal void FillOneLocked(PolicyEntry token)
    {
        token.Node = token;
        _policy.FillOne(token);
        EnableReadRecordingIfInitializedLocked();
    }

    internal long WindowMaximum => _policy.WindowMaximum;
    internal bool ColdWindow => _policy.ColdWindow;

    // The window can be cold while established keys still receive hits.
    // Only the policy owner can inspect the current adaptation sample.
    internal bool CanResumeInlineWrites => _policy.ColdWindow && !_policy.HasSampleHits;

    internal void ObserveConcurrentWrites() => _protectedReads?.ObserveConcurrentWrites();

    internal void BeginPublication(PolicyEntry token)
    {
        BeginChanges(inline: true);
        if (_readMode == Recent && token.Node is null)
            token.BeginObserving();
    }

    internal void BeginChanges(bool inline = false)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (Volatile.Read(ref _directReader) != 0)
            Volatile.Write(ref _directReader, 0);
        ResetReadBurstLocked();
        // A journal already collects early hits until admission. Established
        // mappings can keep counting across either kind of write batch.
        if (!inline)
            FlushRecentLocked();
        if (!_pendingAccesses.HasPublished)
            return;
        _windowTailHit = false;
        _observeProtected =
            _policy.ProtectedMaximum >= ProtectedReadWindow.MinimumProtectedSize
            && (_unitWeight || _policy.ResidentCount >= ProtectedReadWindow.MinimumProtectedSize);
        try
        {
            DrainAccessesLocked(MaximumReadDrainPerPass);
        }
        finally
        {
            _observeProtected = false;
        }
        if (inline && (_unitWeight || _windowTailHit))
            EnableRecentIfEligible();
    }

    // A write stream can run indefinitely without scheduling the
    // general FIFO or calling CleanUp. Spend at most one adaptive
    // transfer budget per captured batch, including an inline admit.
    internal void FinishChanges(bool hasExpiration = false)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (hasExpiration)
            ObserveResidencyLocked();
        if (!_policy.MaintenanceDue)
            return;
        FlushRecentLocked();
        _protectedReads?.Replay(MaximumReadDrainPerPass);
        Process(_policy.Maintain());
    }

    private void EnableRecentIfEligible()
    {
        if (_readMode != Buffered)
            return;

        // Unit admissions move at most one candidate. Count recent hits
        // for at most half the window and replay them before transfer.
        // A single reweigh can still move an entire weighted prefix.
        int capacity = RecentCapacity;
        if (_unitWeight)
        {
            long half = _policy.WindowMaximum / 2;
            if (half == 0)
                return;
            if (half < RecentCapacity)
                capacity = 1 << System.Numerics.BitOperations.Log2((uint)half);
        }
        else if (_policy.PositiveWindowCount < 2 * RecentCapacity)
            return;

        if (_recent?.Length != capacity)
        {
            _recent = new PolicyEntry?[capacity];
            _nextRecent = 0;
        }
        Volatile.Write(ref _readMode, Recent);
    }

    // Weight can move a whole prefix of the window into probation. Replay
    // before any of those candidates can pass a counted hit. The walk is
    // bounded even for a single insertion as large as the whole cache.
    private bool WeightedAdmissionNeedsReplay(long weight)
    {
        long window = _policy.WindowWeight;
        if (
            _policy.ResidentCount >= _maximumResidentCount
            || weight > Maximum - window
            || weight > long.MaxValue - _policy.WeightedSize
            || window > _policy.WindowMaximum
        )
            return true;

        long transfer = weight - (_policy.WindowMaximum - window);
        var candidate = _policy.FirstWeightedCandidate;
        int budget = RecentCapacity;
        while (transfer > 0)
        {
            if (candidate is null || candidate.Value.Observed < 0 || budget-- == 0)
                return true;
            transfer -= candidate.Weight;
            if (transfer > 0)
                candidate = candidate.PositiveNext;
        }
        return false;
    }

    // Follow the latest state of one identity. A retired publish cancels even
    // if its removal is still in transit. A refresh can change the weight, or
    // admit an entry again that expired while it was loading.
    internal void Reconcile(PolicyEntry token, bool retired)
    {
        if (ApplyChange(token, retired) is { } victim)
            _evicted(victim);
    }

    // The owner can install a new expiration record in the selected
    // victim's slot. A batch of victims still uses the normal visitor.
    internal PolicyEntry? ApplyChange(PolicyEntry token, bool retired)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (retired)
        {
            _protectedReads?.Forget(token);
            if (token.Node is { } old)
            {
                token.Node = null;
                _policy.TryRemove(old);
            }
            return null;
        }
        long weight = _unitWeight ? 1 : token.LatestWeight;
        if (token.Node is { } current)
        {
            if (current.Weight != weight)
            {
                FlushRecentLocked();
                return FinishAdmissionLocked(
                    current,
                    _policy.UpdateWeightDeferred(current, weight)
                );
            }
            return null;
        }
        _protectedReads?.OnAdmission(
            _coldStartEnabled || _establishedReads >= MaximumReadDrainPerPass
        );
        if (_readMode == Recent)
        {
            ReplayRecentLocked(_nextRecent);
            if (
                _unitWeight
                    ? _policy.WindowHead?.Value.Observed is < 0
                    : WeightedAdmissionNeedsReplay(weight)
            )
                FlushRecentLocked();
        }
        var node = NewNode(token, weight);
        token.Node = node;
        int hits =
            _readMode != Recent && token.Observed < 0
                ? PolicyEntry.Hits(Interlocked.Exchange(ref token.Observed, 0))
                : 0;
        PolicyEntry? victim = null;
        if (_policy.CanAdmitUnit)
            victim = DetachVictim(_policy.AdmitOne(node, hits));
        else
        {
            if (_policy.CanFill(1))
                _policy.FillOne(node);
            else
                victim = FinishAdmissionLocked(node, _policy.AddDeferred(node));
            EnableReadRecordingIfInitializedLocked();
            if (hits > 0 && token.Node is not null)
                _policy.RecordAccess(node, hits);
        }

        if (_readMode == Recent && token.Node is not null)
        {
            _recent![_nextRecent] = token;
            _nextRecent = (_nextRecent + 1) & (_recent.Length - 1);
        }
        return victim;
    }

    internal void OnPublish(PolicyEntry token, long weight)
    {
        lock (_policyGate)
            OnPublishLocked(token, weight);
    }

    internal void OnPublishLocked(PolicyEntry token, long weight)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        ArgumentOutOfRangeException.ThrowIfNegative(weight);
        // The writer already owns the policy gate. Replay a short read batch
        // here instead of handing the same gate to a worker for one admission.
        // Recheck the sample boundary and victim eligibility after the reads.
        if (
            weight == 1
            && _unitWeight
            && _writeCapacityPressure != 0
            && _pendingWrites.Queued == 0
            && token.Queue == PolicyQueue.None
            && token.PendingPolicyWrites == 0
            && !_evictionPending
            && !_readDrainRequested
            && !_pendingWrites.IsDisposed
            && Volatile.Read(ref _maintenanceSignal) == 0
            && Volatile.Read(ref _writeMaintenanceSignal) == 0
            && PrepareAdmissionLocked()
        )
        {
            ResetReadBurstLocked();
            token.Node = token;
            ProcessVictim(_policy.AdmitOne(token));
            if (_readMode == Recent)
            {
                _recent![_nextRecent] = token;
                token.BeginObserving();
                _nextRecent = (_nextRecent + 1) & (_recent.Length - 1);
            }
            return;
        }
        EnqueueWriteLocked(new PolicyWriteEvent(token, weight));
    }

    // Never wait for a producer or admit ahead of a full read batch.
    private bool TryReplayBeforeAdmissionLocked(out bool reads)
    {
        reads = _pendingAccesses.HasPublished;
        return !reads || DrainAccessesLocked(MaximumReadDrainPerPass) < MaximumReadDrainPerPass;
    }

    private bool PrepareAdmissionLocked()
    {
        if (!TryReplayBeforeAdmissionLocked(out bool reads))
            return false;

        if (_readMode == Recent)
        {
            ReplayRecentLocked(_nextRecent);
            // Intervening moves can bring a recent token to the front
            // early. Give its reads a chance to change the candidate.
            if (_policy.WindowHead?.Value.Observed is < 0)
                FlushRecentLocked();
        }

        if (!_policy.CanAdmitOne)
            return false;

        // Leave at least half the window outside the delayed set.
        if (reads && _coldStartEnabled && _writeMaintenanceThreshold > 1)
            EnableRecentIfEligible();
        return true;
    }

    private void ReplayRecentLocked(int slot)
    {
        var recent = _recent!;
        if (recent[slot] is not { } token)
            return;

        recent[slot] = null;
        // A normal read offer (e.g. saturation or a lost CAS) may have
        // consumed this count already. Only readers can increase it.
        if (token.Observed >= 0 || PolicyEntry.ProtectedSlot(token.Observed) >= 0)
            return;
        int hits = PolicyEntry.Hits(Interlocked.Exchange(ref token.Observed, 0));
        if (hits > 0 && token.Node is { IsAlive: true } node)
        {
            Volatile.Write(ref token.Observed, _observationWindow);
            _policy.RecordAccess(node, hits);
        }
    }

    private void FlushRecentLocked()
    {
        if (_readMode != Recent)
            return;
        Volatile.Write(ref _readMode, Buffered);
        int capacity = _recent!.Length;
        for (int i = 0; i < capacity; i++)
            ReplayRecentLocked((_nextRecent + i) & (capacity - 1));
    }

    internal void OnRemove(PolicyEntry token)
    {
        lock (_policyGate)
            OnRemoveLocked(token);
    }

    internal void OnRemoveLocked(PolicyEntry token)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (token.Node is null)
        {
            if (token.PendingPolicyWrites == 0)
                return;

            // No node has been admitted. A pending publish followed by
            // removal cancels at the head without admitting a victim or
            // queuing a second event. Never pass a different identity.
            int budget = MaximumWriteDrainPerPass;
            while (
                budget-- != 0
                && _pendingWrites.TryPeekLocked(out var head)
                && ReferenceEquals(head.Token, token)
            )
                TryDequeueWriteLocked(out _);
            if (token.PendingPolicyWrites == 0)
                return;
        }

        EnqueueWriteLocked(PolicyWriteEvent.Remove(token));
    }

    public void Clear(PolicyOwner? owner = null)
    {
        lock (_policyGate)
        {
            _pendingWrites.Clear(ReleasePendingWrite);
            ResetReadBurstLocked();
            DrainAccessesLocked(MaximumReadDrainPerPass);
            ResetPolicyLocked(owner);
            _evictionPending = false;
            UpdateWriteMaintenanceSignalLocked();
            UpdateMaintenanceSignalLocked();
        }
    }

    public bool CleanUp(bool replayedWrites = false) => CleanUp(replayedWrites, out _);

    internal bool CleanUp(bool replayedWrites, out int reads)
    {
        lock (_policyGate)
        {
            _beforeMaintenance?.Invoke();
            FlushRecentLocked();
            // Replay published resident accesses before queued writes select eviction victims.
            reads = DrainAccessesLocked(MaximumReadDrainPerPass);
            // The journal pass already aged the FIFO by its admissions.
            // Spending the unused read budget here would immediately close
            // the slots it just opened, especially with only a few writers.
            if (!replayedWrites || _readDrainRequested)
                _protectedReads?.Replay(MaximumReadDrainPerPass - reads);
            if (_readDrainRequested || _pendingWrites.Queued != 0)
            {
                ResetReadBurstLocked();
            }
            else if (reads != 0 && _readPacingClock is not null)
            {
                if (_burstReads == 0)
                {
                    _readBurstStart = _readPacingClock.GetTimestamp();
                }
                _burstReads += reads;
            }
            DrainWritesLocked(MaximumWriteDrainPerPass);
            bool writesRemain = _pendingWrites.Queued != 0;
            IReadOnlyList<PolicyNode<PolicyEntry>> maintained;
            try
            {
                maintained = _policy.Maintain();
            }
            finally
            {
                EnableReadRecordingIfInitializedLocked();
            }
            Process(maintained);
            _beforeMaintenanceSignalClear?.Invoke();
            bool writesPending = UpdateWriteMaintenanceSignalLocked();
            return writesRemain || writesPending || UpdateMaintenanceSignalLocked();
        }
    }

    /// <summary>
    /// Returns whether correctness-relevant policy writes are waiting for the owner.
    /// </summary>
    public bool HasPendingWrites => _pendingWrites.Queued != 0;

    internal bool WriteMaintenanceRequested => Volatile.Read(ref _writeMaintenanceSignal) != 0;

    private void AdvanceObservationWindowLocked(int step)
    {
        // Keep zero and negative values available for unobserved and counted
        // entries. A stamp from a previous lap is at most a locality hint.
        int next =
            _observationWindow > int.MaxValue - step
                ? FirstObservationWindow
                : _observationWindow + step;
        Volatile.Write(ref _observationWindow, next);
        _windowReads = 0;
    }

    private void ResetReadBurstLocked()
    {
        if (_burstReads != 0 || _sustainedBurst)
        {
            AdvanceObservationWindowLocked(2);
        }
        _burstReads = 0;
        Volatile.Write(ref _sustainedBurst, false);
    }

    // Called by the owner under the shared gate. Let the sketch see a full sample of
    // observations after any mutation before pacing sustained read-only pressure.
    internal bool ShouldPaceReadsLocked()
    {
        if (
            _burstReads < MinimumReadSample
            || _readDrainRequested
            || _evictionPending
            || HasPendingWrites
        )
        {
            return false;
        }

        // A large sketch can take many milliseconds even on a saturated worker.
        // After the initial sample, budget at least one population of observations
        // across 64 wakeups. Small caches still replay four full passes.
        if (
            _burstReads
            < (_sustainedBurst ? (_policy.ResidentCount + 63L) / 64 : _policy.SketchSampleSize)
        )
        {
            return false;
        }

        // At larger sizes use the rate equivalent of 10,000 reads in 4 ms.
        long minimumTicks = (_sustainedBurst ? 1 : 4) * TimeSpan.TicksPerMillisecond;
        var window = TimeSpan.FromTicks(Math.Max(minimumTicks, _burstReads * 4));
        TimeSpan elapsed = _readPacingClock!.GetElapsedTime(_readBurstStart);
        // Keep consuming normally across short bursts and changes of working set.
        // Only continuous, fast, read-only traffic qualifies for a one-shot pause.
        if (!_sustainedBurst && elapsed < window && elapsed < TimeSpan.FromMilliseconds(16))
            return false;
        if (_sustainedBurst)
            _windowReads += _burstReads;
        _burstReads = 0;
        Volatile.Write(ref _sustainedBurst, elapsed < window);
        if (_sustainedBurst)
        {
            // Replaying one population of sampled reads can still miss
            // many established keys. Age the hints after a full sketch
            // sample and allow the preceding sample as a grace period.
            if (_windowReads >= Math.Max(16L * MinimumReadSample, _policy.SketchSampleSize))
            {
                AdvanceObservationWindowLocked(1);
            }
            _pendingAccesses.TryRememberFull();
        }
        return _sustainedBurst;
    }

    public bool ShouldDeferWriteMaintenance =>
        _writeMaintenanceThreshold > 1
        && Volatile.Read(ref _writeMaintenanceSignal) == 0
        && _pendingWrites.Queued < _writeMaintenanceThreshold
        && Volatile.Read(ref _writeCapacityPressure) == 0;

    /// <summary>
    /// Drains one bounded snapshot of queued writes.  The caller must invoke this only at an engine
    /// boundary where policy callbacks are allowed to enqueue their own exact removal events; a
    /// caller that requires quiescence should repeat while <see cref="HasPendingWrites"/> is true.
    /// </summary>
    public void FlushWrites()
    {
        lock (_policyGate)
        {
            FlushWritesLocked();
            UpdateWriteMaintenanceSignalLocked();
        }
    }

    /// <summary>
    /// Claims the write maintenance signal when a reliable write is waiting. The caller owns
    /// scheduling after a successful claim; this method never invokes the scheduler.
    /// </summary>
    public bool TryRequestWriteMaintenance() =>
        _pendingWrites.Queued != 0
        && Volatile.Read(ref _writeMaintenanceSignal) == 0
        && Interlocked.CompareExchange(ref _writeMaintenanceSignal, 1, 0) == 0;

    public void ResetReadMaintenanceSignalAfterFallback()
    {
        lock (_policyGate)
        {
            Volatile.Write(ref _maintenanceSignal, 0);
        }
    }

    public void RequestReadDrain(bool explicitCleanup = false)
    {
        lock (_policyGate)
        {
            FlushRecentLocked();
            if (explicitCleanup)
                _protectedReads?.Replay();
            _readDrainRequested = true;
        }
    }

    public WriteBufferStatistics GetWriteBufferStatistics() => _pendingWrites.GetStatistics();

    internal StripedReadBuffer<PolicyEntry> ReadBufferForTesting => _pendingAccesses;

    public ReadBufferStatistics GetReadBufferStatistics() => _pendingAccesses.GetStatistics();

    // Scan both bounded sets only for diagnostics. An entry can still
    // occupy an old recent slot after promotion. Its stamp selects the
    // only set that counts it.
    internal int PendingRecentHits
    {
        get
        {
            int count = Volatile.Read(ref _protectedReads)?.PendingHits ?? 0;
            if (
                Volatile.Read(ref _readMode) != Recent
                || Volatile.Read(ref _recent) is not { } recent
            )
                return count;

            for (int i = 0; i < recent.Length; i++)
            {
                if (Volatile.Read(ref recent[i]) is { } token)
                {
                    int observed = Volatile.Read(ref token.Observed);
                    if (observed < 0 && PolicyEntry.ProtectedSlot(observed) < 0)
                        count += PolicyEntry.Hits(observed);
                }
            }
            return count;
        }
    }

    internal void AssertInvariants()
    {
        lock (_policyGate)
        {
            _policy.AssertInvariants();
            HashSet<PolicyNode<PolicyEntry>> nodes =
            [
                .. _policy.Snapshot(hottest: false, int.MaxValue),
            ];
            _protectedReads?.AssertInvariants(nodes);

            WriteBufferStatistics statistics = _pendingWrites.GetStatistics();
            if (statistics.Queued > statistics.Capacity)
            {
                throw new InvalidOperationException("Policy write buffer exceeds its capacity.");
            }

            List<PolicyWriteEvent> pendingWrites = [];
            if (_pendingWrites.CopyTo(pendingWrites) != statistics.Queued)
            {
                throw new InvalidOperationException(
                    "Policy pending-write transport is inconsistent."
                );
            }

            Dictionary<PolicyEntry, int> observedPendingWrites = [];
            foreach (PolicyWriteEvent pendingWrite in pendingWrites)
            {
                observedPendingWrites.TryGetValue(pendingWrite.Token, out int count);
                observedPendingWrites[pendingWrite.Token] = count + 1;
                if (pendingWrite.Token.Node is { } node && !nodes.Contains(node))
                {
                    throw new InvalidOperationException(
                        "A pending-write token points at an unknown policy node."
                    );
                }
            }

            if (
                observedPendingWrites.Any(static pair => pair.Key.PendingPolicyWrites != pair.Value)
            )
            {
                throw new InvalidOperationException("Policy pending-write metadata is stale.");
            }

            foreach (PolicyNode<PolicyEntry> node in nodes)
            {
                PolicyEntry token = node.Value;
                int observedCount = observedPendingWrites.GetValueOrDefault(token);
                if (
                    !node.IsAlive
                    || !ReferenceEquals(token.Node, node)
                    || token.PendingPolicyWrites != observedCount
                )
                {
                    throw new InvalidOperationException("A policy node has a stale identity link.");
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_policyGate)
        {
            _pendingWrites.Dispose(ReleasePendingWrite);
            ResetPolicyLocked();
            Volatile.Write(ref _maintenanceSignal, 0);
            Volatile.Write(ref _writeMaintenanceSignal, 0);
            _readDrainRequested = false;
            _evictionPending = false;
        }

        _pendingAccesses.Dispose();
    }

    private void EnqueueWriteLocked(PolicyWriteEvent write)
    {
        FlushRecentLocked();
        ResetReadBurstLocked();
        // Count this intent before making room. A full queue can replay an
        // older publish or evict this token while draining the preceding batch.
        // Every writer and the only consumer hold the same gate.
        write.Token.PendingPolicyWrites = checked(write.Token.PendingPolicyWrites + 1);
        if (!_pendingWrites.TryEnqueueLocked(write) && !MakeRoomAndEnqueueLocked(write))
            return;

        // Keep deferred pressure checks under the measured eligibility branch; immediate writes must not arm the backstop (ADR 0013).
        // ReSharper disable once InvertIf
        if (_writeMaintenanceThreshold > 1)
        {
            // Deferral uses unit weights, so the maintained size equals resident count.
            // Pending updates/removes still conservatively overestimate residency.
            int pressure =
                _policy.WeightedSize + _pendingWrites.Queued > _maximumResidentCount ? 1 : 0;
            if (_writeCapacityPressure != pressure)
            {
                Volatile.Write(ref _writeCapacityPressure, pressure);
            }
        }
    }

    private bool MakeRoomAndEnqueueLocked(PolicyWriteEvent write)
    {
        bool accepted = false;
        try
        {
            // Preserve the same bounded read-before-admission ordering as
            // scheduled maintenance. A write cannot silently disappear.
            while (!_pendingWrites.IsDisposed)
            {
                if (_pendingAccesses.HasPublished)
                    DrainAccessesLocked(MaximumReadDrainPerPass);
                if (DrainWritesLocked(MaximumWriteDrainPerPass) == 0)
                    throw new InvalidOperationException(
                        "The full write buffer reported no queued event."
                    );
                if (_pendingWrites.TryEnqueueLocked(write))
                {
                    accepted = true;
                    return true;
                }
            }
            return false;
        }
        finally
        {
            if (!accepted)
                ReleasePendingWrite(write);
        }
    }

    private static void ReleasePendingWrite(PolicyWriteEvent write)
    {
        if (write.Token.PendingPolicyWrites <= 0)
        {
            throw new InvalidOperationException("A policy write token count underflowed.");
        }

        write.Token.PendingPolicyWrites--;
    }

    private int DrainWritesLocked(int budget)
    {
        int batchSize = Math.Min(_pendingWrites.Queued, budget);
        if (batchSize == 0)
        {
            if (!_evictionPending)
            {
                return 0;
            }

            ProcessWriteEvictionsLocked();
            _evictionPending = false;

            return 0;
        }

        _evictionPending = true;
        int drained = 0;
        while (drained < batchSize && TryDequeueWriteLocked(out PolicyWriteEvent write))
        {
            drained++;
            ApplyWriteLocked(write);
        }

        ProcessWriteEvictionsLocked();
        _evictionPending = false;

        return drained;
    }

    // Keep the admission boundary for each change. Weighted admissions
    // usually select one or two victims, so reuse the policy owner's buffer
    // instead of allocating a list and backing array for each change.
    private PolicyEntry? FinishAdmissionLocked(
        PolicyNode<PolicyEntry> node,
        IReadOnlyList<PolicyNode<PolicyEntry>> overflow
    )
    {
        if (!node.IsAlive)
            Process(overflow);
        else if (
            !_unitWeight
            && overflow.Count == 0
            && _policy.TryFinishWeightedAdmission(out var victim)
        )
        {
            if (victim is not null)
                return DetachVictim(victim);
        }
        else
            ProcessWriteEvictionsLocked(overflow);
        return null;
    }

    private void ProcessWriteEvictionsLocked(
        IReadOnlyList<PolicyNode<PolicyEntry>>? overflow = null
    )
    {
        // One scratch list per owner. A callback re-entering the policy cannot
        // borrow the in-flight batch. Do not retain victims or oversized buffers.
        var victims = _writeVictims ?? [];
        _writeVictims = null;
        try
        {
            _policy.EvictEntries(victims);
            if (overflow is { Count: > 0 })
                ProcessBoth(overflow, victims);
            else if (victims.Count != 0)
                Process(victims);
        }
        finally
        {
            if (victims.Capacity <= MaximumWriteDrainPerPass)
            {
                victims.Clear();
                _writeVictims = victims;
            }
        }
    }

    private void FlushWritesLocked()
    {
        // Process one captured bounded batch. Engine eviction callbacks detach
        // the exact node before invoking RemoveCurrentEntryLocked, so ordinary
        // removal does not enqueue a second policy event. Keeping this batch
        // bounded still protects the boundary if a newer event is concurrently
        // pending for the same token or a custom policy callback re-enters.
        int budget = _pendingWrites.Queued;
        if (budget != 0 || _evictionPending)
        {
            DrainWritesLocked(budget);
        }
    }

    private bool TryDequeueWriteLocked(out PolicyWriteEvent write)
    {
        if (_pendingWrites.TryDequeueLocked(out write))
        {
            ReleasePendingWrite(write);
            return true;
        }

        write = default;
        return false;
    }

    private void ApplyWriteLocked(PolicyWriteEvent write)
    {
        PolicyEntry token = write.Token;
        // FIFO plus the exact identity's outstanding count identifies the
        // last write. Replaying an earlier publish could evict a live entry
        // on behalf of an already invalidated or reweighted mapping.
        if (token.PendingPolicyWrites != 0)
            return;

        PolicyNode<PolicyEntry>? node = token.Node;
        if (write.IsRemoval)
        {
            if (node is not null)
            {
                token.Node = null;
                _policy.TryRemove(node);
            }
            return;
        }
        if (node is not null && node.IsAlive)
        {
            IReadOnlyList<PolicyNode<PolicyEntry>> evicted = _policy.UpdateWeightDeferred(
                node,
                write.Weight
            );
            if (evicted.Count != 0)
            {
                Process(evicted);
            }
            return;
        }

        node = NewNode(token, write.Weight);
        token.Node = node;
        IReadOnlyList<PolicyNode<PolicyEntry>> added;
        try
        {
            added = _policy.AddDeferred(node);
        }
        finally
        {
            EnableReadRecordingIfInitializedLocked();
        }
        if (added.Count != 0)
        {
            Process(added);
        }
    }

    // An entry is its own first node. A retired node cannot be admitted again.
    private static PolicyNode<PolicyEntry> NewNode(PolicyEntry token, long weight)
    {
        if (token.Queue != PolicyQueue.None)
            return new PolicyNode<PolicyEntry>.Standalone(token, weight, token.Hash);
        token.SetWeight(weight);
        return token;
    }

    private int DrainAccessesLocked(int budget)
    {
        // A single reader can request maintenance. Only contention grows
        // the table beyond the locality limit, and the table never shrinks.
        if (
            !_unitWeight
            && _repeatSampling == RepeatSampling.None
            && _pendingAccesses.ExpandedForContention
        )
            _repeatSampling = RepeatSampling.WhileDraining;
        int reads = _pendingAccesses.DrainTo(_accessConsumer, budget);
        if (reads > 0)
            AgeObservationsLocked(reads * ReadBufferThreadProbe.RepeatSampleInterval);
        return reads;
    }

    // Direct replay and the consumer must age the same hints when readers
    // change. Charge buffered traffic at the repeat sampling interval to
    // allow for lost offers. The estimate only advances the locality
    // window. It gives no additional hits to the frequency sketch.
    private void AgeObservationsLocked(int reads)
    {
        if (_repeatSampling != RepeatSampling.ExpirationHeadroom)
            return;
        _windowReads += reads;
        if (_windowReads >= _policy.ResidentCount)
            AdvanceObservationWindowLocked(1);
    }

    // Cohorts can expire long before there is a capacity victim. In that
    // interval, replay each first observation and probation promotion but
    // sample repeated moves. Leave a quarter of both limits for training
    // at the normal rate before admissions start displacing live keys.
    internal void ObserveResidencyLocked()
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (_repeatSampling == RepeatSampling.Turnover)
            return;

        int count = _policy.ResidentCount;
        if (
            count >= MinimumReadSample
            && _maximumResidentCount is int limit
            && count < limit - (limit >> 2)
            && _policy.WeightedSize < Maximum - (Maximum >> 2)
        )
        {
            if (_repeatSampling != RepeatSampling.ExpirationHeadroom)
                _repeatSampling = RepeatSampling.ExpirationHeadroom;
        }
        else if (_repeatSampling == RepeatSampling.ExpirationHeadroom)
            UpdateRepeatSamplingLocked();
    }

    private void UpdateRepeatSamplingLocked()
    {
        if (
            _repeatSampling != RepeatSampling.ExpirationHeadroom
            && (
                _unitWeight || _policy.SampleRepeats == (_repeatSampling == RepeatSampling.Turnover)
            )
        )
            return;
        _repeatSampling =
            _unitWeight ? RepeatSampling.None
            : _policy.SampleRepeats ? RepeatSampling.Turnover
            : _pendingAccesses.ExpandedForContention ? RepeatSampling.WhileDraining
            : RepeatSampling.None;
    }

    private bool UpdateMaintenanceSignalLocked()
    {
        if (HasReadMaintenanceWorkLocked())
        {
            Volatile.Write(ref _maintenanceSignal, ReadWorkerActive);
            return true;
        }

        // A full stripe is always a backlog when its head is published. A full offer racing
        // this handoff either claims the cleared signal or is covered by the second check.
        // Smaller background tails remain delayable until a full offer, write or cleanup.
        Volatile.Write(ref _maintenanceSignal, 0);
        if (!HasReadMaintenanceWorkLocked())
        {
            _readDrainRequested = false;
            return false;
        }

        Volatile.Write(ref _maintenanceSignal, ReadWorkerActive);
        return true;
    }

    private bool HasReadMaintenanceWorkLocked() =>
        _readDrainRequested ? _pendingAccesses.HasPublished : _pendingAccesses.HasBacklog;

    private bool UpdateWriteMaintenanceSignalLocked()
    {
        if (_pendingWrites.Queued != 0)
        {
            Volatile.Write(ref _writeMaintenanceSignal, 1);
            return true;
        }

        Volatile.Write(ref _writeMaintenanceSignal, 0);
        return false;
    }

    private void EnableReadRecordingIfInitializedLocked()
    {
        // Initialization is monotonic within one policy generation. Publish only the transition,
        // so resident reads need not visit policy/sketch fields changed by the maintenance owner.
        if (_readMode == Cold && _policy.IsSketchInitialized)
        {
            Volatile.Write(ref _readMode, Buffered);
        }
    }

    private void ResetPolicyLocked(PolicyOwner? owner = null)
    {
        Volatile.Write(ref _directReader, 0);
        _recent = null;
        _nextRecent = 0;
        _protectedReads = null;
        _establishedReads = 0;
        WindowTinyLfuPolicy<PolicyEntry> replacement = CreatePolicy(owner);
        _policy.RetireAll(static node =>
        {
            var token = node.Value;
            if (ReferenceEquals(token.Node, node))
                token.Node = null;
        });
        // Close cold-start read admission before publishing the replacement. An overlapping
        // read that already passed the old flag still carries its exact, retired entry token.
        Volatile.Write(ref _readMode, _coldStartEnabled ? Cold : Buffered);
        Volatile.Write(ref _policy, replacement);
        UpdateRepeatSamplingLocked();
    }

    private WindowTinyLfuPolicy<PolicyEntry> CreatePolicy(PolicyOwner? owner)
    {
        return new WindowTinyLfuPolicy<PolicyEntry>(
            Maximum,
            seed: _policySeed,
            maximumCount: _maximumResidentCount,
            lazySketch: _coldStartEnabled,
            unitWeight: _unitWeight,
            owner: owner
        );
    }

    private void ConsumeAccess(PolicyEntry token)
    {
        if (token.Node is { IsAlive: true } node)
        {
            // A run of existing protected hits identifies a stable working
            // set. A promotion or window hit needs immediate recency feedback.
            // Plain caches retain their original cold-start policy.
            if (!_coldStartEnabled)
            {
                if (node.Queue != PolicyQueue.Protected)
                {
                    _establishedReads = 0;
                    // Check before RecordAccess moves the node. An access at
                    // the newest end gives evidence of recent reuse.
                    if (!_unitWeight && node is { Queue: PolicyQueue.Window, Next: null })
                        _windowTailHit = true;
                }
                else if (_establishedReads < MaximumReadDrainPerPass)
                    _establishedReads++;
            }
            // A saturated counter or lost CAS can reach the ordinary ring.
            // Consume its completed hits but keep a protected slot armed.
            int stamp = token.Observed;
            // Give a repeat credit without replaying every deferred hit.
            int hits = stamp is > 0 and <= PolicyEntry.MaxDeferredRenewals ? 2 : 1;
            if (stamp < 0)
            {
                int next =
                    PolicyEntry.ProtectedSlot(stamp) >= 0
                        ? stamp | PolicyEntry.ProtectedHitMask
                        : _observationWindow;
                hits += PolicyEntry.Hits(Interlocked.Exchange(ref token.Observed, next));
            }
            else if (stamp != _observationWindow)
                Volatile.Write(ref token.Observed, _observationWindow);
            if (
                _policy.RecordAccess(node, hits)
                && _observeProtected
                && (_coldStartEnabled || _establishedReads >= MaximumReadDrainPerPass)
                && stamp >= 0
                && node.Queue == PolicyQueue.Protected
                && token.Generation == 0
            )
                (_protectedReads ??= new ProtectedReadWindow(_policy)).Observe(token);
        }
    }

    private static uint CreatePolicySeed()
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        RandomNumberGenerator.Fill(bytes);
        return BitConverter.ToUInt32(bytes);
    }

    private void Process(IReadOnlyList<PolicyNode<PolicyEntry>> changed)
    {
        Exception? firstFailure = null;
        // Keep indexed traversal: foreach over IReadOnlyList allocates an interface enumerator during policy maintenance.
        // ReSharper disable once ForCanBeConvertedToForeach
        for (int index = 0; index < changed.Count; index++)
            ProcessVictim(changed[index], ref firstFailure);

        if (firstFailure is not null)
        {
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    private void ProcessVictim(PolicyNode<PolicyEntry> node, ref Exception? firstFailure)
    {
        try
        {
            ProcessVictim(node);
        }
        catch (Exception exception)
        {
            firstFailure ??= exception;
        }
    }

    private void ProcessVictim(PolicyNode<PolicyEntry> node)
    {
        if (DetachVictim(node) is { } victim)
            _evicted(victim);
    }

    private PolicyEntry? DetachVictim(PolicyNode<PolicyEntry> node)
    {
        UpdateRepeatSamplingLocked();
        PolicyEntry token = node.Value;
        // The callback for an old victim can run after the same token
        // has been re-admitted. Both the node and the latest intent matter.
        if (!ReferenceEquals(token.Node, node))
            return null;
        _protectedReads?.Forget(token);
        token.Node = null;
        return token.PendingPolicyWrites == 0 ? token : null;
    }

    private void ProcessBoth(
        IReadOnlyList<PolicyNode<PolicyEntry>> first,
        IReadOnlyList<PolicyNode<PolicyEntry>> second
    )
    {
        Exception? firstFailure = null;
        try
        {
            Process(first);
        }
        catch (Exception exception)
        {
            firstFailure = exception;
        }

        try
        {
            Process(second);
        }
        catch (Exception exception)
        {
            firstFailure ??= exception;
        }

        if (firstFailure is not null)
        {
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    // Publication weights are validated as nonnegative before admission.
    private readonly record struct PolicyWriteEvent(PolicyEntry Token, long Weight)
    {
        internal bool IsRemoval => Weight < 0;

        internal static PolicyWriteEvent Remove(PolicyEntry token) => new(token, -1);
    }
}
