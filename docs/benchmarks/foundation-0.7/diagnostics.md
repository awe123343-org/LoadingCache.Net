# Where the time went

These are **selection experiments** on the M1 Pro. See the [plan](README.md)
for the baseline and the scope of the comparison. Values in different
experiments are not additive. Each row compares builds in the same run.
Numbers are medians of process medians. Scratch controls that remove work
give an estimate of its cost and cannot serve as replacement implementations.

## Start at synchronous eviction

One writer, limit 1,024, statistics enabled, .NET 10 Workstation. Three
processes, each with 16 warmups and 10 samples of 524,288 cycles. Sampling
with EventPipe clustered at safe points around monitor operations. Separate
controls isolated the cost of the operations reached from those stacks.

| Control                                                            | ns/cycle | Interpretation                                |
| ------------------------------------------------------------------ | -------: | --------------------------------------------- |
| 0.6.0 eviction listener                                            |    189.2 | About 408k callbacks per sample               |
| Skip dispatch to the user                                          |    185.8 | The delegate alone explains little            |
| Skip capture and dispatch                                          |    173.1 | Includes bookkeeping for delivery             |
| Allow ordinary resident replacement with an eviction-only listener |    183.3 | A replacement owes no eviction                |
| Unify striped victim retirement                                    |    184.0 | Reuse the identity check and directory splice |
| Both replacement and retirement                                    |    177.2 | All callbacks still required                  |
| 0.6.0 size churn without a listener                                |    158.1 | Separate control                              |
| Disable the frequency sketch and comparison                        |    103.0 | Changes victim selection and hit rate         |

On the ordinary churn trace the admission policy changes the number of
actual insertions and evictions. To control for this, prepare 2,048
distinct reference keys, clean up to 1,024, then time 262,144 fresh puts
including final cleanup. Reuse the same key objects across rounds. Assert
the prefill, final count, eviction delta and callback delta for **every**
round. A callback performs one atomic increment. Three processes per arm,
20 warmups and 11 samples each.

| Control                             | Listener on, ns/put | Listener off, ns/put |
| ----------------------------------- | ------------------: | -------------------: |
| 0.6.0                               |               190.1 |                147.0 |
| First combined retirement prototype |               178.3 |           Unmeasured |
| Caffeine 3.3.1 default executor     |               104.5 |                109.0 |
| Caffeine 3.3.1 direct executor      |               169.3 |                167.8 |

The executor difference is material even when the final count and eviction
work match. The direct executor is a diagnostic. The comparison target
remains the default. A later scratch build failed to reset a notification
flag during object reuse. The strengthened ScenarioProbe rejects that
build. Its apparent listener gain was invalid.

## Weighted writes

Allocation ticks attributed roughly 28% of weighted churn bytes to arrays
and lists used to return victims. Reusing a policy-owned scratch list and
retiring at each original admission boundary moved 235.5 to 212.6 ns/cycle
and 236.4 to 165.9 B/cycle. On alternating weights the next experiment
retained an eligible resident's storage under both owners and invalidated
its previous task snapshot. This moved 235.4 to 219.5 ns/cycle and 168 to
less than one byte per cycle. Each comparison used three processes.
Conflicting ownership or an oversized value still takes the replacement
path.

## Ten writers and recent reads

Instrumented phase timers inside policy maintenance showed the largest
interval in replay. In a 524,288-load stream with seven reads after each
load, a typical pass series spent about 185 ns per load in replay and 29
in retirement. Most mappings already had observations by admission. Over
519k received at least one such hit in a measured sample. Processing the
first insertion and its observed frequency in one sketch visit removes
this duplicate access. The policy must still see the miss, hit count,
window attribution and saturation. Moving victim removal outside policy
ownership would address a smaller cost and introduce a visibility gap.

The next pair used 1,048,576 additions, limit 65,536, 10 workers, two
processes, six warmups and six samples. The intermediate build included
the logical load context change, weighted and retirement changes and fused
admission. Times include cleanup and use eight operations per addition.

| Workload       | GC          | 0.6.0 ns/op | Intermediate ns/op | Intermediate GC pause ns/op |
| -------------- | ----------- | ----------: | -----------------: | --------------------------: |
| Load + 7 reads | Workstation |        77.6 |               77.4 |                        49.1 |
| Load + 7 reads | Server      |        29.1 |               24.9 |                         1.1 |
| Put + 7 reads  | Workstation |        43.9 |               40.4 |                        19.4 |
| Put + 7 reads  | Server      |        22.0 |               18.2 |                         1.0 |

