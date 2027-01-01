# Changelog

## 0.9.2 — experimental

The public API and .NET 8 minimum are unchanged.

- Reduce per-entry storage and allocate counters and key stripes on
  demand. Reuse a small number of retired entries under sustained
  cold turnover on Server GC. Lowering the capacity can reclaim
  oversized indexes.
- Let callers join a running load without waiting for the key writer.
  Defer shared state for uncontended loads and avoid an extra dispatch
  for cancellable waiters. Cancelling a request leaves the backend
  and other callers running.
- For successful unshared loads that complete synchronously on the
  system clock, stop measuring load time after the loader, weigher
  and expiry callbacks. Publication can still delay the caller.
- Let concurrent writers use free slots in their stripe's journal
  and process several batches per turn. Fewer calls perform eviction
  work. Those calls can take longer. A writer can hand off after a
  long refill if other writers have room. Synchronous eviction
  listeners still run outside cache locks.
- Reuse timer storage and renew covered deadlines in place. A delayed
  or early wheel visit checks the current deadline. Repeated deadline
  reductions can share a visit. Correct partial visits when entries
  move or time advances during a pass.
- Require stronger admission evidence when a heavy candidate could
  displace several residents. Eviction order can change.
- Schedule waiter continuations outside cache locks. Isolate async
  publication from the caller's execution context. Preserve the
  original refresh failure when the clock also fails and count only
  loads that actually started.

See the [Server GC results](docs/benchmarks/runtime-0.9.2/README.md)
for memory, latency and miss rates, including workloads that regressed.

## 0.9.1 — experimental

- Give first hits and probation promotions more room in weighted caches.
  Under sustained turnover or read contention the policy samples repeat
  hits on window and protected entries. Eviction order can change.
  Request counts, expiry checks and refresh decisions still see every hit.
- Keep more space for promoted entries while a new weighted working
  set replaces the old one. This reduces repeated misses during
  sustained changes in demand.
- Reduce storage for strong entries with fixed expiry and no automatic
  refresh. An explicit refresh still preserves the original deadline on
  failure. The public API and .NET 8 minimum are unchanged.

See the [Server GC comparison](docs/benchmarks/reuse-0.9.1/README.md)
for workload changes, remaining regressions and memory measurements.

## 0.9.0 — experimental

The public API and minimum .NET 8 requirement are unchanged.

- Adapt admission sooner when a new hot set replaces an old one. Under
  sustained pressure, reuse in both the window and probation can now
  displace older protected entries. Eviction order can change for both
  size and weight limits. Short bursts can lose hits.
- Batch repeated reads in weighted caches and replay them before their
  entries move out of the window. Reduce per-entry storage for weights
  below 65,535 and skip runs of zero weights during weight eviction.
  The independent count limit still includes zero-weight entries.
- Renew eligible variable deadlines in place when the next scheduled
  visit is early enough. Check the exact deadline on every read.
  Under concurrent writes, fixed expiry can reclaim more entries in
  one maintenance pass.
- Let a strong, untimed striped load start while the write journal
  is full. Publication still waits for space. Same-key callers share
  the load and recursive loads remain detectable across tasks.

See the [Server GC measurements](docs/benchmarks/weighted-0.9/README.md)
for miss rates, time, memory and remaining gaps.

## 0.8.0 — experimental

The public API and minimum .NET 8 requirement are unchanged.

- Change a fixed TTL or TTI without walking the cache or locking key
  stripes. The new limit applies to recorded timestamps immediately.
  Extending a limit can keep a retained entry alive until removal
  commits. Physical cleanup still proceeds in bounded passes.
- Keep independent writers on separate stripes with prompt fixed
  expiration. Reuse an earlier alarm when it covers both clocks.
  A failed timer submission can only roll back its own publication.
- Defer allocating a shared flight for eligible synchronous loads
  until another caller joins. Recursive load protection still applies.
- Reduce allocation during eviction and retain more observations of hot
  keys during concurrent writes. Admission decisions can change.

