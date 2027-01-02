# Concurrency and ownership

The shared engine backs four personalities. Physical file boundaries do not create independent owners; the authoritative map, flight/publication rights and policy metadata have separate contracts. Race tests are evidence, not a formal proof or a substitute for CLR publication reasoning.

## Authority and states

The entry directory owns membership. A permanent mapping has reference identity. A recyclable mapping also has a generation. Clear advances the epoch. Value and deadline revisions fence operations that captured older data on an otherwise current entry. Completion checks disposal, epoch, the exact mapping and its flight under key ownership. Conditional removal splices that identity out by its stored hash. No second key lookup can remove a successor. Policy deques, expiration indexes and buffered events are derived metadata.

[ADR 0019](adr/0019-independent-key-writes.md) and
[ADR 0020](adr/0020-latest-state-policy.md) define two ownership rules.

- Eligible strong caches use 16 to 64 independent key stripes. Expiry,
  refresh, weights, listeners, load timeouts and custom time
  providers are included. A journal slot names an entry and the policy owner
  applies that entry's latest state.
  Each stripe owns its buckets, loads and mutation history from the first
  operation. Its publication path may offer a change to the policy without
  waiting. Each stripe that encounters a busy policy starts a bounded
  journal. Capacity, frequency history and admission are global.
- The coordinated configuration uses the engine gate for both key and
  policy ownership. It carries the extra invariants of real bulk groups,
  weak references, prompt variable expiration and ownership callbacks.
  In both configurations the engine gate is the policy monitor.

A bucket points to the first entry. Each entry links to the next. A writer
replaces a mapping in place, advances its stripe's unlink counter and
clears the old link before any reuse. A reader that needs the suffix
samples the counter and reloads the head. It retries a miss if the counter
or directory changed. A hit still has to pass normal identity validation.

When a put or load misses optimistically, the key owner searches
again from the current bucket head before installing a mapping.
A concurrent insertion can have prepended a comparer-equal key
without changing the unlink counter. The stripe or coordinated gate
excludes changes to the chain and reuse of a resident entry during
this second search. Readers can still retain that same identity.

For an eligible fresh key, the builder configuration permits a shorter
publication path. A synchronous installer still reserves a discoverable
mapping under its stripe. It runs the loader and expiry callback outside
the stripe, with logical recursion detection. Completion makes a new
decision under that key. A waiter, an invalidated identity, a busy owner
or a journal without room for rollback uses normal coordination. A
variable put also checks the epoch and absence after its create callback.
An eviction listener uses the same delivery scope on either route.
Releasing the key and doing any policy work precede callback delivery.

Growth holds all writers. It exposes a second table and moves each chain
tail first. Before shortening any link, the grower makes its old suffix
reachable in the new table. A reader checks both tables before accepting
a collision miss during transfer. It never waits for the grower. Clear
publishes an empty array and severs the detached links. See
[ADR 0022](adr/0022-directory-and-read-replay.md).

Admission, expiry detachment, readmission, removal and clear update each owner’s ready count. Sampling the per-owner counters can overlap map mutations. It says nothing about current time or weak referent liveness. For strong untimed atomic values, a dictionary copy freezes membership under exclusive ownership and acquires each value independently. Concurrent entry-only replacements can appear at different points in that copy.

For fixed TTL and TTI the dictionary can prove that every mapping is fresh at
one precise clock sample. This requires the system clock, strong keys and
values, equal physical and resident counts and no active flight. Even a
published refresh might still roll back its timestamps before retirement.
Custom clocks, variable expiry, weak references and uncertain membership
keep the individual checks.

The engine gate protects a lower bound for each of write and access time.
Both start at the expiration clock origin, before the first publication.
Later publications and forward-only touches cannot move either minimum
earlier. Removals can make the bounds conservative. Count checks both
bounds against the current durations on every call. If either deadline
might have passed, it scans the map under the gate, counts fresh values
and rebuilds both bounds. The scan includes retained expired entries
when computing minima and caps both at the time sample. This handles
later duration changes and concurrent access touches. The latter can
advance outside the gate, so the scan reads the timestamp atomically.
Neither the timer wheel nor the optional coarse clock supplies this proof.

```mermaid
stateDiagram-v2
    [*] --> Pending: install and reserve
    Pending --> Pending: join or help start once
    Pending --> Ready: current owner publishes
    Pending --> Retired: failure or replacement
    Ready --> Ready: eligible replacement advances revision
    Ready --> Refreshing: retain old snapshot
    Refreshing --> Ready: success or still-fresh failure
    Refreshing --> ExpiredRefreshing: hide value and detach policy
    ExpiredRefreshing --> Ready: exact refresh owner readmits
    ExpiredRefreshing --> Retired: failure or invalidation
    Ready --> Retired: expiry, eviction or mutation
    Refreshing --> Retired: eviction or mutation
    Retired --> Dead: work, cancellation and finalisation finish
```

Pending cold loads consume no resident weight. Initial publication sets the value, any time and weight metadata, and the task view when applicable. The writer releases `IsReady`, then clears the pending state by compare-and-exchange. A task reader can already have installed a per-key task during a bulk fill. Only the outgoing state can be cleared. A refresh temporarily carries the resident task while it owns this field. A cold group flight never carries a resident task. A directly ready entry is fully initialised before directory publication. Independent writers must also observe the end of `PublicationPending`.

A `TryGetTask` lookup reads the mapping once. If it sees an unready entry, it acquire-reads the pending flight. A live asynchronous flight supplies the pending task for this key. Seeing the cleared reference instead acquires the earlier ready publication. This closes the gap between the two states, including when one bulk owner is publishing several unrelated values. Removal and clear still fence later lookups through the authoritative map.

Weak-key entries store a weak handle and a stable identity hash in the same directory. A lookup compares a live target with the caller's key by reference. Exact removal relies on the entry and its stored hash even after collection. The separate prefetch journal supports raw lookups against weak wrappers. A dead wrapper still equals itself and no other wrapper. Weak-value ready entries discard completed tasks that would root their values.

## Lock order and shared fields

