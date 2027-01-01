# ADR 0022 — Directory ownership and read replay under churn

Implemented for 0.8.0 and refined in 0.9.2. Experimental.
Extends [ADR 0021](0021-admission-and-entry-lifetime.md).
The cache has one capacity, frequency sketch and admission policy.

## What limited concurrent writes

On the [0.7 shared stream](../benchmarks/foundation-0.7/README.md),
all ten workers hit the same established keys. Once a writer switched
to a journal, the policy stopped aggregating those hits. The read rings
lost most of the observations and the workers still spent much of their
time waiting for maintenance. Giving each worker a different portion of
the same read distribution did not remove that bottleneck.

Keep the protected FIFO active across journal batches. Normally count up to 63
hits on a pinned mapping, then spill into the ordinary read transport.
Recent entries keep four count bits. Their generation range ends below
the first protected slot. The policy owner drains one protected slot
per four admissions and can renew an active mapping at the tail. Explicit
cleanup drains without renewal. A worker that just replayed a batch
does not immediately spend its remaining read budget on the new slots.

Under overlapping writes, repeatedly incrementing the same mapping can
cost more than replay. In 0.9.2 a writer that finds its own journal still
pending after a drain marks the current FIFO span. An entry that already
received eight hits can count up to eight more in its next turn. This
bounds contention on a hot counter and leaves first observations alone.
A change in writer identity alone was a poor predictor of overlap.
See the [turnover tests](../benchmarks/runtime-0.9.2/controls.md#counting-hot-reads-under-concurrent-writes).

Widen the key stripes when the processor count and journal budget allow
it. Larger journals now share space across the captured and producer
ranges as described in [ADR 0019](0019-independent-key-writes.md). The total
[space bound](../resource-model.md#publication-overshoot) stays fixed.
Sampling a count visits more owners. Combining their counters would put
a shared atomic update back on every insertion and eviction.

## Mapping lifetime

Use one typed directory and one link on each entry. On removal, splice
the chain, advance the stripe's unlink counter and clear the old link.
This releases neighbours even if a task or paused reader retains the
entry. A reader validates collision misses against that counter and the
directory identity. During growth the writer transfers each bin tail
first. A reader can follow a shortened chain into the second table
without waiting for the writer. The grower allocates both the new table
and temporary chain storage before changing any link.

At a growth boundary with at least 1,024 mappings, the engine can size
the next table for the estimated full cache if that estimate is within
three times the current count. Weight-based estimates use the average
admitted weight and respect the count limit. This can skip a transfer
without reserving space for a large, mostly empty cache. A shift in
weights can still trigger another resize. Keep the transfer under
exclusive ownership. The [split transfer experiment](../benchmarks/runtime-0.9.2/controls.md#where-to-move-the-directory)
increased both elapsed time and CPU at ten writers.

Share a field between a pending load, a resident task and a refresh.
While a cold async result is being delivered, that field can still
hold the source. A task reader or refresh can obtain the same promise
from it. Once the publisher commits, it may clear that slot or leave
the requested task in place only if it still owns the slot. A refresh
carries the old resident task separately. A bulk fill releases the
value before dropping the group flight. Compare-and-exchange preserves
a per-key task installed during that handoff.

On Workstation GC, strong atomic entries with fixed deadlines and no
automatic refresh can return to the existing spare list. A timed reader
pins the identity before reading or changing a timestamp. With
[ADR 0023](0023-fixed-expiration.md), a fixed-expiry victim releases
its index slot on selection. Only variable expiry uses the wheel.
Shared loads, weak references and owned values keep permanent identities.

## Verification

`EntryDirectoryTests` pauses growth, collision traversal and reuse.
`ProtectedReadWindowTests` covers the generation boundary, spill, renewal
and cleanup. `BulkPublicationRevisionTests` creates a task for each key
during handoff. `EngineRefreshReviewTests` checks task identity on both
refresh outcomes. Request counts and hard expiry remain independent of
policy observations.
