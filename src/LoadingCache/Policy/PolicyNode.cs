namespace LoadingCache.Policy;

// A policy's identity is also the directory epoch. It must have no back
// reference to the cache. Even a detached flight can outlive its owner.
internal class PolicyOwner;

internal enum PolicyQueue : byte
{
    None,
    Window,
    Probation,
    Protected,

    // Terminal for this admission identity.
    Retired,
}

/// <summary>
/// An identity-bearing node owned by one policy instance.
/// </summary>
/// <typeparam name="T">The value type held by the node.</typeparam>
internal abstract class PolicyNode<T>
    where T : notnull
{
    // A resident entry is its first policy node. A new node is required if
    // that entry is admitted again after a detach, since an in-flight victim
    // batch can still hold the earlier node.
    internal sealed class Standalone : PolicyNode<T>
    {
        internal Standalone(T value, long weight, uint hash)
            : base(weight, hash)
        {
            ArgumentNullException.ThrowIfNull(value);
            Value = value;
        }

        internal override T Value { get; }
    }

    private protected PolicyNode(long weight, uint hash, PolicyOwner? owner = null)
    {
        _state = owner;
        SetWeight(weight);
        Hash = hash;
    }

    internal abstract T Value { get; }

    // The policy owns the applied weight. The key owner may already have
    // published the next weight. Reserve one value for the full Int64 range.
    private ushort _applied;
    internal long Weight => _applied == ushort.MaxValue ? WeightsIfPresent!.Applied : _applied;

    internal uint Hash { get; private protected set; }

    internal bool IsAlive => Queue != PolicyQueue.Retired;

    internal PolicyQueue Queue { get; set; }

    internal PolicyNode<T>? Previous { get; set; }

    internal PolicyNode<T>? Next { get; set; }

    internal bool IsCandidate { get; set; }

    internal PolicyOwner? Owner =>
        Volatile.Read(ref _state) switch
        {
            WeightState weight => weight.Owner,
            var owner => owner,
        };

    // Only wide weights, jumps across zero-weight runs and re-admission
    // need extra storage. A publication and a policy edit can race to
    // install it. Once installed it stays with the identity.
    private sealed class WeightState(PolicyOwner? owner) : PolicyOwner
    {
        internal PolicyOwner? Owner = owner;
        internal long Applied = 1;
        internal long Published = 1;
        internal PolicyNode<T>? Partner;
        internal PolicyNode<T>? Readmitted;
    }

    private PolicyOwner? _state;
    private WeightState? WeightsIfPresent => _state as WeightState;

    private WeightState Weights
    {
        get
        {
            var state = Volatile.Read(ref _state);
            while (state is not WeightState)
            {
                var extra = new WeightState(state);
                var prior = Interlocked.CompareExchange(ref _state, extra, state);
                if (ReferenceEquals(prior, state))
                    return extra;
                state = prior;
            }
            return (WeightState)state;
        }
    }

    private protected long WidePublication
    {
        get => Volatile.Read(ref WeightsIfPresent!.Published);
        set => Volatile.Write(ref Weights.Published, value);
    }

    // A second admission is rare and only happens on the coordinated path.
    private protected PolicyNode<T>? Readmitted
    {
        get => WeightsIfPresent?.Readmitted;
        set
        {
            if (value is not null || WeightsIfPresent is not null)
                Weights.Readmitted = value;
        }
    }

    // A closed run of two or more zeros pairs its endpoints. The
    // trailing run is open until a positive node follows it.
    internal PolicyNode<T>? ZeroPartner
    {
        get => WeightsIfPresent?.Partner;
        set
        {
            if (value is not null || WeightsIfPresent is not null)
                Weights.Partner = value;
        }
    }

    internal PolicyNode<T>? PositivePrevious =>
        Weight == 0 ? null
        : Previous is { Weight: 0 } zero ? (zero.ZeroPartner ?? zero).Previous
        : Previous;

    internal PolicyNode<T>? PositiveNext
    {
        get
        {
            if (Weight == 0)
                return null;
            if (Next is not { Weight: 0 } zero)
                return Next;
            var next = (zero.ZeroPartner ?? zero).Next;
            // A second zero without a jump belongs to the open suffix.
            return next is { Weight: 0 } ? null : next;
        }
    }

    internal void Claim(PolicyOwner owner, bool unitWeight)
    {
        if (Queue != PolicyQueue.None)
            throw new InvalidOperationException("A policy node can only be added once.");

        // The engine binds new entries to their epoch before exposure.
        if (ReferenceEquals(Owner, owner))
            return;
        // Standalone nodes acquire their owner at admission. Unit
        // mappings have no producer-side weight changes.
        if (unitWeight && _state is null)
        {
            _state = owner;
            return;
        }
        var state = _state ?? Interlocked.CompareExchange(ref _state, owner, null);
        if (state is null)
            return;
        if (state is not WeightState { Owner: null } extra)
            throw new InvalidOperationException("A policy node can only be added once.");
        extra.Owner = owner;
    }

    internal void SetWeight(long weight)
    {
        if (weight < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(weight),
                weight,
                "A policy weight cannot be negative."
            );
        }

        if (weight < ushort.MaxValue)
            _applied = (ushort)weight;
        else
        {
            Weights.Applied = weight;
            _applied = ushort.MaxValue;
        }
    }

    // Only the engine can reclaim the storage of an unobserved
    // victim after its generation has closed. Standalone nodes stay retired.
    private protected void ResetForReuse()
    {
        System.Diagnostics.Debug.Assert(
            Queue == PolicyQueue.Retired
                && Previous is null
                && WeightsIfPresent?.Partner is null
                && WeightsIfPresent?.Readmitted is null
        );
        _applied = 1;
        Next = null;
        Queue = PolicyQueue.None;
        _state = Owner;
    }

    internal void Retire()
    {
        // Retired nodes can still participate in removal notifications or
        // weight accounting. Release neighbours but retain the final weights.
        if (WeightsIfPresent is { } weights)
            weights.Partner = null;
        IsCandidate = false;
        Queue = PolicyQueue.Retired;
        Previous = null;
        Next = null;
    }
}
