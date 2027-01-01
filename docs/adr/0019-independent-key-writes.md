# ADR-0019 — Independent key writes with one admission policy

Implemented for the experimental 0.5.0 line, 20 December 2026. Supersedes
the single structural writer in [ADR 0018](0018-entry-ownership.md) and
the transport choice in [ADR 0013](0013-bounded-write-maintenance.md) for
eligible caches. No API option or additional user-visible cache type.
[ADR 0020](0020-latest-state-policy.md) extends this design to timed, weighted
and observed caches and supersedes the eligibility rule below.

## What needs ordering?

A change to key A must exclude an installer for an equal key. It usually
has no reason to stop a change to key B. A global maximum does require one
answer about which entry should leave. It does not require one owner of
all the entries throughout installation, start, completion and eviction.

The original 0.5 candidate used the same monitor for all four steps.
At 65,536 residents with ten workers, loading one fresh key per seven
recent lookups took [133 ns per operation](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/redesign-20261219/final.md)
including cleanup. Entry-only updates were already independent. Altering
the queue of threads waiting for that monitor did little for fresh keys.

Caffeine's [design](https://github.com/ben-manes/caffeine/wiki/Design)
separates the authoritative map from the order used for eviction.
In 3.3.1, [insertion](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L2487-L2522)
uses the concurrent map before publishing a policy task. The
[write buffer](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L1638-L1667)
admits help under pressure. [Maintenance](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L1817-L1847)
batches the work, and [retirement](https://github.com/ben-manes/caffeine/blob/v3.3.1/caffeine/src/main/java/com/github/benmanes/caffeine/cache/BoundedLocalCache.java#L1063-L1116)
rechecks the exact node. We adopt that ownership boundary. The CLR design
below keeps all loaders outside locks, retains a helpable placeholder and
gives `Clear` one directory swap.

## Decision

For strong, unowned, size-bounded caches without time policy, load
timeout, bulk loader, listeners or custom scheduling or clock, split
data ownership from the first operation. This includes all four cache
interfaces, single-key fallback for multi-key requests, explicit refresh,
statistics, metrics and finite load limits. An internal test configuration
with an irregular or very small write buffer keeps its requested bound
through the coordinated path.

- The low bits of the spread hash select a stable stripe. Every
  directory length is a multiple of the stripe count, so each chain
  keeps its owner across growth. Use a prime number of buckets per
  stripe where possible. [ADR 0022](0022-directory-and-read-replay.md)
  describes how readers follow a moving chain during a resize.
- A stripe owns key membership, installation, retirement, the registry
  and missing-transform observations. An existing value can still be
  replaced under its entry monitor alone. The registry outlives the map.
  A finite single-key claim costs one atomic reservation against the
  smaller of the two configured limits. Private-to-shared promotion
  transfers it. Invalidation and clear do not release it.
- There is one adaptive policy, sketch and capacity. The key owner tries
  the policy monitor once on an unbuffered stripe. Success allows inline
  admission or removal. On the first conflict, that stripe allocates its
  journal and uses it for all subsequent changes. A new update can never
  pass an earlier queued update to the same key. No startup election,
  state migration or cross-key FIFO is required.
- A new entry can become ready once and be retired once. The queued
  reference and monotonic retirement bit describe both transitions.
  When replay sees retirement first, a queued publication cannot evict
  a live value on behalf of that identity. A selected victim is spliced
  only if the exact entry is still present. A later installation under
  the same key survives. Publication can retire a current value, so a
  conditional replacement reserves room for two changes before commit.

## Progress and memory ordering

For an initial maximum `N`, let `B` be the largest power of two at most
`N / 32`, clamped to 256 through 2,048. The lower bound also applies to
very small caches. The original design used 16 stripes. With the
wider directory in ADR 0022, the number of stripes `S` can double
to 32 or 64 when the processor count permits and each stripe can
still hold at least 32 changes. Each journal allocates `B / S`
references on first use.
Neither the journal bound nor hashing ownership changes with `SetMaximum`.
The maximum applies across the entire cache. Under ongoing mutation a
size view may include admissions still waiting for policy processing.

One stripe lock serializes producers. One policy monitor serializes
consumers. A producer stores the identity, then publishes `Tail` with
`Interlocked.Exchange`. The consumer reads that tail with acquire
ordering and release-writes `Cut` before it replays any stripe. It
processes `[Head, Cut)` and clears each reference. Producers can fill
`[Cut, Tail)` in parallel. Each pass includes one bounded read batch
and checks adaptation even under uninterrupted writes.

In 0.9.2, only journals smaller than 32 slots retain the original
half-ring limit on each range. Larger ones allow a burst to fill every
unused slot. Producers measure occupancy from `Released` to `Tail`.
The consumer advances `Head` after applying and clearing a prefix,
then publishes it as `Released` after handling all stripes' victims.
This keeps admission and victim retirement within the same total B
slots even when keys hash to different stripes. The largest pass is B
changes. All cursor differences use unchecked subtraction across wrap.

A producer with a quarter ring waiting tries to help after unlocking.
When the same stripe refills during replay, a helper with a larger
journal and no synchronous listener can retain the lock for up to
32 passes in total. This reduces handoffs among concurrent writers.
After 250 µs spent replaying refills, the helper continues only if
a producer is waiting for the gate because its journal filled.
Otherwise a long turn can delay many requests queued on the same
caller even when other producers still have room.
A producer without enough space releases the key and checks for a new
grant before waiting for policy. A shared load completion checks once
more after a 1 ms timed wait so all its callers can benefit from space
granted during replay. If space is still scarce it waits for the policy
owner as usual. Only the producer holding the key can reserve the slots.

A one-shot timer covers short tails. It remains
armed while waiting for policy and disarms by CAS before sampling tails.
The producer's full fence before checking the arm and the consumer's CAS
prevent both from missing each other. Failed timer setup falls back to
a synchronous drain outside the key lock. After producers stop, `CleanUp`
reconciles all completed changes. Read observations remain best effort.

Eviction owns policy, the victim's stripe, then the entry. Inline policy
can already hold the admitting key. This is safe because the only reverse
acquisition is a nonblocking try. No writer waits for policy while owning
a stripe. Only the policy owner can reach a second stripe. Global changes
take policy and all stripes in index order. These include growth, clear,
shutdown, dictionary snapshots and exact reservation inspection. A clear
discards queued identities and advances the epoch before publishing one
empty table. An old backend can finish for its own callers only.

## Other configurations and costs

A real bulk loader can reserve several keys and publish extras against
mutation history. Time policies coordinate with expiration, weak entries
with collection, and listeners or owned values with exact delivery or
lifetime accounting. These configurations retain the coordinated writer.
Their bounded FIFO still distinguishes removal events, weight updates
and re-admission. The lifecycle and observation contracts remain shared.

Splitting capacity by hash changes which keys survive and can strand space.
A permanently serialized startup would still block the first independent
writer. Buffering every write imposed an extra handoff on the only writer.
Simply growing one queue left writers stalled while eviction held the
previous batch. The two bounded ranges let the next producer proceed and
keep both backlog and retained references finite.

The costs include additional locks during uncontended churn, a possible
wait on another key in the same stripe, and stalls when a full stripe
needs the owner. The design makes no fairness or wait-free promise.
See [measurements and controls](https://github.com/awe123343-org/LoadingCache.Net/blob/v0.6.0/docs/benchmarks/redesign-20261219/parallel.md),
[concurrency](../concurrency.md) and
[deterministic tests](../../tests/LoadingCache.Tests/ConcurrentMutationTests.cs).
