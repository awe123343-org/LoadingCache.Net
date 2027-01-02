# Memory recovery under changing load

These observations distinguish payload lifetime, heap commitment and
cgroup usage. A collection after quiescence can test reachability.
It cannot demonstrate that the service survives the next burst.

## Alternating writes, inactivity and simultaneous expiry

[RecoveryCycles](RecoveryCycles.cs) runs on one instance for the whole
process. Use `ttl 65536 10 60 100 768 live`, then `variable` in place
of `ttl`. Both use weight two. Each cycle writes 196,608 distinct keys
on ten threads, goes idle, calls `CleanUp`, then writes 32,768 more
keys on one thread and calls `CleanUp`. Every second cycle, starting
with the first, reduce the weight bound to 2,048 and go idle again.
Advance the application clock five seconds, expire the entire remainder
with repeated bounded cleanups and observe another idle interval. Restore
the bound at the start of the next cycle. No sleeps control correctness.
The live run leaves collection to the runtime.

At each settled boundary check count, weight, removal accounting,
maintenance faults and backlog. Every process below used an isolated
Linux arm64 container on OrbStack, .NET 10.0.12, Server GC, the specified
memory limit with equal memory-plus-swap limit, no network and 10 visible
processors unless indicated. Ref is 0.9.2. Spring includes the admission,
recycling and expiry changes, before the capacity reduction experiment.
Do not compare these wall times directly to the macOS results.

At **320 MiB** all four processes completed 60 cycles, 13,762,560 writes
each. The median idle backlog was zero. The full and reduced cohorts took
512 and eight explicit passes respectively. This test does not enable
the expiration scheduler. Values below are per-process medians across
cycles except for total pause time, which covers instrumented phases.
Three allocation deltas from the process-wide counter were negative.
These runs only establish recovery, timing and GC pauses. A separate
measurement sums writer-local counters.

| Engine | Expiry | Expire 65,536 (ms) | GC pause (s) |
| --- | --- | ---: | ---: |
| Ref | Fixed | 11.2 | 2.09 |
| Spring | Fixed | 12.3 | 2.15 |
| Ref | Variable | 15.5 | 2.04 |
| Spring | Variable | 15.3 | 2.10 |

The peak cgroup reading reached the limit in one successful run.
These observations do not define a safe deployment limit.

### How close to the limit?

The [process ledger](recovery-limits.csv) includes unsuccessful runs.
The `WriterLedger` rows use the current driver and add allocation on the
coordinator to the allocation reported by each writer. They exclude
work on unrelated threads, including pool maintenance. At 320 MiB
with 20 cycles, the following medians include the 768-byte payload
and its array header. The parallel phase includes starting writers.

| B/put | Fixed burst | Fixed single | Variable burst | Variable single |
| --- | ---: | ---: | ---: | ---: |
| Ref | 949 | 936 | 973 | 965 |
| Spring | 945 | 810 | 964 | 952 |

With ten visible CPUs and a **256 MiB** limit, a fixed TTL run on Ref
failed after 54 cycles. The other Ref process and two Spring processes
completed all 60. Keeping the same ten producer threads across cycles
did not prevent failures. One of four Spring processes and three of
four Ref processes exhausted memory with persistent workers. The
runtime reported out of memory with exit code 134. With two CPUs,
ten writers, both expiry modes and both builds, all eight 60-cycle
runs completed. At 320 MiB four additional processes completed ten
cycles with one-second idle intervals.

An independent object graph with 936 allocated bytes per insertion
and an empty cache failed once in three ten-CPU runs. The standalone
[object array](ObjectRing.cs) uses no cache. Run it with
`65536 10 60 100`. All six controls completed, three per CPU setting.
One of the ten-CPU controls also reached the cgroup limit. Execution
under these memory limits depends on the collector, live graph and
allocation pattern. Changing CPU count changes concurrency and the
runtime's heap choices together.

An earlier interrupted series has no complete process manifest.
It included a stop during cycle 55. It is excluded from the counts.
Likewise an earlier object-only control aborted on an invalid
allocation delta. Its exit is excluded from the out-of-memory totals.

## Reachability after a full collection

Use `ttl 65536 10 10 80 768 retained` and its variable counterpart
at 256 MiB. This **separate experiment** forces two collections around
a finalizer wait at each checkpoint. The driver holds weak references
to 224 sampled payloads per cycle and compares their liveness to exact
cache reads after shrink and after expiration. All six processes
completed. All 13,440 empty-state checks found released payloads.

