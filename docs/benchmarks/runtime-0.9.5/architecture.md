# One writer, several writers and the handover

A loader can admit a second writer while the first is still inside user
code. A useful fast path therefore needs two independently verified
ownership decisions. Configuration is fixed at construction. The right
to mutate a particular stripe is temporary.

These are local design experiments on the same ten-core M1 Pro. The
target is .NET 10.0.16 Server GC. Ref is 0.9.2, Azure is the 0.9.5
prototype before splitting publication, Sprig the first version of the
stripe path and Alder the version with a new directory growth check.
Each row in the [stream data](strategy-loads.csv) is one process, including
the input binary and raw output hashes. Compare controls **within a batch**.
The tables use medians of process medians in ns/op. Each process keeps
seven rounds after six .NET or twelve Java warmups. The stream starts full,
adds 524,288 unique keys to a 65,536-entry cache with statistics and times
the final cleanup. A code such as `g1cr` denotes get, one writer, weight
plus one-hour TTL and seven recent reads. `p` is put, `x` size, `w`
weight and `0` no reads. The warm stream exercises capacity evictions.
The one-hour TTL does not fire in this test.

## Whose time is measured?

The [Caffeine 3.3.1 implementation](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L2864-L2913)
computes the missing mapping inside the map's compute operation. Its
[write path](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L1638-L1687)
offers maintenance to an executor. Our loader runs outside every cache
lock and detects cycles that cross a flowing ExecutionContext. The
uncontended writer also performs eviction.

The Java 25 control measures elapsed / process CPU with the default
executor (`j`) and with caller execution (`jd`). The latter includes
differences in batching and scheduling. Subtracting the two does not
isolate a lock cost. See batch `CostAll` and the
[stream measurement patch](scaling-cpu.diff).

| One worker | Default | Direct |
| --- | ---: | ---: |
| Size load | 130.5 / 268.8 | 217.4 / 246.3 |
| Weighted load | 138.9 / 262.4 | 221.6 / 233.1 |
| Weighted TTL load | 161.9 / 325.9 | 289.8 / 312.9 |
| Weighted TTL put | 126.7 / 205.2 | 219.8 / 237.1 |
| Weighted TTL load and seven recent reads | 66.0 / 172.4 | 82.4 / 84.9 |

Keep the default executor as the elapsed-time target. Forcing the
writer to evict changes the ranking. Moving work to a pool needs a
separate win on CPU, latency and bounded occupancy.

## What does the synchronous protocol cost?

In `LensStage2`, weighted TTL load cost 251.8 ns and 73.2 B on Azure.
Omitting the logical scope cut it to 208.0 ns and 1.3 B. Freezing the
clock gave 233.2 ns. Waiting until after the callback to install a
mapping, assuming nobody else could enter, gave 206.6 ns. Removing all
three gave 167.9 ns. The deltas overlap. The first control loses
cross-task deadlock detection, the second breaks time accounting and
the third loses single-flight. Deferring the mapping with a discoverable
stripe placeholder (`Park0`) gave 226.5 ns. A change to put alone
(`Seen`) gave 225.4 ns on the same load test. There is no case for
maintaining two places to find a pending load on that evidence.

We also built a [small engine from scratch](FreshKernel.cs) using the
same policy, logical scope, counters and real timestamps. It assumes
one caller, unique keys, successful loads, a directory sized up front
and an ordered queue with no deadline changes. Its extra locks model
cost only. It cannot serve a second caller. With this [separate driver](strategy-kernel.csv)
the reference Sprig run was 238.1 / 167.0 ns for load / put. The small
engine took 119.7 / 71.2 without locks and 138.0 / 80.5 with simulated
key, policy and victim ownership. These are bounds for a different
contract. The driver runs on the main thread and the allocation charge
of its ambient context differs from the worker test.

Reintroducing the real directory and entry gives a different picture.
`FullBillC` keeps the same worker driver, load scope, weight, statistics
and admission policy as the main stream. Each diagnostic row removes
more obligations. None of the reduced variants can replace the engine.

| Control | Load | Put |
| --- | ---: | ---: |
| Alder | 230.7 | 164.2 |
| PopFast, narrow one-victim settlement | 203.0 | 137.2 |
| PressedB, straight-line publication without failure and handover handling | 196.8 | 130.0 |
| PressIndexB, omit the expiration index | 177.1 | 111.5 |
| PressMaskB, power-of-two bins | 174.2 | 112.5 |
| PressThinB, omit read coordination and snapshot checks | 171.4 | 107.5 |
| PressLateB, insert only after the loader | 169.0 | 107.5 |
| PressLastB, remove the ownership rounds | 137.7 | 94.7 |

