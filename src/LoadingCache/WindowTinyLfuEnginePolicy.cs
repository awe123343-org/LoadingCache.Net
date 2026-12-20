using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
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
    private const int MaximumWriteDrainPerPass = 256;
    private readonly object _policyGate;

    // A single request may cover many passes. Producers can use spare
    // stripes while waiting for the first pass. After that, the worker
    // frees slots continuously and producers stay on their own stripes.
    private const int ReadWorkerRequested = 2;
    private const int ReadWorkerActive = 1;
    private int _maintenanceSignal;
    private int _writeMaintenanceSignal;
    private readonly int _writeMaintenanceThreshold;
    private int _writeCapacityPressure;
    private bool _readDrainRequested;
    private long _readBurstStart;
    private readonly TimeProvider? _readPacingClock;
    private long _burstReads;
    private bool _sustainedBurst;
    private int _observationWindow = 2;
    private long _windowReads;
    private bool _evictionPending;
    private List<PolicyNode<PolicyEntry>>? _writeVictims;
    private int _bulkCursor;
    private int _previousWriter;
    private int _sameWriterCount;
    private bool _previousPressure;

    // Keep the ordinary hit down to the same single mode check as cold start.
    private const int Buffered = 0;
    private const int Cold = 1;
    private const int Recent = 2;
    private int _readMode;

    // Under mixed traffic a few new entries can account for most reads.
    // Only the writer changes these references. Readers already have their
    // exact token and need neither a slot reservation nor a shared cursor.
    private const int RecentCapacity = MaximumReadDrainPerPass / 2;
    private PolicyEntry?[]? _recent;
    private int _nextRecent;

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
        bool recordReadStatistics = true,
        bool deferWriteMaintenance = false,
        TimeProvider? readPacingClock = null,
        bool unitWeight = false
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
        _policy = CreatePolicy();
        _readMode = _coldStartEnabled ? Cold : Buffered;
        _pendingAccesses = new StripedReadBuffer<PolicyEntry>(
            readStripeCount,
            readStripeCapacity,
            recordReadStatistics
        );
        _pendingWrites = new BoundedWriteBuffer<PolicyWriteEvent>(writeBufferCapacity, _policyGate);
        _writeMaintenanceThreshold = deferWriteMaintenance
            ? Math.Max(1, writeBufferCapacity / 4)
            : 1;
    }

    public long Maximum { get; private set; }

    internal bool IsSketchInitialized => Volatile.Read(ref _policy).IsSketchInitialized;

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
            _sameWriterCount = 0;
            ResetReadBurstLocked();
            FlushRecentLocked();
            FlushWritesLocked();
            DrainAccessesLocked(MaximumReadDrainPerPass);
            IReadOnlyList<PolicyNode<PolicyEntry>> countChanged = [];
            if (!weighted)
            {
                _maximumResidentCount = checked((int)maximum);
                countChanged = _policy.SetMaximumCount(_maximumResidentCount);
            }

            IReadOnlyList<PolicyNode<PolicyEntry>> changed;
            try
            {
                changed = _policy.SetMaximum(maximum);
            }
            finally
            {
                EnableReadRecordingIfInitializedLocked();
            }
            Maximum = maximum;
            ProcessBoth(countChanged, changed);
        }
    }

    public IReadOnlyList<PolicyEntry> Snapshot(bool hottest, int limit)
    {
        lock (_policyGate)
        {
            FlushWritesLocked();
            FlushRecentLocked();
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
    public void OnAccess(PolicyEntry entryToken)
    {
        int mode = Volatile.Read(ref _readMode);
        if (mode == Cold || TryCountRecentHit(entryToken))
            return;
        // A resident hit only needs to publish a best-effort policy observation. Keep the common
        // accepted path unscheduled; a later write/explicit cleanup will drain it. A full stripe
        // is the bounded backpressure signal that asks the maintenance coordinator for a worker.
        // This mirrors Caffeine's delayable read-buffer scheduling without dropping the signal
        // recovery path when a previously requested worker was rejected.
        if (_pendingAccesses.TryOffer(entryToken) == ReadBufferOfferResult.Full)
        {
            if (Volatile.Read(ref _maintenanceSignal) == 0)
                RequestReadMaintenance();
            else if (_readPacingClock is not null && ReadBufferThreadProbe.SampleFull())
                CheckLocalityChange(entryToken);
        }
    }

    // The complement of zero through fifteen hits fits in the unused
    // negative range. On saturation or contention fall back to the ring.
    private static bool TryCountRecentHit(PolicyEntry token)
    {
        int observed = Volatile.Read(ref token.Observed);
        return observed is < 0 and >= -15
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

    private void CheckLocalityChange(PolicyEntry token)
    {
        // A large sequential scan can look like a constant change of
        // locality. Let a draining consumer make progress without sending
        // every producer across the same ring counters looking for space.
        bool pending = Volatile.Read(ref _maintenanceSignal) == ReadWorkerRequested;
        bool paced = Volatile.Read(ref _sustainedBurst);
        if (!pending && !paced)
            return;
        if (
            unchecked(
                (uint)(Volatile.Read(ref _observationWindow) - Volatile.Read(ref token.Observed))
            ) <= 1
        )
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

    internal void PublishUnit(PolicyEntry token)
    {
        BeginChanges();
        if (_readMode == Recent)
            Volatile.Write(ref token.Observed, -1);
        Reconcile(token, false);
        FinishChanges();
    }

    internal void BeginChanges()
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        ResetReadBurstLocked();
        if (!_pendingAccesses.HasPublished)
            return;
        DrainAccessesLocked(MaximumReadDrainPerPass);
        EnableRecentIfEligible();
    }

    // A write stream can run indefinitely without scheduling the
    // general FIFO or calling CleanUp. Spend at most one adaptive
    // transfer budget per captured batch, including an inline admit.
    internal void FinishChanges()
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (!_policy.AdaptationDue)
            return;
        FlushRecentLocked();
        Process(_policy.Maintain());
    }

    private void EnableRecentIfEligible()
    {
        if (_readMode == Buffered && _policy.WindowMaximum >= 2 * RecentCapacity)
        {
            _recent ??= new PolicyEntry?[RecentCapacity];
            Volatile.Write(ref _readMode, Recent);
        }
    }

    // Only untimed unit entries use the concurrent handoff. An identity
    // can be published once and then retired, never made live again. A
    // retired publish cancels even if its removal is still in transit.
    internal void Reconcile(PolicyEntry token, bool retired)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (retired)
        {
            if (token.Node is { } old)
            {
                token.Node = null;
                _policy.TryRemove(old);
            }
            return;
        }
        if (token.Node is not null)
            return;
        if (_readMode == Recent)
        {
            ReplayRecentLocked(_nextRecent);
            if (_policy.WindowHead?.Value.Observed is < 0)
                FlushRecentLocked();
        }
        token.Node = token;
        if (_policy.CanAdmitUnit)
            ProcessVictim(_policy.AdmitOne(token));
        else if (_policy.CanFill(1))
        {
            _policy.FillOne(token);
            EnableReadRecordingIfInitializedLocked();
        }
        else
        {
            Process(_policy.Add(token));
            EnableReadRecordingIfInitializedLocked();
        }

        if (token.Node is null)
            return;
        if (token.Observed < -1)
            EnableRecentIfEligible();
        if (_readMode == Recent)
        {
            _recent![_nextRecent] = token;
            _nextRecent = (_nextRecent + 1) & (RecentCapacity - 1);
        }
        else
        {
            if (token.Observed >= 0)
                return;
            int hits = ~Interlocked.Exchange(ref token.Observed, 0);
            if (hits > 0)
                _policy.RecordAccess(token, hits);
        }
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
            && token.OwnerId == 0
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
                Volatile.Write(ref token.Observed, -1);
                _nextRecent = (_nextRecent + 1) & (RecentCapacity - 1);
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
        if (token.Observed >= 0)
            return;
        int hits = ~Interlocked.Exchange(ref token.Observed, 0);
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
        for (int i = 0; i < RecentCapacity; i++)
            ReplayRecentLocked((_nextRecent + i) & (RecentCapacity - 1));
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

    public void Clear()
    {
        lock (_policyGate)
        {
            _pendingWrites.Clear(ReleasePendingWrite);
            ResetReadBurstLocked();
            DrainAccessesLocked(MaximumReadDrainPerPass);
            ResetPolicyLocked();
            _evictionPending = false;
            UpdateWriteMaintenanceSignalLocked();
            UpdateMaintenanceSignalLocked();
        }
    }

    public bool CleanUp()
    {
        lock (_policyGate)
        {
            _beforeMaintenance?.Invoke();
            FlushRecentLocked();
            // Replay published resident accesses before queued writes select eviction victims.
            int reads = DrainAccessesLocked(MaximumReadDrainPerPass);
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

    // A stream of additions from one thread can keep starting a worker
    // competing for the gate this writer already owns. Help only after
    // releasing the entry monitor. Preserve read-before-write ordering.
    internal void AssistSingleWriteLocked(bool forceWriteMaintenance)
    {
        Debug.Assert(Monitor.IsEntered(_policyGate));
        if (_pendingWrites.Queued == 0)
            return;
        bool pressure = _writeCapacityPressure != 0;
        int writer = Environment.CurrentManagedThreadId;
        if (forceWriteMaintenance || _previousWriter != writer || _previousPressure != pressure)
        {
            _previousPressure = pressure;
            _previousWriter = writer;
            _sameWriterCount = 0;
            return;
        }
        // Batch across multiple writers. Assist only after at least one full
        // drain budget from the same writer under the same capacity conditions.
        if (_sameWriterCount < MaximumWriteDrainPerPass)
        {
            _sameWriterCount++;
            return;
        }
        // Respect the normal start threshold during a fill. At capacity
        // only a single, isolated admission is eligible for assistance.
        int batch = pressure ? 1 : _writeMaintenanceThreshold;
        if (
            _pendingWrites.Queued != batch
            || batch > MaximumWriteDrainPerPass
            || _evictionPending
            || _readDrainRequested
            || Volatile.Read(ref _writeMaintenanceSignal) != 0
            || Volatile.Read(ref _maintenanceSignal) != 0
        )
            return;

        if (!TryReplayBeforeAdmissionLocked(out _))
            return;
        DrainWritesLocked(batch);
        Process(_policy.Maintain());
    }

    private void AdvanceObservationWindowLocked(int step)
    {
        // Keep zero and negative values available for unobserved and recent
        // entries. A stamp from a previous lap is at most a locality hint.
        int next = _observationWindow > int.MaxValue - step ? 2 : _observationWindow + step;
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
        const int minimum = 4 * MaximumReadDrainPerPass;
        if (_burstReads < minimum || _readDrainRequested || _evictionPending || HasPendingWrites)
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
            if (_windowReads >= Math.Max(16L * minimum, _policy.SketchSampleSize))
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

    public void RequestReadDrain()
    {
        lock (_policyGate)
        {
            FlushRecentLocked();
            _readDrainRequested = true;
        }
    }

    public WriteBufferStatistics GetWriteBufferStatistics() => _pendingWrites.GetStatistics();

    internal StripedReadBuffer<PolicyEntry> ReadBufferForTesting => _pendingAccesses;

    public ReadBufferStatistics GetReadBufferStatistics() => _pendingAccesses.GetStatistics();

    // The backlog is an approximate snapshot, like the striped queue sizes.
    // Scan the bounded set only for diagnostics instead of making every hit
    // update a cache-wide counter.
    internal int PendingRecentHits
    {
        get
        {
            if (
                Volatile.Read(ref _readMode) != Recent
                || Volatile.Read(ref _recent) is not { } recent
            )
                return 0;

            int count = 0;
            for (int i = 0; i < recent.Length; i++)
            {
                if (Volatile.Read(ref recent[i]) is { } token)
                {
                    int observed = Volatile.Read(ref token.Observed);
                    if (observed < 0)
                        count += ~observed;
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

    private void ProcessWriteEvictionsLocked()
    {
        // One scratch list per owner. A callback re-entering the policy cannot
        // borrow the in-flight batch. Do not retain victims or oversized buffers.
        var victims = _writeVictims ?? [];
        _writeVictims = null;
        try
        {
            _policy.EvictEntries(victims);
            if (victims.Count != 0)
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

        if (token.OwnerId == 0)
        {
            token.SetWeight(write.Weight);
            node = token;
        }
        else
        {
            node = new PolicyNode<PolicyEntry>.Standalone(token, write.Weight, token.Hash);
        }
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

    private int DrainAccessesLocked(int budget)
    {
        int reads = _pendingAccesses.DrainTo(_accessConsumer, budget);
        if (reads != 0 && (_pendingWrites.Queued == 0 || reads == MaximumReadDrainPerPass))
        {
            // A read-only or full read batch ends the pressure streak.
            _sameWriterCount = 0;
        }
        return reads;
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

    private void ResetPolicyLocked()
    {
        _recent = null;
        _nextRecent = 0;
        _sameWriterCount = 0;
        WindowTinyLfuPolicy<PolicyEntry> replacement = CreatePolicy();
        while (_policy.RetireFirst() is { } node)
        {
            if (ReferenceEquals(node.Value.Node, node))
                node.Value.Node = null;
        }
        // Close cold-start read admission before publishing the replacement. An overlapping
        // read that already passed the old flag still carries its exact, retired entry token.
        Volatile.Write(ref _readMode, _coldStartEnabled ? Cold : Buffered);
        Volatile.Write(ref _policy, replacement);
    }

    private WindowTinyLfuPolicy<PolicyEntry> CreatePolicy()
    {
        return new WindowTinyLfuPolicy<PolicyEntry>(
            Maximum,
            seed: _policySeed,
            maximumCount: _maximumResidentCount,
            lazySketch: _coldStartEnabled,
            unitWeight: _unitWeight
        );
    }

    private void ConsumeAccess(PolicyEntry token)
    {
        if (token.Node is { IsAlive: true } node)
        {
            // The complementary count plus this ordinary offer is -observed.
            int hits = 1;
            if (token.Observed < 0)
                hits = -Interlocked.Exchange(ref token.Observed, _observationWindow);
            else if (token.Observed != _observationWindow)
                Volatile.Write(ref token.Observed, _observationWindow);
            _policy.RecordAccess(node, hits);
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
        {
            try
            {
                ProcessVictim(changed[index]);
            }
            catch (Exception exception)
            {
                firstFailure ??= exception;
            }
        }

        if (firstFailure is not null)
        {
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    private void ProcessVictim(PolicyNode<PolicyEntry> node)
    {
        PolicyEntry token = node.Value;
        // The callback for an old victim can run after the same token
        // has been re-admitted. Both the node and the latest intent matter.
        if (!ReferenceEquals(token.Node, node))
            return;
        token.Node = null;
        if (token.PendingPolicyWrites == 0)
            _evicted(token);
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
