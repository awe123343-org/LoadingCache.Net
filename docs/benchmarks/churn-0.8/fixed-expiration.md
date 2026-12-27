# Fixed expiration under Server GC

This report covers the first index at `0c5c975`. The
[follow-up](fixed-maintenance.md) measures bounded repair of stale
deadlines, prompt scheduling, synchronous loads and remaining regressions.

[Architecture](../../adr/0023-fixed-expiration.md) · [Original matrix](README.md) · [Regression matrix](fixed-matrix.csv) · [Global edits](fixed-duration.csv) · [Deadline changes](fixed-deadlines.csv)

Changing a fixed expiry duration now costs the same order of time
from one to 65,536 live entries. The original
[37,000× comparison](server-controls.md#updating-a-global-duration)
included both the edit and an explicit cleanup. At 65,536 residents
on .NET 10 it fell from **6.97 ms to 268 ns** for TTL and from
**6.92 ms to 270 ns** for TTI. Caffeine took 181 and 197 ns. The
remaining ratios are **1.48× and 1.37×**. Physical cleanup also pays
for [stale bounds](#one-old-key-behind-renewed-entries). Ten writers
improved on new keys but [regressed on shared reads](#shared-reads-during-churn).

The candidate is [0c5c975](https://github.com/awe123343-org/LoadingCache.Net/commit/0c5c975803cffbd0d86e0f82f3c1c9fc8c7fb3a3).
The baseline is `86e62d4` (`c86`) on the same ten-core M1 Pro, macOS
arm64. Server GC is primary on .NET 10.0.16 and 8.0.34. Caffeine
3.3.1 (`j`) runs on Zulu OpenJDK 25.0.5.1 with G1 and the default
executor. The same frozen Release DLL serves both .NET runtimes.
The CSVs identify binaries and raw inputs by SHA-256. Unless stated
otherwise, times are medians of three process medians. Lower is faster.

## Changing a limit with no due entries

The original [C#](DurationControl.cs) and [Java](DurationControl.java)
control leaves the clock at zero. Capacity stays at 65,536. One arm
alternates one and two minutes, calling cleanup after each change.
The other calls cleanup alone. Arm order reverses each round. The
first eight of 17 rounds warm up each process. Each arm runs at least
100 ms per round. Checks cover residency, identity and eventual expiry.

| Limit | Residents | .NET 10 edit + cleanup, ns | .NET 10 cleanup alone, ns | .NET 8 edit + cleanup, ns | Caffeine edit + cleanup, ns |
| ----- | --------: | -------------------------: | ------------------------: | ------------------------: | --------------------------: |
| TTL   |         1 |                     282.90 |                    270.70 |                    272.96 |                        178† |
| TTL   |     1,024 |                     281.61 |                    269.54 |                    272.58 |                        179† |
| TTL   |    65,536 |                     267.78 |                    254.66 |                    279.27 |                      181.26 |
| TTI   |         1 |                     282.57 |                    270.70 |                    274.03 |                        200† |
| TTI   |     1,024 |                     281.95 |                    270.50 |                    274.70 |                        214† |
| TTI   |    65,536 |                     270.16 |                    253.80 |                    280.47 |                      196.51 |

† Reused [original Caffeine controls](server-duration.csv). The largest
size uses the baseline and Caffeine controls from the first index
experiment. All candidate rows were rerun after the final code change.
The previous .NET 10 engine took 6,970,006 ns for TTL and 6,915,500 ns
for TTI. Both fell from 524,384 to **56 B per change**. The remaining
allocation publishes the limits and guarded read bounds together.
Concurrent setters can retry the publication. The optional prompt
scheduler is off.

### Setter alone

[DeadlineControl.cs](DeadlineControl.cs) and
[DeadlineControl.java](DeadlineControl.java) measure bursts of 64 calls
alternating two and twelve seconds without explicit cleanup. Capacity
equals population. Each of the nine measured rounds runs at least
60 ms after eight warmups. All keys remain live.

| Residents | .NET 10 TTL / TTI, ns | .NET 8 TTL / TTI, ns | Caffeine TTL / TTI, ns |
| --------: | --------------------: | -------------------: | ---------------------: |
|         1 |         15.99 / 15.38 |        14.04 / 18.87 |            5.52 / 5.20 |
|     1,024 |         16.13 / 15.46 |        14.08 / 19.29 |            5.05 / 5.06 |
|    65,536 |         14.09 / 15.48 |        14.38 / 19.01 |            4.83 / 4.86 |

Caffeine can coalesce executor work across consecutive calls. The burst
measures caller cost. At 65,536 residents the .NET 10 setters take
2.92× and 3.19× the time of Caffeine's. In the original control,
cleanup alone took 24–25 ns on the JVM and 254–255 ns on .NET 10. Subtracting
those times would conflate changing the duration with scheduling and
draining maintenance. The production setter makes no directory visit.

## Shortening across live deadlines

Populate 65,536 keys one microsecond apart, advance four seconds and
shrink twelve seconds to two. In the half case, first rewrite odd keys
for TTL or read them for TTI. The manual clock stays fixed during
reclamation. Time from the setter through the cleanup that reaches
the exact expected count. Check removal counts, extend the duration
and check every identity. Use 24 warmups and 25 measured rounds per
process to include the fully warmed removal path.

| Shrink        | Previous .NET 10, ms | .NET 10, ms | .NET 8, ms | Caffeine, ms |
| ------------- | -------------------: | ----------: | ---------: | -----------: |
| TTL, all due  |               15.208 |       4.390 |      6.046 |        3.121 |
| TTI, all due  |               15.169 |       4.578 |      7.048 |        3.364 |
| TTL, half due |               11.817 |       2.807 |      3.667 |        1.818 |
| TTI, half due |               11.683 |       2.978 |      4.214 |   Incomplete |

Each .NET cleanup rechecks at most 128 candidates per expiration pass.
The first .NET 10 cleanup with all entries due took 8.9 µs for TTL and
9.4 µs for TTI. The full drain took 512 calls, or 256 when half were due.
Caffeine budgets 1,000 expirations
per pass and can also drain in the background. Comparing first calls
alone would reward doing less work.

With interleaved TTI touches the JVM reported 65,518 residents and
18 removals after 65,547 explicit cleanup calls in each of three fresh
processes. Quiet lookups **correctly returned only the 32,768 touched
keys**. This is a physical reclamation difference at a frozen clock.
The control rejected the count before timing could complete. The CSV
marks those runs incomplete and hashes their diagnostic logs.

### One old key behind renewed entries

Rewrite or touch every entry except the last before shortening the
limit. This leaves the lower bounds of whole groups early. The setter
still publishes one configuration. Maintenance may have to inspect
**every group over multiple calls** to locate one overdue entry.
This cost depends on the number of stale bounds as well as on the
number of expirations. Once repaired, those groups need no further
inspection until a bound is due again.

| Entries | .NET 10 first cleanup, TTL / TTI | Calls to remove one | .NET 10 edit through removal, TTL / TTI | Caffeine TTL through removal |
| ------: | -------------------------------: | ------------------: | --------------------------------------: | ---------------------------: |
|   1,024 |                   57.2 / 57.6 µs |                   1 |                          58.6 / 58.2 µs |                      15.8 µs |
|  65,536 |                   24.4 / 24.9 µs |                  32 |                            720 / 732 µs |                      28.3 µs |
| 262,144 |                   41.7 / 41.2 µs |                 128 |                          5.07 / 5.10 ms |                      36.2 µs |

Each pass can repair at most 128 stale groups of 16. The previous
engine spent 6.85 and 6.77 ms at 65,536 entries, nearly all of it
in the setter. Caffeine removed the lone TTL key in one pass.
For TTI its quiet lookups hid the correct key at all three sizes,
but it retained the mapping throughout the bounded drain attempt.
Keep the clock fixed to reproduce these cases.

## Independent writers during edits

Use a full cache of 65,536 entries with TTL, TTI and statistics.
Each dedicated writer alternates values for its own 64 keys. Each
one-second interval has 40 paced wakeups on a separate thread. The
control wakes without changing anything. The other arm alternates
the two clocks and switches each between 60 and 120 seconds. No keys
expire. Final cleanup and checking every value occur outside timing.
All edits started within their interval.

| Writers | Engine           | Control M puts/s | Editing M puts/s | Paired change | Slow batches, control → editing | Setter p95, µs |
| ------: | ---------------- | ---------------: | ---------------: | ------------: | ------------------------------: | -------------: |
|       1 | Previous .NET 10 |            12.02 |             6.69 |        −44.6% |                          0 → 40 |          8,652 |
|       1 | .NET 10          |            13.35 |            13.50 |         +1.1% |                           0 → 0 |           0.92 |
|       1 | Caffeine         |            23.76 |            23.91 |         +0.6% |                           0 → 0 |           9.38 |
|       9 | Previous .NET 10 |            27.00 |            19.53 |        −27.4% |                        11 → 355 |          8,722 |
|       9 | .NET 10          |            28.98 |            28.65 |         −1.5% |                           6 → 5 |           2.33 |
|       9 | Caffeine         |            15.31 |            15.45 |         +0.9% |                         21 → 24 |          43.92 |

The [C#](DurationTraffic.cs) and [Java](DurationTraffic.java) controls
reverse arm order every pair. Discard two warmup pairs, take the
median of three intervals per arm, then the median across three
processes. Compute throughput change within each process before
aggregating. The new .NET 10 range was +0.6% to +1.6% for one writer
and −1.7% to −0.4% for nine. Use the range when interpreting small
differences.

A slow batch is a writer interval of 64 puts taking at least 1 ms.
The count covers all writers and includes scheduling and GC. A single
global pause can stall multiple batches. The setter p95 is the 38th
of 40 sorted elapsed times in an interval. These infrequent calls
on an otherwise idle editing thread cost more than a tight loop.
The [interval data](fixed-traffic.csv) include warmups and maxima.
Gated tests cover the lock boundaries independently of the timings.

## Cost of tracking fixed deadlines

With one hour on both clocks and 65,536 entries, retained memory
fell by about 132 B per resident. Fixed expiry no longer allocates
a wheel node for each mapping. A clock set to `TimeSpan.MaxValue`
used to skip that node. It now keeps its index so the first switch
to a shorter duration works immediately. This costs about 10 B per
entry for one clock or 12 B for both at this capacity.

| Clocks              | Writers | Previous .NET 10, B/resident | .NET 10, B/resident |
| ------------------- | ------: | ---------------------------: | ------------------: |
| TTL                 |       1 |                       528.60 |              394.10 |
| TTI                 |       1 |                       528.57 |              394.17 |
| TTL and TTI         |       1 |                       528.54 |              396.15 |
| TTL and TTI         |      10 |                       531.16 |              398.73 |
| Maximum TTL         |       1 |                       384.12 |              394.13 |
| Maximum TTL and TTI |       1 |                       384.10 |              396.12 |

The [heap measurements](fixed-footprint.csv) subtract the empty cache
from a full one after a compacting collection. They exclude caller-owned
keys and values. Capacity is a power of two in these cases. The index
doubles when it grows, so storage per resident varies with occupancy.
Ten-writer costs after clearing also include retained writer buffers.

## Capacity pressure without edits

At capacity 65,536, the same writers and loaders continuously replace
the population. A one-hour limit exercises the index and eviction path
without any entries reaching their deadlines. Each process validates
1,048,576 fresh keys and the same number of evictions per sample.
The table shows ns/op on .NET 10 Server GC and the JVM. A recent read
targets the writer's last 32 additions. Shared reads are separate below.

| Operation             | Writers | Previous TTL | Current TTL | Caffeine TTL | Previous TTI | Current TTI | Caffeine TTI |
| --------------------- | ------: | -----------: | ----------: | -----------: | -----------: | ----------: | -----------: |
| Put                   |       1 |       194.09 |      162.96 |       110.90 |       192.63 |      162.23 |       116.33 |
| Load                  |       1 |       288.29 |      253.33 |       151.38 |       285.19 |      258.70 |       132.19 |
| Put                   |      10 |       141.13 |      111.29 |       124.16 |       140.95 |      107.11 |       131.50 |
| Load                  |      10 |       158.11 |      146.29 |       159.82 |       163.02 |      147.91 |       143.98 |
| Put + 7 recent reads  |      10 |        29.25 |       24.75 |        56.51 |        29.37 |       25.18 |        59.76 |
| Load + 7 recent reads |      10 |        35.28 |       34.82 |        75.73 |        37.70 |       37.24 |        79.46 |

Pure put and load allocate 72 B less per insertion on both runtimes.
For ten writers, .NET 10 GC pause time per TTL put fell from 14.81
to 9.27 ns and per TTI put from 14.92 to 9.03 ns. The single-writer
fresh load is still expensive at 1.67× and 1.96× Caffeine time.
Two ten-writer rows have a wide spread. TTL load ranged from 141
to 207 ns and TTI put with recent reads from 24.7 to 35.0 ns. Both
slow processes had more monitor contention. All samples are retained.

Including two writers gives 24 cases per runtime. All 24 .NET 10
medians improved, as did 23 on .NET 8. Six .NET 10 and five .NET 8
comparisons have overlapping process ranges. GC pause time per operation
fell in all 48. The largest drop in hit rate was 0.0095 percentage
points. Elapsed medians beat Caffeine in 17 of 24 cases on .NET 10 and
9 of 24 on .NET 8. These counts describe the tested combinations only.

## Shared reads during churn

The [shared trace](server-shared.md#reproduction) uses ten writers.
Each adds a new key and then reads seven keys from the same 8,192
residents as the other writers. No duration changes occur here.
The table compares the previous and final engines in four adjacent
pairs of fresh processes per row. Each engine ran first twice.
The change compares medians. The range shows the four individual
pair changes. The Caffeine column comes from the original matrix.
All times are ns/op including final cleanup.

| Runtime | Workload | Previous | Current | Change |   Paired range | Caffeine |
| ------- | -------- | -------: | ------: | -----: | -------------: | -------: |
| .NET 10 | TTL put  |    36.81 |   39.86 |  +8.3% | +3.5 to +11.3% |    55.20 |
| .NET 10 | TTI put  |    42.65 |   44.96 |  +5.4% |  −0.6 to +9.5% |    54.18 |
| .NET 10 | TTL load |    44.91 |   46.27 |  +3.0% |  +2.1 to +4.3% |    71.89 |
| .NET 10 | TTI load |    47.76 |   49.13 |  +2.9% |  +0.6 to +6.4% |    73.19 |
| .NET 8  | TTI put  |    46.15 |   45.81 |  −0.7% |  −3.2 to +1.9% |    54.18 |
| .NET 8  | TTI load |    51.00 |   55.73 |  +9.3% | −2.7 to +21.6% |    73.19 |

The clearest regression is .NET 10 TTL put, slower in all four
pairs. The .NET 8 load split two pairs each way. Every candidate
process had a median 100% lookup hit rate. The [process data](fixed-processes.csv)
identify the pairs by case, runtime and repetition. `pairPosition`
gives the execution order within the pair.

On .NET 10 the slower TTL and TTI puts actually spent less time in
GC pauses, down from 1.78 to 0.95 and 1.55 to 1.02 ns/op respectively.
The cache also dropped fewer policy observations per sample, from
6.49 to 6.36 million for TTL and 6.32 to 5.99 million for TTI.
The same number of lookups can therefore generate different amounts of
policy work. The drop count alone cannot tell us how much was replayed.

The first version with consistent clock sampling (`26db8e3`) used
one slot per clock and held that slot until retiring a victim.
Under churn, admitting its replacement could double a full index.
The final version frees the slot on selection, shares it between
clocks and reads timestamps directly during journal replay. These
changes reduced the .NET 10 regressions from 9.3% and 9.8% in the
earlier TTL and TTI put pairs. The tradeoff remains visible.

Three [EventPipe captures](fixed-profile.csv) of .NET 10 TTI put used
the [contention protocol](server-controls.md#where-writers-wait).
Waiting for the policy gate after filling a write journal accounted
for 44.72 of 56.96 seconds summed over threads on the previous engine,
46.36 of 59.01 seconds on `26db8e3` and 44.91 of 56.90 seconds on the
final engine. No lost or unmatched events were reported. These traces
include startup and warmup. They locate contention but cannot explain
the precise change in elapsed time.

The [two-writer .NET 8 TTI put](server-shared.md#two-writers-on-net-8)
had a slow mode on the original build. It recurred once on the new
build. The 76.17 to 52.94 ns/op change in matrix medians overstates
any benefit. The new processes ranged from 51.80 to 70.74 ns/op.

## Existing scenarios

These times include the full [scenario](../../../tools/LoadingCache.ScenarioProbe/Program.cs)
cycle with statistics on. A runtime edit cycle sets a limit, puts
one value, advances the clock, shrinks the limit and checks the miss.
It also charges publication and removal. The first two controls above
isolate the cost of changing an already populated cache.

| Cycle, ns   | Previous .NET 10 |  .NET 10 | Previous .NET 8 |   .NET 8 | Caffeine |
| ----------- | ---------------: | -------: | --------------: | -------: | -------: |
| Runtime TTL |           586.46 |   213.03 |          670.59 |   255.13 |   124.52 |
| Runtime TTI |           588.95 |   214.68 |          667.85 |   258.50 |   102.79 |
| TTL         |           274.60 |   270.20 |          351.18 |   311.89 |   151.55 |
| TTI         |           311.14 |   297.46 |          384.38 |   337.69 |   170.50 |
| TTL cleanup |         4,730.48 | 4,207.30 |        5,909.04 | 5,160.81 | 4,294.26 |
| TTI cleanup |         4,691.23 | 4,276.49 |        5,857.84 | 5,525.19 | 4,138.52 |

Ordinary TTL and TTI cycles fell from 256 to 184 B. The cleanup
cycles fell from 4,944 to 3,424 B. On .NET 10 both cleanup cycles
are within 4% of Caffeine, while the single-key runtime edit
cycles still take 1.71× and 2.09× its time.

On both runtimes, changes to the five adjacent variable expiry and
refresh cycles stayed within 4%. The runtime refresh cycle now
allocates 928 B, up from 816 B. It changes the refresh duration twice,
publishing two configurations of 56 B each. Automatic refresh with
no edit still allocates 816 B per cycle.

## Regression coverage

The [matrix](fixed-matrix.csv) covers 89 configurations per runtime.
Of the 77 expiration, refresh and adjacent cases, 17 took at least
10% less time on .NET 10 and 25 on .NET 8. Two took at least 10%
longer on .NET 10 and one on .NET 8. All three losses involved ten
readers cycling through 65,536 keys. The other 12 configurations test
victim selection without a clock. They cover pure put and load with
one or ten writers under size, weight or eviction listeners. Changes
ranged from −4.7% to +2.4% on .NET 10 and −1.1% to +3.9% on .NET 8.

Eight of nine .NET 10 Workstation GC checks improved. Runtime edit
cycles took 60–62% less time, cleanup 10–11% less and fresh puts
with one writer 15% less. Puts with seven recent reads and ten
writers improved by 21–25%. With ten readers and both deadlines,
the resident cycle rose from 8.83 to 10.65 ns/op (+20.6%).

### Ten readers on 65,536 resident keys

The [layout control](fixed-layout.csv) repeats each comparison at 16
allocation offsets. Each pair uses the same driver and padding in
adjacent processes. The columns give the medians in ns/op, the median
of the 16 within-pair changes and the number of slower pairs.

| GC          | Runtime | Clocks | Statistics | Previous | Current | Paired change | Slower |
| ----------- | ------: | ------ | ---------- | -------: | ------: | ------------: | -----: |
| Server      |       8 | TTL    | On         |     6.13 |    6.08 |         +4.6% |   8/16 |
| Server      |      10 | TTL    | On         |     4.70 |    4.24 |         −1.8% |   8/16 |
| Server      |      10 | TTI    | On         |    10.50 |   11.07 |         +4.9% |  10/16 |
| Server      |      10 | TTI    | Off        |    11.90 |   13.66 |        +15.1% |  14/16 |
| Server      |      10 | Both   | Off        |    12.03 |   13.63 |        +13.3% |  14/16 |
| Server      |      10 | Both   | On         |    10.45 |   11.13 |         +3.9% |  13/16 |
| Workstation |      10 | Both   | On         |     8.92 |   10.54 |        +14.3% |  16/16 |

The apparent large TTL changes in opposite directions on the two
runtimes disappear across offsets. The losses with access timestamps
persist, especially without statistics on Server GC and with both
clocks on Workstation GC. The offset check cannot isolate their cause.

Use the [same placement control](server-controls.md#repeat-the-layout-check)
with these seven configurations in table order. Shuffle the offsets
once and the configurations in place at every offset. The CSV records
all 224 processes in execution order.

## Reproduction

For the [regression matrix](fixed-matrix.csv), select the rows from the
[argument generator](matrix.py) by `case` and follow the [Server GC
protocol](server-method.md#running-the-matrix). For `shared-` cases use
the matching `stream-` arguments with the [shared probe](server-shared.md#reproduction).
The matrix includes three process medians per engine on each runtime.
The previous engine and JVM server references are the original
[main](server-processes.csv) and [shared](server-shared.csv) runs.
Their raw hashes and arguments were checked before reuse. They ran
in an earlier session on this machine, so small changes can reflect
host conditions. `rangesOverlap` compares the two .NET process ranges.
Ratios above one mean more time than Caffeine.

The [process export](fixed-processes.csv) is in execution order.
The first three new-build observations in each four-pair comparison
also contribute to the matrix. Select `uses` containing `matrix` or
`pair` according to the comparison. Each process appears once. The
matrix compares to the historical baseline and the pairs use adjacent
reruns of both engines. Workstation GC uses fresh runs of both .NET 10
builds in alternating order, with `DOTNET_gcServer=0`. No JVM timings
are assigned to Workstation GC.

Compile each C# control as the only source in a Release console
project with implicit usings and a reference to the chosen engine
DLL. Compile each Java class against the Caffeine 3.3.1 jar. Use
the [same host settings](server-method.md) and run processes serially.
The examples assume a .NET 10 target, the jar in `$CAFFEINE` and
the Java classes in the working directory.

```sh
DOTNET_gcServer=1 dotnet DurationControl.dll ttl 65536
java -cp ".:$CAFFEINE" DurationControl ttl 65536
DOTNET_gcServer=1 dotnet DeadlineControl.dll ttl 65536 edit 17
java -cp ".:$CAFFEINE" DeadlineControl ttl 65536 edit 17
DOTNET_gcServer=1 dotnet DeadlineControl.dll tti 65536 all 49
java -cp ".:$CAFFEINE" DeadlineControl tti 65536 all 49
DOTNET_gcServer=1 dotnet DurationTraffic.dll 9
java -cp ".:$CAFFEINE" DurationTraffic 9
```

Use `ttl` and `tti` with 1, 1,024 and 65,536 residents for the
population checks. Run both `all` and `half` with 65,536 residents
for the deadline check. Run `last` at 1,024, 65,536 and 262,144
entries with 49 rounds on .NET 10 and the JVM. The two other .NET
controls for `last` use just the middle size. For the exact source
of the earlier arms use [the original drivers](https://github.com/awe123343-org/LoadingCache.Net/tree/f826777827d97c9adb910317dab2ed26f49c0b2f/docs/benchmarks/churn-0.8)
before the addition of `last`. The traffic control takes 1 or 9 writers.
The two population controls use .NET 8 and .NET 10. The old engine
rerun covers only the largest population on .NET 10 through cleanup
and the two shrink cases. The traffic control uses both .NET 10 engines.

For retained bytes use the [footprint control](../foundation-0.7/controls/Footprint.cs)
with `ExpireAfterWrite`, `ExpireAfterAccess` or both before
`RecordStatistics`. Set the enabled clocks to one hour or to
`TimeSpan.MaxValue` as indicated. Keep the eviction listener and all
occupancy and callback checks. Run three processes per build with
arguments `65536 1` or `65536 10` (four caches) or `1024 1` (32 caches).
Each cache receives 16 times its capacity in fresh keys. Divide the
full minus empty heap by capacity times the number of caches.

## Verification

Release solution build with warnings as errors and CSharpier check passed.
Each of .NET 8, 10 and 11 passed 1,269 core, 13 stress and 11 DI tests
and the consumer smoke locally. .NET 10 Workstation GC also passed
core and stress. Tests include simultaneous edits, paused publication,
an occupied policy gate, a stalled timer, deadline extension on either
side of the removal claim, refresh rollback, alternating idle keys,
timestamp wrap, two-clock churn and clearing an orphaned index.

Six gated cases failed before [26db8e3](https://github.com/awe123343-org/LoadingCache.Net/commit/26db8e31af0e8b7d496b65eb4358bfcb659dd540).
An edit between sampling time and reading a duration could combine ages
and limits that never coexisted. The tests cover both a key that was
always expired and one that was always live. They exercise normal and
quiet reads, dictionary counts, enumeration and conditional insertion.

No hosted CI, Native AOT, HTTP, soak or endurance rerun for this change.
The candidate remains experimental.
