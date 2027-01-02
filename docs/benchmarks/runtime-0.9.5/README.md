# 0.9.5 performance investigation

Start with the [selected execution strategy and local qualification](selected.md).
The [writer experiments](writer-pressure.md) and [read and shrink
experiments](read-learning.md) explain why the engine selects a fixed
route for delivery and adapts to contention as it runs.
The [request-context study](request-context.md) measures recursion
protection inside Kestrel and tests three other designs against it.

## Earlier builds

The [Cape measurements](integrated.md) and [local checks](ready.md)
cover the combined writer, timer and admission changes. Start with
the one-writer and ten-writer streams, then the phases on a single
instance to see what changes during a burst.

The earlier [Strand results](candidate.md) and
[local validation](qualification.md) separate
[handover on one cache](handover.md), [scheduled latency](stalls.md),
[admission after a change of demand](renewal-quality.md) and
[the service comparison](candidate-service.md).
The [publication tests](publication.md) isolate callback and deadline
costs. The [weighted replay](admission-signals.md) compares switching
to new keys and returning to old ones on identical request sequences.
The earlier experiments below explain which changes survived.

The baseline is [0.9.2](../runtime-0.9.2/README.md) on a ten-core
M1 Pro. Ref and Twin are two runs of the identical 0.9.2 assembly.
The first candidate, GuardF, changes [async registration](registration.md) and lets a cold
stripe recover after concurrent writes. The [paired comparisons](comparison.md)
cover steady workloads and admission. We retained the full read
sample after [testing a return to earlier keys](sweeps.md). See
[writer stalls](controls.md) for the wake-up experiments,
[scheduled requests](latency.md) for the effect on queues and
[service timing](service.md) for the end-to-end measurement.

This is a local 0.9.5 experiment based on v0.9.2 (`d7e836f`). The
version file still identifies the release baseline. The [binary
comparison](comparison.md) records which builds supplied the results.

## Where to look

- [Engine structure and ownership transitions](architecture.md) compares
  a small kernel, specialized plans and an adaptive writer on one cache.
- [Single-writer loading and read renewal](follow-up.md) breaks down
  caller and process CPU cost, with direct comparisons to Caffeine.
- [Expiration and writer stalls](expiration.md) counts live keys lost,
  waiting across policy passes and latency from scheduled arrivals.
- [Result delivery](delivery.md) follows callers until their continuations
  resume, including cancellation and an unavailable ThreadPool.
- [Memory recovery](recovery.md) separates allocation, retained objects,
  capacity reductions, timer work and Linux cgroup limits.
- [HTTP precision](crossover.md) compares three ways of separating
  service cost from client scheduling alongside the original gate.

## First candidate on .NET 10 Server GC

