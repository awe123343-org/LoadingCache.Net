# Operation semantics

The four cache personalities share one engine and policy implementation. This document defines observable behaviour; [release readiness](release-readiness.md) records verification separately. A successful load need not still be resident when its waiter receives the result. Mapping visibility, flight ownership, maintenance and statistics are not one globally linearizable transaction.

For source changes when upgrading from 0.2 or earlier, see the
[migration guide](migration-0.5.md).

## Inputs and failures

Keys and values are `notnull`. The cache rejects null keys, explicit values,
loaders, options and time providers at runtime. `Create` takes a positive
size. `CreateWeighted` takes a positive weight limit, positive resident
count limit and a weigher. Omit `MaxConcurrentLoads` for no configured
limit. Explicit limits and fixed durations must be positive. Fixed policies
accept `TimeSpan.MaxValue`. See below for variable expiration.

Options are validated and copied at construction. The comparer is fixed and must be thread-safe, stable, fast, pure and non-reentrant. Key equality and hash codes must not change while cached.

Basic argument validation precedes the disposed check, which precedes cancellation. A pre-cancelled call returns cancellation even on a hit, without request statistics, loading or refresh side effects. Once started, cancellation and success may race; the first completion wins. Callers must handle exceptions both when invoking and when awaiting an operation.

A synchronous loader exception, null task, null result, fault or loader cancellation terminates the flight. Null results/tasks are `InvalidOperationException` contract violations, not negative caching. Failures are not retained permanently; a subsequent request may retry. Non-null default values such as zero, false and the empty string are valid.

## Operations and visibility

| Operation        | Behaviour and coordination boundary                                                                                                                                                                              |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Construction     | Validate and snapshot configuration; no loader invocation.                                                                                                                                                       |
| `GetAsync` hit   | Return a fresh value in a single-use `ValueTask`, recording access. The read boundary follows the publication protocol in [concurrency](concurrency.md). Later invalidation cannot retract a returned reference. |
| `GetAsync` miss  | Install or join the current generation's shared flight. Installation/join and result publication are separate events.                                                                                            |
| `TryGet`         | Return only a completed, hard-fresh value; record access on a hit. Do not start/join a load, wait or trigger refresh.                                                                                            |
| `TryGetTask`     | Observe or materialize a shared task without starting work. Ready results count as hits. Pending and absent results count as misses. This operation consumes no execution permit.                                |
| `Put`            | Commit a new value version and applicable timestamps. Older work cannot overwrite or remove it. Normal admission/eviction still applies.                                                                         |
| `PutTask`        | Install a new pending publication. Its success, failure or cancellation affects only that identity.                                                                                                              |
| `InvalidateAll`  | Snapshot the keys and invalidate each distinct key once. Return the number actually removed.                                                                                                                     |
| `Invalidate`     | Remove the current slot, including a placeholder, under exact identity coordination. Return whether a slot was removed. Do not wait for or cancel its old loader.                                                |
| `Clear`          | An empty directory replaces all bindings together. Reset policy and timer state. Outstanding execution reservations survive. Old work cannot publish into the new epoch.                                         |
| `CleanUp`        | Process currently executable maintenance with bounded progress. Do not wait for arbitrary loaders or callbacks. With no publishers, repeated bounded maintenance reaches the documented quiescent invariants.    |
| `EstimatedCount` | Approximate physically resident ready mappings, excluding pending loads. Physically retained expired values may still count.                                                                                     |
| Statistics       | Weakly consistent aggregate counters and ownership gauges, not a transaction snapshot.                                                                                                                           |
| Disposal         | Close admission and revoke publication before signalling cache-owned cancellation. Existing promises race to their first terminal result. Never dispose ordinary cached values automatically.                    |

Operations that overlap invalidation may return an already acquired old value or flight result. An operation beginning after invalidation returns must not read/join that retired slot. All deferred removal, expiry, eviction and failure handling checks the exact entry/epoch and, where values can change in-place, the publication revision.

