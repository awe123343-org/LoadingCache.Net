# LoadingCache scaling on Apple M1 Pro

The candidate throughout this directory is intermediate build D
(`4fa9b9a5…`). This study predates the 0.5.0 API and storage changes.
The [protocol](methodology.md) identifies each measured binary.

**The 100× target depends on the operation.** Compared with
[`67ae5c7`](methodology.md), a 32,768-key parent load with four resident
child groups fell from 10,126 ms to 49.6 ms per batch. Cycling through
1,024 resident keys with one reader fell from 24.46 ns to 14.49 ns
per lookup. The first measurement improves by **204×** and the second
by **1.69×**. An application dominated by backend I/O will see yet
another ratio.

These are local Release results on one macOS arm64 host. The comparisons
use .NET 10.0.16 and JDK 25 unless otherwise marked. Each cost below is
the median of fresh process medians. The [tables](tables.md) retain the
process ranges and the [protocol](methodology.md) describes inputs,
runtime versions, build hashes and checks. The library remains experimental.

## Where the large gains come from

| Operation | Reference | Candidate | Speedup |
| --- | ---: | ---: | ---: |
| Nested load, 4,096 × 1 cold | 68.96 ms | 6.48 ms | 10.64× |
| Nested load, 4,096 × 4 warm | 136.40 ms | 5.21 ms | 26.19× |
| Nested load, 16,384 × 4 warm | 2,588.05 ms | 23.25 ms | 111.32× |
| Nested load, 32,768 × 4 warm | 10,125.69 ms | 49.57 ms | 204.25× |
| Strong estimated count, 4,096 entries | 18,368.58 ns | 1.83 ns | 10,035× |
| Untimed strong dictionary count, 4,096 entries | 106,318.97 ns | 14.01 ns | 7,590× |
| Get plus one count per 256 reads, 131,072 entries | 4,221.32 ns | 20.82 ns | 202.71× |
| Get alone, 4,096 entries | 22.30 ns | 14.05 ns | 1.59× |
| TryGetTask, 4,096 entries | 42.92 ns | 17.30 ns | 2.48× |

The parent loader calls `GetAll` on disjoint child groups. Checking each
child against a chain containing every sibling required a quadratic
number of equality checks. The active group now owns a comparer-aware
index. A captured execution context can still check the keys after that
index is collected. The new implementation also validates loader output
once, keeps loader order for publication and uses ordinal positions for
joiners. The large warm case still checks 163,840 mappings, the same
checksum, one backend call and the final weight. The smallest observed
reference process median divided by the largest candidate process median
was 200.4× for that case. At 16,384 × 4 that conservative ratio was 97.6×.

A count now tracks ready mappings at the same synchronisation boundary
as publication, removal and detachment. It excludes pending keys and an
expired value detached during refresh. Weak references still require
liveness checks. An expiring dictionary still checks freshness. With
[fixed deadlines](fixed-count.md) the engine can sometimes establish
that the oldest possible entry is fresh. Pending flights, possible
expiry, variable durations and custom clocks take slower paths. Counting
cost is most visible to code that polls a populated cache frequently.
At 4,096 fresh entries, dictionary count under fixed TTL, TTI or both
improved by 3,126–3,169× across .NET 8 and 10. At 65,536 entries with
TTL and one dictionary count per 256 hits, .NET 8 improved from
9,507 to 35.54 ns/hit (267×) and .NET 10 from 13,901 to 34.02 (409×).
Reaching a deadline can still require a scan. The tests cover the
within-lifetime case.

