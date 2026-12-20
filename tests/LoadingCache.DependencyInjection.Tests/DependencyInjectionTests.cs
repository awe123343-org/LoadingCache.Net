using System.Globalization;
using FluentAssertions;
using LoadingCache.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace LoadingCache.DependencyInjection.Tests;

public sealed class DependencyInjectionTests
{
    [Test]
    public void RegistersUnnamedAndNamedCachesAsSeparateSingletons()
    {
        ServiceCollection services = new();
        services.AddCache<int, string>(static _ => Builder<int, string>().Build(), "named");
        services.AddCache<int, string>(static _ => Builder<int, string>().Build());
        using ServiceProvider provider = services.BuildServiceProvider();
        ICache<int, string> unnamed = provider.GetRequiredService<ICache<int, string>>();
        ICache<int, string> named = provider.GetRequiredKeyedService<ICache<int, string>>("named");
        provider.GetRequiredService<ICache<int, string>>().Should().BeSameAs(unnamed);
        provider.GetRequiredKeyedService<ICache<int, string>>("named").Should().BeSameAs(named);
        named.Should().NotBeSameAs(unnamed);
        unnamed.Put(1, "unnamed");
        named.Put(1, "named");
        unnamed.TryGet(1, out string? unnamedValue).Should().BeTrue();
        named.TryGet(1, out string? namedValue).Should().BeTrue();
        unnamedValue.Should().Be("unnamed");
        namedValue.Should().Be("named");
    }

    [Test]
    public void DifferentGenericServiceTypesAreIsolated()
    {
        ServiceCollection services = new();
        services.AddCache<int, string>(static _ => Builder<int, string>().Build());
        services.AddCache<string, string>(static _ => Builder<string, string>().Build());
        using ServiceProvider provider = services.BuildServiceProvider();
        ICache<int, string> integers = provider.GetRequiredService<ICache<int, string>>();
        ICache<string, string> strings = provider.GetRequiredService<ICache<string, string>>();
        integers.Put(1, "integer");
        strings.Put("1", "string");
        integers.TryGet(1, out string? integerValue).Should().BeTrue();
        strings.TryGet("1", out string? stringValue).Should().BeTrue();
        integerValue.Should().Be("integer");
        stringValue.Should().Be("string");
    }

    [Test]
    public void BuildsSynchronousLoadingCacheWithTheProviderCallback()
    {
        ServiceCollection services = new();
        services.AddSingleton(_ => new LoaderPrefix("prefix-"));
        services.AddLoadingCache(static provider =>
        {
            string prefix = provider.GetRequiredService<LoaderPrefix>().Value;
            return Builder<int, string>().BuildLoading(key => prefix + key);
        });
        using ServiceProvider provider = services.BuildServiceProvider();
        ILoadingCache<int, string> cache = provider.GetRequiredService<
            ILoadingCache<int, string>
        >();
        cache.Get(7).Should().Be("prefix-7");
    }

