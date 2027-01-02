# ADR 0021 — Admission work and the lifetime of an entry

Implemented for 0.7.0. Experimental. Retains the ownership rules in
[ADR 0020](0020-latest-state-policy.md). [Diagnostics and controls](../benchmarks/foundation-0.7/diagnostics.md).

## Problem

On the mixed stream a new mapping is commonly read several times before
the policy sees its first write. The policy can account for these reads
with the insertion. On the same stream, Workstation GC spends much of
the elapsed time collecting and promoting entries that survive a short
admission window. A permanent identity is essential to a callback that
can commit a result later. An ordinary lookup needs a consistent local
value and a best-effort access observation.

## Decision

Keep a single adaptive policy and the existing per-key mutation owners.
A policy pass consumes an insertion and any hits already counted for the
incoming window tail together. The sketch still counts saturation and
resets in order. Inline writes keep the small recent-entry buffer.
Beginning a journal batch flushes its outstanding observations.
Weighted writes can share a victim list because only the policy owner
touches it. Each change still settles its own policy decision.
When one window transfer and either choice of victim can settle a weight
excess, compare the two before linking the candidate into probation.
Otherwise run the full transfer procedure with the original random state.
The sketch stores its existing eight adjacent words per block as an
inline array. Seeds, saturation and reset order stay unchanged.

