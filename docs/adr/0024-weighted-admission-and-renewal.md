# ADR 0024 — Weighted admission, hot reads and variable renewal

Implemented in 0.9.0 and refined in 0.9.1 and 0.9.2.
The local 0.9.5 candidate adds bounded renewal feedback and accounts
for failed frequency comparisons under size or weight pressure.
[Measurements](../benchmarks/weighted-0.9/README.md) ·
[Admission](0002-adaptive-policy.md) ·
[Policy ownership](0020-latest-state-policy.md) ·
[Read replay](0022-directory-and-read-replay.md)

## Let the key and policy owners use different weights

The key owner publishes a new weight with the value. The policy owner
can still need the previous weight to unlink the node, update a segment
or reconcile a journal record. Keep both. Each fits in an unsigned
16-bit field up to 65,534. For a larger value, store the full 64-bit
payload before publishing the escape value. Keep the previous wide
payload when returning to a narrow value. A consumer that observed the
escape value can still read a complete weight.

A node normally refers to the policy's shared identity token. A wide
weight, a paired zero-weight endpoint or a second
admission can replace that reference with a record containing the same
token. Claiming the node and installing the record use compare-and-exchange
where a publisher can race the policy. Only policy ownership changes
applied weights, links or the admitted node. A re-admission needs its
own node because an earlier victim list can still name the first one.

Use the deque links for adjacent positive nodes. With any zero weights,
track the first and last positive nodes. When a positive node follows
two or more zeros, pair the endpoints of that run. A single zero can
be skipped directly. A trailing run needs no partner until a positive
node arrives. An all-zero deque therefore needs no extra records for
ordering. Removing a node can shorten a pair, join two runs or reopen
the suffix. Each edit touches a constant number of neighbours. Count
eviction sees the entire deque. Weight eviction jumps over zeros.

## Replay before a candidate moves

A weight budget of 256 may describe one item. Arm recent counting
in a weighted window with at least 256 positive entries after observing
a hit at its newest end. Check before updating recency. During a shift
in demand, hits far from new admissions rarely justify scanning recent
slots and checking the outgoing prefix on each write. Before adding
weight, inspect the positive prefix that could leave the window. If
any candidate carries a count, replay before it changes segments. A
reweigh, count pressure, unsafe arithmetic or a prefix beyond the
128-slot budget also forces replay. This preserves frequency and the
meaning of a window hit when one insertion can move many candidates.

Protected mappings can use the existing bounded FIFO. Outside the
plain cold-start path, require a run of 256 observations of entries
already in protected before opening or renewing a slot. Seeing probation
or window in the read drain breaks the run. Explicit cleanup settles the
counts. Neither deadline enforcement nor exact hit statistics depend
on recording a policy observation.

## Let the sample follow weighted turnover

With substantial weight pressure the resident population may change
well before the sketch ages. Take an early sample after crossing the
weight bound, admitting at least one positive population and observing
at least a positive window's worth of hits. Require more than 512
positive residents and at least one positive hit. Zero-weight demand
alone cannot trigger the early sample.

At first turnover, a cold fill and dropped observations can make the
window look much hotter than it is. Limit the first expansion from a
zero baseline to one additional window. During an early contraction
preserve the window's share of observed positive hits. Keep room for
the last whole positive mapping when shrinking a large weighted window.

Transfer whole entries. Charge free window space before displacing a
resident. A budget cutoff resumes on a later pass. An empty source or
an indivisible remainder ends the transfer. Retrying one unit against
a two-unit head on every admission could block all later samples and
flush the recent counters on every write.

## Recognise a change of working set