On Workstation, reducing the work inside the policy did little to address
the dominant pause cost. Collection traces showed much more promotion in
the mixed stream than with fresh loads alone. A new mapping survives as
long as it stays in the admission window. Changing how the directory
represents collisions had limited effect. Two or four slots per bucket
reduced allocation slightly but raised mixed-load time. Even an intrusive
chain control without safe concurrent resize moved only 59.3 to 56.4
ns/op for 524,288 additions and regressed the corresponding puts.

Reusing just the value storage still left an object per new identity.
Reusing the whole mapping in a scratch build moved mixed loads from 71 to
35 and puts from 41 to 21 ns/op on Workstation. That control lacked the
guards required by delayed readers. Server GC was already faster with
fresh objects. This motivated the bounded, generation-checked design in
[ADR 0021](../../adr/0021-admission-and-entry-lifetime.md). The library
does not configure the collector.

## Expiry

One writer, two processes, the same cycle includes a put, three reads
and the fake clock advances. Removing a redundant key selection before
stale cleanup moved TTL from 350 to 307 and TTI from 379 to 333 ns/cycle.
For TTL, disabling scheduling alone cost 323 ns/cycle and skipping wheel
advancement alone cost 326. Neither control would maintain expiry. Keep
the wheel and validate the publication and deadline at the final removal.

Variable expiry previously took a key lock and created a missing-key
receipt before the create callback. Its input is independent of the
missing-key history. Checking absence and epoch at commit moved 551.9
to 524.7 ns and 280 to 256 B per cycle. The 16-key cleanup moved 5,417.8
to 5,141.1 ns and 5,360 to 4,976 B. A present update can now keep the
entry, task history and timer under the appropriate owners. A separate
control that relaxed ownership on a read extension had inconsistent
effects on update time and was discarded.

The existing expiry cycles end in a miss. A separate workload filled
1,024 mappings and overwrote only live keys under one-hour fixed deadlines.
Each sample includes 257 full sweeps with alternating values and cleanup.
One writer, statistics enabled. Checks cover the final value for each key,
count, evictions and, in .NET, replacement accounting and journal backlog.
The initial physical replacement cost about 190 ns and 256 B per put.
Renewing the deadline without a policy write moved this to about 100 ns
and 80 B. With two processes, 16 warmups and 10 samples per process:

| Fixed renewal protocol                     | TTL ns | TTI ns | B/put |
| ------------------------------------------ | -----: | -----: | ----: |
| Prepare and publish immutable snapshots    |   95.5 |   94.0 |    80 |
| Shared busy marker, fresh final snapshot   |   88.3 |   93.2 |    40 |
| Validate the existing publication revision |   77.8 |   80.8 |  <0.1 |

The last protocol is confined to atomic manual values. A refresh can
pause or roll back publication and keeps the existing snapshot mechanism.
The extra validation has a cost on the old expiry cycle. In this screen
TTI moved from 313.7 to 329.5 ns. Compare the final build with 0.6.0
separately. Deferring all timer removals through the journals moved TTL
from 280.7 to 293.8 ns. Lending a timer node saved 72 B but TTL changed
only from 283.9 to 280.8 ns and variable expiry got slower. Neither was
worth changing timer ownership.

## Policy state and arithmetic

The sketch already placed each key's four counters in eight adjacent
64-bit words. Grouping them as a 64-byte inline array preserves the
word count, seeds and lane choices. A single table index bounds all
four pairs. The two-process screen below used 12 warmups and 10 samples
of 262,144 writes. Timing alone cannot identify the generated instruction
responsible for the interaction.

| Change                         | Size churn ns | Eviction listener ns |
| ------------------------------ | ------------: | -------------------: |
| Intermediate before the change |         144.0 |                170.5 |
| Inline hints only              |         144.2 |                171.9 |
| Grouped storage only           |         143.1 |                168.4 |
| Both                           |         130.1 |                154.5 |

The same change had little effect on large fresh puts. Evictions now
come from the sum of size, weight and pressure removals at snapshot time.
That also gives unit-weight caches their evicted weight. This removes
duplicate counter updates and makes the totals agree within one snapshot.
The isolated counter change did not show a large speedup.

In weighted churn, the policy used to link a candidate in probation,
make it temporarily ineligible and then often unlink it immediately.
When exactly one window transfer suffices and either result can restore
the bound, compare first and link only a winner. Preserve the fallback
before drawing any random number. Three processes moved 206.0 to 181.1
ns per churn operation. Alternating weights stayed near 191 ns. Reusing
weighted storage in an earlier experiment moved 168.9 to 9.9 B per
churn operation. An incoming entry can itself be the victim, which makes
the end of its publishing operation the first safe reclamation point.

## Policy quality and capacity

