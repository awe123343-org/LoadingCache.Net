# Resource bounds

These are ownership and numerical bounds, not a process-memory guarantee. [Release readiness](release-readiness.md) distinguishes measured retention evidence from design arguments. All configuration is snapshotted at construction.

Let N be the size bound or the resident-count limit for a weighted cache, W the weight maximum, C configured concurrent loads, F configured pending-key reservations, K the bulk record limit, B write capacity, R total read capacity and Q notification capacity. C is opt-in; absent F inherits explicit C, raised to a larger configured K. With neither C nor F configured, active/retired loaders, their CTS/registrations and refresh scheduling have **no cache-configured global bound**. True bulk still requires F/K. Host admission controls caller and backend resources.

| Resource        | Bound and lifetime                                                                                                                                                                                              |
| --------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Resident values | Quiescent count ≤ N; weighted size ≤ W. Zero-weight values still count towards N.                                                                                                                               |
| Flights         | C counts reservations across epochs, including unstarted work and finalisation. A bulk group also consumes one F per owned key. Release only after required work, cancellation cleanup and terminal signalling. |
| Waiters         | Caller-controlled count; registrations detach after each wait. All waiters cancelling does not cancel shared work.                                                                                              |
| Retired epochs  | The engine keeps no epoch history. A reader traversing a detached directory can retain its entries until it finishes. Configured C/F bound outstanding loader reservations independently.                       |
| Reads           | R ring references, lossy when full. Eligible mixed traffic can retain an extra 128 recently admitted entries. Freshness, mapping correctness and exact request statistics are independent.                      |
| Writes          | B journal slots or B coordinated events plus one coordinated publisher. Full producers help.                                                                                                                    |
| Refresh         | One flight per current generation; reserve before scheduling. Configured C/F bound accepted work; full admission skips automatic refresh but can reject explicit refresh.                                       |
| Notifications   | The inbox and delivery batch each hold up to Q events. At most 2Q events can wait and one callback can be running. Payloads can retain values until delivery or drop.                                           |
| Policy          | Intrusive resident nodes and a capped sketch sized by entry estimates, not weight bytes or historical keys.                                                                                                     |
| Expiration      | One slot array with a tree per fixed clock, or a wheel for variable expiry. At most one optional prompt timer per cache.                                                                                        |
| Statistics      | At most 64 padded counter stripes. Snapshots keep fixed-size totals inline.                                                                                                                                     |
| Weak wrappers   | Counted with node/transport metadata; collection alone does not remove wrappers. Cleanup removes exact collected versions.                                                                                      |

A sparse frequency sketch starts with a dictionary of 64-byte blocks
when the table exceeds 8,192 words and residency is below one entry
per 32 blocks. The first increment after the dictionary reaches that
threshold normally copies occupied blocks into the dense table. If
the sample shrinks to at most 1/12 of the number of blocks, aging
can copy a dense table back to sparse storage once at most 1/16 of
the blocks still contain evidence. In that regime the threshold to
go dense is 1/4 to make room for new samples. Both representations
use the same mask and sample count. The dense table holds at most
2²⁰ words (8 MiB of counters) and can briefly coexist with the sparse
blocks. A size reduction alone does not force an immediate copy.

## Publication overshoot

[Independent writers](adr/0019-independent-key-writes.md), including
[timed, weighted and observed caches](adr/0020-latest-state-policy.md), use a fixed
number of key stripes D. A stripe's journal is allocated on its first failed attempt
at inline maintenance. A return to inline writes keeps that ring for
the next burst. With initial size N, the total budget B is the
largest power of two at most N / 32, clamped to [256, 2048]. The budget
is fixed at construction. Examples are 256 slots for 1,024 entries and
2,048 for 65,536 entries. There is no capacity allotment for an individual
stripe. Internal overrides that support two in-flight batches of at least
two changes each can specify a smaller power of two.

For P logical processors, D is
`max(16, min(B/32, 64, 4 * ceilPowerOfTwo(P)))`. On a ten-core machine
D is 16 at N = 1,024 and 64 at N = 65,536. This divides the same B
among more writers. The nominal share J is B / D. A publisher checks
for one or two slots under the key lock before changing membership.
A stripe without a journal has at most one such publisher and no queued work.
The consumer and producers together retain at most B changes.