When two large hot sets take turns, the previous set can occupy most
of protected. Its old frequencies outlast the requests that earned
them. A smaller window or faster read replay alone cannot free those
slots. Forcing admission on every miss lets scans evict frequently
used entries. The [phase measurements](../benchmarks/weighted-0.9/controls.md#which-phase-loses-hits)
separate these effects.

Use the same policy owner for size and weight limits. Start sampling
at the first capacity eviction, discarding evidence from the initial
fill. Count actual evictions, so a hit-only period, a failed fast path
or a maintenance budget cutoff cannot consume a replacement interval.
For N positive residents, sample every `clamp(N / 4, 64, 16384)`
evictions. Recompute the interval at each boundary.

For each positive hit subtract one from a saturating balance. Add
three for a probation promotion. A batch of four hits can promote
one node only once. An interval qualifies when all of these hold.

- Adaptation is enabled, N exceeds 512 and protected holds more than
  one quarter of the positive residents.
- At least one positive window entry was reused.
- The balance exceeds the next interval length divided by 128.
  Promotions must account for more than a third of observed hits,
  with enough evidence to avoid acting on a handful in a large cache.

During the next interval only, weight pressure can displace the oldest
positive protected node without a frequency contest. A size limit uses
unit weights. If protected runs out of positive nodes, resume ordinary
admission. Count-only pressure, oversized candidates and arithmetic
overflow retain their existing victim rules. A limit change clears the
signal. All paths use the same retirement and identity checks. There
is no new per-entry state or read-side synchronisation.

The interval can outlive a short burst. The
[policy replays](../benchmarks/weighted-0.9/shifts.csv) include this
cost alongside the gains on sustained changes of demand.

## Count repeated challenges in the 0.9.5 candidate

In a full cache, a new working set can lose comparisons to
the old one for several intervals before it earns any probation
promotions. Keep a saturating count of losses or ties by candidates
with frequency above one. A protected hit pays down four losses,
a window hit one. A repeated scan can also lose many comparisons.
Keep the population and current window reuse requirements above.
A net count of at least N can substitute for the promotion balance.
Clear the count when the population test fails, replacement begins or
pressure resets. In a weighted cache count a challenge only when
resident weight exceeds the maximum and both entries have positive
weight. A count-only limit or a zero-weight mapping supplies no such
evidence. Each qualifying comparison contributes one, independent of
the size of either entry. Keep the existing frequency increment for a
combined renewal. The [partial return tests](../benchmarks/runtime-0.9.5/admission-signals.md)
show how much demand can be lost by discounting that increment.

The same experiments tested returning to an old hot set after training
a new one. Relaxing the window requirement evicted too many useful
residents. The [measurements](../benchmarks/runtime-0.9.5/renewal-quality.md)
include the short returns and longer transitions.

## Keep learning after a cohort expires

Recheck headroom after cleanup on timed caches even when there are
no writes. A reader with two full stripes can replay first
hits and selected samples using the same nonblocking path as a renewal.
The gate protects policy state. A mapping awaiting admission still
needs a buffered observation. A new reader or writer can revoke the
preference without moving any entries.

Both the consumer and a local reader age the locality hints used to
identify a returning key. Keep the preceding window as a grace period.
Aging on the direct path alone loses the return signal after a burst
of concurrent readers. [Same-cache tests](../benchmarks/runtime-0.9.5/read-learning.md)
cover the gain on shrink, the cost of protecting a working set that
never returns and the latency of the first visits after handover.

## Reserve feedback for new demand in 0.9.1

With a weighted limit, a burst of reads of the same resident can fill
the ring before a probation hit reaches the policy. Losing a promotion
can cost another load. For a window or protected entry we have already
seen, losing a repeat costs only a frequency and recency observation.
Keep the counted slots and [sample repeats](../concurrency.md) before
the ordinary ring offer. The policy publishes a mode so an uncontended
hit can skip both the policy lookup and the stripe table lookup.

Use the eviction interval above as evidence of turnover. Require some
window reuse and exclude intervals with an admission heavier than the
initial window. One such entry can displace many light candidates that
depend on their frequencies to survive. Separately, readers with a
pending drain can sample after reservation collisions have expanded
the table. This second signal works even when there are no evictions.

With sparser feedback, an increase in the window can take space from
protected just as promotions are replacing a previous hot set. Hold
that increase while the replacement rule is active and observed
positive hits exceed positive admissions. Leave the victim rule,
whole-entry transfers and work budget intact.

Otherwise a small probe can take several turnovers to catch up with
moving demand. After the first turnover, if replacement is inactive,
allow a growing window to approach its share of observed positive
hits. Limit the proposed transfer to the main cache's share of those
hits and keep the ordinary probe as a floor. Apply this only when the
reuse interval enables sampling. This bounds the extra growth even
when a scan reads every key twice. Every second read in such a scan
can hit a tiny window. Using window hits alone would hand it most of
the cache, displacing the set that will be needed on return. The
[working sets](../benchmarks/reuse-0.9.1/README.md) compare first use,
return and sustained turnover.

## Require evidence for a costly admission in 0.9.2

A sketch collision can put an unproven candidate one count ahead of
the next resident. Normally that lead wins. With unequal weights the
same decision may displace several useful entries.

Treat a one-count lead as a tie when all of the following hold.

- The current eviction interval has seen no reuse in the window.
- The candidate is heavier than the positive-weight victim.
- Removing that victim alone would leave the cache overweight.

Keep the seeded chance of admitting a high-frequency tie. Two extra
counts still win. No additional read-side signal or per-entry history
is needed. The [paired replays](../benchmarks/runtime-0.9.2/controls.md#which-misses-matter)
show where the change saved misses and where frequent cleanup reversed
the result. Request hits and hits weighted by the cost of a miss can
move by different amounts.

## Reserve maintenance work when it can arise

A strong, untimed striped miss can install a placeholder, find a value
or join a flight. None requires a journal slot. Reserve space at
publication. Execution limits, shutdown, shared completion and recursion
detection across logical contexts still apply. A lookup capable of
retiring an expired or collected entry reserves space before the lookup.
A fresh synchronous install can use the same split on an eligible timed
cache once the stripe proves the hash absent. A private load reserves
both publication and possible rollback at completion. The configured
timer and delivery obligations select the route once at construction.
Contention affects journal and inline admission at each commit.

One captured batch can admit 2,048 changes. Sweeping only 128 candidates
can leave expired mappings competing with live admissions. For each
contributing stripe, take the larger of half its nominal share and its
captured prefix. Clamp the sum to 128–2,048. Only the policy owner reads
the captured cursors. The fixed index calculates this budget only when
a root is due. In 0.9.5 the variable wheel starts with 128 visits. If
work remains it uses the same budget in slices of at most 128, reusing
the due list and the original clock sample. A stale minimum, cascade or
busy candidate may consume work without freeing a slot. A single pass
can leave expired entries behind.

An [inline publication](0023-fixed-expiration.md#physical-cleanup)
starts with eight visits on either index. The policy tests room for
the whole incoming weight and one entry before stopping early. A heavy
write may need many retirements even if several entries just expired.
The final admission still enforces both limits.

For striped variable expiry, a scheduled visit can occur earlier than
the live deadline. Publish the wheel position under the entry monitor
used to sample that deadline. A callback can extend the deadline or
shorten a previous extension while keeping a sufficiently early visit.
Compare to the actual visit conservatively, rounding both elapsed time
and duration down to milliseconds. Reads always check the exact deadline.

An unconditional Put can capture the duration under entry ownership,
run the callback outside all locks, then renew the same live publication
if both revisions, epoch, weight and flight state still agree. Clear
advances the epoch and structural removals retire the identity under
the entry monitor. An uncovered deadline goes through the key owner.
The journal then carries the change when the policy gate is busy.
Explicit setters keep key ownership. Prompt variable scheduling,
bulk-capable caches, weak references and owned values stay coordinated.

## Verification

- `WeightedPolicyTests` covers all placements of zeros in eight positions,
  updates through the full weight range, a multi-entry transfer across
  counted hits, repeated hot-set changes under sparse feedback, return
  from paired scans, interrupted adjustments and one-count leads
  during a multi-victim admission.
- `ReadBeforeEvictionTests` exercises collisions, a full ring, probation
  promotions, and the sampling reset on clear and resize.
- `PolicyDequeRegressionTests` compares the direct and general eviction
  paths with and without positive window reuse, including merged reads
  and a protected zero-weight entry.
- `ConcurrentMutationTests` stops a consumer with a full stripe and
  separates starting a load from publishing its result.
- `DynamicExpirationTests` checks one publication and a burst across
  the journal cursor wrap for both fixed clocks.
- `ExpirationEngineTests` checks reentrant callbacks, same-timestamp
  conflicts, task identity and earlier wheel visits with a fake clock.
- `StripedPolicyStateTests` stops retirement after selection and mixes
  wide and zero weights with variable deadlines, refresh and clear.
