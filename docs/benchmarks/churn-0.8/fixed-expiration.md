# Fixed expiration under Server GC

[Architecture](../../adr/0023-fixed-expiration.md) · [Original matrix](README.md) · [Global edits](fixed-duration.csv) · [Deadline changes](fixed-deadlines.csv)

At 65,536 residents, changing TTL through cleanup fell from **6.97 ms to
271 ns** on .NET 10. Caffeine took 181 ns. The original
[37,000× comparison](server-controls.md#updating-a-global-duration)
included a full directory snapshot and a cleanup call on each edit.
Removing the snapshot and all-stripe rescheduling brings that comparison
to **1.49× for TTL and 1.39× for TTI**. Expiring actual entries still
costs work proportional to the backlog.

The comparison uses [815d6c8](https://github.com/awe123343-org/LoadingCache.Net/commit/815d6c814e677389bd56086a9b908029dbb886e5)
against `86e62d4` (`c86`) on the ten-core M1 Pro, macOS arm64.
Server GC is primary on .NET 10.0.16 and 8.0.34. Caffeine 3.3.1
(`j`) runs on Zulu OpenJDK 25.0.5.1 with G1 and the default executor.
The same frozen Release DLL serves both .NET runtimes. The CSVs
identify the measured binaries and raw inputs by SHA-256. Times below
are medians of three process medians. Lower times are better.

## Changing a limit with no due entries

The original [C#](DurationControl.cs) and [Java](DurationControl.java)
control leaves the clock at zero. Capacity stays at 65,536. One arm
alternates one and two minutes, calling cleanup after each change.
The other calls cleanup alone. Arm order reverses each round. The
first eight of 17 rounds warm up each process. Each arm runs at least
100 ms per round. Checks cover residency, identity and eventual expiry.

| Limit | Residents | .NET 10 edit + cleanup, ns | .NET 10 cleanup alone, ns | .NET 8 edit + cleanup, ns | Caffeine edit + cleanup, ns |
| --- | ---: | ---: | ---: | ---: | ---: |
| TTL | 1 | 284.62 | 272.19 | 274.68 | 178† |
| TTL | 1,024 | 283.35 | 271.49 | 275.06 | 179† |
| TTL | 65,536 | 270.87 | 256.51 | 279.62 | 181.26 |
| TTI | 1 | 284.61 | 272.92 | 275.23 | 200† |
| TTI | 1,024 | 284.38 | 272.36 | 276.13 | 214† |
| TTI | 65,536 | 272.43 | 256.85 | 282.61 | 196.51 |

† Reused [Caffeine controls](server-duration.csv). The largest size
includes fresh runs of all three engines. The old .NET 10 build took
6,970,006 ns for TTL and 6,915,500 ns for TTI at that size. Both fell
from 524,384 to **56 B per change**. The remaining allocation publishes
the limits and guarded read bounds together. Concurrent edits can
retry the publication. The optional prompt scheduler is off.

### Setter alone

[DeadlineControl.cs](DeadlineControl.cs) and
[DeadlineControl.java](DeadlineControl.java) measure bursts of 64 calls
alternating two and twelve seconds without explicit cleanup. Capacity
equals population. Each of the nine measured rounds runs at least
60 ms after eight warmups. All keys remain live.

| Residents | .NET 10 TTL / TTI, ns | .NET 8 TTL / TTI, ns | Caffeine TTL / TTI, ns |
| ---: | ---: | ---: | ---: |
| 1 | 16.13 / 15.43 | 13.94 / 18.97 | 5.52 / 5.20 |
| 1,024 | 16.15 / 15.42 | 14.06 / 18.89 | 5.05 / 5.06 |
| 65,536 | 14.14 / 15.56 | 14.34 / 18.59 | 4.83 / 4.86 |

Caffeine can coalesce executor work across consecutive calls. The burst
measures caller cost. In the original control, cleanup alone took
24–25 ns on the JVM and 257 ns on .NET 10 at the largest size. Subtracting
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

| Shrink | Previous .NET 10, ms | .NET 10, ms | .NET 8, ms | Caffeine, ms |
| --- | ---: | ---: | ---: | ---: |
| TTL, all due | 15.208 | 4.518 | 7.606 | 3.121 |
| TTI, all due | 15.169 | 4.521 | 6.213 | 3.364 |
| TTL, half due | 11.817 | 3.671 | 5.330 | 1.818 |
| TTI, half due | 11.683 | 3.744 | 4.914 | Incomplete |

Each .NET cleanup rechecks at most 128 candidates per expiration pass.
The first cleanup with all entries due took 9.5 µs for TTL and 9.2 µs
for TTI. The full drain took 512 calls. Caffeine budgets 1,000 expirations
per pass and can also drain in the background. Comparing first calls
alone would reward doing less work.

With interleaved TTI touches the JVM reported 65,518 residents and
18 removals after 65,547 explicit cleanup calls in each of three fresh
processes. Quiet lookups **correctly returned only the 32,768 touched
keys**. This is a physical reclamation difference at a frozen clock.
The control rejected the count before timing could complete. The CSV
marks those runs incomplete and hashes their diagnostic logs.

## Independent writers during edits

Use a full cache of 65,536 entries with TTL, TTI and statistics.
Each dedicated writer alternates values for its own 64 keys. Each
one-second interval has 40 paced wakeups on a separate thread. The
control wakes without changing anything. The other arm alternates
the two clocks and switches each between 60 and 120 seconds. No keys
expire. Final cleanup and checking every value occur outside timing.
All edits started within their interval.

| Writers | Engine | Control M puts/s | Editing M puts/s | Paired change | Slow batches, control → editing | Setter p95, µs |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 1 | Previous .NET 10 | 12.02 | 6.69 | −44.6% | 0 → 40 | 8,652 |
| 1 | .NET 10 | 13.00 | 12.87 | −3.7% | 0 → 0 | 1.58 |
| 1 | Caffeine | 23.76 | 23.91 | +0.6% | 0 → 0 | 9.38 |
| 9 | Previous .NET 10 | 27.00 | 19.53 | −27.4% | 11 → 355 | 8,722 |
| 9 | .NET 10 | 28.94 | 28.79 | −1.4% | 5 → 8 | 2.58 |
| 9 | Caffeine | 15.31 | 15.45 | +0.9% | 21 → 24 | 43.92 |

The [C#](DurationTraffic.cs) and [Java](DurationTraffic.java) controls
reverse arm order every pair. Discard two warmup pairs, take the
median of three intervals per arm, then the median across three
processes. Compute throughput change within each process before
aggregating. The new .NET 10 range was −9.3% to +1.4% for one writer
and −1.6% to +0.1% for nine. Use the range when interpreting small
differences.

A slow batch is a writer interval of 64 puts taking at least 1 ms.
The count covers all writers and includes scheduling and GC. A single
global pause can stall multiple batches. The setter p95 is the 38th
of 40 sorted elapsed times in an interval. These infrequent calls
on an otherwise idle editing thread cost more than a tight loop.
The [interval data](fixed-traffic.csv) include warmups and maxima.
Gated tests cover the lock boundaries independently of the timings.

## Existing scenarios

These times include the full [scenario](../../../tools/LoadingCache.ScenarioProbe/Program.cs)
cycle with statistics on. A runtime edit cycle sets a limit, puts
one value, advances the clock, shrinks the limit and checks the miss.
It also charges publication and removal. The first two controls above
isolate the cost of changing an already populated cache.

| Cycle, ns | Previous .NET 10 | .NET 10 | Previous .NET 8 | .NET 8 | Caffeine |
| --- | ---: | ---: | ---: | ---: | ---: |
| Runtime TTL | 586.46 | 209.32 | 670.59 | 252.68 | 124.52 |
| Runtime TTI | 588.95 | 215.44 | 667.85 | 270.60 | 102.79 |
| TTL | 274.60 | 274.28 | 351.18 | 312.39 | 151.55 |
| TTI | 311.14 | 300.79 | 384.38 | 343.70 | 170.50 |
| TTL cleanup | 4,730.48 | 4,194.55 | 5,909.04 | 5,593.39 | 4,294.26 |
| TTI cleanup | 4,691.23 | 4,210.64 | 5,857.84 | 5,253.38 | 4,138.52 |

Ordinary TTL and TTI cycles allocate 192 B instead of 256 B. The cleanup
cycles allocate 3,552 B instead of 4,944 B. On .NET 10 both cleanup
cycles are within 3% of Caffeine, while the single-key runtime edit
cycles still take 1.68× and 2.10× its time.

## Reproduction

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
for the deadline check. The traffic control takes 1 or 9 writers.
The two population controls use .NET 8 and .NET 10. The old engine
rerun covers only the largest population on .NET 10 through cleanup
and the two shrink cases. The traffic control uses both .NET 10 engines.

## Verification

Release solution build with warnings as errors and CSharpier check passed.
Each of .NET 8, 10 and 11 passed 1,262 core, 13 stress and 11 DI tests
and the consumer smoke locally. .NET 10 Workstation GC also passed
core and stress. Tests include simultaneous edits, paused publication,
an occupied policy gate, a stalled timer, deadline extension on either
side of the removal claim, refresh rollback, alternating idle keys,
timestamp wrap and clearing an orphaned index.

No hosted CI, Native AOT, HTTP, soak or endurance rerun for this change.
The candidate remains experimental.
