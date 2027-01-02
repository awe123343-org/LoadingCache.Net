# Which operations can use a private publication?

An execution strategy needs to answer three different questions.
Can the installer prove the key is absent? Can the owner still
publish the value that came back? Which other threads can retain the
entry after that? Selecting one mode for all three lets a new caller
invalidate the first decision while the loader runs.

These are follow-up experiments to the [factory, whole-cache lease
and stripe comparisons](architecture.md). Use the same M1 Pro,
.NET 10.0.16 Server GC, a full 65,536-entry cache and fresh keys.
All times below are ns/op, including cleanup. The unit of replication
is a fresh process. Discard six warmups and take the median across
seven rounds of 524,288 insertions in each process.

## A variable duration on a fresh key

The [variable stream](candidate.md#fresh-variable-deadlines) exposed
a cost of pooling. The unmodified candidate checks whether a timer
is retired, clears both payload references and recycles an eligible
entry in its original stripe. Capturing a timed identity on the
read path permanently removes that entry from the pool.
`NoTimerLocalQ` always allocates on a fresh variable key.
`TimerLocalQ` keeps the pool and uses the same inline stripe check
as fixed expiry when there is no scheduler, custom clock, automatic
refresh or listener. The [36 process records](variable-entry-cost.csv)
give these medians over three processes per cell. Each entry is
elapsed / allocated B per operation.

| Workers, operation | Strand | No pool | Inline eligible |
| --- | ---: | ---: | ---: |
| 1 load | 261.68 / 75.05 | 253.97 / 232.00 | 245.58 / 74.81 |
| 1 put | 203.47 / 2.60 | 213.77 / 160.00 | 187.80 / 2.52 |
| 10 load | 135.94 / 231.87 | 127.97 / 232.07 | 133.49 / 231.84 |
| 10 put | 133.15 / 159.22 | 134.19 / 160.07 | 133.02 / 158.56 |

A create callback for `Put` sees the proposed value. On return
the stripe owner can commit it only in the original epoch with
the hash still absent. A collision goes through the full key check.
If a concurrent write installed a value, the duration must come
from the update callback. A sync load already has a pending identity.
Its exact duration must follow that identity through a local
commit, a shared promise or loss of membership. In particular a
zero-duration result can go to the owner and its waiters without
becoming a hit on the next lookup.

## Keep the wheel slot when the deadline permits

A full cache usually removes one timer for each new timer. Removing
a timer can require moving the final link into the hole, updating
both adjacent links and repairing a suspended visit. Another link is
then appended. Neither the outgoing nor the incoming mapping needs
the resulting order inside a future, idle bucket. Assigning the
occupied slot directly also keeps the pages dense.

[Four rotated processes per cell](variable-timer-transfer.csv) use
the [same variable stream](variable-stream.diff) with a common long
duration. `LocalBeginQ` uses the existing factory flag for private
start, private completion and absent-key put. `WheelPassQ` adds the
in-place exchange under the policy gate and the incoming entry's
monitor. `WheelFreeQ` omits that monitor in isolation. Its results
are diagnostic only. Numbers are median elapsed / process CPU in ns/op.

| Workers, operation | Strand | LocalBeginQ | WheelPassQ | WheelFreeQ |
| --- | ---: | ---: | ---: | ---: |
| 1 load | 257.52 / 260.68 | 238.00 / 241.01 | 217.86 / 220.57 | 221.08 / 223.97 |
| 1 put | 202.40 / 204.64 | 186.74 / 188.62 | 170.53 / 173.31 | 167.53 / 170.79 |
| 10 load | 152.83 / 483.30 | 163.80 / 482.03 | 156.97 / 448.71 | 166.49 / 501.54 |
| 10 put | 143.18 / 354.99 | 145.44 / 373.86 | 143.31 / 372.26 | 146.30 / 360.52 |

The two changes together save 15% of single-writer elapsed time
and process CPU with approximately the same allocation. Retain the
monitor. Median concurrent load time grew by 2.7% in this comparison.
The transfer is restricted to immediate one-for-one exchanges.
Buffered replay still retires groups by stripe. A previous timer must
belong to this wheel, and the new timer must be unscheduled. The
new deadline must be in the future and resolve to the exact same
bucket. Queued and partly visited buckets keep their frontier.
The old timer becomes retired before the new occupant takes the slot.

Two deletion controls on the local publication prototype changed
only the check under test. Dropping the create epoch check failed
`VariableCreateRechecksBothEpochAndMappingAfterTheCallback` with
a reentrant clear. Replacing a loader's result duration with infinity
failed `AVariableCreateCanGainAWaiterOrLoseItsEpoch` even with no
waiter. All 17 cases, including admission cases, passed with both
guards present.

## Synchronous eviction callbacks

A listener changes the required delivery order. It can still use
a private start because installing a pending mapping does not evict.
The installer can publish privately if the promise remains private and
the calling thread has a delivery scope. The key owner releases the key,
does any policy work, then closes the scope before returning. A waiter,
loss of ownership or async delivery retains the coordinated protocol.

[Three processes per cell](publication-listener.csv), elapsed / CPU
ns per operation. `CallStartQ` only specializes the start. `CallResumeQ`
also permits completion and put within the existing listener scope.
`CallOneQ` retires a single victim directly. `CallInlineQ` additionally
stores the first notification inside the scope.

| Workers, operation | Strand | Start | Resume | One | Inline |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1 listener load | 272.6 / 275.2 | 245.4 / 246.9 | 234.3 / 235.7 | 230.9 / 232.4 | 221.3 / 222.9 |
| 1 listener put | 162.0 / 163.4 | — | 159.3 / 161.1 | 153.0 / 155.4 | 146.9 / 149.1 |
| 10 listener load | 125.3 / 515.5 | — | 125.1 / 502.7 | 130.6 / 539.2 | 131.4 / 555.5 |
| 1 weighted TTL load | 202.6 / 205.3 | — | 204.2 / 205.8 | 213.7 / 214.5 | 208.3 / 209.0 |

Keep the delivery implementation. The two additional changes raised
ten-worker elapsed time and CPU while widening the code used for
nested and dual-listener delivery.

## How much does the surrounding request matter?

Apply [the scope probe](flowing-context.diff) to the .NET part of
[the stream probe](variable-stream.diff). `AMBIENT95` installs that
many additional `AsyncLocal<object>` slots on the worker before it
signals readiness. Every worker checks the captured values after the
stream. [54 processes](flowing-context.csv) use the same weighted TTL
profile and a single writer. Times are ns/op and allocation is B/op.

| Extra slots | 0.9.2 load | Strand load | Load B | Scope omitted, ns / B | Strand put |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 0 | 242.85 | 206.72 | 73.25 | 184.17 / 1.26 | 141.72 |
| 1 | 240.41 | 215.78 | 89.22 | 176.54 / 1.25 | 144.01 |
| 4 | 260.11 | 235.20 | 169.37 | 173.19 / 1.33 | 145.12 |
| 16 | 453.76 | 440.63 | 649.12 | 174.66 / 1.15 | 148.75 |

At zero additional slots the clock-only omission (`FlatTimeQ`) took
203.13 ns. Omitting both (`PlainFlatQ`) took 170.29 ns. The size of
each timing delta depends on the other change and the build. At 16
slots, process CPU on Strand was 534.42 ns/load. These are controlled
costs, with no estimate of how many slots any service actually uses.

A worker can queue a child task with the logical parent while remaining
the only writer. A thread ID cannot identify that dependency. A mutable
marker reused by a later loader would change what an already captured
context observes. Both failure modes apply even to a loader that
returns synchronously. Keep the flowing identity and the measurement
of real time on the inline route.

## Different deadlines during a writer burst

The [transition records](publication-transitions.csv) use the
[variable variant](variable-cycles.diff) of
[OwnershipCycles](OwnershipCycles.cs). Use the same warmups,
rounds, boundaries and operations as the [weighted TTL
test](handover.md#weighted-ttl). Replace `weight-ttl` with
`weight-var` and rotate four builds over three processes per cell.
A key hash chooses one of an hour, fifteen minutes or no deadline.
After cleanup verify the identity and remaining lifetime of every
surviving key. Values below are elapsed ns/op and exclude per-call
instrumentation. Columns follow the same cache through the transition.

| Operation and build | 1 writer | 10 writers | First 8,192 back at 1 | Next 253,952 |
| --- | ---: | ---: | ---: | ---: |
| Load, 0.9.2 | 296.8 | 182.8 | 272.1 | 286.9 |
| Load, Strand | 273.3 | 171.4 | 287.0 | 294.8 |
| Load, LocalBeginQ | 258.9 | 160.7 | 268.2 | 276.6 |
| Load, WheelPassQ | 244.5 | 163.1 | 255.8 | 256.8 |
| Put, 0.9.2 | 244.1 | 151.1 | 224.5 | 241.0 |
| Put, Strand | 206.9 | 145.4 | 215.2 | 220.0 |
| Put, LocalBeginQ | 194.9 | 152.5 | 200.7 | 203.8 |
| Put, WheelPassQ | 185.5 | 148.1 | 194.4 | 195.5 |
| Load plus seven reads, 0.9.2 | 103.1 | 43.5 | 101.7 | 106.4 |
| Load plus seven reads, WheelPassQ | 97.0 | 38.0 | 99.4 | 100.1 |

Concurrent put CPU increased from 297.5 to 371.2 ns/op. On the
separately instrumented load stream the ten-writer p99.9 fell from
3.15 to 2.44 µs and p99.99 from 3.22 to 3.04 ms. The p99.999
increased from 7.05 to 10.70 ms. A 262,144-call window offers very
few observations there. The first 8,192 calls after the burst cannot
even separate p99.99 from the maximum.

The integrated variant uses the same entry lock for handoff and
ordinary indexing when a slot cannot transfer. Two fault controls
reproduced incorrect behavior on the wheel. Omitting the visit guard
failed `AQueuedOrResumingBucketKeepsItsOriginalFrontier`. Reusing
the old deadline failed
`AReplacementTakesOnlyItsOwnFutureBucketAndDeadline`.
Dropping the synchronous delivery scope from either fresh load or
put failed `FreshPublicationDeliversItsOwnEvictionAfterKeyRelease`.
The test also exercises a second publication made by another thread
before the first listener returns.

## A request with a flowing context

Apply [service-context.diff](service-context.diff) on top of
[variable-stream.diff](variable-stream.diff) in a separate copy.
Run the single-worker weighted TTL stream with `HOST95` set to
`none`, `slim` or `traced`. The latter two start Kestrel on
loopback with `WebApplication.CreateSlimBuilder` and no logging
providers. One real request runs the stream. The traced arm also
installs an ASP.NET Core activity listener and the HTTP context
accessor. The driver checks identity on the stream worker before
and after each window. It observes the hosting request activity and
the same HTTP context in all traced windows. The slim run had no
current activity.

[45 processes](service-context.csv), median ns/op. The request starts
before the first warmup. These numbers exclude HTTP round-trip
time. Each operation here is a synchronous miss or an explicit put,
unlike the service workload with an async backend.

| Method | No host | Slim | Traced |
| --- | ---: | ---: | ---: |
| Load, 0.9.2 | 238.16 | 248.10 | 259.85 |
| Load, Strand | 219.73 | 218.92 | 229.61 |
| Load, JointListenerQ | 221.05 | 222.96 | 237.41 |
| Load, Strand without flowing recursion guard | 181.41 | 179.65 | 183.10 |
| Put, Strand | 147.29 | 145.84 | 145.58 |

JointListenerQ combines local publication, the wheel exchange, the
listener scope and weighted admission. Its load allocation rose from
73.42 B in slim to 105.18 B in traced. Both retained the caller's
context. The timer-only and scope-only omissions are diagnostic
controls. A production caller with tracing, logging scopes and tenant
state can have a different cost from either of these two hosts.
