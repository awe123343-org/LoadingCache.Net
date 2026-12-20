# Dependency injection integration

The optional DI package registers each cache as a singleton. Supply one
factory that returns a fully configured cache. The provider calls it on
first resolution. Put the loader and its limits in that same factory.

```csharp
using LoadingCache;
using LoadingCache.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

services.AddAsyncLoadingCache<UserId, User>(static provider =>
    CacheBuilder.Create<UserId, User>(10_000)
        .MaxConcurrentLoads(64)
        .BuildAsyncLoading(async (key, cancellationToken) =>
        {
            await using var scope = provider.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<UserRepository>();
            return await repository.LoadAsync(key, cancellationToken).ConfigureAwait(false);
        }),
    name: "users");
```

Use `AddCache`, `AddLoadingCache`, `AddAsyncCache` or `AddAsyncLoadingCache`.
Each factory receives the root `IServiceProvider`. All four can use the same
builder API as a directly constructed cache. [Bulk loaders](migration-0.5.md#register-the-factory-with-di)
can be resolved inside the factory. The factory must return a fresh cache
for the provider to own. Null results are rejected. Builder validation
occurs at first resolution, even with host validation enabled.

Loaders must be thread-safe. Create a scope per invocation for scoped
dependencies. The cache owns the loader token. Pass the request token
to `GetAsync` to cancel only that caller's wait.

Omit `name` for `GetRequiredService<T>()`. Resolve the keyed example with
the same name used for registration.

```csharp
IAsyncLoadingCache<UserId, User> cache =
    provider.GetRequiredKeyedService<IAsyncLoadingCache<UserId, User>>("users");
```

Names must contain a non-whitespace character. The same generic service type and name can be registered only once. Different names, or different closed generic key/value types, are separate caches. Registration failures are raised immediately; builder option failures are deferred until singleton construction.

The service provider owns the cache lifetime. Dispose a provider containing synchronous caches with `Dispose`, and use `DisposeAsync` when it contains async cache registrations. After disposal, cache operations fail with `ObjectDisposedException`; cached values are not automatically disposed because callers may still hold references to them.

## Dependency evidence

The extension references `Microsoft.Extensions.DependencyInjection.Abstractions`.
The concrete provider is a test and host dependency. See
[central versions](../Directory.Packages.props) for the current pins.
