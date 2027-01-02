# Why concurrent writes slow down

The [three-process stream](integrated.md#ten-writers) exposed a
repeatable slowdown on weighted puts. The [longer control on
Strand](candidate.md#check-against-identical-reference-builds) and
[previous tests of dedicated slots, buffering and direct
publication](handover.md#are-the-two-regressions-the-same-cost)
narrow the question. Removing the loan alone did not recover throughput.
Keeping all stripes buffered gave up recovery after a burst.

## Where writers waited

[Four EventPipe traces](cape-wait-sites.csv) use .NET 10 Server GC,
ten writers, 65,536 live entries and `stream-put 65536 8 9 10 1048576 0`
with `weight` or `weight-ttl`. The probe includes process CPU counters.
Use `dotnet-trace collect --profile dotnet-sampled-thread-time` with
`--providers Microsoft-Windows-DotNETRuntime:0x4001:5`.
The figures include startup, warmup and cleanup. No trace reported
lost events or unmatched contention stops. Thread-time samples include
waits. Do not interpret them as CPU shares.

| Workload | All monitor waits, s | Pressure wait count | Share of wait time | Median / p99 pressure wait, ms | Victim stripe median, µs |
| --- | ---: | ---: | ---: | ---: | ---: |
| Weight, 0.9.2 | 22.27 | 3,324 | 88.64% | 4.02 / 34.00 | 46.75 |
| Weight, Cape | 21.51 | 3,316 | 88.21% | 3.84 / 20.99 | 45.71 |
| Weighted TTL, 0.9.2 | 23.71 | 4,130 | 88.86% | 3.47 / 35.01 | 29.13 |
| Weighted TTL, Cape | 23.08 | 3,799 | 88.26% | 3.44 / 21.63 | 28.46 |

Each wait is assigned to its call site. Aggregate wait seconds sum
over all threads. Pressure here means `EnterUnderPressure`. Its p99
fell on both streams. The extra victim-stripe wait time in Cape was
concentrated in a single wait of 51.56 ms for weight and 85.75 ms for
weighted TTL. Excluding only the largest wait from each Cape trace
would leave 9.58 and 11.14 ms respectively. See the raw totals in
the table export. The lock profile alone does not account for the
steady throughput difference.

## Time inside the policy owner

A diagnostic build timestamps the four boundaries of `DrainChanges`,
plus entry to the method. Each sample covers 524,288 fresh puts across
ten writers after fill. The total includes the final drain. The
[batch counters](cape-batch-cost.csv) cover four processes per cell,
seven measured rounds per process after six warmups. Values below are
medians of the process medians. Compute each column independently.
The timing probes ran once per batch and were absent from the main
[stream measurements](integrated.md#ten-writers).

| Workload | Changes per batch | Journal share | Capture | Replay | Retire | Release | Outside | Wall | CPU |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Weight, 0.9.2 | 314 | 99.99% | 0.81 | 62.72 | 26.02 | 1.16 | 4.92 | 96.62 | 199.41 |
| Weight, Cape | 238 | 98.00% | 1.08 | 65.52 | 25.93 | 1.52 | 8.07 | 102.77 | 215.23 |
| Weight and TTL, 0.9.2 | 238 | 99.99% | 1.04 | 82.63 | 31.48 | 1.39 | 8.09 | 123.64 | 268.87 |
| Weight and TTL, Cape | 217 | 98.25% | 1.11 | 84.85 | 25.43 | 1.47 | 10.00 | 122.98 | 267.38 |

Time is ns per **input**. Capture includes snapshotting the journals
and starting the policy change. Replay includes expiration, admission
and victim selection. Retire removes selected identities from their
stripes. Release publishes the consumed cursors and checks whether an
inline writer can resume. Outside is elapsed time less these serialized
intervals. It includes inline work and the gaps between drainers.

Weight alone lost time in both replay and the gaps between batches.
With TTL, cheaper retirement offset those costs. Roughly 94% of the
weight-only journal changes on Cape belonged to batches that ended
with writers waiting for space, up from 90%. A shorter wait for the
typical blocked writer can coexist with less progress per batch.

## Who should own the victim list?

Each variant changed one part of Cape. PackedC stored the head of each
victim list among the policy cursors. ListsC moved the heads into a
separate array and kept references to it on the stripes. SeparateC
let only the policy owner capture the heads, then passed the list to
the stripe owner. BlockC prohibited a return to inline publication
while anyone waited for capacity. SelectC tried to admit a weighted
key and choose its single victim in one policy call.

[Four fresh processes](owner-charges.csv) per cell using the same
ten-writer streams, with no additional timing inside the policy owner.
Each cell shows elapsed and process CPU ns/op.

| Decision | Weighted put | Weighted TTL put | Weighted TTL load |
| --- | ---: | ---: | ---: |
| 0.9.2 | 95.1 / 197 | 121.4 / 249 | 129.4 / 363 |
| Cape | 99.8 / 221 | 129.0 / 278 | 137.5 / 413 |
| PackedC | 108.2 / 231 | 129.2 / 296 | 123.9 / 361 |
| ListsC | 103.1 / 215 | 125.1 / 270 | 123.5 / 366 |
| SeparateC | 100.9 / 207 | 121.2 / 268 | 147.3 / 431 |
| BlockC | 104.9 / 227 | 123.9 / 262 | 137.8 / 395 |
| SelectC | 102.1 / 211 | 130.3 / 279 | 118.6 / 346 |

None improved the target weighted put. SelectC cost extra checks and
duplicated the accounting for positive weights. Its load result needs
an independent control. The gap between 0.9.2 and Cape on weight alone
was smaller here than in the first measurement.

## Is the key busy when the policy is busy?

An older publication can be waiting for policy replay while its key
stripe is uncontested. A producer that wins the stripe can still
use the short publication path and append to the same journal. It
must check its capacity under the stripe lock. A replacement can
require a retirement and admission. A confirmed new put can issue
only an admission. Finishing a synchronous load also has to reserve
space for a possible rollback.

All experiments here start from [LearnNew](read-learning.md). The
[put](slot-put.csv) and [load](slot-load.csv) streams each use four
processes per arm with the short stream protocol above. FreshTwoC
allows a fresh put to claim a buffered stripe with two slots available.
FreshOneC asks for one. NoChargeC checks that the hash is absent before
claiming that single slot. FinishC keeps the original put path but
extends private load completion to buffered stripes. SlotC allows both
using one slot for a put and two for a load.

| Put | Weight, ten | Weighted TTL, ten | Weighted TTL, one |
| --- | ---: | ---: | ---: |
| 0.9.2 | 94.2 / 192 | 127.0 / 270 | 160.5 / 162 |
| LearnNew | 101.4 / 221 | 130.7 / 293 | 147.2 / 149 |
| FreshTwoC | 95.7 / 197 | 116.9 / 250 | 148.4 / 152 |
| FreshOneC | 96.5 / 196 | 113.8 / 236 | 146.9 / 148 |
| NoChargeC | 93.6 / 190 | 112.6 / 239 | 147.7 / 149 |
| SlotC | 96.9 / 197 | 114.9 / 247 | 147.8 / 150 |

| Load | Weight, ten | Weighted TTL, ten | Weighted TTL, one |
| --- | ---: | ---: | ---: |
| 0.9.2 | 126.0 / 404 | 122.0 / 346 | 235.8 / 239 |
| LearnNew | 107.8 / 327 | 118.0 / 345 | 213.9 / 215 |
| FinishC | 117.8 / 379 | 136.8 / 413 | 212.1 / 215 |
| SlotC | 110.8 / 345 | 116.2 / 341 | 213.3 / 215 |
| SelectC, based on Cape | 111.7 / 352 | 123.4 / 372 | 212.2 / 213 |

The earlier improvement for SelectC did not persist. The main
opportunity here was a put that could commit under the key lock
while the policy was busy. The load-only change was slower.

A [separate timed test](slot-saturation.csv) uses ten writers with
weighted TTL. Four processes give 16,777,216 measured transactions
per arm. Rank the pooled calls using the [saturation protocol](stalls.md).
Columns on the right count calls per million.

| Put | ns / CPU ns | p99.9 µs | p99.99 ms | p99.999 ms | >1 ms | >10 ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 0.9.2 | 166 / 483 | 7.17 | 2.16 | 20.31 | 180 | 32 |
| LearnNew | 166 / 517 | 2.29 | 1.75 | 19.85 | 156 | 36 |
| FreshTwoC | 159 / 483 | 1.83 | 1.66 | 20.02 | 140 | 37 |
| NoChargeC | 168 / 494 | 2.29 | 1.75 | 19.88 | 149 | 33 |

The timed stream does not reproduce the full throughput change.
The extreme tail still reaches roughly one 20 ms capacity recheck
interval. The monitor timeout sets no upper bound on latency.

## Is it the key or the journal that is busy?

A stripe with outstanding work can still have a free key monitor and
one spare slot. An absent hash needs just that slot. A replacement
might have to remove an earlier mapping. A load might have to undo its
publication. Both still need room for two changes. A reservation is
valid only inside the stripe lock. There is no permission token that
survives a call to user code.

`PrairieC` uses Cape's write path, with the [read change](read-learning.md)
and a check for entries awaiting admission. `BluffC` permits a fresh put
to append after buffered changes once the hash is known absent. `CrestC`
checks room before probing and lets a private load try the same route
with two slots. Neither permits overtaking an older prefix.

[Steady streams](slot-steady.csv) use three processes per cell, nine
measured rounds after eight warmups and 1,048,576 additions per round.
Numbers are medians of process medians in ns per addition, including
the final cleanup. Twin runs the same 0.9.2 assembly.

| Workers and stream | 0.9.2 | Twin | PrairieC | BluffC | CrestC |
| --- | ---: | ---: | ---: | ---: | ---: |
| One, weighted TTL load | 245.3 | 247.3 | 231.3 | 233.6 | 220.8 |
| Ten, weighted TTL load | 120.7 | 121.5 | 126.7 | 145.9 | 116.4 |
| Ten, weighted put | 92.2 | 100.3 | 98.8 | 93.9 | 93.8 |
| Ten, weighted TTL put | 111.8 | 115.4 | 113.5 | 112.2 | 108.0 |
| Ten, variable put | 132.0 | 134.9 | 134.7 | 130.5 | 124.7 |

The load also changed between PrairieC and BluffC even though their
load protocols were identical. This limits what a single ordering can
tell us about the implementation.

[Same-cache transitions](slot-transitions.csv) use three processes
and five measured rounds after four warmups. First one caller replaces
262,144 entries. Then two or ten callers replace another 262,144 on
the same cache. The original caller handles 8,192 and then 253,952.
Each cell below is elapsed / total process CPU in ns per addition with
weighted TTL.

| Phase | 0.9.2 | PrairieC | BluffC | CrestC |
| --- | ---: | ---: | ---: | ---: |
| Two, load | 188 / 386 | 173 / 354 | 190 / 384 | 179 / 359 |
| Two, put | 120 / 239 | 132 / 299 | 112 / 231 | 132 / 247 |
| Ten, load | 137 / 438 | 139 / 422 | 134 / 390 | 163 / 511 |
| Ten, put | 131 / 297 | 129 / 310 | 121 / 245 | 122 / 260 |
| Back to one after ten, last load phase | 265 / 284 | 254 / 261 | 244 / 254 | 260 / 262 |
| Back to one after ten, last put phase | 187 / 208 | 170 / 180 | 162 / 167 | 166 / 176 |

The burst erased CrestC's steady load lead. The put-only change looked
more promising. A separate [saturated run](slot-overload.csv) pooled
16,777,216 calls per cell across four processes. Time each operation.
The two rightmost columns count calls per million.

| Ten writers | p99.9 µs | p99.99 ms | p99.999 ms | >1 ms | >10 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Load, 0.9.2 | 3.92 | 2.70 | 18.73 | 155 | 35 |
| Load, PrairieC | 2.54 | 1.73 | 20.03 | 126 | 40 |
| Load, BluffC | 2.67 | 2.30 | 20.41 | 138 | 44 |
| Load, CrestC | 2.54 | 1.99 | 20.28 | 126 | 43 |
| Put, 0.9.2 | 2.54 | 1.65 | 20.33 | 155 | 31 |
| Put, PrairieC | 1.92 | 1.63 | 19.75 | 136 | 35 |
| Put, BluffC | 1.92 | 1.62 | 20.04 | 136 | 36 |
| Put, CrestC | 1.75 | 1.48 | 19.75 | 122 | 34 |

The improvement at 1 ms did not consistently carry over to 10 ms.
The steady and transitioning measurements also disagree on which
load path to use. This motivated removing the speculative attempt at
completion entirely.

## A single commit after user code

`TrimC` removes BluffC's speculative key reacquisition at completion.
The common private publication path already takes this key, reserves
space and validates the flight. `PlaceC` also separates the body for
striped caches from the body that can submit a timer or deliver
callbacks. The synchronous caller can select the striped body directly.
[Short streams](publish-controls.csv) keep seven rounds of 524,288
additions after six warmups. Use three processes per cell.

| Workers, weighted TTL load | 0.9.2 | BluffC | CrestC | TrimC | PlaceC |
| --- | ---: | ---: | ---: | ---: | ---: |
| One | 239.9 | 219.0 | 221.4 | 221.7 | 214.0 |
| Ten | 117.1 | 130.4 | 120.6 | 139.8 | 119.4 |

TrimC looked slow with ten steady writers. In the [same-instance
check](publish-recovery.csv), its ten-worker phase took 128 ns/load
and 365 CPU ns/load, compared to 152 and 516 on 0.9.2. A busy stripe
and a busy policy owner are dynamic. Whether an unpublished value
can require delivery outside the stripe is a configuration decision.

`ConvergeC` uses one dispatcher for both sync and completed async
loads. `FixedConfigC` records that decision once during construction.
It can use the key alone when stripes exist and there is no fixed
alarm or eviction listener. A rejected control, `FixedRouteC`, checked
the diagnostics field before initialization. The ten-writer listener
probe failed its callback count. The synchronous load case of
`FreshPublicationDeliversItsOwnEvictionAfterKeyRelease` also failed
on that build and passed with the listener read from builder options.
No timing from the failed configuration enters this comparison.

[Full streams](publish-config.csv) restore nine measured rounds of
1,048,576 additions after eight warmups. Each cell is the median of
three process medians, elapsed / CPU ns per fresh load.

| Workers and stream | 0.9.2 | PlaceC | ConvergeC | FixedConfigC |
| --- | ---: | ---: | ---: | ---: |
| One, weighted TTL | 244 / 245 | 220 / 223 | 235 / 236 | 223 / 223 |
| Ten, weighted TTL | 122 / 344 | 126 / 348 | 120 / 348 | 122 / 328 |
| Ten, weighted | 123 / 386 | 110 / 335 | 105 / 314 | 102 / 315 |
| Ten, eviction callback | 119 / 417 | 124 / 432 | 142 / 518 | 118 / 433 |

[Four processes per transition](publish-turns.csv), weighted TTL
load. Each cell gives elapsed ns / CPU ns / allocated bytes per
addition. The first and last phases use the same thread.

| Phase | 0.9.2 | FixedConfigC |
| --- | ---: | ---: |
| One, before ten | 254 / 258 / 89 | 222 / 229 / 89 |
| Ten | 177 / 516 / 232 | 130 / 383 / 230 |
| Next 8,192 | 272 / 298 / 232 | 247 / 265 / 90 |
| Last 253,952 | 279 / 302 / 232 | 252 / 257 / 91 |
| Two, separate test | 195 / 394 / 232 | 170 / 349 / 229 |

Across the three experiments the identical baseline ranged from 137
to 177 ns in the ten-worker phase. Allocation recovery is more
repeatable than the timing delta. Prefer the fixed decision and
one publication attempt. Keep contention handling in the key and
policy protocols shared by all callers.