The [individual checkpoints](recovery-heap.csv) report bytes. The table
uses median heap size minus fragmented bytes after the last collection
in MiB, including the rest of the managed process. The two empty columns
separate cycles with and without a prior shrink.

| Engine | Expiry | Full | 1,024 entries | Empty after shrink | Empty from full |
| --- | --- | ---: | ---: | ---: | ---: |
| Ref | Fixed | 61.01 | 2.07 | 1.16 | 2.51 |
| Spring | Fixed | 61.06 | 2.16 | 1.25 | 2.57 |
| Azure | Fixed | 61.07 | 2.16 | 1.25 | 2.57 |
| Ref | Variable | 62.41 | 2.11 | 1.16 | 1.90 |
| Spring | Variable | 62.42 | 2.12 | 1.18 | 1.91 |
| Azure | Variable | 62.43 | 2.20 | 1.25 | 1.92 |

Spring still had about **49–80 MiB committed** at the empty checkpoints
and median process RSS between 109 and 139 MiB. Shrinking before expiry
also reduced retained index storage. Emptying the cache alone does not
reset every high-water allocation.

## Reusing a variable deadline entry

Sunrise includes the resize and fixed alarm changes below. Azure also
allows a variable entry to return to its key stripe when the entry
has no live timer or escaping identity. A detached wheel batch owns
every identity until its last visit. The [container runs](recovery-limits.csv)
use the writer allocation ledger. At 320 MiB over 20 cycles, a variable
cache went from 952 to 809 B/put in the single-writer phase and from
964 to 958 B/put in the burst, including payloads. Fixed expiration
used 806 B/put in both single-writer runs. Azure completed both
60-cycle repeats at 320 MiB. At one point the fixed cache charged the
full cgroup budget. A completed run does not establish headroom.

Three further controls in the same ledger keep ten visible CPUs.
Reusing entries even on buffered stripes (`KeepSlots`) reduced the
320 MiB fixed burst from 939 to 856 allocated B/put. At 256 MiB
the fixed runs finished only 3/20 cycles on Azure and 2/20 with
reuse. Both variable runs finished 20/20. Saving allocation by
changing the reuse rule did not fix the constrained run.

At 256 MiB, setting `DOTNET_GCHeapCount=2` for a diagnostic run
allowed two fixed and two variable processes to finish 30 cycles
each. Fixed runs spent about 1.42 s in GC pauses. In a separate
series with the default heap settings, three fixed Azure runs also
finished 30 cycles each with a median 0.95 s paused. Keeping both
the directory and the fixed index at their larger sizes finished
3/3. Disabling compaction of just one of the structures failed once
in three runs for **each** structure. We cannot attribute failures
to one resize or prescribe a heap count from these trials.

