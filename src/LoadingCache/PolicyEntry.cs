using LoadingCache.Policy;

namespace LoadingCache;

// The exact engine mapping owns its first node. Only re-admission after
// detachment needs a fresh node while an earlier victim is still in flight.
internal class PolicyEntry(uint hash = 0, PolicyOwner? owner = null)
    : PolicyNode<PolicyEntry>(1, hash, owner)
{
    internal sealed override PolicyEntry Value => this;

    // Only the coordinated FIFO counts outstanding writes. Only striped
    // entries can be reused. Keep these mutually exclusive claims in one
    // word so permanent entries pay no extra space for reuse.
    private int _claims;
    internal int PendingPolicyWrites
    {
        get => Math.Max(0, _claims);
        set
        {
            System.Diagnostics.Debug.Assert(_claims >= 0 && value >= 0);
            _claims = value;
        }
    }

    // A permanent identity has generation zero for every FIFO count.
    // A reusable identity has a positive generation while visible and a
    // negative one while parked. Both encode below the FIFO range.
    // Only a permanent identity can be in a protected observation slot.
    // Each protected slot has two stamps, one for a new observation
    // and one for capping a renewed hot mapping. Both keep the low
    // six bits for real hits. Recycled generations end below both ranges.
    internal const int ProtectedCapacity = 8192;
    internal const int RecentBits = 4;
    private const int ProtectedBits = 6;
    internal const int ProtectedHitMask = (1 << ProtectedBits) - 1;
    private const int ExactBase = (int.MaxValue >> ProtectedBits) + 1 - ProtectedCapacity;
    private const int ProtectedBase = ExactBase - ProtectedCapacity;
    private const int FirstProtected = ProtectedBase << ProtectedBits;
    internal const int MaxGeneration = (FirstProtected >> RecentBits) - 1;
    private const int GenerationBase = -MaxGeneration - 1;

    internal int Generation
    {
        get
        {
            int claims = Volatile.Read(ref _claims);
            return claims < 0 ? claims - GenerationBase : 0;
        }
        set
        {
            System.Diagnostics.Debug.Assert(value is > 0 and <= MaxGeneration && _claims <= 0);
            Volatile.Write(ref _claims, GenerationBase + value);
        }
    }

    internal bool TryKeepIdentity(int generation)
    {
        if (generation == 0)
            return true;
        int expected = GenerationBase + generation;
        return Interlocked.CompareExchange(ref _claims, 0, expected) == expected;
    }

    private protected bool TryReserveNextGeneration(int generation)
    {
        int expected = GenerationBase + generation;
        int parked = GenerationBase - generation - 1;
        return Interlocked.CompareExchange(ref _claims, parked, expected) == expected;
    }

    // The key owner or the policy gate excludes recycling. A racing
    // directory lookup can only retain the same identity.
    internal void KeepIdentityLocked()
    {
        if (_claims < 0)
            Volatile.Write(ref _claims, 0);
    }

    // Reserve the first three positive stamps for pending renewals.
    // Negative stamps complement an observation id and hit count.
    // Recent admissions use their generation.
    // Protected mappings use their slot in the owner's FIFO.
    internal const int MaxDeferredRenewals = 3;
    internal int Observed;

    internal void BeginObserving() =>
        Volatile.Write(ref Observed, ~(Math.Abs(Generation) << RecentBits));

    internal void ObserveProtected(int slot, bool cap = false)
    {
        System.Diagnostics.Debug.Assert(Generation == 0 && (uint)slot < ProtectedCapacity);
        int first = cap ? ProtectedBase : ExactBase;
        Volatile.Write(ref Observed, ~((first + slot) << ProtectedBits));
    }

    // Negative for all locality stamps and recent admissions.
    internal static int ProtectedSlot(int observed) =>
        observed <= ~FirstProtected ? (~observed >> ProtectedBits) & (ProtectedCapacity - 1) : -1;

    internal static bool IsCapped(int observed) =>
        (uint)((~observed >> ProtectedBits) - ProtectedBase) < ProtectedCapacity;

    internal static int HitMask(int observed) =>
        observed <= ~FirstProtected ? ProtectedHitMask : (1 << RecentBits) - 1;

    internal static int Hits(int observed) => ~observed & HitMask(observed);

    // The key owner retires a mapping once. Replay reads this beside the
    // links it updates, without visiting the value half of a new entry.
    internal bool Retired;

    private ushort _published = 1;

    // Publish a wide payload before its marker. A concurrent policy reader
    // that saw an earlier marker can still read that complete payload.
    internal long LatestWeight
    {
        get
        {
            ushort weight = Volatile.Read(ref _published);
            return weight == ushort.MaxValue ? WidePublication : weight;
        }
        private protected set
        {
            if ((ulong)value < ushort.MaxValue)
                Volatile.Write(ref _published, (ushort)value);
            else
            {
                WidePublication = value;
                Volatile.Write(ref _published, ushort.MaxValue);
            }
        }
    }

    private volatile Admission _admission;

    private enum Admission : byte
    {
        None,
        Admitted,
        Readmitted,
        Evicted,
    }

    // A selected victim is always retired, so a change that is still in
    // transit must not admit it again. Only the policy owner changes
    // this mark. A later timed put gives a selected victim a new identity.
    internal bool IsEvicted => _admission == Admission.Evicted;

    internal void MarkEvicted() => _admission = Admission.Evicted;

    // Node transitions and policy replay are serialized by the owner. An
    // entry is normally its own node. Storing that as a flag spares the
    // collector one reference to relocate for every survivor.
    internal PolicyNode<PolicyEntry>? Node
    {
        get =>
            _admission switch
            {
                Admission.Admitted => this,
                Admission.Readmitted => Readmitted,
                _ => null,
            };
        set
        {
            if (value is not null && !ReferenceEquals(value, this))
            {
                Readmitted = value;
                _admission = Admission.Readmitted;
            }
            else
            {
                if (_admission == Admission.Readmitted)
                    Readmitted = null;
                _admission = value is null ? Admission.None : Admission.Admitted;
            }
        }
    }
}
