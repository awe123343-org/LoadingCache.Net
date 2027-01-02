# When a request already has a logical call chain

A synchronous loader can queue work on another thread. That child
can itself change a tenant field, await, and ask for the original
key. An independent waiter for the same pending key must be able
to join. A ready hit remains legal even in the loader's context.
The boundary is the [logical call chain](../../semantics.md#loading-cancellation-and-reentrancy).
It includes the cache instance and comparer-equal keys. The chain
must still be accurate when a child runs after a different load has
started.

## What a request really carries

The [earlier 54 processes](publication.md#how-much-does-the-surrounding-request-matter)
injected extra slots on Strand. Here we separately [calibrated the
cost](peak-context-size.csv) in 20 Kestrel processes and 80 actual
loopback requests on .NET 10.0.16 and 8.0.34 Server GC, Apple M1 Pro.
The slot counts below describe the local hosts. No deployed service
was inspected.

[ScopeHost](ScopeHost.cs) starts a calibration thread with caller
flow suppressed so it gets a clean context.
In each state with 0 through 23 slots, add a fresh `AsyncLocal<object>`
with a preallocated value, measure caller allocation, restore the
original context, then install one more slot. Repeat the same single
write inside each handler. The calibration has unique sizes through
16 occupied slots here. Above that point several counts share a size.
Use the unambiguous count **before** injecting any test fields and
then add their known count. Check the resulting allocation against
calibration. This requires no reflection and reads no unrelated values.

| Host at lookup | Slots already set | Extra bytes to enter |
| --- | ---: | ---: |
| Slim, providers cleared | 0 | 72 |
| Default `WebApplication.CreateBuilder` | 2 | 104 |
| Slim with hosting Activity and `IHttpContextAccessor` | 2 | 104 |
| Add an external logging scope | 3 | 120 |
| Also set request culture and UI culture | 5 | 184 |
| Also group 11 application fields under one slot | 6 | 200 |
| Add 10 separate slots to the localized request | 15 | 344 |
| Add 11 separate slots to the localized request | 16 | 648 |
| Add 12 separate slots to the localized request | 17 | 816 |

The last four hosts select application storage explicitly. Each row
had the same allocation on both runtimes. A default builder and a
traced slim builder giving the same number does not imply identical
contents. The probe checks the expected logging scope, request
identity, activity, culture and test fields where applicable.

On .NET 10, [setting a changed local value](https://github.com/dotnet/runtime/blob/v10.0.16/src/libraries/System.Private.CoreLib/src/System/Threading/ExecutionContext.cs#L462-L542)
constructs a new context. A reference-key root in
[LoadChainContext](../../../src/LoadingCache/LoadChainContext.cs)
needs no extra frame, but still changes the runtime's immutable
map. The [map for five to sixteen slots](https://github.com/dotnet/runtime/blob/v10.0.16/src/libraries/System.Private.CoreLib/src/System/Threading/AsyncLocal.cs#L385-L533)
uses an array. Adding the seventeenth creates a dictionary. The same
boundary appears in [.NET 8](https://github.com/dotnet/runtime/blob/v8.0.34/src/libraries/System.Private.CoreLib/src/System/Threading/AsyncLocal.cs#L385-L533)
and [.NET 11](https://github.com/dotnet/runtime/blob/v11.0.1/src/libraries/System.Private.CoreLib/src/System/Threading/AsyncLocal.cs#L385-L533).
This is a runtime implementation detail. The library has no slot
threshold. Restoring the original context avoids a second map
rewrite when the loader leaves the entered context unchanged.

## What distinguishes a child from an unrelated waiter?

[FlowProof](FlowProof.cs) captures A, changes a separate ambient
field, then runs a child on another thread. It also replays the
original snapshot while B is active. The three columns show the key
a proposed guard would recognize. Only A in all three cases gives
the expected answer.

| Identity source | Child | Child after field write | Replay A during B |
| --- | --- | --- | --- |
| Physical thread | none | none | none |
| Reusable box in one flowing slot | A | A | B |
| Weak table keyed by exact context | A | none | A |
| Immutable value in a flowing slot | A | A | A |

The weak table experiment gives the loader a distinct initial
context by suppressing and restoring flow with ambient state
present. Writing an unrelated field breaks that association. In the
box experiment, the previously captured snapshot sees B because it
holds the same box. Capturing a context has no public notification
that lets the loader seal such a box just before capture.

The [public cache checks](peak-context-replay.csv) exercise a direct
child, a changed ambient field, two foreign caches, a replay after
invalidation and repeated invocations. Every run rejects 24 recursive
loads, permits a hit, preserves changes to the caller's own fields and
recovers after failure. The unguarded timing control is excluded.

## Four ways of carrying the same logical key

We used the Peak source for these experiments. The only file
changed in each guarded alternative is `LoadChainContext.cs`.
Apply each patch in a separate copy.

- **Peak** uses a slot per cache. The root value can be the key.
  Additional frames link nested keys of the same cache.
- **[Spine95](chain-shared.diff)** puts immutable frames from all
  participating caches under one slot. Each frame includes a separate
  owner token. Traversal skips foreign keys, including those of other
  generic types. Even the first load must identify its cache.
- **[Memo95](chain-reuse.diff)** keeps one previous ticket per thread
  and key type. It can restore the entered context only for the same
  cache slot, same reference key, same outer context, live weak targets
  and no parent. A value key, nested call or suppressed caller uses the
  normal path. Weak references to the key and both contexts avoid
  retaining request data indefinitely on the worker.
- **[Layer95](chain-nested.diff)** lets a nested cache register one
  alternate carrier. A thread hint selects a possible parent. A live
  parent must still be present in the flowing context. A single CAS
  installs the route before children can capture it. The route cannot
  be recycled, since an old context can still use it. The child frame
  holds the slot identity and previous contents. This keeps the raw
  root key and avoids widening the map for some call trees.

`NoFlow95` is a timing bound. In a throwaway copy only, omit
`using (LoadChain.Enter(entry.StrongKey))` around the factory in
`RunPrivateLoad`. Neither shared flights nor async loads change.
A child can deadlock this version. It is excluded from the choices.

### Fresh keys in a single request

[144 .NET 10 Server GC processes](peak-context-stream.csv) ran
weighted TTL loads or puts against 65,536 full entries and a one-hour
deadline. The loader returns the same reference key and increments
a checked call count. Each Kestrel request runs the stream on the
handler thread. We verify the context around every window. Each
process uses nine rounds of 262,144 additions with statistics on,
retaining five rounds. The table gives medians of four process medians
in ns/op. Bytes are allocated on the caller thread. Every round
includes explicit cleanup. Puts supply a control without a loader.

| Ambient state | Peak load | Peak CPU | Peak B/load | NoFlow95 | Spine95 | Memo95 | Peak put |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Slim, 0 | 208.6 | 215.2 | 72.6 | 176.8 | 225.4 | 239.3 | 151.4 |
| Default builder, 2 | 224.7 | 226.6 | 104.9 | 185.0 | 241.4 | 242.8 | 149.7 |
| Tracing, 2 | 221.2 | 222.1 | 104.7 | 185.5 | 231.3 | 244.4 | 150.6 |
| Logging, 3 | 236.2 | 237.9 | 120.9 | 173.3 | 238.2 | 249.1 | 158.3 |
| Localized, 5 | 252.8 | 262.0 | 185.0 | 173.3 | 265.0 | 277.6 | 152.5 |
| Grouped, 6 | 262.4 | 263.9 | 200.8 | 176.2 | 270.6 | 294.2 | 153.1 |
| Near boundary, 15 | 289.7 | 290.4 | 344.9 | 179.3 | 300.1 | 324.2 | 155.9 |
| Separate fields, 16 | 431.2 | 432.5 | 648.9 | 176.7 | 461.1 | 462.9 | 156.7 |
| Past boundary, 17 | 544.5 | 553.4 | 816.9 | 178.1 | 523.4 | 526.1 | 163.7 |

Subtracting the medians gives 39.7 ns for the default builder
and 254.5 ns for the 16-slot request. That subtraction includes
any induced GC and code-generation differences. It is not an
independent timer around one instruction. At 17 slots both guarded
experiments ran a little faster than Peak. Neither helped with
fresh keys on the smaller request contexts or at 16 slots.

The same experiment includes the best case for immutable snapshot
reuse. Repeatedly load, then invalidate the **same key object**
inside one request. At 16 slots, Memo95 reduced the pair from
445.5 to 293.3 ns and allocation from 792 to 144 B. At two slots
with tracing, it changed 239.0 to 236.2 ns. A four-cache chain
visiting different caches on each key instead rose from 576.5 to
849.9 ns/load at 16 slots. Each cache replaced the one-entry
ticket. Reuse also cannot bypass the first load of a fresh key
in a new request.

## One fresh key per HTTP request

[RequestKeys](RequestKeys.cs) makes one miss in each real Kestrel
request. Each process shuffles nine equally sized cells and allows
12 loopback HTTP requests in parallel. Every request gets a unique
key and a fresh set of eleven application values. The localized
profile leaves them off the logical context. The grouped and split
profiles carry the same objects through one field or eleven fields.
Activity, `IHttpContextAccessor`, the logging scope and both cultures
are active throughout.

The sync loader returns directly. The completed async loader returns
a ready task. The suspended loader yields on a gated task, which the
handler only releases after it has observed the incomplete result.
Both caches start at capacity. Each loader verifies the current
request, fields and trace. The suspended loader verifies them again
after resumption. The caller validates the final identity, exactly one
invocation and restoration of its context. The same checks run during
warmup.

[Twenty processes](peak-context-requests.csv) completed 46,080 warmup
and 276,480 measured requests. Peak has four processes on .NET 10
and two on .NET 8. Each cell retains 1,536 measured requests per
process. The table reports medians across Peak processes. Setup is
the median allocation to **assign** the application fields, after
creating the objects in all three cases. The next three columns are
mean caller bytes between invoking the cache and receiving the
value or awaitable, including any inline loader checks. We do not
charge allocations across threads by subtracting thread counters.

| .NET | Request | Setup B | Sync B | Completed B | Suspended prefix B | Sync p50 / p99 µs | Suspended p50 / p99 µs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | Localized | 0 | 355 | 527 | 783 | 5.55 / 25.20 | 9.95 / 42.65 |
| 10 | Grouped | 184 | 372 | 543 | 799 | 5.55 / 24.35 | 9.90 / 44.00 |
| 10 | Split | 2,904 | 821 | 991 | 1,247 | 6.35 / 27.15 | 11.20 / 48.10 |
| 8 | Localized | 0 | 352 | 526 | 782 | 5.80 / 29.40 | 9.90 / 47.35 |
| 8 | Grouped | 184 | 368 | 542 | 799 | 5.80 / 27.75 | 10.00 / 48.10 |
| 8 | Split | 2,904 | 814 | 990 | 1,246 | 6.70 / 29.45 | 11.40 / 53.30 |

Elapsed time covers the instrumented lookup through delivery including
the gate for suspended calls. It excludes setup, request parsing
and HTTP transport. The [separate resident HTTP budget](peak-service.md#independent-resident-budget)
measures latency from scheduled arrival. There is no production trace
or fixed-rate load in this diagnostic.

On .NET 10, grouping the eleven fields saved 2,720 B in assignments
and about 448 B on the call path for all three loader types.
The sync-only omission control used 164 versus 162 B on grouped
and split requests. Its two async paths still carried their scopes.
The application owns these fields. Only fields with the same lifetime
and propagation semantics are candidates for grouping. A cache cannot
combine independent slots belonging to other components.

### What changed at cold start?

An initial assertion required reference equality of the captured
context before and after a lookup. That failed during warmup. The
probe now checks the user's fields and compares the next write cost
even if context identity changes. The stream of 276,480 measured
requests had zero changes. Each process had one during warmup.

In [six fresh processes](peak-context-timer.csv), we tagged the
current Activity whenever the maintenance backstop created its
timer. The tag records whether `ExecutionContext.Capture()` returned
different objects before and after the block that
[suppresses flow](../../../src/LoadingCache/EngineWriteMaintenance.cs).
All six observed changes matched that tag, one per process in
13,824 requests. The timer deliberately avoids capturing the
request. Its caller's fields survived. This gives a concrete reason
to avoid relying on the address of a logical context.

## Runtime and nesting checks

[48 .NET 8 Server GC processes](peak-context-net8.csv) repeated
four of the Kestrel stream profiles. The same change in allocation
appears here. Each timing is a median over three process medians,
in ns per fresh load.

| Request | Peak | NoFlow95 | Spine95 | Memo95 | Peak B/load |
| --- | ---: | ---: | ---: | ---: | ---: |
| Tracing, 2 | 282.9 | 228.3 | 290.2 | 307.4 | 104.8 |
| Grouped, 6 | 315.3 | 222.6 | 345.5 | 349.8 | 200.7 |
| Near boundary, 15 | 360.6 | 225.6 | 359.3 | 386.2 | 344.9 |
| Separate fields, 16 | 588.8 | 222.6 | 590.2 | 600.9 | 648.9 |

A child cache can save a map expansion when its caller already
installed a key. With 15 ambient slots in the original .NET 10
matrix, the first cache fills slot 16. A second cache crosses the
boundary. Over four cache loads per key, Spine95 cut mean work per
loader from 484.4 to 330.5 ns and caller allocation from 656 to
384 B. The cost for a single fresh load rose by 40 B even on a
minimal request.

Layer95 attempts to pay for a shared chain only when nesting
actually occurs. A [separate 48-process experiment](peak-context-layer.csv)
alternates Peak with Layer95 and measures one load and a four-cache
chain. Each entry compares the two medians in that order. The chain
charges the whole lookup and all four cleanups across the four
loads per key.

| Request | Single ns/load | Chain ns/load | Chain CPU ns/load | Chain caller B/load |
| --- | ---: | ---: | ---: | ---: |
| Slim, 0 | 211.6 / 218.2 | 279.7 / 284.4 | 349.5 / 360.3 | 96.5 / 102.3 |
| Tracing, 2 | 223.1 / 241.7 | 296.4 / 300.7 | 368.9 / 306.1 | 144.4 / 134.4 |
| Grouped, 6 | 253.5 / 261.5 | 299.2 / 302.3 | 299.4 / 306.9 | 224.3 / 230.4 |
| Near boundary, 15 | 303.7 / 297.3 | 513.3 / 355.1 | 588.1 / 362.5 | 656.4 / 374.4 |
| Separate fields, 16 | 425.9 / 452.1 | 555.6 / 543.6 | 565.3 / 553.6 | 774.3 / 678.3 |
| Past boundary, 17 | 490.8 / 468.7 | 579.0 / 603.1 | 583.2 / 610.2 | 816.4 / 846.4 |

**Decision.** Keep the existing logical chain. Borrowing a slot
saves 31% elapsed time at 15 slots in this four-cache tree. It saves
no single-load allocation. A tracer with two slots, a grouped request
and the separate-field request at 16 slots all took longer on single
loads. Even the favorable chain depends on how caches first nest.
An alternate carrier, weak references on every miss or a new
public switch would add costs without solving the common fresh root.

A fresh root needs one identity that a child can still read after
unrelated context changes. The per-cache slot already carries that
identity in a single changed value. The runtime copies the ambient
map on the first write. None of the measured safe alternatives avoids
that copy in the general case. A deployment can first check its
allocation profile near a miss and which fields it owns. The local
results give no reason to disable tracing, suppress propagation or
weaken cross-task recursion protection.

### Correctness under switching

[FlowWeave](FlowWeave.cs) drives eight threads through 48 seeded
rounds with twelve cache identities, nine levels of single or bulk
work and 16 existing slots. All workers race the first nested entry
into a common cache. Each changes a separate field and saves the
innermost context. After forced collection, workers replay another
worker's captures in reverse order during a different active load.
A separate membership model covers comparer-equivalent lookups,
overlapping batches, the active owner and the state after unwind.

Peak, Spine95, Memo95 and Layer95 [passed](peak-context-weave.csv)
on .NET 8 and .NET 10 Server GC. Each of the eight combinations
completed 384 replays, 11,520 model checks, 3,456 recursion
rejections and 185 focused TUnit tests. The tests cover bulk loads,
completion, adversarial interleavings, async ownership, retention,
miss resolution and the loading contract. The separate public
replays include [Layer95](peak-layer-replay.csv) on both runtimes.
These checks exercise the alternatives. They do not certify all
interleavings or qualify any of the patches for release.

### Reproduction

Use one Release console project per driver as in the
[transition recipe](peak-transitions.md#reproduce-the-handover).
Build for `net10.0` or `net8.0`. Add a
`<FrameworkReference Include="Microsoft.AspNetCore.App" />` inside
the item group for ScopeHost and RequestKeys. FlowWeave uses internal
types, so set `<AssemblyName>LoadingCache.ReadProbe</AssemblyName>`
in its property group. The [driver check](peak-context-drivers.csv)
compares each retained probe with the one used for measurement on
both targets. Put the engine under test next to the probe as
`LoadingCache.dll`. Use a fresh process for each invocation.

```sh
export DOTNET_gcServer=1
dotnet ScopeHost.dll split 0 0 check
dotnet ScopeHost.dll split 9 262144 load,put,same,nested
dotnet ScopeHost.dll near 9 262144 load,nested
dotnet RequestKeys.dll 1536 256 12
dotnet FlowProof.dll
dotnet LoadingCache.ReadProbe.dll
```

For the original .NET 10 matrix use `sample slim trace log local
group near split past`. Include `same,nested` on `slim trace group
near split` only. Rotate the starting profile and alternate forward
and reverse workload order across processes. The .NET 8 matrix uses
`trace group near split`. Compare Layer95 with Peak on .NET 10 using
`slim trace group near split past` and only `load,nested`. For
RequestKeys the arguments are measured requests per cell,
warmup requests per cell and parallelism.
