using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;

namespace LoadingCache.Extensions.DependencyInjection;

/// <summary>
/// Registers cache factories as container-owned singletons. Each registration
/// creates a cache on first resolution. A name selects a keyed service.
/// Do not capture scoped dependencies in a singleton loader. Resolve them
/// within a scope created for each backend call.
/// </summary>
public static class LoadingCacheServiceCollectionExtensions
{
    /// <summary>Registers a synchronous manual cache.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">Creates a fresh cache from the root service provider.</param>
    /// <param name="name">Optional nonblank name for keyed resolution.</param>
    [PublicAPI]
    public static IServiceCollection AddCache<TKey, TValue>(
        this IServiceCollection services,
        Func<IServiceProvider, ICache<TKey, TValue>> factory,
        string? name = null
    )
        where TKey : notnull
        where TValue : notnull => Register(services, factory, name);

    /// <summary>Registers a synchronous loading cache.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">Creates a fresh cache from the root service provider.</param>
    /// <param name="name">Optional nonblank name for keyed resolution.</param>
    [PublicAPI]
    public static IServiceCollection AddLoadingCache<TKey, TValue>(
        this IServiceCollection services,
        Func<IServiceProvider, ILoadingCache<TKey, TValue>> factory,
        string? name = null
    )
        where TKey : notnull
        where TValue : notnull => Register(services, factory, name);

    /// <summary>Registers a manual asynchronous cache.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">Creates a fresh cache from the root service provider.</param>
    /// <param name="name">Optional nonblank name for keyed resolution.</param>
    [PublicAPI]
    public static IServiceCollection AddAsyncCache<TKey, TValue>(
        this IServiceCollection services,
        Func<IServiceProvider, IAsyncCache<TKey, TValue>> factory,
        string? name = null
    )
        where TKey : notnull
        where TValue : notnull => Register(services, factory, name);

    /// <summary>Registers an asynchronous loading cache.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">Creates a fresh cache from the root service provider.</param>
    /// <param name="name">Optional nonblank name for keyed resolution.</param>
    [PublicAPI]
    public static IServiceCollection AddAsyncLoadingCache<TKey, TValue>(
        this IServiceCollection services,
        Func<IServiceProvider, IAsyncLoadingCache<TKey, TValue>> factory,
        string? name = null
    )
        where TKey : notnull
        where TValue : notnull => Register(services, factory, name);

    private static IServiceCollection Register<TService>(
        IServiceCollection services,
        Func<IServiceProvider, TService> factory,
        string? name
    )
        where TService : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        ValidateName(name);
        EnsureUnique(services, typeof(TService), name);

        TService Create(IServiceProvider provider) =>
            factory(provider)
            ?? throw new InvalidOperationException(
                $"The {typeof(TService)} cache factory returned null."
            );
        return name is null
            ? services.AddSingleton<TService>(Create)
            : services.AddKeyedSingleton<TService>(name, (provider, _) => Create(provider));
    }

    private static void EnsureUnique(IServiceCollection services, Type serviceType, string? name)
    {
        bool sameRegistration = services.Any(descriptor =>
            descriptor.ServiceType == serviceType
            && (
                name is null
                    ? !descriptor.IsKeyedService
                    : descriptor.IsKeyedService && Equals(descriptor.ServiceKey, name)
            )
        );
        if (!sameRegistration)
        {
            return;
        }

        string registrationName = name ?? "<unnamed>";
        throw new InvalidOperationException(
            $"A LoadingCache service is already registered for {serviceType} with name '{registrationName}'."
        );
    }

    private static void ValidateName(string? name)
    {
        if (name is not null && string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException(
                "A cache name must contain non-whitespace characters.",
                nameof(name)
            );
        }
    }
}