| State                                                     | Owner/publication contract                                                                                                                                  |
| --------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Map mutation, epoch, flight installation and reservations | Key owner for membership and registration. Exclusive ownership for a new epoch. Detached work stays registered.                                             |
| Entry value/task/revisions/retirement                     | Entry monitor for mutable snapshots. Stable replacements release it before recording an access. Initial publication uses release stores.                    |
| Start and backend terminal claim                          | Key ownership protects private starts and promotion. Shared flights have a once-only start claim.                                                           |
| Bulk promise completion                                   | The group lock chooses one result. Delivery runs outside both the engine and group locks.                                                                   |
| Policy/deques/sketch/write buffer                         | Policy monitor for replay and victim selection. Stripe producers publish tails. Coordinated writers share the policy monitor.                               |
| Wheel and normalised time                                 | Engine gate, at most 128 node visits per pass.                                                                                                              |
| Expiration indexes                                        | Policy gate owns fixed clock slots and variable wheel links. Due work validates the exact mapping under the key and entry.                                  |
| Expiration timer arm/dispose                              | Fixed edits use a copy of the roots. The alarm lock never spans timer I/O. Variable expiry takes the timer gate then the policy gate.                       |
| Timer running/re-arm                                      | Interlocked/Volatile ownership flags, one cache timer.                                                                                                      |
| Runtime TTL, TTI and refresh durations                    | Compare/exchange publishes one immutable set of durations and derived read bounds. A setter needs no cache or key lock.                                     |
| Variable read expiry                                      | Callback outside locks. Recheck revision and coverage before committing.                                                                                    |
| Owned values                                              | Engine → entry → ownership gate. Never ownership → engine while nested.                                                                                     |
| Notifications                                             | Producers take only the inbox under cache coordination. Batch exchange, snapshots, rejection and shutdown take delivery → inbox. Handlers run outside both. |
| Loader chain                                              | AsyncLocal for every loader, restored in finally.                                                                                                           |
| Statistics                                                | Bounded striped counters and weak snapshots. Exact reservations take exclusive access. Running gauges sum stripe counts.                                    |

Exclusive operations lock the engine gate and then each stripe in index
order. Release in reverse order. Eviction requires the policy monitor,
the victim's stripe and then its entry. A writer that already owns one
key can try policy once without waiting. Only the winner can lock another
stripe. A losing writer publishes to its journal and releases the key
before any blocking wait, growth or scheduling. A producer can notice a
new journal grant while another thread still owns the policy gate. An
unlocked sample of the two cursors can only trigger a retry. The producer
must reacquire the stripe and verify capacity and disposal before use.
Entry-only readers and
stable replacement writers release their monitor before requesting
coordination. Global operations include growth, dictionary snapshots,
memory pressure inspection and trim, exact reservation queries, clear
and shutdown. A resize of the policy maximum can drain pending changes
and retire individual victims without taking every stripe.

User loaders, weighers, expiry/listener/disposal callbacks and cancellation callbacks execute outside internal locks. Comparers and timestamp providers are explicitly required to be fast, stable and non-reentrant.

[Fixed expiration](adr/0023-fixed-expiration.md) keeps separate lower
bounds on write and access timestamps over a shared set of entries.
Journal replay samples the clocks independently. A late write or a
refresh rollback can lower a bound. A renewal or touch can leave a bound
early. A read drain with no journal writes can repair the oldest bounds
from the timestamps under the policy gate alone. Expiration checks
the current mapping and both recorded times under key and entry
ownership before retirement. A writer helping with expiration only
tries to acquire another key and entry. If either is busy the candidate
stays indexed for another pass. A fixed sweep visits the older child
first, then continues into other due subtrees even when one group is
busy. Moving an entry within its own group on removal preserves that
traversal. On a striped eviction, the policy owner frees or transfers
the timer slot at selection. Directory retirement still verifies the
exact victim under its stripe before the entry can become a spare.

With prompt fixed expiry, a striped writer records the mapping in the
index or journal before checking the alarm. An earlier write or access
lowers the corresponding alarm bound under its short lock. A later
publication can reuse a confirmed alarm. Edits can reuse it when both
new limits are at least as long as the submitted limits. The actual
timer callback always checks current deadlines. Cleanup and clear take the
policy gate then the alarm lock. They invalidate that confirmation with
a full fence before checking journal tails. Either they see the pending
record and keep the conservative bounds, or its producer sees the
invalidation or a newer confirmation. Only a settled index can replace
both bounds. A duration edit uses the bounds directly.

An uncovered flight submits its own timer change to observe failure
before completing. An ordinary writer can leave a request with the
current owner. The last owner reconciles overlapping submissions and
changed bounds or limits. Duplicate requests share a successful arm
and get one retry on failure. No timer call holds a key, the policy
gate or the alarm lock. See [ADR 0023](adr/0023-fixed-expiration.md).

A variable deadline owns an indexed wheel slot. Advance and due processing
run under the policy gate. Moving the last scheduled item into a vacated
slot updates its owner's index. A retired identity cannot cancel a later
occupant. If a writer has detached a due wheel visit but cannot acquire
the owners, it schedules that visit at the current tick with its original
bound. Clear and disposal tear down the directory, both fixed indexes,
any wheel links and pending continuations. A cleanup pass visits up to
128 candidates. An inline publication starts with eight and can spend
the rest if it needs room. During a captured write batch, either index
can visit up to 2,048 candidates. Only journals with captured work
contribute to that budget. Teardown can visit every entry.

The policy owner installs each variable wheel visit under the entry
monitor. On a single immediate eviction it can give the victim's wheel
slot to an unscheduled admission with a future deadline in the same
idle bucket. This retires the old identity and leaves all neighboring
links intact. A queued or partially visited bucket uses normal unlink
and scheduling to preserve the boundary of the pending visit.

A striped edit can reuse a visit that falls on or before the new
deadline. A deadline before that visit needs the key owner and journal.
After two edits, bringing a scheduled visit forward can reserve a check
halfway to the new deadline. Further reductions can share that check.
Lookup and policy queries always use the exact duration.

An early visit rechecks the live entry under its monitor and schedules
the exact remaining lifetime. Only a later edit can add another early
check. Removal still revalidates under the key and entry locks. Prompt
variable scheduling keeps exact visits and coordinated updates.

For strong, striped variable expiry without automatic refresh, readers and
unconditional writes can sample an atomic value and its deadline before
calling user code. A writer under the entry monitor closes the positive
deadline revision, releases each changed field, then releases the new
revision. A reader acquires the revision, value, publication, timestamp and
duration, samples time and verifies the revision again. Seeing a new field
also exposes the closed or newer revision. Conflicts resolve the current
mapping under key ownership. A same-weight explicit replacement can keep
the live entry while moving its visit. A flight, a pending publication
or a selected victim rules out that shortcut. Callbacks run outside
both locks. Their results must still match the observed revision and a
live entry at commit, even when two edits share a clock tick. Rollback
also advances the revision.