See the [Server GC results](docs/benchmarks/churn-0.8/README.md) and
[expiration measurements](docs/benchmarks/churn-0.8/fixed-maintenance.md)
for the measured gains and regressions. Some concurrent hits with TTI
cost more. Single-writer loads still trail Caffeine on the test host.

## 0.7.0 — experimental

The public API is unchanged.

- Reduce allocation during capacity churn on Workstation GC. Eligible
  caches keep a bounded set of empty entries per stripe. A delayed read
  can never use a recycled entry as its old mapping.
- Apply early hits when admitting a new key. A single writer in a large
  cache can also combine repeated policy updates to established keys.
  Hit counters and expiration still advance on the read path.
- Let size-bounded caches above 512 entries adjust the admission window
  sooner when the working set changes. The frequency sketch retains its
  aging period.
- Renew live fixed deadlines in place where safe. Preserve the original
  task and publication checks across refresh, expiry and replacement.
- Reduce work for weighted admission, synchronous eviction notifications,
  refresh and loading. Recursive loads remain detectable across tasks.
- Fix an empty `NotificationStatistics` snapshot during asynchronous
  removal handoff. Pending notifications stay visible during batch
  exchange. Shutdown and scheduler rejection account for both queues.

On the M1 Pro, resident reads took 0.5–1.3 ns longer per lookup.
Size churn used about 7 B per put on Workstation GC, down from 94 B.
It was faster on .NET 10 and slightly slower on .NET 8.
See the [measurements](docs/benchmarks/foundation-0.7/candidate.md)
and [paired comparisons](docs/benchmarks/foundation-0.7/self.md).

## 0.6.0 — experimental

The public API is unchanged. This version is about speed, and it changes
four contracts listed below.

- Extend independent key writes to fixed and per-entry expiry, refresh after
  write, weights, listeners, load timeouts and custom time providers.
  These caches previously shared one writer.
- Fix a deadlock when an eviction listener waited for another thread to load
  the key whose load was running it. That lookup now throws
  `LoadingCacheReentrancyException`.
- Hand removal notifications to their listener in chunks. A cache with only an
  eviction listener no longer schedules thread-pool work for other removals.
- Reduce the cost of inserting into a full cache. Evict in batches, install
  and start a private synchronous load under one lock, and shrink each entry.
  A fresh synchronous load now allocates 239 bytes instead of 271, and a fresh
  `Put` 127 instead of 159.
- Return a load permit before waking the callers of that load. A caller that
  sees its result can start the next load without a spurious rejection.
- Keep an evicted entry from re-entering the policy when a refresh of it was
  still queued.
- Skip empty timer buckets when time advances. Expiry scenarios take 20–27% less
  time than before this change.
- Return an expired entry to the policy if a longer duration revives it and its
  refresh then fails or times out. It could otherwise stay readable but never be evicted.

Changed contracts:

- Weighted and timed caches can briefly exceed their maximum by the bounded
  journal while writes are in progress. `CleanUp` still settles them.
- Removal notifications for evicted entries can arrive in a batch after the
  write that caused them.
- An eviction listener runs on the thread that performs the eviction, as in
  Caffeine. Under contention that need not be the thread that inserted the
  new entry. It still runs outside every cache lock.
- The timer that finishes idle policy work uses the system clock even when
  the cache has a custom `TimeProvider`. Expiry still uses yours.

See [the decision](docs/adr/0020-latest-state-policy.md),
[measurements and remaining gaps](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/parity-20261221/README.md)
and [release readiness](docs/release-readiness.md).

## 0.5.0 — experimental

This version breaks source and binary compatibility. Recompile
consumers and follow the [migration guide](docs/migration-0.5.md). Review
task-valued and collection-valued calls even when the old code compiles.

- Choose a size at `CacheBuilder.Create` or supply both bounds and a weigher
  at `CreateWeighted`. Owned caches also require a live-value budget.
