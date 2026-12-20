namespace LoadingCache.Policy;

internal static class PolicyOwnerIds
{
    internal static long Next() => Interlocked.Increment(ref _next);

    private static long _next;
}

internal enum PolicyQueue : byte
{
    None,
    Window,
    Probation,
    Protected,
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

    private protected PolicyNode(long weight, uint hash)
    {
        SetWeight(weight);
        Hash = hash;
        IsAlive = true;
    }

    internal abstract T Value { get; }

    // Unit-weight nodes need no weight metadata. A weighted publication
    // can be ahead of its replay, so those two weights are independent.
    internal long Weight => _weights?.Applied ?? 1;

    private protected long PublishedWeight
    {
        get => _weights?.Published ?? 1;
        set
        {
            if (value != 1 || _weights is not null)
                (_weights ??= new WeightState()).Published = value;
        }
    }

    internal uint Hash { get; private protected set; }

    internal bool IsAlive { get; private set; }

    internal PolicyQueue Queue { get; set; }

    internal PolicyNode<T>? Previous { get; set; }

    internal PolicyNode<T>? Next { get; set; }

    // A candidate never belongs to the eligibility list. The single
    // policy owner unlinks it from one list before joining the other.
    internal PolicyNode<T>? SelectionPrevious { get; set; }

    internal PolicyNode<T>? SelectionNext { get; set; }

    internal bool IsCandidate { get; set; }

    internal long OwnerId { get; private set; }

    // Only weighted policies need independent orders that skip zero weights.
    // Weight changes can cross zero repeatedly during one node's lifetime.
    private sealed class WeightState
    {
        internal long Applied = 1;
        internal long Published = 1;
        internal PolicyNode<T>? Previous;
        internal PolicyNode<T>? Next;
        internal PolicyNode<T>? EligiblePrevious;
        internal PolicyNode<T>? EligibleNext;
    }

    private WeightState? _weights;

    internal PolicyNode<T>? PositivePrevious
    {
        get => _weights?.Previous;
        set => _weights!.Previous = value;
    }

    internal PolicyNode<T>? PositiveNext
    {
        get => _weights?.Next;
        set => _weights!.Next = value;
    }

    internal PolicyNode<T>? EligiblePositivePrevious
    {
        get => _weights?.EligiblePrevious;
        set => _weights!.EligiblePrevious = value;
    }

    internal PolicyNode<T>? EligiblePositiveNext
    {
        get => _weights?.EligibleNext;
        set => _weights!.EligibleNext = value;
    }

    internal void Claim(long ownerId, bool unitWeight)
    {
        if (ownerId == 0)
        {
            ArgumentOutOfRangeException.ThrowIfZero(ownerId);
        }

        if (OwnerId != 0 || !IsAlive || Queue != PolicyQueue.None)
        {
            throw new InvalidOperationException("A policy node can only be added once.");
        }

        if (!unitWeight)
            _weights ??= new WeightState();
        OwnerId = ownerId;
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

        if (weight != 1 || _weights is not null)
            (_weights ??= new WeightState()).Applied = weight;
    }

    internal void Retire()
    {
        // Retired nodes can still participate in removal notifications or
        // weight accounting. Release neighbours but retain the final weights.
        if (_weights is { } weights)
        {
            weights.Previous = null;
            weights.Next = null;
            weights.EligiblePrevious = null;
            weights.EligibleNext = null;
        }
        IsAlive = false;
        IsCandidate = false;
        Queue = PolicyQueue.None;
        Previous = null;
        Next = null;
        SelectionPrevious = null;
        SelectionNext = null;
    }
}