One terminal record supports synchronous monitor waits and a lazy shared Task created with `RunContinuationsAsynchronously`. Public ValueTasks are per-call containers. The synchronous path never blocks on an arbitrary user task. No lock contains await, `.Wait()` or `.Result`.

## Atomic resident and fixed-write reads

Clock configuration selects the entry layout at construction. Fixed
expiry needs the publication, access and index state. Variable expiry
adds duration and wheel state, sharing the fixed index slot and access
timestamp fields. Automatic refresh adds failure backoff. Timed weak
entries use this extended layout too.
Explicit refresh alone cannot enable automatic backoff. A rollback
restores the clocks present on that entry and advances its revision.

Untimed, strong, unowned entries support an atomic read for references, CLR primitives and enums. Each writer uses the matching release store. The generic code checks the type before selecting an integer operation of the same width, preserving signed and floating-point bit patterns. Other mutable structs require the entry monitor. A completed successful shared task carries its own value. Readers can acquire that task directly on the atomic path. Writers clear the task before publishing a replacement value, and task creation takes the entry monitor. Quiet lookups omit policy and statistics effects. Untimed resident reads need no timestamp.

[ADR 0021](adr/0021-admission-and-entry-lifetime.md) permits storage reuse after a striped eviction for selected size- and weight-bounded mappings. An atomic untimed reader samples the generation before comparing keys, copies the value and validates the generation. A reader of a reusable fixed-expiry entry retains its identity before even checking the deadline. A reader retaining the mapping itself fixes its identity permanently or retries. Only one of retention and reservation for reuse can win. A delayed recent hit must match the same generation in the observation CAS. A ring offer retains the identity first. The stripe clears payloads before storing a spare. A negative generation stays invisible until the next directory insertion publishes a new positive generation. A detached bucket can therefore never expose a partially initialized mapping.

On Server GC an eligible stripe can reuse entries only while it
commits policy changes inline. After a full eviction interval with no
observed window hits, a writer can rent a spare. The policy owner
also considers this signal when deciding whether to resume inline
writes. A stale observation cannot bypass generation or ownership checks.
Keep up to eight spares per stripe within the existing aggregate budget
of one eighth of the configured capacity. Switching to a journal drops
the stripe's spares and suspends recycling. An idle stripe can resume
inline writes after replay as described below. Workstation GC keeps
its original budget and can also reuse entries during journal replay.

For variable expiration, capacity eviction retires the timer under
the policy gate before trying to reserve another generation under the
stripe. A detached batch can outlive a nested eviction. Before
processing any of it, the wheel owner makes every entry in that batch
permanent. The same gate excludes recycling during this step. Directory
reads already retain the exact identity before reading a timed value.
A retired timer can rejoin the wheel only after an identity check or
as part of a new generation.

Fixed expiry on strong unowned entries supports lock-free hits for write deadlines and, on 64-bit processes, access deadlines. A reader must validate one publication after acquiring both its value and its deadlines.

- Refresh-capable caches use `TimedEntry.PublishedWrite`. Initial atomic values use a null marker. Larger structs start with an immutable snapshot. Renewal, refresh and rollback first install an `Updating` snapshot with a full fence. Each completed update publishes a fresh snapshot, even on rollback. Readers compare the reference again and check retirement.
- Manual fixed expiry uses `DeadlineVersion`. Zero denotes an unpublished or retired entry. The initial positive version follows the ready release. For atomic values a writer closes the version with `Interlocked.Exchange`, writes the value and both timestamps, then releases the next positive publication revision. A renewal at the revision limit replaces the entry. Large structs use physical replacement. Readers require the same positive version before and after reading the fields.

The reader observes the publication, durations and timestamps, then samples time and validates the publication. A fast reader checks the duration reference again before a TTI touch or a confirmed miss. Exact lookups and dictionary snapshots acquire the reference on both sides of the clock sample and retry on a change. A fixed expiration claim closes the positive deadline version before rechecking the limits and any concurrent touch. It resamples time if the duration changed. An extension that wins this check restores the version. Once the claim commits, even snapshot readers must reject the mapping until it retires. A current refresh can instead detach without closing the publication. The precise time check is conservative. A 2^-20 guard band sends near-deadline reads to an exact expiration check. A validated expiration can establish a miss without an active refresh. Removal separately checks current membership, revision and expiration under the key owner. Task lookups and conflicting reads use the locked path. An access touch uses CAS from the observed timestamp and stops retrying when the publication changes. Weak and owned modes retain their coordinated freshness paths.

When automatic refresh is configured without TTI, the effective write bound is the earlier of the configured refresh and hard expiry thresholds. A runtime edit publishes this bound together with the exact durations. Crossing the bound, seeing an update in progress or observing a recorded refresh failure returns to the locked decision, including backoff accounting and exact hard expiration. Automatic refresh combined with TTI uses the coordinated path.

With `.EnableCoarseExpirationChecks()`, only the eligible fixed-TTL path without TTI replaces that precise sample with a volatile read of a shared timestamp. The bound/publication/retirement protocol is unchanged, but the cached timestamp can be arbitrarily old: successful reads can detect TTL expiration late. A cached time predating a recent write is a negative age, not expiration. Exact fallback, task lookup, policy/quiet views, write and refresh publication, load timeout, and the wheel/scheduler still use the engine's precise provider. TTI and TTL+TTI never consult the ticker, so ADR-0016's coalescing bound is unchanged. The opt-in builder accepts only `TimeProvider.System`; the ticker shares its Stopwatch timestamp domain. See [ADR-0017](adr/0017-coarse-ttl-checks.md).

Access advancement compares the sign of unchecked raw timestamp delta before conversion: a negative sub-tick delta rounded to zero must not move time backwards. Locked and lock-free touches both publish by forward-only CAS. System timing uses BCL Stopwatch conversion; custom TimeProvider semantics remain respected.

The validated lock-free fixed-TTI path may skip that CAS when its sampled raw access age is at most `min(accessBound >> 20, TimestampFrequency / 1000)` (integer division). The duration-dependent part comes from the same acquired bound used for freshness; the one-millisecond cap is computed once from the stable provider frequency. This coalescing threshold is distinct from the freshness guard band: the latter still sends near-deadline reads to exact elapsed-time checks. Coalescing deliberately permits early TTI expiry and policy-age error up to the threshold, never more than one millisecond. An error from an older duration can outlive a runtime duration change until a real touch or replacement, so shrinking the duration does not retrospectively shrink that error. See [ADR-0016](adr/0016-bounded-tti-access-coalescing.md).