- Use the four population interfaces and their common `ICacheEntries`
  contract. Use `Put` for values, `PutTask` for pending work and
  `InvalidateAll` for a sequence of keys. DI factories return a finished cache.
- Read statistics as snapshots. `ReservedLoadCount` reports installed flights,
  including those waiting for cleanup. `Statistics.InFlightLoads` counts
  running work. Set variable-duration values directly on the cache.
- Give entries ownership of directory and policy identity. Store time and
  weight metadata only where needed. Resolve isolated unit admissions
  after a bounded replay of earlier reads. Combine repeated hits on
  recent entries and let their share of hits guide the window size.
- Let independent keys mutate concurrently from the first request on
  eligible size caches. Buffer policy changes only where contention arises.
  Share one adaptive policy, load limits and clear boundary across all keys.
- Delay allocating a shared completion until a second caller needs it
  for eligible synchronous loads. Preserve one start and one reservation
  across the handoff, including after clear. Schedule pending policy writes
  before signalling successful completion to waiters.
  Reuse ordered bulk input and result storage, while preserving callback
  order, nested load checks, cancellation and stale-publication fencing.
- Detach the whole directory on `Clear`, including for caches with expiry.
  Readers can no longer observe a partially cleared set of old keys.
- Protect collision-chain readers during replacement, validate concurrent
  changes to variable deadlines, and release cache references held by
  suspended backend observers. Preserve execution limits until user work ends.

See [API decisions](docs/adr/0018-entry-ownership.md),
[key ownership](docs/adr/0019-independent-key-writes.md),
[measurements](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/redesign-20261219/parallel.md) and
[release readiness](docs/release-readiness.md).

## 0.2.0 — experimental

This release remains experimental, without a support SLA; public APIs may still change.

- Remove the legacy static `LoadingCache.Create` and `LoadingCacheOptions`; use
  `CacheBuilder.Create<TKey, TValue>().MaximumSize(...).BuildAsyncLoading(...)`
  or an explicit weight/resident bound instead. This intentionally breaks source
  and binary compatibility with published 0.1.0 and 0.1.0-alpha.1.2 packages; generic synchronous
  `LoadingCache<TKey, TValue>` remains supported.
- Add `CacheBuilder.EnableCoarseExpirationChecks()` (#41): opt-in TTL-only checks
  that may detect expiry late, with no maximum delay guarantee.
- Document fixed-TTI access coalescing with at most one millisecond of timestamp
  error, including runtime duration changes.
- Document eligible idle write-maintenance deferral and internal read-enqueue
  diagnostics without adding a public statistics field or timing SLA.
- Record source-specific API, Rider, package/Source Link, AOT/trim and loading
  service qualification in [release readiness](docs/release-readiness.md).
  Resident service precision remains Inconclusive under the unchanged 5% gate.
- Direct private security reports to GitHub Private Vulnerability Reporting.
- Migrate tests from NUnit to TUnit, retaining FluentAssertions (#17).

### Performance

- Make eligible fixed-expiry hits lock-free and pad counters (#35).
- Re-arm background reads at a quarter-stripe threshold (#38).
- Coalesce nearby eligible fixed-TTI touches (#39).
- Store timer nodes on entries instead of in a separate index (#40).
- Trim synchronous-load allocations (#43).
- Defer idle write signals only for eligible no-expiry caches (#44).
- Trim bulk-load allocations and redundant sibling scans (#45/#46).
- Skip expiration-timer requests when no timer exists (#50).
- Derive internal read-enqueue totals instead of incrementing an atomic on every successful read offer (#49).

## 0.1.0 — experimental

- Preserve the engineering commission and establish contracts, research,
  provenance, acceptance criteria and an execution plan.
- Implement the first bounded async ownership slice and controlled contract tests.
- Target .NET 8, run NUnit/FluentAssertions contracts on .NET 8 and .NET 10, and
  use a pinned repository-local CSharpier formatter.

No stable version has been released. See [release readiness](docs/release-readiness.md)
for verified behaviour and remaining qualification limits.