The read path can change policy quality even with identical admission code.
Forcing all reads through the policy owner immediately moved one Zipf
screen from 69.7 to 54.5 ns but reduced cycle hits from 85.9% to 79.1%.
Discarding all observations also lost about three points on Zipf. Neither
is used. At a limit of 1,024 ordinary uniform traffic hit about 25% here
and about 67% on Caffeine. With cleanup after every request those
numbers were 24.99% and 24.98%. See the earlier
[occupancy measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/scaling-20261219/occupancy.md).

For a deterministic control, run the same 524,288 requests, clean up after
each request and give both .NET builds the same policy seed sequence
(`419 + i * 0x9e3779b9` modulo 2^32, i = 1 through 10). Each pair on
cycle, Zipf and uniform produced identical hit count, miss count, checksum
and final occupancy, including after changing the sketch layout. The
production engine keeps randomized policy seeds.

## Why policy ownership stays with the existing coordinator

The direct versus default executor comparison motivated one additional
control on this machine. Instead of waking a worker per drain, coalesce
sustained writes into overlapping passes on the existing coordinator.
Server GC, 65,536 entries, 1,048,576 additions, two processes:

| Stream                      | Current owner ns/op | Overlapping ns/op |
| --------------------------- | ------------------: | ----------------: |
| Put, 1 writer               |               134.4 |              93.7 |
| Load, 1 writer              |               222.7 |             185.0 |
| Put, 10 writers             |                94.9 |             110.9 |
| Load, 10 writers            |               127.7 |             142.1 |
| Put and 7 reads, 10 writers |                18.5 |              23.6 |

Triggering overlap selectively after sustained one-writer traffic recovered
part of the gain. In a separate CPU and occupancy run, a put consumed
about 263 ns of process CPU against 131 and a load about 402 against 209.
Occupancy sampled every 256 operations averaged about 65,803 and peaked
at 67,513 for a one-writer put stream. With inline ownership every sample
was 65,536. Two-writer mixed loads also slowed from 29.6 to 32.5 ns.
The extra CPU, capacity lag and mixed-workload regressions ruled out the
change. The dedicated thread, partitioned capacity and thread-only
recursion experiments from 0.6.0 stayed closed.

## Delayed observations and fixed hits

In six measured windows of a ten-worker Workstation load stream with
seven lookups per addition, EventPipe recorded 5,224 allocation ticks
and no lost events. ExecutionContext and its one-element logical map
accounted for 43.1% and 38.0% of ticks. Collision links accounted for
11% and entries for 7.9%. These are samples, not an allocation census.
The chain still has to flow through a synchronous loader that starts a
task. Removing that protection can deadlock a recursive load.

Tagging every ordinary read slot with a generation made more mappings
reusable. An initial run moved mixed loads from 46.6 to 41.0 ns/op but
resident hits from 15.9 to 24.0 ns/op. After eliminating a reference
cast and changing how hits were promoted, mixed loads still cost 43.1
against 45.9 and mixed puts moved from 23.7 to 24.5. Keep the typed
reference load and the original single-reference read slots.

Separate publication and retirement checks had moved a one-worker
1,024-resident TTL hit from 21.5 to 26.4 ns and TTI from 22.4 to 28.1.
A scratch version combining the checks moved TTL to 22.6 and TTI to
23.7. The implementation uses the existing deadline version. See the
final resident measurements for the cost on both runtimes.

## Large drains and timed churn