Below J = 32 each ring holds J references and reserves half for writers
during replay. Larger rings hold 2J references each, up to 2B references
across the cache. The additional B references cost at most 16 KiB on
64-bit systems. Each producer has 3J/4 dedicated slots. The other B/4
slots form a shared budget claimed in chunks of J/8. The physical
array sizes can grow without increasing the number of retained changes.
A batch
can capture up to B changes. These slots remain charged through victim
retirement. A quarter-full producer can help and a full producer must
wait or help after releasing the stripe. On larger journals a voluntary
helper can drain up to 32 batches if its stripe keeps refilling. A
synchronous listener can shorten this turn. A one-shot timer covers short tails.

The admission count bounds journal work. One heavy admission can
displace many lighter residents. During replay, the policy owner links
selected victims by stripe using the retired nodes themselves. Those
entries can remain in the directory until the owner takes their key
locks. It completes the lists before releasing the policy lock.

Synchronous eviction delivery holds one captured event per victim until
the operation dispatches its callbacks. A nested callback has a separate
batch. In an untimed size cache with only an eviction listener, a
buffered stripe with recycling suspended can hold the retired
entries themselves. Voluntary replay stops after collecting twice the
journal budget, plus the rest of the current batch. At most 6,144
identities per delivery can use this storage, including during a
resize. Further events use copies. A slow callback can keep the
remaining entries and their payloads live until delivery.

A thread can retain one cleared list of up to 256 elements per
closed engine type. A cache can also retain one cleared overflow list
with at most 2,048 elements and 64 KiB of element storage. Larger batches
still deliver every eviction and release the array after dispatch. These
limits are independent of the asynchronous removal queue.

The [coordinated path](adr/0013-bounded-write-maintenance.md) shares
one monitor across commit, the FIFO and cooperative drain. B defaults
to 256 with at most one additional publisher between commit and enqueue.
Eligible short tails below `max(1,B/4)` can defer a maintenance request.
Capacity pressure, timers and injected scheduling can require an earlier handoff. Both paths have a
non-sliding 1 ms timer target, subject to clock resolution and scheduling.

A single insertion into a full size cache can consume one batch of up to
256 published reads before admission. The batch limit also bounds assistance
when the read producers outpace the writer. Each weighted policy tracks
positive admissions, accepted positive hits and weight pressure since
the last sample. For eligible mixed traffic the writer can
also visit up to 128 recent slots. The reference array is allocated only
on use and reused across batches. The existing observation stamp encodes
up to 15 pending hits per slot. Buffered writers can collect the same
bounded count on queued entries awaiting admission. A statistics snapshot
can scan the 128 recent slots, one producer batch per stripe and the
occupied span of the optional protected-read FIFO. These observations
are estimates. Cleanup releases counted references. Clear and disposal
discard the pending events and arrays. A weighted admission can inspect
up to 128 outgoing positive mappings before deciding to replay the counts.
Reweighing replays these counts first.

A large policy can also index up to 8,192 already pinned
protected mappings when the protected budget reaches 32,768. A weighted
policy also requires at least 32,768 resident entries to open slots. The FIFO
is allocated on demand and holds at most 64 KiB of references on a
64-bit runtime. The slot and hit count share the existing observation
word. A protected slot holds up to 63 hits. Replaying the oldest slot
every four admissions bounds the delay even during a scan. An active
mapping can return at the tail. A full FIFO settles one slot per new
occupant. Adaptation and read maintenance can settle up to 256 more slots.
Explicit cleanup, order snapshots and resizing can settle the entire
fixed FIFO. No hard deadline depends on this work.

Each mapping stores published and applied weights up to 65,534 inline.
A wider value, a paired endpoint of a zero-weight run or a second
admission can allocate one extra record on a node. Once installed, this record can
outlive the need for the extra fields until the node is collected or
reset for reuse. The worst case remains linear in the resident count.
See [ADR 0024](adr/0024-weighted-admission-and-renewal.md).

On the coordinated path, after a full drain budget of eligible writes under the same capacity conditions, a single writer can service a batch at the usual threshold or one isolated admission under pressure while holding the gate. The policy can reuse a temporary victim list between batches. A list with capacity above 256 is discarded, and every returned list releases its element references. Reentrant processing cannot borrow a list still in use.

