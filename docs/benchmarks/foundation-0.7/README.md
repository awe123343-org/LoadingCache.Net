# 0.7.0 benchmark results

The baseline is [v0.6.0](https://github.com/awe123343-org/LoadingCache.Net/commit/ec8fe952379e6f688dfc38f5a937f4d3a5479d52).
The baseline binaries were frozen from [e7d8b9b](https://github.com/awe123343-org/LoadingCache.Net/commit/e7d8b9b68cd8a8af44eed6fd709049da6947968f)
before publication. The final changes on #190 affected documentation and
benchmark records. The source, tests, tools and benchmark programs are
identical in those two revisions.
See [the policy design](../../adr/0020-latest-state-policy.md),
[entry lifetime](../../adr/0021-admission-and-entry-lifetime.md)
and [performance gates](../../v1-performance-gates.md).

Start with the [candidate measurements](candidate.md),
[removal delivery](notifications.md) and
[local qualification](qualification.md) for the last build. The
earlier campaigns below include workloads and controls outside
that repeat. Each table identifies the build it measured.

The [follow-up experiment](followup.md) reduced the cost of a put
and seven reads from a shared hot set on one writer. Workstation GC
went from 84.32 ns/op on 0.6.0 to 49.09. Caffeine took 43.82.
Ten writers still trail Caffeine on the shared set. A subsequent
[controller change](policy.md) raised hit rate from 35.35% to 52.96%
on a changing hot set at strict capacity. Caffeine reached 46.92%
under that constraint. Other inputs still lost hits, including a small
cache with repeated bursts. The following tables preserve the earlier,
broader comparison. See the [build identities](method.md).

## What changed

[ADR 0021](../../adr/0021-admission-and-entry-lifetime.md) records the design.
One policy pass combines admission with reads already observed for the
mapping. Untimed striped caches with atomic keys and values can reclaim
an evicted entry on Workstation GC. The key owner fences delayed readers
with a generation and permanently pins identities that escape. The
collector choice stays with the application. Other changes cover the
logical load chain, listener storage, reweighing and renewal of live
fixed deadlines.

See [why these changes were selected](diagnostics.md) and the
[method, binaries and reproduction commands](method.md). In particular,
the asynchronous executor, direct executor and the policy controls
have different CPU costs, capacity lag and read coverage.

The [213 group medians and ranges](medians.csv) come from
[639 independent processes](processes.csv). These tables use the
bounded-spare build identified in the [method](method.md). The
separate [CPU and occupancy audit](diagnostics.md#cpu-occupancy-and-policy-coverage)
includes read coverage and a synchronous JVM control.

## Writes and mixed traffic at 65,536 entries

One M1 Pro. Statistics on, 1,048,576 fresh keys per process sample.
Each cell gives the median of three process medians in ns/op through
final cleanup. Seven reads count as seven more operations. The two .NET
columns show 0.6.0 → 0.7.0 under the same collector. Caffeine 3.3.1
uses its default executor.

| Workload        | Workers |   Workstation |        Server | Caffeine |
| --------------- | ------: | ------------: | ------------: | -------: |
| Put             |       1 | 174.1 → 134.6 | 140.0 → 129.5 |    103.2 |
| Put             |      10 | 140.9 → 106.3 |   94.9 → 87.5 |    117.2 |
| Load            |       1 | 285.9 → 243.6 | 220.6 → 216.5 |    125.7 |
| Load            |      10 | 227.1 → 190.7 | 132.2 → 139.1 |    132.5 |
| Put + 7 recent  |       1 |   44.6 → 37.2 |   31.4 → 32.9 |     30.8 |
| Put + 7 recent  |      10 |   44.1 → 21.9 |   21.4 → 18.0 |     18.0 |
| Load + 7 recent |       1 |   76.3 → 54.1 |   44.0 → 43.5 |     40.6 |
| Load + 7 recent |      10 |   77.8 → 46.8 |   30.0 → 24.7 |     23.6 |
| Put + 7 shared  |       1 |   86.0 → 81.8 |   81.0 → 82.9 |     41.7 |
| Put + 7 shared  |      10 |   41.2 → 37.0 |   31.6 → 29.7 |     21.8 |
| Load + 7 shared |       1 |   99.5 → 94.9 |   94.8 → 92.5 |     54.3 |
| Load + 7 shared |      10 |   54.6 → 48.0 |   38.5 → 38.0 |     24.5 |

The largest gain was in recent-key traffic on Workstation GC. A worker
reads from its last 32 additions, often before admission. With ten
workers, allocation per operation fell from 29.5 to 11.1 bytes for
loads and 15.6 to 1.9 bytes for puts. Pure single-writer loads still cost
nearly twice as much as Caffeine. Server GC narrowed the distance for concurrent loads, though
the ten-worker fresh load was slower than 0.6.0 in this comparison.

The shared workload instead directs all workers to the same 8,192
long-lived keys. All engines hit on every lookup. The recent-key result
does not predict the cost of handling those reads. A hit and a policy
observation are distinct events on both engines.

### Eviction, weight and fixed expiry

The same stream with one feature enabled, no additional reads and
one eviction per insertion. Each listener call increments a counter.
Weighted entries cost two units against a budget of 131,072. TTL and TTI stay live throughout,
so the timers follow capacity evictions. The columns give ns/put.

| Feature           | Workers |   Workstation |        Server | Caffeine |
| ----------------- | ------: | ------------: | ------------: | -------: |
| Eviction listener |       1 | 212.2 → 184.3 | 181.7 → 164.8 |    102.5 |
| Eviction listener |      10 | 193.7 → 131.3 | 133.2 → 111.6 |    114.3 |
| Weight            |       1 | 236.7 → 160.0 | 235.3 → 152.0 |    116.8 |
| Weight            |      10 | 216.1 → 123.4 | 202.3 → 117.0 |    126.8 |
| TTL               |       1 | 267.2 → 252.1 | 228.1 → 214.3 |    115.5 |
| TTL               |      10 | 226.0 → 199.3 | 159.4 → 144.1 |    126.6 |
| TTI               |       1 | 264.9 → 251.5 | 228.4 → 211.9 |    115.9 |
| TTI               |      10 | 219.1 → 210.4 | 165.0 → 149.6 |    131.6 |

On ten writers, weighted churn now uses 17 B/put on Workstation
and 183 B/put on Server, down from 271 on each. Expiring mappings
still allocate about 269 B/put on both collectors. The single-worker
expiry gap remains large.

## Capacity 1,024 and one writer

.NET 10 Workstation GC, statistics enabled. Units are nanoseconds per
complete driver cycle. Each churn cycle has one put. Expiry cycles
include the reads and fake clock advances. The allocation column
reports whole-process .NET bytes per cycle, rounded.

| Workload             |   0.6.0 |   0.7.0 | Caffeine | Bytes, 0.6 → 0.7 |
| -------------------- | ------: | ------: | -------: | ---------------: |
| Size churn           |   155.1 |   129.9 |     69.7 |           93 → 7 |
| Eviction listener    |   192.3 |   153.5 |     74.3 |           93 → 7 |
| Weighted churn       |   231.2 |   177.3 |    107.5 |          234 → 9 |
| Weight change        |   234.0 |   184.8 |    141.8 |         168 → <1 |
| TTL                  |   352.7 |   273.2 |    156.0 |        256 → 256 |
| TTI                  |   388.3 |   316.7 |    181.4 |        256 → 256 |
| Variable expiry      |   541.8 |   519.0 |    242.3 |        280 → 256 |
| Variable update      |   664.8 |   523.2 |    235.5 |        536 → 256 |
| Mixed below capacity |    33.2 |    34.4 |     58.8 |          11 → 11 |
| Synchronous miss     |   241.7 |   235.2 |    196.4 |        360 → 320 |
| Completed async miss |   326.2 |   319.3 |    303.2 |        568 → 528 |
| Automatic refresh    | 3,674.7 | 3,736.7 |  7,920.5 |        952 → 808 |
| Explicit refresh     | 2,396.0 | 2,290.6 |  5,059.3 |        840 → 696 |
| Synchronous bulk     | 1,890.4 | 1,861.2 |  2,944.9 |    4,944 → 4,936 |
| Asynchronous bulk    | 1,899.6 | 1,899.5 |  5,297.2 |    5,096 → 5,088 |

The eviction listener saw 775,159, 773,234 and 682,219 calls respectively
per million puts at the median. Replacements and capacity lag affect
those counts. Divide elapsed time by puts for the churn table. Use
the [fixed-work control](controls/README.md) to compare the same
number of evictions.

| 262,144 fresh puts and evictions, ns/put | 0.6.0 | 0.7.0 | Caffeine | Caffeine direct |
| ---------------------------------------- | ----: | ----: | -------: | --------------: |
| 262,144 synchronous callbacks            | 184.8 | 167.5 |    103.8 |           170.0 |
| No callback                              | 135.2 | 131.2 |    110.3 |           166.6 |

Every round includes cleanup. Switching executors alone moves Caffeine
from 103.8 to 170.0 with the listener enabled. The default executor
still leads the candidate by a material margin. Moving dispatch off
the calling thread would change the synchronous notification contract.

Overwriting live manual entries with one-hour fixed deadlines took
199.6 → 82.0 ns/put for TTL and 199.3 → 82.2 for TTI. Both fell
from 256 to under 0.1 B/put. Caffeine took 38.7 and 41.7 ns/put.
The [renewal control](controls/README.md) checks every final value.

## Resident reads and changing key sets

Workstation GC, ns/lookup. The first six rows use 1,024 resident keys.
The final row uses 65,536. All lookups hit. The small regressions
are visible here even where the candidate leads Caffeine.

| Mode                  | Workers | 0.6.0 | 0.7.0 | Caffeine |
| --------------------- | ------: | ----: | ----: | -------: |
| Statistics off        |       1 | 15.30 | 15.83 |    18.64 |
| Statistics on         |       1 | 18.50 | 18.87 |    25.73 |
| Statistics off        |      10 |  1.85 |  2.03 |     2.37 |
| Statistics on         |      10 |  3.87 |  3.93 |     2.33 |
| TTL                   |       1 | 21.92 | 22.90 |    35.29 |
| TTI                   |       1 | 22.56 | 24.11 |    38.83 |
| Statistics off, large |      10 |  1.87 |  1.99 |     1.65 |

One reader inserting on every miss, limit 1,024. Each cell gives
foreground ns/request and hit rate for the same 524,288 keys.

| Trace             |          0.6.0 |          0.7.0 |      Caffeine |
| ----------------- | -------------: | -------------: | ------------: |
| Zipf              |  77.1 / 87.96% |  71.5 / 87.92% | 43.5 / 87.89% |
| Uniform           | 160.9 / 24.96% | 143.4 / 24.97% | 36.1 / 66.39% |
| Cycle             |  67.2 / 86.15% |  66.9 / 86.19% | 35.6 / 86.97% |
| Hot set plus scan |  93.0 / 74.87% |  63.8 / 74.87% | 29.2 / 74.65% |
| Phase change      |  33.8 / 99.80% |  32.9 / 99.80% | 29.4 / 99.80% |

The uniform workload spans 4,096 keys. Caffeine's hit rate exceeds
the expectation at a fixed capacity by a wide margin. In the earlier
[occupancy control](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/scaling-20261219/occupancy.md) both engines
returned to about 25% with cleanup after each request. This run did
not sample JVM occupancy during the trace. Treat the uniform timing
as a comparison of different effective capacities and miss counts.

For the controls, warmup counts and commands see the [method](method.md).
[Paired regression checks](self.md) and the [resident HTTP study](service.md)
include inconclusive comparisons.
