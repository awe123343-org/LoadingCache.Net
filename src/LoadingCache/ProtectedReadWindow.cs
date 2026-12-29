using LoadingCache.Policy;

namespace LoadingCache;

// The policy owner alone edits this FIFO. Readers only increment the
// existing stamp on a permanent mapping. One slot can cover many hits
// without another read-buffer handoff or an additional field per entry.
internal sealed class ProtectedReadWindow(WindowTinyLfuPolicy<PolicyEntry> policy)
{
    private const int Capacity = PolicyEntry.ProtectedCapacity;
    private const int AdmissionsPerSlot = 4;
    internal const int MinimumProtectedSize = Capacity * AdmissionsPerSlot;

    private readonly PolicyEntry?[] _slots = new PolicyEntry?[Capacity];
    private int _head;
    private int _span;
    private int _admissions;

    internal bool IsEmpty => _span == 0;

    internal void Observe(PolicyEntry token)
    {
        if (_span == Capacity)
            ConsumeFirst(renew: false);
        Append(token);
    }

    private void Append(PolicyEntry token)
    {
        int slot = (_head + _span++) & (Capacity - 1);
        _slots[slot] = token;
        token.ObserveProtected(slot);
    }

    // A shift to a scan may produce no more hits. Limit the delay to one
    // protected segment's worth of admissions even in that case.
    internal void OnAdmission(bool renew = true)
    {
        if (_span != 0 && ++_admissions == AdmissionsPerSlot)
        {
            _admissions = 0;
            ConsumeFirst(renew);
        }
    }

    internal void Forget(PolicyEntry token)
    {
        int slot = PolicyEntry.ProtectedSlot(token.Observed);
        if (slot >= 0 && ReferenceEquals(_slots[slot], token))
        {
            _slots[slot] = null;
            Volatile.Write(ref token.Observed, 0);
        }
    }

    internal void Replay(int budget = Capacity)
    {
        int count = Math.Min(budget, _span);
        for (int i = 0; i < count; i++)
            ConsumeFirst(renew: false);
    }

    // A new admission can renew an active mapping after applying its
    // hits. Pressure from other keys and explicit drains always free space.
    private void ConsumeFirst(bool renew)
    {
        int slot = _head;
        _head = (_head + 1) & (Capacity - 1);
        _span--;
        if (_slots[slot] is not { } token)
            return;
        _slots[slot] = null;
        int hits = PolicyEntry.Hits(Interlocked.Exchange(ref token.Observed, 0));
        if (
            hits != 0
            && token.Node is { IsAlive: true } node
            && policy.RecordAccess(node, hits)
            && renew
            && node.Queue == PolicyQueue.Protected
        )
            Append(token);
    }

    internal int PendingHits
    {
        get
        {
            int hits = 0;
            int head = Volatile.Read(ref _head);
            int span = Volatile.Read(ref _span);
            for (int i = 0; i < span; i++)
            {
                int slot = (head + i) & (Capacity - 1);
                if (Volatile.Read(ref _slots[slot]) is not { } token)
                    continue;
                int stamp = Volatile.Read(ref token.Observed);
                if (PolicyEntry.ProtectedSlot(stamp) == slot)
                    hits += PolicyEntry.Hits(stamp);
            }
            return hits;
        }
    }

    internal void AssertInvariants(HashSet<PolicyNode<PolicyEntry>> nodes)
    {
        foreach (var node in nodes)
        {
            int slot = PolicyEntry.ProtectedSlot(node.Value.Observed);
            if (slot >= 0 && !ReferenceEquals(_slots[slot], node.Value))
                throw new InvalidOperationException("A mapping lost its protected observation.");
        }
        for (int i = 0; i < Capacity; i++)
        {
            if (_slots[i] is not { } token)
                continue;
            if (
                ((i - _head) & (Capacity - 1)) >= _span
                || PolicyEntry.ProtectedSlot(token.Observed) != i
                || token.Generation != 0
                || token.Node is not { } node
                || !nodes.Contains(node)
            )
                throw new InvalidOperationException("A protected observation lost its mapping.");
        }
    }
}
