# Fixed expiration under changing limits and concurrent writes

[Design](../../adr/0023-fixed-expiration.md) · [Edits and cleanup](maintenance-edits.csv) · [Writers](maintenance-traffic.csv) · [Affected workloads](maintenance-matrix.csv) · [Processes](maintenance-processes.csv)

[ad22034](https://github.com/awe123343-org/LoadingCache.Net/commit/ad22034759a90d0cb19cf8d3655fb95668a4438c)
changes a fixed limit in constant work per publication attempt. No
directory walk, key lock or policy pass is required. A conflicting
edit can cause a retry. With prompt scheduling enabled, a short lock
protects alarm metadata. Timer submission runs outside the lock.

Lookups compare recorded ages with the current limits. Equality is
expired. An extension can rescue a retained entry until the removal
claim. An access coalesced under the previous TTI can still lag by
[up to 1 ms](../../semantics.md). Reclaiming expired entries still
costs work.

Reported values are medians of three process medians on the ten-core
M1 Pro, macOS arm64. .NET 10.0.16 and 8.0.34 use Server GC unless
marked Workstation. Caffeine 3.3.1 uses its default executor on
Zulu OpenJDK 25.0.5.1 with G1. The [original matrix](README.md) measures `86e62d4`
(`c86`). The [first index](fixed-expiration.md) measures `0c5c975`.

[2944149](https://github.com/awe123343-org/LoadingCache.Net/commit/29441495d27a4310c6ad6a570134bdabb68c25fc)
also defers allocating a shared flight for uncontended synchronous
loads with a fixed scheduler. The first table and the final load
results use that build. The population sweep, alarm, writer, physical
cleanup and hit controls use `ad22034`. The CSVs identify each engine
and driver by SHA-256. Each .NET build uses one Release DLL across
runtimes.

## Changing a limit

| 65,536 live entries, ns | Original .NET 10 | .NET 10 | .NET 8 | Caffeine |
| ----------------------- | ---------------: | ------: | -----: | -------: |
| TTL edit + cleanup      |        6,970,006 |  269.22 | 278.90 |   181.26 |
| TTI edit + cleanup      |        6,915,500 |  270.45 | 280.19 |   196.51 |
| TTL edit alone          |                — |   14.10 |  14.51 |     4.83 |
| TTI edit alone          |                — |   15.61 |  18.71 |     4.86 |

The remaining edit plus cleanup ratios on .NET 10 are **1.49× for
TTL and 1.38× for TTI**. Cleanup alone costs 253–254 ns. Allocation
fell from 524,384 to 56 bytes per change. At 1, 1,024 and 65,536
residents, the .NET 10 setter took 16.24, 16.00 and 14.09 ns for TTL
and 15.40, 15.47 and 15.39 ns for TTI.

`clean` in the CSV pairs the edit plus cleanup with cleanup alone.
All residents remain live. `edit` times setters alone, with scheduling
off. Both follow the [original protocols](fixed-expiration.md#reproduction)
and reuse the earlier JVM controls. The [original 37,000× gap](server-controls.md#updating-a-global-duration)
on `c86` included the forced cleanup.

### Optional scheduler

| 65,536 residents, ns per edit | .NET 10 | .NET 8 | Caffeine | .NET bytes |
| ----------------------------- | ------: | -----: | -------: | ---------: |
| TTL alternating               |   16.40 |  16.47 |     4.83 |         56 |
| TTI alternating               |   18.11 |  19.40 |     4.65 |         56 |
| TTL always earlier            |   97.13 | 106.60 |     3.20 |        112 |
| TTI always earlier            |   98.34 |  99.35 |     3.05 |        112 |

`prompt` alternates 12 s and 2 s on a frozen clock. A confirmed alarm
for 2 s covers both limits. Before reusing that alarm, `e034673` took
88.47 and 89.02 ns on .NET 10 and allocated 112 B per edit. Reuse
requires both clocks to be covered. A shorter duration on either one
can still force an earlier wakeup.

`shorten` starts at 30 days and subtracts 1 ms each time. Every .NET
call submits an earlier alarm and records its confirmation. At one
resident .NET 10 took 97.66 and 101.16 ns. This is a real cost even
at small sizes. The JVM uses the millisecond overload in this control.
Caffeine [requests an executor drain](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L1699-L1746)
and [coalesces timer requests](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/Pacer.java#L51-L107).
These times measure the caller. They exclude deferred work and say
nothing about callback lateness. Neither implementation reaches a
logical deadline during the burst.

## Editing while writers run

| Scheduler | Writers | .NET 10 steady → editing, M puts/s | Paired change | p95 edit, µs | .NET 8 editing, M/s | Caffeine editing, M/s |
| --------- | ------: | ---------------------------------: | ------------: | -----------: | ------------------: | --------------------: |
| Off       |       1 |                      13.25 → 13.26 |         +0.1% |         1.96 |               10.51 |                 23.91 |
| Off       |       9 |                      28.85 → 28.44 |         +0.1% |         2.25 |               27.55 |                 15.45 |
| On        |       1 |                      12.06 → 12.43 |         +3.1% |         3.79 |               10.36 |                 23.14 |
| On        |       9 |                      28.92 → 28.69 |         −0.8% |         4.79 |               26.14 |                 15.33 |

On `c86` without a scheduler, changing limits cut throughput by 44.6%
with one writer and 27.4% with nine. The p95 edit exceeded 8 ms in
both cases. With scheduling enabled, the pre-stripe `d4e6079` achieved
3.07 and 2.02 M puts/s during edits. Enabling striped writes in
`e034673` raised nine-writer throughput to 29.48 M/s but raised the
p95 edit to 41.29 µs. Reusing earlier alarms brings it back to 4.79 µs.
Caffeine still leads with one writer in both modes.

The scheduler originally coordinated every replacement. A single
pilot that settled pending writes before arming took 1,141 ns per
fresh TTL put at ten writers, up from 657 ns. Eligible caches now
use independent key stripes and share an earlier confirmed alarm.
The scheduler-off path needs no alarm state.

The [C#](DurationTraffic.cs) and [Java](DurationTraffic.java) controls
start full at 65,536 mappings with statistics, TTL and TTI enabled.
Each writer repeatedly updates its own 64 keys. A separate caller
alternates TTL and TTI between one and two minutes, 40 changes per
second in total. Each process alternates the order of five pairs of
one-second samples, discarding the first two pairs. The percentage is
the median of within-process throughput changes. The p95 column takes
the median of per-sample p95s. `slowBatches` counts batches of 64 puts
taking at least 1 ms. No measured edit began after its one-second window.

## Reclaiming entries after a shrink

The cold-key control renews all but the last entry after four seconds,
then reduces the limit from 12 to 2 seconds. Bounded repairs during
read replay reduce the number of stale blocks ahead of the cold key.
The inclusive column times renewal, its cleanup, the edit and the full
drain in one interval. It measures how much work the change actually
saved.

| .NET 10 | Residents | Passes before → now | Edit through drain, µs | Including renewal, ms |
| ------- | --------: | ------------------: | ---------------------: | --------------------: |
| TTL     |    65,536 |              32 → 1 |              746 → 6.3 |           7.82 → 7.39 |
| TTI     |    65,536 |              32 → 1 |              746 → 9.1 |           4.51 → 4.03 |
| TTL     |   262,144 |             128 → 1 |            5,117 → 8.6 |         44.52 → 40.39 |
| TTI     |   262,144 |             128 → 1 |            5,137 → 9.5 |         30.73 → 26.34 |

The comparison is to `0c5c975`. One pass is a median. At 65,536
residents, TTI took up to three passes. Dropped read observations
can leave more work. At that size Caffeine took 26.5 µs for TTL
and 5.32 ms including renewal. The [frozen TTI control](fixed-expiration.md#one-old-key-behind-renewed-entries)
hid expired keys but never reached the expected physical count on
Caffeine. No completed time is reported for that case or half-due TTI.

When all 65,536 entries become due, the .NET 10 edit and drain take
4.40 ms for TTL and 4.64 ms for TTI, down from 15.21 and 15.17 ms on
`c86`. Caffeine takes 3.12 and 3.36 ms. The .NET engine spends up to
128 candidates per expiry pass. These runs took 512 passes, or 256
when half the entries expired. Lookups reject overdue values on the
first check. No follow-up cleanup is required for visibility.

## Capacity pressure and reads

The capacity streams add 1,048,576 new keys to a full cache of
65,536 with a one-hour TTL or TTI and statistics. Mixed streams add
seven lookups per insert. The elapsed time includes the final drain
and counts all eight operations. These controls exercise continuous
eviction. The `all` and `half` controls above exercise actual expiry.

### With prompt scheduling

| Operation, ns/op | Writers | TTL .NET 10 | TTL Caffeine | TTI .NET 10 | TTI Caffeine |
| ---------------- | ------: | ----------: | -----------: | ----------: | -----------: |
| Put              |       1 |       173.7 |        110.1 |       172.4 |        116.7 |
| Put              |      10 |       122.3 |        125.2 |       124.3 |        130.6 |
| Load             |       1 |       255.2 |        136.1 |       262.2 |        148.1 |
| Load             |      10 |       138.8 |        152.7 |       139.4 |        149.1 |
| Put + 7 reads    |       1 |        48.0 |         52.7 |        49.8 |         53.5 |
| Put + 7 reads    |      10 |        24.7 |         55.9 |        25.4 |         59.6 |
| Load + 7 reads   |       1 |        59.1 |         63.2 |        62.6 |         66.4 |
| Load + 7 reads   |      10 |        34.3 |         73.0 |        35.8 |         76.5 |

The earlier `d4e6079` scheduled builds used coordinated writes. On
.NET 10, a ten-writer TTL put took 665 ns and TTI took 667 ns.
With independent stripes, `ad22034` brought them to 122 and 124 ns.
The ten-writer TTI put range overlaps Caffeine. The mixed puts with
ten writers kept 99.92–99.93% of recent lookups on .NET 10, versus
99.91% on Caffeine.

A remaining difference was the shared flight allocated by every
scheduled load to handle a potential timer rejection. A caller with
no waiters can keep the result on its own stack. The installer checks
alarm coverage after journaling the publication. It holds the permit
and pins the live identity if it still needs to submit a timer. A
failure rolls back only that revision. Callers that join a pending
load still receive the same terminal result.

With prompt scheduling, the change from `ad22034` to `2944149` reduced
allocation from 400 to 256 B per new key on Server GC. The cost per
operation in the mixed stream fell from 50 to 32 B. GC pause time
per operation fell in all 16 scheduled load comparisons. With one
writer on .NET 10 it fell from 17.45 to 12.56 ns for TTL and from
16.91 to 11.78 ns for TTI.

In the main comparison, single-writer TTL and TTI loads fell from
340 and 339 ns to 255 and 262 ns. They still take 1.87× and 1.77×
the Caffeine time. At ten writers both medians were lower than
Caffeine's, with overlapping ranges for TTI. The mixed loads retained
99.95% of recent lookups at ten writers, versus 99.92% on Caffeine.
On .NET 8 the scheduled load medians were 314 and 316 ns for one
writer and 161 and 156 ns for ten.

The four .NET 10 Workstation checks for scheduled loads improved by
18–30% in adjacent pairs. The single-writer cases also qualify for
[entry reuse](../../adr/0022-directory-and-read-replay.md#mapping-lifetime) and allocated 72 B per
load, down from 400 B.

### Default scheduling and regressions

With the scheduler off, the single-writer TTL load comparison against
`ad22034` suggested a 5.7% regression on .NET 10. Three adjacent
pairs confirm the direction. The process medians went from 247.77 to
260.03 ns (+4.95%). Individual pairs slowed by 1.0–5.7%, with
overlapping process ranges and unchanged allocation. Turning the
scheduler on in the same check gave 330.99 → 253.94 ns (−23.3%).
The default TTL load remains below the 288.29 ns recorded on `c86`.
On both runtimes the four interleaved load checks without expiry
changed by less than 2% in either direction.

On .NET 10 with ten writers, `ad22034` cut elapsed time for fresh
TTL and TTI puts by 22% and 21% relative to `c86`. When seven reads
follow each put the key choice changes the result.

| Reads after a put, ns/op | `c86` | `ad22034` | Change | Caffeine |
| ------------------------ | ----: | --------: | -----: | -------: |
| Recent, TTL              | 29.79 |     24.75 | −16.9% |    56.51 |
| Recent, TTI              | 27.47 |     25.62 |  −6.7% |    59.76 |
| Shared hot keys, TTL     | 37.44 |     38.58 |  +3.1% |    55.20 |
| Shared hot keys, TTI     | 41.16 |     42.97 |  +4.4% |    54.18 |

The shared TTL ranges overlap. Shared TTI slowed in all three pairs.
The [earlier shared-key controls](fixed-expiration.md#shared-reads-during-churn)
also measured losses. The latest change to synchronous loads does
not address these put and hit paths.

At 65,536 residents with ten readers, hits with TTI enabled regressed
by up to 1.59 ns on .NET 10. TTL alone with statistics gained 2.13 ns.
These comparisons interleave `c86` and `ad22034`. The
[earlier layout controls](fixed-expiration.md#ten-readers-on-65536-resident-keys)
show why small timing differences deserve caution.

| .NET 10 hit, ns/op | Statistics | `c86` | `ad22034` | Change | Caffeine |
| ------------------ | ---------- | ----: | --------: | -----: | -------: |
| TTL                | On         |  6.14 |      4.02 | −34.6% |    61.48 |
| TTI                | On         | 10.24 |     10.95 |  +6.9% |    60.68 |
| Both               | On         | 10.63 |     10.77 |  +1.3% |    61.64 |
| TTI                | Off        | 11.97 |     13.25 | +10.7% |    61.17 |
| Both               | Off        | 11.98 |     13.57 | +13.3% |    61.07 |
| Both, Workstation  | On         |  9.10 |     10.50 | +15.3% |        — |

The .NET 8 TTL hit comparison against an earlier session suggested
a 37.5% slowdown with ten readers. In three adjacent pairs the
baseline moved from 4.69 to 5.61 ns and the candidate from 6.45 to
6.36 ns, a **13.4%** slowdown. Single-reader TTI slowed by 8.0% in the
same check. Both .NET 8 comparisons use statistics.

## Reproduction and verification

The 163 comparisons use 690 process records plus earlier controls.
The `series` column identifies the baseline for each group.

- `matrix` covers 113 rows. The scheduler-off comparison uses `c86`.
  The scheduled one uses `d4e6079` on .NET 10. .NET 8 scheduled rows
  have a JVM comparison only.
- `resident` pairs four .NET 8 read cases with `c86` again to check
  differences against the earlier session.
- `loading` covers 44 rows on `2944149`, compared with `ad22034`.
  The scheduled and default streams use the same probe arguments.
- `paired-load` checks the single-writer TTL load in adjacent pairs
  of `ad22034` and `2944149`, with and without the scheduler.

`interleaved` pairs builds in the same campaign. `original` uses
the [original](server-processes.csv) and [shared](server-shared.csv)
controls. `matrix` in the reference column reuses results of the first
series. The CSVs include process ranges. Positive `changePct` in the
matrix is more time per operation. In the writer experiment it means
more puts per second. The JVM reference is independent of the .NET GC.
Only Server GC rows include a JVM ratio.

Use the [control build instructions](fixed-expiration.md#reproduction).
For the new modes run both policies at 1 and 65,536 residents. Each
process runs 17 rounds of at least 60 ms in bursts of 64 calls and
discards eight. Run the renewal and mass expiry controls for 49
rounds and discard 24. The CSV identifies the exact drivers by hash.
The original `edit`, `half`, `all` and scheduler-off .NET 10 writer
experiments use the controls from `bcacbab`. The renewal control adds
the inclusive intervals. The alternating scheduler control predates
the `shorten` option.

```sh
DOTNET_gcServer=1 dotnet DeadlineControl.dll tti 65536 prompt 17
java -cp ".:$CAFFEINE" DeadlineControl tti 65536 prompt 17
DOTNET_gcServer=1 dotnet DeadlineControl.dll ttl 65536 shorten 17
java -cp ".:$CAFFEINE" DeadlineControl ttl 65536 shorten 17
DOTNET_gcServer=1 dotnet DeadlineControl.dll ttl 65536 last 49
java -cp ".:$CAFFEINE" DeadlineControl ttl 65536 last 49
DOTNET_gcServer=1 dotnet DurationTraffic.dll 9 prompt
java -cp ".:$CAFFEINE" DurationTraffic 9 prompt
```

Select the cases in [the matrix](maintenance-matrix.csv) using the
[stream and scenario protocol](server-method.md#running-the-matrix)
and [shared-key generator](server-shared.md#reproduction). For the
scheduled streams, compile isolated copies with one extra line each.
Add `builder.EnableExpirationScheduler()` before checking
`readsPerAddition.HasValue` in [the CLR stream](../../../tools/LoadingCache.ScalingProbe/Program.cs).
Add `builder.scheduler(com.github.benmanes.caffeine.cache.Scheduler.systemScheduler())`
after `val builder = Caffeine.newBuilder()` in
[the JVM stream](../../../benchmarks/jvm/src/main/kotlin/baseline/ScalingProbe.kt).
Keep the stock probes for the other cases. Use `DOTNET_gcServer=0`
only for the secondary .NET 10 Workstation rows.

### Verification

The Release solution build passed with SDK 11.0.101, zero warnings.
CSharpier passed. Each of .NET 8, 10 and 11 passed 1,293 core, 13 stress
and 11 DI tests with zero skips, plus the consumer smoke. Workstation
GC on .NET 10 passed core and stress. The 52 dynamic expiration
cases cover shortening and extension across a removal claim, delayed
writers, clock wrap, stale bounds, overlapping timer submissions,
failures and independent load, bulk and refresh completion. See [DynamicExpirationTests](../../../tests/LoadingCache.Tests/DynamicExpirationTests.cs).

Removing the publication revision check in an isolated build broke
the gated replacement and refresh cases. Removing rollback left the
failed original mapping visible. All four cases passed on the measured
build. A joined load also delivered the same timer failure to both
callers and released the reservation.

The [0.8.0 release checks](release.md) cover the same engine after
the version change. They include the separate HTTP, soak, endurance
and macOS arm64 Native AOT runs.