## Configuration versus contention

The `NewLayout` prototype selected a plan for size, weight, fixed
expiration or both. Generic specialization (`PlanTypes`) took 213.1 ns
on weighted TTL load and 142.3 on put. A flag (`PlanFlag`) took
213.0 and 143.6. The generic version cost 191.4 on size load versus
179.9 for the flag. There was no consistent benefit from four engine
types. These isolated plans assumed no competing owner.

The `FirstLease` experiment let a solitary writer own the whole cache
while inside a critical section. Publication had to re-acquire ownership
after the callback. The first competitor changed the route and a return
to solitary execution required checking all stripes. `LeaseFresh`
improved load from 242.8 to 226.9 and put from 171.0 to 146.1.
A steady ten-worker test also looked positive at 125.6 versus 132.2.

The [same-instance transition test](OwnershipCycles.cs) exposed a
regression. In the ten-writer phase of `LeaseTurns`, two processes
went from 131–135 to 166–178 ns/load. Process CPU rose from 390–446
to 513–619 ns/load. The [phase records](strategy-switching.csv)
show no GC pause in those windows. A global mode transition puts a
shared memory location back in every independent writer's way.
Keep the choice local to the stripe.

Run the transition driver with `9 10 load 0 rate weight-ttl`. Each
round uses one cache through 262,144 additions on one thread, another
262,144 split across ten, then 8,192 and 253,952 on one thread.
Cleanup happens after the final phase. `sample` times each transaction,
including its reads. `rate` omits per-transaction timestamps.
Use a net10.0 console project with implicit usings, nullable enabled
and a reference to the library. For the isolated kernel only, use the
assembly name `LoadingCache.ReadProbe` to access internal policy types,
then run `Product load 13` and `Split load 13` with Server GC enabled.

### Local ownership and a single-victim exchange

Cedar (`19de81649043`) selects the inline path for eligible
configurations at construction. The writer has to obtain an unbuffered
stripe with room for fallback. A synchronous miss leaves a real
placeholder visible to waiters. After the callback, only an unchanged,
unobserved private load can finish directly. A concurrent publisher,
observer, Clear or close goes through the existing arbitration. A writer
that cannot get the policy gate still publishes to its stripe's journal.

When one admission selects one victim, policy can return that identity
to the engine. The fixed index can transfer the occupied position to
the admission under the same policy lock. Lower both applicable bounds
even if the incoming write started earlier than the victim. Deferred
multi-victim callbacks and variable timers keep their own retirement
paths. Test the exchange with an early publisher held across a complete
refill, followed by shortening each clock separately.
The Release core tests passed on Server GC for .NET 8 and 10
(1,550 each). This is an intermediate result.

`CoreRoute` rotated three processes per engine. The remaining
single-writer load gap is substantial. At ten writers elapsed time
alone hides an increase in CPU on the pure load stream.

| Workload | 0.9.2 | Azure | Cedar | Caffeine |
| --- | ---: | ---: | ---: | ---: |
| Size load, one writer | 200.3 | 207.6 | 184.8 | 125.7 |
| Weighted TTL load, one | 236.6 | 239.2 | 206.1 | 144.1 |
| Weighted TTL put, one | 160.3 | 172.0 | 138.6 | 128.7 |
| Weighted TTL load + 7 reads, one | 65.6 | 64.8 | 59.4 | 67.2 |
| Weighted TTL load, ten | 131.4 | 134.2 | 136.2 | 162.2 |
| Weighted TTL put, ten | 117.6 | 119.2 | 106.2 | 141.9 |
| Weighted TTL load + 7 reads, ten | 33.4 | 34.3 | 28.6 | 66.8 |

On pure ten-writer loads, Cedar used 520 CPU ns/op versus 404 on
Azure and 423 on Ref. Its median GC pause charge was 9.4 ns/op
versus 2.8 and 9.2. The median full count rose to 77 from 46 and 48.

A separate [four-process comparison](strategy-batches.csv) splits
the decision by retirement mode. `Writers` transfers a fixed timer
slot only on the immediate path. During journal replay we still group
retirements by victim stripe and remove and insert timer slots as in
0.9.2. `Collector` also routes buffered changes through the old victim
collector. `Target` and `TargetAll` duplicate more of this decision at
the call site. The simpler `Writers` split is in the candidate.

