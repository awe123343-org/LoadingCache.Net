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
