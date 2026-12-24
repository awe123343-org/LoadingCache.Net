# ADR-0014: CAS read transport and CLR lifetime

Accepted for the experimental engine, 13 September 2026. Replaces the Channel/Monitor read transport in ADR0005; its scheduling contract remains relevant.

Caffeine v3.2.4 `836b65c0a83e5d1641ded9c6de578654bc04b2e9` `BoundedBuffer`, `StripedBuffer`, `afterRead` and `skipReadBuffer` inform bounded CAS rings, lazy stripes, bounded retry and batch drain. This is source-informed adaptation, not clean-room work or a mechanical JVM memory-model translation.

FULL requests maintenance; bounded-retry FAILED may discard a policy observation. Reliable writes stay separate. Neither can weaken freshness, request statistics, entry/epoch fencing or value publication. Use CLR `Interlocked`/`Volatile`, not Java final-field, VarHandle, layout or opaque-access assumptions. An unpublished reserved head blocks only its stripe; never spin forever waiting for a producer.

Read scheduling revision, 30 September 2026:

- **R1 — Background backlog.** After a background pass, re-arm for reads only while a stripe has an immediately published head and at least a quarter of its capacity reserved. The threshold is fixed, with a minimum of one slot. A smaller readable tail remains delayable until a full offer, activated write maintenance or explicit cleanup. Under [ADR-0013's write scheduling revision](0013-bounded-write-maintenance.md), an eligible initial write on a no-expiry engine may itself wait for the write threshold, an urgent path or the one-shot backstop; it no longer promises immediate read replay. This changes approximate recency/frequency replay, not lookup freshness or request accounting.
- **R2 — Requested drain.** Explicit `CleanUp` and the synchronous cleanup after an initially rejected read-maintenance request use `HasPublished`, without the background threshold. Set the drain request under the policy gate; it survives a running owner and is cleared under that same gate only when no head is immediately readable. Each pass still drains at most 256 reads/256 writes and each invocation at most 32 passes by default. Budget exhaustion, scheduler rejection or unpublished heads may leave work for a later attempt; no caller loops without a bound. The reliable-write fallback after budget exhaustion does not start another read-pass budget.
- **R3 — Full-stripe handoff.** Clear the read signal and re-check the selected condition before releasing the owner. A full stripe with a published head always meets the background threshold, so a racing full offer either claims the cleared signal or is covered by the re-check. Keep rejected-fallback retry recovery and reliable-write signalling independent.

The quarter-capacity threshold was selected over half capacity because their measured timing ranges overlap while a quarter delays fewer observations and stays closer to the previous scheduling contract. Both candidates passed the trace acceptance criteria. See the [dated comparison](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/read-maintenance-20260930/README.md) for the measurements and limits.

Disposal closes admission and detaches/clears event storage without waiting for paused producers. Producer-held references may last until the call returns, but late publication must self-clear and cannot retain other payloads or revive the cache. Consumer/disposer exclusion, full-fence publication, sequence drop ownership and live-or-retired diagnostics aggregation are detailed in [concurrency](../concurrency.md).

Read statistics revision, 2 October 2026: accepted-event totals are derived on the diagnostic path instead of incrementing a second atomic on every successful offer. A live ring subtracts unpublished reservations from its unsigned write-counter distance; the scan captures the tail first and visits at most one ring capacity ending at that tail. This includes publications beyond a paused head and already consumed prefixes. Dequeued totals preserve saturation across a complete counter wrap. At shutdown, the existing once-only publication/drop claim adds to a separate accepted-shutdown total: a producer paused before reservation or publication remains uncounted until it publishes, and rejected offers never count as accepted. This does not change admission, publication fences, producer completion or payload release.

Each ring retains the highest total observed by diagnostics, updated with at most one CAS per snapshot and no retry. A losing reader returns the stored competing value, so it cannot expose a higher unrecorded value followed by a lower snapshot. This protects sampled totals during concurrent scans and shutdown hand-off; fields and aggregate snapshots retain their existing weak consistency and exact quiescent totals. Alongside the queued gauge, `GetStatistics` performs at most two capacity-bounded slot scans per live ring: O(total allocated ring capacity), fixed metadata, no producer wait, lock or allocation per event. The extra metadata is two longs per allocated ring. Statistics-disabled cumulative totals remain zero.

A rejected re-arm after an accepted worker's budget exhausted originally left the read signal set. The regression `AcceptedWorkerThatCannotRearmAllowsTheNextFullHitToRetry` requires bounded reliable fallback to release the read signal under the policy gate, allowing a later FULL to retry. Scheduled/running owners still coalesce; accepted reads remain delayable until full, activated write maintenance or explicit cleanup.

Cold-start bypass is deliberately narrower than Caffeine: built-in size policy, strong references, no expiry/refresh. Write maintenance initialises the sketch around half capacity; once enabled, shrinking residency does not restore bypass. Resize forces activation; clear starts a new policy generation. One release/acquire adapter flag avoids repeatedly reading policy/sketch objects on hits. Old observations still carry old exact tokens.

The production stripe capacity became 64 rather than 16 on 14 September to amortise .NET ThreadPool handoffs. Per-pass reads remain capped at 256. The metadata/root bound quadruples; active 64-bit ring payload grows by 768 bytes, allocated lazily. A 128-slot candidate regressed cycling reads and was rejected. The 64-slot choice had mixed individual measurements, including a .NET 8 single-reader cycling cost increase in one comparison; later same-binary A/A variation prevented attributing every timing difference to source. Native profiling placed the principal observed SpinWait caller in ThreadPool waiting, not an entry/policy lock; that is not a unique root-cause proof.

Acceptance compares equal configurations and reports accepted/drained/dropped events together with actual engine trace hit ratios; lower observation replay is not itself evidence of an equivalent-work speedup. Controlled saturation, reservation holes, wrap, capacity-one reuse, shutdown, handoff, multi-stripe progress and freshness regressions are required. The scheduling revision additionally covers below-threshold tails, explicit cleanup while an owner is running and rejected-scheduler cleanup across several passes. See [benchmark methodology](../benchmark-methodology.md) and [release readiness](../release-readiness.md) for measured scope; this design does not claim universal speedup or Caffeine parity.

## Sustained read-only traffic, 19 December 2026

On the default scheduler and system clock, a continuously busy read consumer
can compete with the readers that fill the stripes. The owner measures
**consumed events** across successive background passes. This includes
events that do not increment a saturated frequency counter. The first
threshold after a queued policy write, resize, clear or requested drain is
the greater of 1,024 events and the sketch sample size. A burst must last
at least 16 ms and fit within the greater of 4 ms and 400 ns per consumed
event. The clock starts at the first non-empty pass. Faster, shorter bursts
continue accumulating events while the owner drains normally. A burst
that misses the rate threshold restarts qualification.

At that rate the owner can keep the read request outstanding and arm a
separate, non-sliding 1 ms timer outside the gate. While sustained, further
bursts require the greater of 1,024 events and the resident population
divided by 64 and rounded up, within the greater of 1 ms and 400 ns per event.
A slower burst returns to the initial threshold. These thresholds bound
when the optimisation applies. They give no delivery deadline. Writes,
requested drains and outstanding eviction work take precedence. Timer
failure continues ordinary maintenance. A weak owner, suppressed context
flow and disposal handle idle caches and late callbacks.

A stripe remains full until the next drain. The producer that claims the
maintenance signal and the worker that defers another pass each try to
record that fact without waiting. With both the consumer gate and the
table expansion claim, a buffer can mark a fully populated, fully reserved
table as full, or issue a unique numeric ID. With the latter, a
thread remembers the ID only on a direct full result for its primary
stripe. A retry on a different stripe proves nothing about the primary.
Drains and table expansion cancel the ID before changing a head or mask.
The closed state wins over all pauses. A contested or exhausted ID source
falls back to probing. The thread stores no cache or event reference.

With pacing enabled and maintenance outstanding, a per-thread additive
sequence samples about one in 32 full results. Replay stamps each live
identity once per observation window. During a sustained burst a sampled
identity outside the current or previous window can cancel the pause and
request early service. One compare-and-exchange wins each pause. Even
before qualification, a producer sampling such an identity on a stripe
that remains full can move to one of three neighbouring
stripes, or double a smaller table up to four stripes within the configured
limit. The next offer uses that stripe. This never retries a dropped event.
Changing stripes clears the thread's remembered full result. Ordinary
contention growth still has its original limit.

An initial burst primes the sketch. Sustained replay advances the window
after at least 16,384 events and one sketch sample. Resetting an active
burst after a mutation skips both remembered windows. Races, counter wrap
or unlucky sampling can change the wake-up decision. They cannot make an
identity live or create an observation. A full write queue also gets a
bounded read pass before victim selection as described in [ADR 0013](0013-bounded-write-maintenance.md).

The shortcut returns the same full result and performs the same drop
accounting. Delaying consumption itself can increase drops substantially.
Read replay influences frequency, recency and future eviction choices.
The [measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/scaling-20261219/README.md) separate
ordinary calls, instrumented offers, always-accepted and always-full
controls, and hit ratios on changing workloads. Neither the freshness
check nor a recorded request hit depends on the buffer accepting a token.

## Changes for 0.5

A replaying consumer can temporarily give producers the same full-stripe
shortcut while it owns a batch. Its stamp cannot wake or delay the consumer.
The [concurrency contract](../concurrency.md#readwrite-maintenance) lists
the invalidation points, bulk offer rules and early wake-up conditions.
The [0.5 measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/redesign-20261219/README.md) keep
forced replay separate from default-scheduler throughput.

## Hits on recent admissions

Repeated hits between new keys can force a writer to replay the same
token many times. With a full unit-weight cache, deferred write scheduling,
cold-start eligibility and a window of at least 256 units, a writer that
can admit directly after observing reads starts tracking the last 128
admissions. The single writer owns a circular array. Readers use only
the entry they found. The ordinary resident path checks the existing
mode word once.

A positive observation stamp records locality. Zero means unseen.
A negative stamp is the bitwise complement of a pending hit count from
zero to fifteen. A reader gets one CAS attempt. Saturation and a lost
race use the normal stripes. The owner takes the count with an exchange.
An ordinary offer can consume the count and its own hit together. The
owner skips a slot already consumed this way. Bulk reads use the stripes.

Before reusing a slot the owner replays its count against the exact live
node. If intervening moves bring a tracked candidate to the front early,
flush in admission order and recheck eligibility. Queued writes, explicit
cleanup, policy snapshots and resize also flush. Clear and disposal discard
all slots with the generation. A late CAS can only affect its old token.

One replay moves the node once and credits every hit to the sample and
sketch. Saturate the four lanes independently. The largest lane increase
equals the number of scalar increments that changed any counter. When a
sketch reset is possible inside the group, use scalar increments to keep
the reset point exact. Counts at replay are exact for accepted hits,
but aggregation changes their order relative to other keys. The
[quality checks](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/redesign-20261219/final.md) include
working-set changes and a two-region regression.
