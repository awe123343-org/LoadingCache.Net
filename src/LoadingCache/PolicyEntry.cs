using LoadingCache.Policy;

namespace LoadingCache;

// The exact engine mapping owns its first node. Only re-admission after
// detachment needs a fresh node while an earlier victim is still in flight.
internal class PolicyEntry(uint hash = 0) : PolicyNode<PolicyEntry>(1, hash)
{
    internal sealed override PolicyEntry Value => this;

    // Zero is unseen. Positive stamps track read locality. A negative
    // value is the bitwise complement of the hit count awaiting replay.
    internal int Observed;

    internal int PendingPolicyWrites { get; set; }

    // Node transitions and policy replay are serialized by the owner.
    internal PolicyNode<PolicyEntry>? Node { get; set; }
}