In the [separate preboxed comparison](tables.md#manual-caches-with-count-observations)
at 4,096 entries, counting took 2.01 ns with the candidate, 8,848 ns
with MemoryCache, 7.46 ns with Caffeine and 2.21 ns with Guava. The
methods have different consistency guarantees. A [dedicated loop](jvm-count.md)
measured Caffeine at 1.62–1.75 ns. Count-only rankings are sensitive
to code generation. At 131,072 entries with a count every 256 hits,
Caffeine took 17.88 ns per hit and LoadingCache 22.76 ns.

## Loading and mutation costs

The 204× gain is against the original library. In the
[separate comparison](tables.md#additional-nested-comparisons) with
ten warmups per process, the same 32,768 × 4 workload took **40.01 ms**
with LoadingCache, **7.04 ms** with Caffeine and **17.50 ms** with Guava.
All three engines returned the expected values with one backend call.
They have different reservation and publication mechanisms.

The [feature scenarios](tables.md#matched-feature-scenarios) measure
complete cycles with enabled statistics. A bulk cycle processes 16 keys.
These measurements include driver work and the final drain. Ratios use
the original cost divided by the candidate cost.

| Scenario | Reference ns | Candidate ns | Speedup | Caffeine ns |
| --- | ---: | ---: | ---: | ---: |
| Synchronous bulk | 7,917 | 2,660 | 2.98× | 3,021 |
| Asynchronous bulk | 8,945 | 2,836 | 3.15× | 5,367 |
| Synchronous miss | 644 | 416 | 1.55× | 209 |
| Miss with an already completed task | 577 | 470 | 1.23× | 308 |
| Capacity churn | 597 | 225 | 2.65× | 75 |
| Mixed mutation and reads | 74 | 51 | 1.46× | 53 |

On .NET, the asynchronous bulk cycle allocated about 10,089 bytes
versus 18,779 previously. Both individual miss cases still allocated
over 590 bytes per cycle. With one, four and ten changed-value writers
the [costs including maintenance](tables.md#writes-with-drain) fell
by factors of 1.47, 1.24 and 1.25 respectively.
The separate [Caffeine JMH run](jmh.md) gave 98, 125 and 183 ns/write
using fork medians. The .NET write probe gave 221, 249 and 240 for the
candidate. The two harnesses differ in coordination and drain checks.

With [100 overlapping calls](controls.md#overlapping-calls) for a
single missing key, both versions of LoadingCache invoked the backend
once and native MemoryCache invoked it 100 times in every group.
This is an existing coalescing guarantee. The runner gates completion
to force overlap and provides no latency ratio.

## Ordinary resident lookups

With 1,024 preboxed keys, no expiry, one worker and statistics disabled,
the reference cost was 24.46 ns per hit. The candidate used 14.49 ns,
MemoryCache 22.18 ns, Caffeine 17.90 ns and Guava 37.47 ns. With ten
workers the candidate cost was 1.74 ns per hit. Parallel wall time per
operation is inverse aggregate throughput. Individual calls take longer.

Across the [18 bounded cases](tables.md#resident-hits), the candidate
had a lower median than the reference in 18, MemoryCache in 16, Caffeine
in 15 and Guava in 18. It had the lowest median in **13 of 18**. In 11
of those the five candidate process medians were all below every
competitor process median. Two leads had overlapping ranges. One was
the single-reader TTL comparison with MemoryCache, separated by only
0.05%. The other was the ten-worker statistics case against Caffeine.
MemoryCache led single-reader TTI and TTL+TTI. Caffeine led with ten
workers on one hot key and with 16,384 and 65,536 cycling keys. At
65,536 keys the candidate took 2.72 ns/op and Caffeine 1.62, a 68%
cost disadvantage. This matrix gives each case one vote.
It has no production traffic weights or statistical significance test.

On [.NET 8](tables.md#net-runtime-and-key-controls) a single reader
cycling through the preboxed keys took 20.88 ns versus 25.70 ns
previously and 23.23 ns with MemoryCache. MemoryCache led on both
single-reader expiration cases there. Cross-runtime rankings depend
on the JIT, the key representation and the operation.

The [BenchmarkDotNet check](bdn.md) reads one hot integer key.
At capacity 10,000 with statistics disabled, manual LoadingCache
averaged 10.51 ns, BitFaster 12.65 ns and MemoryCache 24.23 ns.
MemoryCache boxed the key and allocated 24 bytes/op. With statistics
enabled, LoadingCache averaged 14.41 ns. The BitFaster control has
no corresponding switch and measured 13.01 ns in that run.
The unbounded ConcurrentDictionary took under 2 ns. In a
[randomised key test](additional.md#lookup-key-types) using distinct
strings with equal content, the candidate and MemoryCache had
overlapping ranges at 36.50 and 36.32 ns per hit.

### Observation cost and policy quality

The implementation keeps a bounded, lossy policy read buffer. On
sustained read-only traffic, a short [maintenance delay](../../adr/0014-cas-read-transport.md)
can leave a full buffer in place longer. New working sets can trigger
early service. Membership checks, deadlines, access touches and enabled
request statistics still run. The number of observations used for
future eviction decisions can change substantially.

In the instrumented statistics-off 1,024-key cycle, reservations per
100 hits fell from 24.66 to 1.81 with one worker and from 3.38 to 0.077
with ten. Part of the default throughput gain comes from doing less
policy work. The [full-replay comparison](tables.md#all-observations-replayed)
forces an empty buffer before each chunk and includes the time to drain
every observation. Those four improvements were **1.32–1.37×**. The
read loops alone, with maintenance time excluded, were much closer.
The statistics-on loop without expiry took 34.61 ns versus 34.08 ns
in the reference. Use the full-replay rows to compare equal event work.

A [separate build](additional.md#read-scheduling) disabled only the
one-shot delay. It took 26.63 ns per single-reader hit compared with
24.87 for the reference and 14.63 for the candidate in the same study.
Delaying read maintenance accounts for much of the advantage in a
sustained read-only workload. On uniform mixed traffic those three
costs were 249, 601 and 251 ns/request respectively. Most of the gain
there survives removal of the delay.

On the [seven fixed mixed streams](tables.md#hit-rates-on-bounded-mixed-traces),
the candidate dropped fewer observations per 100 hits in each case.
Uniform traffic lost 0.088 percentage points, 463 additional misses in
524,288 requests. Cycle gained 0.653 points, 3,426 fewer misses. The
tail and hotset-scan cases also had more misses, 466 and 5 respectively.
These traces insert on a miss without paying for external I/O. A small
hit-rate loss can dominate a throughput gain when backend work is
expensive. These tests do not guarantee the same victim order under
arbitrary timing.

The [working-set transition](additional.md#hot-regions-after-a-longer-read-phase)
exposes another trade-off. After reading 128 keys repeatedly, moving to
a disjoint set of 128 for 256 reads, then inserting 3,072 other keys,
124.38 of the new keys survived on average versus 61.12 previously.
After a broader initial set of 1,024 keys, a subsequent 1,024-read
burst retained 124.79 versus 127.96. A locality hint can miss a
change if the identities have already been observed recently.

The [occupancy diagnostic](occupancy.md) shows why equal configured
capacity alone is insufficient. On a uniform trace with 4,096 possible
keys, the candidate averaged 1,023 observed mappings and 24.945% hits.
Caffeine with its default executor averaged 2,457 and 59.932%. With an
inline executor it averaged 1,023 and 24.941%. The candidate also had
transient excess mappings, with a sampled maximum of 1,156 on this trace.
Every replay finished at or below 1,024.
These observations are from separate instrumented runs.

## Memory and reuse

At 65,536 integer entries, [occupied managed heap](additional.md#occupied-managed-heap)
after a compacting collection fell from about 418 to 353 bytes per
entry for the size-only cache on both runtimes. A weight limit gave
410 and 377 bytes. These are deltas against a live empty cache.
Private bucket inspection found that clearing the size-only cache left
37 slots versus 75,431 before. Refilling pays to grow the table again.
Across repeated size-only fill and clear cycles the combined allocation
fell from 456 to 404 bytes per inserted key.

The [one-shot clear](additional.md#occupied-managed-heap) immediately
after a forced collection was slower for fixed TTL. On .NET 8 it took
214 ns per entry versus 124 previously, and on .NET 10 it took 146
versus 127. In the [repeated TTL experiment](refill.md), which includes
cleanup and avoids forcing GC between operations, the clear phase
took 73 versus 121 ns on .NET 8 and 50 versus 169 ns on .NET 10.
The different GC and timing boundaries matter when choosing which
measurement to apply.

## Matched work on .NET 8 and 10

The [paired experiment](paired.md) covers resident reads, mixed updates,
capacity churn and asynchronous misses with statistics off and on.
All 48 candidate/reference pairs had lower wall cost (11.7–63.3%)
and lower CPU cost (5.8–90.7%). CPU is process-wide, including
background maintenance. These comparisons do not weight workloads
by their frequency in an application.

One comparison of identical candidate bytes had a 10.8% CPU difference
for mixed work on .NET 8 with statistics off. The three paired changes
there were −70.2%, −70.8% and −72.2%. No paired comparison showed the
[budgeted](../../v1-performance-gates.md) 10% regression. The
[protocol](methodology.md#self-regression-and-service-profiles)
also records an earlier run affected by system sleep. All 192 records
from that attempt are kept separately.

## Tail latency and loading

In the [short four-worker run](controls.md), throughput rose from
20.01 to 21.64 million resident requests per second. The median process
p99 rose from 0.334 to 0.542 µs. Those samples include startup. A
throughput gain alone cannot establish a tail-latency gain.

The [HTTP results](services.md) are inconclusive on both runtimes.
The largest p99 differences between identical controls reached 126.87%
on .NET 8 and 209.09% on .NET 10. Both exceed the required 5%
resolution. One .NET 10 control rejected 41 requests, invalidating
that pair. The independent loading and recovery checks passed on
both runtimes, including the rejection of new work while timed-out
backends still held their permits.
