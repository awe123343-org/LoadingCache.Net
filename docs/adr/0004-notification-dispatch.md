# ADR-0004 — Bounded notification dispatch

Accepted 12 September 2026. [ADR 0012](0012-notification-and-map-contracts.md)
defines synchronous eviction. Only asynchronous removal uses this dispatcher.

A slow listener must not block producers or retain unbounded work. Producers
append to a bounded inbox. A full inbox rejects the newest event and
increments `DroppedFull`. Accepted events have FIFO order and at most one
invocation. The default scheduler queues a worker without capturing the
request context.

The [0.7 dispatcher](0021-admission-and-entry-lifetime.md) swaps the inbox
and the worker's empty queue under the delivery lock followed by the inbox
lock. A snapshot takes the same locks so a batch stays visible throughout
the transfer. A worker relinquishes scheduling ownership while checking the
empty inbox. A subsequent enqueue can safely schedule another worker.

The handler runs outside both locks. A handler failure is counted and
delivery continues. Rejection or shutdown accounts for the pending work.
Disposal cannot interrupt a running handler. Use [leases](../native-policies-and-ownership.md)
for disposal. See the [queue bounds](../resource-model.md) and
[handoff regression](../benchmarks/foundation-0.7/notifications.md).