    [Test]
    public async Task BuildsAsyncManualAndLoadingCaches()
    {
        ServiceCollection services = new();
        services.AddAsyncCache<int, string>(static _ => Builder<int, string>().BuildAsync());
        services.AddAsyncLoadingCache<int, string>(
            static provider =>
                Builder<int, string>()
                    .BuildAsyncLoading(
                        (key, cancellationToken) =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            return Task.FromResult(
                                provider.GetRequiredService<LoaderPrefix>().Value + key
                            );
                        }
                    ),
            "async-loading"
        );
        services.AddSingleton(_ => new LoaderPrefix("prefix-"));
        await using ServiceProvider provider = services.BuildServiceProvider();
        IAsyncCache<int, string> manual = provider.GetRequiredService<IAsyncCache<int, string>>();
        IAsyncLoadingCache<int, string> loading = provider.GetRequiredKeyedService<
            IAsyncLoadingCache<int, string>
        >("async-loading");
        (await manual.GetOrAddAsync(1, static (key, _) => Task.FromResult($"manual-{key}")))
            .Should()
            .Be("manual-1");
        (await loading.GetAsync(2)).Should().Be("prefix-2");
    }

    [Test]
    public async Task LoaderCanCreateItsOwnScopeWithScopeValidationEnabled()
    {
        ServiceCollection services = new();
        services.AddScoped(_ => new ScopedLoaderValue("scoped-"));
        services.AddAsyncLoadingCache<int, string>(static provider =>
            Builder<int, string>()
                .BuildAsyncLoading(
                    async (key, cancellationToken) =>
                    {
                        await using AsyncServiceScope scope = provider.CreateAsyncScope();
                        cancellationToken.ThrowIfCancellationRequested();
                        return scope.ServiceProvider.GetRequiredService<ScopedLoaderValue>().Value
                            + key;
                    }
                )
        );
        await using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        IAsyncLoadingCache<int, string> cache = provider.GetRequiredService<
            IAsyncLoadingCache<int, string>
        >();
        (await cache.GetAsync(3)).Should().Be("scoped-3");
    }

    [Test]
    public void DefersBuilderValidationUntilTheSingletonIsResolved()
    {
        ServiceCollection services = new();
        services.AddCache<int, string>(static _ => CacheBuilder.Create<int, string>(0).Build());
        Action resolve = () =>
        {
            using ServiceProvider provider = services.BuildServiceProvider();
            _ = provider.GetRequiredService<ICache<int, string>>();
        };
        resolve.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("maximumSize");
    }

    [Test]
    public void RejectsInvalidNamesAndDuplicateRegistrationsImmediately()
    {
        ServiceCollection services = new();
        Action blank = () =>
            services.AddCache<int, string>(static _ => Builder<int, string>().Build(), " ");
        blank.Should().Throw<ArgumentException>();
        services.AddCache<int, string>(static _ => Builder<int, string>().Build(), "same");
        Action duplicate = () =>
            services.AddCache<int, string>(static _ => Builder<int, string>().Build(), "same");
        duplicate.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }

    [Test]
    public void RejectsNullFactoriesAndResults()
    {
        ServiceCollection services = new();
        Action manual = () => services.AddCache<int, string>(null!);
        Action loading = () => services.AddLoadingCache<int, string>(null!);
        Action asyncManual = () => services.AddAsyncCache<int, string>(null!);
        Action asyncLoading = () => services.AddAsyncLoadingCache<int, string>(null!);
        foreach (var register in new[] { manual, loading, asyncManual, asyncLoading })
            register.Should().ThrowExactly<ArgumentNullException>().WithParameterName("factory");

        services.AddCache<int, string>(static _ => null!);
        using var provider = services.BuildServiceProvider();
        Action resolve = () => provider.GetRequiredService<ICache<int, string>>();
        resolve.Should().ThrowExactly<InvalidOperationException>().WithMessage("*returned null*");
    }

    [Test]
    public void ResolvesBulkLoaderOncePerProviderAndUsesOneCallPerGroup()
    {
        ServiceCollection services = new();
        services.AddSingleton(static _ => new BulkLoader());
        services.AddLoadingCache(
            static provider =>
                CacheBuilder
                    .Create<int, string>(32)
                    .MaxPendingLoadKeys(16)
                    .MaximumBulkKeys(16)
                    .BuildLoading(provider.GetRequiredService<BulkLoader>()),
            "group"
        );
        using var first = services.BuildServiceProvider();
        using var second = services.BuildServiceProvider();
        foreach (var provider in new[] { first, second })
        {
            var cache = provider.GetRequiredKeyedService<ILoadingCache<int, string>>("group");
            cache.GetAll([1, 2, 3])[2].Should().Be("2");
            cache.Get(3).Should().Be("3");
            provider.GetRequiredService<BulkLoader>().Calls.Should().Be(1);
        }
    }

    private sealed class BulkLoader : IBulkSyncCacheLoader<int, string>
    {
        public int Calls { get; private set; }

        public string Load(int key) =>
            throw new InvalidOperationException("Unexpected single-key load.");

        public IReadOnlyDictionary<int, string> LoadAll(IReadOnlyCollection<int> keys)
        {
            Calls++;
            return keys.ToDictionary(k => k, k => k.ToString(CultureInfo.InvariantCulture));
        }
    }

    [Test]
    public void SyncProviderDisposalStopsTheResolvedCache()
    {
        ServiceCollection services = new();
        services.AddCache<int, string>(static _ => Builder<int, string>().Build());
        ServiceProvider provider = services.BuildServiceProvider();
        ICache<int, string> cache = provider.GetRequiredService<ICache<int, string>>();
        cache.Put(1, "one");
        provider.Dispose();
        Action useDisposed = () => cache.Put(2, "two");
        useDisposed.Should().Throw<ObjectDisposedException>();
    }

    [Test]
    public async Task AsyncProviderDisposalStopsTheResolvedCache()
    {
        ServiceCollection services = new();
        services.AddAsyncLoadingCache<int, string>(static _ =>
            Builder<int, string>()
                .BuildAsyncLoading(
                    static (key, _) => Task.FromResult(key.ToString(CultureInfo.InvariantCulture))
                )
        );
        ServiceProvider provider = services.BuildServiceProvider();
        IAsyncLoadingCache<int, string> cache = provider.GetRequiredService<
            IAsyncLoadingCache<int, string>
        >();
        (await cache.GetAsync(4)).Should().Be("4");
        await provider.DisposeAsync();
        Func<Task> useDisposed = async () => await cache.GetAsync(5);
        await useDisposed.Should().ThrowAsync<ObjectDisposedException>();
    }

    private static CacheBuilder<TKey, TValue> Builder<TKey, TValue>()
        where TKey : notnull
        where TValue : notnull => CacheBuilder.Create<TKey, TValue>(16).MaxConcurrentLoads(4);

    private sealed class LoaderPrefix
    {
        internal LoaderPrefix(string value)
        {
            Value = value;
        }

        internal string Value { get; }
    }

    private sealed class ScopedLoaderValue
    {
        internal ScopedLoaderValue(string value)
        {
            Value = value;
        }

        internal string Value { get; }
    }
}
