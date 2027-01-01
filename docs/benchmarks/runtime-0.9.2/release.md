# Local checks for 0.9.2

[Performance results](README.md) · [Acceptance criteria](../../v1-performance-gates.md) · [Release status](../../release-readiness.md)

The candidate ran on a ten-core M1 Pro, macOS arm64, with SDK 11.0.101.
The two .NET versions under comparison used identical Release drivers.
All 1,925 method bodies and signatures checked in the reference matched
the [published 0.9.1 core](https://www.nuget.org/packages/LoadingCache.Net/0.9.1).
All 2,029 in the candidate matched the last development build. The
[publication workflow](../../../.github/workflows/publish-nuget.yml)
builds the packages again from the merged commit.

| Input                        | Identity                                                           |
| ---------------------------- | ------------------------------------------------------------------ |
| Candidate commit             | `5fcdd6ac33b609c1a687cdb8c19776ac527583ec`                         |
| Git tree of `src/`           | `9c6684df3be55b685ba537674a75d34b3b43469e`                         |
| Candidate core SHA-256       | `fe36c7fc48e845c06090278144f704fa01c024abda2c28e950396db353f58c83` |
| 0.9.1 reference core SHA-256 | `1a8edbcccde3c2cc5c7a3882aa72bfdbd0bb00c5a23fcfc23607df63496217f4` |
| Published 0.9.1 core SHA-256 | `54a3a8159e9a29fb7197dc6edbe1e1da543509647a93c210929d5537b1ffccf5` |

## Correctness

The Release build, formatter checks and 14 tooling tests passed.
[Each configuration](release/tests.csv) passed 1,514 core, 11 DI and
13 stress tests. That gives 9,228 executions without skips across
.NET 8.0.34, 10.0.16 and 11.0.1 with Server and Workstation GC.
All six source consumers and the .NET 10 ASP.NET Core, Worker and gRPC
sample hosts passed. The API matched the baseline. The verifier caught
all 11 deliberate contract changes.

An early run exposed a timing assumption in a new test. A backend can
finish while a cancellation callback still owns a permit. The test now
waits for the reservation to end before starting the next load. A separate
blocked callback checks that another load is still rejected in that interval.

An additional ten-worker [collision test](release/collisions.csv)
ran 40 rounds across size, fixed TTL, weight and weight plus TTL on
.NET 8 and 10 with both collectors. Every eight adjacent keys shared a
hash. Each round filled 196,610 entries, then mixed reads, loads, puts,
invalidation, capacity changes and concurrent `Clear`. All 7,857,451
peer reads during the fill returned the expected key. At phase boundaries
the test verified identity, count, weight, load reservations and write
backlog after cleanup. The 20-minute TTL exercised the timed index.
The expiry tests use a controlled clock to cross actual deadlines.

## Loading admission

All [12 runs](release/admission.csv) passed the [admission profile](../../v1-loading-admission-profile.md),
three per runtime and statistics setting. All 72,000 normal requests
completed. Across processes p99 ranged from 34.77–47.73 ms on .NET 8 and
31.07–33.28 ms on .NET 10 against a 250 ms limit.

Each burst reached eight executions. All 24 excess calls and eight
permit checks were rejected, including checks after the callers timed
out but before their loaders finished. All 64 recovery calls completed.
Each fan-in and expiry-refresh case called the backend once. Both
validator self-tests rejected all 23 deliberately invalid inputs.

## Server GC regression

The [paired runner](../../../tools/LoadingCache.ScenarioProbe/self_compare.py)
ran three rounds per profile with alternating order. Each round compared
0.9.1 with the candidate, then compared two instances of the candidate
(A/A), or reversed that order. See the [192 processes](release/server-self.csv)
and [ranges](release/self-summary.csv). Each cell gives the median paired
cost change with statistics off / on. Positive values mean higher cost.

| Workload             |    .NET 8 elapsed |        .NET 8 CPU |   .NET 10 elapsed |       .NET 10 CPU |
| -------------------- | ----------------: | ----------------: | ----------------: | ----------------: |
| Resident             |   +1.55% / +0.80% |   +0.49% / +0.82% |   +1.57% / +5.65% |   +2.27% / +4.57% |
| Mixed                |   +0.48% / +1.20% |   −1.79% / +0.01% |   −1.64% / +1.01% |   −0.99% / +0.93% |
| Size churn           |   +0.18% / +0.46% |  −10.12% / −2.75% |   −4.57% / −2.82% |  −13.11% / +0.36% |
| Completed async miss | −18.39% / −17.78% | −19.11% / −16.75% | −25.91% / −26.32% | −25.11% / −29.76% |

All 16 profiles were within the 10% regression budget for paired
median elapsed time and CPU.
The largest elapsed increase was +5.7% for resident on .NET 10 with statistics on. The largest
CPU increase was +4.6% for resident on .NET 10 with statistics on. At least one individual pair exceeded
10% in 1 configurations. A/A differences reached 7.6% for
elapsed time and 21.6% for CPU.

On .NET 10 with statistics, median resident hit times were
18.49 ns in 0.9.1 and 19.73 ns in 0.9.2.
Paired differences ranged from +5.0% to
+7.4%. Identical builds differed by up to
0.8%.

Common hits rounded to 0.00 B/op. A completed async miss fell from
536 to 352 B/op in all four runtime and statistics combinations.
[Counter analysis](controls.md#resident-hits-with-statistics) explains the
earlier 16.3% regression on .NET 10.

## Resident HTTP service

The [5% budget](../../v1-service-profile.md) was **inconclusive on
both runtimes**. Every one of the six pairs of identical preloaded
servers completed successfully, but p99 differed by more than 5%
in all six. Each run scheduled 20,000 warmup requests and then
60,000 measured arrivals at 2,000 per second.

Of 3,600,000 measured arrivals, 3,599,645 completed. No request
timed out or failed validation, and no server called the origin.
One .NET 8 TTI run with statistics off reached the
[client limit](../../../tools/LoadingCache.ServiceProbe/Program.cs)
of 256 outstanding requests. The client rejected 544 warmup and
355 measured arrivals before sending them. The 355 were consecutive,
scheduled between 2.501 and 2.678 seconds. The server processed
the remaining 59,645 measured requests. This invalidates one
cache pair. The [raw summaries](release/service-arms.csv) retain
that run and [the pair](release/service-pairs.csv) has no deltas.

A/A gives the largest absolute difference between identical controls.
The cache columns give the largest increase across valid cache pairs.
The A/A results alone prevent a conclusion about the 5% budget.

| .NET | A/A CPU | A/A p99 | Valid pairs | Cache CPU | Cache p99 |
| ---- | ------: | ------: | ----------: | --------: | --------: |
| 8    |    4.9% |   19.8% |       11/12 |     +5.5% |    +70.8% |
| 10   |    4.7% |   73.8% |       12/12 |     +7.8% |    +48.5% |

Each time is the median across valid pairs for **preloaded / cache**.
CPU includes maintenance and the final drain. Latency starts at
scheduled arrival. The change columns use the median of the individual
pair ratios.

| .NET | Expiry | Stats | Pairs |      CPU µs/req | Δ CPU |        p99 ms |  Δ p99 |
| ---- | -----: | ----: | ----: | --------------: | ----: | ------------: | -----: |
| 8    |    TTL |   off |     3 | 762.07 / 797.67 | +4.1% |   6.41 / 6.12 |  −3.6% |
| 8    |    TTL |    on |     3 | 770.75 / 760.56 | −1.4% |   6.13 / 6.70 |  +9.3% |
| 8    |    TTI |   off |     2 | 783.88 / 759.06 | −3.2% |   6.73 / 5.98 | −10.9% |
| 8    |    TTI |    on |     3 | 759.52 / 786.35 | +3.5% |   6.53 / 6.79 |  −9.0% |
| 10   |    TTL |   off |     3 | 347.71 / 336.62 | +1.6% | 10.22 / 14.59 | +15.0% |
| 10   |    TTL |    on |     3 | 354.01 / 358.15 | +1.2% |  8.83 / 10.58 |  +7.7% |
| 10   |    TTI |   off |     3 | 344.39 / 358.98 | +5.7% | 11.46 / 10.22 |  −9.7% |
| 10   |    TTI |    on |     3 | 333.67 / 352.29 | +5.6% |  10.60 / 7.65 | −27.8% |

The [mixed service](traffic.md) compares releases against an HTTP
origin on loopback. Its baseline and request patterns differ.

### Arrival timing

A separate diagnostic on `eb5461a` used the same request schedule with a client
that spins between arrivals. It consumes extra client CPU. The official
gate uses the original timer and keeps its result above. Each row gives
medians across six preloaded controls, then the largest A/A differences
and cache increments. Percentiles of the two parts do not sum to the
percentile of their total.

| .NET | CPU µs/req | p99 µs | Dispatch µs | After dispatch µs | A/A CPU | A/A p99 | Cache CPU | Cache p99 |
| ---- | ---------: | -----: | ----------: | ----------------: | ------: | ------: | --------: | --------: |
| 8    |     375.40 | 212.90 |        1.12 |            212.27 |   7.73% |  18.82% |     7.82% | 2,094.41% |
| 10   |     189.13 | 220.29 |        1.15 |            219.69 |   3.94% |   5.45% |     2.02% |     0.76% |

See .NET 8 [processes](release/earlier/spin8-arms.csv) and [pairs](release/earlier/spin8-pairs.csv), .NET 10 [processes](release/earlier/spin-arms.csv) and [pairs](release/earlier/spin-pairs.csv).

On .NET 10 all 12 cache comparisons had CPU and p99 increases below
5%. Even with the paced client, one identical-control pair differed
by 5.45% in p99. On .NET 8 the largest A/A difference was 18.82%.
The two largest p99 readings came from .NET 8 cache runs. We kept
both in the table above.

For [each .NET 8 run](release/earlier/spin8-bursts.csv) we reconstructed
the spacing between dispatches by adding the change in dispatch
delay to the 0.5 ms scheduled interval. We also matched each of
the 600 slowest requests to its own delay. The table shows the
two affected pairs, with **preloaded / cache** values.

| Trial                       | Scheduled p99 ms | Longest dispatch gap ms | Top 600 delayed over 1 ms before dispatch | After dispatch p99 ms |
| --------------------------- | ---------------: | ----------------------: | ----------------------------------------: | --------------------: |
| TTL, stats off, second pair |   1.025 / 22.501 |            7.94 / 46.33 |                                 122 / 510 |         0.663 / 8.812 |
| TTI, stats on, second pair  |   2.672 / 10.589 |           15.13 / 37.51 |                                 181 / 482 |         2.077 / 8.550 |

In the TTL cache run, a single second of scheduled arrivals accounted
for 538 of those 600 requests. Client delay accounted for 58.7% of
their combined duration. It accounted for 36.9% in the TTI cache run.
The remaining time includes the server, transport and client work
after dispatch. The paired data cannot determine which of those
components caused the rest of either spike.

An earlier [control-only experiment](release/before/dispatch.csv) on
`2e6a020` measured the effect of pacing without loading any cache
entries. It ran three rounds of two identical .NET 10 control servers
per pacing mode, reversing the mode order in the middle round. The
client recorded the offset between scheduled arrival and dispatch for
every request. Each row gives medians over six processes.

| Pacing | Scheduled p99 | Dispatch p99 | After dispatch p99 | Server CPU/req |
| ------ | ------------: | -----------: | -----------------: | -------------: |
| Timer  |     16.082 ms |     7.980 ms |          10.800 ms |      334.26 µs |
| Spin   |      0.221 ms |     0.001 ms |           0.220 ms |      187.47 µs |

In timer mode the client spent 42.5% of the aggregate duration of
the slowest 600 requests waiting to dispatch, taking the median
across processes. Even time after dispatch and server CPU changed
with pacing. Subtracting client delay alone would miss that effect.
These controls cannot establish the incremental cost of the cache.

## Stability

All [12 soak cases](release/soak.csv) completed at least 1,800 seconds
each under Server GC. Each runtime ran its six fixtures concurrently,
first .NET 8 (1,019,048,448 operations), then .NET 10
(1,942,210,304 operations). The workloads covered concurrent
access, mixed traffic and feature combinations with statistics off and on.

The continuous .NET 10 Server GC run completed **52,209,485,312
operations in 28,800.0 seconds** across all four cache
personalities. It recorded 96 recreation cycles, 6,373,285 clears
and 511,674,318 expected rejections. All 11,904 cache observations
at checkpoints had zero active loads, no handler or maintenance errors
and no pending writes or notifications. Concurrent execution peaked at
4 against a limit of four. The largest gap between checkpoints was
10.0 seconds.

Across 53,580 checks of weak references, the probe observed
0 live targets from generations at least two cycles old. The
[per-cycle counts](release/endurance.csv) include all tracked targets.
The check excludes the two most recent generations and can observe
the same weak reference across cycles. After four warmup cycles, the
[profile](../../v1-endurance-profile.md) groups post-disposal measurements
into five-cycle windows. We recomputed the slope from window medians and
checked it against the runner's result.

| Retained managed memory                |   Measured |      Limit |
| -------------------------------------- | ---------: | ---------: |
| Growth per hour                        |  11.95 KiB |  1,024 KiB |
| Largest increase from the first window | 115.67 KiB | 16,384 KiB |

[Input and output digests](release/stability.csv) identify the three
formal runs. The optional .NET 8 eight-hour run was **Not run**.

## Packages and Native AOT

Using the [packaging procedure](../../package-and-aot.md) on the
candidate commit, both [local validation packages](release/packages.csv)
and their symbol archives passed inspection. We compared the packed
assemblies with the Release build, hashing names, signature blobs,
relative virtual addresses and method bodies. All 2,029 core methods
and 12 DI methods with code matched. Package IDs and assembly metadata
can differ between builds. The [six package consumers](release/package-consumers.csv)
passed on .NET 8, 10 and 11. The DI consumer also verified its reported
target framework on each runtime.

All [eight macOS arm64 smoke tests](release/aot.csv) passed. Each of the
core and DI samples ran trimmed and as a native executable on .NET 8
and 10. All four native runs reported dynamic code disabled. The two
.NET 8 native builds emitted an Apple linker warning. ILCompiler
8.0.34 supplies `-ld_classic` and this linker ignores that option.
The .NET 10 builds had no linker warning.

Native AOT on Linux and Windows was **Not run** for this candidate.
The local package IDs keep these checks separate from NuGet publication.

## Fan-out latency

Each cell gives **0.9.1 / before the journal change / 0.9.2**. The
[middle build](controls.md#why-change-the-journal-grant) is `eb5461a`. The clock
starts at the first call for a key and ends when the worker has observed
every caller's result for that key. It includes registration and work
on other keys in that batch. The [primary test](README.md#batches-of-concurrent-misses)
starts its percentile clock when the backend releases a value.

The batch column gives workers × concurrent keys per worker × calls per
key. Each caller position has a separate token unless marked shared or
inline. Both shared and inline use a single token per worker. All rows
except inline queue backend continuations. Shuffled uses the same key set
in a fixed permutation. The other rows use sequential keys.

| .NET |  Batch |     Mode |          p99 µs |            p99.9 µs |               Over 1 ms |             CPU ns/key |
| ---- | -----: | -------: | --------------: | ------------------: | ----------------------: | ---------------------: |
| 10   |  8×8×8 | separate | 182 / 261 / 242 |   1,285 / 805 / 711 |   4,848 / 3,968 / 4,084 |  9,800 / 6,430 / 5,932 |
| 10   |  8×4×4 | separate |  82 / 202 / 189 |   1,354 / 370 / 325 |       5,383 / 342 / 378 |  6,780 / 4,866 / 4,386 |
| 10   |  8×8×8 | shuffled | 237 / 264 / 277 | 1,400 / 768 / 1,219 |   6,014 / 3,970 / 4,431 | 10,411 / 6,715 / 6,596 |
| 10   |  8×4×4 |   shared |  76 / 198 / 188 |   1,355 / 370 / 330 |       5,544 / 247 / 205 |  6,718 / 3,897 / 3,974 |
| 10   |  8×4×4 |   inline | 118 / 233 / 232 |   1,600 / 340 / 343 |        6,356 / 68 / 123 |  7,057 / 2,056 / 2,076 |
| 10   |  8×1×1 | separate |  48 / 109 / 107 |     574 / 187 / 185 |         1,126 / 24 / 31 |  5,934 / 5,057 / 4,802 |
| 10   | 16×8×8 | separate | 248 / 379 / 385 |   3,439 / 778 / 879 | 18,760 / 11,994 / 8,047 |  8,645 / 5,313 / 5,344 |
| 10   | 32×4×4 |   shared | 225 / 334 / 333 |   3,422 / 479 / 471 | 19,805 / 11,317 / 1,103 |  4,999 / 3,188 / 2,984 |
| 8    |  8×8×8 | separate | 186 / 235 / 221 |     823 / 818 / 648 |   4,063 / 3,998 / 3,507 | 10,319 / 7,101 / 6,589 |
| 8    |  8×4×4 | separate |  83 / 187 / 184 |   1,213 / 330 / 307 |       4,738 / 452 / 426 |  7,168 / 4,755 / 4,721 |

Each arm covered 3,932,160 measured keys per row, across all six
orders of the binaries. Counts cover all measured keys. Percentiles
and CPU use medians of window medians across processes. See the
[per-process values](release/end-to-end.csv), [summary](release/e2e-summary.csv)
and [timing and ordering rules](method.md#end-to-end-fan-out).

## Matched write controls

We repeated [write streams](README.md#writes-and-fresh-loads)
in three independent rounds of four processes each. Each level is
the median process cost in ns/op for 0.9.1 / 0.9.2. Change is the
median paired difference. A/A is the largest absolute difference
between two copies of the candidate. Labels end in worker counts.
Each recent or shared case issues seven lookups per addition.

| Stream · workers               |            Time | Change |   A/A |             CPU | Change |   A/A |
| ------------------------------ | --------------: | -----: | ----: | --------------: | -----: | ----: |
| Weight + TTL load · 10         | 143.79 / 124.33 | −13.5% |  7.2% | 447.04 / 354.26 | −20.8% |  6.8% |
| Weight + TTL put · 10          | 101.16 / 114.78 | +16.6% |  5.9% | 213.13 / 239.21 | +13.2% |  7.8% |
| Weight + TTL put, recent · 10  |   25.08 / 26.91 |  +8.2% |  6.9% |   70.04 / 83.20 | +18.8% |  6.7% |
| Weight + TTL load, shared · 10 |   37.71 / 32.07 | −13.3% | 10.4% | 182.09 / 138.33 | −23.5% |  7.3% |
| Weight + TTL put, shared · 10  |   30.24 / 31.66 |  +3.1% | 12.4% | 132.62 / 126.85 |  −3.9% | 11.5% |
| TTI put · 10                   | 100.34 / 119.26 | +18.9% |  3.9% | 229.15 / 256.71 | +12.5% |  6.4% |
| TTL put · 10                   |  99.36 / 121.09 | +22.1% | 20.4% | 228.73 / 267.00 | +15.5% | 34.0% |
| weighted put · 10              |   89.04 / 92.96 |  +4.0% |  7.4% | 197.90 / 186.18 |  −6.9% | 13.4% |
| size load · 10                 | 113.39 / 105.78 |  −0.1% |  5.3% | 372.75 / 356.87 |  −2.2% |  8.9% |
| size put · 10                  |   92.98 / 98.48 |  +4.8% |  4.1% | 225.81 / 215.59 |  −5.8% |  3.8% |
| Weight + TTL load · 1          | 261.45 / 238.49 |  −8.8% |  2.3% | 261.95 / 240.25 |  −8.4% |  2.0% |
| eviction listener load · 1     | 242.77 / 254.56 |  +4.9% |  3.6% | 244.33 / 254.95 |  +4.3% |  3.3% |
| TTI load · 1                   | 250.31 / 236.18 |  −7.0% |  1.2% | 251.47 / 240.52 |  −8.5% |  1.0% |
| TTL load · 1                   | 243.64 / 230.59 |  −5.4% |  3.6% | 247.48 / 232.51 |  −6.0% |  3.4% |
| weighted load · 1              | 222.59 / 218.09 |  −1.3% |  4.5% | 223.41 / 220.85 |  −0.4% |  4.3% |
| size load · 1                  | 220.26 / 208.47 |  −5.4% |  5.2% | 220.57 / 210.08 |  −4.8% |  4.7% |
| size load, shared · 1          |   49.88 / 51.96 |  +4.2% |  2.9% |   49.92 / 51.83 |  +3.8% |  2.6% |

The [204 process records](release/stream-control.csv) include the
driver hash. Each round ran reference, candidate, left and right, or
the reverse. Left and right used the candidate binary. We reversed
the case order in the second round and alternated the process order
by case and round. The driver also sampled process CPU around the
timed window, recorded the increase in journal pressure and checked
bucket occupancy after the final window. The primary matrix used the
standard driver.

All three weighted TTL put pairs took longer (+16.9%, +10.4%, +16.6%).
The median number of full journals per window fell from 178 to 41
even as CPU time rose. The TTI put test also took longer in each
pair. The TTL put result was close to the A/A range, and the size
put comparison showed a much smaller increase than the main matrix.

With the same ten writers and weighted TTL, three fresh load pairs
took 9.0%, 21.6% and 13.5% less time. Adding seven shared reads
preserved the improvement. The [0.9.5 follow-up](next.md)
tracks the difference between puts and loads.

## Latency under scheduled writes

A caller stalled in eviction can also delay the next requests on
its queue. At a fixed rate of one or three million requests per
second, a producer dispatches groups of 64 to ten workers in turn.
All requests in a group share an arrival time. If the receiver is
busy, its next group keeps the original deadline. The cache holds
65,536 keys of weight two with a 20-minute TTL and statistics.
Every load and put uses a new key. We check the result of each
load and reconcile all loads, evictions, final weight and size.

Each cell gives **0.9.1 / 0.9.2 / Caffeine**. Call time starts when
a worker issues the request. Total time starts at scheduled arrival,
including dispatch lag and earlier requests on the same worker.
Counts cover **10,485,760** requests per arm, including windows
with GC pauses.

### All scheduled requests

For a latency objective use the [pooled tails](release/arrival-tails.csv).
All 32 measured windows contribute to each percentile, including
requests behind long pauses. Each comparison gives **0.9.1 / 0.9.2 /
Caffeine**. The last column shows total p99.9 for an independent
copy of the same 0.9.2 assembly.

| Offered / s |       Call p99.9 µs |        Total p99.9 ms |       Total p99.99 ms | Copy ms |
| ----------- | ------------------: | --------------------: | --------------------: | ------: |
| Load · 1M   |   25.7 / 26.0 / 5.8 | 13.48 / 16.43 / 10.58 | 22.24 / 24.56 / 17.38 |   13.64 |
| Put · 1M    |   25.0 / 25.9 / 3.4 |   11.85 / 9.41 / 4.00 |  14.92 / 11.23 / 5.55 |   20.30 |
| Load · 3M   | 173.0 / 111.7 / 6.2 | 44.56 / 37.95 / 80.86 | 49.50 / 43.58 / 91.51 |   29.18 |
| Put · 3M    |   80.8 / 88.8 / 3.9 | 21.81 / 29.52 / 28.98 | 25.42 / 38.73 / 33.22 |   17.71 |

### Typical window and stall counts

Window percentiles below describe the middle of the run distribution.
Counts include every request in the [640 windows](release/arrival-windows.csv)
across all engines and controls.

| Offered / s |       Call p99.9 µs |                Total p99.9 µs |                       Total >1 ms |                  Total >10 ms |
| ----------- | ------------------: | ----------------------------: | --------------------------------: | ----------------------------: |
| Load · 1M   |   24.3 / 25.2 / 5.2 |       323.8 / 436.3 / 2,839.1 |       186,158 / 167,128 / 130,298 |      51,120 / 53,199 / 11,983 |
| Put · 1M    |   25.2 / 24.8 / 2.9 |        95.8 / 103.5 / 2,625.7 |          99,221 / 64,884 / 76,907 |            21,105 / 7,299 / 0 |
| Load · 3M   | 172.1 / 110.8 / 5.4 | 11,000.5 / 2,851.1 / 63,321.3 | 3,635,648 / 1,152,763 / 8,570,860 | 992,685 / 484,868 / 5,518,210 |
| Put · 3M    |   84.9 / 92.4 / 2.4 |   1,342.5 / 1,607.6 / 8,288.1 |     419,659 / 593,102 / 2,155,013 |   171,784 / 191,394 / 477,059 |

Four rounds put each of those three builds and a second copy of
0.9.2 in every order position. The p99.9 values are medians of
four process medians over eight windows each. Compare the
paired change in total p99.9 against the largest absolute change
between copies of 0.9.2. The last column shows how long the process
took to serve a full window after the first scheduled arrival.
The nominal windows were 327.68 and 109.23 ms.

| Offered / s |                      Paired % | Median |   A/A |             Finish ms |
| ----------- | ----------------------------: | -----: | ----: | --------------------: |
| Load · 1M   |  477.1 / −49.4 / 84.0 / −17.3 | +33.3% | 84.5% | 327.7 / 327.7 / 327.7 |
| Put · 1M    |        6.9 / 5.0 / 3.5 / 15.9 |  +6.0% | 18.2% | 327.7 / 327.7 / 327.7 |
| Load · 3M   | −80.2 / −62.3 / −70.1 / −24.0 | −66.2% | 67.4% | 110.9 / 109.4 / 131.3 |
| Put · 3M    |      61.6 / 9.6 / 86.4 / 10.7 | +36.2% | 51.9% | 109.3 / 109.3 / 111.1 |

An idle control kept the same queues and clock reads and skipped
the cache operation. Times below use **.NET / JVM**. Dispatch lag
is measured for groups. Total latency is measured per request.

| Millions / s | Idle dispatch p99.9 µs | Idle total p99.9 µs |
| ------------ | ---------------------: | ------------------: |
| 1            |              0.7 / 2.6 |         51.5 / 56.5 |
| 3            |              1.9 / 0.6 |         48.9 / 47.6 |

See [all 80 process records](release/arrivals.csv) and
[the timing protocol](method.md#scheduled-writes). The CPU cost
of dispatch and the choice of queue affect both runtimes. A
percentile of one phase cannot be subtracted from another to
attribute the difference.

At three million requests/s, typical load latency improved in all
four paired trials, but the median change remained within A/A
variation. Pooled total p99.9 fell from 44.56 to 37.95 ms. In
contrast, for puts one copy of the candidate finished above the
0.9.1 p99.9 and the other below it. The same reversal occurred
at one million puts/s. The data do not establish a repeatable
direction for the pooled put tail.

Eight of the 32 three-million-load windows on 0.9.2 recorded a GC
pause. Those windows accounted for 437,607 of the 484,868 requests
delayed by more than 10 ms. The other 47,261 fell in two windows
with no recorded GC pause. For puts the corresponding counts were
118,369 and 73,025. A pause somewhere in a window does not prove
that GC caused a particular delay. The [window records](release/arrival-windows.csv)
include dispatch, queue and individual call measurements.

## Read regressions

We repeated the remaining slow cases with the same driver binaries.
Each row shows two medians in ns/op, the median of the paired
changes and the largest absolute paired difference between copies
of the candidate. The last number in the workload is the worker
count or, for instant+removal, the resident count. All seven profiles
use Server GC.

| Runtime |          Workload and scale |           ns/op | Change |   A/A |
| ------- | --------------------------: | --------------: | -----: | ----: |
| net10-s |  weight-ttl-cycle-65536 · 1 |   37.42 / 35.59 |  −4.9% | 19.8% |
| net10-s |        size-cycle-65536 · 1 |   20.70 / 24.03 | +16.1% |  7.1% |
| net10-s |           phase-weight · 10 |   28.59 / 25.12 | −12.2% |  9.7% |
| net10-s |      instant+removal · 8192 | 417.69 / 303.88 | −26.6% | 38.1% |
| net10-s | instant+removal-long · 8192 | 435.68 / 291.79 | −33.0% | 10.4% |
| net8-s  |            weight-load · 10 | 150.01 / 135.39 |  −6.9% |  3.9% |
| net8-s  |        weight-ttl-load · 10 | 170.38 / 150.03 | −15.1% |  3.8% |

The [84 process records](release/recheck.csv) cover three matched
rounds per case. The two removal listener tests use the same driver
with an immediately completed async load. They keep the last seven
of ten and 24 windows respectively. The two resident cycles and the
.NET 8 streams check improvements that varied across builds.
All three extended listener pairs ran faster than 0.9.1. With the
shorter run, one pair ran slower and the A/A spread reached 38%.
The [phase change](README.md#changing-working-sets) took 19% longer
in the primary run. One repeat took 54% longer and two took less
time. A single reader cycling over 65,536 resident keys in a size
cache took longer in all three pairs, with a median increase of
16% against 6% in the primary run.

## Repeatability of stalls and renewals

Four rounds rotated the reference, candidate, an earlier build
(`eb5461a`) and a second copy of the candidate through every position.
The [80 records](release/other-control.csv) preserve the order and all
four builds. Each value below takes the median across four processes.
For p99.9 each process contributes its median window percentile. Stall
counts cover 4,194,304 loads per process. These figures can differ
from the [pooled tails](README.md#long-stalls-during-replacement).
Changes and A/A use the same paired definitions as above.

| Workload                 |         Metric |     0.9.1 / 0.9.2 |    Change |   A/A |
| ------------------------ | -------------: | ----------------: | --------: | ----: |
| Size load                |          ns/op |   178.69 / 167.88 |     −4.3% | 13.2% |
| Size load                |      CPU ns/op |   628.44 / 565.14 |    −10.2% | 11.5% |
| Size load                |       p99.9 µs |      55.08 / 2.72 |    −95.1% | 35.8% |
| Size load                |      over 1 ms |   557.50 / 654.00 |    +17.9% | 23.4% |
| Size load                |     over 10 ms |   115.50 / 114.00 |     +3.8% |  9.6% |
| Listener load            |          ns/op |   195.80 / 173.57 |    −14.3% | 12.1% |
| Listener load            |      CPU ns/op |   689.75 / 612.67 |    −12.2% | 15.2% |
| Listener load            |       p99.9 µs |      61.70 / 2.62 |    −95.8% | 32.0% |
| Listener load            |      over 1 ms |   392.00 / 529.50 |    +31.4% | 24.9% |
| Listener load            |     over 10 ms |   143.00 / 111.00 |    −21.6% | 13.3% |
| Weighted TTL load        |          ns/op |   202.44 / 184.04 |     −9.8% |  7.8% |
| Weighted TTL load        |      CPU ns/op |   687.77 / 605.97 |    −12.2% |  3.6% |
| Weighted TTL load        |       p99.9 µs |      66.78 / 3.55 |    −95.1% | 30.5% |
| Weighted TTL load        |      over 1 ms |   564.00 / 731.50 |    +24.9% | 17.4% |
| Weighted TTL load        |     over 10 ms |   156.00 / 136.50 |     −8.7% |  7.6% |
| Shared cancellation, TTL |          ns/op |   274.76 / 349.74 |    +27.4% | 25.2% |
| Shared cancellation, TTL |      CPU ns/op | 1,115.68 / 794.42 |    −32.0% | 54.8% |
| Shared cancellation, TTL |       p99.9 µs |    14.60 / 193.32 | +1,024.1% | 86.3% |
| Shared cancellation, TTL | end to end, ms |     37.97 / 29.99 |    −21.0% | 22.2% |
| Replace and read         |          ns/op |     84.80 / 80.09 |     −5.5% |  1.6% |
| Replace and read         |      CPU ns/op |   232.21 / 220.73 |     −4.9% |  2.9% |

For shared cancellation, ten workers register 81,920 waits across
64 pending keys with TTL. End to end combines the registration
interval and the time to deliver all results in each window.
The renewal test replaces a resident and reads it back on a
size-limited cache with no expiration.

## Earlier controls on `1cd4eb0`

### Why the pressure check changed

The earlier two-arm experiment below exposed an increase in the time
from backend release to observing the last result. The candidate in
this table is `1cd4eb0`, before the extra capacity check.

Four [paired comparisons](release/before/fanout-control.csv) kept the
original eight measured windows per process, plus ten later windows
on each of the same processes. Each used eight workers, separate
cancellation tokens and queued backend continuations. Each batch
row shows p99.9 in µs and the next row shows p99 in µs.

| Batch               | 0.9.1 / `1cd4eb0` |         A/B range | A/B median | A/A max |
| ------------------- | ----------------: | ----------------: | ---------: | ------: |
| 8-4-4 windows 7–14  |     2,061 / 1,299 |   −52.3% to +5.6% |     −29.8% |   47.7% |
| p99                 |     169.8 / 140.2 | −48.2% to +115.4% |     −28.0% |  238.7% |
| 8-4-4 windows 15–24 |     1,120 / 1,062 |  −19.3% to +26.6% |      −3.7% |   17.1% |
| p99                 |      68.2 / 122.0 |  +58.0% to +94.5% |     +79.9% |   28.4% |
| 8-8-8 windows 7–14  |     1,032 / 1,953 |  +33.6% to +99.0% |     +77.8% |   85.5% |
| p99                 |     149.8 / 160.0 |  −14.3% to +24.7% |      +7.6% |  133.9% |
| 8-8-8 windows 15–24 |       921 / 1,744 | +38.5% to +118.2% |     +79.3% |   14.5% |
| p99                 |     128.4 / 165.0 |  +5.4% to +109.6% |     +20.6% |   41.9% |

### Earlier write regressions

The next three sections report diagnostics from the build before the first
journal change. In the `before` directory, `candidate`, `left` and `right`
all refer to `1cd4eb0`. See the [final streams](README.md#writes-and-fresh-loads)
for results on the release candidate.

Each A/B pair
compares 0.9.1 and `1cd4eb0`. The A/A pair uses two copies of `1cd4eb0`.
The first numeric column reports process medians in ns/op. The paired
changes use the ratio **within** each round. The last column is the
largest absolute difference between identical builds.

| Workload                                     | 0.9.1 / `1cd4eb0` |        A/B range | A/B median | A/A max |
| -------------------------------------------- | ----------------: | ---------------: | ---------: | ------: |
| Weight + TTL put, ten workers                |   102.72 / 115.56 |  +9.9% to +13.3% |     +12.4% |    3.0% |
| CPU                                          |   216.14 / 266.19 | +22.4% to +23.2% |     +23.1% |    5.6% |
| Plus seven shared reads                      |     31.21 / 31.52 |   −3.9% to +4.5% |      +1.0% |    7.0% |
| CPU                                          |   138.48 / 122.71 |  −11.6% to −6.6% |     −11.4% |    4.8% |
| Weighted put, seven recent reads, one worker |     36.20 / 38.87 |  +4.4% to +11.5% |      +6.3% |    3.1% |
| CPU                                          |     36.19 / 39.02 |  +4.8% to +10.4% |      +6.5% |    4.1% |
| Size load, one worker                        |   222.19 / 234.71 |   +4.0% to +7.9% |      +6.0% |    2.0% |
| CPU                                          |   223.59 / 235.09 |   +3.0% to +7.6% |      +5.6% |    2.1% |
| Repeated replacement with removal listener   |   105.14 / 129.34 | +5.8% to +135.7% |     +35.8% |   50.5% |
| CPU                                          |   213.66 / 260.31 | +5.4% to +204.3% |     +34.9% |   50.9% |
| Weighted replacement without expiry          |     48.75 / 46.45 | −18.5% to +21.4% |      −5.5% |   28.6% |
| CPU                                          |   149.74 / 120.72 | −36.7% to +23.1% |     −19.4% |   69.1% |

The [streams](release/before/stream-control.csv) used three rounds and
a copy of the same driver with process CPU and full-journal counts
sampled outside the timed loop. The shared-read result varied in
direction, with lower CPU in every pair. The single-worker results
were smaller than 10% at the median but exceeded the A/A range.

The last two workloads used four rounds. The [listener](release/before/removal-control.csv)
invokes 99,999 callbacks per sample, replacing a value on one key.
[Untimed weighted replacements](release/before/renewal-control.csv)
cycle through 65,536 keys. Both controls had substantial variation
between identical builds.

### Earlier read regressions

The candidate in this control was `1cd4eb0`.

The [four paired rounds](release/before/read-control.csv) cover the
single-reader hit cycle with CPU diagnostics and two ten-worker
weighted traces. Miss changes are relative. The other rows give
ns per request.

| Case                    | 0.9.1 / `1cd4eb0` |       A/B range | A/B median | A/A max |
| ----------------------- | ----------------: | --------------: | ---------: | ------: |
| 65,536 hits, one reader |     20.88 / 23.26 | +7.1% to +13.7% |     +11.4% |    3.2% |
| CPU                     |     44.10 / 49.86 | −8.0% to +25.7% |     +14.4% |   10.7% |
| Zipf                    |     37.29 / 34.64 | −22.1% to −2.0% |      −6.6% |   24.3% |
| Miss rate (%)           |   10.198 / 10.202 |  −0.2% to +0.3% |       0.0% |    0.2% |
| Promote                 |     51.65 / 50.35 | −6.8% to +15.3% |      −1.3% |    5.4% |
| Miss rate (%)           |   14.830 / 15.433 |  −5.4% to +7.7% |      +4.3% |    7.5% |

## Warmup and callback costs

This comparison also used `1cd4eb0`. The driver recorded every round,
including startup and the original measurement window.

The largest apparent slowdown combined an immediately completed
async load with a removal listener. All three original processes
measured rounds 4–10. For `1cd4eb0`, round seven was still between 646
and 886 ns. The final three rounds of those same processes had
medians of 418.1 / 305.6 ns in 0.9.1 and `1cd4eb0`.

To test how the result changes over time, we ran three fresh processes
for 24 rounds. Each cell is **0.9.1 / `1cd4eb0`** in ns per key.
The last column is process CPU over rounds 18–24. All trials count
registration, publication, waiting for results and any callbacks.

| Workload               |     Original 4–10 |          New 4–10 |         New 18–24 |          CPU 18–24 |
| ---------------------- | ----------------: | ----------------: | ----------------: | -----------------: |
| Completed + removal    |     421.7 / 770.4 |     478.4 / 333.2 |     395.2 / 299.2 |      840.4 / 602.4 |
| Same with weight + TTL |     537.5 / 446.4 |     553.5 / 461.0 |     490.4 / 426.1 |      990.0 / 869.7 |
| Pending + removal      |     528.4 / 468.6 |     528.0 / 476.2 |     519.6 / 472.8 |    1,066.5 / 959.1 |
| Pool, one waiter       | 3,293.4 / 3,238.6 | 4,175.3 / 2,863.9 | 1,449.1 / 1,034.7 |  6,714.3 / 4,182.4 |
| Pool, eight callers    | 4,889.9 / 2,938.1 | 5,129.6 / 2,821.4 | 4,961.6 / 1,455.8 | 29,489.9 / 6,113.0 |

The extended run puts Caffeine at 274.3 ns for a completed
load with removal. Disabling tiered compilation on .NET gave
743.3 / 500.9 ns over rounds 4–10 of another three processes per
build. The early increase depends on warmup and scheduling.
[All windows](release/before/load-warmup.csv) include those first calls
and the two primary pool processes per build.
