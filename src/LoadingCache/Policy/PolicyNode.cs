namespace LoadingCache.Policy;

internal static class PolicyOwnerIds
{
    // Zero marks an unclaimed node. Every clear and dispose retires its
    // nodes, so an identity reused after 2^32 policies has no live holder.
    internal static uint Next()
    {
        uint id;
        do id = Interlocked.Increment(ref _next);
        while (id == 0);
        return id;
    }

    private static uint _next;
}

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

    private protected PolicyNode(long weight, uint hash)
    {
        SetWeight(weight);
        Hash = hash;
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
                Weights.Published = value;
        }
    }

    internal uint Hash { get; private protected set; }

    internal bool IsAlive => Queue != PolicyQueue.Retired;

    internal PolicyQueue Queue { get; set; }

    internal PolicyNode<T>? Previous { get; set; }

    internal PolicyNode<T>? Next { get; set; }

    internal bool IsCandidate { get; set; }

    internal uint OwnerId { get; private set; }

    // Only weighted policies need independent orders that skip zero weights.
    // Unit entries leave this unset unless they are admitted a second time.
    // Weight changes can cross zero repeatedly during one node's lifetime.
    private sealed class WeightState
    {
        internal long Applied = 1;
        internal long Published = 1;
        internal PolicyNode<T>? Previous;
        internal PolicyNode<T>? Next;
        internal PolicyNode<T>? Readmitted;
    }

    private WeightState? _weights;

    // The key owner publishes a weight while the policy owner applies one.
    private WeightState Weights =>
        _weights ?? Interlocked.CompareExchange(ref _weights, new WeightState(), null) ?? _weights;

    // A second admission is rare and only happens on the coordinated path.
    private protected PolicyNode<T>? Readmitted
    {
        get => _weights?.Readmitted;
        set
        {
            if (value is not null || _weights is not null)
                Weights.Readmitted = value;
        }
    }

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

    internal void Claim(uint ownerId, bool unitWeight)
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
            _ = Weights;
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
            Weights.Applied = weight;
    }

    // Only the engine can reclaim the storage of an unobserved
    // victim after its generation has closed. Standalone nodes stay retired.
    private protected void ResetForReuse()
    {
        System.Diagnostics.Debug.Assert(
            Queue == PolicyQueue.Retired
                && Previous is null
                && _weights?.Previous is null
                && _weights?.Next is null
                && _weights?.Readmitted is null
        );
        if (_weights is not null)
        {
            _weights.Published = 1;
            _weights.Applied = 1;
        }
        Next = null;
        Queue = PolicyQueue.None;
        OwnerId = 0;
    }

    internal void Retire()
    {
        // Retired nodes can still participate in removal notifications or
        // weight accounting. Release neighbours but retain the final weights.
        if (_weights is { } weights)
        {
            weights.Previous = null;
            weights.Next = null;
        }
        IsCandidate = false;
        Queue = PolicyQueue.Retired;
        Previous = null;
        Next = null;
    }
}