| Situation | Result against the two 0.9.2 controls |
| --- | --- |
| Ten writers return to one, weighted TTL loads | Allocations fell from 232 to 90 B/load. Elapsed time rose by up to 4.8% with the default heap and fell slightly at 256 MiB. |
| Ten callers join 64 pending keys with one cancellation source | Registration p99.9 fell from 22–26 to 7.5 µs. Completing the group took longer. |
| Three million weighted TTL loads/s offered | Requests over 1 ms fell from 16–18% to 8.2%. Load p99.9 was worse at one million/s. |
| One million weighted TTL puts/s offered | Total p99.9 rose in the first comparison. It fell in 11 of 12 [follow-up pairs](latency.md#who-was-using-the-lane). |
| Saturated weighted TTL puts | p99.9 improved by about 19%. p99.99 increased by 8–12%. |

The largest remaining [single-worker gaps](comparison.md) include
weighted TTL traffic with expiring cohorts (2.33–2.41× Caffeine)
and fresh weighted TTL loads (1.74×). The measurements support
recovering a cold writer and reducing join contention. They do
not establish a general reduction in service latency.

## Local checks

These checks refer to GuardF. Measurements and validation for subsequent
builds are recorded separately.

On macOS arm64 the Release build and CSharpier checks passed. The
API baseline matched. Each combination of .NET 8, 10 and 11 with
Server and Workstation GC passed 1,516 core, 11 DI and 13 stress
tests. That gives 9,240 passes across six configurations. The six
source consumer runs and the .NET 10 ASP.NET Core, gRPC and Worker
sample checks passed. Both local validation packages and their
symbols passed archive checks. Separate Core and DI consumers ran
against those packages on .NET 8, 10 and 11. The package IDs were
local to this test.

The [service checks](service.md) completed all 3.84 million mixed
and 3.6 million resident requests. The resident 5% CPU and p99
budget was inconclusive on both runtimes. Every pair of identical
controls exceeded 5% on at least one metric.

On .NET 8 and 10 with Server GC all twelve five-second soak cases
passed. The 30-second endurance checks completed 38,544,896 and
51,371,520 operations respectively. Each checked 4,872 weak
references at least two cycles old without finding a live target.
The full 30-minute soaks, eight-hour endurance run, hosted CI,
Native AOT validation and publication were **Not run** on that early
candidate. See [Peak](selected.md) for checks on the selected build.

### Does the managed heap keep growing?

The 30-second .NET 10 smoke run had only five complete observation
windows. Extrapolating its slope gave 51 MiB/hour. The probe keeps
12 weak references per cycle and stops adding to the queue after
128 cycles. A 30-cycle run cannot show behavior with that queue full.

We used the same [endurance probe](../../../tools/LoadingCache.EnduranceProbe/Program.cs)
on .NET 10 Server GC with `--seconds 720 --cycle-seconds 4 --warmup-cycles 10`,
first with 0.9.2 and then with the local Release build. Each run had
180 cycles and 174,636 checks of references at least two cycles old.
None were alive. The [34 windows per run](retention.csv) each give
the median managed bytes after disposal and full collections for
five cycles. The last ten windows cover cycles 130–179, after the
reference count reached 1,536.

| Build | Operations | Largest growth over first window | Median of last ten windows |
| --- | ---: | ---: | ---: |
| 0.9.2 | 1,307,067,904 | 166.4 KiB | 1.20 MiB |
| Candidate | 1,302,820,864 | 159.6 KiB | 1.18 MiB |

The steep initial slope did not persist. The candidate's last window
dipped to 0.87 MiB. Including it gives a fitted slope of 0.44 MiB/hour
against 0.73 for 0.9.2. Omitting the last window in both runs gives
0.75 and 0.73 respectively. This short diagnostic cannot establish a
retention advantage or qualify the eight-hour gate.

## What the allocation change covers

The change helps a cold stream on an instance that recently had
several writers. A permanently single-writer cache could already
recycle entries. An instance with a busy journal or evidence of
reuse in its current policy sample keeps buffering. The logical
load chain still flows into child tasks so that a loader waiting
on itself through another thread fails promptly. That accounts for
[72 bytes per synchronous load](../runtime-0.9.2/controls.md#what-a-synchronous-miss-has-to-pay-for)
with the reference keys used here.

## Returning to a single writer

The [0.9.2 streams](../runtime-0.9.2/README.md) keep the number of
writers fixed. [Recovery.cs](Recovery.cs) checks whether a concurrent
burst changes what a *later* writer pays on the same cache. The burst
finishes before measurement. No other requests use that cache during
the measured interval.

Build the file as the sole program in a Release console project with
implicit usings and a reference to LoadingCache. Use the same driver
binary for both revisions. For example, run these arguments on .NET 10
with Server GC and confirm the runtime and GC mode printed on stderr.

```sh
DOTNET_gcServer=1 dotnet Recovery.dll 12 weight-ttl put 0 10
DOTNET_gcServer=1 dotnet Recovery.dll 12 weight-ttl load 0 10
DOTNET_gcServer=1 dotnet Recovery.dll 12 weight-ttl put 0 10 clean
```

Each round alternates the order of two independently populated caches.
Both start with 65,536 residents and statistics enabled. One or ten
writers put 262,144 new keys in total. A lone writer then processes
524,288 more keys. Keys use consecutive integer hashes and are allocated
before timing. Weight is two, the weight limit is 131,072 and the TTL
is twenty minutes. The fourth argument optionally adds lookups over the
last 32 keys in the segment. Each insertion and lookup counts separately.

Segment 0 covers the first 32,768 additions. Segment 1 covers the rest
and includes final cleanup. The optional `clean` control additionally
settles the cache after the burst and after segment 0. By default only
the initial population and final state are explicitly drained. Each
segment records elapsed time, process CPU, total allocations, GC pause
time, lock contention, journal pressure, outstanding changes, sampled
occupancy and read results. The driver checks load, hit, eviction and
miss totals, occupancy, weight and final maintenance state.

Use measurements from an idle machine for timing and report both
histories. Run a duplicate of the same baseline binary to measure noise.
The earlier saturated streams, working set changes and writer latency
remain independent checks. This probe cannot establish that an
optimization improves concurrent throughput or hit quality.

## What changed after a burst

In 0.9.2 allocating a journal permanently disabled inline publication
on that stripe. On Server GC this also disabled reuse of retired entries.
An explicit drain did not restore it. GuardF keeps the allocated journal
and separates it from the decision to buffer writes. After four cold
batches without a refill or recorded hits in the adaptive sample,
the policy owner tries each stripe without waiting and verifies that
all its changes have been applied. New contention can switch that
stripe back to buffering.

Each entry below gives Ref / GuardF / Twin for segment 1 after ten
writers, on .NET 10.0.16 Server GC. Rotate the three processes over
three repetitions per workload. Take the median of the last eight of
twelve rounds, then the median of the three [process medians](recovery.csv).
The two hashes in each row identify the library and raw process output.

| Workload | Allocated B/op | CPU ns/op | Elapsed ns/op |
| --- | ---: | ---: | ---: |
| Size put | 104 / 4.0 / 104 | 139 / 134 / 144 | 128 / 128 / 131 |
| Weight + TTL put | 144 / 2.4 / 144 | 184 / 178 / 194 | 167 / 169 / 173 |
| Weight + TTL put with extra cleanup | 144 / 2.0 / 144 | 194 / 182 / 200 | 169 / 174 / 180 |
| Weight + TTL load | 232 / 90.0 / 232 | 321 / 269 / 364 | 255 / 268 / 266 |

The clearest change is allocation. Weighted TTL loads used 61% fewer
bytes and 16–26% less CPU time. The median GC pause contribution went
from 5.1 and 12.5 ns/load to zero. A single writer does more maintenance
itself and took 0.5–4.8% longer. That difference is close to the spread
between the two runs of 0.9.2. All arms settled at cleanup.

The same weighted TTL test on [.NET 8 Server GC](recovery8.csv)
showed a larger elapsed-time cost. With [.NET 10 Workstation GC](recoveryWS.csv)
the old implementation already reuses entries while buffering.
GuardF leaves that path in place.

| Runtime and workload | Allocated B/op | CPU ns/op | Elapsed ns/op |
| --- | ---: | ---: | ---: |
| .NET 8 Server put | 144 / 2.1 / 144 | 272 / 239 / 278 | 217 / 226 / 220 |
| .NET 8 Server load | 232 / 89.9 / 232 | 411 / 341 / 419 | 303 / 326 / 302 |
| .NET 10 Workstation put | 0 / 0 / 0 | 182 / 180 / 182 | 166 / 162 / 165 |
| .NET 10 Workstation load | 88 / 88 / 88 | 315 / 314 / 309 | 288 / 284 / 285 |

In particular, the .NET 8 Server load took about 8% longer after
contention despite using 17–19% less CPU. This matters to a service
that returns to one latency-sensitive caller after a burst.

### Memory-constrained service

Repeat the post-burst measurement with `DOTNET_GCHeapHardLimit=10000000`
(hexadecimal) and Server GC. In a copy of Recovery.cs, verify
`GC.GetGCMemoryInfo().TotalAvailableMemoryBytes == 268435456` and
`GCSettings.IsServerGC` before starting. Use the same two histories,
four warmups and eight measured rounds per process. Each cell lists
Ref / GuardF / Twin in ns/op. GC uses the change in total pause time
over the segment, amortized across the calls. See the records for
[.NET 10](recoveryLimited10.csv) and [.NET 8](recoveryLimited8.csv).

| Weight + TTL | CPU | GC pause | Elapsed |
| --- | ---: | ---: | ---: |
| .NET 10 put | 249 / 179 / 246 | 7.94 / 0 / 6.99 | 177 / 170 / 180 |
| .NET 10 load | 422 / 300 / 415 | 16.36 / 3.28 / 16.07 | 262 / 256 / 265 |
| .NET 8 put | 359 / 238 / 365 | 9.99 / 0 / 11.18 | 221 / 232 / 226 |
| .NET 8 load | 562 / 393 / 559 | 22.80 / 5.71 / 25.60 | 323 / 329 / 327 |

On both runtimes, puts used about 2 B/op and loads about 90 B/op in
this segment, down from 144 and 232 respectively. On .NET 10 the
lower GC cost coincided with a small elapsed-time saving. On .NET 8
the CPU savings remained substantial but elapsed time still increased.

An earlier version resumed inline publication after a single quiet
batch. Under continuous ten-writer pressure a helper could momentarily
catch up. Weighted TTL puts slowed from roughly 122 to 147 ns and
CPU time rose from 256 to 384 ns per operation. That version was
discarded.

## Why look beyond the window?

The admission window can look cold even when the rest of the cache
is busy. Restoring inline publication changes when reads and writes
reach the policy. We isolated this effect on the mixed `twoPass`
trace of [PublicShift](../reuse-0.9.1/PublicShift.cs), using `cost`
mode and n = 1,024. Each cell gives mean miss percentage over 56
inputs including cold fill. Repeat the [original 28 seeds](../runtime-0.9.2/method.md)
twice, then test two disjoint groups of 28 new seeds starting at
966,019 with stride 1,427. Rotate process order between runs.

| Seeds | Ref | Window only | Window and sample | Twin |
| --- | ---: | ---: | ---: | ---: |
| Original | 24.32 | 26.05 | 24.21 | 24.21 |
| New | 24.22 | 25.94 | 24.37 | 24.05 |

Restricting the decision to the writer helping with maintenance
still gave 25.92% and 26.20%. The retained guard reuses the existing
hit count under the policy lock. The four-batch streak resets on
evidence of reads anywhere in the current sample. No new per-hit
counter is needed.