On the Mac, [fresh keys](variable-spares.csv) use the
[short stream](follow-up.md#variable-expiry) and four new processes
per build. The [wave test](variable-waves.csv) kept nine of 15 rounds
per process with 16 waves. Both use .NET 10 Server GC, 65,536 entries
and rotating build order. Values are medians of process medians.

| Case | Workers | Sunrise → Azure ns/op | Sunrise → Azure B/op |
| --- | ---: | ---: | ---: |
| Put | 1 | 226 → 210 | 160 → 2.5 |
| Load | 1 | 275 → 262 | 232 → 74.7 |
| Put | 10 | 144 → 136 | 160 → 159 |
| Load | 10 | 158 → 153 | 232 → 231 |
| Load + seven recent reads | 1 | 99 → 97 | 29 → 29 |
| Weighted wave, put | 1 | 309 → 317 | 174 → 174 |
| Weighted wave, load | 1 | 383 → 406 | 262 → 262 |

Only cold, single-writer streams saw substantial allocation savings.
In particular, a timer batch remains a cost. The ten-writer wave load
had p99.9 of 233 → 263 µs and p99.99 of 4.09 → 4.14 ms. No wave
lost a member of its live cohort.

## Shrinking a live cache

A maximum change used to construct a list containing every victim.
That made a burst of large-object allocations precisely when the
caller was trying to give space back. Thaw links the already detached
nodes through their unused policy links, keeps selection order and
unlinks each before handing it to the engine. Victim tracking now
uses constant extra storage. Resizing the directory and expiry index
still allocates.

[ResizeCost](ResizeCost.cs) isolates the reduction to 1/64 of capacity
and immediately refills with different keys. Use `65536 ttl 15`,
substituting `size` or `variable` and repeating with 262,144.
Size is count-limited. Both expiring caches use weight two. Keep the
last ten rounds of each of three processes in rotating order on
macOS arm64, .NET 10 Server GC. [All 54 processes](recovery-cut.csv)
include CPU, allocations and GC pauses. The last column includes refill
and uses paired times within each round.

| Capacity | Mode | Reduction B, Spring → Thaw | Combined ms, Spring / repeat / Thaw |
| ---: | --- | ---: | ---: |
| 65,536 | Size | 1,068,056 → 19,152 | 9.37 / 8.60 / 9.12 |
| 65,536 | Fixed | 1,078,896 → 29,992 | 24.77 / 25.46 / 11.68 |
| 65,536 | Variable | 1,068,072 → 19,168 | 39.91 / 40.06 / 13.50 |
| 262,144 | Size | 4,244,936 → 50,256 | 38.85 / 36.07 / 36.08 |
| 262,144 | Fixed | 4,288,040 → 93,360 | 53.69 / 52.11 / 51.43 |
| 262,144 | Variable | 4,244,964 → 50,280 | 57.04 / 59.34 / 55.25 |

Allocation fell by 97–99% in all six cases. Timing at 65,536 entries
was sensitive to the process and configuration. In particular the
baseline variable reduction alone sometimes took longer there than
at four times that size. The large time savings in those short runs
should not be projected onto other capacities.

## Time to release an idle cohort

[IdleExpiry](IdleExpiry.cs) uses a clock step to make 65,536 entries of
weight two due at once. It fires the first alarm promptly, leaving
subsequent wakeups to the system timer. Reads already reject expired
entries. This test measures when the cache actually removes them.

On macOS arm64, .NET 10 Server GC, run `65536 ttl 8` and drop three
warmups. Take the median of each process, then of three processes.
Spring and EchoSpring run the same assembly. Sunrise adds bounded
shrink buffering and the alarm change. The idle test never resizes.

| [Idle](idle-fixed.csv) | Alarms | Time to empty (ms) | Process CPU (ms) | Active in callbacks (ms) |
| --- | ---: | ---: | ---: | ---: |
| Spring | 256 | 414.6 | 90.9 | 33.5 |
| Sunrise | 29 | 39.3 | 6.5 | 3.8 |
| EchoSpring | 256 | 406.8 | 86.0 | 33.2 |

Most of the old elapsed time was between wakeups. When fixed expiration
is still behind, the timer tries up to 16 extra passes, releasing the
gate each time. It checks a 250 µs budget between passes, backs off for
capacity waiters and skips this extra work with removal observers or
owned values. A single pass can exceed the budget.

For [traffic during reclamation](alarms-with-traffic.csv), prefill
256 live keys halfway through the lifetime. Give one caller 32,768
scheduled operations, one replacement per seven reads. Use
`65536 ttl 9 100000` and `65536 ttl 9 1000000`. Drop four warmups.
Check for expired removals, retained keys, weight and backlog. The
caller checks occupancy every 16 calls, uses a busy wait for scheduled
arrival and includes final cleanup in elapsed time and CPU.

| Calls/s | Build | Drain (ms) | Through cleanup (ms) | Call p99.9 (µs) | Arrival to result p99.9 (µs) |
| ---: | --- | ---: | ---: | ---: | ---: |
| 100k | Spring / EchoSpring | 326 / 326 | 328 / 328 | 2.6 / 2.4 | 5.2 / 5.2 |
| 100k | Sunrise | 41 | 328 | 4.7 | 5.9 |
| 1M | Spring / EchoSpring | 351 / 346 | 351 / 346 | 5.1 / 2.9 | 15.5 / 15.7 |
| 1M | Sunrise | 44 | 44 | 5.3 | 14.2 |

At 100k/s the alarm work is more concentrated. Faster reclamation
cost about two additional microseconds per call at p99.9. At 1M/s
all callers finish before reclamation. The fixed schedule lasts
32.8 ms there. A shorter process CPU interval is one consequence.

### Let the traffic continue during reclamation

Change only `Requests` in the driver from 32,768 to 524,288.
At one million calls/s the offered interval is 524 ms and covers
reclamation in every arm. The [first comparison](alarms-sustained.csv)
uses nine rounds, dropping four. The [second](alarms-yield.csv)
uses eight, dropping three. The [other rates](alarms-load.csv)
use seven, dropping three. Use three fresh processes with rotating
order. Each cell below shows the median of process medians.

| Calls/s | Build | Drain ms | CPU ms | Call p99.9 µs | Arrival to result p99.9 µs |
| ---: | --- | ---: | ---: | ---: | ---: |
| 1M, first | Spring / repeat | 328 / 326 | 1,064 / 1,071 | 1.6 / 1.4 | 6.5 / 5.5 |
| 1M, first | Sunrise | 42 | 1,066 | 4.5 | 7.4 |
| 1M, second | Spring / repeat | 327 / 327 | 1,071 / 1,045 | 4.3 / 1.8 | 9.3 / 6.8 |
| 1M, second | Sunrise | 41 | 1,053 | 2.0 | 8.9 |
| 1M, second | AllowTwo | 167 | 1,072 | 1.5 | 6.9 |
| 2.5M, first | Spring / repeat | 328 / 329 | 626 / 630 | 1.1 / 1.0 | 7.0 / 6.4 |
| 2.5M, first | Sunrise | 46 | 623 | 0.9 | 8.0 |
| 2.5M, other | Spring / repeat | 328 / 329 | 633 / 624 | 1.0 / 0.9 | 5.5 / 7.6 |
| 2.5M, other | Sunrise | 47 | 622 | 0.8 | 3.5 |
| 2.5M, other | AllowTwo | 170 | 613 | 1.1 | 9.1 |

The time to free entries improved consistently. The latency result
depended on host timing. At 250k/s the two identical assemblies
measured 8 and 37 µs at the arrival percentile. Yielding to pending
policy work after two extra slices (AllowTwo) reduced the duration
of individual alarms. It left entries in memory four times longer
than Sunrise at 1M/s and 2.5M/s and provided no consistent latency
advantage at other rates. OtherDue yields before the first extra
slice and ShortTick limits each extra slice to 32 visits.
Retain the bounded slices for idle reclamation and report the
increased tail risk under load.

## The cost of continuing to write after a large shrink

Shrinking the size bound changes the sketch sample immediately.
At 64 residents it normally takes at most 640 successful increments
to age again. The counter table can still contain 8 MiB of evidence
from the old limit. Repeatedly traversing it dominated high percentiles
long after eviction had finished. Reducing a weight limit alone can
leave the independent resident estimate large.

Larch halves the dense counters in parallel lanes when available and
counts the discarded bits for the same aging correction. Once little
evidence survives a severe reduction, it copies nonempty blocks to
the existing sparse representation. Sparse aging also removes empty
blocks. The [storage thresholds](../../resource-model.md) leave room
to grow. There is no remapping or deliberate loss of history. The
[regression test](../../../tests/LoadingCache.Tests/FrequencySketchRegressionTests.cs)
compares all previously touched hashes at each change of size to an
unpacked model. All 19 tests in that class also passed on .NET 8 and
10 with `DOTNET_EnableHWIntrinsic=0`.

Run [ShrinkChurn](ShrinkChurn.cs) as a console application with
implicit usings and Server GC, for example `1048576 64 65536 12 size`.
It fills one cache, times SetMaximum with cleanup, then times every
put and each window through cleanup. The [NET 10 records](shrink-stream.csv)
use three processes per build and twelve windows of 65,536 writes.
`resizeUs` is the same measurement on every row of a process.
The first two windows are included in **all-in** elapsed time per put
and total counts above 1 ms. The p99.9 column uses a median of the
last ten window percentiles. Live memory is managed process memory
after a final forced collection with the cache kept alive. Each cell
is a median across processes. Values are Cedar → Larch.

| Initial → final, profile | All-in ns/put | Writes >1 ms | Steady p99.9 µs | Live MiB |
| --- | ---: | ---: | ---: | ---: |
| 1,048,576 → 64, size | 4,221 → 704 | 1,228 → 4 | 2,295 → 14.5 | 8.69 → 0.81 |
| 1,048,576 → 1,024, size | 919 → 587 | 77 → 35 | 0.27 → 0.38 | 8.90 → 1.92 |
| 65,536 → 64, TTL | 894 → 595 | 106 → 1 | 146 → 13.9 | 1.20 → 0.84 |
| 1,048,576 → 64, weighted with TTL | 648 → 652 | 0 → 0 | 0.56 → 0.69 | 8.70 → 8.70 |
| 64 → 64, size | 476 → 470 | 1 → 2 | 2.10 → 2.19 | 0.66 → 0.66 |

A few expensive ages remain while the old counters decay. At a target
of 1,024 even the original pauses were too rare to appear at p99.9.
Median steady p99.99 there fell from 1,163 to 147 µs. Reducing a
weight budget preserved the existing count limit and the full table.
SetMaximum itself still takes time proportional to the removals.
At 1,048,576 → 64 the resize including cleanup took 151 → 154 ms.

A [NET 8 check](shrink-stream-net8.csv) used two processes and eight
windows per build. Juniper adds the [retirement split](architecture.md)
to Larch. For the same large size shrink, resize rose from 165 to
191 ms while all-in time fell from 4,385 to 1,023 ns/put, steady
p99.9 from 2,291 to 14.2 µs and the total over 1 ms from 819 to 4.
The constant-size control took 782 → 785 ns/put.

## Shrink and sustained writes on Strand

The [48 process records](candidate-shrink.csv) compare Ref (0.9.2)
with Strand on .NET 10 Server GC using the same ShrinkChurn
protocol. The first batch, SevereQ, has three processes per cell
and 12 windows per process. Resize includes cleanup. All-in time
includes the resize and all measured windows. Steady p99.9 is the
median across the final ten windows and then across processes.

| Initial → final, profile | Resize ms | All-in ns/put | Steady p99.9 µs | Live MiB |
| --- | ---: | ---: | ---: | ---: |
| 1,048,576 → 64, size | 172.61 → 149.88 | 4,311 → 615 | 2,309 → 14.23 | 8.68 → 0.81 |
| 65,536 → 64, TTL | 20.68 → 22.44 | 950 → 598 | 148 → 13.79 | 1.20 → 0.84 |
| 1,048,576 → 64, weighted TTL | 204.00 → 213.34 | 659 → 756 | 0.60 → 0.69 | 8.70 → 8.70 |
| 64 → 64, size | 0.50 → 0.57 | 497 → 487 | 2.15 → 2.40 | 0.66 → 0.66 |

The initial weighted TTL cost rose **14.7%**. To separate resizing
from the smaller steady state, WeightedAfterQ ran four new processes
per build with 64 windows each. Twin is a second 0.9.2 control.
For the same reduction, median resize allocation fell from
16,785,268 to 7,660 bytes. All-in cost was 285 / 254 / 282 ns per
put for Ref / Twin / Strand. Over the final 16 windows the respective
medians were 194 / 184 / 173 ns and p99.9 was 0.36 / 0.30 / 0.31 µs.
The longer workload did not reproduce a sustained slowdown.
The shorter workload still pays for switching capacity.

The two controls and Strand all retained **8.71 MiB** after this
weighted reduction. Starting at 64 instead retained about 0.67 MiB.
These caches keep the original resident ceiling for low and zero
weights. A smaller weight budget alone cannot imply the same
memory recovery as changing a hard count bound.

## Changing pressure on the integrated build

The [phase records](candidate-memory.csv) cover eight Linux arm64
containers with a 320 MiB memory limit and ten CPUs. Use the
RecoveryCycles protocol above with `ttl 65536 10 20 100 768 live`
and `ttl 65536 10 10 80 768 retained`. Repeat with `variable`.
The live data include 4,587,520 writes per process. The retained
data include 2,293,760. Each row summarizes odd or even cycles
separately. The following table uses **cycles without a shrink**,
median of ten cycles per live process, Ref → Strand. B/put covers
the caller and writers, including the payload. Time covers the
whole phase in ms.

| Phase | TTL B/put | TTL ms | Variable B/put | Variable ms |
| --- | ---: | ---: | ---: | ---: |
| Ten writers | 949 → 947 | 102.58 → 95.48 | 973 → 962 | 125.45 → 108.77 |
| One writer | 936 → 806 | 18.80 → 22.11 | 965 → 809 | 21.19 → 23.19 |
| Expire 65,536 keys | — | 10.92 → 11.69 | — | 15.38 → 15.22 |

The quieter phase allocated less while taking longer on both
profiles. After emptying the cache and waiting 100 ms, Strand
still had 215.02 MiB (TTL) and 205.24 MiB (variable) of committed
managed memory. The corresponding Ref values were 186.54 and
204.45 MiB. One process per cell does not establish a steady RSS
or latency improvement.

Forced collection tests answer a different question. At the
post-expiration observation, **zero of 8,960 sampled payloads**
across all four retained processes were alive. After a shrink,
every surviving sample still belonged to the cache. Without shrink,
median empty managed memory on Strand was 2.57 and 1.92 MiB for
TTL and variable expiry. The corresponding committed amounts were
89.51 and 60.40 MiB. The earlier 256 MiB failures still matter.
The 320 MiB tests cannot qualify a tighter container limit.