An eligible live strong mapping can keep its entry and policy position across replacement. Each replacement advances its publication revision, resets any applicable deadlines and creates a new task view on demand, even for the same object reference. A stable replacement keeps the original resident key for comparer-equal keys. A changed weight requires policy reconciliation. An in-place renewal requires an unchanged weight, no automatic refresh or outstanding flight, and a validated deadline. An expired version cannot be renewed by that path. Previously returned tasks and removal notifications keep their original values. See [replacement and rollback](concurrency.md#replacement-conditional-mutation-and-rollback).

Synchronous `Put` defers task creation. A `TryGetTask` reader can reuse a completed task for the current publication directly on the strong atomic path. A reader that needs to create the task first validates the version under entry ownership. A later replacement preserves previously returned tasks. Untimed resident replacement leaves unused timestamps alone.

During cold publication, `TryGetTask` can observe the pending flight until the ready value is published. In a bulk flight each joining key receives the task for its own value. The group leader's task cannot stand in for a sibling's result.

Strong `EstimatedCount` reads a fixed number of ready counters. Individual observations can overlap concurrent admissions and removals. A refresh whose previous value was detached after hard expiry no longer counts as resident. The strong dictionary view can use that count when there is no hard expiry. With fixed TTL or TTI it can also use the resident count when [timestamp bounds](concurrency.md#authority-and-states) prove every mapping fresh. Otherwise it checks individual entries. Weak views still check liveness. A count taken concurrently with changes remains an estimate.

Expired/collected read cleanup must revalidate entry identity, observed publication revision and current freshness/collection. A same-entry refresh or a duration extension can invalidate the original cleanup decision; the overlapping read may still report its original miss.

## Loading, cancellation and reentrancy

Single-flight means one current flight per cache instance, comparer-equal key and generation. Invalidation, clear or replacement can leave old and new loaders running concurrently, but only the current owner can publish. Installing a placeholder does not give its creator exclusive responsibility for starting it: a joiner can help start the flight exactly once. Loader side effects never belong inside a potentially repeated `ConcurrentDictionary.GetOrAdd` factory.

Cancellation detaches the caller's wait. Wait registrations are released
when waiting ends. The shared loader receives a cache-owned token tied
to lifetime and optional timeout. Even if all callers cancel, the load
may complete and populate the cache.

Success publication and failure removal check disposed state, epoch, exact entry and flight ownership in the same critical section. Internal identity is reference identity, not value equality. `Put`, `Invalidate` or `Clear` may occur between publication and promise completion.

A logical loader chain detects `K → K` and `K → J → K` using the cache comparer and fails before self-waiting. `K → J` is legal; scope is restored in `finally`. A ready hit need not wait and is not rejected merely for sharing an ambient key. All loaders carry the chain across threads with `AsyncLocal`, so a synchronous loader that waits for its own key through `Task.Run` also fails. Work queued without an `ExecutionContext` is not covered. This is not a general cross-task cycle detector. Background scheduling avoids retaining request `ExecutionContext`; `ConfigureAwait(false)` alone does not suppress it.

A true bulk loader has all its owned keys in the logical chain. Nested loads may request unrelated keys, including keys that were already resident or owned by another flight in the outer request. A captured context continues to recognise equivalent sibling keys if the original group’s index has been collected.

Synchronous factories use synchronous signalling. Different keys can
execute concurrently. Only the winning async flight invokes its factory.
`PutTask` installs a new generation. A fault, cancellation or null result
cannot remove a newer generation. Invalidation leaves the original task
valid. Sync and async callers share terminal state through the same
protocol. A call returning `ValueTask` may be awaited only once.

`ReservedLoadCount` includes installed, running and finalising work. A bulk
group counts once. An installer reserves capacity even when
no other caller needs a shared completion. Joining that load does not
charge a second permit. `Statistics.InFlightLoads` counts executions
from the start claim until the engine records completion. A publication
or policy write handoff can still be in progress after a delegate returns.
The reservation can outlive a timeout or removal. Stop producers before using
a zero reservation count to detect quiescence.

## Expiration and refresh

By default, freshness uses precise monotonic `TimeProvider` timestamps/elapsed time, not wall-clock differences or loader start time. Timestamp zero is valid. `elapsed >= duration` from the recorded timestamp is expired. Successful value publication resets write/access timestamps; successful access advances access time without regression, subject to the fixed-TTI coalescing rule below. When TTL and TTI coexist, either can expire the value. An old/lost read event cannot revive it. Freshness is a read-time guarantee, not a guarantee throughout the caller's use, with the explicit coarse-TTL exception below.

`.EnableCoarseExpirationChecks()` opts eligible lock-free fixed expire-after-write (TTL) value hits into a shared cached timestamp:

```csharp
using var cache = CacheBuilder.Create<string, string>(1_000)
    .ExpireAfterWrite(TimeSpan.FromMinutes(10))
    .EnableCoarseExpirationChecks()
    .Build();
```

It is off by default and requires `TimeProvider.System`; every Build variant rejects a custom provider. The cached time is monotonic and never ahead of precise time, so a hit can detect expiration late, with **no maximum delay guarantee**. The ticker requests a one-millisecond sleep between updates, but scheduling, GC and system suspension can freeze it arbitrarily long. In the [macOS measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/coarse-ttl-20261001/README.md), typical observed lag was about 0.63 ms (median), with p99 about 1.25 ms. Sleep cadence depends on the platform; these observations and nominal timer-granularity estimates are not upper bounds. Windows/Linux lag was not measured.

The option has no effect on TTI or TTL+TTI, variable expiry, weak/owned values, automatic-refresh configurations or task lookups. Their current precise-clock behaviour, including bounded TTI access coalescing, remains unchanged. Writes and refresh publication timestamps, load timeout, explicit cleanup, quiet/policy views and the expiration scheduler always use precise time. A quiet lookup can therefore miss while a coarse value lookup still hits; physical cleanup or removal wins over the cached timestamp. The option neither revives removed entries nor changes publication/epoch checks. See [ADR-0017](adr/0017-coarse-ttl-checks.md).

Only the lock-free fixed expire-after-access (TTI) hit path coalesces nearby accesses. It skips advancing the recorded timestamp when `now - recordedAccess <= tolerance`, where `tolerance = min(accessBound >> 20, floor(TimestampFrequency / 1000))` in raw timestamp units. `accessBound` is the guarded freshness bound for the duration observed by that read. This is at most duration / 2^20 and never more than one millisecond. With an unchanged duration, a value may expire up to this tolerance early; `AgeOf` can overstate age and `GetExpiresAfter` can understate remaining time by the same amount. The error does not accumulate across consecutive coalesced hits: each compares with the recorded timestamp. Other read paths, including task views, near-deadline fallback, 32-bit access reads, automatic refresh, weak references and owned values, retain exact touches. TTL is unchanged. This is a deliberate change from recording every successful access, separate from the pre-existing guard band used for exact freshness fallback; see [ADR-0016](adr/0016-bounded-tti-access-coalescing.md).

Physical cleanup may lag freshness. With no prompt scheduler, an idle cache can retain expired references until subsequent activity, cleanup, clear or disposal. Ordinary hits do not scan the table, and there is no per-entry timer. Duration conversion must handle large values without overflow. The fixed write-only immutable-publication path and other synchronised freshness paths are specified in [concurrency](concurrency.md).

`RefreshAfterWrite` makes an entry eligible when a subsequent `Get` accesses it; idle time does not trigger reloads and `TryGet` does not schedule them. A still-fresh hit returns the old snapshot immediately. Automatic refresh reserves a shared flight and offloads the loader's synchronous prefix; there is no per-hit task or unbounded refresh queue. When configured admission is full, automatic refresh may be skipped and counted without failing the hit.

Explicit `RefreshAsync` joins a current refresh/cold flight or creates one. Without a value it behaves like a loading miss. It waits for the result, respects caller-only cancellation and bypasses automatic failure backoff, but not configured admission limits. Once the old value hard-expires, reads join the still-valid refresh rather than returning stale data or starting a duplicate load. Cleanup may detach resident policy membership while retaining that flight.

Refresh success publishes only for the current entry/epoch/flight and resets timestamps. Failure or timeout preserves the old value only until its original hard expiry, is visible to explicit waiters and does not fail the original automatic-refresh hit. Background faults are observed. Automatic retry backoff defaults to one second and is configurable to a positive duration; it neither extends TTL nor prevents necessary cold loading after expiry. Eviction, set, invalidation, clear and disposal revoke refresh publication rights.

## Admission, timeout and shutdown

`MaxConcurrentLoads(C)` is opt-in and rejects a new distinct flight with `CacheLoadRejectedException` when full; hits and existing-flight joins consume no new permit. There is no wait queue. `MaxPendingLoadKeys(F)` independently bounds owned key states. If omitted it inherits explicit C, raised to a larger configured `MaximumBulkKeys(K)` where applicable. With neither C nor F configured, there is no cache-configured active-work bound. True bulk requires F and K, with K ≤ F; C remains optional. See [ADR0015](adr/0015-opt-in-load-admission.md).

Pending loads do not consume resident capacity and ordinary capacity eviction does not remove cold placeholders. All epochs share reservations. Invalidation, clear and timeout cannot release work that is still executing or completing cancellation/finalisation. Host admission remains responsible for caller tasks/references and memory used inside loaders.

`LoadTimeout` is a shared result deadline and a cooperative cancellation signal, not proof that backend work stopped. It terminates the promise, fences publication and observes late faults. A timed-out loader retains its execution permit until underlying work and required cleanup really finish. Timeout increments `LoadTimeouts` (and `RefreshFailures` for refresh), not a fabricated loader-cancellation outcome. Terminal load outcome counters are mutually exclusive.

Disposal rejects new operations with `ObjectDisposedException`, attempts to terminate active promises with that exception, and starts cache-owned cancellation outside locks. A concurrent loader outcome may win promise completion, but cannot publish after closure. All `DisposeAsync` calls share bookkeeping completion: active-snapshot promises are terminal and cancellation has begun before return. It does not await arbitrary loaders/token callbacks. Concurrent synchronous disposal guarantees closure but may return before the first caller finishes teardown; it does not block on async work.

One outcome wins for all the keys owned by a bulk group. The group
selects the outcome under its lock and delivers it outside the lock,
with sibling promises first. Shutdown can win while the loader is
blocked in a listener or help deliver a previously selected outcome.

Timer and cancellation cleanup keep their registry ownership until
the required attempts finish. A timeout with no running backend may
still need that registry so disposal can find its pending promise.
Ordinary single-key completion commits the outcome and returns
capacity together under key ownership. A continuation can start a
distinct load even while other waiters are still being notified.

Timer-disposal exceptions are secondary infrastructure failures: counted in `MaintenanceFaults` when enabled, without replacing the loader outcome or rolling back a valid/newer publication. They do not prove a custom provider released its resources.

Bulk failure removes only its pending owners or exact entry/revision publications. Publication ownership is recorded before clearing the flight or performing fallible initialisation, allowing partial initialisation to be cleaned up and retried without deleting newer refreshes or explicit values. Refresh rollback restores the old data/deadline using a _new_ revision and snapshot identity, preventing ABA.

## Bulk and callback commits

Input enumeration is snapshotted, bounded and comparer-deduplicated before new flights are installed. Nulls, enumeration exceptions and oversized input fail before installation. `GetAllPresent` is a per-key freshness check and a weakly consistent result, not a multi-key transaction.

Loading bulk reads join existing flights and reserve only missing keys. Explicit bulk capability uses one `LoadAll`; absence of that capability uses single-key fallback. Do not infer capability by catching `NotSupportedException` from user code. Bulk caller cancellation affects only its aggregate wait, including newly owned bulk and existing shared single-key flights.

A request that owns every missing key and has no hits or joins may wait once on its group owner. Per-key async promises still complete for independent joiners. The aggregate dictionary contains the first requested representative for each distinct input key and excludes extra prefetched keys.

Copy and validate the entire loader result before publication. Missing required keys, nulls or comparer-duplicate results fail the newly owned group; existing flights are unaffected and later requests may retry. The loader must permit safe enumeration while its result is copied. Subsequent map mutation cannot alter the snapshot. Validated results publish independently with per-key fencing; loss of publication rights does not prevent original waiters receiving the computed result.

Extra prefetched keys are admitted only while the original epoch is valid, the key is absent and no newer explicit mutation of that key conflicts. Unrelated mutations do not block prefetch. A bounded 1,024-key mutation journal exists only while bulk groups are active; overflow/sequence exhaustion rotates its token, suppressing old groups' extras while allowing new groups to proceed. Requested keys still use exact ownership. Weak-key journals do not strongly retain targets. Extras are not caller requests/hits/misses and never overwrite existing mappings.

`PutAll` and multi-key invalidation validate input first, then commit each key independently; concurrent operations may interleave. `GetAll` does not imply bulk refresh: eligible keys refresh separately.

Weighers run outside locks before explicit mutations commit. A `Put`
overlapping `Clear` can commit into the new epoch. A clear does not rerun
the weigher. A throwing or invalid weigher leaves the mapping intact.
A weigher or `ExpireAfterCreate` must not load the key it is called for.
That waits for its own load, and recursion detection does not cover it.
Variable expiry depends on the observed value and deadline. A conflicting
put or refresh runs the callback again against the current snapshot.
After 32 conflicts it fails with `InvalidOperationException`. A refresh
failure preserves the old deadline. Conditional mutations can instead
report that their comparison or snapshot no longer holds.

## Independent mutations and eviction

Strong, unowned caches with default maintenance and no bulk loader can
publish on distinct key stripes from the first write. This includes
weight, expiry, refresh, listeners, load timeouts and custom clocks.
Prompt scheduling supports independent writes with fixed expiry.
Prompt variable expiry uses the coordinated path. Equal keys share the
same installation and publication boundary. Colliding keys, growth, a
full write journal or victim selection can delay an operation. A configured
bulk loader uses the coordinated path even for requests of one key.

All keys share a maximum and an adaptive policy. New values can be found
before maintenance has considered them for admission. Capacity checks
and policy views can race newer writes. Stop producers and call `CleanUp`
before comparing the resident set to the configured bound. See
[resource bounds](resource-model.md) and [the ownership model](concurrency.md).

## Weight and variable expiry

Weight is immutable per value version, recalculated for creation, update, refresh and bulk results. Negative/overflowing weights fail without corrupting accounting. Zero weight remains zero but is bounded by the independent resident-count cap and is still subject to expiry/invalidation/collection. Oversized values may be rejected from residency while successful load waiters receive the result.

`SetMaximum` accepts positive values up to `int.MaxValue` for size and `long.MaxValue` for weight. It coordinates resize/eviction, preserves legal proportions on growth and handles tiny/zero-weight cases on shrink. Clear does not restore the builder maximum. Pending flights and execution quotas are unaffected. After publishers stop and cleanup completes, count/weight converge to their bounds.

Variable expiry excludes fixed TTL and TTI. Refresh can coexist with either
form of expiry. Callbacks receive the key, value and current duration.
Creation starts with `TimeSpan.MaxValue`. A nonpositive result expires
immediately and `TimeSpan.MaxValue` removes the variable deadline. Lookup
freshness is independent of TimerWheel progress. Scheduling, rescheduling
and removal use exact nodes, including on wrap, large jumps and bounded
continuations. One optional prompt timer schedules the next wake-up.

Runtime edits to TTL, TTI and refresh apply to subsequent checks against
the original recorded times. A shorter limit can hide a value immediately,
including at equality. A longer limit can make a retained value fresh again
until removal commits. It cannot restore a removed mapping or undo a
replacement. Changing a limit never traverses the directory. Expired entries
can still count towards estimated occupancy until bounded maintenance
reclaims them. Explicit variable-duration changes apply only to the
validated value version. See [ADR 0023](adr/0023-fixed-expiration.md).

`SetDuration` cannot recover accesses already coalesced under an earlier duration. The timestamp error can therefore remain as large as the old tolerance (still at most one millisecond), even if the new duration allows less, until an actual touch or value replacement. Shrinking TTI can expire an entry whose most recent successful access would otherwise keep it fresh. For example, with a one-day TTI, a hit one millisecond after insertion may be coalesced; immediately shortening TTI to one millisecond then expires the entry. A later actual touch uses the new duration's tolerance. Duration changes never increase the absolute one-millisecond error bound.

## Weak references, listeners and diagnostics

Weak keys require reference types and use identity, not value equality. Stored hashes and dead-wrapper identity remain stable after collection. Ready entries/policy/timer metadata must not strongly root the key; active loaders may retain it. Values referring to keys follow ordinary CLR reachability: this is not an ephemeron guarantee. Weak values require reference types and synchronous personalities; async tasks retain results, so async weak-value combinations fail at build time. Collected reads miss and deferred cleanup removes only the observed version. JVM soft values are intentionally unsupported.

A resident value version generates at most one removal event. Causes distinguish explicit removal, replacement, expiry, size, weight, collection, clear and memory pressure. Eviction listeners receive automatic causes (expiry, collection, size, weight, memory pressure), not explicit/replaced/cleared events. They run reliably outside all cache locks, on the thread whose maintenance pass evicted the entry and before that operation returns. It need not be the operation that inserted the new entry. That thread's `ExecutionContext` flows to the listener, so waiting for a load that it runs under raises the recursion error instead of deadlocking. A listener of an asynchronous cache must not block on a task from `TryGetTask` for the key whose load is running it: that task completes after the listener returns. `GetAsync` is safe there. Slow callbacks delay it; shutdown does not wait for another operation's slow callback. Caffeine chooses the thread the same way but runs the callback under its eviction lock.

Removal listeners run asynchronously. Full queues, rejected schedules and shutdown can drop events. `NotificationStatistics` samples the inbox, delivery batch and active handler together. `Enqueued` counts accepted events, including those later dropped on rejection or shutdown. A full inbox drops the new event before admission. `Queued` excludes the callback reported by `HandlerRunning`. The snapshot is available after disposal and never waits for a callback to finish. Neither listener owns value disposal.

Statistics default off. Enabled counters are bounded, striped and saturating; gauges reflect real ownership. Pre-cancelled/invalid/disposed calls do not count. Fresh `Get`/`TryGet` count hits; absent/pending/expired reads count misses. One hundred callers sharing a new flight can produce 100 misses, one load and 99 coalesced waiters. Caller cancellation is not loader cancellation. Successful invalidated work remains a load success. Clear does not reset lifetime counters.

`LoadsStarted`, outcomes and total load time count actual delegate invocations. Manual `PutTask` does not invent one, although a cache-owned deadline can still count a timeout. Explicit refresh uses refresh counters; joining a flight also records miss/coalescing. Bulk request counts are per deduplicated requested key, backend counts per invocation. `Evictions` counts capacity removals (size/weight/memory pressure), with other causes separate.

Total load time estimates backend work. For a successful unshared load that completes synchronously on the system clock, the end sample follows the loader, weigher and expiry callbacks. It also starts the value's age, before waiting for publication. Shared completions and custom clocks can include publication work. Measure caller latency separately.

Disabled public cumulative counters are zero; in-flight/backlog gauges remain meaningful. Metrics-only mode may maintain internal counters while public cumulative statistics stay hidden. `InFlightLoads` excludes unstarted reservations and cleanup after execution retirement. Use the reservation count to check outstanding work. Read/write backlog is approximate and includes pending recent hits. Full reliable writes drain and retry without silently dropping events. Read drop totals combine terminal Full/Failed/Shutdown once, not each CAS retry. Snapshot aggregation avoids double-counting rings shared across expanded tables. Zero hidden counters do not mean no read events were dropped. Labels contain bounded cache/cause/status dimensions, never keys, tenants or content.

## Policy views

Under sustained read-only traffic the default scheduler may space out read maintenance. A hit still verifies freshness, handles access time and updates enabled request counters. It can lose its policy observation when a stripe is full. Newly accessed identities can trigger early maintenance, and a full write queue can replay a bounded read batch before selecting victims. Future eviction order and hit ratios can therefore change with traffic and scheduling.

Only enabled features have policy views; construction-time absent expiry cannot be introduced through a fast-path cache. Quiet lookup returns a fresh resident value without statistics, access/expiry updates, refresh or loading. It need not physically remove an expired value.

Hot/cold snapshots are independent read-only copies, not exact global frequency rankings. Hottest traverses protected/window/probation MRU-first; coldest traverses probation/window/protected LRU-first. At most the requested non-negative number of candidates is visited, so expired candidates may reduce result count. No fill-up scan, user callback or access recording occurs. Complexity is O(limit); dictionary enumeration separately costs O(slots). Runtime policy setters use engine coordination rather than mutating external options.
