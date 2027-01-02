# Execution strategy selected for 0.9.5

The local build is Peak on `perf/0.9.5`, based on 0.9.2 at `d7e836f`.
A cache gets a fixed publication decision at construction. It can use
inline or buffered maintenance during its lifetime. No caller has to
promise that another writer will never arrive.

See the [Server GC and Caffeine results](peak-streams.md),
[live entries and admission](peak-quality.md),
[memory recovery and delivery](peak-recovery.md),
[HTTP origin traffic and resident controls](peak-service.md),
[Kestrel request context and recursive loads](request-context.md),
[writer latency](peak-tail.md),
[writer transitions on one cache](peak-transitions.md),
[repeated bursts and Caffeine](peak-bursts.md) and
[reader handover under a capacity cut](read-learning.md#integrated-results-on-peak)
for the costs of entering a burst, recovering from it and relearning
the active keys.

## What still matters in a service

The ten-writer [steady streams](peak-streams.md#interpretation) all
had lower elapsed medians than default Caffeine on .NET 10 Server GC.
Two were within 2%. A short burst, synchronized expiry and scheduled
arrivals give different answers. Peak remains experimental.

| Situation | Measured trade-off against 0.9.2 |
| --- | --- |
| [One writer, then ten, then one](peak-transitions.md#paired-controls) | Weighted TTL loads took 4.9% less time and allocated 25.9% less across the round. During the burst alone they took 13.8% more time and 18.7% more CPU. |
| [One million arrivals/s](peak-tail.md#pooling-all-96-windows) | Fewer weighted TTL loads exceeded 10 ms, but pooled scheduled p99.999 rose from 36.66 and 30.80 ms on the controls to 44.34 ms. |
| [Expiry waves](peak-quality.md#synchronized-expiration) | Peak retained every still-valid key in this trace. On .NET 8 Server GC, ten writers paid 23% more at TTL load p99.99 and 36% more at variable put p99.99 across six paired blocks. |
| [Changing demand](peak-quality.md#admission-with-repeated-and-changing-keys) | Across 1,920 weighted inputs the mean cell change was +0.046 percentage points of misses. In a separate test, returning to old keys after 16 weighted variable passes raised final misses from 12.64% and 12.90% to 26.83%. |
| [Cancellation](peak-recovery.md#caller-resume-time) | With one shared token, .NET 10 same-key join-to-resume p99.9 fell from 5.88 to 3.75 ms. Canceling all waiters on a key increased the count over 10 ms after signal from 31,473 to 37,021 out of 184,320. |
| [Shrinking a million entries to 64](peak-recovery.md#shrink-followed-by-writes) | Size-only retention fell from 8.68 to 0.81 MiB. Weighted TTL retained 8.70 MiB on both and elapsed time including shrink and subsequent puts grew 13%. |
| [HTTP](peak-service.md#independent-resident-budget) | All 3.84 million mixed requests completed. The separate resident 5% test is inconclusive on .NET 8 and 10. Even identical controls differed by more than the budget. |

## What the decision changes

| Boundary | Decision | Always enforced |
| --- | --- | --- |
| Construction | A striped private completion without a fixed alarm or eviction listener can finish under its key. Other configurations allow handoff after unlocking. | Same lifetime, cancellation, timer and callback obligations. |
| Absent key | On an eligible miss install the running placeholder before claiming journal space. An eligible fresh put can take one remaining slot after proving the hash absent. | A key owner checks membership. Hash collisions go through ordinary lookup. A loader runs outside all locks. |
| Return from loader | Make one commit attempt. Reserve two journal slots including rollback. A waiter may already have promoted the private reservation. | Recheck identity, epoch, retirement, disposal and flight state. The load chain still flows through the execution context. |
| Admission | An unbuffered key owner may obtain the policy lock immediately. One victim can return directly. Otherwise buffer in stripe order and retire victims under their own keys. | One capacity, policy and frequency sketch. Only a drained stripe can return to inline admission. |
| Read feedback | A stable reader can apply a renewal or selected observation under a nonblocking policy lock. Cleanup can expose headroom even if no more writes arrive. Local and buffered replay age the same locality hints. | The value and deadline are settled first. A busy gate, changed reader or pending admission keeps the ring path available. |

We tried [specialized engines and a cache-wide writer lease](architecture.md#configuration-versus-contention).
The simple engine in the [lower-bound experiment](architecture.md#what-does-the-synchronous-protocol-cost)
cannot safely admit a second writer. The lease did support contention,
but put a shared decision back on every write and regressed when ten
writers arrived. Generic specialization showed no consistent advantage
over fixed flags. We kept one owner for each mutable structure and
removed the speculative second path through completion. See the
[publication controls](writer-pressure.md#a-single-commit-after-user-code)
and [reader transitions](read-learning.md#age-the-same-observation-window-on-both-paths).

## How much of the single-writer gap closed?

On this host, the share closed is the reduction in elapsed time
divided by the original excess over default Caffeine. All three
values come from the [same protocol for each row](peak-streams.md).
This is a comparison with a specific executor and workload.
It does not estimate a minimum attainable time.

| One writer, ns/op | 0.9.2 | Peak | Caffeine | Share closed | Gap left, ns |
| --- | ---: | ---: | ---: | ---: | ---: |
| Weighted TTL load | 242.9 | 211.2 | 153.5 | 35% | 57.7 |
| Weighted TTL put | 158.5 | 146.2 | 123.4 | 35% | 22.8 |
| Fresh variable load | 273.6 | 230.4 | 144.1 | 33% | 86.3 |
| Fresh variable put | 227.0 | 174.1 | 114.2 | 47% | 59.9 |
| Read and renew, 20 s / 10 s | 93.71 | 69.17 | 34.82 | 42% | 34.35 |
| Replace and renew, 10 s | 99.48 | 94.84 | 43.44 | 8% | 51.40 |
| Synchronous listener load | 248.0 | 237.7 | 124.2 | 8% | 113.5 |

The [isolated controls](architecture.md#what-does-the-synchronous-protocol-cost)
put the cost of flowing the logical chain at about 44 ns on an
earlier build. That is a different binary. Subtracting it from the
remaining gap would count overlapping work and relax the recursive
load guarantee. We repeated the [initial controls](publication.md#a-request-with-a-flowing-context)
on Peak inside [Kestrel](request-context.md). A default local host
carried two slots, with a 39.7 ns difference from omitting the sync
guard. In a localized request with eleven additional application
slots the difference reached 254.5 ns. An application grouping those
same fields saved about 448 B per lookup in the one-miss-per-request
test. Actual ambient state on deployed hosts is unknown.

Changing who maintains the cache affects the comparison in the other
direction. Weighted TTL load on Peak took 213.7 CPU ns versus 334.4
for default Caffeine. With a direct executor Caffeine took 285.8 ns
elapsed on that stream.

## Checks on the selected source

The Apple M1 Pro host ran SDK 11.0.101 with Release binaries. The local
core built for the probes (`d4138226500e`) and solution (`4ffbefc3b998`)
match on 2,069 method bodies and the managed member manifest. The
runtime hashes differ. We verify method bodies, signatures, metadata
references and exception regions before JIT compilation. Restore,
build, formatter, public API checks, ASP.NET Core, gRPC and Worker
sample smoke passed.

| Runtime | GC modes | Core per mode | DI | Stress | Source consumer |
| --- | --- | ---: | ---: | ---: | --- |
| 8.0.34 | Server, Workstation | 1,587 | 11 | 13 | Both passed |
| 10.0.16 | Server, Workstation | 1,587 | 11 | 13 | Both passed |
| 11.0.1 | Server, Workstation | 1,587 | 11 | 13 | Both passed |

All 9,666 test executions passed, with no skips. An earlier integration
(`8ea627afd9fe`) restricted the cleanup hint to striped directories.
Both manually scheduled shrink cases failed. The corrected rule applies
at expiration cleanup on both directories and the entire matrix ran on
the corrected build. The [acceptance criteria](../../v1-performance-gates.md)
define the separate performance budgets. Hosted CI, PR and release
are Not run.

[Assemblies](peak-build.csv) · [Test counts and input hashes](peak-tests.csv)
· [Loading admission](peak-loading.csv)

All twelve loading runs passed across .NET 8 and 10 with statistics
off and on. Normal operation served all 72,000 measured requests.
The worst run's p99 was 36.22 ms against 250 ms. Each forced burst
held the eight backend permits, timed out eight requests and rejected
24 excess requests and eight additional permit checks. All 64 recovery
requests per run completed. Each 64-way fan-in used one backend call.
Both runtimes also passed stability smoke. Its short retention samples
are for exercising the probe only.

### Local package, trimmed and native checks

Both [local archives](peak-packages.csv) used version `0.9.5` and
the `.LocalValidation` suffix on their package IDs. The core and DI
packages matched the corresponding solution builds on 2,069 and 12
method bodies and signatures, respectively. All [six consumers](peak-consumers.csv)
restored and ran on .NET 8.0.34, 10.0.16 and 11.0.1. Rebuilding the
solution after packaging produced the original tested core hash with
zero warnings or errors. No release ID, feed or version file changed.

All [eight macOS arm64 jobs](peak-aot.csv) published and ran locally.
The matrix covers both libraries, .NET 8 and 10, trimmed managed
builds and Native AOT. Each native executable reported dynamic code
disabled. Both .NET 8 native links emitted the Apple linker warning
that `-ld_classic` is ignored. An initial preflight rejected a runtime
path outside the worktree. The completed runs used matching local
copies of both runtime directories. Other native platforms are
**Not run** for this candidate.

## Self-regression gate

The [192 Server GC measurements](peak-standard.csv) compare the
solution build and 0.9.2. The two controls are byte-identical copies
of 0.9.2. Each combination of .NET 8 or 10, statistics on or off,
resident reads, mixed work, size churn or a synchronously completed
async miss has three paired rounds. For each metric use the median
of per-round percentage changes. This can differ from dividing the
two process medians shown in the [32 comparisons](peak-self.csv).

No median regression exceeded the 10% investigation threshold on
these profiles. Wall-time changes ranged from −2.0% to +5.4%. The
largest was .NET 10 size churn with statistics on, where the
control-to-control spread reached 9.2%. CPU changes ranged from
−15.1% to +9.0%. The latter was the .NET 10 async miss with
statistics off and varied from −10.8% to +13.1% across rounds.
This gate does not cover [weighted capacity reductions](peak-recovery.md)
or [cohort stalls](peak-quality.md). Both show costs outside these
bounds.
