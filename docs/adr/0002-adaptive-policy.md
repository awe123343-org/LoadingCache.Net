# ADR-0002: Adaptive Window TinyLFU

Accepted, 12 September 2026. Verification is tracked in [release readiness](../release-readiness.md).

## Basis and alternatives

Use Caffeine v3.2.4 (`836b65c0a83e5d1641ded9c6de578654bc04b2e9`) for the three-segment policy, reactive hill climbing and sketch/admission. Incorporate tiny-cache tuning from master `d885a95eee51fdfe13f450fd9cba80f58f7e0def`; do not claim parity with that revision's larger-cache density/probe/audit/anchor controller. Adaptive policy remains a 1.0 requirement.

BitFaster v2.6.1 already has adaptive partitioning and a TimerWheel. An independent engine seam was selected for tiny capacities, long weight units, runtime maximum changes, exact-generation fencing and four population APIs. Its readonly integer partition and internal node/time coupling cannot be removed by a thin wrapper. This is a maintainability/contract choice, not a claim that .NET lacked these algorithms. See [research](../research.md).

## Geometry and adaptation

M is a positive long maximum. Size entries weigh one; weighted entries retain the validated non-negative weight of their version. Call the weigher outside engine locks. Zero-weight entries remain subject to expiry, invalidation, collection and the independent resident-count cap.

Initially `W=ceil(M/100)`, `P=floor(4*(M-W)/5)` and probation receives the remainder. Use integer quotient/remainder or UInt128, not overflowing multiplication or a rounded double-to-long cast near `long.MaxValue`. M=1 has one window; M=2 has window=1, probation=1, protected=0. M≥3 uses the three-segment geometry.

| Quantity                    | Selected rule                                                                                                                                                                                                           |
| --------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Policy observation          | Accepted resident access is a hit; new candidate insertion is a miss. Failed loads/coalesced waiters do not create extra insertions. Public request counters are separate; lossy reads make policy samples approximate. |
| Entry estimate N            | Size maximum or weighted resident-node estimate, never maximum weight bytes. Zero-weight hits must not imply weight demand.                                                                                             |
| Sketch sample S             | `max(10,min(10*N,int.MaxValue))`; capped table storage and its approximation require testing.                                                                                                                           |
| Initial/restart magnitude B | `max(M/16.0,2.0)`                                                                                                                                                                                                       |
| Initial direction           | Grow for M≤512, shrink otherwise.                                                                                                                                                                                       |
| Decay D                     | 0.995 for M≤512, otherwise 0.98.                                                                                                                                                                                        |
| Sample period L             | For M≤512, `floor(S*clamp((M/16.0)/max(abs(step),(M/16.0)/4),1,4))`, using ratio=1 for a zero denominator. Otherwise S, with the early turnover rule below.                                                             |
| Restart                     | Absolute hit-rate change ≥0.05, including equality.                                                                                                                                                                     |

```text
turnover = sizeBounded and M > 512 and misses >= M and hits >= W
if hits + misses < L and not turnover:
    return
rate = hits / (double)(hits + misses)
delta = rate - previousRate
amount = delta >= 0 ? step : -step
variance = rate * (1 - rate) + previousRate * (1 - previousRate)
flatAtFloor = W == 1 and delta * delta * (hits + misses) <= variance
if turnover and (windowHits == 0 or flatAtFloor):
    amount = -abs(amount)
if M > 512 and amount < 0:
    collapse = W > 1 and -amount >= W - 1
    budget = collapse ? M : W + P
    if (collapse or turnover) and windowHits > hits * ((W - amount) / budget):
        amount = -amount
adjustment = truncateTowardZero(amount)
step = abs(delta) >= 0.05 ? copySign(B, amount) : D * amount
previousRate = rate
hits = misses = windowHits = 0
```

The 0.5 controller records one additional count per sample. Only accepted
hits on positive-weight window entries increment `windowHits`. All hits
still count towards the overall rate. Reset all three counts together,
including on resize and during sketch initialization.

The first contraction can move a 65,536-unit cache from a 656-unit window
to one unit. Before that kind of contraction, compare the share of hits
served by the current window with the capacity share it would occupy if
probed in the opposite direction. At this size the opposite probe uses
4,752 units, about 7.25%. Expand when the current window already earns a
larger share of hits. Use floating-point division. Equality and no hits
leave the probe unchanged.