Publication, retirement and `Updating` checks still precede any coalescing decision. A skipped touch changes no publication or policy-event ordering. A real touch keeps the existing forward-only CAS and publication revalidation; concurrent progress may cause it to record a more recent timestamp than coalescing strictly requires. All locked paths, including task lookup and `Updating`/near-deadline fallback, retain exact touches. Access reads on 32-bit processes remain locked, as do weak/owned/automatic-refresh configurations; variable expiration retains its own callback protocol. No coalescing field is added to entries and no extra entry lock is acquired.

## Replacement, conditional mutation and rollback

Stable replacement requires strong references and no flight. An untimed weight change also requires striped ownership and an immediate policy claim under the key. A selected victim, a busy policy or an oversized value takes physical replacement. Update the value, revision and task view under entry ownership. Old recency events still describe continuous residency. Dictionary, pressure and rollback operations must validate the value revision.

An independent writer can renew a fixed TTL or TTI under the entry monitor
when the value has an atomic representation or a publication snapshot.
It needs a live mapping, unchanged weight, the system clock and no removal
listener, expiration scheduler, automatic refresh or active transform.
The directory probe retains the matching identity. A miss or conflict
retries under the key before any structural change. The writer rechecks
the epoch, publication, flight, eviction and expiry under the entry
monitor. A committed expiration claim stays closed even after an extension.
The new revision or snapshot publishes the value and timestamps together.
Earlier index times remain lower bounds. Maintenance takes the key and
rechecks the current clocks under the same entry monitor.

A variable Put can renew under the entry monitor alone when the previous
schedule covers the new deadline. It takes the expiry callback outside
locks and revalidates the epoch, publication, deadline revision, readiness,
flight, retirement, eviction, weight and time. Replacement clears the
materialized task and queues a replacement notification. Read callbacks
check the observed timestamp and deadline revision. A live refresh forces
deadline edits through the key owner until the refresh commits or fails.
See [ADR 0024](adr/0024-weighted-admission-and-renewal.md).

For untimed mappings, entry-only replacement requires equal weight, no removal listener or owned callback and construction-time absence of bulk capability. Striped caches may have an eviction listener. Inside the entry monitor, recheck disposal, epoch, readiness, retirement, detachment, publication, flight and weight. Every structural removal of an independently writable entry marks it retired under this same monitor, including Clear. That handoff proves membership without a repeat lookup. Mark a same-key dictionary transform as mutated, publish the value, then record counters and recency after unlocking. A bulk-capable cache always coordinates mutations with the prefetch journal even if no group is active.

`PublicationPending` is set before mapping/value visibility and cleared only after policy and expiration bookkeeping succeeds. Failure leaves it set so later replacement performs physical repair. Conditional compare/update/remove holds the same entry ownership from final version/freshness validation through commit/retirement. Equality/weight/expiry callbacks are outside locks.

A transform that observes absence lazily creates or shares a marker on the
key's stripe. Successful detach or explicit mutation clears that marker.
This includes failures, natural eviction, exceptional refresh detach and
invalidation of an absent key. The callback can commit only if the marker
is unchanged and the key is still absent. Capture follows the snapshot's
own stale cleanup. Other keys on the stripe can cause a retry. Clear and
shutdown fence all stripes. A separate logical-chain marker detects a
callback mutating its own key. See [ADR 0012](adr/0012-notification-and-map-contracts.md).

A variable create duration depends on the proposed value. Its callback can start on an optimistic miss without a history marker. Commit checks the epoch and absence under key ownership. A competing publication forces a new snapshot.

Delayed expired or collected read cleanup captures `PublicationRevision`, then rechecks identity, revision and _current_ freshness or collection under the key owner. Removal owns the entry through retirement. Duration extension can invalidate cleanup without a revision change. The old read may still return a miss but cannot remove a newer or fresh version.

Refresh rollback advances publication and deadline revisions and creates a fresh snapshot while restoring old data and deadlines. Cold bulk rollback only retires an owned mapping still attached to the failing flight or still at its initial publication (ready at revision one). A later replacement of the same physical entry is safe. If a surviving ready value would otherwise expose a failed cold task, exceptional rollback installs a successful task for that value.

## Flight finalisation and shutdown

Limits are optional. `int.MaxValue` represents an unconfigured integer ceiling. Each shared reservation owns a slot in its key owner's packed registry until finalisation. With independent keys and finite limits, one atomic claim against `min(C, F)` reserves one execution and one pending key. The coordinated bulk path checks the two limits independently. Removal can move the last slot and update its index. All identity checks use the flight itself. The registry stores the installed mapping beside its flight, or the mappings for each owned bulk ordinal. A suspended backend need not retain the directory through that slot. A joiner may win the one start claim if the installer is paused. Only that winner runs the loader, always outside locks.

An eligible single-key installer can keep a synchronous load or the
synchronous part of an async load private. A cache that also supports
bulk loading can do this for a single key. A load timeout or an eviction
waiting to be delivered before the loader starts requires a shared flight.
An asynchronous removal notification only enters the bounded inbox.
For async caches with synchronous eviction delivery, the coordinated
path reserves a shared flight up front. Independent writers can defer
that allocation until a task observer or refresh joins.
The key owner protects these transitions.

1. Install the exact placeholder, claim the start and charge the
   reservation and execution together. Invoke the factory outside all locks.
2. A join transfers the reservation and running permit to an already-started
   shared flight on the same entry. The installer still observes that
   flight after removal or clear. This transition cannot open capacity
   or let a helper run the loader again.
3. A private success can publish only with its running marker, the
   current epoch, a live entry and an open engine. Set publication
   pending, initialise the value, release the ready flag, finish the
   policy write and release the pending flag. Entry-only replacements
   cannot pass the pending check before this commit. A striped installer
   without waiters or pending delivery can finish once the journal and any
   confirmed alarm cover the publication. If the alarm needs submission, keep the permit
   and pin the live identity until the call returns outside the locks.
   Failure reclaims only the same entry, epoch and publication revision.
   Use the original hash to release the permit even if admission rejected
   and recycled the entry. A coordinated load retains its permit through
   any pending FIFO handoff. Loader errors, supersession and joins use
   the shared terminal path.
4. Detached reservations still count. Disposal terminates shared
   promises. A private load promoted after that snapshot observes
   closure itself. Only the last retirement after cancellation may
   dispose the shutdown source.

An async installer that suspends promotes its placeholder before
registering the backend observer. The observer holds a weak engine
reference. It clears the flight and task before offering itself back to
the stripe. An inline completion can use a single `ValueTask`. The async
invocation boundary restores the caller's execution context even if a
weigher, expiry callback, clock or synchronous eviction listener mutates it.