- After a policy batch, policy nodes ≤ N. Every resident not yet admitted has a pending publication. The journal bounds cover these entries, giving at most N+B residents at completed boundaries. Allow one additional transitional entry during inline eviction or coordinated publication. A resize in progress can still hold residents from the previous maximum.
- With no new publishers, cleanup leaves writes=0, count ≤ N and weight ≤ W. Check map/node identity, links, membership and accounting together.
- Applied weight ≤ W and at most B unapplied latest values each ≤ W yield authoritative weight ≤ (B+1)W at completed boundaries. This is a mathematical bound, not a safe `long` multiplication. A currently publishing oversized value adds at most `long.MaxValue` before forced flush/rejection.
- On the coordinated path, pending-token metadata ≤ B plus the current event. During replay of d events before batch eviction, nodes ≤ N+d and remaining writes ≤ B−d, so combined policy metadata ≤ N+B. Each entry counts its queued events. FIFO replay only applies the last outstanding write for a live identity.
- Policy nodes and read/write buffers can retain up to N+B+R+128+8,192 entry references plus constant active tokens. The final two arrays are optional and can refer to entries already counted in N. Count detached directories, timers, flights and listener payloads separately. Shrinking live membership need not shrink backing arrays. Unlinked nodes must leave the policy lists.
- A coordinated flush consumes at most its starting B events. Heavy weighted admission can evict N nodes per event, giving a conservative O(BN) bound. Eviction detaches the node before exact map removal. User callbacks remain outside locks.

`EstimatedCount` is a concurrent observation. A resize drains a captured
prefix before changing the policy maximum. Concurrent admissions may
remain pending after it returns. User code can also introduce new work.
Only quiescent cleanup establishes the final capacity bound.

The resize pass links selected victims through detached policy nodes
and consumes them in selection order after updating the limits. This
takes constant auxiliary storage for victim references. It still pays
for index compaction and any queued listener notifications. The link
is removed before each retirement so the next generation, a batch of
victims or an eviction callback can safely use the same field.

The directory starts with D slots for independent writers and 17 for
coordinated writers. Growth targets about 75% occupancy. Independent
writers share one flat table. They spend local budgets derived from free
space and request an exclusive size check when a budget runs out. Each entry carries one bucket link and shares one field between cold load state, a resident task and an active refresh. Growth temporarily keeps both bucket arrays and a scratch array sized to the busiest stripe's mapping count. Readers can hold a retired array until they finish. The live directory can retain its high-water capacity until Clear. Its occupancy includes pending keys. A resident limit by itself cannot bound that capacity when pending work is unbounded. With well-distributed hashes lookup is expected O(1). An all-colliding lookup or removal can traverse every mapping. Traversal costs O(directory capacity + mappings), even on a sparse cache.

Clear switches to an empty directory. A reader can keep the previous
directory alive while retirement visits its buckets. This avoids copying
an array of all entries and re-searching each collision chain. Cleanup
still has to unlink the policy and finish any per-entry retirement work.

