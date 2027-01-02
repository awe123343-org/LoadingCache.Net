# Single-writer costs and deadline changes

This pass started from [GuardF](comparison.md), on the same M1 Pro.
It keeps .NET 10 Server GC primary. Ref is v0.9.2. The intermediate
build called Spring changed fixed expiration, the amount of work
done when a journal drains, sharing of journal slots and the treatment
of repeat hits with substantial unused capacity. [Expiry waves and
writer queues](expiration.md) include its regressions.

## Traffic with actual expirations

Replay the [weighted TTL traces](../runtime-0.9.2/method.md) with the
same input digests. See the [64 process records](expiration-traffic.csv).
The table gives medians of process medians in ns/op. Each of four
orders rotated the engine that started first. The hit ratio on one
worker was 85.26% on Zipf and 87.51% on the phase change.

| Traffic | Ref | GuardF | Spring | Caffeine |
| --- | ---: | ---: | ---: | ---: |
| Zipf, one worker | 89.4 | 88.2 | 72.3 | 36.5 |
| Phase, one worker | 87.2 | 83.7 | 74.1 | 37.1 |
| Zipf, ten workers | 54.1 | 54.3 | 47.0 | 38.8 |
| Phase, ten workers | 50.3 | 47.2 | 49.0 | 32.2 |

Under continuous expiry a large share of the entries can be gone
before capacity matters. Sending every repeat hit to maintenance
then competes with the work of replacing expired keys. Spring
reduces repeat feedback when both weight and count have substantial
room. It keeps the first observation and probation hits eligible
for the normal read transport. A wider cut caused large losses on
the transition to a smaller working set.

### Single-writer publication

[Fresh writes](expiration-streams.csv) use 65,536 residents, a long
TTL and fresh keys. They include cleanup. The four-process comparison
retains nine measured windows after eight .NET or twenty Java warmups.
The file uses `p` for put and `g` for a synchronous load. After the
worker count, `c` denotes weight and TTL, `w` weight and `x` size.
The final `0` denotes no reads. `r` and `s` include seven recent or
shared reads.

| Weight and TTL | Ref | GuardF | Spring | Caffeine |
| --- | ---: | ---: | ---: | ---: |
| Put, one worker | 162.5 | 160.8 | 167.2 | 127.2 |
| Load, one worker | 249.3 | 241.2 | 248.1 | 139.6 |
| Put, ten workers | 123.2 | 120.7 | 121.6 | 142.3 |
| Load, ten workers | 132.8 | 136.5 | 139.1 | 154.7 |
| Shared reads with put, ten workers | 32.2 | 32.6 | 32.1 | 54.6 |
| Recent reads with load, ten workers | 35.4 | 35.2 | 35.1 | 65.2 |

Cold streams already reuse most entry storage under Server GC.
Spring allocates about 2 B per weighted TTL put and 74 B per load.
A two-process control restricted to one worker lowered the cost of
a weighted TTL load from 240 ns to 234 ns by claiming the victim's
generation before locking it. Assuming exclusive access to all the
owners brought it to 214 ns. Those assumptions cannot be made for a
real loader. Even removing that synchronization would leave most of
the observed gap.

