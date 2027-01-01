# What limited the fast paths

These are diagnostic experiments on intermediate builds with .NET 10
Server GC. A separate endurance process shared the host until the
[isolated comparisons](#isolated-comparisons). See the
[comparison method](method.md) for the final measurements. The controls
isolate costs and trade-offs. Their effects overlap.

## Do both libraries renew on every hit?

The original [resident probe](../weighted-0.9/ResidentExpiry.cs) advances
the test clock by one second per sweep. The callback asks for ten seconds
on every read. At 65,536 entries there are 16 sweeps. Checking only at the
end can hide a skipped extension.

A one-key control with Caffeine 3.3.1 used the same initial duration and
callback. After each `getIfPresent`, query the variable policy for the
remaining duration without reading the value again.

| Clock step in ms | Remaining ms after four successive reads |
| ---------------: | ---------------------------------------- |
|              250 | 9750, 9500, 9250, 9000                   |
|             1000 | 9000, 10000, 9000, 10000                 |
|             1001 | 10000, 10000, 10000, 10000               |
|             2000 | 10000, 10000, 10000, 10000               |

`javap -c -p` on the benchmark JAR's `BoundedLocalCache` shows the
one-second `EXPIRE_TOLERANCE`. For a long duration, the read path can
skip an extension within the tolerance. The callback still runs. Retain
the one-second series for continuity. Compare `read-2s` and `read-edit`
to evaluate the cost when every hit must move the deadline.

LoadingCache checks the value and deadline, invokes the expiry callback
outside locks and revalidates the clock and version before committing.
An extension can reuse an earlier wheel visit. Shortening needs a visit
no later than the new deadline. The hot case avoids a wheel mutation
while still recording the precise deadline.

With the system clock and 65,536 live keys, a single reader took
99.7 ns on an intermediate build. Disabling just the second clock sample
took 75.1 ns. Omitting policy feedback took 68.0 ns. Removing the commit
lock alone took 89.5 ns. These are medians of two processes, last five
of ten rounds each. A callback can block past expiry or replace its
key, and unrelated writers can edit the same deadline. Keep the checks.

Delaying feedback until the admission window filled cut a variable
update cycle from 435 to 354 ns in one process. The counterexample was a
small hot set followed by a moving range. Train on `n/128` keys for `n`
requests, then draw from `n/2` keys starting at `floor(request/4)`.
With n = 8,192 and cleanup every 64 requests the mean hit rate fell
from 56.12% to 52.17% across 13 seeds. With n = 16,384 and ordinary
maintenance the loss was 1.95 points across seven seeds. Reject the delay.

## Which misses matter?

For a heavy candidate with a frequency lead of one and no recent window
reuse, check whether admission would require evicting more than one
positive-weight resident. In that case use the existing tie rule. A
single extra count can be a sketch collision. A lead of two still wins.

As a sensitivity check use the [cost traces](../reuse-0.9.1/PublicShift.cs)
with n = 32,768 and request seeds `897621 + 1427i` for i = 0 through 6.
Run mixed then wide weights. Within each, run `cyclic`, `twoPass`,
`loopScan`, `walk`, `steady`, `return`, `rotating` and `core` with
seeds in increasing order. Use 12 blocks of `4n` and initialise both
policies from the same sequence of seeds, starting at `0x9E3779B9`
and adding that constant modulo 2³² for each new cache. Production
chooses its own seeds. Sample statistics at block boundaries and
reconcile the final weight. The comparison uses the 0.9.1 implementation
and an intermediate 0.9.2 build including the admission change.

| Trace                          | Cleanup  | Request hits before → after | Weight hits before → after |
| ------------------------------ | -------- | --------------------------: | -------------------------: |
| All 16, equal weight per trace | Normal   |             75.10% → 75.67% |            74.27% → 74.55% |
| Wide cycle                     | Normal   |             85.69% → 87.66% |            83.85% → 84.56% |
| Wide loop scan                 | Normal   |             56.73% → 59.10% |            55.09% → 56.39% |
| Mixed two-pass                 | Normal   |             73.73% → 74.44% |            72.09% → 72.61% |
| Mixed two-pass                 | Every 64 |             73.56% → 73.20% |            71.84% → 71.10% |

The wide cycle and wide loop scan improved request hits on all seven
paired seeds with normal maintenance. The former saved 13.8% of misses.
The wide walk lost 0.32 points of request hits and 0.31 points by weight.
Frequent cleanup also changes the opportunities to record reuse.

## Fresh loads and backpressure

On single-writer fresh loads the nearest managed frame was victim
retirement for 21% of worker samples across size, fixed TTL and listener
runs. Duration accounting had 9–12%. Sampling can overrepresent runtime
transitions. The [earlier recursion experiment](../weighted-0.9/controls.md#fresh-loads-and-variable-deadlines)
lost cross-thread cycle detection. Retain logical load scopes.

Shifting admission to the pool looked promising in a short weighted
stream, 387 to 317 ns per fresh load. Across 4,194,304 measured loads in
the continuous writer test it only took elapsed time from 596 to 575 ns.
Process CPU rose from 584 to 958 ns per load and p99.99 from 82.5 to
163 µs. Keep this work on the writer.

With ten weighted writers, EventPipe attributed 30.97 of 34.88 aggregate
monitor wait seconds to full journals in a 5.53 s trace. Allowing one
batch of victim removals to overlap the next policy replay brought that
to 26.27 of 29.39 seconds in 5.13 s. Full-journal waits rose from 11,861
to 18,585 but their p99 fell from 11.49 to 6.05 ms. Neither trace had
lost events or unmatched waits.

In a separate continuous run of 8,388,608 measured loads per arm,
giving queued writers priority over opportunistic drains reduced
p99.99 from 2.89 to 1.32 ms relative to the overlap experiment.
It raised p99.9 from 300 to 584 µs and elapsed cost from 278 to 304 ns.
Reject that preference. Report the full distribution and CPU cost when
evaluating contention changes.

## How much of a slow load is a GC pause?

The [writer diagnostic](../weighted-0.9/WriterControl.cs) times each load
separately. In a diagnostic copy, emit the starting and ending Stopwatch
ticks and round number through an EventSource immediately after a load
exceeds 1 ms. Collect the events and CLR GC and contention events with
EventPipe (runtime keywords `0x4001`, informational). Check that every
slow call has a marker, the trace lost no events, and every contention
start has a stop on the same thread. The table uses one process per row
with ten writers and 4,194,304 measured loads, after six warmup rounds.

Join the tick intervals to the trace on the monotonic clock. Count time
from a `SuspendForGC` start through the corresponding restart end. Omit
other suspensions and subtract the overlapping portions of same-thread
monitor waits before summing wait time. The percentages use cumulative
time **only in loads over 1 ms**. The last column counts calls where
a GC suspension covered more than half of a load over 10 ms.

| Profile      | Build                         | Over 1 ms | Monitor |    GC | GC majority / over 10 ms |
| ------------ | ----------------------------- | --------: | ------: | ----: | -----------------------: |
| Weight       | 0.9.1                         |     2,863 |   94.2% |  4.7% |                    29/41 |
| Weight       | Overlap                       |     1,676 |   89.7% |  8.6% |                    28/28 |
| Weight       | Overlap with a representative |       469 |   63.5% | 34.1% |                    29/29 |
| Weight + TTL | 0.9.1                         |     3,280 |   94.7% |  4.5% |                    28/34 |
| Weight + TTL | Overlap                       |     1,968 |   92.2% |  5.9% |                    19/19 |
| Weight + TTL | Overlap with a representative |       379 |   56.6% | 41.9% |                    29/29 |

Overlap lets the previous writer remove selected victims while the
next writer updates the policy. The third arm also groups writers with
full journals behind one waiting writer until it acquires the policy
lock. The group retries after its representative leaves the lock. In
two untraced processes per arm with weighted writes this brought
p99.99 down from 2.74 to 0.94 ms but raised p99.9 from 279 to 410 µs
and CPU from 1,192 to 1,274 ns/load. A few pauses can affect several
writers, so the last column counts overlapping calls.

Enabling the Workstation entry pool under Server GC cut allocation in
a single-writer weighted stream from 176 to 72 B/load. For ten writers
with weight and TTL, time in GC dropped from 8.85 to 3.77 ns/load,
but elapsed time per load rose from 335 to 397 ns and p99.9 from 527
to 874 µs across 8,388,608 measured loads per arm without overlap. Keep
the collector-specific reuse policy.

## Isolated comparisons

After the endurance process exited, we varied when a blocked writer
could proceed. The control used the core sources from the first pass
through async, expiry and admission, with the capacity estimate enabled.
The same host ran one variant at a time.

### Where to move the directory

The first experiment let each writer move up to 1,024 bins under its
own key lock once the directory reached 32,768 slots. Writers added new
entries to the destination. Readers could still traverse the source
until its last stripe finished. A delayed helper picked up any remaining
stripes. The control transferred bins while holding all key locks.

Four paired processes ran [GrowthStress](GrowthStress.cs) in alternating
order. The table uses the median of the last seven rounds of nine within
each process, then the median across processes. The maximum column is
the median of round maxima.

| Writers | Entries | Transfer   | ns/put | CPU ns/put | p99.9 µs | Maximum ms |
| ------: | ------: | ---------- | -----: | ---------: | -------: | ---------: |
|       1 | 262,144 | All        |    196 |        200 |      0.8 |       2.70 |
|       1 | 262,144 | Per stripe |    221 |        223 |     14.6 |       0.27 |
|       4 | 524,288 | All        |    138 |        430 |     36.9 |       9.31 |
|       4 | 524,288 | Per stripe |    133 |        491 |     49.5 |       2.19 |
|      10 | 262,144 | All        |    146 |        467 |     52.1 |       9.43 |
|      10 | 262,144 | Per stripe |    197 |        625 |    108.7 |      11.72 |

Keep the single transfer. Splitting work spread the cost over more
calls and lost the maximum-latency benefit at ten writers. The capacity
estimate still avoids a second large transfer near the resident limit.

### How long to hold the policy lock

The [writer test](../weighted-0.9/WriterControl.cs) ran all six orders of
the three variants with ten writers. Each row covers 25,165,824 timed
loads. Use the median elapsed cost, mean CPU and pooled latency samples.
The last column counts individual calls exceeding 10 ms.

| Limit        | Retirement                    | ns/load | CPU ns/load | p99.9 µs | p99.99 ms | p99.999 ms | Over 10 ms |
| ------------ | ----------------------------- | ------: | ----------: | -------: | --------: | ---------: | ---------: |
| Size         | Under lock                    |     198 |         725 |       63 |      2.86 |      16.47 |        731 |
| Size         | Overlap                       |     197 |       1,025 |      126 |      2.45 |       7.66 |        156 |
| Size         | Overlap with a representative |     221 |       1,128 |      291 |      0.81 |       4.84 |        160 |
| Weight       | Under lock                    |     188 |         692 |       55 |      2.01 |      18.86 |        724 |
| Weight       | Overlap                       |     200 |       1,028 |      124 |      2.65 |       8.67 |        164 |
| Weight       | Overlap with a representative |     221 |       1,118 |      293 |      0.86 |       5.17 |         79 |
| Weight + TTL | Under lock                    |     199 |         733 |       59 |      1.62 |      21.34 |        849 |
| Weight + TTL | Overlap                       |     213 |       1,068 |      128 |      2.85 |       9.37 |        214 |
| Weight + TTL | Overlap with a representative |     238 |       1,218 |      316 |      0.88 |       5.16 |        186 |

Keep selection and retirement together. Overlap reduced the longest
stalls, but cost at least 41% more CPU and roughly doubled p99.9 on
this host. Grouping waiting writers made both costs higher still.
On the shared host, the difference in CPU cost looked smaller and
fewer calls in the control exceeded 10 ms per million loads.

### When to check for space again

A parked producer can miss several passes that make its stripe writable.
Test a timed attempt to enter the policy lock after releasing the key.
On timeout, check for room and, for the 4 ms variant, wait normally if
the stripe is still full. For the 1 ms variant, retry under key ownership
on every timeout. Each variant still reserves space under the key lock.

Ten weighted writers, 12,582,912 loads per arm in three fresh processes.
The host slowed between experiments. Use the control from this run.

| Wait   | CPU ns/load | p99.9 µs | p99.99 ms | Over 1 ms | Over 5 ms | Over 10 ms |
| ------ | ----------: | -------: | --------: | --------: | --------: | ---------: |
| Normal |         858 |       86 |      4.15 |     3,875 |       984 |        316 |
| 4 ms   |         884 |      153 |      2.32 |     8,816 |       153 |         85 |
| 1 ms   |         915 |      658 |      0.98 |     1,087 |       133 |         81 |

The 1 ms retry shortened the mean of the slowest 0.1% from 1.43 to
0.93 ms but raised the number of calls over 500 µs from about 4,934
to 20,037. For that mean, average the slowest 4,194 calls in each
process and give each process equal weight. The same trade-off recurred
with a fixed TTL.

A second comparison checked once before waiting and once after an
8 ms timeout. Over 16,777,216 weighted loads it cut calls exceeding
10 ms from 404 to 110, but calls exceeding 1 ms rose from 4,184 to
8,050 and elapsed cost rose from 212 to 248 ns/load. Size-only loads
went from 196 to 246 ns/load. Keep normal monitor acquisition and
track the rare long waits separately from the common case.

### Memory pressure during single-writer turnover

The earlier ten-writer experiment ruled out unconditional reuse. A
second experiment allowed a stripe to keep up to eight spares after
one eviction interval with no observed window hits. Switching to a
journal discarded the spares and stopped recycling on that stripe.

Use the [writer diagnostic](../weighted-0.9/WriterControl.cs) with one
worker, 65,536 residents and statistics enabled. Run 42 rounds of
524,288 fresh keys in one cache. For puts, replace each load with
`cache.Put(key, key)` and require zero new misses, starts and successes.
Keep the same eviction, occupancy and backlog checks. Account for key
creation and final cleanup in elapsed time, CPU and allocation. Time
each call from just after key creation for percentiles.

Set `DOTNET_GCHeapHardLimit=10000000` for these .NET 10 Server GC
processes. The setting is hexadecimal. Verify 256 MiB via
`GC.GetGCMemoryInfo().TotalAvailableMemoryBytes`. Drop the first 14
rounds. Within a process, average per-operation costs, take the median
of round percentiles and sum collections. Report the median of three
processes per arm, permanent identities first in each cell.

| Workload          | Elapsed ns |    CPU ns |      B/op | GC pause ns/op |   p99.99 µs |  Gen 2 |
| ----------------- | ---------: | --------: | --------: | -------------: | ----------: | -----: |
| Size put          |  223 → 218 | 274 → 235 |  128 → 25 |     10.7 → 2.4 | 1.65 → 1.00 |  4 → 0 |
| Weight + TTL put  |  287 → 258 | 355 → 274 |  168 → 25 |     12.4 → 2.1 | 2.05 → 1.20 |  9 → 0 |
| Size load         |  342 → 335 | 431 → 405 | 216 → 113 |     17.6 → 9.7 | 4.20 → 2.45 | 12 → 2 |
| Weight + TTL load |  411 → 411 | 520 → 535 | 256 → 113 |    18.4 → 15.3 | 6.00 → 4.95 | 13 → 8 |

Allocation includes 24 bytes per new key. Loads also establish the
logical recursion scope. The change helped puts most under pressure.
In a separate pair of builds with no heap limit, the size put moved
from 216 to 224 ns and p99.99 from 1.45 to 2.00 µs. Weight + TTL put
moved from 274 to 268 ns and p99.99 from 2.60 to 2.25 µs. Lower
allocation does not guarantee a throughput or latency win.

### When to split cancellable waits

One cancellation source can serve several producers. In an early
implementation the fourth distinct source opened up to 16 registration
groups per flight. A second implementation opened the groups on
contention for the initial flight monitor. Neither moves a registered
callback or cancels the backend.

Run [HerdBurst](HerdBurst.cs) with ten workers sharing one source,
16,384 joins per worker, one pending key without expiry or 64 with TTL.
Keep the last six rounds of ten. Use the median of six process medians
per build. Compare source-count activation with contention activation.

| Runtime | Keys |     ns/join | CPU ns/join |     p99.9 µs |   p99.99 ms |
| ------- | ---: | ----------: | ----------: | -----------: | ----------: |
| .NET 10 |    1 |   193 → 177 |   635 → 420 |    188 → 5.9 | 2.10 → 3.75 |
| .NET 10 |   64 | 1,582 → 306 | 1,551 → 755 | 2,529 → 10.4 | 5.75 → 5.01 |
| .NET 8  |    1 |   199 → 177 |   657 → 403 |     56 → 5.7 | 2.31 → 3.74 |
| .NET 8  |   64 | 1,526 → 234 | 1,217 → 344 | 2,556 → 18.7 | 6.00 → 3.71 |

With 64 keys, the two runs of an identical ungrouped .NET 10 build
took 1,612 and 1,624 ns/join. At one key its p99.9 varied from 9.6
to 329 µs. The large gain at 64 keys reproduced on both runtimes.
The single-key p99.9 is noisy and p99.99 increased on both runtimes.
The many-key case allocated 1.18 B/join instead of 0.09. Every
cancellation source still owns its own registration list.

#### Can cancellation alone cause long waits?

Remove the cache from that loop. Give each of ten workers a private
array of registrations. On each operation pick a slot in round-robin
order, unregister its previous callback and call
`token.UnsafeRegister` with a preallocated object and a static callback
that fails the run if invoked. Check that only the first unregister per slot returned false.
Unregister the last callbacks before the workers exit. The common source
is never cancelled. Use 8,192 iterations per worker and the last six of
ten rounds in each of three processes. The table reports medians of
process medians for a single slot per worker.

| Runtime | Token      |  ns/op | CPU ns/op | p99.9 µs | p99.99 µs |
| ------- | ---------- | -----: | --------: | -------: | --------: |
| .NET 10 | Per worker |   8.16 |     54.66 |     0.31 |      0.58 |
| .NET 10 | Shared     | 113.81 |    213.43 |     3.85 |     1,878 |
| .NET 8  | Per worker |   9.87 |     66.33 |     0.35 |      0.71 |
| .NET 8  | Shared     | 127.06 |    242.72 |     5.60 |     2,516 |

Millisecond outliers can occur without any cache activity. The numbers
do not isolate a fixed cost that can be subtracted from cache latency.
On .NET 10 adding a monitor to the shared control reduced p99.99 to
464 µs but raised p99.9 to 155 µs. Retrying with `SpinWait` and no
one-millisecond sleeps raised CPU to 2,035 ns/op. Keep independent
flights separate. Reusing a task without checking its registration
would let a reset token cancel a waiter from an earlier lifetime.

### Counting hot reads under concurrent writes

After a writer drains the journals, a fresh batch on its own stripe is
evidence of overlapping writes. Mark the current protected FIFO span.
On renewal, a mapping that already recorded eight hits counts up to
eight more during the next turn. Later reads can skip the counter
write. This affects policy feedback only.

The ten-worker shared stream used 65,536 residents, seven reads per
addition, six warmup and seven measured rounds of 524,288 additions.
Use the median of three process medians, ns/op. Rotate the builds
between processes. The baseline here is an intermediate 0.9.2 build
with ordinary protected counts. The limits of 15 and 8 apply both to
qualification in the previous turn and to counting in the next.

| Runtime | Workload         | Ordinary |    15 |     8 |
| ------- | ---------------- | -------: | ----: | ----: |
| .NET 10 | Weight put       |    24.56 | 23.33 | 22.03 |
| .NET 10 | Weight + TTL put |    36.21 | 34.60 | 32.28 |
| .NET 10 | Weight load      |    28.43 | 27.20 | 25.41 |
| .NET 8  | Weight put       |    30.04 | 27.66 | 21.89 |
| .NET 8  | Weight + TTL put |    33.49 | 32.74 | 31.15 |
| .NET 8  | Weight load      |    33.24 | 30.90 | 29.61 |

Variation was larger on .NET 8. The three weight put medians at eight
were 21.89, 21.57 and 30.82 ns. A different approach estimated hits
from a thread-local sample. It helped .NET 10 in an earlier comparison
but took .NET 8 weight put from 24.62 to 29.41 ns.

#### Does the counter change which keys survive?

Use twelve blocks of 4n requests with n = 65,536. In the first four
blocks, use a unique key on every eighth request and otherwise pick
uniformly from n/8 hot keys. For the remaining blocks, either alternate
two blocks of a disjoint uniform set of n keys and two of the original
pattern, or move to a fresh hot set of 7n/8 with the same scan. The last
four blocks measure late hits. Use the same request and sketch seeds
for both builds. Concurrent workers take strided slices of each block
and meet at a barrier between blocks.

The table averages 48 paired differences per row in percentage points,
over the two traces, six seeds and four configurations. Use weight two
with and without TTL and the mixed and wide weights of the
[admission comparison](method.md). A/A uses two copies of the control.
The concurrent order varies between runs.

| Workers | Build   |   Hits | Late hits | Weight hits |
| ------: | ------- | -----: | --------: | ----------: |
|       4 | A/A     | +0.010 |    −0.081 |      +0.022 |
|       4 | Limit 8 | −0.051 |    −0.422 |      −0.041 |
|      10 | A/A     | −0.208 |    −0.359 |      −0.208 |
|      10 | Limit 8 | −0.057 |    +0.005 |      −0.026 |

In a separate control, two producers took strict turns of 4,096
requests. An earlier heuristic that sampled on writer changes lost
7.45 points of late hits on the returning trace with request seed
99,193. Reject it. Forcing the eight-hit cap on every eligible renewal
preserved those late hits. Across five paired seeds at weight two with
and without TTL and six more per profile for unit, mixed and wide
weights, the largest loss was 0.125 points overall and 0.374 points
late. The cap never activated for the mixed-weight returning trace
in this last control. Retain the full admission comparison as a
separate check.

## Resident hits with statistics

The first full regression run on `61fee1a` exposed a slowdown on
.NET 10 Server GC. One reader cycled through 1,024 preboxed keys with
statistics enabled. Elapsed cost rose 16.27% and process CPU rose 15.88%
at the median pair. Maximum absolute A/A changes were 0.76% and 1.32%.
The three elapsed increases were 16.27%, 15.62% and 19.36%. With statistics
disabled the median increase was 1.0%.

Both builds recorded a full read buffer on about 98% of hits in this
loop. Most reads therefore counted both a hit and a dropped observation.
After deferring the counter allocation, the ARM64 Tier 1 code acquired
the same array reference twice, once before each atomic addition.

The table shows two more processes in opposite orders per build, using
the same resident profile with JIT disassembly enabled. Each variant
changes one aspect of `61fee1a`.

| Build                                                          | Elapsed ns/hit | CPU ns/hit |
| -------------------------------------------------------------- | -------------: | ---------: |
| 0.9.1                                                          |          18.67 |      26.20 |
| `61fee1a`                                                      |          22.10 |      31.04 |
| Request inlining for the counter update                        |          22.10 |      31.04 |
| Give hits their own increment method                           |          21.87 |      30.72 |
| Restore the eager counters from `2e6a020`                      |          19.54 |      27.52 |
| Keep lazy allocation and load the installed reference directly |          19.54 |      27.40 |

The last change replaced both `ldapur` instructions with `ldr` and kept
both `ldaddal` operations. The [array lifetime](../../concurrency.md)
makes this safe. The full comparison uses that change and runs without
JIT tracing.

## Who pays for an eviction?

Three probes used copies of the core from commit `1cd4eb0`, .NET 10
Server GC and ten workers. They instrument separate parts of the
[writer workload](../weighted-0.9/WriterControl.cs). The instrumented
times do not replace the [final distribution](writer.csv).

### Long calls

Mark each call in thread-local storage when the producer takes
the policy gate voluntarily in `AfterChange`, or reaches
`EnterUnderPressure` while the requested journal lacks space.
Attribute the whole call to pressure when both apply. Record the
number of entries replayed in that call. Use a separate fresh process
per profile and 4,194,304 calls after warmup.

| Profile      | Cause           |     Calls | Replayed entries | Over 10 µs | Over 1 ms | Share of call time |
| ------------ | --------------- | --------: | ---------------: | ---------: | --------: | -----------------: |
| Weight       | Other           | 4,178,574 |                0 |        196 |        33 |                35% |
| Weight       | Voluntary drain |    15,023 |        4,096,856 |     15,015 |         3 |                13% |
| Weight       | Full            |       707 |           71,440 |        707 |       364 |                52% |
| Weight + TTL | Other           | 4,178,196 |                0 |        199 |        31 |                35% |
| Weight + TTL | Voluntary drain |    15,492 |        4,090,889 |     15,489 |         4 |                12% |
| Weight + TTL | Full            |       616 |           78,316 |        616 |       349 |                54% |

A voluntary drain explains 95% of calls over 10 µs with TTL. Over 1 ms,
a full journal accounts for 91%. The time shares sum each thread's
elapsed time, so two threads stalled together count twice.

In a second experiment we capped voluntary work. Rotate through
the stripes until a target of 16 or 64 changes has been captured,
finishing the last stripe. Keep normal drains for saturation and
explicit cleanup. Arm the maintenance timer for any remaining work.

For weight + TTL, each arm used two processes and 8,388,608 timed
loads. CPU is the mean over all calls. p99 is the median of window
percentiles and the later percentiles pool the tail samples.

| Target | CPU ns/load | p99 µs | p99.9 µs | p99.99 ms | Over 1 ms | Over 10 ms |
| ------ | ----------: | -----: | -------: | --------: | --------: | ---------: |
| Normal |         754 |    1.4 |     67.5 |      2.65 |     1,370 |        277 |
| 16     |         970 |    8.7 |    718.9 |      2.28 |     5,440 |         54 |
| 64     |       1,020 |   13.1 |    687.0 |      2.43 |     5,437 |         60 |

Both smaller batches cut the longest stalls, but writers ran out of
space more often. Each change increased CPU and nearly quadrupled
the count of stalls above 1 ms.

### Weighted TTL puts

For fresh puts we timed each nonempty drain under the policy lock.
Two processes per version ran the original 1,048,576 additions per
window at capacity 65,536. The table shows medians across the 18
retained windows. Each phase is divided by entries replayed, while
the first two columns cover all operations.

| Version          | ns/put | CPU ns/put | Capture ns | Replay ns | Retire ns | Changes per drain |
| ---------------- | -----: | ---------: | ---------: | --------: | --------: | ----------------: |
| 0.9.1            |   98.1 |        213 |       1.08 |     65.93 |     26.75 |               610 |
| `1cd4eb0`        |  111.7 |        259 |       0.62 |     75.43 |     24.63 |               536 |
| Separate cursors |  114.0 |        264 |       0.68 |     76.42 |     25.04 |               528 |

Replay includes admission, victim selection and fixed expiration
bookkeeping. Without TTL it took 60.2 and 57.9 ns on 0.9.1 and
`1cd4eb0`. Placing the published batch boundaries in a separate array
and moving victim heads to policy-owned storage had little effect.
Handing a retired mapping's exact slot to a new admission in the
expiry index reduced 118 to 111 ns/put in a separate pair of runs
but left CPU at 262 and 264 ns/put. We kept the dense index.

A six-second macOS stack sample per version found 73% and 74% of
cache samples waiting in `EnterUnderPressure` on an OS condition
variable. These are wall-clock samples. Excluding blocking primitives,
the largest group was `PutCore` on both builds.

## Where the fan-out stalls

A worker issues every request for its batch, completes backend tasks in
reverse key order, then observes clients' tasks in that same order. The
primary latency clock starts at each backend release. A change can shorten
that interval by making callers wait when they register.

To test this, use a copy of [FanBurst](FanBurst.cs) with two extra
timestamps per key. Read the clock before the first `GetAsync` and after
the last `AsTask` in its group. Use the existing timestamp after the last
await for that key as the end of the request. Measure the batch from the
first call for the first key until that key completes last in the loop.
Use a fresh cache for each window. Keep windows 15–24 of three processes
with 65,536 keys, Server GC on .NET 10, a queued backend and separate
tokens. Take the median of the ten window p99.9 values, then the median
of those three process results. All timings below are µs.

| Batch     | Build     | Registration | After release | From first call | Complete batch |
| --------- | --------- | -----------: | ------------: | --------------: | -------------: |
| 8 × 4 × 4 | 0.9.1     |           25 |         1,039 |           1,191 |          1,791 |
| 8 × 4 × 4 | `1cd4eb0` |           16 |         1,141 |           1,144 |          1,498 |
| 8 × 4 × 4 | One slot  |          418 |           299 |           1,008 |          1,588 |
| 8 × 8 × 8 | 0.9.1     |           40 |           752 |           1,118 |          1,902 |
| 8 × 8 × 8 | `1cd4eb0` |           26 |         1,759 |           1,848 |          2,640 |
| 8 × 8 × 8 | One slot  |          228 |         1,084 |           1,901 |          2,547 |

The one-slot experiment let shared load completions consume the last
slot in a stripe's write journal. Their rollback acquires the key
separately. A private installer may still have to roll back under the
same lock. A replacement can retire one identity and publish another.
Both of those paths still reserved two slots. Reducing the shared
reservation saved time after release but delayed the next batch.
Shuffling the key array once with seed 1087 also left the request tail
close on the largest batch, 1,952 vs 1,886 µs.

A separate instrumented run counted ThreadPool work items on the
largest batch. The process went from roughly 590,000 completed items per
window on 0.9.1 to 85,000 on `1cd4eb0`. Reverting the reuse of pending
load observers added about 124 bytes per key without restoring the
previous latency. Resubmitting blocked completions to the global pool
once also failed to help. Request p99.9 went from 2.26 to 2.47 ms in
two processes per build.

### Waiting for space

A writer can fill a journal while another thread is replaying a batch.
In `1cd4eb0` the policy owner freed the next half at capture. A producer that has
already queued on the policy lock can miss several opportunities to
use that space. In a deterministic test we pause a writer after it
detects saturation. A second thread captures and pauses in the first
reconciliation. The previous writer still blocked on that second thread
even with space available.

We compared two ways to reduce this wait. Each row pools two
processes of the ten-worker weighted TTL writer test, 8,388,608 loads
per arm. The limits and the policy were identical.

| Variant   | CPU ns/load | p99.9 µs | p99.99 ms | Over 1 ms | Over 10 ms | Over 50 ms |
| --------- | ----------: | -------: | --------: | --------: | ---------: | ---------: |
| `1cd4eb0` |         757 |     64.6 |      2.63 |     1,345 |        272 |          7 |
| Notify    |         915 |    235.2 |      2.64 |     1,412 |        187 |          0 |
| Poll      |         734 |     59.4 |      0.21 |       357 |        203 |         24 |

- **Notify** let the current helper replay a second batch when a writer
  was waiting. It then signalled the writers sleeping on a separate
  monitor. This also used the one-slot experiment above.
- **Poll** checked the stripe and tried the policy lock for up to 96 µs,
  pausing for 50 spin iterations between checks, then blocked normally.
  It cut the number of pauses over 1 ms, but the time spent in pauses
  over 20 ms more than doubled from 2.30 to 4.77 cumulative seconds.

Neither trade-off worked for a general writer. Giving queued writers
priority over every voluntary drain raised CPU from 836 to 1,460 ns
per load in another two-process comparison. Resubmitting a completed
load to the ThreadPool did not solve the underlying lock wait.

### What a blocked load can do

Commit `eb5461a` samples the journal after dropping the key lock.
If another thread has captured the batch, the writer can retry
immediately. A shared flight gets a second chance after one timed wait
on the policy monitor. If there is still no space, it joins the usual
blocking wait. Neither path widens the journal or skips validation under
the key lock. The one millisecond interval controls one retry.
The total wait can exceed that interval.

The [regression test](../../../tests/LoadingCache.Tests/ConcurrentMutationTests.cs)
pauses an ordinary put or a completion shared by two callers when the
journal fills. The policy thread then captures the batch across a signed
cursor wrap and pauses during replay. Both tests reached the 10 s
watchdog on `1cd4eb0`. On `eb5461a` the put returns
or both load callers receive their result while replay is still paused. Cleanup verifies that the
latest mapping survives.

See [end-to-end fan-out](release.md#fan-out-latency) for the effect
on complete requests, including the time spent registering callers.
The clock for an individual key can include other keys in the batch.
A shorter release-to-observation delay alone would not establish a
faster request.

### Would direct notification help?

Using `eb5461a` as the control, we tried waking blocked completions at capture. One variant tried
to take the key stripe and pulse its waiters. The other published a
separate signal object for each group of waiters. Both still timed out
after one millisecond and rechecked the journal. These .NET 10 controls
use three processes per arm and the [end-to-end clock](method.md#end-to-end-fan-out).
Counts cover 1,966,080 measured keys per row. The backend queues
continuations and caller positions have independent tokens.

| Batch  | On capture   | ns/key | CPU ns/key | p99 µs | p99.9 µs | Over 1 ms |
| ------ | ------------ | -----: | ---------: | -----: | -------: | --------: |
| 8×4×4  | `eb5461a`    |    675 |      4,309 |    188 |      328 |       188 |
| 8×4×4  | Pulse stripe |    790 |      5,118 |    116 |    1,270 |     3,843 |
| 8×4×4  | Group signal |    807 |      4,540 |    126 |      330 |     1,248 |
| 8×8×8  | `eb5461a`    |    814 |      5,938 |    260 |      645 |     1,848 |
| 8×8×8  | Pulse stripe |    846 |      6,435 |    163 |    1,307 |     3,069 |
| 8×8×8  | Group signal |    862 |      6,210 |    175 |    1,552 |     3,443 |
| 16×8×8 | `eb5461a`    |    731 |      5,213 |    416 |    1,117 |     4,559 |
| 16×8×8 | Pulse stripe |    865 |      5,769 |    223 |    3,129 |     6,446 |
| 16×8×8 | Group signal |    947 |      6,115 |    241 |    6,336 |     7,258 |

Both variants improved p99 in every case. Both also used more CPU,
encountered a full journal more often and increased the number of
waits over 1 ms in every case. We kept the single retry.

### Deliver before helping

In a separate three-process comparison, we armed the maintenance timer
and returned shared results before assisting the drain. We tested this
both with normal retirement and with retirement under the original
publication lock. The second option saved 11–15% CPU per key. The
extra handoff state added work to every exit from a key stripe, and
neither version reduced p99 consistently.

| Batch  |          p99 µs |        p99.9 µs |            CPU ns/key |
| ------ | --------------: | --------------: | --------------------: |
| 8×4×4  | 187 / 219 / 205 | 328 / 378 / 368 | 4,429 / 4,240 / 3,781 |
| 8×8×8  | 235 / 276 / 253 | 612 / 956 / 530 | 6,047 / 5,701 / 5,334 |
| 16×8×8 | 379 / 376 / 369 | 772 / 689 / 677 | 5,449 / 4,945 / 4,840 |

Each cell shows the candidate, early delivery and early delivery with
retirement during publication, in that order. These controls use the
same workload and timing rules as the notification experiment.

### Tracking the weighted TTL regression

We checked the [weighted TTL writer regression](release.md#matched-write-controls)
across earlier commits and rebuilt three alternatives against
`eb5461a`. In these historical CSV files 0.9.2 means that commit. The [49 processes](release/earlier/weight-ttl-control.csv) used a
single instrumented driver on .NET 10 Server GC at ten workers. Each
process put 1,048,576 fresh keys per window in a prefilled cache with
room for 65,536 mappings. The weigher returned two and the write TTL
was one hour. We used each process's median over the last nine windows
after eight warmups. For comparison the early column uses warmup
windows three through eight.

| Second block, three processes per row        |   Slots | Early ns/put | ns/put | CPU ns/put | Full journals per window |
| -------------------------------------------- | ------: | -----------: | -----: | ---------: | -----------------------: |
| 0.9.1                                        | 131,392 |        111.9 |  100.6 |      215.5 |                      199 |
| After grouping policy cursors (`bf6e707`)    |  98,752 |        111.8 |  102.5 |      243.6 |                      607 |
| `eb5461a`                                    |  98,752 |        127.0 |  116.1 |      262.8 |                      496 |
| Restore directory size (`table`)             | 131,392 |        123.5 |  116.1 |      263.4 |                      483 |
| Restore weighted read eligibility (`recent`) |  98,752 |        126.6 |  112.0 |      256.3 |                      503 |
| Restore both (`both`)                        | 131,392 |        125.0 |  110.4 |      255.1 |                      496 |

The first block ran two processes per revision. CPU per put increased
in several steps across the directory, expiry and statistics changes.
The intermediate builds span unrelated commits and the readings vary
between blocks. Reverting directory sizing and the eligibility test
together on that build recovered only part of the elapsed gap.
That would also bring back a larger directory. We kept both changes.

In [16 more processes](release/earlier/weight-ttl-runtime.csv) we varied GC
timing and JIT configuration separately. A forced, blocking, compacting
generation 2 collection before warmup window three still left 0.9.2
behind at 120.1 versus 105.7 ns/put. With the original driver and
`DOTNET_TieredCompilation=0`, the gap narrowed to 170.1 versus 161.3
ns/put. That configuration slowed both builds. Each comparison used
four processes per version, alternating which ran first. Neither
control identifies a single cause or changes the recommended runtime
settings.

## Why change the journal grant?

A full journal can block a writer even when another stripe is almost
empty. The [call-level attribution](#long-calls) also found that the
writers volunteering to replay one batch accounted for most stalls
above 10 µs. These are different problems. Trimming each replay made
both worse.

With at least 32 slots per stripe, producers can now use all space
outside the captured and retiring changes. The consumer publishes
the new lower bound **after** retiring victims across all stripes.
Under sustained writes a volunteer may replay up to 32 batches, as
long as its own stripe refills. It returns space after each batch.
Small journals retain the two half-ring grants. On `cabe8b4`, a
synchronous eviction listener ended the assist after one pass.
[Later work](#reusing-an-already-retired-mapping) changed that limit for
buffered size caches.

A larger capture also changes the amount of expiration work due.
With 1,536 entries due, a fixed budget of 1,024 left 512 expired
mappings occupying policy space in both TTL and TTI tests. Reads
already rejected those values. The [regression tests](../../../tests/LoadingCache.Tests/DynamicExpirationTests.cs)
require the expiry work to keep up with a matching publication burst.
The budget now covers the captured prefix, up to 2,048.

### How much work to hand off

Two .NET 10 Server GC processes per arm used ten workers, weight two
and a 20-minute TTL. The put test substitutes `Put(key, key)` for the
load in the [writer driver](../weighted-0.9/WriterControl.cs).
Each row covers 8,388,608 timed calls. The [summary statistics](release/journal-study.csv)
report the median of window costs, process CPU per call and pooled
tails. The combined hash covers each process's CSV digest followed
by the eight retained tail-file digests, concatenated as lowercase
hex in process order.

| Test | Arm                 | ns/call | CPU ns | p99.9 µs | p99.99 ms | Over 1 ms | Over 10 ms |
| ---- | ------------------- | ------: | -----: | -------: | --------: | --------: | ---------: |
| Load | `eb5461a`           |     210 |    807 |    72.88 |      3.58 |     1,677 |        329 |
| Load | Replay              |     193 |    644 |     3.67 |      2.66 |     1,480 |        265 |
| Load | Replay with timeout |     200 |    701 |     3.79 |      5.02 |     2,328 |         60 |
| Put  | `eb5461a`           |     160 |    489 |    48.62 |      1.88 |     1,113 |        216 |
| Put  | Replay              |     169 |    506 |     2.46 |      1.64 |     1,390 |        248 |
| Put  | Replay with timeout |     156 |    453 |     4.75 |      3.45 |     1,769 |         38 |

Replay includes the publication changes below. These prototypes
predate the corrected expiration budget. No entries came due in the
timed intervals. An extra eight-millisecond timed lock attempt and
capacity check reduced the longest stalls but raised p99.99 and the
number of stalls over 1 ms. The chosen design can still concentrate
a lot of work on a few callers. See the [final tails](README.md#long-stalls-during-replacement)
before drawing conclusions about a latency budget.

Three other controls used the same number of calls per arm.

- Starting at half a stripe instead of a quarter raised load p99.9
  from 3.88 to 608 µs. Limiting an assist to four batches when a
  writer was already waiting gave 70.71 µs.
- Waking writers on their own stripe after each grant with a 1 or
  6 ms fallback reduced p99.99 from 3.42 to 0.84 or
  0.95 ms. The cost was over 179 µs at p99.9 against 6.79 µs.
- With 32 stripes in place of 64 the same journal space gave each
  stripe more slots. Weighted TTL load p99.99 fell from 3.57 to
  1.98 ms. But a weighted load followed by seven shared reads took
  25.31 instead of 22.81 ns/op, and CPU went from 106 to 130 ns/op.
  At 16 stripes that stream cost 28.70 ns/op and 158 CPU ns/op.

### What limits weighted puts

We repeated the [phase measurements](#weighted-ttl-puts) for two
processes per arm. The [per-window counters](release/journal-phases.csv)
use medians of 18 windows. The first two columns cover the entire put.
The last three are times per change under the policy lock. A change
can cross several phases. The medians need not add up.

| Ten workers, weight + TTL | ns/put | CPU ns | Full journals | Changes/drain | Replay ns | Retire ns | Total ns |
| ------------------------- | -----: | -----: | ------------: | ------------: | --------: | --------: | -------: |
| 0.9.1                     | 103.87 |    225 |           235 |           604 |     70.58 |     26.45 |    99.58 |
| `eb5461a`                 | 114.10 |    261 |           507 |           528 |     76.68 |     24.86 |   102.31 |
| Replay                    | 117.08 |    248 |           149 |           245 |     79.50 |     27.85 |   109.10 |

The new grant relieved pressure. It also replayed smaller batches.
Replay and retirement alone account for nearly the full elapsed cost.
In [separate runs](release/publication-study.csv) handing off a
victim's exact expiry slot, scheduling only survivors in a second pass
and deferring the journal head update saved at most 4% per put.
None improved weighted TTL loads by 1%. The phase measurements
include instrumentation overhead. Compare the [unmodified streams](README.md#writes-and-fresh-loads)
for net throughput.

## What a synchronous miss has to pay for

On `eb5461a` a single writer loading fresh keys spent 238 ns/load.
Omitting the logical load scope reduced this to 206 ns and saved
72 bytes. Omitting both duration samples gave 207 ns. Omitting both
features gave 167 ns. These controls lose recursive load detection
or statistics.

Instead, an unobserved load that needs no delivery or alarm can finish
under its key once it has the result. A promoted load still completes
through the shared promise outside that lock. On the system clock the
loader and value callbacks end at the timestamp that starts the new
entry's age. Publication waits no longer count towards that successful
private load duration. A custom clock retains its separate sample.

The [paired publication controls](release/publication-study.csv) used
two processes, six warmups and seven measured windows of 524,288
additions each. Median process costs went from 225 to 215 ns for
a plain load, 235 to 217 for weighted loads and 265 to 236 for weight
plus TTL. With seven shared reads, weighted TTL went from 71.52 to
65.70 ns/op. In these files `g` means load and `p` means put.
The worker count precedes `x` for size, `w` for weight or `c` for
weight plus TTL. A trailing `s` adds the shared reads. A trailing
zero means no reads.

## Why retain immediate expiry feedback?

Start with 65,536 resident keys. On each read alternate ten- and
twenty-second deadlines between sweeps. One process per arm kept
the last five of ten windows. A read and update cost 97.7 ns on
`eb5461a`, 93.5 with inline policy recording, 90.3 skipping just
the policy update and 69.5 skipping access feedback entirely. A
separate fixed two-second clock step took 57.8 ns or 34.1 without
feedback. The [expiry controls](release/expiry-study.csv) recorded
no early deadlines. The live clock is checked again because a user
callback can outlive the current deadline.

Pacing replay earlier, once the policy had observed three quarters
of the residents and processed twice the resident count, lowered
the live-clock result from 102.7 to 88.5 ns in two processes per arm.
But it changed which keys survived a working set switch.

Fill 16,384 keys, clean up and read a shuffled permutation 16 times.
Then draw six times that many keys uniformly from a disjoint set of
14,336, inserting each miss. In the weighted case the weight is
`1 + (key & 3)` and the limit is 40,960. The variable case uses a
one-hour duration. With [nine paired seeds](release/expiry-switch.csv)
the mean miss rate rose from 45.48% to 61.74% for weight and from
48.19% to 61.02% for variable expiry. There was considerable variation
between seeds. We kept the existing policy feedback.

### Timing a read renewal

We gave one value a ten-second lifetime. After one second we read it
and advanced the cache clock inside the expiry callback before returning
a new duration. We then queried the remaining time through each policy
API. Both .NET versions agreed at every step. The matching
[regression test](../../../tests/LoadingCache.Tests/ExpirationEngineTests.cs)
also checks the last live tick and cleanup.

| Time inside callback | Returned duration | LoadingCache | Caffeine 3.3.1 |
| -------------------: | ----------------: | -----------: | -------------: |
|                 0 ms |              20 s |    20,000 ms |      20,000 ms |
|               500 ms |               3 s |     3,000 ms |       2,500 ms |
|             8,999 ms |              20 s |    20,000 ms |      11,001 ms |
|             9,000 ms |              20 s |       Absent |      11,000 ms |
|            11,000 ms |              20 s |       Absent |       9,000 ms |

In this test both reads returned the original value. Caffeine applied
the new duration relative to the start of the read. LoadingCache
checked the old deadline at commit, applying the new lifetime only
while the old value was still live. Removing the second clock sample
would change that guarantee.

### Who is waiting after the batch?

We instrumented the same ten-worker load stream at two points.
Each row spans four processes with 16,777,216 timed calls in all.
The [per-window counts](release/owner-delay.csv) classify the
**whole call** by duration. Bucket 0 ends at 10 µs, 1 at 100 µs,
2 at 1 ms and 3 at 10 ms. Bucket 4 is the rest. A blocked call
found its stripe full and eventually acquired the policy lock.
A retry saw space again before acquiring that lock. A volunteer
took the lock opportunistically without encountering a full journal.

| Load         | Commit    | Volunteers over 10 µs | Volunteers over 1 ms | Blocked over 1 ms | Had space¹ | Advanced 32¹ |
| ------------ | --------- | --------------------: | -------------------: | ----------------: | ---------: | -----------: |
| Weight       | `eb5461a` |                60,119 |                   22 |             2,500 |      2,496 |        2,500 |
| Weight       | `cabe8b4` |                 8,809 |                  832 |             1,413 |      1,413 |        1,412 |
| Weight + TTL | `eb5461a` |                60,314 |                   17 |             2,778 |      2,776 |        2,775 |
| Weight + TTL | `cabe8b4` |                 9,494 |                  773 |             1,823 |      1,823 |        1,821 |
| Listener     | `eb5461a` |                62,285 |                   11 |             1,971 |      1,965 |        1,971 |
| Listener     | `cabe8b4` |                54,511 |                   16 |             1,950 |      1,950 |        1,950 |

¹ Of the blocked calls over 1 ms, how many never needed to force a
drain on acquiring the lock, and how many saw the stripe's capacity
cursor advance by at least 32 positions across their waits. We
sampled the capture cursor on `eb5461a` and the release cursor on
`cabe8b4`. This cannot tell when the first usable slot appeared.

On `cabe8b4` the long blocked calls still accounted for 13.88 of
25.49 cumulative seconds in the weighted TTL run. Fewer volunteers
took many more changes each. A lower p99.9 can coexist with a
larger bill for some of those callers.

### What happens if the same caller handles more listener work?

The synchronous eviction listener finishes before its triggering
operation returns. On `cabe8b4`, a voluntary helper with a listener
takes at most one batch. We let it keep helping and staged the
notifications in reusable pages of up to 256 items. Once it collected
1.5 times the journal capacity (or 16 pages) it finished the current
batch and returned to delivery. We released every lock before invoking
callbacks.

Three interleaved processes per build, ten workers and 65,536
residents on .NET 10 Server GC. The throughput column uses the full
streams without per-call clocks. The remaining columns use the
separate continuous writer run, 12,582,912 calls per row.

| Operation | Delivery  |  ns/op | p99.9 µs | p99.99 ms | Over 1 ms | Over 20 ms |
| --------- | --------- | -----: | -------: | --------: | --------: | ---------: |
| Load      | One batch | 114.91 |    64.79 |      1.65 |     1,472 |        112 |
| Load      | Pages     | 123.68 |     3.79 |      2.63 |     1,918 |         54 |
| Put       | One batch |  93.81 |    42.62 |      0.31 |     1,004 |        116 |
| Put       | Pages     | 114.26 |     4.79 |      1.18 |     1,334 |         67 |

The long outliers became less frequent, but both streams lost
throughput and more requests exceeded 1 ms. Shortening delivery to
one journal's worth in a four-process control still raised load time
from 105.80 to 122.71 ns and put time from 91.81 to 103.11 ns.
Delivering callbacks between batches outside the lock and trying
to resume immediately took 125.54 ns/load against 113.36 in two
processes. We dropped both approaches.

### Reusing an already retired mapping

In `68b472b`, an eligible listener can receive a chain of retired
entries. This requires a buffered size cache with stable payloads,
no expiry, no recycling on that stripe and no removal dispatcher.
The owner can keep the batch order without a copied event per key.
It severs the links during delivery outside all engine locks.
Other configurations still capture payloads.

Three interleaved processes per build with the same setup as above
gave the following results. The last columns count the full
12,582,912 calls per row. The throughput and latency runs are separate.

| Operation | Build     |  ns/op | p99.9 µs | p99.99 ms | Over 1 ms | Over 20 ms |
| --------- | --------- | -----: | -------: | --------: | --------: | ---------: |
| Load      | 0.9.1     | 123.56 |   67.750 |     2.623 |     1,970 |        104 |
| Load      | `cabe8b4` | 104.77 |   59.792 |     0.905 |     1,229 |         99 |
| Load      | `68b472b` | 107.85 |    2.750 |     0.996 |     1,258 |         73 |
| Put       | 0.9.1     |  92.66 |   51.458 |     2.531 |     1,881 |         69 |
| Put       | `cabe8b4` |  94.45 |   41.625 |     0.190 |       902 |        106 |
| Put       | `68b472b` |  91.90 |   10.875 |     2.581 |     2,061 |         38 |

Fewer requests handled callbacks. The remaining helpers could run
for longer. On puts the 1 ms count more than doubled from the
previous experimental build, even as the 20 ms count fell.

### Isolating the write regression

We exchanged the capacity grant and voluntary replay rules between
0.9.1 and `cabe8b4`. Each row uses the median of four process
medians on the ten-worker streams. The variants are diagnostic
builds. These runs exercised no deadline crossings.

| Starting source | Replay rules | Size put ns | Weighted TTL put ns | Weighted TTL CPU ns |
| --------------- | ------------ | ----------: | ------------------: | ------------------: |
| 0.9.1           | 0.9.1        |       87.45 |              106.34 |                 222 |
| 0.9.1           | `cabe8b4`    |       95.83 |              104.58 |                 211 |
| `cabe8b4`       | 0.9.1        |       86.49 |              116.08 |                 265 |
| `cabe8b4`       | `cabe8b4`    |       99.87 |              121.03 |                 265 |

The size result followed the replay rules. The weighted TTL CPU
cost followed the rest of the engine. A single change to the
replay interval would leave that second cost in place.

### Can the pool absorb a single writer's cold stream?

We revisited this after the change to private publication in
`cabe8b4`. A cold window has had a full interval of evictions without
a hit in that window. Once cold, these experiments let even a single
producer journal writes. At four pending records on a stripe, one
variant requested normal maintenance. Another queued a work item
to run at most eight drains. Both kept the deadline backstop. Each
row gives the median of two processes on .NET 10 Server GC, six warmup
windows and seven measured windows of 524,288 fresh loads each.

| Keys         | Policy      | ns/load | CPU ns/load | B/load |
| ------------ | ----------- | ------: | ----------: | -----: |
| Size         | Inline      |     212 |         213 |     74 |
| Size         | Coordinator |     188 |         487 |    176 |
| Size         | Worker      |     201 |         468 |    176 |
| Weight + TTL | Inline      |     240 |         244 |     73 |
| Weight + TTL | Coordinator |     210 |         531 |    216 |
| Weight + TTL | Worker      |     206 |         458 |    216 |

A fourth arm let the worker return cold entries for reuse. It took
219 ns and 472 CPU ns per weighted TTL load with 90 B allocated.
Keep inline publication on uncontended stripes. The [earlier executor
control](../weighted-0.9/controls.md#fresh-loads-and-variable-deadlines)
also showed how much the caller's share can change when Caffeine
moves maintenance to a worker.

A separate diagnostic on `cabe8b4` removed the producer's key
locks for reservation and publication and the victim's entry lock.
We used the same two-process protocol with one writer. A plain load
went from 208 to 193 ns and a weighted TTL load from 257 to 232 ns.
The diagnostic allowed no concurrent access. It bounds what we
might save on those locks alone. A real load still has to exclude
invalidation, a competing put and promotion to a shared flight.

### What does the second clock sample protect?

We timed two isolated diagnostic builds against `cabe8b4` on the
live clock. For 65,536 residents, alternating ten and twenty seconds
on each sweep, a read and deadline update took 96.3 ns. Omitting the
entry lock took 86.6 ns. Reusing the pre-callback time for renewal
took 67.7 ns. These are medians of two process medians over the last
five of ten windows. Neither shortcut is safe. A concurrent edit can
otherwise lose its deadline, or a callback can renew a mapping
that expired while it ran.

### Tracking the remaining cost

On `cabe8b4`, we tried the victim's key lock before blocking and timed
the failures. In 18 measured windows with ten writers, 1.06% of
weighted TTL put attempts to retire a stripe encountered a busy lock.
The median wait accounted for 1.48% of retirement time. No single
wait exceeded 100 µs. For loads those figures were 1.19% and 1.60%,
although one wait took 24.43 ms.

In four more processes we offered selected victims to writers already
holding the target stripe while the policy owner processed the
second half of the batch. It still had to finish any leftovers
before releasing journal space. The median weighted TTL put went
from 120.93 to 123.67 ns, and CPU from 255 to 308 ns. Loads went
from 123.99 to 136.88 ns, and CPU from 367 to 472 ns. We dropped
the handoff.

Sending buffered work to the pool in three other variants also
increased the median across two processes per variant. Weighted TTL
puts rose from 125 to 149–158 ns. Loads rose from 127 to 148–164 ns.
A worker could improve one tail percentile while consuming more
CPU and slowing the entire stream.

### Are fixed work assignments distorting the regression?

We recorded a timestamp every 512 operations on `2b235a8` and
0.9.1. In one control the writers owned fixed ranges. In the other
they claimed fresh blocks of 512 keys from a shared counter. The
middle column pair times the work from 10% to 70% complete. The
last pair shows the fraction of time left when one writer remained.
Each row uses the median of 18 measured windows over two processes
per build. Keys have consecutive integer hashes.

| Put                      | Assignment | ns, 0.9.1 | ns, 2b235a8 | Middle, 0.9.1 | Middle, 2b235a8 | Solo, 0.9.1 | Solo, 2b235a8 |
| ------------------------ | ---------- | --------: | ----------: | ------------: | --------------: | ----------: | ------------: |
| Weight + TTL, 2 threads  | Fixed      |     102.7 |       139.0 |          99.7 |           128.5 |        2.6% |         13.8% |
| Weight + TTL, 2 threads  | Blocks     |     100.4 |       138.5 |          97.8 |           128.4 |       <0.1% |         <0.1% |
| Weight + TTL, 10 threads | Fixed      |     103.0 |       120.5 |         101.2 |           118.0 |        2.5% |          1.1% |
| Weight + TTL, 10 threads | Blocks     |     103.7 |       119.6 |         101.1 |           118.9 |        0.1% |          0.1% |
| Size, 10 threads         | Fixed      |      86.6 |        99.6 |          83.6 |            96.2 |        1.6% |          2.9% |
| Size, 10 threads         | Blocks     |      84.8 |       100.9 |          83.7 |            99.5 |        0.1% |          0.1% |

The gap was already present in the middle of the run. Redistributing
the calls eliminated most of the imbalance at the end while leaving
the elapsed cost almost unchanged.

Separately, changing only the hash from consecutive integers to a
mixed hash produced 137.4 and 149.1 ns/put on the two versions at
ten writers with weight and TTL, and 115.5 and 111.0 ns for size.
For the corresponding consecutive hashes, weight and TTL took
99.9 and 118.6 ns. We used two processes with mixed hashes and three
with consecutive hashes. The distribution matters, and the regression
on consecutive keys is real.

### Where do the extra nanoseconds go?

We timed the policy phases for weighted TTL with 65,536 residents.
These are medians of 18 measured windows over two processes. Times
are ns per journal change. Capturing the journals itself took less
than 2 ns per change in these put runs.

| Writers | Revision  | Changes per batch | Replay | Retire |
| ------: | --------- | ----------------: | -----: | -----: |
|       2 | 0.9.1     |               610 |   67.3 |   26.6 |
|       2 | `2b235a8` |               213 |   88.7 |   29.7 |
|      10 | 0.9.1     |               612 |   72.0 |   27.0 |
|      10 | `2b235a8` |               343 |   84.0 |   28.2 |

When one writer had to use the journal, including the initial fill
in the instrumentation, it replayed batches of about 430 changes
on both revisions. Replay took 63.0 and 58.9 ns per change respectively.
The extra cost appears when the work moves between writers.

We asked the owner to start at 12 pending changes on its stripe
and continue at seven, up from eight and one. At ten writers,
batches grew to 631 changes and replay fell to 75.5 ns/change.
In a separate comparison without the phase timers the same change
slowed ten-writer weighted TTL loads from 121 to 145 ns. The median
count of full journals per window rose from 62 to 891. We kept the
earlier start. Disabling the maintenance backstop entirely as a
diagnostic moved puts from 119.8 to 119.7 ns, so we kept the timer too.

### What needs a second directory search?

A miss can race with a new mapping for the same key. Even after
a full search, a second lookup under the key is necessary. Prepending
to a collision chain changes no unlink counter. Once the writer owns
the key, though, unlink, replacement of the identity and directory
transfer cannot interrupt that search. An ordinary walk from the
current head suffices. The writer can retain a match directly. The
[collision test](../../../tests/LoadingCache.Tests/EntryDirectoryTests.cs)
pauses a put, synchronous miss or async miss in the old chain and
installs an equivalent key before the operation takes ownership.

For the following comparison, one process runs eight warmup and
nine measured windows of 1,048,576 additions each. Costs in ns/op
are medians of three process medians per column with consecutive
integer hashes. The last column applies only the shorter locked
search to `2b235a8`.

| Operation         | Writers |  0.9.1 | `2b235a8` | Locked search |
| ----------------- | ------: | -----: | --------: | ------------: |
| Weighted TTL load |       1 | 269.33 |    253.12 |        240.75 |
| Weighted TTL load |      10 | 147.70 |    137.16 |        134.77 |
| Weighted TTL put  |       2 |  97.22 |    124.44 |        116.79 |
| Weighted TTL put  |      10 | 103.12 |    120.32 |        113.06 |
| Size put          |      10 |  88.27 |    102.67 |         97.18 |

With a mixed hash the two-process comparison for weighted TTL
puts at ten writers was 149.49, 135.71 and 139.96 ns respectively.
The change helped more with consecutive hashes. The 0.9.1 control
itself ranged from 134 to 165 ns on the mixed hash. At two writers,
the same comparison gave 164.24, 179.94 and 179.08 ns.

A further prototype tracked a revision on insertions too, so that
some misses could skip the locked search. In a separate two-process
control it moved plain loads from 211 to 209 ns with one writer
and weighted TTL puts from 115 to 123 ns with ten writers. We
kept the second search.

### When can a writer give up the policy lock?

The caller doing eviction can finish one load very late, then
postpone every request queued behind it. A closed loop only
samples the first delay. We instrumented `ed5dfae` to record the
start and end of each replay, the number of changes captured,
the refill on the calling stripe and the number of producers
waiting to acquire the policy lock after exhausting their grant.
The trace uses preallocated storage and writes the samples on
disposal. Its timings are diagnostic.

Two processes per cell ran ten workers, with weight two,
a 20-minute TTL and 65,536 resident keys. The [writer test](../weighted-0.9/WriterControl.cs)
ran at saturation. The [scheduled test](method.md#scheduled-writes)
offered three million requests per second in groups of 64.
The table includes only voluntary turns, which start when a
producer can immediately take the lock. A turn can span many
batches. The last column weights each turn by elapsed time.

| Stream          | Turns per million | Median batches | Batches ending with waiters | Time in turns with any waiters |
| --------------- | ----------------: | -------------: | --------------------------: | -----------------------------: |
| Load, saturated |               620 |              4 |                         87% |                            91% |
| Load, scheduled |               513 |              6 |                         19% |                            25% |
| Put, saturated  |               483 |              3 |                         83% |                            89% |
| Put, scheduled  |               760 |              5 |                          7% |                            11% |

In the scheduled put test the median batch captured 187 changes.
It still took a median of 12 batches to finish turns over 500 µs.
In the saturated put test the corresponding figures were 254 and 26. A handful of changes on one stripe can keep a caller in the
loop even after the other producers have gone idle.

To separate this from the throughput regression we recorded a
second trace, using the sequential keys of the stream test and
one process per case. With two writers and weight plus TTL, just
1% of voluntary put batches ended with a waiter. The third and
later batches of a turn handled 73% of changes, with 178 changes
per batch at the median. With ten writers those numbers became
90%, 82% and 206. Parking alone cannot explain the two-writer cost.

We tried three different ways to change that balance. In each
comparison we retained the original capacity and admission rules.

- Reading the next stripe's entries before replaying the current
  one raised the ten-writer weighted TTL put cost from 111 to
  119 ns. Limiting voluntary work to two journals of changes
  reduced the put tail but raised plain load p99.99 from 1.53
  to 2.93 ms. Three journals still took 2.49 ms.
- Letting followers recheck their stripe after one millisecond
  when four producers already waited for the lock reduced weighted
  TTL loads over 10 ms from 268 to 90 out of 8,388,608. It also
  raised p99.9 from 3 to 66 µs and the count over 1 ms from
  1,442 to 4,259.
- After two batches, stopping when the initiating stripe had
  fewer than four new changes and no producer was waiting helped
  scheduled writes. Load p99.9 fell from 3.88 to 1.89 ms and
  put p99.9 from 2.50 to 1.52 ms. The direction held at burst
  widths 32 and 128. But over 16,777,216 saturated weighted TTL
  loads the number taking over 10 µs rose from 874 to 995 per
  million, moving p99.9 from 3.4 to 9.4 µs. For plain puts it rose
  from 738 to 999 per million. A percentile near this boundary
  is sensitive to small shifts in the number of slow calls.

The [saturated controls](release/volunteers.csv) pool the upper
8,192 latencies per window, checking that every cutoff is under
both 10 µs and the reported p99.9. The input hash covers the CSV
and eight retained tail-file digests in process order, as in the
earlier journal study. The [scheduled controls](release/offered.csv)
use the same ten-lane arrival pattern and an adjustable burst
width with 3,000,000 requests/s. Each process has eight measured
windows. The input hash covers the process CSV digests in order.
Both controls use window medians across a block for time per request.
Each comparison uses its own reference. In the follow-up the half-
journal variant reused the four-batch reference runs.

A minimum of four full passes before yielding to a quiet queue
cut the scheduled put tail. Saturated puts took over 10 µs about
1,059 times per million against 862. Requiring the volunteer to
process at least half the total buffer capacity instead reduced this
cost on plain puts, but still raised weighted TTL put p99.9 from
3.2 to 11 µs. These rules also affected lightly loaded writers.
In three pairs, two workers loading fresh keys with weight and
TTL took 161.6 ns on `ed5dfae` and 175.8 ns with the four-pass rule.

After one initial drain, a helper can instead measure the time it
spends on extra batches. We tried returning after 250 µs at the
next batch boundary. Under saturation, p99.9 rose to 15–27 µs in
all five workloads. More than 1,000 calls per million were over
10 µs. Frequent handoffs delayed producers waiting on capacity.

We kept the 32-pass maximum. Producers that run out of space now
increment a counter immediately before the blocking acquisition
and decrement it on exit from that acquisition. While it is nonzero
the owner may keep serving refills beyond the time budget. A late
increment can only change which writer drains next. A producer
still needs a grant under the key lock. Small journals keep one
pass. Synchronous listeners keep their own limit so callback
delivery stays independent of this clock.

The **clock** comparison covered 16,777,216 saturated calls per
cell. With the counter, p99.9 was 2.9–3.6 µs, compared with
2.6–3.4 on `ed5dfae`. Median time per call changed by −4% to +4%.
In scheduled traffic the median window p99.9 across three
processes changed as follows, in milliseconds from arrival.

| Requests per group | Load before | Load after | Put before | Put after |
| -----------------: | ----------: | ---------: | ---------: | --------: |
|                 32 |        4.54 |       3.78 |       3.24 |      2.43 |
|                 64 |        4.25 |       2.77 |       2.70 |      1.61 |
|                128 |        2.94 |       1.84 |       1.81 |      0.94 |

Extreme stalls remained. In the 64-request test the number of puts
over 10 ms increased from 52,750 to 178,258 out of 7,864,320.
It decreased with both other group sizes. Saturated weighted TTL
put p99.99 rose from 1.47 to 1.63 ms. A single batch can run past
the budget and a full journal can still block a writer.

The **integration** block repeats the comparison using the maintenance
clock and branch order of the combined implementation. With 64
arrivals per group, load p99.9 fell from 3.73 to 2.69 ms and put
from 2.40 to 1.67 ms. All 329,274 loads over 10 ms fell in the six
windows containing GC pauses. One of 21 put windows with no
recorded pause contributed 95,326 of the 148,066 slow puts. For
that window the longest call lasted 20.1 ms and the largest
dispatch delay was 1.9 ms. We found no single explanation for
all these stalls.

The separate [four-process comparison before this change](release/before-arrivals.csv)
used the same schedule and a duplicate of `ed5dfae`. At three
million requests/s, the median window put p99.9 was 1.31 ms on
0.9.1, 2.84 on `ed5dfae` and 2.51 on its duplicate. The last
two had 216,996 and 74,889 puts over 10 ms respectively. The
[final comparison](release.md#latency-under-scheduled-writes) also
retains enough raw samples per window to compute the exact
percentiles across all requests.

### When to take the next journal batch

The [phase timings](#where-do-the-extra-nanoseconds-go) showed that
replay cost more per change in smaller batches. We kept the normal
threshold, admission policy and space limit and let producers add
changes while earlier stripes were being drained. One build sampled
each tail only when it reached that stripe. Another froze the tails
at the usual time and took a second set of changes before finishing
the batch. Both diagnostics used long deadlines. Neither was designed
to measure behavior at an expiry boundary.

At ten writers, weight plus TTL appeared to improve with either
change. We repeated just that put test with a second copy of the
unmodified candidate. Columns give median process ns/put, CPU
ns/put and full journals per measured window. The [46 process
records](release/capture.csv) include two rounds across five streams
and four rounds on the repeated case.

| Capture     | Initial | Repeat |    CPU |   Full |
| ----------- | ------: | -----: | -----: | -----: |
| 5fcdd6a     |  126.34 | 115.45 | 239.33 |  79.50 |
| Duplicate   |       — | 120.17 | 244.66 |  74.00 |
| Per stripe  |  110.45 | 114.93 | 226.81 | 140.50 |
| Second pass |  110.48 | 117.34 | 230.69 | 186.00 |

The repeat showed less separation between either experiment and
the candidate than between identical builds. Both experiments
filled journals more often. Keep one snapshot at the start of a
batch so expiry and replay work from the same captured changes.