Each key owner counts ready mappings excluding detached refreshes. Strong `EstimatedCount` sums at most 64 atomic counts. Weak counts traverse the directory while holding the engine gate. Strong dictionary count uses the same counts under exclusive ownership when no hard expiry is configured. With fixed expiry, two timestamps per engine support a [conservative freshness check](concurrency.md#authority-and-states). A successful check takes O(1) time. Near a deadline an eligible check traverses the directory with constant iterator storage. Other timed or weak cases can require a full snapshot and individual checks. The strong untimed atomic snapshot uses one output array sized to the resident count plus constant iterator state, including when additional pending owners are present.

## Read transport and snapshots

Production rings contain 64 slots. The lazy table grows from one stripe to at most
`S = 4 * ceilPowerOfTwo(Environment.ProcessorCount)`, giving `R = 64*S`.
Ten logical processors yield S=64, R=4,096. Test overrides may choose other bounds. Compared with 16-slot rings, the 64-slot payload adds 768 bytes per active ring on a 64-bit runtime, excluding unchanged headers/alignment; unused stripes are not allocated.

Slots form a contiguous struct array. The queued gauge scans at most R published sequences, including publications behind an unpublished head; it excludes reservations. Immediate drainability is a separate head check. A batch publishes its consumed cursor once, including the consumed prefix on callback failure.

Read cumulative diagnostics exist only for `RecordStatistics || EnableMetrics`. Full and Failed use a shared array of 32D longs, where D is CPU count rounded up to a power of two and capped at 64. Each shard uses offsets 15 and 16. The gaps separate neighbouring counters and the first counter from the array length by at least 128 bytes without assuming base alignment. Payload is 256D bytes, or 4,096 bytes at D=16 and at most 16,384 bytes, plus headers. With both options off there is no array or cumulative update. Progress and gauges still work. Clear, expansion and disposal preserve lifetime totals. Aggregate the shared array once and choose either the live or retired table.

Disposal detaches storage under the consumer gate and clears all slot values in O(R), leaving sequences for ownership checks. A paused producer's interior reference may retain the array but must not retain unrelated queued payloads. Late publication self-clears after its full-fence shutdown check. Retired rings retain numeric diagnostics only; disposal does not wait for a paused producer.

Sustained read-only pressure can allocate one additional reusable, weak-owner, one-shot timer on the default system clock and scheduler. No timer is created per offer. The buffer holds a single admission word, and each producer thread can remember one numeric pause identifier across all buffers. Neither identifier retains a cache. Pausing leaves the R-slot cap unchanged and can increase the fraction of full-buffer drops.

Each entry embeds its policy identity and a 32-bit observation stamp. The producer's numeric sampling and stripe state is shared across buffers on its thread. A change in locality can grow the table to at most four stripes by this mechanism. Contention can still grow it up to S. A producer finding the write FIFO full can replay up to 256 published reads before processing one bounded write batch.

On Workstation GC, each eligible stripe can retain up to
`min(B/D, floor(N/(8*D)))` empty entries after eviction. The initial count
limit sets this budget. It stays zero below 128 entries and the aggregate
is at most one eighth of N. These entries carry no key, value, task
or flight. A fixed-expiry spare has no write or access slot. A variable
spare has no wheel slot or pending visit. Resetting the timer fields
requires both wheel retirement and an exclusive generation claim.
Clear and disposal drop the lists. The generation shares the
word used for pending writes in the coordinated FIFO. A task, deferred
trim, shared flight or ordinary read ring can force permanent identity.
See [ADR 0021](adr/0021-admission-and-entry-lifetime.md).

Each entry is its own initial policy node. Readmission after detach can require a separate node to fence a previous victim. Each node has one primary deque link pair and one pair shared between candidate and eligible membership. Weighted state carries published and applied weights plus the two link pairs that skip zero weights. A size-only cache avoids that allocation. The first random admission decision allocates the seeded generator. Clear uses the detached directory for every configuration. An all-ready, untimed strong map with no flights, listeners or ownership callbacks can count removals in aggregate. Policy unlinking and fencing entry-only writers still require traversal.

Atomic value reads require no per-read snapshot or per-write box. A fixed-expiry manual entry keeps its value and write timestamp inline. An eligible atomic renewal reuses the deadline version to publish those fields together. A larger struct requires replacement. A refresh-capable entry starts with an inline reference, primitive or enum, or an immutable snapshot for a larger struct. Refreshes publish new snapshot identities without a version registry. Prepared bulk records include the exact entry and revision for rollback.

## Coarse TTL clock

The opt-in coarse TTL check adds one shared clock and one process-wide background thread, independent of cache or entry count. It starts lazily only for an enabled eligible cache, retains no cache/entries or creating execution context, and stays alive until process exit. The thread is background, so it cannot keep the process alive; cache disposal does not stop it for other caches. Each engine holds at most one clock reference. There is no per-cache ticker, timer, registration or pending tick queue. The ticker requests a one-millisecond sleep, with no upper bound on wake-up delay. It affects only eligible TTL value checks, never the precise expiry scheduler or load timeout. See [ADR-0017](adr/0017-coarse-ttl-checks.md).

## Expiration, pressure, bulk and ownership

TTL and TTI share one reference slot per indexed entry. The array
starts at 16 slots on first use and doubles when full. At capacity S,
each configured clock has a tree of 2 × S / 16 nullable timestamps.
Each group of 16 also has two shared 32-bit fields, a count and a link
to another group with room. Together they cost 0.5 byte per slot, or
32 KiB at 65,536 slots. Removal fills a hole within its group. An
explicit shrink repacks all occupied groups.
The index also covers a limit of `TimeSpan.MaxValue` so a later shrink
can take effect immediately. Removal clears the vacated slot. Arrays
can retain their high-water capacity until clear or disposal. An explicit
maximum reduction can also shrink the index if it has at least 8,192
slots and both the live count and estimated refill fit in one quarter
of the slots. The directory uses a separate threshold of 16,384 slots
and one eighth occupancy, counting pending keys. Compaction can
temporarily hold two arrays. A failed allocation leaves the lower
limit in force. One immutable object holds the fixed limits and bounds.
Changing a limit allocates a replacement for each publication attempt
without allocating per entry. See [ADR 0023](adr/0023-fixed-expiration.md).

The optional prompt scheduler keeps two fixed timestamp bounds. With
striped writers it also keeps one immutable confirmation of the bounds
and limits submitted to the timer. A successful arm can allocate a new
confirmation. Later publications reuse it without allocating a timer
or a confirmation per key.

Standalone expiration passes budget 128 candidates. An inline write
starts with eight and can spend the balance of 128 if the publication
would exceed either limit. Journal replay allows the larger of the
captured count and J/2 for each contributing stripe, clamped to
128–2,048 candidates in total. The policy owner reads each captured
cursor pair at most once for this calculation. Each fixed group holds
up to 16 slots. A stale group consumes one unit. The variable wheel
uses slices of at most 128 visits. Separately, read maintenance without journal writes can repair
up to 16 groups per configured clock, stopping at the first accurate
minimum. This repair allocates no storage and performs no retirement.
Variable expiry spends the budget on wheel nodes. Without a
prompt scheduler, idle expired references can remain until activity,
cleanup, clear or disposal. Lookup freshness is independent of removal.

The variable wheel stores bucket heads and tails as slot numbers.
Each level has separate occupancy and pending-work masks. Links
reside in pages of 128 slots. Removing an item moves the last link
into its slot and repairs the moved item's index and neighbours.
At most one empty page remains available for reuse. The array of
page references can retain its peak capacity until the wheel clears.

Each entry identifies its slot. A stale entry cannot unlink a later
occupant of that slot. Retaining an old entry cannot retain adjacent
entries through the wheel. A due batch belongs to the caller until it
returns the batch, including through nested advances. The wheel
retains at most one cleared batch for reuse.

The [earlier per-insert measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/entry-owned-expiration-20261001/README.md) predate the split between timed and untimed entries.

Memory pressure uses one timer and one concurrent sample, at most `maximumTrimCount` candidates, and no per-tick accumulating work queue. The source callback runs outside locks. Hot/cold policy snapshots visit O(limit) candidates; caller-requested dictionary snapshots visit O(slots) and their copies belong to callers.

A true bulk group consumes one C reservation and one F per owned key. Input/output records, including comparer duplicates before deduplication, are bounded by K ≤ F. Single-key fallback/bulk mutation default to 1,024 records unless K is configured. Prefetch uses at most 1,024 mutation-journal keys while groups are active; token rotation fails closed for old extras without retaining unbounded tombstones.

The request owns a distinct key array, an integer bucket index and a result value array. Only collisions require the extra array of links. The input bound counts repetitions and the array capacity hint is capped at 1,024. A fully owned group reuses request storage. A mixed group records cold positions after the leading cold prefix, then builds its own key index. The atomic hit path rents a temporary entry array and clears it on return. An ambient execution context retains the owner token and keys with only a weak link to the bulk index.

Ordered output fills the value array directly. The first permutation adds a seen bitmap. Extra keys require a duplicate set. Publication records cover the out-of-order suffix, or the whole batch when callbacks need the loader keys. The group keeps exact installed entries separately from the public result snapshot. A fully owned caller waits only for the leader. Each overlapping async key can add at most one shared promise per group, allocated when observed. The result retains its keys, index, comparer and values. It does not retain the loader collection, owner flight or publication records.

`OwnedCache` additionally requires `MaximumActiveValues=A`. Distinct resident aliases, retired-but-leased values and pending/running disposers share A. Each object has one active identity state with separate generation and lease counts. Historical disposal markers use `ConditionalWeakTable`, not strong roots. Scheduler rejection retains the bounded pending state for `CleanUp`/`RetryPendingDisposals`; a stuck disposer retains its slot. Caller lease count/references are outside the cache bound. A forgotten lease deliberately retains its value; no unsafe finaliser guesses when usage ends.

## Timeout and shutdown

Close admission and revoke publication before signalling cancellation outside locks. First-terminal completion chooses waiter results. Bookkeeping may wait for bounded internal coordination, never arbitrary loader/listener/token callback code. Late faults are observed.

Each key stripe counts executions, private reservations and registered
flights across directory epochs. A cancellable wait owns a separate
promise. Adjacent joins with the same token may share one live
registration. Distinct tokens still need a promise and registration each.
An external cancellation source can retain reusable registration storage
after the wait ends.

A backend that ignores cancellation still consumes a permit. So can
unfinished timeout cleanup. Ordinary completion returns capacity as it
commits the result, before dispatching asynchronous continuations. A
waiter can therefore still be receiving its result after admission
capacity becomes available.

Retention verification must cover distinct failures/retries/cancellation, repeated clear/invalidate/create/dispose, ignored cancellation, collected weak entries, saturated transports and paused maintenance. Allocation measurements are not retention measurements. Controlled GC tests isolate JIT roots and inspect exact graphs; endurance also checks time windows, progress, backlog and retired roots. Neither proves all workloads leak-free.
