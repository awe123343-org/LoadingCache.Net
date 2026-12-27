# Server GC follow-up experiments

[Decision](README.md) · [Original results](server-results.md) · [Protocol](server-method.md)

These separate probes investigate the larger gaps and regressions in
the matrix. They leave the original process medians intact. The default
.NET runtime below is 10.0.16. All .NET processes require Server GC.

## One writer and long-lived data

The [TTL lifetime control](server-method.md#single-writer-ttl-over-a-cache-lifetime)
loads fresh keys for 14 windows without requesting collection. The
first six windows warm up each [process](server-lifetime.csv). Time
pairs give **elapsed / process CPU** in ns/load. The pause column is
ns/load. Fresh caches restart each window. Continuous caches retain the
same capacity and policy state across windows.

| Keys      | Cache      |           0.7 |           0.8 | Change |      Caffeine | Caffeine direct | 0.8 GC pause |
| --------- | ---------- | ------------: | ------------: | -----: | ------------: | --------------: | -----------: |
| Retained  | Fresh      | 333.6 / 565.3 | 331.8 / 550.6 |  -0.5% | 159.8 / 341.3 |   264.8 / 287.2 |         38.4 |
| Retained  | Continuous | 345.5 / 519.2 | 303.9 / 352.7 | -12.0% | 187.0 / 388.5 |   276.4 / 290.2 |         16.4 |
| Streaming | Fresh      | 311.8 / 368.4 | 299.4 / 364.1 |  -4.0% | 157.1 / 331.4 |   262.3 / 290.5 |         16.6 |
| Streaming | Continuous | 329.7 / 417.9 | 306.0 / 376.8 |  -7.2% | 145.0 / 315.8 |   270.9 / 303.0 |         16.8 |

In the continuous case with caller-created keys, all three .NET 10 pairs
improved, by 6.4–8.0%. The candidate used 368 B/load including the key,
down from 380. The pause counter fell from 22.9 to 16.8 ns/load. The
remaining gap to Caffeine was 161 ns/load. Making the JVM writer run its
own maintenance reduced that gap to 35 ns/load. The executor change
also changes batching and temporary occupancy. It cannot assign the
difference to one function. Keep default Caffeine as the target.

With all keys retained and a continuous cache, Caffeine used more CPU
than the candidate while returning sooner. With keys created on demand,
Caffeine won on both elapsed and CPU. Server GC did not reproduce the
[Workstation reversal](checks.md#keeping-the-cache-versus-keeping-the-keys)
between rebuilding the cache and retaining it. On .NET 10 the three
pairs with a rebuilt cache and retained keys ranged from −3.2% to +2.1%.

## Where writers wait

Nine [EventPipe profiles](server-profile.csv) used the same .NET 10
commands as the main comparisons. Capture one process per row with
`DOTNET_gcServer=1 dotnet-trace collect --profile dotnet-sampled-thread-time --providers Microsoft-Windows-DotNETRuntime:0x4001:5`.
Use the [same contention attribution](method.md#what-happened-under-pressure)
as for shared reads. Match each stop to the start on the same thread.
All profiles had zero lost events and zero unmatched contention events.
These diagnostics include startup, seed writes, warmups and final
cleanup. Keep them separate from the elapsed comparisons.

For ten writers loading fresh **weighted** keys without reads, the
[full-journal fallback](../../../src/LoadingCache/EngineMutations.cs)
releases its key stripe and waits for the policy gate before retrying.
The following totals sum the waits across threads. Percentiles refer
only to contended monitor acquisitions in `EnterUnderPressure`.

| Build | Trace time | All waits | Waits in fallback | Time in fallback |     p50 |      p99 |
| ----- | ---------: | --------: | ----------------: | ---------------: | ------: | -------: |
| 0.7   |     5.23 s |   28.09 s |            12,897 |          24.88 s | 1.49 ms |  8.01 ms |
| 0.8   |     4.82 s |   26.91 s |             6,623 |          24.04 s | 2.17 ms | 20.32 ms |

The number of stalls halved, but the fallback still accounted for
89% of cumulative monitor wait. The 0.8 trace even ended sooner than
0.7. This identifies where writers block. A single profiled pair cannot
assign the uninstrumented regression to that code. Inspect how much
work each drainer takes before blocked writers can resume, and measure
both writer latency and temporary overshoot.

The one-writer streams recorded at most one contended monitor
acquisition each. They still ran policy work on the calling thread.
For a plain load, 626 of 2,841 worker samples included
`RetireVictims`. For a plain put the count was 499 of 1,635. For
variable-expiry updates, 190 of 1,294 scenario samples included
`CaptureMutationSnapshot` and 627 included `TryApplyMutation`.
Check the cost of synchronizing and validating a mutation twice while
keeping callbacks outside the lock.

Sample counts use resolved stacks after the first 500 ms, selecting
the stream worker lambda or the scenario's `RunAsync`. A stack may
include several methods. The sampler frequently stops at runtime
helpers and includes blocked threads, so these counts cannot estimate
CPU percentages. The allocation columns count `GCAllocationTick`
events among the top 20 types. Trace sampling found execution context
and single-value async-local allocations during plain loads. In the
unprofiled stream a load allocated 72 B more than a put. Preserve the
logical load chain when investigating those allocations.

## Updating a global duration

The [follow-up](fixed-expiration.md) repeats this control after replacing
the full rescan. The table here records the original baseline.

The main runtime-expiry and runtime-access cycles change the policy
twice for one key. To measure how the change scales, fix capacity at
65,536, leave the manual clock at zero and populate one, 1,024 or
65,536 entries. Alternate a one-minute and a two-minute duration,
calling cleanup after every change. The second arm calls cleanup alone.
Reverse the order of the arms each round. All entries stay live throughout
timing. Compare **ns per change through cleanup** and .NET bytes/change.
The cleanup-only column is the .NET 10 candidate.

| Policy | Residents |    0.7 ns |    0.8 ns |   0.8 B | Cleanup alone, ns | Caffeine ns | 0.8 on .NET 8, ns |
| ------ | --------- | --------: | --------: | ------: | ----------------: | ----------: | ----------------: |
| TTL    | 1         |       419 |       820 |     104 |               266 |         178 |               849 |
| TTL    | 1,024     |    59,450 |    52,497 |   8,288 |               297 |         179 |            60,263 |
| TTL    | 65,536    | 7,710,979 | 6,897,544 | 524,384 |               265 |         186 |         7,545,214 |
| TTI    | 1         |       415 |       836 |     104 |               293 |         200 |               844 |
| TTI    | 1,024     |    59,236 |    51,951 |   8,288 |               294 |         214 |            59,517 |
| TTI    | 65,536    | 7,583,743 | 7,203,014 | 524,384 |               269 |         202 |         7,480,357 |

The [setter at 86e62d4](https://github.com/awe123343-org/LoadingCache.Net/blob/86e62d43d4bf787ff2fa107f723c2d2a2525e4c6/src/LoadingCache/EngineExpiration.cs) takes
[exclusive ownership](../../../src/LoadingCache/EngineMutations.cs),
publishes the new deadline bounds and reschedules the full directory.
The [snapshot](../../../src/LoadingCache/EngineReferences.cs) alone
needs 524,288 bytes of references at 65,536 entries. Changing policy
blocks independent mutations while this work runs. The earlier release
also scans the table. The [ordinary fixed-expiry hits](server-results.md#resident-lookups)
do not invoke this setter.

Use the [C# control](DurationControl.cs) in a Release console project
targeting .NET 8 or 10 with implicit usings and the frozen library.
Compile the [Java control](DurationControl.java) against the Caffeine
jar as for the TTL lifetime experiment. Both accept `ttl` or `tti`
and the resident count. Run three processes per cell, eight warmups and
nine measured intervals of at least 100 ms per arm. The [process medians](server-duration.csv)
include the number of calls contributing to each result.

Outside timing the clock advances 90 seconds. All identities must still
be accessible under two minutes, and every lookup must miss immediately
after shrinking to a minute. Finally, all physical entries must retire
with the correct statistics. The initial Java control assumed
one final cleanup would suffice. A 65,536-entry TTL process passed all
lookup checks but failed that last assertion. Holding executor tasks in
a diagnostic reproduced 64,536 remaining entries after the first drain
and 65 additional passes for both TTL and TTI. Caffeine 3.3.1 limits
expiry work per pass. The corrected post-check loops with a bound and
requires exact retirement. All 18 Java processes use that check. The
38 completed .NET processes kept their original, hash-verified drivers.
One final TTI process needed 60 explicit passes after the last lookups.
Every passing process met the full count check. Only the verification
after the timed samples changed.

## Weighted recent-key reads

A weighted stream with one writer took 73.41 ns/op for a put followed by
seven recent lookups, versus 32.64 at unit weight. Puts alone differed
by only 19.32 ns per put. The [policy](../../../src/LoadingCache/WindowTinyLfuEnginePolicy.cs)
can accumulate several reads of a recent entry before replaying them.
It disables that path for weighted caches.

In a disposable build remove only the `_unitWeight &&` check from
`EnableRecentIfEligible`. Compare with an unmodified build made in
the same source tree. Use [three pairs](server-weight.csv) per row with
alternating order, the main stream settings, statistics enabled and
weight two for every entry. The table gives ns/op through cleanup.
Drops count read events lost per 1,048,576 additions.

| .NET | Workload | Writers | Unchanged | With delayed reads | Change | Dropped, old → test |
| ---- | -------- | ------: | --------: | -----------------: | -----: | ------------------: |
| 10   | put      |       1 |     74.13 |              47.95 | -35.3% |               0 → 0 |
| 10   | get      |       1 |     83.31 |              58.96 | -29.2% |               0 → 0 |
| 8    | put      |       1 |     82.99 |              56.89 | -31.5% |               0 → 0 |
| 10   | put      |       2 |     23.50 |              23.59 |  +0.4% |     60,898 → 61,000 |

All 7,340,032 recent lookups hit in every one-writer sample. On .NET
10 the tested variant still took 47.95 ns/op versus 31.03 on Caffeine
for the put stream. The change did little with two writers. A window
budget expressed in weight cannot guarantee space for 128 recent
entries. A production design needs to account for changes in weight,
more than one victim per write, zero and oversized weights, and explicit
retirement. Validate admission quality on traces with unequal weights.
No measured product binary includes this experiment.

The same file includes a second .NET 10 series using the original
libraries for ten writers loading fresh weighted keys **without** reads.
All three pairs were slower, with 125.45 → 141.20 ns/load at the median.
Allocation fell by about 15 B/load and the GC pause counter fell in
all three pairs. This confirms the elapsed-time risk in the main series
even though .NET 8 improved by 3.1%.

In [a separate comparison](server-stripes.csv), keep the candidate
sources and change only `KeyStripeCount` to return 16, down from 64.
Use three pairs for each of the same ten-writer streams, alternating
order. The total write buffer budget stays fixed. Without reads the
medians were 136.51 ns/load for 64 and 136.62 for 16. The first pair
had a large difference (179.44 versus 136.62) that did not repeat.
With seven recent reads, reducing the stripe count cost time in all
three pairs, 26.41 → 30.12 ns/op at the median. The smaller count
does not provide a general fix.

## Warm and cold nested bulk

The [nested runs](server-nested.csv) separate the time spent inside
the four child calls from total elapsed time, in ms per 4,096 parents.
The first row per mode is the original series with eight .NET or 20 JVM
warmups and nine timed batches. The second uses 100 warmups and 100
timed batches on both drivers. Only these two sample counts change.
Each row uses three processes per engine and includes final cleanup.

| Children | Rounds |   0.7 |   0.8 | Change | Child calls, 0.7 → 0.8 | Caffeine | 0.8 on .NET 8 |
| -------- | ------ | ----: | ----: | -----: | ---------------------: | -------: | ------------: |
| Warm     | 9      | 1.815 | 2.157 | +18.8% |          0.947 → 1.273 |    1.255 |         3.208 |
| Warm     | 100    | 0.712 | 0.721 |  +1.4% |          0.417 → 0.418 |    0.776 |         2.645 |
| Cold     | 9      | 5.083 | 5.231 |  +2.9% |          4.148 → 4.297 |    2.177 |        10.152 |
| Cold     | 100    | 1.249 | 1.405 | +12.5% |          1.018 → 1.163 |    1.688 |         1.839 |

The original warm-child regression on .NET 10 largely followed the
child calls and diminished from 18.8% to 1.4% with more work per
process. On .NET 8 the gap to 0.7 also fell from 12.2% to 1.4%, but
the longer warm run still took 3.4× Caffeine time. Prioritize that
path for services using .NET 8.

Cold runs were still changing during the longer measurement. The
.NET 10 candidate took 2.139 ms in the first 25 timed batches and
1.268 ms in the last 25, taking the median within each process first.
The corresponding 0.7 figures were 1.239 and 1.230 ms. The longer
comparison includes a 12.5% increase overall, with individual pairs
in both directions. Keep the short and long observations separate.
Neither provides a steady-state speedup estimate for this workload.

## Ten co-located readers

The [primary runs](server-results.md#resident-lookups) show different
directions on .NET 8 and 10. In particular, .NET 10 with statistics on
rose from 3.08 to 4.20 ns/op without deadlines and from 4.89 to 6.14
with TTL at 65,536 residents. The same two workloads improved on .NET 8.
The earlier [layout experiment](../foundation-0.7/diagnostics.md#ten-readers-with-statistics)
showed that small changes to the harness could alter this comparison. Each range below covers 16
lengths of one additional allocation, in ns/op.

| .NET | Stats | Expiration |  0.7 range |  0.8 range | 0.7 → 0.8 medians | Median paired change | Slower pairs |
| ---- | ----- | ---------- | ---------: | ---------: | ----------------: | -------------------: | -----------: |
| 10   | on    | none       |  2.25–4.45 |  2.25–4.61 |       3.03 → 3.04 |                -7.3% |         8/16 |
| 10   | on    | write      |  3.63–7.03 |  3.53–6.77 |       4.91 → 4.77 |                -4.1% |         8/16 |
| 10   | off   | access     | 9.57–12.27 | 9.21–12.33 |     11.93 → 11.94 |                +0.6% |        10/16 |
| 8    | on    | none       |  3.21–6.42 |  3.04–5.20 |       3.98 → 3.95 |                -0.6% |         8/16 |

The same binaries sometimes gained and sometimes lost when a single
allocation changed. Each row compares elapsed ns/op including cleanup.
The median percentage takes each matched pair first. It can differ
from the change between the two medians. Half of the 16 pairs reversed
the original direction for both .NET 10 cases with statistics on.
With TTI and statistics off the gap between medians shrank to 0.01 ns.
These runs show sensitivity to allocation layout. They do not identify
a particular object or cache line. Keep the original exposure visible
and avoid selecting a design based on one layout. The combined TTL/TTI
and .NET 8 expiry rows have no corresponding offset control.

## Repeat the layout check

In a disposable copy of [HitProbe](../../../tools/LoadingCache.HitProbe/Program.cs)
allocate one byte array immediately before `CreateCache<TKey>(options)`
and keep it alive until after the loading-cache run returns. Use
`int.Parse(Environment.GetEnvironmentVariable("PROBE_PADDING")!, CultureInfo.InvariantCulture)`
for its length. Build once per runtime and swap only LoadingCache.dll
at the same path between processes. Give both arms the same output path
and move each completed result aside. Use three-digit environment
values for 0 through 120 bytes in steps of eight. Shuffle those lengths
with Python `random.Random(20261225)`, then shuffle the four configurations
in place at each length. Alternate which version runs first for each
configuration. The [128 processes](server-layout.csv) ran the cycle
pattern with preboxed keys, ten readers and 65,536 residents. Use six
warmups and six timed intervals at 230 ms apiece. Each of the 16 pairs
per configuration must pass every value, statistics and capacity check.
