# ADR 0023 — Change fixed expiry without rescheduling entries

Implemented for 0.8.0. Experimental. Narrows [ADR 0003](0003-timer-wheel.md)
to variable expiry. [First index](../benchmarks/churn-0.8/fixed-expiration.md) ·
[Edits, scheduling and contention](../benchmarks/churn-0.8/fixed-maintenance.md).

## Decision

Keep timestamps on entries and limits in one immutable configuration.
Index the oldest timestamps in small groups.
Changing a fixed limit leaves the order of the timestamps unchanged.
With both TTL and TTI enabled, the next deadline is the earlier of
the oldest write plus TTL and the oldest access plus TTI. Each clock
needs its own minimum. Per-entry expiry still uses the wheel because
its deadlines can move independently.

The [previous implementation](https://github.com/awe123343-org/LoadingCache.Net/blob/86e62d43d4bf787ff2fa107f723c2d2a2525e4c6/src/LoadingCache/EngineExpiration.cs)
took all stripes, copied the directory and rebuilt absolute deadlines
on every change. The [original control](../benchmarks/churn-0.8/server-controls.md#updating-a-global-duration)
spent almost 7 ms changing TTL with 65,536 live entries and no due work.

Caffeine 3.3.1 [publishes a duration and requests maintenance](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L4601-L4650).
It [visits the heads of its write and access queues](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L877-L1049)
and uses the wheel for variable expiry. Adopt the separation. Our
stripe journals can arrive out of order, policy reads can be dropped,
and a failed refresh can restore an earlier timestamp. Appending
arrivals to a FIFO could hide an expired key behind a newer head.

## Publication and removal

The setter replaces one reference with compare/exchange. It retries
against the winning configuration on a conflict. This preserves concurrent
changes to the other clocks and pairs the raw read bounds with the exact
durations. Refresh eligibility shares the write timestamp and needs no
cleanup index. An edit takes constant work per attempt regardless of
population. Concurrent setters can retry. No edit takes a key, policy
or directory lock.

Exact reads sample the clock between two reads of the same configuration.
An old limit with a newer clock can invent a miss, and a new limit with
an older clock can invent a hit. A changed reference forces a retry.
Every change creates a new object, even when returning to a previous
duration. Reusing that object could hide two changes during a sample.
The fast path verifies that reference before confirming a miss or
touching the access time. A TTL hit without a touch can use a later
clock as a conservative bound on age. Dictionary snapshots use one
sample across the whole scan.

A shorter duration can hide a retained entry immediately. A longer
duration can rescue it while it still belongs to the cache. A removal
closes the publication under its key and entry, then rechecks the limits
and any racing touch. An extension before that decision can reopen the
publication. A later extension cannot expose a value committed to
removal. An active refresh can still detach and remain joinable.
Failure or timeout rechecks the original ages before reattaching or
retiring it.

## Physical cleanup

The two clocks share one array of references. The timestamps stay
on the entry. Each configured clock has a tree of lower bounds over
groups of 16 slots. Out-of-order insertions and rollback lower
the affected path as their journal records arrive. Renewal, read touches
and removal can leave an earlier bound behind. That can wake maintenance
early. It cannot postpone checking an older timestamp. Timestamp
comparisons use signed differences across clock wrap.

The policy owner indexes a published entry directly from the journal.
It can sample the two clocks independently because each tree tracks
one lower bound. Only a check under the key owner can authorize expiry.
In 0.9.5 each group stays dense independently. Removal fills a hole
from the same group's last occupied slot. Moving the global tail into
each hole used to scatter newer entries through a cohort that was
about to expire. A count and a link per group let the next insertion
find free space in constant time. Empty groups clear both lower
bounds. A striped eviction releases its slot on selection so a new
admission can use that space before directory retirement completes.

The policy owner tests the roots in constant time. A due root starts
a depth-first walk, older child first. When a whole group is busy,
the walk can still reach other due subtrees. Each removal attempt or
repair of a stale group costs one unit of the pass budget. The owner
checks the mapping and both deadlines under the key and entry before
removal. A writer skips a busy candidate while preserving its bound.
Explicit cleanup and the optional scheduler can wait for that key.

An inline publication starts with eight units. If more work may
remain and the publication would exceed either capacity limit,
it can use the balance of 128 units at the same clock sample.
[ADR 0024](0024-weighted-admission-and-renewal.md) describes the
larger budget for captured batches. Standalone cleanup and scheduled
passes keep 128 units. Reclaiming thousands of expired entries can
still take multiple passes.

Renewing most keys can leave a single cold key behind many stale bounds.
When the owner drains reads without replaying journal writes, it checks
the oldest block of each clock and stops at the first accurate minimum.
It checks at most 16 blocks per clock and never more blocks than reads
drained. This also covers in-place writes recorded as accesses. Dropped
observations can delay repair. They cannot hide an expired value from
a lookup or prevent a later expiration pass from repairing the tree.

## Prompt scheduling

Keep an alarm only when prompt scheduling is enabled. Its write and
access bounds can precede the roots of the index. An earlier wakeup
checks the current timestamps. Moving a wakeup later requires proof
that no older publication is still waiting for admission.

Strong caches eligible for independent writes now keep their stripes
with prompt fixed expiry. A writer publishes to the index or journal
first. It then checks whether a confirmed alarm covers its timestamps.
If needed it lowers the corresponding bounds before releasing the key.
This includes late arrivals and refresh rollback. A renewal at the
current time can leave the old alarm in place.

The same argument covers a duration change. Caffeine's
[Pacer](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/Pacer.java#L51-L107)
can keep a scheduled task within a tolerance of the new target.
Here a confirmed submission can be reused only while **both**
published limits are at least as long as those submitted. For example,
an alarm for two seconds still covers four seconds followed by three.
An earlier limit on the other clock invalidates that shortcut. This
adds no tolerance to lookup freshness or timer precision.

Cleanup and clear invalidate the confirmation under the policy and
alarm locks, then inspect the journal tails. The full fence here pairs
with the one publishing each tail. A writer that read the old
confirmation already has its record visible. If any records are
outstanding the alarm retains its lower bounds. Otherwise the roots
can replace them. A duration edit can use the bounds without waiting
for a policy pass. The coordinated path copies the index roots directly.

Submit a timer after releasing the locks. A load, bulk load or refresh
without confirmed coverage must observe its own timer failure before
it can commit. It can submit concurrently under the
[ITimer contract](https://learn.microsoft.com/en-us/dotnet/api/system.threading.itimer?view=net-10.0#remarks).
Since those calls can finish in either order, the last owner resubmits
the latest heads after an overlap. It also picks up changed bounds and
duration edits. Covered writes can request one retry if the submission
fails. Repeating the submission for every equivalent request could
keep the timer owner busy indefinitely. Only a successful submission
can publish a confirmation. An overdue batch gets a separate timer
tick to avoid synchronous cleanup in the setter on a custom clock.

Starting with 0.9.5 the first scheduled cleanup of an overdue fixed
cohort can continue for up to 16 extra slices of 128 units each.
It releases the policy gate between slices, checks for capacity waiters
and tries each lock without waiting. It checks a 250 μs time budget
after each slice. A slow slice or a descheduled worker can exceed it.
Listeners and value retirement callbacks exclude the extra work.
Every slice samples the clock and current limits again. Explicit
cleanup retains its own budget.

An uncontended synchronous load can keep the result on its stack.
After journaling the publication and lowering any earlier alarm bounds,
the installer checks the confirmation. With coverage it can return.
Otherwise it keeps the execution permit and pins the published identity
across timer submission. Failure rolls back only that entry, epoch and
publication revision. A join before publication still shares the flight
and its terminal result.

## Costs

One small configuration object per changed duration and linear index
space for membership and each configured clock. Growing an array copies
slots. Lowering or repairing a bound costs at most a tree path. These
costs belong to publication and maintenance. A reader never updates
the tree directly.

An indexed heap moved too many entries under capacity churn. Maintaining
exact minima eagerly also charged writers for deadlines they might
never reach. See the [resource model](../resource-model.md) and
[concurrency contract](../concurrency.md) for ownership and limits.
