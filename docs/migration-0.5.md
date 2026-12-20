# Moving to the 0.5 API

Recompile consumers, decorators and test doubles against both updated
packages. The common members moved to a base interface and the concrete
implementation types became internal. This is a binary break even when
consumer source compiles unchanged.

## Choose the capacity when creating the builder

Replace `new CacheBuilder<TKey, TValue>()` and the parameterless
`CacheBuilder.Create<TKey, TValue>()` with one of these factories.

```csharp
using LoadingCache;

using var products = CacheBuilder.Create<int, string>(maximumSize: 10_000)
    .ExpireAfterWrite(TimeSpan.FromMinutes(5))
    .Build();

using var images = CacheBuilder.CreateWeighted<string, byte[]>(
    maximumWeight: 64L * 1024 * 1024,
    maximumResidentCount: 10_000,
    weigher: static (_, bytes) => bytes.LongLength)
    .Build();
```

Remove calls to `MaximumSize`, `MaximumWeight`, `MaximumResidentCount`
and `Weigher`. The factory validates all limits together. A zero-weight
entry still occupies a resident slot. Each build takes an independent
snapshot of the options. Use `cache.Policy.Eviction.SetMaximum(limit)`
to change the size or weight ceiling of a running cache. The resident
count ceiling of a weighted cache stays fixed.

Pass the limits to the `OwnedCacheOptions<TKey, TValue>` constructor too.
The size form takes `(maximumSize, maximumActiveValues)`. The weighted
form takes `(maximumWeight, maximumResidentCount, maximumActiveValues,
weigher)`. Leave room for old leases and pending disposals in the active
value budget. Other options still use object initializers.

## Pick the contract at the call site

| Need                                             | Type                               | Builder method                          |
| ------------------------------------------------ | ---------------------------------- | --------------------------------------- |
| Read and mutate materialized entries in a helper | `ICacheEntries<TKey, TValue>`      | Accept any of the four interfaces below |
| Synchronous per-call factory                     | `ICache<TKey, TValue>`             | `Build()`                               |
| Synchronous fixed loader                         | `ILoadingCache<TKey, TValue>`      | `BuildLoading(loader)`                  |
| Asynchronous per-call factory                    | `IAsyncCache<TKey, TValue>`        | `BuildAsync()`                          |
| Asynchronous fixed loader                        | `IAsyncLoadingCache<TKey, TValue>` | `BuildAsyncLoading(loader)`             |

Replace references to the concrete `Cache`, `LoadingCache`, `AsyncCache`
and `AsyncLoadingCache` generic types with the corresponding interface.
DI still registers the selected population interface. Pass that instance
to shared helpers. The owner retains responsibility for `Dispose` or
`DisposeAsync`. Keep using `OwnedCache` and `CacheLease` when values need
safe disposal.

## Update calls

| Earlier call                               | 0.5 call                            | Meaning                                                  |
| ------------------------------------------ | ----------------------------------- | -------------------------------------------------------- |
| `cache.Set(key, value)`                    | `cache.Put(key, value)`             | Make a value resident                                    |
| `cache.Set(key, value, duration)`          | `cache.Put(key, value, duration)`   | Supply a variable lifetime                               |
| `asyncCache.Put(key, task)`                | `asyncCache.PutTask(key, task)`     | Share the pending work and publish its successful result |
| `cache.Invalidate(keys)`                   | `cache.InvalidateAll(keys)`         | Remove distinct keys and return the removal count        |
| `cache.GetStatistics()`                    | `cache.Statistics`                  | Read the counter snapshot and gauges                     |
| `cache.GetNotificationStatistics()`        | `cache.NotificationStatistics`      | Inspect listener delivery, including shutdown drops      |
| `owned.GetDisposalStatistics()`            | `owned.DisposalStatistics`          | Inspect disposal progress                                |
| `fixedPolicy.SetExpiresAfter(duration)`    | `fixedPolicy.SetDuration(duration)` | Adjust the configured duration                           |
| `variablePolicy.Put(key, value, duration)` | `cache.Put(key, value, duration)`   | Set a value with a per-entry deadline                    |

**Audit every task-valued `Put` and sequence-valued `Invalidate`**, including
calls that still compile. For example, `Put(key, task)` on an async cache
of `object` now stores the task itself. `Invalidate(array)` on a cache
keyed by `object` removes one key. Use `Clear()` to revoke all mappings.
The name `CacheMutation.Set(value)` in dictionary transforms is unchanged.

```csharp
using LoadingCache;

await using var cache = CacheBuilder.Create<string, int>(1_024).BuildAsync();

cache.Put("ready", 1);
var work = new TaskCompletionSource<int>(
    TaskCreationOptions.RunContinuationsAsynchronously);
cache.PutTask("pending", work.Task);

// A pending key is absent from the ready-value view.
var ready = cache.GetAllPresent(["ready", "pending"]);
if (!cache.TryGetTask("pending", out var joined))
    throw new InvalidOperationException();

work.SetResult(2);
int value = await joined;
int removed = cache.InvalidateAll(["ready", "pending"]);
```

Both async interfaces now support `TryGet`, `GetAllPresent`, `Put`,
`PutAll` and `InvalidateAll` directly. Keep the task returned by
`TryGetTask` when you need to await shared work more than once.
Await each returned `ValueTask` once. Loader cancellation and hard expiry
follow the [same contracts](semantics.md).

`ReservedLoadCount` includes installed flights, background refreshes and
work still running after invalidation or timeout. A bulk flight counts
once. Stop producers before checking for a drained cache. An instantaneous
zero cannot prevent a new load. `Statistics.InFlightLoads` measures
execution and can differ during installation and cleanup.

The eviction view is always available. Fixed and variable expiration views
now take just the key type, `IFixedExpirationPolicy<TKey>` and
`IVariableExpirationPolicy<TKey>`. Keep using `SetExpiresAfter(key, duration)`
to change a variable deadline. Variable expiry callbacks can be repeated
if the observed value or its deadline changes concurrently. A put or
refresh fails with `InvalidOperationException` after 32 conflicting attempts.
Keep side effects out of expiry callbacks.

## Register the factory with DI

Each registration takes a factory returning the finished cache. Move
configuration and loader selection into that factory. For example, when
`IBulkAsyncCacheLoader<string, int>` is registered as a singleton, the
following registers a keyed loading cache with true bulk support.

```csharp
using LoadingCache;
using LoadingCache.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

static void AddCounts(IServiceCollection services)
{
    services.AddAsyncLoadingCache<string, int>(provider =>
        CacheBuilder.Create<string, int>(10_000)
            .MaxConcurrentLoads(32)
            .MaxPendingLoadKeys(4_096)
            .MaximumBulkKeys(512)
            .BuildAsyncLoading(provider.GetRequiredService<IBulkAsyncCacheLoader<string, int>>()),
        name: "counts");
}
```

Resolve with `GetRequiredKeyedService<IAsyncLoadingCache<string, int>>("counts")`.
Omit the name for ordinary singleton resolution. Create a fresh cache per
registration. The root provider owns the cache and awaits async disposal.
Open a scope per backend call for scoped dependencies.

## Eviction and load timing

Capacity limits and the expiry contract still apply. Exact victims can
change. An isolated writer at capacity can replay recent reads before
selecting a victim. Above 512 units, a sample dominated by hits on window
entries with positive weight can reverse a contraction to one unit.
Read [ADR 0002](adr/0002-adaptive-policy.md) for the rule.

A value can become visible before the original load task completes.
A successful flight hands pending writes to maintenance before signalling
its waiters. Consumers that need a drained policy can still call `CleanUp`.
