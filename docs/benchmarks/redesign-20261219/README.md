# LoadingCache 0.5 on Apple M1 Pro

**[0.5.0 measurements and tradeoffs](parallel.md)** cover independent
key writes, remaining waits for admission, single-writer regressions,
capacity and the matched process pairs. [Release readiness](../../release-readiness.md)
tracks the platform and qualification results.

## Handoff for 0.5.0

Build P on `perf` is the candidate. Base `67ae5c7` is the original.
Build I already fixed atomic `Clear` and serves as the single-writer
control. Start with the [breaking API](../../migration-0.5.md) and
[ADR 0019](../../adr/0019-independent-key-writes.md). Eligible caches
use 16 key stripes with bounded journals and one global W-TinyLFU
policy. The coordinated path still handles cross-key and lifetime rules.

- **Wins and gaps.** At ten workers, P cut fresh loads from 307 to 216
  ns/op and one load per seven reads from 133 to 62. Caffeine measured
  130 and 30. Single-worker loads, puts and churn regressed versus I.
  Full journals dominate measured load waits. See the [timings, tail
  costs and occupancy](parallel.md) and [rejected alternatives](parallel/decisions.md).
- **Reuse the evidence.** Run `uv run --no-project python docs/benchmarks/redesign-20261219/verify.py`
  from the checkout. See [local tests and packages](parallel/validation.md).
  The [resident service](parallel/services.md) cannot resolve the 5%
  budget. Keep the failed precision controls and all original pairs.
- **Before release.** Check [stability](stability.md) and the
  [remaining gates](../../release-readiness.md). Publishing is unapproved.
  Landing `VERSION` on `main` starts the release workflow.

## Earlier integrated build I

[Measurements before the writer split](final.md) cover the candidate with
atomic clear and deferred sharing on synchronous loads. At 65,536 entries
one worker measured 193 ns per fresh load and 118 ns per fresh put.
Ten workers measured 307 and 161 ns respectively. Default Caffeine led
these cases. See the [selection record](candidate/decisions.md) for
the contention and policy experiments, [validation](candidate/validation.md)
for the tested platforms and [release status](../../release-readiness.md)
for the remaining requirements.

## Earlier development build E

The rest of this page preserves the earlier measurements. They predate
the clear, maintenance handoff and load ownership changes.

The redesign reduced size-only retained memory from **418 to 160 managed
bytes per integer entry**. At capacity, a fresh-key put went from **534
to 121 ns** and a synchronous load from **1,092 to 253 ns** on one
worker. Caffeine still led both fresh-key cases. A 16-key sync bulk
cycle took **1.82 µs**, down from 7.92 µs and below Caffeine's 3.02 µs.

These are local Release measurements of 0.5.0-dev on macOS arm64. The
library remains experimental. [Validation](validation.md) separates local
checks from outstanding release requirements. The [migration guide](../../migration-0.5.md)
covers source and binary changes.

## Which costs changed

The table compares process medians on .NET 10.0.16 and JDK 25.
Lower is better. Speedup uses the original checkout, `67ae5c7`.
A worker count above one gives elapsed time per operation across **all**
workers. A 2 ns aggregate cost does not mean an individual call took 2 ns.

| Operation | Original | 0.5 | Speedup | Caffeine |
| --- | ---: | ---: | ---: | ---: |
| Eviction churn, stats on | 596.67 ns | 118.61 ns | 5.03× | 75.39 ns |
| Fresh put, one worker | 534.38 ns | 121.23 ns | 4.41× | 103.58 ns |
| Fresh put, ten workers | 385.53 ns | 172.88 ns | 2.23× | 139.26 ns |
| Fresh sync miss, one worker | 1,091.68 ns | 253.09 ns | 4.31× | 108.55 ns |
| Fresh sync miss, ten workers | 1,064.07 ns | 409.01 ns | 2.60× | 130.17 ns |
| Invalidate and load, sync | 643.93 ns | 193.81 ns | 3.32× | 208.96 ns |
| Invalidate and load, completed async | 576.51 ns | 243.79 ns | 2.36× | 307.55 ns |
| Clear and bulk load 16, sync | 7.92 µs | 1.82 µs | 4.34× | 3.02 µs |
| Clear and bulk load 16, completed async | 8.94 µs | 1.86 µs | 4.81× | 5.37 µs |
| Hit, 1,024 residents, one reader | 24.47 ns | 12.77 ns | 1.92× | 17.90 ns |
| Hit, 1,048,576 residents, ten readers | 3.92 ns | 1.99 ns | 1.97× | 1.67 ns |

The [full comparisons](tables.md) include MemoryCache, Guava, the
intermediate build, allocation, process ranges and .NET 8 controls.
We reused the [earlier study](../scaling-20261219/README.md) where the
workload still matched. The [protocol](methodology.md) distinguishes
those data from fresh comparisons and identifies each binary.

## What scaled past 100×

- A synchronous parent request for 32,768 keys with four sequential groups
  of ready children fell from 10,125.69 ms to 9.63 ms per batch, about
  **1,051×**. A comparer-aware membership index removes the repeated
  traversal of every sibling. Parent and child callbacks still check the
  logical load chain. In the longer warmup comparison 0.5 took 9.50 ms,
  Caffeine 7.04 ms and Guava 17.50 ms.
- One count observation per 256 reads across 131,072 residents fell from
  4,221.32 to 13.07 ns per lookup, about **323×**. The strong untimed
  directory maintains an exact materialized count. Weak-reference cleanup
  and live expiry can require traversal.

These workloads previously repeated work proportional to the population.
An ordinary resident get has no such multiplier. The measurements do
not support a general 100× improvement or a universal lead.

## What the design costs

A single structural writer orders directory changes, policy membership,
reservations, invalidation and clear. A resident entry also owns its
eviction identity. One-key admission can select a victim directly when
earlier work is complete. A pending load has one completion record. Its
task is created on demand. Bulk requests share their index and keep
caller order distinct from publication order. See [ADR 0018](../../adr/0018-entry-ownership.md)
for the alternatives and guarantees.

Three constraints remain important in practice.

1. **Fresh keys under contention.** At ten workers 0.5 still took 3.14×
   Caffeine's time per fresh miss. Capacity checks, flight installation,
   execution tracking and publication remain on the critical path.
   [Isolated variants](diagnostics.md#single-flight-start-and-logical-recursion-checks)
   did not justify weakening recursion detection or shutdown accounting.
2. **Policy work and capacity.** The resident probes put 0.5 first in
   17 of 18 standard configurations by median. At 65,536 entries and ten
   readers the two leading process ranges overlap. At one million entries
   Caffeine leads. Under pressure the engines can accept different numbers
   of read observations and hold different populations before cleanup.
   [Forced replay, retention and occupancy](diagnostics.md) show the
   differences. The high uniform hit rate under default JVM maintenance
   comes with substantially more live mappings.
3. **Latency.** The warmed async-hit p99 improved on both runtimes with
   both measurement layouts. The .NET 10 first-round p99 rose in one
   layout. Neither the microbenchmarks nor that closed-loop test establishes
   a service-level latency guarantee. See the [HTTP comparison](services.md).

## Evidence

- [Matched .NET CPU, wall time and allocation](paired.md)
- [Process medians](processes.csv) and [workload checks](verify.py)
- [Correctness, packaging and environments](validation.md)
- [Soak and endurance of the later candidate](stability.md)
- [Release readiness](../../release-readiness.md)
