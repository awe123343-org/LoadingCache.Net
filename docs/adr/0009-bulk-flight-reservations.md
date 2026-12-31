# ADR-0009: True bulk loading ownership

Accepted, 12 September 2026. [ADR0012](0012-notification-and-map-contracts.md) supersedes the original global prefetch stamp with a bounded per-key journal. [ADR0015](0015-opt-in-load-admission.md) makes C optional; F/K remain required for true bulk.

One backend call may serve many keys. Bound backend operations (C), owned key states across generations (F), and per-call input/output records (K) separately. True bulk requires positive F/K with K≤F; a group takes one backend reservation and one key reservation per newly owned key. Existing-flight joins take neither again.

`IBulkSyncCacheLoader`/`IBulkAsyncCacheLoader` explicitly advertise capability and inherit single-key loading. Do not detect capability by catching user `NotSupportedException`. Otherwise use bounded single-key fallback. Input is snapshotted/validated outside locks, comparer-deduplicated, and rejected after at most K+1 records; duplicates still consume input budget. Fallback and bulk mutations default to 1,024 records unless configured otherwise.

Install owned keys and reservations atomically under the engine gate, with no half-installed group on admission failure. A group shares one start claim and an owner. A joiner can start the whole group once. Create a separate promise only when a caller needs a particular key. Pass only missing, unowned keys to the backend. A ready read-expiry callback failing one caller must not strand an already installed shared group or release another waiter's reservation.

Snapshot and validate the full result, including missing requested keys, nulls, comparer duplicates, record limits, weights and expiry durations, before any owned publication. The map must be stable while copied. Validation is all-or-nothing; publication is independently fenced per key, not a multi-key transaction. Existing flights and concurrent mutations survive group failure. Results contain requested keys only; valid extra keys follow the journal rules in ADR0012. Capacity rejection does not prevent a waiter receiving its computed result.

Caller cancellation affects only aggregate waiting. Shared groups/single flights retain cache-owned lifetime; all callers cancelling still permits completion and caching. Mark every owned key in logical-chain reentrancy detection. Timeout revokes publication for all owned keys, but underlying work/cancellation/finalisation retains reservations.

Check the saved logical load chain for overlap with every owned key.
Install one frame containing all siblings before calling the loader and
restore the parent in `finally`. The frame keeps a weak reference to
the group index. A captured context can still check the sibling keys
after the index has gone away. This prevents an await or `Task.Run`
inside the loader from waiting on its own batch.

Synchronous owned and prefetched values create resident task views
on demand. Size result and publication storage from materialised,
bounded key counts. A loader can report an arbitrary `Count`.
`BulkAllocationSemanticsTests` covers sparse and hit-heavy requests,
one-pass validation and exact entry and revision ownership.

## Promise delivery in 0.9.2

A backend terminal claim protects publication. Shutdown can still win
the group result while the successful backend is blocked in a synchronous
eviction listener. Normal success follows that listener. The group lock
chooses one outcome and freezes the promises that already exist. A
continuation can call `SynchronizationContext.Post` synchronously, even
with asynchronous continuations enabled. Deliver each sibling and then
the owner outside the lock. A second thread can finish delivering the
same decision if the first is blocked.

Resolve each key to its ordinal outside the group lock. A late caller
can reuse an existing task, obtain its own completed value, or observe
the shared error. Record the exact entry and revision before fallible
publication steps and roll back only those mappings. Keep mapping
cleanup, callbacks, timer disposal and retirement outside the group
lock. See [bulk ownership](../concurrency.md#bulk-listeners-and-owned-values).

Required tests cover 100 overlapping bulk/single callers, installer pause/help-start, distinct-batch progress, independent/all-caller cancellation, late timeout/fault, non-cooperative callbacks, C/F saturation, malformed/enumeration-failing input/output, callback failures, every Set/Invalidate/Clear publication gap, per-key prefetch conflicts/token rotation, post-snapshot map mutation, sync/async consumers and retired-root/weight/expiry composition. Evidence resides in `BulkLoadingTests`, `BulkAdversarialTests`, `BulkTerminalRaceTests`, `BulkPublicationRevisionTests` and `FeatureCompositionTests`; none claims arbitrary wait-graph model checking.
