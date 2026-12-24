# ADR-0018 — Entry ownership and the 0.5 API

Implemented for the 0.5.0 development line, 19 December 2026. The library remains experimental.

[ADR 0019](0019-independent-key-writes.md) supersedes the single-writer
assumption for strong, size-bounded caches with independent single-key
loads. The following describes the original 0.5 decision and its evidence.

## Why change the boundary?

In the [intermediate measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/scaling-20261219/README.md)
one capacity-churn cycle took 225 ns against 75 ns in Caffeine. A synchronous
miss took 416 ns against 209 ns. The size-only cache retained 353 managed
bytes per integer entry. A resident hit performed none of the installation,
retirement, publication or rollback work in those scenarios. Further tuning
that hit alone would leave the largest costs untouched.

There were also two API traps. For a cache keyed by `object`, an array
can be one key or a collection of keys. For an async cache of `object`,
a task can be the value or a promise for a different value. C# overload
resolution can select a valid operation with the wrong meaning. In the
second case that changes admission, cancellation, and what gets published.

## Decision

Make capacity part of construction. Size requires one positive bound.
Weight requires both limits and the weigher in a single call. A lease
owner also needs an explicit budget for live and retired identities.
Let DI register the finished cache through a factory. This gives direct
and container users the same choices for loaders and optional features.

Use one ready-value interface and four population contracts. Keep the
builder return types and the loader interfaces. Hide the concrete cache
types, which never had public constructors. Give task publication and
multi-key invalidation distinct names. Keep lease-returning reads separate
so callers cannot escape the ownership contract through a common interface.
The [migration guide](../migration-0.5.md) lists the source and binary costs.

The engine gate already serializes structural changes to the map, policy,
expiration, and reservations. A second writer protocol in the strong map
adds an allocation and indirection per entry. Use a single-writer directory
with concurrent readers. A bucket holds an entry directly or a chain with
one extra link per collision. Exchange a mapping at its original position.
Removing it and prepending its successor lets a reader already in the bin
miss both versions. Growth and clear publish a fresh directory. The GC
protects traversals of earlier versions. In a timed cache two consecutive
reads during per-key retirement observed an absent key followed by another
old key. Clear now swaps the entire directory first. The detached table
supplies a stable traversal for timer, refresh and notification work.
Weak keys use this same directory
with a stable identity hash and weak handle. The bounded bulk mutation
ledger uses a weak-key dictionary while prefetch fencing is active.

Each entry owns its first policy node. An old victim can remain in a
maintenance batch while an expired entry with an active refresh becomes
resident again. That admission needs a separate node. A victim must still
be the current node of its exact entry to cause removal. FIFO writes count
pending events per entry and apply only the last one. An isolated unit
admission at capacity can resolve the window and victim immediately when
any earlier reads fit in a short replay and there is no earlier write,
scheduled work or adaptive transition. [ADR 0013](0013-bounded-write-maintenance.md)
describes the ordering and [ADR 0002](0002-adaptive-policy.md) explains
how the controller uses the additional observations.
Only timed entries carry clock and wheel fields. Weight-specific links
belong to weighted policies. Snapshot identity and value revision still
fence stale rollbacks.

For an eligible single synchronous miss the caller already holds the
entry until delivery. The directory can publish that entry as the load
reservation. Allocate the completion on overlap or an exceptional path.
Keep the start decision under the existing gate so inspection, quota
accounting, shutdown and helper starts agree. A separate entry monitor
for that decision did little for fresh-key throughput and required
cross-lock counters. See [the handoff protocol](../concurrency.md).

An ordinary flight owns exactly one mapping. A bulk flight owns an array
of mappings. Publish and roll back against those identities without
rehashing the caller's key. Registry slots can move on removal, while
the flight and mapping references and cache epoch remain stable. A single
terminal record supports synchronous waits, an immediate value and a
shared task created on demand. When a write still needs a maintenance request, the engine
performs that handoff before success reaches the waiting flight. Strong
async task views need a shared task through this interval.
Cleanup and terminal signalling retain their own completion
conditions. A missed deadline or a cancelled waiter cannot return a permit
for running work. Backend observers use a weak owner. An abandoned cache
can be collected while a live caller still receives the backend result.

One request index orders and de-duplicates the keys for both population
modes. Validate every loader result before running weighers and expiry
callbacks. Preserve loader order for publication and caller order for
results. A complete batch can wait on its leader. Async overlaps acquire
per-key promises on demand. Neither loader input nor a retained result
exposes writable arrays, flight state or prepared prefetch values.

While a read batch is replayed, a producer can remember that its stripe
is full until the head advances or the table grows. Consumer progress
invalidates that observation before releasing any slots, including on a
callback failure. A scan across a large working set can make almost every
sampled key look new. Allow producers to move to spare stripes while the
first worker is pending or when waking a paced worker. Once it is draining,
keep producers on their own stripes. This limits contention on queue
counters without shrinking the observation budget.

## Costs and alternatives

Sharding the entire engine would split capacity, adaptive history, bulk
admission and epoch changes across owners. A stalled shard could hold a
global clear or a multi-key reservation. Keeping the single structural
writer trades parallel mutation throughput for one ordering point.
Unrelated resident reads and eligible in-place replacements can proceed
while that writer is busy.

Long collision chains remain linear. Resizing needs space for two
directories and temporarily blocks structural writers. Pooling an entry
or splicing its own next field into a new directory would let a delayed
reader or queued observation refer to another generation. The directory
therefore never recycles a published entry. The policy can lose read
observations under pressure. Expiry and required writes remain independent
of this best-effort transport.

## Verification

The checks that distinguish this design are in `EntryDirectoryTests`,
`CacheEntriesTests`, `MissResolutionTests`, `BulkSnapshotTests`,
`BulkTerminalRaceTests`, `BulkPublicationRevisionTests`,
`EngineRetentionTests`, `VariablePublicationTests`, `BulkReadRecordingTests`,
`ReadBufferBatchTests`, and `PolicyDequeRegressionTests`. The
[concurrency contract](../concurrency.md) records the synchronization
points. See [release readiness](../release-readiness.md) for measured
coverage and remaining qualification.