| Weighted TTL | Ref | Azure | Cedar | Writers |
| --- | ---: | ---: | ---: | ---: |
| Load, one, elapsed / CPU | 237.9 / 239.2 | 242.0 / 243.5 | 211.3 / 214.5 | 208.2 / 209.5 |
| Put, one | 160.1 / 161.8 | 173.0 / 175.0 | 140.8 / 142.6 | 141.6 / 143.5 |
| Load, ten | 131.5 / 426.5 | 136.6 / 423.6 | 139.4 / 522.5 | 132.2 / 430.4 |
| Put, ten | 126.8 / 269.6 | 122.9 / 290.8 | 114.4 / 287.9 | 116.1 / 261.3 |

The ten-writer load still saw a median 61.5 full counts on Writers
versus 45 on Ref and 87 on Cedar. Small elapsed differences should be
treated cautiously. The burst and recovery phases matter separately.

`CoreTurns` used eleven rounds per process, dropping five. On the
weighted TTL load stream, Cedar took 213 / 122 / 237 / 245 ns across
the four phases versus 247 / 139 / 262 / 262 on Azure and
240 / 128 / 240 / 279 on Ref. Allocation after the burst was
90.4 versus 90.2 and 232.0 B/load respectively. On mixed load
traffic Cedar took 62 / 29 / 61 / 65 versus 65 / 35 / 62 / 68
on Azure. This driver uses the main thread outside the burst.

[Cold fill](strategy-fill.csv) includes growth, first use and final
cleanup. The [probe](ColdFill.cs) checks each result and reservation
count, then reads back all 65,536 identities. Use `13 10 spread load`
or `13 10 one-stripe load`. The latter routes every hash to the same
stripe while retaining distinct hash codes. Three processes with six
warmups and seven measured rounds put one-writer spread loads at
333 ns versus 327 on Azure. With ten writers they took 545 versus 548.
At one stripe ten writers took 984 versus 1,115 ns. The steady-state
gain on evicting single-writer loads does not extend to every cold fill.

### Reserve at publication

