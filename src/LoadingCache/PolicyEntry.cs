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

    // The key owner retires a mapping once. Replay reads this beside the
    // links it updates, without visiting the value half of a new entry.
    internal bool Retired;

    internal long LatestWeight => PublishedWeight;

    internal int PendingPolicyWrites { get; set; }

    private Admission _admission;

    private enum Admission : byte
    {
        None,
        Admitted,
        Evicted,
    }

    // A selected victim is always retired, so a change that is still in
    // transit must not admit it again. Only the policy owner uses this.
    internal bool IsEvicted => _admission == Admission.Evicted;

    internal void MarkEvicted() => _admission = Admission.Evicted;

    // Node transitions and policy replay are serialized by the owner. An
    // entry is normally its own node. Storing that as a flag spares the
    // collector one reference to relocate for every survivor.
    internal PolicyNode<PolicyEntry>? Node
    {
        get => _admission == Admission.Admitted ? Readmitted ?? this : null;
        set
        {
            _admission = value is null ? Admission.None : Admission.Admitted;
            Readmitted = ReferenceEquals(value, this) ? null : value;
        }
    }
}
