# ADR 0022 — Directory ownership and read replay under churn

Experimental 0.8.0 candidate. Extends [ADR 0021](0021-admission-and-entry-lifetime.md).
The cache has one capacity, frequency sketch and admission policy.

## What limited concurrent writes

On the [0.7 shared stream](../benchmarks/foundation-0.7/README.md),
all ten workers hit the same established keys. Once a writer switched
to a journal, the policy stopped aggregating those hits. The read rings
lost most of the observations and the workers still spent much of their
time waiting for maintenance. Giving each worker a different portion of
the same read distribution did not remove that bottleneck.

Keep the protected FIFO active across journal batches. Count up to 63
hits on a pinned mapping, then spill into the ordinary read transport.
Recent entries keep four count bits. Their generation range ends below
the first protected slot. The policy owner drains one protected slot
per four admissions and can renew an active mapping at the tail. Explicit
cleanup drains without renewal. A worker that just replayed a batch
does not immediately spend its remaining read budget on the new slots.

Widen the key stripes when the processor count and journal budget allow
it. Each owner still captures at most half its journal. The total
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

Pay for the link by sharing a field between a pending load, a completed
task and a refresh. Only a refresh can carry a resident task. A bulk fill
releases the value before dropping the group flight. Compare-and-exchange
preserves a per-key task installed during that handoff.

On Workstation GC, strong atomic entries with fixed deadlines and no
automatic refresh can return to the existing spare list. A timed reader
pins the identity before reading or changing a timestamp. A victim may
keep a timer node only after successfully unlinking it from the wheel.
A detached due node can still be in an advance result and must retire.
Shared loads, weak references and owned values keep permanent identities.

## Verification

`EntryDirectoryTests` pauses growth, collision traversal and reuse.
`ProtectedReadWindowTests` covers the generation boundary, spill, renewal
and cleanup. `BulkPublicationRevisionTests` creates a task for each key
during handoff. `EngineRefreshReviewTests` checks task identity on both
refresh outcomes. Request counts and hard expiry remain independent of
policy observations.