For a size limit above 512, let a full capacity of insertions and enough
accepted hits trigger the next window decision early. Preserve the
original sketch period and the maximum number of transfers per pass.
The [controller](0002-adaptive-policy.md#geometry-and-adaptation) uses
the existing sample counters. The [matched replay](../benchmarks/foundation-0.7/policy.md)
isolates its effect from executor delays and temporary occupancy.

Separate the **mapping's identity** from the **storage that holds it**.
An ordinary entry has a permanent identity. A striped mapping with
atomic strong keys and values can start with a generation. This applies
to an uncontested new put or a private synchronous load, including
fixed expiration and, in 0.9.5, variable expiration. A generation never
wraps. Automatic refresh, prompt variable scheduling, weak references,
ownership callbacks, a coordinated FIFO, bulk loading or an initially
shared flight exclude reuse.
The application selects its own GC. In 0.9.1 Server GC used permanent
identities because recycling under contention cost more than it saved in
collections. In 0.9.2 a [cold stream](../concurrency.md#atomic-resident-and-fixed-write-reads)
can reuse storage until the stripe switches to a journal. In 0.9.5 the
policy owner can return an idle stripe to inline publication after four
consecutive cold batches without a refill. Each batch also requires zero
recorded hits in the current adaptation sample. A cold window alone
can hide a hot set in probation or protected. Changing replay timing
during that mix can [displace useful keys](../benchmarks/runtime-0.9.5/README.md#why-look-beyond-the-window).

### Repeated reads of established keys

When a writer also owns the policy, a handful of reads between puts can
make it update the same protected list and sketch for every lookup.
The [CPU and coverage control](../benchmarks/foundation-0.7/diagnostics.md#cpu-occupancy-and-policy-coverage)
identified this case. A direct-mapped index depended on the hash
distribution. A new index field increased the size of every mapping.

Use the existing observation stamp for both new and established keys.
The first ordinary offer retains its mapping permanently. On replay,
an inline writer may assign the protected mapping a slot in a bounded
FIFO. Only a large size-bounded cache eligible for cold start can open
this window. Reserve 8,192 observation ids above the final recyclable
generation. A stale generation cannot match a slot id. A reader counts
at most 15 hits locally before using the ordinary ring. Replaying that
offer also consumes the accumulated frequency.

One slot is due after four further admissions. Every slot comes due
within 32,768 admissions, the minimum protected budget for activation.
A full FIFO replays the oldest slot on insertion. Withdrawal checks the
exact identity. Cleanup, resizing and order snapshots flush the window.
Once a key stripe uses its journal, stop opening slots and drain the
remaining references in bounded passes. Clear and disposal drop the
entire index with the old policy. The FIFO can delay a recency move
or frequency change. It cannot delay visibility, expiry or hit counters.

### What protects an old reader

1. A directory probe samples the generation before comparing the key.
   An ordinary hit copies readiness and the value with acquire reads and
   validates the generation again. A changed generation forces a retry.
   Reference and primitive payloads use matching-width operations.
2. Any operation taking the entry itself retains that identity. Either
   its compare-exchange succeeds or it probes again. A shared waiter
   and a deferred memory-pressure candidate also retain the entry under
   key ownership. A retained entry never returns to the spare list.
   A timed read retains the identity before checking its deadline.
   The wheel retains every identity in a detached batch before visiting
   the first timer. A nested eviction can otherwise republish storage
   that a later visit in this batch still names.
3. A recent hit compares the generation as part of the counter CAS.
   A late read cannot increment the next mapping's count. An ordinary
   ring offer retains the exact identity first. A lost observation is
   allowed. Applying it to another identity is forbidden.
4. Only a striped policy eviction can recover storage. The victim has
   left the queues and directory. Its publication must have finished
   and no recent slot may still name it. Its initial write has been
   consumed. Other operations capable of appending a further write
   have already retained its identity. The key owner copies the notification
   payload and weight before attempting to reserve the next generation.
5. A successful reservation excludes retention before clearing the key
   and value. The stripe retains at most the smaller of its journal
   capacity and one eighth of its share of the initial count limit,
   rounded down. Tiny caches therefore use permanent identities.
   Reuse resets admission, links, notification and publication
   state, including both applied and published weights. An incoming
   overweight entry can be its own victim. Only after publication and
   notification capture finish can the key owner reclaim that storage.
   A reader can still hold a detached bucket. The next generation
   becomes readable only after the new directory link has been published.
   Clear and disposal discard all spares. No entry crosses a cache epoch.

### Other publication boundaries

- The synchronous load chain uses a separate logical slot per engine.
  A root key can flow directly. Nested calls need a parent link. A
  captured context still detects recursion across tasks and bulk
  siblings without retaining the cache through the slot.
- An eviction listener observes retirement. A same-weight replacement
  can proceed with entry ownership where no removal or lifetime callback
  is due. A changed weight can reuse a live resident only with the key
  and policy owners and a fresh value revision. A writer that cannot
  obtain policy ownership immediately uses physical replacement.
- Large striped drains can exceed the small per-thread listener batch.
  One cleared overflow list can be lent to another operation on that
  cache. It is removed atomically before use and returned only after
  the last callback. Reentry cannot append to a batch being dispatched.
  Size, weight and pressure removals already count every eviction. Sum
  them with saturation at snapshot time and reuse the total for evicted
  weight in unit-weight caches.
- An asynchronous removal listener needs one owner for admission and
  delivery accounting. The worker exchanges a drained queue for the
  producer inbox under both locks. It can settle individual deliveries
  without taking the producer lock. This removes a transfer array that
  could hide accepted work from snapshots and shutdown. The
  [handoff experiment](../benchmarks/foundation-0.7/notifications.md)
  covers contention, overload and the cost of scheduling.
- A live fixed-expiry put with unchanged weight can renew the existing
  mapping under the key and entry locks. Refresh-capable caches keep
  immutable publication snapshots to support rollback. Atomic manual
  values use the existing deadline version as a sequence number. The
  writer closes it with a full fence, publishes the value and timestamps
  and releases the next positive revision. A conflicting read uses the
  entry lock. Large manual structs use physical replacement. The old timer
  follows the renewed deadline. An expired read validates the publication
  before reporting a miss. Removal checks membership, revision and the
  current deadline under key ownership. Task views keep their own value.
- A variable create callback can begin after observing absence. Commit
  checks both the epoch and absence. A dictionary transform also requires
  its missing-key history receipt. A variable update validates both
  revisions and claims policy without waiting. A shorter or unbounded
  deadline updates the schedule immediately or via the journal.
- An automatic refresh still hands work to the thread pool. A reload
  flight holds its loader and previous value directly. This keeps the
  same ownership and cancellation boundaries with fewer closures.

## Verification

The directory tests pause a comparison across eviction and reuse, cover
identity retention and generation exhaustion, and exercise collision,
growth and clear. Policy tests compare grouped and sequential observations,
including resets. The protected-read suite covers saturation, stale
generations, slot withdrawal, wraparound, administrative boundaries
and same-key replacement. The expiry tests change a duration or replace the
mapping inside a callback. Striped ownership tests race a selected victim
against reweighing. The retention and listener tests check old payloads
and exact delivery. See the [evidence record](../benchmarks/foundation-0.7/README.md)
for the measurements and remaining qualification.