A reader that acquired a shared pending flight can join without taking
the stripe after checking the start claim, backend ownership, retirement,
epoch and logical recursion. A private prefix, a possible recursive wait
or an unclaimed start still needs key ownership. Joining never charges
a second permit.

Clear advances the epoch, drops queued writes and resets policy ownership
under exclusive ownership. One release store publishes an empty directory for
every configuration. No lookup starting after this exchange can acquire
a binding from the detached table. A lookup that captured the old table
earlier can still finish against it. Removing keys one at a time would let
two sequential reads observe a miss followed by a pre-clear hit on another
key. No single ordering of Clear can explain both observations.

The old buckets themselves supply the retirement traversal. A single
dictionary mutation invalidates prior snapshots. Strong untimed residents
with no flights, listeners or ownership callbacks permit an aggregate
removal count. Entry-only writers still need a handoff under each old
entry monitor. A writer which validated the old epoch must finish there
or fail revalidation. Other configurations retire timers, revoke refresh
rights and deliver individual removals for the detached entries. No
per-key search in the new table is required. Clear resets expiry state
without returning outstanding load permits. Disposal closes admission and
publication before cancellation and bookkeeping outside the locks.

The backend claim selects the owner of publication and failure cleanup.
That owner can still fail after publication. Shutdown can select disposal
while a backend is blocked in finalisation. Once a result wins, any caller
helping with notification uses that exact result.

Timeout retains the registry until `UnderlyingCompleted`, `CancellationCleanupCompleted` and `TimeoutFinalizationCompleted` all hold and promises are terminal. The running gauge can decrease earlier. The timeout owner marks finalisation incomplete under engine coordination, performs timer cleanup/signalling, then retries retirement. Cancellation cleanup cannot impersonate timeout finalisation, including synchronous flights without linked CTS.

With a deadline, retirement claims timer and token resources once.
Cleanup runs outside the engine gate while retaining the reservation.
Without a deadline the flight borrows the shutdown token. The ordinary
single-key path commits the outcome and returns admission capacity
under key ownership. A continuation starting another load can use
that capacity. Final disposal of the shutdown source runs outside locks.

The flight monitor protects the result, synchronous waiters and an
initial list of cancellable waits. When a join cannot take that monitor
immediately, it can open up to 16 groups for subsequent joins. Several
threads can share one cancellation source, and one thread can use many
sources. Each group has its own monitor and list. A thread picks a group
only when joining. The callback always uses the monitor where it
registered. A contended join installs the table and its group with
compare-and-exchange, independently of the flight monitor. A flight can
finish while either object is being allocated.

