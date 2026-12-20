# ADR-0013: Reliable bounded policy writes

Accepted, 13 September 2026.

Separate authoritative publication from policy replay with a 256-entry BCL `Queue<T>`. Full producers cooperatively drain and retry; a successful write never disappears. This follows Caffeine v3.2.4's `afterWrite`/cooperative-maintenance concepts, not JCTools queue source or its throughput claims.

Engine, policy adapter and write buffer share one monitor for commit/enqueue/drain/clear. Explicit locked methods avoid repeated monitor acquisition; debug assertions check ownership. Standalone tests retain self-locking entry points, and a built-in adapter with a different gate is rejected. Ordinary hits use entry freshness and lossy read transport; published queue counts use volatile reads. No user loader/weigher/expiry/listener/scheduler executes inside these locks.

The [0.5 entry design](0018-entry-ownership.md) supersedes the original
sequence numbers. A publish event carries the entry and its immutable
weight. Enqueue increments the entry's pending count. FIFO consumption
decrements it and applies the last event for that identity. A removal can
cancel a pending admission at the queue head before it owns a node. Otherwise
it queues a removal when needed. A stale event cannot publish its replacement.
The policy compares the victim node with the exact node still owned by the
entry before detaching it.

At capacity an isolated unit insertion can go directly to the same candidate
comparison. This applies to both Put and load publication while holding the
engine gate. It requires no older write, requested drain, scheduled work or
pending eviction. The writer first consumes up to 256 published read events.
A full batch leaves the write in the FIFO. With a shorter batch the writer
rechecks the sample boundary, queue geometry and victim eligibility after
replay. Recheck after consuming [pending recent hits](0014-cas-read-transport.md#hits-on-recent-admissions)
as well. A queued write first flushes those pending counts.
A partially published stripe never stalls a writer. The guarded
path uses only internal policy bookkeeping. The separate sustained-writer
rule below applies to writes that already entered the FIFO.

A separate CAS write signal coalesces scheduling outside the gate; an already-set signal takes only a volatile read. Never share it with lossy-read retry state. Drain updates the signal under the common gate, excluding producers; a successor can then schedule. Budgets are 256 writes/256 reads per pass and 32 passes per invocation. Initial/re-arm rejection or maintenance failure flushes a bounded reliable batch through the engine gate; progress cannot depend on a later read.

Write scheduling revision, 2 October 2026: the default scheduler with the built-in count-bounded policy and no configured TTL, TTI or variable expiration may defer an initial tail below `T=max(1,B/4)`. Crossing T or the conservative `policy resident count + queued events > count maximum` bound requests maintenance immediately. Updates/removes may overestimate pressure. An existing owner still drains/re-arms for **any** pending reliable write; the threshold only controls starting an idle owner. Full-buffer cooperative assistance is unchanged. Only eligible no-expiry engines attempt the gate without waiting during Put or load publication. If that attempt fails with an idle maintenance owner, the mutation forces its existing immediate boundary after releasing the gate. Other engines use the original blocking monitor entry without a try attempt or idle snapshot. Both paths acquire the same gate once and retain its exception-safe release. Injected schedulers keep immediate requests and synchronous rejection detection by the mutation. Eligibility is captured once during engine construction; expiry configurations always request immediately and create no write backstop. Weighted/custom policies, any configured expiration and either notification listener also retain immediate behaviour.

One lazily allocated weak-owner timer covers a deferred final write even without later traffic. It is armed once per episode for 1 ms, without sliding on later writes; threshold-triggered maintenance need not cancel the pending callback. This is a scheduling target, not a completion SLA. Typical default Windows timer granularity is about 15.6 ms, and scheduling can delay execution further. Creation suppresses ExecutionContext flow. Timer-provider creation/arming failure permanently disables that backstop and performs the bounded reliable fallback. Timer callbacks release the armed state before forcing a request, so a racing new tail can arm again. Clear discards old exact events; an old callback can only drain current work early. Sync/async disposal closes admission, detaches the timer outside the engine gate and makes late callbacks no-ops. The timer cannot keep the cache or its values alive.

Replay deferred additions/updates as a batch, then evict. Validate each weight overflow with wide arithmetic before aggregation. Oversized entries are flushed synchronously; standalone policy methods retain immediate semantics. Internal eviction callbacks are non-reentrant; if one throws, finish retired-list bookkeeping before rethrowing the first error. Resize commits count/weight maxima and processes both removal lists before surfacing callback failure.

Without a synchronous eviction listener, policy replay may be deferred. With one, flush/capture inside the original mutation gate, then dispatch in the original operation's scope outside locks before completion. Flushing only after unlocking could let another worker steal delivery ownership. Cleanup, resize and eviction snapshots process available writes. Numerical overshoot/work bounds are in the [resource model](../resource-model.md).

Queue plus the existing gate avoids unnecessary CAS machinery, pooling or async waiters. A bounded Channel is viable but unused subscription/waiting machinery is unnecessary here; no benchmark superiority over Channel is inferred. Replacing the queue alone cannot remove the engine gate. Fully synchronous policy updates remain fallbacks, not the main batching design.

Pinned reference: [BoundedLocalCache](https://github.com/ben-manes/caffeine/blob/836b65c0a83e5d1641ded9c6de578654bc04b2e9/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java) and its tests for full drain, discarded events, exceptions and drain status. Selected source/tests were read, not upstream-tested here. Local TUnit tests (`WriteBufferTests`, `EngineWriteBufferTests`, `EngineMaintenanceTests`, refresh/listener regressions) are independently written. Mature references do not replace local race/platform/performance evidence.

## Assistance during sustained writes, 19 December 2026

A stream of distinct inserts from one thread can keep starting a worker
that immediately needs the gate held by the writer. After a full 256-event
budget from the same managed thread under the same pressure conditions,
that writer may service a batch before releasing the engine gate. It must
already have released the entry monitor. A change of writer, transition
into or out of capacity pressure, forced request, read-only pass with
replay, full read batch, resize or reset restarts the streak.

This applies only to the built-in count-bounded, strong, untimed, unowned
path with the default scheduler, without listeners or bulk loading. A fill
requires exactly the usual start threshold of queued writes, up to 256.
At capacity only one isolated write qualifies. Pending eviction, requested
drain or an outstanding read or write signal prevents assistance. A sparse
read tail is replayed first. Exhausting the 256-read budget leaves the
writes to the coordinator. A thread ID is only a batching hint. It conveys
no right to publish or retire an entry.

An independent case arises when a writer finds the reliable FIFO full.
Draining only the writes can evict a newly hot set before its already
published reads reach the policy. That producer now replays up to 256
read events before draining the older write batch and retrying. An
unpublished reservation cannot block progress on other rings. The existing
identity, pending-count and capacity checks still apply.

For size-only operation each entry has unit weight. The ordinary deque
therefore also supplies the positive-weight order. Only probation needs a
separate list of eligible non-candidates. During a full-cache batch, when
the excess exactly equals the excess window weight and no candidate is
pending, admission can compare the window head against the probation head
before linking the winner. Both outcomes preserve probation size. Empty
probation, an outstanding transfer, mismatched limits or arbitrary weights
use the general path. Seeded differential tests compare victims, order,
queue membership and adaptation against the general implementation.

The candidate and eligible lists are mutually exclusive. A node carries
one pair of links for whichever list owns it. The owner unlinks a candidate
before making it eligible. General weighted nodes keep two additional pairs
to skip zero-weight entries in the full and eligible orders. Unit-weight
nodes omit those four references. The seeded generator is created on the
first random admission decision. Its seed and draw order stay unchanged.

The owner detaches the temporary victim list during use so reentrant
maintenance sees a different list. It clears retained references in a
finally block and keeps only lists with capacity at most 256. Explicit
removal and clear can unlink a node without building a result list.