A trial that required a strict majority lost a large fraction of hits on
two moving regions when the hit share fluctuated around half. Dividing
by all requests harmed sparse reuse during a scan. The selected rule uses
only the existing sample, adds no fixed reservation and allows a later
sample to shrink the window to one. Tiny caches keep their existing
controller. This is a local algorithm change. See the
[fixed-input comparison](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/redesign-20261219/final.md).

The 0.7 controller also evaluates the split after a full capacity of
unit-weight admissions and at least one window's worth of accepted hits.
This shortens the feedback delay on changing working sets. A cold fill
alone supplies no evidence about reuse. A stream without hits still
reaches the ordinary sample limit. The sketch keeps its own aging clock.

At turnover, if all hits were in main, return space to main even when
the overall hit rate went up. With a one-slot window, chance variation
can otherwise trigger a probe of thousands of slots. Estimate the scale
of the rate change using the two Bernoulli variances and the current
sample length for both. This is a heuristic. Successive hits can be
correlated, and samples differ in length. A change within that range
leaves the window at one unless it already earns enough hits to grow.

To reverse a contraction at turnover, compare the window's share of hits
with its proposed share of the adjustable space `W + P`. Using the entire
capacity credits it with space reserved for probation. The original
collapse guard still uses M. See the
[ordered and isolated replays](../benchmarks/foundation-0.7/policy.md).

Keep fractional steps; truncate only the integer adjustment. A permanent one-unit minimum would prevent convergence. Long sample counters need checked/saturating arithmetic and reset at the threshold. Insufficient samples do not choose a new direction, but existing residual transfers can progress.

Growth quota is `min(adjustment,P)`. Shrink quota reserves at least one
unit in the window. [ADR 0024](0024-weighted-admission-and-renewal.md)
reserves a whole positive mapping in a large weighted window when one
is present. Demote protected overflow first. Transfer whole nodes from
probation or protected to the window, or from the window to probation.
Roll back unused quota. A budget cutoff carries signed work into the
next pass. An empty source or a head heavier than the remaining quota
ends the transfer so it cannot block future samples.

A transfer visits at most 1,000 nodes and respects the caller's remaining
maintenance budget, including demotions. The positive order skips runs
of zero weights. Engine removal always checks the exact node and generation.

Runtime resize scales the existing split then clamps legal geometry, rather than resetting every increase to 1%. Reinitialise step/sample and discard residuals from the old geometry. This is a local contract, not exact upstream resize equivalence.

## Sketch and admission

Four packed 4-bit saturating counters estimate frequency by their minimum, capped at 15. In an ordinary contest, accept a candidate with greater frequency than the victim. Otherwise accept with probability 1/128 only when candidate frequency≥6. Reject low-frequency ties. Use a per-cache BCL random source and reproducible internal test seeds. Neither public fixed seeds nor low LCG bits provide HashDoS protection.

In 0.9 the adaptive policy can temporarily displace the oldest
positive protected entry when probation promotions and window reuse
indicate a change of working set. [ADR 0024](0024-weighted-admission-and-renewal.md#recognise-a-change-of-working-set)
defines the bounded exception and its reset conditions. The sketch
continues to age normally throughout.

Hash arithmetic explicitly wraps with `unchecked`. Age every nibble by halving, correct observation count for odd counters and clamp it non-negative. When shrinking the sample, set count to `min(count,S-1)` to retain ageing progress and avoid premature or unreachable reset under repeated weighted estimates.

On severe shrink, keep the index mask until the next growth would
normally replace it. Aging can [compact surviving blocks](../resource-model.md)
without changing their indices, the hash seed, the sample count or
the admission rule. Dense vector and scalar aging must produce the
same odd counter correction as the unpacked model.

## Ownership, evidence and attribution

One maintenance owner mutates identity/epoch-bearing nodes, deques, sketch and bounded snapshots. Policy never owns the authoritative map, removes by key or calls loaders, listeners, weighers, expiry callbacks or user comparers. Read observations may be lost; lifecycle/weight writes may not. Ordinary hits do not acquire the global eviction lock.

Required regressions cover capacities 1/2/3 and 512/513; equal/positive/negative rate changes and the 0.05 boundary; fractional decay/residual progress; zero/heavy/overflowing weights and resize; saturation/ageing/retracking/collisions/forced jitter branches; queue membership and exact identity. Simulator traces compare LRU, SLRU, fixed/adaptive W-TinyLFU and BitFaster on stationary, scan and changing-hotset workloads. No universal hit-rate superiority is claimed.

Adapted Caffeine source retains Apache-2.0 attribution and modification notices. Record paths, revisions and tests in the [upstream map](../upstream-map.md); this is not clean-room work or a complete legal/source audit.