The join publishes its group before checking the result under that
group's monitor. Commit publishes the result and issues a memory
barrier before delivery scans the table. Both publications use the
[full fences provided by .NET](https://github.com/dotnet/runtime/blob/main/docs/design/specs/Memory-model.md).
If a join still sees an open flight, delivery must see the group and wait
for its registration. A join that loses this race can only replay the
chosen result, even if it acquired a reference to a detached table.

Under its monitor a caller can cancel a linked wait only if it observes
the flight still open. Equal tokens can share a task within a list if
the outstanding registration can be unregistered. A reset source can
otherwise reuse a token across request lifetimes. Search at most 16
registrations per list. After an unsuccessful search of 16 registrations,
check only the head of that list. Inline cancellation can unlink any waiter.
The registering thread signals it after leaving the monitor.

When one thread repeatedly joins the same flight with the initial
waiter's token, several groups can be updating one cancellation source.
In this case a matching waiter in that group lets the caller serialize
unregister and register on the private table, inside the group lock.
The per-thread hint stores only the table's identity hash. A collision
can change contention but never authorizes task reuse. The source's
own hash code is never called. Cancellation and delivery take no table
lock, and a registering thread releases both locks before signaling.

Committing publishes one result or error and wakes synchronous waiters
under the flight monitor. A late task view replays that result. Delivery
takes each group monitor briefly to finish synchronising with any join or
cancellation that saw an open flight. It signals tasks outside all key,
flight and group locks. Even asynchronous continuations can block the
producer in `SynchronizationContext.Post`. Lists stay reachable through
the last signal so a shutdown snapshot can finish delivery.

A shared load checks for buffered work before committing. It first
requests maintenance, arms the deferred-write timer or uses the
reliable fallback outside both locks. A strong async task view can
still join the flight and shutdown can find it during this handoff.

After ready publication a value reader sees the resident value immediately.
A task view still waits for synchronous eviction callbacks. A shared
publisher leaves its source in the task slot. A private publisher stores
its eviction scope there before releasing the ready flag and holds the
permit until delivery. Its first task reader or refresh takes the key and
entry locks and transfers that reservation to a shared promise.

After the callbacks return, the publisher replaces its own marker with
the observed task or clears it if there was no observer. A replacement
or refresh can take the slot first. The publisher detaches the marker
before reusing the scope and delivers the promise outside both locks.
A bulk owner cannot serve as a sibling's task.

Timer-disposal errors are observed secondary faults, counted through `MaintenanceFaults` when enabled without changing selected outcomes or valid publication. Capture loader token before arming: a custom timer may fire synchronously. Detach active timers during shutdown and dispose outside the gate. No promise registry may disappear before a potentially blocking custom timer cleanup, and disposal never waits for arbitrary backend/token/listener work.

## Bulk, listeners and owned values

Bulk installs keys/C/F together and associates existing owners with groups without historical key roots. Copy/validate output outside locks, then fence each key. Prefetch checks epoch/journal token/start sequence and same-key mutation; the bounded 1,024-key journal rotates on overflow and uses weak wrappers where required. Requested results do not depend on prefetch journal capacity.

Each cache owns an `AsyncLocal` slot. A root load stores its key directly. A nested load on that cache links to the previous value. Independent slots flow together through the logical context, including across tasks. A captured context can retain the slot and keys without rooting the engine or comparer through the slot.

The bulk flight owns the group and its comparer-distinct key index. An ambient loader node keeps the sibling key snapshot and a weak reference to the index. Each nested batch checks for overlap with its ancestors using the cache comparer. With well-distributed hashes, the cost for each active ancestor group is linear in the smaller set. If the index has been collected, a captured context can still check the saved siblings against the incoming index. A single-key request can fall back to comparing each sibling using the live owner. Restoring the prior chain in `finally` keeps nested scopes independent.

The request index assigns each distinct key a caller-order ordinal. Ordered loader output goes straight into the result array. A permutation adds a seen bitmap. The first deviation in publication order starts a suffix list, and prefetch extras get their own duplicate check. A weigher or variable expiry needs the actual loader keys, so it records the full sequence. Validate all output before callbacks. Apply callbacks and publish in loader order. Results retain caller order. Loader input and result views do not expose writable arrays.

A fully owned request waits on its leader. Overlaps create per-key promises on demand under the group gate. Waiter cancellation only detaches the caller's waits. The suspended aggregate holds its request and waits independently of the engine. The individual fallback still needs the engine to start the next key.

An async group resolves each key to an immutable ordinal outside the
group lock. The first terminal decision under that lock freezes the
promise table and selects either prepared values or one error. Deliver
the error, cancellation or corresponding value to every sibling
before signalling the owner. A caller observing a placeholder can finish
its comparison after the decision. It receives the existing promise,
a task for the prepared ordinal, or the owner's failure. A separate
late-task table preserves identity without changing the frozen table.
The group lock never covers delivery, comparers or engine operations.

Eviction events belong to their synchronous operation. Capture the exact value version under coordination and dispatch outside all locks before normal result completion. Other operations cannot steal callbacks. A slow listener does not delay another thread's shutdown. Nested callbacks own separate scopes. Scopes never cross an await and clear thread roots in a `finally` block.

A removal producer enqueues an immutable payload under the inbox lock. The first producer marks the drain scheduled before releasing that lock. The built-in scheduler only posts an unsafe ThreadPool item. A separate ThreadPool hop keeps injected schedulers that can run inline outside engine locks. If scheduling fails, count and drop outstanding work, then allow a subsequent enqueue to schedule again.

The single worker swaps an empty batch for the pending queue while holding delivery then inbox. Between swaps it needs only the delivery lock to settle the last handler, claim the next item and mark it running. A snapshot under both locks includes every accepted event, even if scheduling is in progress. Disposal closes admission and counts both queues without waiting for the active callback. Observable Metrics callbacks run during collection.

Owned mode atomically acquires generation plus operation lease under its ownership gate, releases it before engine/weigher work, and retires with trusted reference bookkeeping only. Lease disposal exchanges one complete registration atomically. Disposer requested/scheduled/completed states remain distinct; rejection preserves bounded pending work, retry never duplicates scheduled work. Owned lookup uses engine coordination to protect acquire/remove; ordinary raw-value hits do not inherit that cost.

## Read/write maintenance

Each entry supplies its first policy node. A detached refresh can require
a fresh node on readmission. Processing an old victim requires both the
current entry and the exact node it still owns.

### Independent key writers

The stripe count and journal capacity are fixed at construction. A cache
allocates independent key locks on first use. Initialisation holds the
directory monitor and publishes every owner and growth budget together.
An idle policy owner cannot block this step. An exclusive operation on
an empty directory takes the same monitor. If a clock re-enters and
starts the writers, each enclosing exclusive operation acquires the new
locks before publication. Later key operations bypass the directory
monitor. Statistics allocate their counter array on the first nonzero
increment. Reading an empty snapshot leaves it unallocated. The array
is installed once under a lock. A writer seeing null rechecks under the
same lock. Otherwise it uses the array reference directly for the atomic
update. This relies on the [.NET object assignment guarantee](https://github.com/dotnet/runtime/blob/v8.0.0/docs/design/specs/Memory-model.md#object-assignment)
and orders no access to unrelated fields. Snapshot readers still use
acquire reads.

A strong untimed lookup can install or join a pending load even when the
journal is full. Its placeholder consumes a directory slot and a loader
reservation. Publication acquires journal space before the value becomes
visible. The same split applies to eligible synchronous loads on a
timed cache if the stripe proves there is no mapping with that hash.
A lookup that can remove a stale mapping still reserves a slot.

For an eligible put, a free key lock and an empty journal answer
different questions. An absent hash under the key lock needs only
one publication slot. If earlier changes are buffered the insertion
queues behind them. An ambiguous hash, a transform or insufficient
room sends the put through ordinary arbitration. A replacement can
need two slots even if the value eventually stays in place.

No reservation for policy space crosses the loader call. A waiter
can promote the placeholder, a Clear can change the epoch and an
unrelated writer can put the stripe into buffered mode. Publication
takes the key again and checks the exact identity, state and epoch.
An eligible private success reserves room for both admission and
rollback. Delivery and timer obligations still follow the configured
route. No caller can opt out of synchronization.

Each key stripe has one producer at a time. Inline changes and journal
replay share the same admission code. After retiring a batch's victims,
the policy owner checks for new writes on cold streams eligible for
Server GC reuse. A qualifying batch ends with a cold window, no recorded
hits in the current adaptation sample and no apparent journal backlog.
After four consecutive qualifying batches the owner tries each buffered
stripe without waiting. Only an exact match of head and tail under both
locks permits inline writes again. A captured prefix still counts
as outstanding until replay advances the head. A busy stripe stays
buffered. The next burst can reuse the allocated ring.

Publication and removal of one identity are ordered on its stripe.
The consumer reads the monotonic retirement bit. A delayed publish of a retired identity either
removes its node or does nothing. A selected victim is looked up by exact
entry under its own key lock. Replacement under the same key cannot be
retired in its place.

Each ring has a captured part and a producer part. The policy owner
captures all published tails before consuming any of them. Journals with
nominal shares below 32 slots grant the next half at capture. For larger
shares, the key owner can borrow in eighths from a shared quarter of
the budget. Claim and return use an atomic counter at the boundary.
The policy owner never changes the loan during replay. On these larger
journals a captured change keeps its slot
until the owner finishes retiring victims across all stripes. This
keeps both batches within the same space bound while the first batch's
victims still occupy directory slots. An interrupted pass releases
only the applied prefix. When a drained stripe resumes inline writes,
the owner also holds the stripe lock and returns any outstanding loan.
Otherwise that stripe could retain space without ever reserving again.
Clear resets every cursor to the same tail and returns all loans while
holding all stripes.

After a voluntary drain, a refill on the initiating stripe lets the
current writer serve another batch under the same policy lock. Small
journals keep one pass. Larger journals stop after 32 batches or at
the first pass without a refill. Each pass returns capacity.

Without a synchronous listener, the first refill starts a 250 µs
budget on the maintenance clock. Once it elapses the writer finishes
the current pass and returns unless a producer is waiting for space.
Shared completions can recheck space once after 1 ms before joining
the count. For other writers, the first waiter joins the ordinary
monitor queue. With large journals, an active helper and no synchronous
listener, later waiters can recheck once after 20 ms while counted.
They then block normally if space still appears scarce.
It is a scheduling hint. Only the key owner can use a grant.
This budget limits optional work between batches. It does not bound
call latency or affect expiration, cleanup or the write backstop.

A synchronous listener normally limits replay to one pass.
For size eviction on a buffered stripe with recycling suspended,
the writer can retain the detached entries until delivery. Captured
entries never enter the spare list, even after inline writes resume.
The writer stops helping after collecting twice the journal budget or on the first copied
notification. The current pass always finishes. This applies only to
strong, untimed mappings with no separate removal listener.
This limit applies to voluntary help. A cleanup can drain all prior work.

The policy owner unlinks each victim and the key owner retires that
exact mapping before the operation takes its identity. The operation
uses the now free policy links in retirement order. Once a notification
needs a copy, every later notification in the delivery uses a copy too.
The caller detaches the chain outside all locks, clears each link before
calling the listener and then dispatches the copies. Nested operations
cannot extend that chain or acquire a retired entry as a spare.

The owner replays up to 256 available reads before admission and checks the
adaptive sample at the end of each batch, including inline publication.
A writer reserves space for up to two changes before mutating. After
release it can help or arm a shared one-shot 1 ms timer. The deadline
remains claimed until its callback owns policy, then a CAS disarms it
before reading published tails. See [ADR 0019](adr/0019-independent-key-writes.md)
for the original cursor protocol and [resource bounds](resource-model.md) for the
capacity formula. Continuous writes can race a policy view. Quiescent
cleanup reconciles all prior publications.

### Coordinated writers

The engine gate protects commit, enqueue, drain and clear. The default
FIFO holds 256 changes. Per-identity pending counts suppress superseded
events. Full producers drain and retry. A synchronous eviction listener
captures victims in the originating operation. An eligible isolated
unit admission can resolve an overfull window directly after a short
replay. Exhausting the read budget or crossing a sample boundary leaves
a reliable FIFO event. A cold group can fill available capacity directly.

With the default scheduler, untimed count bounds and no listeners,
a short tail can wait for the same non-sliding timer. Capacity pressure,
a competing writer or reaching the start threshold can require earlier
handoff. Repeated writes under the same capacity conditions can assist.
Timed, weighted and listener paths and injected schedulers retain their
immediate boundaries. [ADR 0013](adr/0013-bounded-write-maintenance.md)
details this protocol.

Timers are created and armed outside locks, suppress context flow and
hold a weak cache reference. Setup failure triggers bounded synchronous
fallback. The delay is a target subject to scheduler and clock resolution.

### Read observations

Reads use lazy CAS stripes, 64 slots each, up to four times the next power of two of CPU count. Accepted idle reads are delayable until full, activated write maintenance or cleanup. The cold-start bypass flag is synchronised by the policy owner when sketch initialisation changes; once enabled it stays enabled for that generation, including reduced residency. Clear creates a replacement policy and resets the flag before publication. Old readers still carry retired tokens, never new rights.

Full-stripe shortcuts require proof of fullness with a stable producer-visible head and table mask. A producer requesting maintenance can remember an all-full table or a thread-local full stripe after claiming the consumer and table gates without waiting. A positive stamp can be resumed. While replaying a batch of at least 16 events a consumer can issue a distinct complemented stamp for the current head. A producer must have seen the stripe full under that stamp before reusing it. The consumer invalidates the stamp before releasing capacity, including exceptional exits. Expansion clears it before changing the mask. Zero requests a normal probe and −1 closes the buffer. See [ADR 0014](adr/0014-cas-read-transport.md).

The default owner can pause between bursts after at least 16 ms of sustained read-only pressure. This can reduce observations and alter future victims. Explicit cleanup, pending writes and eviction work take precedence. On a sampled full offer for an identity without a recent replay stamp, a producer can resume a paused consumer. It can also change stripes when a worker is requested or the producer just resumed one. The hints give no authority to remove entries.

At capacity, an eligible writer that sees earlier reads can enable
bounded [recent hit aggregation](adr/0014-cas-read-transport.md#hits-on-recent-admissions).
The same read mode word selects cold bypass, ordinary stripes or this mixed
path. The consumer accounts for the combined frequency and moves the node
once. The observation order is approximate. Hard expiry and request counters
remain independent of that order.

The weighted path requires at least 256 positive window entries and a
hit on the window tail before arming recent counters. The policy owner
checks the tail before moving the observed node.
Before an admission can move any counted candidate into probation, the
owner replays the affected counts. It flushes on reweigh, count pressure,
arithmetic overflow risk or a transfer too long for a bounded check.

Both inline and buffered writers can fold reads of protected mappings
in a [bounded FIFO](adr/0022-directory-and-read-replay.md).
An ordinary offer first pins the identity. The slot id and the generation
of a recyclable entry occupy disjoint ranges of the same counter word.
The policy owner assigns and withdraws slots. Only a successful CAS on
the observed stamp increments a count. An exchange closes a count before
replay. A racing hit can also use the ring or join a later observation of
the same permanent identity. Every four admissions the policy owner
settles the oldest slot. It can renew an active protected mapping at the
tail. A full FIFO gives the slot to the newcomer. A worker that just
replayed writes leaves newly opened slots for subsequent hits. Explicit
cleanup settles counted hits under the policy gate.

If a writer drains the journals and its own stripe already has another
batch waiting, the policy marks the current FIFO span. A marked slot
renewed with at least eight hits counts the first eight in its next turn.
Further hits in that turn skip the shared counter. The cap expires on
the next replay unless pressure recurs. Each slot encodes this decision
in its own stamp. The rule affects only approximate policy feedback.
Request statistics, expiration and the first promotion still see the
same accesses.

Outside the plain cold-start path, opening or renewing a protected slot
requires a run of 256 already protected observations at replay. A window
or probation observation breaks that run. Recorded hits still contribute
to the frequency sketch when a slot closes without renewal.

Weighted caches can sample repeated observations before a single-key
ring offer. The policy owner publishes one mode for readers. During
replay it checks whether reservation collisions have grown the table
past the four stripes a lone reader can use for locality changes.
Once that happens, sampling can run while a drain is requested or
active. Independently, a full [eviction interval](adr/0024-weighted-admission-and-renewal.md#recognise-a-change-of-working-set)
with window reuse can enable sampling until the next decision. An
admission heavier than the initial window (1% of the weight budget,
rounded up) rules out this second trigger. Such an admission can displace
many light entries at once. A resize or clear discards the old eviction
sample. The reader treats the mode and queue membership as hints.
Neither participates in validating the mapping or its deadline.

After expiration cleanup, striped replay or inline publication, a timed cache with
at least 1,024 residents can also sample repeats while both its count
and its weight are below three quarters of their limits. This applies
to unit weights too. As the population grows or the limits change,
the policy restores the normal mode. Existing turnover sampling takes
precedence. A cleanup can change the hint even if no writer follows.

The sampler keeps about one in eight repeats on previously observed
window or protected entries. It never filters a first observation, a
probation hit or a spill from a counted slot. An ordinary offer can
still fail. `DroppedReadEvents` counts transport drops, so it cannot
measure how many hits were coalesced or sampled before an offer.
This affects eviction feedback only. The [comparison](benchmarks/reuse-0.9.1/README.md)
reports hit rates and missed requests separately.

An eligible variable-expiry reader, or a reader with an unsampled first
hit or selected sample while there is expiration headroom, can record
its own feedback. This takes two full-stripe reports by the same
thread with no outstanding maintenance signal. Its thread ID is a hint.
Another eligible reader, the start of a write batch or a policy reset
can revoke it. Only a successful try-enter and a recheck under the
policy gate permit direct replay. If the gate is busy or the mapping
still awaits admission, offer the observation to the ring. The change
never gives a caller exclusive access to a mapping.

In buffered mode a renewing reader can combine up to three eligible repeat
observations of a mapping before attempting replay. The positive stamps 1 through 3
count deferred observations. Locality epochs start at 4. A consumed
group contributes one extra hit. The unseen stamp, negative observation
slots and hits already selected by the repeat sampler bypass this
coalescing step. A race can still lose feedback. Neither deadline
validation nor callback execution depends on the observation stamp.
See the [switch and return tests](benchmarks/runtime-0.9.5/renewal-quality.md).

While expiration leaves room, a return after missing an entire locality
window bypasses sampling and coalescing. Local replay advances the
window by one observation. Consumer drains charge the sampling interval
per observation, accounting approximately for lost offers. The threshold
is the current resident count. The estimate changes neither the sketch's
hit credit nor the exact counters. See the [reader handover measurements](benchmarks/runtime-0.9.5/read-learning.md).

Bulk hit recording offers a batch up to the first full stripe, charges each omitted observation as a full drop when recording is enabled, and requests one drain. Large batches rotate the starting point by the progress already made. Expiration touches and request counters are independent of the lossy read transport.

Producer reservation is not publication. Write payload, full-fence `Interlocked.Exchange` the sequence, then acquire-read disposed. Release-store followed merely by acquire-load would allow a store-buffer double miss between producer and disposer. Consumer acquires sequence, extracts/clears the exact payload and releases its slot sequence under policy → consumer gate, publishing the batch read cursor in finally even on internal callback failure. Ordinary producers take no consumer gate. An unpublished head stops only its stripe; other stripes progress.

Dispose claims ownership by CAS, detaches tables/storage, clears every slot value under the consumer gate and uses sequence CAS for one shutdown-drop owner. Late producers also check the read cursor to avoid capacity-one sequence-reuse confusion, then self-clear under consumer exclusion when needed. Publishing a new ring into a table also uses a full-fence exchange followed by outer-disposed checking; initial/expanded tables use CAS. Retired numeric statistics cannot retain event arrays. A paused producer may retain its own argument, not unrelated queued payloads.

Full/Failed counters are shared bounded numeric shards, counted once per terminal drop, only with statistics/Metrics enabled. Intermediate retry is not another drop. Queued scans published sequences including those behind a hole; `HasPublished` means an immediately readable head. Snapshot one live-or-retired table and aggregate shared shards once, avoiding expanded-table double counting. These gauges do not rely on cumulative counters.

Enqueued totals do not add an atomic to successful read offers. Diagnostics derive them from the unsigned reservation counter minus unpublished slots, scanning no more than one capacity in the suffix ending at the captured tail. Shutdown instead uses consumed events plus publications claimed exactly once by the disposer or a late producer; rejected offers are excluded. A per-ring sampled maximum uses at most one diagnostic CAS, returning the observed stored value on contention. It preserves previously observed totals through concurrent scans and the shutdown hand-off without a retry loop. Totals saturate and are exact once operations settle; snapshots remain weakly consistent. Together with the queued gauge, statistics read at most twice the allocated slot capacity, O(total ring capacity), with two additional longs per ring and no retained slot arrays after shutdown.

Coordinator states are Idle/Scheduled/Running/RunningRequired/Disposed. Each actual owner claim advances generation and clears old inline markers under its gate. A scheduler returning outside the gate must revalidate generation before rejection/re-arm changes; the enum alone is vulnerable to reuse. Drain callbacks run outside the coordinator gate with a finite invocation budget. A coordinated pass drains up to 256 reads and 256 FIFO writes. A striped pass can also apply one captured batch and its preceding read batch. Default scheduling enqueues the reusable `IThreadPoolWorkItem` without context capture; ownership, not callback identity, excludes duplicate workers. Injected inline schedulers trigger bounded fallback rather than recursion.

A pass replays available reads before queued writes/eviction; this is approximate policy ordering, not a total access order. Write-pressure flush has its own reliable boundary. Background read re-arm requires a published head and at least a quarter of a stripe reserved; smaller tails remain delayable. Explicit cleanup and the synchronous cleanup after initial read-scheduling rejection set a drain request under the policy gate and use `HasPublished` until no head is readable. The request survives running owners and budget exhaustion; all invocation budgets remain finite. Signal handoff clears then re-checks the selected condition, including every full stripe with a published head. Reservations without a published head cannot re-arm. Rejected fallback clears read retry state so later full offers can schedule again. Quiescent cleanup drains completed publications within its budget; no freshness depends on read replay. Variable-expiry callback commit still uses the engine gate and has a distinct contention cost.

Controlled tests cover ABA, installer pauses, finalisation, shutdown publication ordering, counter wrap, stale epochs, full queues, re-arm rejection, owner reuse, wheel tails and weight overflow. Keep hardware/platform evidence separate from abstract ordering counterexamples and deterministic schedules. [Release readiness](release-readiness.md) identifies what actually ran.

## Maintenance test scheduling

Workers that deliberately block on publication hooks, barriers or a manual scheduler gate
use `TaskCreationOptions.LongRunning` with `TaskScheduler.Default`. Their peers must be able
to start without ThreadPool worker injection. Default-scheduler tests still exercise the
real ThreadPool; the five-second watchdogs and concurrency assertions remain unchanged.