The [logical load scope and duration samples](../runtime-0.9.2/controls.md#what-a-synchronous-miss-has-to-pay-for)
accounted for about 70 ns together in a previous control. They preserve
recursive-load detection across tasks and load statistics. Previously,
[pushing this stream onto the pool](../runtime-0.9.2/controls.md#can-the-pool-absorb-a-single-writers-cold-stream)
nearly doubled process CPU. Keep the user callback outside all locks,
the check for a waiter that promoted a private load and the existing
handover when keys actually contend. A fast uncontended case still
needs to handle concurrent invalidation, replacement, shutdown and
disposal at any instruction.

## Variable expiry

Use the same [C#](../weighted-0.9/ResidentExpiry.cs) and
[Java](../weighted-0.9/ResidentExpiry.java) resident probes as
0.9.2. Each process makes 17 sweeps of 1,048,576 operations, retaining
nine windows. Each window visits all 65,536 keys 16 times. There
were no early deadlines in [64 processes](renew-resident.csv).

| Operation | Ref | GuardF | Spring | Caffeine |
| --- | ---: | ---: | ---: | ---: |
| Read and alternate 20 s / 10 s, system clock | 94.86 | 96.24 | 95.81 | 35.83 |
| Put and alternate 20 s / 10 s, system clock | 97.99 | 98.94 | 97.56 | 60.31 |
| Put and renew 10 s, system clock | 104.06 | 99.94 | 99.23 | 41.70 |
| Read with a two-second step per sweep | 59.38 | 56.98 | 57.24 | 32.87 |

A put here also replaces a value. For duration-only edits see the
[separate controls](../runtime-0.9.2/README.md). The
[fresh variable streams](variable-streams.csv) use the short form
with six warmups and seven measured windows per process, three .NET
processes per build. They do not measure updates of a resident value.

### Where the time goes

[Isolated controls](renew-layers.csv) use the same system-clock
read workload, three processes each. They add back one responsibility
at a time. These controls can skip publication or synchronization.
They are unsafe outside this experiment. The validity check in the
partial controls only bounds the lifetime by the start of the run.
The unmodified probe above checks the last sweep.

| Work retained | ns/op | Process CPU ns/op |
| --- | ---: | ---: |
| Lookup and hit statistics | 12.06 | 12.32 |
| Read snapshot and check the old deadline | 27.01 | 27.31 |
| Invoke the callback and require a positive duration | 26.50 | 26.81 |
| Sample the clock after the callback | 37.52 | 37.99 |
| Publish the duration and version | 39.41 | 41.10 |
| Revalidate identity, coverage and expiry | 51.73 | 52.43 |
| Also take the entry lock | 65.92 | 67.73 |
| Also record policy feedback, Spring | 96.21 | 282.92 |

The callback in this benchmark costs little by itself. The protocol
around it matters. A callback can change its own key or run beyond
the old deadline. The [nine-second example](../runtime-0.9.2/controls.md#timing-a-read-renewal)
shows why the second time sample and version check stay in place.
With the same caller, processing feedback in other threads is a
large part of the CPU cost.

[Read buffer controls](renew-buffers.csv) give the first four
rings eight times the space and allow half as many rings in total.
At 64 default stripes the worst-case slot count goes from 4,096 to
3,840. Three processes put the live-clock cost at 86.25 ns and
181 CPU ns against 97.51 and 293 on Spring. About 401,000 of
1,048,576 observations were dropped in both arms. Similar totals
alone do not establish equal admission quality. In particular, changing
when a ring fills can bias the observations towards a different part
of a repeated sweep.

### Changing the reader's role

[Single-reader controls](renew-direct.csv) switch to direct access
recording after the same reader fills a stripe. They only try the
policy monitor, fall back on contention, and stop at the first
subsequent write. The first observation still counts. A local
xorshift sampler handles later observations, independent of the key.
The fraction in the name ScoreThird is **three eighths**. Two
identical controls with asynchronous recording bracket the experiment.

| Repeat fraction | Elapsed ns | CPU ns |
| --- | ---: | ---: |
| Spring / repeat | 98.81 / 95.27 | 295.10 / 285.87 |
| 3/8 | 84.33 | 85.91 |
| 4/8 | 87.99 | 89.16 |
| 5/8 | 93.12 | 94.84 |
| 6/8 | 88.44 | 91.35 |

The dropped-offer counter excludes observations discarded before
an offer. Fewer full rings do not mean that more evidence survived.
On [held-out training lengths](renew-direct-shapes.csv), ScoreHalf
used four eighths. Run [TrainingLengths](TrainingLengths.cs) with
65,536 keys, variable durations, two seeds per process, two fresh
processes, starting seeds 51,851 and 783,688, and 4, 8, 12, 16, 20
and 32 training passes. Keep all three traces at every length.

With 32 passes, uniform misses rose from 12.53% and 12.53% on the
two controls to 13.24%. With 20 passes, misses on a broad return
rose from 33.78% and 33.81% to 37.37%. Results for a permanent
change depended strongly on the training length even on identical
assemblies. Keep this as a CPU control. Do not lower caller latency
by dropping training evidence.
