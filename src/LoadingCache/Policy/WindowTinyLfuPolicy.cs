namespace LoadingCache.Policy;

// Copyright 2014 Ben Manes. Portions of the admission, segment sizing, and jitter
// thresholds are adapted from Caffeine 3.2.4's BoundedLocalCache.java (Apache-2.0,
// commit 836b65c0a83e5d1641ded9c6de578654bc04b2e9):
// https://github.com/ben-manes/caffeine/blob/836b65c0a83e5d1641ded9c6de578654bc04b2e9/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java
// Copyright 2026 Ben Manes. The adaptive hill-climber comparison references Caffeine's
// WindowClimber at commit d885a95eee51fdfe13f450fd9cba80f58f7e0def. This implementation
// uses the local turnover, recency and tiny-cache rules described in ADR-0002.
// The node ownership, long-weight accounting, maintenance budget, and seeded jitter are
// original .NET implementation work. This is an algorithm adaptation, not a source-compatible
// port or a claim of upstream endorsement.
internal sealed class WindowTinyLfuPolicy<T>
    where T : notnull
{
    private const double HillClimberRestartThreshold = 0.05d;
    private const double HillClimberStepPercent = 0.0625d;
    private const double TinyHillClimberStepDecayRate = 0.995d;
    private const double HillClimberStepDecayRate = 0.98d;
    private const int AdmitHashDosThreshold = 6;
    private const int QueueTransferThreshold = 1_000;

    private readonly PolicyOwner _owner;
    private readonly PolicyDeque<T> _window;
    private readonly PolicyDeque<T> _probation;
    private readonly PolicyDeque<T> _protected;
    private readonly bool _unitWeight;
    private readonly FrequencySketch _sketch;
    private readonly bool _lazySketch;
    private readonly bool _adaptive;
    private readonly int _jitterSeed;
    private Random? _jitter;
    private PolicyNode<T>? _candidateHead;
    private int? _maximumCount;
    private long _hitsInSample;
    private long _windowHits;
    private bool _weightPressure;
    private long _positiveAdmissions;
    private long _positiveHits;
    private double _previousSampleHitRate;
    private int _evictionsUntilProbe;
    private int _promotionBalance;
    private int _contestedAdmissions;
    private long _largestAdmission;
    private bool _windowReused;
    private bool _replaceProtected;
    internal long Maximum { get; private set; }
    internal long WeightedSize { get; private set; }
    internal long WindowMaximum { get; private set; }
    internal long ProtectedMaximum { get; private set; }
    internal long MissesInSample { get; private set; }
    internal long Adjustment { get; private set; }
    internal double StepSize { get; private set; }

    internal WindowTinyLfuPolicy(
        long maximum,
        uint seed = 0x9E3779B9u,
        bool adaptive = true,
        int? maximumCount = null,
        bool lazySketch = false,
        bool unitWeight = false,
        PolicyOwner? owner = null
    )
    {
        _owner = owner ?? new();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        if (maximumCount is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumCount),
                maximumCount,
                "The resident count must be positive."
            );
        }

        _unitWeight = unitWeight;
        _window = new(PolicyQueue.Window, unitWeight);
        _probation = new(PolicyQueue.Probation, unitWeight);
        _protected = new(PolicyQueue.Protected, unitWeight);
        Maximum = maximum;
        WindowMaximum = InitialWindowMaximum(maximum);
        ProtectedMaximum = InitialProtectedMaximum(maximum - WindowMaximum);
        _adaptive = adaptive;
        _maximumCount = maximumCount;
        _lazySketch = lazySketch;
        _jitterSeed = unchecked((int)(seed == 0 ? 0xA341316Cu : seed));
        StepSize = maximum <= 512 ? StepMagnitude(maximum) : -StepMagnitude(maximum);
        _sketch = new FrequencySketch(seed);
        if (!lazySketch)
        {
            EnsureSketchInitialized();
        }
    }

    internal int ResidentCount => _window.Count + _probation.Count + _protected.Count;

    internal void AssertInvariants()
    {
        HashSet<PolicyNode<T>> nodes = [];
        _window.AssertInvariants(_owner, nodes);
        _probation.AssertInvariants(_owner, nodes);
        _protected.AssertInvariants(_owner, nodes);

        if (nodes.Count != ResidentCount)
        {
            throw new InvalidOperationException("Policy resident count is inconsistent.");
        }

        long weightedSize = nodes.Sum(static node => node.Weight);

        if (weightedSize != WeightedSize)
        {
            throw new InvalidOperationException("Policy weighted size is inconsistent.");
        }

        if (WeightedSize > Maximum)
        {
            throw new InvalidOperationException("Policy weighted size exceeds its maximum.");
        }

        if (_maximumCount is { } maximumCount && ResidentCount > maximumCount)
        {
            throw new InvalidOperationException("Policy resident count exceeds its maximum.");
        }
    }

    internal long MainMaximum => Maximum - WindowMaximum;

    internal long MainProtectedWeightedSize => _protected.WeightedSize;

    internal int ProtectedCount => _protected.Count;

    internal long SketchSampleSize => _sketch.SampleSize;

    internal long SketchSampleCount => _sketch.SampleCount;

    internal bool IsSketchInitialized => _sketch.IsInitialized;

    internal bool SampleRepeats { get; private set; }

    // Allocation hint only. A complete eviction interval with no window
    // hits suggests that fresh mappings may turn over without being read.
    private volatile bool _coldWindow;
    internal bool ColdWindow => _coldWindow;

    internal bool HasSampleHits => _hitsInSample != 0;

    internal int Frequency(uint hash) => _sketch.Frequency(hash);

    internal IReadOnlyList<PolicyNode<T>> Snapshot(bool hottest, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        var result = new List<PolicyNode<T>>(Math.Min(limit, ResidentCount));
        if (hottest)
        {
            _protected.CopyOrdered(result, limit, newestFirst: true);
            _window.CopyOrdered(result, limit, newestFirst: true);
            _probation.CopyOrdered(result, limit, newestFirst: true);
        }
        else
        {
            _probation.CopyOrdered(result, limit, newestFirst: false);
            _window.CopyOrdered(result, limit, newestFirst: false);
            _protected.CopyOrdered(result, limit, newestFirst: false);
        }

        return result;
    }

    internal IReadOnlyList<PolicyNode<T>> Add(PolicyNode<T> node)
    {
        return AddCore(node, deferEviction: false);
    }

    internal IReadOnlyList<PolicyNode<T>> AddDeferred(PolicyNode<T> node)
    {
        return AddCore(node, deferEviction: true);
    }

    private IReadOnlyList<PolicyNode<T>> AddCore(PolicyNode<T> node, bool deferEviction)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_unitWeight)
            ArgumentOutOfRangeException.ThrowIfNotEqual(node.Weight, 1L);
        node.Claim(_owner, _unitWeight);

        if (node.Weight > Maximum)
        {
            RecordMiss(node.Hash);
            node.Retire();
            return [node];
        }

        List<PolicyNode<T>>? evicted = null;
        if (WouldOverflow(node.Weight))
        {
            if (!TryEvictForOverflow(node, out evicted))
            {
                RecordMiss(node.Hash);
                node.Retire();
                (evicted ??= []).Add(node);
                return evicted;
            }
        }

        _window.AddLast(node);
        WeightedSize = checked(WeightedSize + node.Weight);
        if (!_unitWeight && node.Weight > 0)
        {
            _positiveAdmissions++;
            _largestAdmission = Math.Max(_largestAdmission, node.Weight);
            _weightPressure |= WeightedSize > Maximum;
        }
        EnsureSketchInitializedIfThresholdReached();
        RecordMiss(node.Hash);
        if (deferEviction)
        {
            return evicted is null ? Array.Empty<PolicyNode<T>>() : evicted;
        }

        IReadOnlyList<PolicyNode<T>> drained = DrainEvictions();
        return CombineEvictions(evicted, drained);
    }

    internal bool RecordAccess(PolicyNode<T> node, int hits = 1)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!IsOwnedLiveNode(node))
        {
            return false;
        }

        if (hits == 1)
            _sketch.Increment(node.Hash);
        else
            _sketch.IncrementMany(node.Hash, hits);
        _hitsInSample += hits;
        if (node.Weight > 0)
        {
            if (!_unitWeight)
                _positiveHits += hits;
            ObserveReuse(node.Queue, hits);
        }

        switch (node.Queue)
        {
            case PolicyQueue.Window:
                if (node.Weight != 0)
                    _windowHits += hits;
                _window.MoveLast(node);
                break;
            case PolicyQueue.Probation:
                ClearCandidate(node);
                _probation.Remove(node);
                _protected.AddLast(node);
                int budget = QueueTransferThreshold;
                DemoteProtectedToMaximum(ref budget);
                break;
            case PolicyQueue.Protected:
                _protected.MoveLast(node);
                break;
            case PolicyQueue.None:
            default:
                return false;
        }

        return true;
    }

    internal void RecordMiss(uint hash)
    {
        _sketch.Increment(hash);
        MissesInSample++;
    }

    internal IReadOnlyList<PolicyNode<T>> Remove(PolicyNode<T> node) =>
        TryRemove(node) ? [node] : [];

    internal bool TryRemove(PolicyNode<T> node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!IsOwnedLiveNode(node))
        {
            return false;
        }

        RetireNode(node);
        return true;
    }

    // The engine has replaced the epoch. No admission can observe the
    // intermediate state, so drop the positive index and candidate run
    // together instead of repairing their links after each removal.
    internal void RetireAll(Action<PolicyNode<T>> release)
    {
        _candidateHead = null;
        _probation.RetireAll(release);
        _window.RetireAll(release);
        _protected.RetireAll(release);
        WeightedSize = 0;
    }

    internal IReadOnlyList<PolicyNode<T>> UpdateWeight(PolicyNode<T> node, long weight)
    {
        return UpdateWeightCore(node, weight, deferEviction: false);
    }

    internal IReadOnlyList<PolicyNode<T>> UpdateWeightDeferred(PolicyNode<T> node, long weight)
    {
        return UpdateWeightCore(node, weight, deferEviction: true);
    }

    private IReadOnlyList<PolicyNode<T>> UpdateWeightCore(
        PolicyNode<T> node,
        long weight,
        bool deferEviction
    )
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentOutOfRangeException.ThrowIfNegative(weight);
        if (!IsOwnedLiveNode(node))
        {
            return [];
        }

        if (_unitWeight)
            ArgumentOutOfRangeException.ThrowIfNotEqual(weight, 1L);
        long oldWeight = node.Weight;
        if (oldWeight == weight)
        {
            return [];
        }

        PolicyQueue queue = node.Queue;
        ClearCandidate(node);
        RemoveFromQueue(node);
        WeightedSize -= oldWeight;
        node.SetWeight(weight);

        List<PolicyNode<T>>? evicted = null;
        if (weight > Maximum)
        {
            node.Retire();
            return [node];
        }

        if (WouldOverflow(weight))
        {
            if (!TryEvictForOverflow(node, out evicted))
            {
                node.Retire();
                (evicted ??= []).Add(node);
                return evicted;
            }
        }

        AttachToQueue(node, queue);
        WeightedSize = checked(WeightedSize + weight);
        if (deferEviction)
        {
            return evicted is null ? Array.Empty<PolicyNode<T>>() : evicted;
        }

        IReadOnlyList<PolicyNode<T>> drained = DrainEvictions();
        return CombineEvictions(evicted, drained);
    }

    internal IReadOnlyList<PolicyNode<T>> EvictEntries(int budget = int.MaxValue)
    {
        return DrainEvictions(budget);
    }

    internal void EvictEntries(List<PolicyNode<T>> destination)
    {
        // A size-only batch arriving at a full main segment needs exactly
        // one admission per excess window entry. Until selected, candidates
        // are ineligible for eviction. With a probation victim available, we
        // can compare in FIFO order before linking a winning candidate. The
        // probation count stays constant or grows when replacing a stale
        // protected node, so the next admission also has a victim.
        long excess = WeightedSize - Maximum;
        if (
            _unitWeight
            && _maximumCount == Maximum
            && excess is > 0 and <= int.MaxValue / 2
            && _window.WeightedSize - WindowMaximum == excess
            && _candidateHead is null
            && _probation.Count != 0
        )
        {
            int budget = int.MaxValue;
            do
            {
                destination.Add(EvictWindowHead(ref budget));
            } while (--excess != 0);
            return;
        }
        DrainEvictions(int.MaxValue, destination);
    }

    // When a unit-weight batch fits, every window overflow becomes
    // eligible probation in FIFO order. No candidate can lose admission.
    internal bool CanFill(int count) =>
        _unitWeight
        && _maximumCount == Maximum
        && count <= Maximum - WeightedSize
        && _candidateHead is null
        && _window.WeightedSize <= WindowMaximum;

    internal void FillOne(PolicyNode<T> node)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(node.Weight, 1L);
        node.Claim(_owner, _unitWeight);
        _window.AddLast(node);
        WeightedSize++;
        EnsureSketchInitializedIfThresholdReached();
        RecordMiss(node.Hash);
        if (_window.WeightedSize > WindowMaximum)
            _probation.AddLast(_window.RemoveFirst()!);
    }

    // At a full size limit the moving window has exactly one candidate.
    internal PolicyNode<T>? WindowHead => _window.Head;
    internal PolicyNode<T>? FirstWeightedCandidate => _window.PositiveHead;
    internal int PositiveWindowCount => _window.PositiveCount;
    internal long WindowWeight => _window.WeightedSize;

    // Dedicated unit batches check the adaptive sample once per pass.
    // The general FIFO must hand off to maintenance at the boundary.
    internal bool CanAdmitOne =>
        CanAdmitUnit && (!_adaptive || (Adjustment == 0 && !SampleComplete(nextMiss: 1)));

    // A shrinking window can leave more candidates than one budget clears.
    // Until they are gone every admission takes the general path.
    internal bool MaintenanceDue =>
        _candidateHead is not null
        || (_adaptive && _sketch.IsInitialized && (Adjustment != 0 || SampleComplete()));

    internal bool CanAdmitUnit =>
        _unitWeight
        && _maximumCount == Maximum
        && WeightedSize == Maximum
        && _window.WeightedSize == WindowMaximum
        && _candidateHead is null
        && _probation.Count != 0
        && _protected.WeightedSize <= ProtectedMaximum
        && _sketch.IsInitialized;

    internal PolicyNode<T> AdmitOne(PolicyNode<T> incoming, int hits = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(incoming.Weight, 1L);
        incoming.Claim(_owner, unitWeight: true);
        _window.AddLast(incoming);
        WeightedSize++;
        if (hits == 0)
            RecordMiss(incoming.Hash);
        else
        {
            // All of these reads preceded admission. The new node is
            // already at the window tail. Account for one miss and the
            // reads together, including a sketch reset inside the run.
            _sketch.IncrementMany(incoming.Hash, hits + 1);
            MissesInSample++;
            _hitsInSample += hits;
            _windowHits += hits;
            ObserveReuse(PolicyQueue.Window, hits);
        }
        int budget = int.MaxValue;
        return EvictWindowHead(ref budget);
    }

    private PolicyNode<T> EvictWindowHead(ref int budget)
    {
        var candidate = _window.Head!;
        var displaced = ProtectedVictim;
        var victim = displaced ?? _probation.FirstEligible(ref budget)!;
        return CompareForAdmission(candidate, victim, displaced is not null);
    }

    // With just one window transfer and enough weight on either side,
    // the candidate never needs to be linked as temporarily ineligible.
    // Decide eligibility before sampling so fallback consumes no jitter.
    internal bool TryFinishWeightedAdmission(out PolicyNode<T>? evicted)
    {
        evicted = null;
        if (_candidateHead is not null || (_maximumCount is { } limit && ResidentCount > limit))
            return false;

        long transfer = _window.WeightedSize - WindowMaximum;
        long excess = WeightedSize - Maximum;
        if (transfer <= 0)
            return excess <= 0;

        int budget = int.MaxValue;
        var candidate = _window.FirstPositive(ref budget)!;
        if (candidate.Weight < transfer || candidate.Weight > Maximum)
            return false;
        if (excess <= 0)
        {
            _window.Remove(candidate);
            _probation.AddLast(candidate);
            return true;
        }

        var displaced = ProtectedVictim;
        var victim = displaced ?? _probation.FirstPositive(ref budget);
        if (victim is null || victim.Weight < excess || candidate.Weight < excess)
            return false;

        evicted = CompareForAdmission(candidate, victim, displaced is not null);
        return true;
    }

    private PolicyNode<T> CompareForAdmission(
        PolicyNode<T> candidate,
        PolicyNode<T> victim,
        bool displaced
    )
    {
        if (displaced || ShouldAdmit(candidate, victim))
        {
            _window.Remove(candidate);
            _probation.AddLast(candidate);
            return Evict(victim);
        }
        return Evict(candidate);
    }

    // A limit change can displace almost the entire cache. Only after
    // committing both limits may the engine deliver the victims. Chain
    // retired nodes in selection order using their now vacant deque link.
    internal sealed class ResizeVictims
    {
        private PolicyNode<T>? _first;
        private PolicyNode<T>? _last;

        internal void Append(PolicyNode<T> node)
        {
            System.Diagnostics.Debug.Assert(node.Queue == PolicyQueue.Retired && node.Next is null);
            if (_last is null)
                _first = node;
            else
                _last.Next = node;
            _last = node;
        }

        internal PolicyNode<T>? Take()
        {
            if (_first is not { } node)
                return null;
            _first = node.Next;
            node.Next = null;
            if (_first is null)
                _last = null;
            return node;
        }
    }

    internal IReadOnlyList<PolicyNode<T>> SetMaximum(long maximum, ResizeVictims? victims = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        EnsureSketchInitialized();
        if (maximum == Maximum)
        {
            return [];
        }

        long oldMaximum = Maximum;
        long oldMainMaximum = MainMaximum;
        long oldProtectedMaximum = ProtectedMaximum;
        long targetWindow = ScaleSegment(WindowMaximum, oldMaximum, maximum);
        long targetMain = maximum - targetWindow;
        long targetProtected =
            oldMainMaximum == 0
                ? InitialProtectedMaximum(targetMain)
                : ScaleSegment(oldProtectedMaximum, oldMainMaximum, targetMain);

        Maximum = maximum;
        WindowMaximum = targetWindow;
        ProtectedMaximum = Math.Min(targetProtected, targetMain);
        EnsureSketchInitialized();
        _sketch.ResetSampleCount();
        ResetSample();
        ResetPressure();
        _previousSampleHitRate = 0;
        StepSize = maximum <= 512 ? StepMagnitude(maximum) : -StepMagnitude(maximum);
        Adjustment = 0;
        int demotionBudget = int.MaxValue;
        DemoteProtectedToMaximum(ref demotionBudget);
        return DrainEvictions(resize: victims);
    }

    internal IReadOnlyList<PolicyNode<T>> SetMaximumCount(
        int? maximumCount,
        ResizeVictims? victims = null
    )
    {
        if (maximumCount is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumCount),
                maximumCount,
                "The resident count must be positive."
            );
        }

        if (_maximumCount != maximumCount)
            ResetPressure();
        _maximumCount = maximumCount;
        return DrainEvictions(resize: victims);
    }

    internal IReadOnlyList<PolicyNode<T>> Maintain(int budget = QueueTransferThreshold)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budget);
        EnsureSketchInitializedIfThresholdReached();
        int remainingBudget = budget;
        DemoteProtectedToMaximum(ref remainingBudget);
        bool hadPendingAdjustment = _adaptive && Adjustment != 0;
        if (hadPendingAdjustment)
        {
            ApplyWindowAdjustment(ref remainingBudget);
        }

        if (!_adaptive || hadPendingAdjustment || Adjustment != 0 || !SampleComplete())
        {
            return DrainEvictions(remainingBudget);
        }

        DetermineAdjustment();
        ApplyWindowAdjustment(ref remainingBudget);
        return DrainEvictions(remainingBudget);
    }

    private IReadOnlyList<PolicyNode<T>> DrainEvictions(
        int budget = int.MaxValue,
        List<PolicyNode<T>>? evicted = null,
        ResizeVictims? resize = null
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budget);
        if (budget == 0)
        {
            return [];
        }

        int remainingBudget = budget;

        MoveWindowToMain(ref remainingBudget);
        if (!IsOverCapacity())
        {
            ClearCandidates(ref remainingBudget);
            return [];
        }

        while (IsOverCapacity() && remainingBudget > 0)
        {
            bool countPressure = _maximumCount is { } maximumCount && ResidentCount > maximumCount;
            PolicyNode<T>? candidate = FindCandidate(ref remainingBudget);
            if (candidate is not null && remainingBudget == 0)
            {
                break;
            }

            var displaced = WeightedSize > Maximum ? ProtectedVictim : null;
            var victim = displaced ?? FindVictim(candidate, countPressure, ref remainingBudget);
            if (remainingBudget == 0 || (candidate is null && victim is null))
            {
                break;
            }

            if (candidate is not null)
            {
                if (
                    victim is not null
                    && candidate.Weight <= Maximum
                    && (displaced is not null || ShouldAdmit(candidate, victim))
                )
                    ClearCandidate(candidate);
                else
                    victim = candidate;
            }
            if (resize is null)
                (evicted ??= []).Add(Evict(victim!));
            else
                resize.Append(Evict(victim!));
            remainingBudget--;
        }

        if (evicted is null)
        {
            return [];
        }

        IReadOnlyList<PolicyNode<T>> result = evicted;
        return result;
    }

    private static IReadOnlyList<PolicyNode<T>> CombineEvictions(
        List<PolicyNode<T>>? first,
        IReadOnlyList<PolicyNode<T>> second
    )
    {
        if (first is null)
        {
            return second;
        }

        if (second.Count != 0)
        {
            first.AddRange(second);
        }

        return first;
    }

    private static long InitialWindowMaximum(long maximum)
    {
        long main = maximum - DivideCeiling(maximum, 100);
        return maximum - main;
    }

    private static long InitialProtectedMaximum(long mainMaximum)
    {
        return mainMaximum - DivideCeiling(mainMaximum, 5);
    }

    private static long DivideCeiling(long value, long divisor)
    {
        return value == 0 ? 0 : (value - 1) / divisor + 1;
    }

    private static long ScaleSegment(long segment, long oldMaximum, long newMaximum)
    {
        if (newMaximum == 0)
        {
            return 0;
        }

        if (oldMaximum == 0)
        {
            return 0;
        }

        long scaled = (long)((UInt128)segment * (UInt128)newMaximum / (UInt128)oldMaximum);
        return Math.Clamp(scaled, 1, newMaximum);
    }

    private static double StepMagnitude(long maximum)
    {
        return Math.Max(maximum * HillClimberStepPercent, 2.0);
    }

    // A capacity's worth of admissions can replace the working set long
    // before the sketch ages. Wait for a window's worth of accepted hits
    // too, so a cold fill alone cannot trigger an early contraction.
    private bool HasTurnover(long misses)
    {
        if (_unitWeight)
            return Maximum > 512 && misses >= Maximum && _hitsInSample >= WindowMaximum;
        // Weighted limits are not counts. Wait for actual weight pressure
        // and compare a generation of positive admissions with the live
        // positive population. Zero-weight traffic cannot trigger a probe.
        if (!_weightPressure || _positiveHits == 0 || Maximum <= 512)
            return false;
        int positive = _window.PositiveCount + _probation.PositiveCount + _protected.PositiveCount;
        return positive > 512
            && _positiveAdmissions >= positive
            && _positiveHits >= _window.PositiveCount;
    }

    private bool SampleComplete(int nextMiss = 0)
    {
        long misses = MissesInSample + nextMiss;
        long observations = _hitsInSample + misses;
        long sampleSize = _sketch.SampleSize;
        if (Maximum > 512)
        {
            return observations >= sampleSize || HasTurnover(misses);
        }

        double baseStep = Maximum / 16.0;
        double denominator = Math.Max(Math.Abs(StepSize), baseStep / 4.0);
        double ratio = denominator == 0 ? 1 : Math.Clamp(baseStep / denominator, 1, 4);
        double limit = sampleSize * ratio;
        return observations >= (limit >= long.MaxValue ? long.MaxValue : Math.Max(1, (long)limit));
    }

    private static long EstimatedEntryCount(long maximum, int? maximumCount)
    {
        return maximumCount ?? Math.Min(maximum, 1_000_000L);
    }

    private void EnsureSketchInitializedIfThresholdReached()
    {
        if (
            _lazySketch
            && !_sketch.IsInitialized
            && ResidentCount != 0
            && ResidentCount >= Maximum >>> 1
        )
        {
            EnsureSketchInitialized();
        }
    }

    private void EnsureSketchInitialized()
    {
        _sketch.EnsureCapacity(EstimatedEntryCount(Maximum, _maximumCount), ResidentCount);
    }

    private bool IsOverCapacity()
    {
        return WeightedSize > Maximum
            || (_maximumCount is { } maximumCount && ResidentCount > maximumCount);
    }

    private bool WouldOverflow(long weight)
    {
        return (UInt128)WeightedSize + (UInt128)weight > long.MaxValue;
    }

    private bool TryEvictForOverflow(PolicyNode<T> incoming, out List<PolicyNode<T>>? evicted)
    {
        List<PolicyNode<T>> selected = [];
        HashSet<PolicyNode<T>> excluded = [];
        int scanBudget = int.MaxValue;
        UInt128 total = (UInt128)WeightedSize + (UInt128)incoming.Weight;
        while (total > long.MaxValue)
        {
            PolicyNode<T>? victim = FindWeightVictim(ref scanBudget, excluded);
            if (victim is null || !ShouldAdmit(incoming, victim))
            {
                evicted = null;
                return false;
            }

            selected.Add(victim);
            excluded.Add(victim);
            total -= (UInt128)victim.Weight;
        }

        evicted = selected;
        foreach (PolicyNode<T> victim in selected)
        {
            RetireNode(victim);
        }

        return true;
    }

    private bool IsOwnedLiveNode(PolicyNode<T> node)
    {
        return node.IsAlive && node.Owner == _owner && node.Queue != PolicyQueue.None;
    }

    private void MoveWindowToMain(ref int budget)
    {
        while (_window.WeightedSize > WindowMaximum && budget > 0)
        {
            PolicyNode<T>? node = _window.FirstPositive(ref budget);
            if (node is null)
            {
                break;
            }

            if (budget == 0)
            {
                break;
            }

            _window.Remove(node);
            AddProbationCandidate(node);
            budget--;
        }
    }

    private void DemoteProtectedToMaximum(ref int budget)
    {
        while (_protected.WeightedSize > ProtectedMaximum && budget > 0)
        {
            PolicyNode<T>? node = _protected.RemoveFirst();
            if (node is null)
            {
                break;
            }

            ClearCandidate(node);
            _probation.AddLast(node);
            budget--;
        }
    }

    private void ClearCandidates(ref int budget)
    {
        while (_candidateHead is not null)
        {
            if (!ConsumeWork(ref budget))
            {
                return;
            }

            ClearCandidate(_candidateHead);
        }
    }

    private PolicyNode<T>? FindCandidate(ref int budget)
    {
        if (_candidateHead is null || budget <= 0)
        {
            return null;
        }

        return _candidateHead;
    }

    private PolicyNode<T>? FindVictim(PolicyNode<T>? candidate, bool countPressure, ref int budget)
    {
        PolicyNode<T>? victim = countPressure
            ? _probation.FirstEligible(ref budget)
            : _probation.FirstPositiveNonCandidate(ref budget);
        if (victim is null && budget > 0)
        {
            victim = countPressure
                ? _protected.FirstEligible(ref budget)
                : _protected.FirstPositive(ref budget);
        }

        if (victim is null && budget > 0)
        {
            victim = countPressure
                ? _window.FirstEligible(ref budget)
                : _window.FirstPositive(ref budget);
        }

        return ReferenceEquals(victim, candidate) ? null : victim;
    }

    private PolicyNode<T>? FindWeightVictim(ref int budget, ISet<PolicyNode<T>> excluded)
    {
        PolicyNode<T>? victim = _probation.FirstPositiveNonCandidate(ref budget, excluded);
        if (victim is null && budget > 0)
        {
            victim = _probation.FirstPositive(ref budget, excluded);
        }

        if (victim is null && budget > 0)
        {
            victim = _protected.FirstPositiveNonCandidate(ref budget, excluded);
        }

        if (victim is null && budget > 0)
        {
            victim = _protected.FirstPositive(ref budget, excluded);
        }

        if (victim is null && budget > 0)
        {
            victim = _window.FirstPositiveNonCandidate(ref budget, excluded);
        }

        if (victim is null && budget > 0)
        {
            victim = _window.FirstPositive(ref budget, excluded);
        }

        return victim;
    }

    private static bool ConsumeWork(ref int budget)
    {
        if (budget <= 0)
        {
            return false;
        }

        budget--;
        return true;
    }

    private void AddProbationCandidate(PolicyNode<T> node)
    {
        // A candidate joins the tail of probation ineligible for eviction
        // until it is compared. Its place there also orders candidates.
        node.IsCandidate = true;
        _probation.AddLast(node);
        _candidateHead ??= node;
        _probation.Candidates++;
    }

    // The caller still has the node linked, so its successors lead to the
    // next candidate in arrival order.
    private void ClearCandidate(PolicyNode<T> node)
    {
        if (!node.IsCandidate)
            return;
        node.IsCandidate = false;
        if (--_probation.Candidates == 0)
            _candidateHead = null;
        else if (ReferenceEquals(_candidateHead, node))
        {
            do node = node.Next!;
            while (!node.IsCandidate);
            _candidateHead = node;
        }
    }

    // A batch can promote its node only once. A positive balance means
    // more than a third of the reads promoted a probation node. A hit-only
    // interval has no eviction clock, so saturate instead of wrapping.
    private void ObserveReuse(PolicyQueue queue, int hits)
    {
        // A hit in protected is evidence that the old set is still useful.
        // Window hits can come from the new set too. Give them less weight.
        if (_contestedAdmissions > 0 && queue != PolicyQueue.Probation)
        {
            long credit = queue == PolicyQueue.Protected ? 4L * hits : hits;
            _contestedAdmissions = (int)Math.Max(0, _contestedAdmissions - credit);
        }
        _windowReused |= queue == PolicyQueue.Window;
        long delta = (queue == PolicyQueue.Probation ? 3L : 0L) - hits;
        _promotionBalance = (int)Math.Clamp(_promotionBalance + delta, int.MinValue, int.MaxValue);
    }

    private PolicyNode<T>? ProtectedVictim => _replaceProtected ? _protected.PositiveHead : null;

    private PolicyNode<T> Evict(PolicyNode<T> victim)
    {
        RetireNode(victim);
        if (--_evictionsUntilProbe <= 0)
            SamplePressure();
        return victim;
    }

    // Repeated probation promotions can leave a previous working set in
    // protected while its old sketch counts reject the new set. Require
    // reuse in the window too, so a cycle of probation hits is insufficient.
    // The first eviction starts the clock and discards cold-fill observations.
    private void SamplePressure()
    {
        int protectedCount = _protected.PositiveCount;
        int positive = _window.PositiveCount + _probation.PositiveCount + protectedCount;
        int interval = Math.Clamp(positive / 4, 64, 16_384);
        _coldWindow = _evictionsUntilProbe == 0 && !_windowReused;
        bool established = _evictionsUntilProbe == 0 && _adaptive && positive > 512;
        bool reuse = established && _windowReused;
        // One large admission can displace an entire window of small
        // entries. Keep their frequency evidence through the next interval.
        // Use the initial window so hill climbing cannot move this boundary.
        SampleRepeats = !_unitWeight && reuse && _largestAdmission <= InitialWindowMaximum(Maximum);
        // A repeat can lose its comparison before it ever reaches
        // probation. Accumulate those losses across probes, but require
        // current window reuse before displacing any protected entries.
        bool populated = established && protectedCount > positive / 4;
        _replaceProtected =
            populated
            && _windowReused
            && (_promotionBalance > interval / 128 || _contestedAdmissions >= positive);
        if (!populated || _replaceProtected)
            _contestedAdmissions = 0;
        _evictionsUntilProbe = interval;
        _largestAdmission = 0;
        _windowReused = false;
        _promotionBalance = 0;
    }

    private void ResetPressure()
    {
        _evictionsUntilProbe = 0;
        _contestedAdmissions = 0;
        _coldWindow = false;
        _largestAdmission = 0;
        SampleRepeats = false;
        _replaceProtected = false;
        _windowReused = false;
        _promotionBalance = 0;
    }

    private bool ShouldAdmit(PolicyNode<T> candidate, PolicyNode<T> victim)
    {
        int candidateFrequency = _sketch.Frequency(candidate.Hash);
        int victimFrequency = _sketch.Frequency(victim.Hash);
        // A single extra sketch count can come from a collision. Without
        // recent window reuse, treat that lead as a tie when one heavier
        // candidate would displace several positive-weight residents.
        int lead = candidateFrequency - victimFrequency;
        // Count challenges only against the active size or weight
        // limit. A count-only eviction says nothing about weight demand.
        if (
            lead <= 0
            && candidateFrequency > 1
            && (
                _unitWeight || (WeightedSize > Maximum && candidate.Weight > 0 && victim.Weight > 0)
            )
            && _contestedAdmissions < int.MaxValue
        )
            _contestedAdmissions++;
        if (
            lead > 0
            && (
                _unitWeight
                || lead > 1
                || _windowReused
                || candidate.Weight <= victim.Weight
                || victim.Weight == 0
                || WeightedSize - Maximum <= victim.Weight
            )
        )
        {
            return true;
        }

        if (candidateFrequency < AdmitHashDosThreshold)
        {
            return false;
        }

        // Preserve the seeded sequence. Only candidates at the threshold
        // or above that failed the frequency comparison need a random draw.
        return (_jitter ??= new Random(_jitterSeed)).Next(128) == 0;
    }

    private void RetireNode(PolicyNode<T> node)
    {
        ClearCandidate(node);
        RemoveFromQueue(node);
        WeightedSize -= node.Weight;
        node.Retire();
    }

    private void RemoveFromQueue(PolicyNode<T> node)
    {
        switch (node.Queue)
        {
            case PolicyQueue.Window:
                _window.Remove(node);
                break;
            case PolicyQueue.Probation:
                _probation.Remove(node);
                break;
            case PolicyQueue.Protected:
                _protected.Remove(node);
                break;
            case PolicyQueue.None:
                break;
            default:
                throw new InvalidOperationException("Unknown policy queue.");
        }
    }

    private void AttachToQueue(PolicyNode<T> node, PolicyQueue queue)
    {
        switch (queue)
        {
            case PolicyQueue.Window:
                _window.AddLast(node);
                break;
            case PolicyQueue.Probation:
                _probation.AddLast(node);
                break;
            case PolicyQueue.Protected:
                _protected.AddLast(node);
                break;
            case PolicyQueue.None:
                throw new InvalidOperationException("A live node must have a resident queue.");
            default:
                throw new InvalidOperationException("Unknown policy queue.");
        }
    }

    private void ResetSample()
    {
        _hitsInSample = 0;
        _windowHits = 0;
        _weightPressure = false;
        _positiveHits = 0;
        _positiveAdmissions = 0;
        MissesInSample = 0;
    }

    private void DetermineAdjustment()
    {
        if (!_sketch.IsInitialized)
        {
            _previousSampleHitRate = 0;
            ResetSample();
            return;
        }

        long requestCount = _hitsInSample + MissesInSample;
        double hitRate = (double)_hitsInSample / requestCount;
        double hitRateChange = hitRate - _previousSampleHitRate;
        double amount = hitRateChange >= 0 ? StepSize : -StepSize;
        bool turnover = HasTurnover(MissesInSample);

        // At one slot a tiny rate fluctuation can move thousands of entries.
        // Estimate the noise in the two hit rates using the current sample
        // length for both. Inside that band the window must earn the probe.
        bool flatAtFloor =
            (WindowMaximum == 1 || (!_unitWeight && _window.PositiveCount <= 1))
            && hitRateChange * hitRateChange * requestCount
                <= hitRate * (1 - hitRate) + _previousSampleHitRate * (1 - _previousSampleHitRate);
        if (turnover && (_windowHits == 0 || flatAtFloor))
            amount = -Math.Abs(amount);
        if (Maximum > 512 && amount < 0)
        {
            // Keep the full-capacity guard before collapsing to one slot.
            // On turnover, a smaller contraction can also reverse, but
            // the opposite probe must earn its share of the two segments
            // that actually exchange space. Probation stays fixed.
            bool collapse = WindowMaximum > 1 && -amount >= WindowMaximum - 1;
            long budget = collapse ? Maximum : WindowMaximum + ProtectedMaximum;
            if (
                (collapse || turnover)
                && _windowHits > _hitsInSample * ((WindowMaximum - amount) / budget)
            )
                amount = -amount;
        }

        double nextMagnitude =
            Math.Abs(hitRateChange) >= HillClimberRestartThreshold
                ? StepMagnitude(Maximum)
                : Math.Abs(amount)
                    * (Maximum <= 512 ? TinyHillClimberStepDecayRate : HillClimberStepDecayRate);

        Adjustment = TruncateTowardZero(amount);
        if (
            Adjustment > 0
            && SampleRepeats
            && _replaceProtected
            && _positiveHits > _positiveAdmissions
        )
        {
            // Promotions are already replacing the old protected set. A larger
            // window would take space from the segment doing the work.
            Adjustment = 0;
        }
        else if (!_unitWeight && turnover)
        {
            long earned = TruncateTowardZero(Maximum * ((double)_windowHits / _positiveHits));
            // At the first turnover, cold-fill misses and dropped reads can
            // dominate the estimate. Probe at most one more current window.
            if (_previousSampleHitRate == 0 && Adjustment > 0)
                Adjustment = Math.Min(Adjustment, WindowMaximum);
            else if (Adjustment < 0)
            {
                // Preserve the window's share of positive hits on contraction.
                Adjustment = Math.Max(Adjustment, Math.Min(0, earned - WindowMaximum));
            }
            else if (Adjustment > 0 && SampleRepeats && !_replaceProtected)
            {
                // A scan that reads each key twice can put every hit in
                // the window. Grow towards its hit share, but limit the
                // extra transfer to the share observed outside it.
                long growth = Math.Min(earned - WindowMaximum, Maximum - earned);
                Adjustment = Math.Max(Adjustment, growth);
            }
        }
        _previousSampleHitRate = hitRate;
        StepSize = amount < 0 ? -nextMagnitude : nextMagnitude;
        ResetSample();
    }

    private static long TruncateTowardZero(double value)
    {
        return value switch
        {
            >= long.MaxValue => long.MaxValue,
            <= long.MinValue => long.MinValue,
            _ => (long)value,
        };
    }

    private void ApplyWindowAdjustment(ref int budget)
    {
        long amount = Adjustment;
        Adjustment = 0;
        switch (amount)
        {
            case > 0:
                IncreaseWindow(amount, ref budget);
                break;
            case < 0:
                DecreaseWindow(-amount, ref budget);
                break;
        }
    }

    private void IncreaseWindow(long amount, ref int budget)
    {
        if (ProtectedMaximum == 0)
        {
            return;
        }

        long quota = Math.Min(amount, ProtectedMaximum);
        ProtectedMaximum -= quota;
        WindowMaximum += quota;
        DemoteProtectedToMaximum(ref budget);

        long remaining = quota;
        bool canResume = true;
        for (int i = 0; i < QueueTransferThreshold && remaining > 0 && budget > 0; i++)
        {
            PolicyNode<T>? node = _probation.PositiveHead;
            bool fromProbation = node is not null;
            node ??= _protected.PositiveHead;
            if (node is null || node.Weight > remaining)
            {
                canResume = false;
                break;
            }

            if (fromProbation)
            {
                ClearCandidate(node);
                _probation.Remove(node);
            }
            else
            {
                _protected.Remove(node);
            }

            _window.AddLast(node);
            remaining -= node.Weight;
            budget--;
        }

        if (remaining <= 0)
        {
            return;
        }

        WindowMaximum -= remaining;
        ProtectedMaximum += remaining;
        // Resume a budget-limited transfer. Retrying a fraction of the
        // next whole node would prevent every subsequent adaptive sample.
        if (canResume)
            Adjustment = remaining;
    }

    private void DecreaseWindow(long amount, ref int budget)
    {
        // A one-unit window can exclude every positive key. Leave space
        // for the most recent positive mapping, even after a resize.
        long movable = WindowMaximum - 1;
        if (!_unitWeight && Maximum > 512 && _window.PositiveTail is { } last)
            movable = WindowMaximum - last.Weight;
        long quota = Math.Min(amount, Math.Max(0, movable));
        if (quota == 0)
        {
            return;
        }

        WindowMaximum -= quota;
        ProtectedMaximum += quota;
        // Unused window capacity can move without displacing a resident.
        long remaining =
            !_unitWeight && Maximum > 512
                ? Math.Clamp(_window.WeightedSize - WindowMaximum, 0, quota)
                : quota;
        bool canResume = true;
        for (int i = 0; i < QueueTransferThreshold && remaining > 0 && budget > 0; i++)
        {
            PolicyNode<T>? node = _window.PositiveHead;
            if (node is null || node.Weight > remaining)
            {
                canResume = false;
                break;
            }

            _window.Remove(node);
            AddProbationCandidate(node);
            remaining -= node.Weight;
            budget--;
        }

        if (remaining > 0)
        {
            WindowMaximum += remaining;
            ProtectedMaximum -= remaining;
            if (canResume)
                Adjustment = -remaining;
        }
        DemoteProtectedToMaximum(ref budget);
    }

    private sealed class PolicyDeque<TValue>
        where TValue : notnull
    {
        private readonly PolicyQueue _queue;

        // A size-bound cache has no zero-weight nodes, so the primary order
        // already indexes positive nodes. Candidates join the tail of probation
        // in batches and are normally resolved before the next one. Victims are
        // found by skipping them from the head.
        private readonly bool _unitWeight;
        internal int Candidates;

        internal PolicyDeque(PolicyQueue queue, bool unitWeight)
        {
            _queue = queue;
            _unitWeight = unitWeight;
        }

        internal PolicyNode<TValue>? Head { get; private set; }

        private PolicyNode<TValue>? Tail { get; set; }

        internal int Count { get; private set; }

        internal long WeightedSize { get; private set; }

        private int _zeros;
        private PolicyNode<TValue>? _firstPositive;
        private PolicyNode<TValue>? _lastPositive;
        internal int PositiveCount => Count - _zeros;
        internal PolicyNode<TValue>? PositiveTail => _zeros == 0 ? Tail : _lastPositive;
        internal PolicyNode<TValue>? PositiveHead => _zeros == 0 ? Head : _firstPositive;

        internal void RetireAll(Action<PolicyNode<TValue>> release)
        {
            var node = Head;
            Head = Tail = _firstPositive = _lastPositive = null;
            Count = Candidates = _zeros = 0;
            WeightedSize = 0;
            while (node is not null)
            {
                var next = node.Next;
                node.Retire();
                release(node);
                node = next;
            }
        }

        internal void CopyOrdered(List<PolicyNode<TValue>> destination, int limit, bool newestFirst)
        {
            PolicyNode<TValue>? node = newestFirst ? Tail : Head;
            while (node is not null && destination.Count < limit)
            {
                destination.Add(node);
                node = newestFirst ? node.Previous : node.Next;
            }
        }

        internal void AssertInvariants(PolicyOwner owner, HashSet<PolicyNode<TValue>> seen)
        {
            int count = 0;
            int candidates = 0;
            int zeros = 0;
            long weightedSize = 0;
            PolicyNode<TValue>? previous = null;
            PolicyNode<TValue>? positive = null;
            var nextPositive = PositiveHead;
            for (PolicyNode<TValue>? node = Head; node is not null; node = node.Next)
            {
                if (
                    !seen.Add(node)
                    || !node.IsAlive
                    || node.Owner != owner
                    || node.Queue != _queue
                    || !ReferenceEquals(node.Previous, previous)
                    || (node.Next is not null && !ReferenceEquals(node.Next.Previous, node))
                )
                {
                    throw new InvalidOperationException("Policy deque links are inconsistent.");
                }

                if (node.Weight == 0)
                {
                    var first = positive?.Next ?? Head;
                    var last = nextPositive?.Previous;
                    var partner =
                        first == last ? null
                        : node == first ? last
                        : node == last ? first
                        : null;
                    if (node.ZeroPartner != partner)
                        throw new InvalidOperationException("Zero weight run is inconsistent.");
                    zeros++;
                }
                else
                {
                    if (
                        !ReferenceEquals(node, nextPositive)
                        || !ReferenceEquals(node.PositivePrevious, positive)
                        || node.ZeroPartner is not null
                    )
                        throw new InvalidOperationException(
                            "Positive weight order is inconsistent."
                        );
                    positive = node;
                    nextPositive = node.PositiveNext;
                }
                count++;
                candidates += node.IsCandidate ? 1 : 0;
                weightedSize = checked(weightedSize + node.Weight);
                previous = node;
            }

            if (
                !ReferenceEquals(Tail, previous)
                || nextPositive is not null
                || zeros != _zeros
                || !ReferenceEquals(_lastPositive, zeros == 0 ? null : positive)
                || (zeros == 0 && _firstPositive is not null)
                || count != Count
                || candidates != Candidates
                || weightedSize != WeightedSize
            )
            {
                throw new InvalidOperationException("Policy deque accounting is inconsistent.");
            }
        }

        internal void AddLast(PolicyNode<TValue> node)
        {
            if (node.Queue != PolicyQueue.None || !node.IsAlive)
            {
                throw new InvalidOperationException("A node is already linked or retired.");
            }

            if (!_unitWeight && (_zeros != 0 || node.Weight == 0))
                AppendToMixedOrder(node);
            node.Queue = _queue;
            node.Previous = Tail;
            node.Next = null;
            if (Tail is null)
            {
                Head = node;
            }
            else
            {
                Tail.Next = node;
            }

            Tail = node;
            Count++;
            WeightedSize = checked(WeightedSize + node.Weight);
        }

        internal void Remove(PolicyNode<TValue> node)
        {
            if (node.Queue != _queue)
            {
                throw new InvalidOperationException("A node does not belong to this policy queue.");
            }

            if (_zeros != 0)
                RemoveFromMixedOrder(node);
            PolicyNode<TValue>? previous = node.Previous;
            PolicyNode<TValue>? next = node.Next;
            if (previous is null)
            {
                Head = next;
            }
            else
            {
                previous.Next = next;
            }

            if (next is null)
            {
                Tail = previous;
            }
            else
            {
                next.Previous = previous;
            }

            node.Previous = null;
            node.Next = null;
            node.Queue = PolicyQueue.None;
            Count--;
            WeightedSize -= node.Weight;
        }

        internal void MoveLast(PolicyNode<TValue> node)
        {
            if (node.Queue != _queue)
            {
                throw new InvalidOperationException("A node does not belong to this policy queue.");
            }

            if (ReferenceEquals(node, Tail))
            {
                return;
            }

            if (_zeros != 0)
            {
                Remove(node);
                AddLast(node);
                return;
            }

            PolicyNode<TValue>? previous = node.Previous;
            PolicyNode<TValue>? next = node.Next;
            if (previous is null)
            {
                Head = next;
            }
            else
            {
                previous.Next = next;
            }

            next!.Previous = previous;
            node.Previous = Tail;
            node.Next = null;
            Tail!.Next = node;
            Tail = node;
        }

        internal PolicyNode<TValue>? RemoveFirst()
        {
            PolicyNode<TValue>? node = Head;
            if (node is not null)
            {
                Remove(node);
            }

            return node;
        }

        internal PolicyNode<TValue>? FirstPositive(
            ref int budget,
            ISet<PolicyNode<TValue>>? excluded = null
        )
        {
            // Exclusions are used only for Int64 overflow. A unit weight
            // times any Int32 resident count cannot reach that path.
            if (_unitWeight)
                return budget > 0 ? Head : null;
            if (PositiveHead is null || budget <= 0)
            {
                return null;
            }

            if (excluded is null || !excluded.Contains(PositiveHead))
            {
                return PositiveHead;
            }

            for (
                PolicyNode<TValue>? node = PositiveHead.PositiveNext;
                node is not null;
                node = node.PositiveNext
            )
            {
                if (!excluded.Contains(node))
                {
                    return node;
                }

                budget--;
                if (budget <= 0)
                {
                    return null;
                }
            }

            return null;
        }

        internal PolicyNode<TValue>? FirstPositiveNonCandidate(
            ref int budget,
            ISet<PolicyNode<TValue>>? excluded = null
        )
        {
            if (_unitWeight)
                return FirstEligible(ref budget);
            if (Candidates == Count)
                return null;
            for (var node = PositiveHead; node is not null && budget > 0; node = node.PositiveNext)
            {
                if (!node.IsCandidate && excluded?.Contains(node) != true)
                    return node;
                budget--;
            }
            return null;
        }

        internal PolicyNode<TValue>? FirstEligible(ref int budget)
        {
            if (Candidates == Count)
                return null;
            for (var node = Head; node is not null && budget > 0; node = node.Next)
            {
                if (!node.IsCandidate)
                    return node;
                budget--;
            }
            return null;
        }

        // The trailing zeros need no index until a positive node closes
        // the run. Older runs can be skipped from either direction.
        private void AppendToMixedOrder(PolicyNode<TValue> node)
        {
            if (node.Weight == 0)
            {
                if (_zeros++ == 0)
                {
                    _firstPositive = Head;
                    _lastPositive = Tail;
                }
                return;
            }

            if (Tail is { Weight: 0 } end)
                Pair(_lastPositive?.Next ?? Head!, end);
            _firstPositive ??= node;
            _lastPositive = node;
        }

        private static void Pair(PolicyNode<TValue> first, PolicyNode<TValue> last)
        {
            if (first == last)
                return;
            first.ZeroPartner = last;
            last.ZeroPartner = first;
        }

        private static PolicyNode<TValue> Unpair(PolicyNode<TValue> node)
        {
            if (node.ZeroPartner is not { } other)
                return node;
            node.ZeroPartner = null;
            other.ZeroPartner = null;
            return other;
        }

        private void RemoveFromMixedOrder(PolicyNode<TValue> node)
        {
            if (node.Weight == 0)
            {
                if (node.ZeroPartner is not null)
                    Pair(Unpair(node), node.Previous is { Weight: 0 } left ? left : node.Next!);
                if (--_zeros == 0)
                    _firstPositive = _lastPositive = null;
                return;
            }

            if (node == _firstPositive)
                _firstPositive = node.PositiveNext;
            if (node == _lastPositive)
            {
                _lastPositive = node.PositivePrevious;
                if (node.Previous is { Weight: 0 } end)
                    Unpair(end);
            }
            else if (node.Previous is { Weight: 0 } previous && node.Next is { Weight: 0 } next)
                Pair(Unpair(previous), Unpair(next));
        }
    }
}