Juniper combines the Writers change with [sketch aging after a large
shrink](recovery.md#the-cost-of-continuing-to-write-after-a-large-shrink).
In [MixJuniper](strategy-recovery.csv) the same cache's ten-writer
load phase cost 152 ns versus 131 on Ref. A journal can be full
when a timed lookup starts. A stale mapping might need removal,
but a **new pending key has nothing to remove**. The stripe owner can
prove there is no matching hash, reserve execution and install the
private identity without asking for policy space. Publication still
reserves room for both admission and rollback. The test
`AFullStripeDelaysPublicationButCanStartAFreshLoad` holds the
consumer across a cursor wrap and verifies that only the loader
can proceed. In the weighted TTL case Juniper stalled with zero
loader calls. The new path ran once and kept the value invisible.

The [repeated transition](strategy-starts.csv) used four processes
per build and eleven rounds per process, dropping the first five.
PineBegin changes the start of the load. PineAll also takes a
buffered stripe directly at publication and put. PineHint skips
the fast path during assistance. PineFix uses a fixed per-stripe
journal and the previous blocking policy. PineWater caches the last
release point on the producer. The final two columns use the
[separate throughput stream](strategy-reservations.csv), three
processes per build, and include final cleanup.

| Weighted TTL load | Initial | Burst elapsed / CPU | First 8,192 | Remainder | Stream 1 | Stream 10 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Ref | 240 | 130 / 383 | 238 | 275 | 244 | 131 |
| Juniper | 218 | 160 / 495 | 235 | 235 | 211 | 136 |
| PineBegin | 213 | 136 / 423 | 227 | 227 | 210 | 123 |
| PineAll | 210 | 121 / 366 | 218 | 222 | 203 | 126 |
| PineHint | 215 | 142 / 437 | 238 | 235 | 220 | 138 |
| PineFix | 224 | 152 / 463 | 236 | 244 | 205 | 131 |
| PineWater | 217 | 139 / 439 | 231 | 235 | 213 | 142 |

Keep the narrower PineBegin change. In [saturated writes](strategy-saturation.csv)
with transaction timing, PineAll increased put time from 148 to
172 ns, CPU from 443 to 525 ns and p99.99 from 1.39 to 1.80 ms
relative to Juniper. Batch `FirstOwner` uses the [continuous replacement
protocol](latency.md#continuous-replacement) with four processes per
build and 16,777,216 measured calls per cell, pooling the upper tails.

| Ten writers, load | ns | CPU ns | p99.9 µs | p99.99 ms | p99.999 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Ref | 194 | 642 | 3.21 | 2.39 | 20.15 |
| Juniper | 187 | 678 | 2.58 | 1.93 | 20.42 |
| PineBegin | 176 | 626 | 2.38 | 1.88 | 20.15 |
| PineAll | 187 | 614 | 2.42 | 1.26 | 20.08 |

In [FirstSwitch](strategy-recovery.csv), load plus seven reads took
61 / 33 / 61 / 66 ns on PineBegin and 68 / 37 / 64 / 69 ns on Ref.
For pure loads, timing each transaction gave a median per-window
p99.9 after the burst of 1.7 / 1.1 µs versus 41 / 39 µs on Ref.
But the in-burst p99.999 rose to 16.36 ms from 10.16 ms. Only two
or three calls per window determine that rank. The longer saturation
run still shows a cluster near 20 ms. There is no general five-nines
latency win.

## Variable deadlines

Caffeine's [read renewal](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L1535-L1558)
can coalesce small extensions. Use the alternating renewal probes to
force actual edits. In [the process data](strategy-expiration.csv)
each process retains nine of seventeen sweeps of 1,048,576 operations.
The Java [CPU patch](resident-cpu.diff) enables a direct executor with
`-Dinline=true`. Both probes check final values and deadlines.
The system-clock results below again show elapsed / CPU in ns/op.

| Operation | Azure | Caffeine | Caffeine direct | DeltaOwner |
| --- | ---: | ---: | ---: | ---: |
| Read and renew | 96.6 / 289.3 | 36.5 / 44.4 | 80.0 / 80.0 | 85.2 / 90.3 |
| Put and renew | 99.7 / 297.1 | 42.1 / 48.1 | 78.4 / 78.3 | 95.9 / 101.7 |

The `DeltaPin` control biases entry ownership toward the first caller.
It still cost 91.8 / 275.2 ns on reads. `DeltaOwner` instead processes
observations on the caller and samples repeated hits. Combining them
gave 84.8 / 86.3. The large CPU difference points at how reads reach
the policy. The [phase-change probes](sweeps.md) constrain any sampling
change. A caller may also reenter, replace the value or let it expire
inside the callback, so the second clock and version checks matter.

### How much feedback reaches Caffeine?

The [instrumented probe](resident-buffer.diff) runs in the cache
package and reads the library's read-buffer write and read totals
before the sweep and after cleanup. Apply it to the original Java
probe instead of the CPU patch. It leaves the Caffeine jar unchanged.
The [measurements](strategy-caffeine-reads.csv) use the same
1,048,576 operations and the same deadline checks. Fractions below
are the range across three process medians, elapsed and CPU are
medians of those medians in ns/op.

| Operation | Default elapsed / CPU | Drained per operation | Direct elapsed / CPU | Drained per operation |
| --- | ---: | ---: | ---: | ---: |
| Read with alternating extension | 36.0 / 41.9 | 2.92–8.94% | 81.6 / 81.5 | 100% |
| Put and renew to ten seconds | 42.9 / 49.9 | 2.89–3.79% | 80.0 / 79.9 | 100% |
| Read with two seconds per sweep | 31.9 / 55.5 | 24.81–30.25% | 69.6 / 69.6 | 100% |

These counters measure policy observations. Each operation still
performed a lookup or update and had to honor the deadline.
The executor changes several costs at once. The difference between
columns cannot be assigned entirely to the number of observations.

### Giving an uncontended reader policy ownership

The reader has already published a valid renewal before it asks for
policy ownership. Two full stripes reported by the same thread can
enable direct recording. A different reader cancels that preference.
A busy policy owner, a maintenance request, a write or a reset takes
precedence. The fast path uses a nonblocking acquisition and rechecks
the reader and mode under the gate. All deadline changes still go
through the original identity, revision, coverage and clock checks.

The [routing experiments](renewal-routing.csv) compare three fresh
processes per build. In Crest, store one bit of deferred hit evidence
in a spare locality stamp. Keep the first observed access, then take
one turn in four per key, crediting a second real hit when present.
Beacon is the integrated version of this experiment. A prior prototype
needed an additional field that cost eight bytes per entry even in
unrelated cache configurations.

| CrestCost | Read elapsed / CPU | Put elapsed / CPU |
| --- | ---: | ---: |
| PineBegin, queued | 95.57 / 289.28 | 101.97 / 305.15 |
| Crest | 76.91 / 77.57 | 86.68 / 89.56 |
| CrestLease, revocable ownership of the entry | 73.75 / 75.47 | 86.99 / 90.56 |
| CrestNoLock, unsafe | 64.89 / 68.34 | 78.07 / 80.15 |
| CrestFloor, unsafe and no policy feedback | 46.29 / 46.69 | 54.16 / 54.68 |

Revocable ownership adds a new handshake to every way of acquiring
the entry for little return. The last two controls would race a put,
a removal or a timer. Neither is a production latency target.

Use [RenewalTurns](RenewalTurns.cs) with `9 10 read rate system`,
`put` and `shared`. Use `clock` in place of `system` to inspect the
complete set between phases. The [handover results](renewal-handover.csv)
keep five rounds after four warmups in each of three processes.
On a single cache, do 524,288 renewals with one caller and another
524,288 with ten, then return to one for 8,192 and 516,096. The last
phase includes cleanup. The system-clock read results are ns/op.

| Build | Initial | Concurrent | First 8,192 | Remainder |
| --- | ---: | ---: | ---: | ---: |
| PineBegin, elapsed | 97.7 | 22.2 | 91.7 | 92.1 |
| Beacon, elapsed | 80.0 | 21.5 | 84.3 | 80.5 |
| PineBegin, CPU | 292.8 | 173.0 | 262.2 | 256.5 |
| Beacon, CPU | 80.6 | 108.9 | 94.7 | 82.0 |

The controlled clock also checks the untouched suffix on a short
return, alternating 90 and 120 second deadlines, exact values, a
miss at deadline equality and eventual physical retirement. The
concurrent part of `shared` allows competing revisions of the same
mapping. Full-ring drops exclude hits coalesced before an offer.
The [admission experiments](renewal-quality.md) check which
observations a reader can combine and how a deadline edit can
skip a turn.

## What a single writer cannot own

The [one-worker trace](strategy-replay.csv) uses the weighted TTL
block replay with a controlled clock. On Zipf and phase, Beacon took
73.64 and 71.39 ns, Ref 103.31 and 90.59, and Caffeine 34.04 and
37.01. All three had 894,058 and 917,612 hits. RoomFill simplified
admission below capacity. RoomClock assumed a custom clock could
take the same route as the system clock. Neither helped. RoomSilent
omitted observations while there was room to grow. It took 62.62
and 59.16 ns but lost training information. Omitting ownership
during expiration (RoomProof) actually failed on phase. After cleanup
there were 32,733 live entries against an estimated 32,746 with no
backlog. That failed process supplies no timing result. One application
thread still has to coexist with maintenance.

In [synchronized expiration](expiration-handover.csv), each process
keeps eight rounds after six warmups. Dew used a narrower retirement
when the policy, key and entry were already owned. Harbor moved the
decision into general expiration. On four processes per arm in
HarborTwin, Dew took 339 ns per weighted TTL load at one writer,
Harbor 366 and the identical controls 356 and 380. At ten writers
Dew cost 698 CPU ns and Harbor 711 against 682 and 669. In HarborCheck
the wider change also raised ten-writer elapsed time from 285 to
308 ns. Reclaim made space ahead of publication in FreshWave.
Allocation fell from 232 to 104 B/load while elapsed time rose
from 358 to 379 ns. Keep the existing retirement boundary.

## Why the direct Java control is sensitive to zero weights

Apply [this CPU patch](block-cpu.diff) to the original
[Java](../weighted-0.9/WeightedReplay.java) and
[.NET](../weighted-0.9/WeightedReplay.cs) block drivers. It times
process CPU across the same worker and cleanup interval as elapsed
time. Run `WeightedReplay zipf.txt 1 weight-ttl 29` both with and
without `-Dinline=true` before the Java class name. Use the canonical
Zipf input, one worker and 20 warmup rounds. For the diagnostic
change only `bucket == 0 ? 0 :` to `bucket == 0 ? 1 :` in the Java
weigher. This changes the total weight. It is not a substitute for
the original workload.

The [three-process control](zero-weight-replay.csv) kept 894,058
hits and 37,716 final entries in all four arms. The weights were
75,289 and 77,673. None of the rounds needed a second drain.

| Caffeine | Original elapsed / CPU | All positive elapsed / CPU |
| --- | ---: | ---: |
| Default executor | 42.66 / 90.86 | 51.22 / 139.28 |
| Direct executor | 916.24 / 917.41 | 79.23 / 79.72 |

The positive-only default varied from 48.58 to 121.88 ns. In a
separate JFR recording (`settings=profile`, ten rounds, original
weights, direct executor), 423 of 724 execution samples on request
threads ended in `evictFromWindow` and 233 in `evictEntries`.
The [window transfer loop](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L689-L737)
walks past zero-weight nodes without moving them. Repeated visits
are consistent with these samples and the weight control. This
explains why the direct control cannot be used to estimate just
the cost of running maintenance on the caller. LoadingCache already
[tracks positive nodes](../../adr/0024-weighted-admission-and-renewal.md).