The matched [stream probes](../../../tools/LoadingCache.ScalingProbe/README.md#capacity-pressure-and-misses)
can also select a one-hour TTL, TTI, a constant weight or a synchronous
listener. These use the real clock. The following controls use capacity
65,536, 524,288 additions, statistics enabled, two processes, six warmups
and six samples per process on .NET 10 Workstation. Earlier single-writer
tests at 1,024 never filled the listener's 256-element retained list.

| Synchronous eviction storage              | 10 writers ns/put | B/put | One writer ns/put |
| ----------------------------------------- | ----------------: | ----: | ----------------: |
| Discard every large list                  |             178.9 |  91.6 |             171.3 |
| Grow pooled arrays from 16 slots          |             142.8 |  17.8 |             157.4 |
| Rent an entire journal on first use       |             134.5 |  17.8 |           1,472.1 |
| Share one cleared overflow list per cache |             133.0 |  16.8 |             177.0 |

An inline writer often dispatches a single callback. Clearing a full
journal at every such call is expensive. Retain the short-list path.
For large drains return one empty list after dispatch, even if a callback
threw or nested a second shrink. Bound retained element storage by 64 KiB.
This table predates the byte cap. The tested reference payload fits it.

Recycling a fixed entry on every eligible eviction left a young timer node
anchored by an older mapping. With one TTL writer, allocation fell from
271 to 87 B but GC pause time rose from about 24 to 50 ns/put and wall
time from 209 to 248. Descheduling and reusing the entry and timer as a
unit reached 15 B and about 201 ns. A ten-worker TTL load regressed from
227 to 301 ns. Keep timed identities permanent.

Removing the fresh entry lock, victim lock, deadline computation and the
entire wheel together in a timing control moved one-worker TTL puts from
211 to 184 ns. Removing just the first lock reached 210. The correctness
cost of the full control rules it out. Memoizing the last victim's
frequency with exact block invalidation moved size churn from 127.0 to
127.6 ns and ten-writer puts from 101.4 to 100.9. Keep direct comparison.

## An empty journal and an active worker

The Windows .NET 10 release verification for v0.6.0 observed two
maintenance requests in the removal-listener case of
`ImmediateConfigurationsDoNotCreateAWriteBackstop`. A second Windows
run on the same commit passed. The test measured an uncontended writer
as soon as the queue became empty. A worker between releasing the policy
monitor and reporting completion still owns the coordinator. Calling
`CleanUp` then requests another pass from that worker. It can win the
monitor before the next writer's nonblocking attempt.

An isolated harness used the frozen 0.6.0 core with a gate in
`AfterPolicyMaintenance`. It held the first pass after the queue reached
zero, called cleanup and released the worker during the next publication.
All 500 cleanups reported `RunningRequired`. In 25 runs the writer made
an extra request. With the worker released and the coordinator idle before
measurement, zero of 500 did. No post-put sample found queued work in
either group. The 0.7.0 test waits for that precondition. The write count,
timer check, queue, capacity and request assertions remain unchanged.

## The cost of a read below capacity

The first [self comparison](self-initial.csv) exposed a repeatable
regression in the .NET 10 statistics-off mixed case. With 20% puts,
10% invalidations and 70% lookups over half the capacity, the three
paired increases were 13.0%, 13.2% and 12.1%. The maximum absolute
candidate/candidate difference was 1.0%. The workload allocated
11.3 B/op on both versions. It never reached eviction.

Turning off recycling, waiting for a stripe's first eviction and
waiting for sketch initialization each cost 33.8–34.3 ns/op against
33.9 for the first candidate. These isolation runs used two processes,
20 warmups and 15 samples of one million operations. Reinstating the
original directory probe in a build without recycling recovered most
of the difference. On arm64 the .NET 10 Tier 1 disassembly of
`CacheEntries.TryGet` had grown from 1,484 to 2,376 bytes. It included
two inlined directory probes, one for atomic reads and one for the
other configurations. An empty slot also reached the class-test helper.

The revised implementation uses a single lookup before choosing the
read protocol, skips the type test on an empty slot, and shares the
atomic snapshot with quiet reads. The generation check still follows
the value acquire. On the same two-process screen the revision took
33.0 ns/op against 31.4 for the reference. An interface for bucket
heads and reversing the collision type test offered no advantage.
The self comparison covers every configuration again because they
all use this lookup.

## Cost on the two consumer runtimes

The [second frozen build](self-final.csv) narrowed the .NET 10
statistics-off mixed regression to 5.2–5.8%. The median paired
change on a resident hit with statistics was +8.8% wall and +9.7%
process CPU. The slowest of the three pairs exceeded 10% on both.
Statistics-on size churn improved by 12.9% in wall time and went
from 93.7 to 7.1 B/cycle.

On .NET 8 the same allocation reduction comes with higher cost.
The statistics-off size-churn wall changes were +3.2% to +6.7%.
The individual CPU changes were +2.5%, +12.3% and +13.1%, with
maximum absolute A/A drift of 2.3%. That CPU result is unresolved
against the [self-regression gate](../../v1-performance-gates.md).
Keep all three pairs. A faster run on .NET 10 cannot compensate.

Two independent diagnostics varied implementation details without
replacing these results. Both used statistics off, 16 warmups and
10 samples of 524,288 cycles in two processes per arm.

| Diagnostic                      | Wall ns/cycle | CPU ns/cycle | B/cycle |
| ------------------------------- | ------------: | -----------: | ------: |
| First, 0.6.0                    |         156.8 |        196.7 |    93.6 |
| First, candidate                |         166.4 |        211.4 |     7.1 |
| First, disable entry reuse      |         166.7 |        208.8 |    93.9 |
| Second, 0.6.0                   |         159.5 |        205.1 |    94.1 |
| Second, candidate               |         172.5 |        223.6 |     7.1 |
| Second, return to a flat sketch |         169.4 |        219.4 |     7.1 |

The extra CPU did not disappear with storage reuse disabled. Changing
the sketch layout alone recovered roughly 2%. Neither result supports
a separate .NET 8 implementation.

## Resident service readiness

Six short no-cache controls on .NET 8 and 10 had no refusals locally.
Their first warmup completions took 100.15–126.08 ms. At 2,000 requests/s
with a 256-request limit, the 257th request is due after 128 ms.
The earlier Linux refusals are consistent with this small margin.
They were not reproduced here. A validated readiness GET before every
arm took 81.71–97.16 ms. In six further controls the first scheduled
completion took 1.65–1.97 ms with zero refusals. Neither control series
counts towards the 5% service decision. The [profile](../../v1-service-profile.md)
retains the offered work, concurrency, warmup, A/A rule and thresholds.

## Shared keys at the start of the stream

A smoke run with seven reads from the same 8,192 seed keys per addition
gave Caffeine only 33–50% hits. A missing seed key stays absent for the
entire stream. A lower hit rate therefore also changes the work per
lookup. The initial driver checked each seed lookup and drained every
64 hits before measurement. Caffeine 3.3.1's bounded ring has 16 slots.
The checks did not establish that the policy received those accesses.

In a separate one-writer Java control, fill 65,536 entries and touch
the oldest eighth twice. During 262,144 loads and seven reads per load,
stop and drain at 64, 256, 1,024 and successive checkpoints from 4,096
through 262,144, doubling each time. Count surviving seed mappings with
`policy().getIfPresentQuietly`. Three trials, no throughput claims.

| Pre-measurement drain interval | Default executor, final survivors | Direct executor |
| ------------------------------ | --------------------------------: | --------------: |
| 64 hits                        |                       3,486–4,419 |           8,192 |
| 16 hits                        |                             8,192 |           8,192 |

Even 16 priming passes at interval 64 left 3,729–4,163 survivors with the
default executor. Use the shorter drain interval on both sides. The timed
comparison has no diagnostic checkpoints or extra drains.

## The memory cost of a journal-sized spare list

The first reuse budget matched the write journal even when its 256-slot
minimum exceeded the cache limit. With [Footprint](controls/README.md),
one writer, statistics and a synchronous listener, the second local build
held 61,007 managed bytes per full cache at limit 16 and 84,197 at 64.
The corresponding 0.6.0 values were 42,418 and 56,124. These include the
empty cache. Three fresh processes per case.

Cap empty storage per stripe at the smaller of the journal length and
the initial mapping limit divided by 128, rounded down. The total across
16 stripes cannot exceed one eighth of that limit. Caches below 128
keep permanent identities. In a two-process screen with limit 64 this
increased allocation on serial fresh puts from about 4 to 116 B/put,
with little effect on wall time. At 1,024 with ten writers it increased
allocation from about 14 to 21 B/put. See [retention data](footprint.csv)
for the full comparison on the selected build.

Full-cache managed bytes, including the empty cache, after forced
collections. Each cell is the median of three processes. See the
[driver](controls/Footprint.cs) for cache copies and write counts.

| Limit  | Writers |      0.6.0 | Bounded spares | Increment per mapping above empty, bytes |
| ------ | ------: | ---------: | -------------: | ---------------------------------------: |
| 16     |       1 |     42,408 |         42,752 |                                267 → 268 |
| 64     |       1 |     56,118 |         56,457 |                                281 → 281 |
| 1,024  |       1 |    330,868 |        347,246 |                                286 → 302 |
| 1,024  |      10 |    337,064 |        362,224 |                                292 → 316 |
| 65,536 |       1 | 17,189,680 |     17,408,108 |                                262 → 265 |
| 65,536 |      10 | 17,225,632 |     17,673,688 |                                262 → 269 |

Ten writers at 65,536 left 72,690 → 187,558 bytes per cleared cache.
An independent traversal of the cache's instance fields, collection
storage and arrays after `Clear` found no reachable probe keys. Both
versions retained cleared journal arrays. The candidate also retained
a 2,048-slot synchronous notification array with no live payloads.
That accounts for 64 KiB of storage. The remaining process-wide heap
difference has no precise attribution. Dropping the cache and forcing
collection brought both measurements to within 1 KiB of the baseline.

## Timer storage at capacity

The small-cache timer result left open the cost of promotion under a
larger working set. At 65,536 entries a separate control lent detached
timer nodes to the same key stripe after a capacity eviction. The
stripe retained at most 128, with payloads cleared and mapping
identities kept separate. Two processes per arm, six warmups, six
samples, 1,048,576 additions, .NET 10 Workstation GC.

| Workload | Workers |    Wall ns/op |          B/op | Pause ns/op |
| -------- | ------: | ------------: | ------------: | ----------: |
| TTL put  |       1 | 242.8 → 240.0 | 269.7 → 197.8 | 33.3 → 38.9 |
| TTI put  |      10 | 201.6 → 211.0 | 269.7 → 254.6 | 52.4 → 62.6 |
| TTL load |      10 | 278.1 → 294.9 | 342.3 → 328.0 | 68.7 → 76.7 |

Disabling future deadlines entirely yielded 202.1, 168.4 and 245.6
ns/op respectively. That diagnostic violates expiry. The useful
change for timed entries remains reuse on a live renewal.

## CPU, occupancy and policy coverage

The [instrumented comparison](controls/README.md#cpu-occupancy-and-policy-coverage)
uses 524,288 fresh keys, capacity 65,536, statistics enabled, and
includes cleanup. The first worker samples count every 1,024
additions in its own range. Mean count is the median of the three
process medians of per-round sample means. Peak is the largest sample
in any timed round. A sample can miss an excursion. Process CPU
includes background threads. See [all 36 processes](replay.csv).

| Workload       | Workers | Engine          | Wall ns/op | CPU ns/op | Mean count |   Peak | Read coverage |
| -------------- | ------: | --------------- | ---------: | --------: | ---------: | -----: | ------------: |
| Load           |       1 | 0.7 Workstation |     234.22 |    243.22 |     65,536 | 65,536 |             – |
| Load           |       1 | 0.7 Server      |     202.71 |    204.06 |     65,536 | 65,536 |             – |
| Load           |       1 | Caffeine        |     120.04 |    238.65 |     67,060 | 69,298 |             – |
| Load           |       1 | Caffeine direct |     215.47 |    238.65 |     65,536 | 65,536 |             – |
| Put + 7 shared |       1 | 0.7 Workstation |      84.92 |     85.62 |     65,536 | 65,536 |          100% |
| Put + 7 shared |       1 | 0.7 Server      |      84.58 |     85.08 |     65,536 | 65,536 |          100% |
| Put + 7 shared |       1 | Caffeine        |      45.06 |    106.74 |     65,571 | 66,191 |         6.71% |
| Put + 7 shared |       1 | Caffeine direct |      73.78 |     74.74 |     65,536 | 65,536 |          100% |
| Put + 7 shared |      10 | 0.7 Workstation |      36.60 |    124.76 |     66,178 | 67,465 |        10.36% |
| Put + 7 shared |      10 | 0.7 Server      |      32.77 |    111.72 |     66,314 | 67,480 |         8.51% |
| Put + 7 shared |      10 | Caffeine        |      22.55 |     87.46 |     66,480 | 69,597 |         2.96% |
| Put + 7 shared |      10 | Caffeine direct |      25.79 |     77.74 |     66,244 | 69,184 |         7.93% |

Every measured shared round hit on all 3,670,016 reads. Coverage on
the bounded-spare build is inferred from hits less dropped offers.
All shared lookups target permanent, already admitted keys, and the
final cleanup drains the accepted events. The JVM audit reads the
buffer's consumed counter and checks that its write counter agrees.
Coverage measures the fraction of hits reaching the policy. It
cannot establish hit rate on another workload.

The default JVM executor can overlap maintenance with a lone writer.
The elapsed lead here accompanies comparable or higher CPU cost.
Ten writers still show a material CPU and wall deficit on .NET.

Another control held the hit stream constant and removed parts of
protected access processing, one at a time. Server GC, two processes,
six warmups and six samples of 524,288 additions each. All shared reads
hit even when policy work was deliberately omitted.

| Protected read experiment | One worker, ns/op | Ten workers, ns/op |
| ------------------------- | ----------------: | -----------------: |
| Bounded-spare build       |              87.4 |               32.7 |
| Omit the LRU move         |              73.6 |               28.5 |
| Omit the sketch increment |              81.2 |               31.8 |
| Omit all consumer effects |              67.3 |               25.3 |
| Bypass even the offer     |              33.3 |               20.0 |

This motivated testing whether several reads can share a policy
event without discarding their frequency.

## Repeated access to established keys

An index of 8,192 slots selected by hash looked promising with the
contiguous hot keys of the shared stream. To check dependence on the
key layout, keep the requests and insertions in the same order and
scramble **only** the hashes of the negative prefill keys. For unsigned
32-bit `x`, XOR with the high bits shifted right by 16, multiply by
`0x7feb352d`, XOR with the high bits shifted right by 15, multiply by
`0x846ca68b` and XOR with the high bits shifted right by 16. Products
wrap. At a limit of 65,536, Server GC, one writer and seven reads per put,
the direct index went from 83.9 → 41.1 ns/op on the original keys to
101.8 → 82.2 ns/op on the scrambled keys.

A FIFO removed that dependence. Giving each mapping a separate slot
field cost about eight more bytes per insertion after alignment. Using
the existing observation stamp instead kept the additional space to
one lazy reference array per eligible cache. With scrambled keys and
Server GC this moved 102.2 → 59.8 ns/op, at 15.5 B/op in both arms.
With the original keys and Workstation GC, one load and seven shared
reads moved 93.4 → 57.4 ns/op. Puts alone moved 127.8 → 129.8 and
ten-worker loads with seven recent reads moved 42.7 → 42.2. These
screens used two processes with six warmups and six measurements of
524,288 additions each.

A FIFO that advances only on another promotion can leave earlier
observations pending for the entire next scan. The selected prototype
settles one slot every four admissions as well as on overflow.
Workstation GC, one worker, two processes, at least four warmups
and 1.5 seconds of warmup, five samples of 1,048,576 requests.
Cells show foreground ns/request and hit percentage.

| Trace at 65,536    | Bounded spares | Prototype with FIFO |
| ------------------ | -------------: | ------------------: |
| Zipf               |  70.4 / 89.67% |       53.8 / 89.78% |
| Hot set plus scan  |  85.0 / 65.01% |       85.9 / 65.03% |
| Bursts             | 176.9 / 34.61% |      162.9 / 34.63% |
| Switching hot sets | 178.8 / 35.86% |      182.0 / 36.08% |
| Promotion          |  94.4 / 68.20% |       93.6 / 68.23% |

These screens selected an approach for the
[implementation](../../adr/0021-admission-and-entry-lifetime.md#repeated-reads-of-established-keys).
The integrated version also handles identity retention, journal handoff,
administrative drains, retirement and old generations. Only a policy
owner can assign or release a slot. The normal saturated and contended
offer path remains available.

### Check the count inside the policy

The [instrumented policy](controls/README.md#actual-observation-counts)
counts both updates and hits on live nodes. All 28 rounds including
warmups satisfied `applied + dropped = hits` after cleanup. Every one
of the 3,670,016 lookups per round hit. Backlog was zero at the end
of every round. These are [counts](coverage.csv) from a separate
diagnostic build, with medians over the five measured rounds.

| GC          | Workers | Applied hits | Policy updates |   Dropped |
| ----------- | ------: | -----------: | -------------: | --------: |
| Workstation |       1 |    3,670,016 |        431,242 |         0 |
| Server      |       1 |    3,670,016 |        431,242 |         0 |
| Workstation |      10 |      704,881 |        704,881 | 2,965,135 |
| Server      |      10 |      315,134 |        315,094 | 3,354,882 |

One writer applies 8.51 hits per policy call with both collectors.
The ten-worker case quickly switches to journals and the existing lossy
read buffers. The large drop count there affects future policy decisions.
It does not suppress lookup statistics or change the returned values.

## Ten readers with statistics

Widening the hit and drop arrays from 16 stripes to 64 appeared to
improve a 1,024-resident cycle from 3.8–4.0 to 2.5–2.7 ns/lookup.
Enabling reader diagnostics reversed the result. The ten thread IDs
mapped to ten distinct statistics stripes on both configurations.
The rings reported full on more than 99% of offers. A separate
experiment giving one writer exclusive use of each counter and
charging collisions to a fallback counter did not show a reliable win.

To check layout sensitivity, allocate a byte array just before the
cache, keep it alive, and read the low address bits of the two
counter arrays **after** timing. Vary the byte array length from 0
to 120 in 8-byte steps in shuffled order. Reverse the order of the
two builds at each step. Each point is a fresh process, six warmups
and six measured 230 ms intervals with reader diagnostics on.
All lookups hit, the hit deltas matched and all ten readers still
used distinct stripes.

| Stripes | Minimum | Median | Maximum |  Full offers |
| ------- | ------: | -----: | ------: | -----------: |
| 16      |    2.29 |   2.71 |    4.35 | 99.77–99.90% |
| 64      |    2.35 |   2.51 |    8.51 | 99.62–99.92% |

Values are ns/lookup across all ten readers. Even processes with the
same two low address offsets disagreed. This control leaves the cause
of the spread unresolved. Keep the current stripe count. The primary
hit table uses uninstrumented processes.

## Waiting for journal capacity

At capacity 65,536, ten writers insert 1,048,576 fresh keys and read
seven times from the same 8,192 established keys per insertion. The
profile used the turnover sources, six warmups and six measured rounds
of the put stream. EventPipe recorded 5,228 waits totalling 14,835 ms
on Workstation GC and 5,435 totalling 14,204 ms on Server, zero events
lost. The measured intervals include concurrent waits. Neither total
is elapsed time.

| Share of wait time                   | Workstation | Server |
| ------------------------------------ | ----------: | -----: |
| Full journal, `EnterUnderPressure`   |       80.6% |  80.8% |
| Maintenance coordinator, `RunPasses` |        9.7% |   9.1% |
| Timer callback, `FireNextTimers`     |        9.5% |   9.1% |

The [second instrument](controls/README.md#journal-pressure) records
the first completed capture scan after a writer finds its journal full.
Publishing a cut grants space before replay. The writer will still
block on the policy gate. A scan can already be in progress at the first
timestamp. Another producer can take the new space before this writer
returns. These [intervals](pressure.csv) locate overlapping work and
give no estimate of recoverable CPU time.

| Shared put  | Room on entry to gate | Waits crossing multiple scans | Wait time after first scan |
| ----------- | --------------------: | ----------------------------: | -------------------------: |
| Workstation |                 83.8% |                         79.3% |                      98.9% |
| Server      |                 84.4% |                         83.6% |                      98.5% |

One control designated a blocked writer to acquire the gate. The others
could wake after the next capture, recheck space and publish while the
owner replayed the batch. Another gave blocked writers priority over
opportunistic drains. With ten writers on Server GC, 524,288 fresh
puts per round, two processes, six warmups and six timed rounds,
the current owner took 89.0 ns/put, early wakeup 181.1 and priority
130.8. Shared puts took 30.5, 38.2 and 31.2 ns/op respectively.
Rousing multiple writers has a real cost. An independent
[CPU and occupancy audit](pressure-audit.csv) found 319 → 933 ns
of process CPU per fresh put with early wakeup. Priority cost 315 ns
and still took longer to finish. Keep the gate.

### Work already done by writers

On Workstation GC a shared put spent about 74 ns in the initial
read replay and another 43 in coordinator cleanup per journaled
change, alongside 99 in write replay and 46 retiring victims.
For seven **recent** reads those read-related phases cost 6.5 and
0.2 ns. The counters include bookkeeping within each interval.

Another control let the existing read backstop defer a second
coordinator pass after a writer batch had already replayed reads.
The audit used three processes per build, eight warmups and seven
timed rounds each. Values include cleanup. Coverage estimates the
fraction of hits reaching the policy. Every lookup hit in both arms.

| Ten workers     | GC          |    Wall ns/op |       CPU ns/op |      Coverage |
| --------------- | ----------- | ------------: | --------------: | ------------: |
| Put + 7 shared  | Workstation | 35.05 → 32.89 | 120.16 → 124.21 | 12.12 → 4.78% |
| Put + 7 shared  | Server      | 28.97 → 25.79 |  102.31 → 99.69 | 10.86 → 4.59% |
| Load + 7 shared | Workstation | 50.10 → 45.84 | 167.74 → 179.09 | 16.61 → 5.29% |
| Load + 7 shared | Server      | 36.50 → 34.63 | 142.74 → 151.77 | 17.53 → 5.43% |

The shorter wall times came with fewer observations, higher average
occupancy and increased CPU in three of four cells. Doubling the
per-pass read budget in a separate Server screen still left coverage
at 5.05% on puts and 5.74% on loads. Neither change was retained.

## Returning to one writer

The first contended publication can permanently move a stripe to
its journal. Preallocating one of sixteen journals before a single
writer's shared put stream on Server GC raised the cost from 44.5 to
56.6 ns/op. Continuing the protected FIFO across journal boundaries
did little here. With ten publishers, keeping that FIFO active
increased shared loads from 38.1 to 40.1 ns/op.

The [concurrent prefill](controls/README.md#journal-pressure) uses a
real burst before timing one writer. The control tried to reinstate
inline ownership after observing both read traffic and zero backlog.
It took each stripe without blocking and rechecked emptiness before
switching it, retaining its buffer. Two processes, 524,288 additions,
six warmups and six samples each, limit 65,536.

| Traffic                             | Workstation ns/op | Server ns/op |
| ----------------------------------- | ----------------: | -----------: |
| One put + 7 shared after the burst  |       62.1 → 56.2 |  59.2 → 48.4 |
| One load + 7 shared after the burst |       81.9 → 64.3 |  76.4 → 62.2 |
| Ten writers, fresh puts             |      99.8 → 114.8 | 92.5 → 100.4 |

On `promote` the two Workstation processes took 102 and 132 ns/request
before the change and 139 and 143 afterwards. Hit rate rose by about
0.6 points. Keep the original one-way transition. The cost of a prior
burst remains a limitation when returning to a single writer.

## Retaining an identity after its first hit

The turnover controller saved misses on [switch](policy.md) but also
increased the number of mappings with an observed window hit. An
ordinary read offer permanently retains the identity. In a diagnostic
build, let the first offer hold a temporary claim until consumption
and make it permanent on a second observation. On two processes
this moved switch from 26.42 and 26.25 B/request to 15.52 and 15.61
with about 50.7% hits. Time moved from 175.7 and 171.7 to 160.2 and
163.9 ns/request. On three processes the median for ten readers at
65,536 residents rose from 1.97 to 2.11 ns/hit. The hit cost is small
and sensitive to layout. The extra protocol would have to protect
every ordinary offer, dropped offer and administrative drain. Keep
permanent retention and disclose the allocation cost.
