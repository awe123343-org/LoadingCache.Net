namespace LoadingCache;

/// <summary>Entry point for the typed cache builder.</summary>
public static class CacheBuilder
{
    /// <summary>Creates a builder with a positive resident entry limit.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The limit is zero or negative.</exception>
    public static CacheBuilder<TKey, TValue> Create<TKey, TValue>(int maximumSize)
        where TKey : notnull
        where TValue : notnull
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSize);
        return new(new CacheEngineOptions<TKey, TValue> { MaximumSize = maximumSize });
    }

    /// <summary>Creates a builder with both weight and resident entry limits.</summary>
    /// <param name="maximumWeight">Positive maximum total weight.</param>
    /// <param name="maximumResidentCount">Positive entry limit including zero-weight values.</param>
    /// <param name="weigher">Calculates a nonnegative weight when publishing a value.</param>
    /// <remarks>The weigher runs outside cache locks. Mutating a cached value does not recalculate its weight.</remarks>
    public static CacheBuilder<TKey, TValue> CreateWeighted<TKey, TValue>(
        long maximumWeight,
        int maximumResidentCount,
        Func<TKey, TValue, long> weigher
    )
        where TKey : notnull
        where TValue : notnull
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumWeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumResidentCount);
        ArgumentNullException.ThrowIfNull(weigher);
        return new(
            new CacheEngineOptions<TKey, TValue>
            {
                MaximumWeight = maximumWeight,
                MaximumResidentCount = maximumResidentCount,
                Weigher = weigher,
            }
        );
    }
}

/// <summary>Configures synchronous and asynchronous caches with a fixed capacity policy.</summary>
/// <remarks>Each build takes an independent snapshot. Configure the builder from one thread.</remarks>
public sealed class CacheBuilder<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private readonly CacheEngineOptions<TKey, TValue> _options;

    internal CacheBuilder(CacheEngineOptions<TKey, TValue> options) => _options = options;

    /// <summary>Opts into a maximum number of distinct load flights.</summary>
    /// <remarks>
    /// No load concurrency limit is configured by default. When configured, a new
    /// flight is rejected immediately if the limit is reached; existing flights
    /// can still be joined. Retired flights retain their reservation until completion.
    /// </remarks>
    public CacheBuilder<TKey, TValue> MaxConcurrentLoads(int maximumConcurrentLoads)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumConcurrentLoads);
        _options.MaxConcurrentLoads = maximumConcurrentLoads;
        return this;
    }

    /// <summary>Bounds pending key generations, including retired loads still running.</summary>
    /// <remarks>
    /// When omitted, uses the configured load concurrency limit, raised to
    /// MaximumBulkKeys if larger; without a concurrency limit, no pending key bound
    /// is configured. Bulk loaders require an explicit pending key bound.
    /// </remarks>
    public CacheBuilder<TKey, TValue> MaxPendingLoadKeys(int maximumPendingLoadKeys)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPendingLoadKeys);
        _options.MaxPendingLoadKeys = maximumPendingLoadKeys;
        return this;
    }

    /// <summary>Bounds enumerated input and output entries in a bulk operation.</summary>
    public CacheBuilder<TKey, TValue> MaximumBulkKeys(int maximumBulkKeys)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBulkKeys);
        _options.MaximumBulkKeys = maximumBulkKeys;
        return this;
    }

    /// <summary>Stores reference-type keys weakly and compares keys by object identity.</summary>
    /// <remarks>Cannot be combined with an explicitly configured key comparer.</remarks>
    public CacheBuilder<TKey, TValue> WeakKeys()
    {
        if (typeof(TKey).IsValueType)
        {
            throw new InvalidOperationException("Weak keys require a reference key type.");
        }
        _options.WeakKeys = true;
        return this;
    }

    /// <summary>Stores reference-type values weakly in a synchronous cache.</summary>
    /// <remarks>Asynchronous caches retain shared tasks and cannot use weak values.</remarks>
    public CacheBuilder<TKey, TValue> WeakValues()
    {
        if (typeof(TValue).IsValueType)
        {
            throw new InvalidOperationException("Weak values require a reference value type.");
        }
        _options.WeakValues = true;
        return this;
    }

    /// <summary>Enables expire-after-write.</summary>
    public CacheBuilder<TKey, TValue> ExpireAfterWrite(TimeSpan duration)
    {
        CacheEngine<TKey, TValue>.ValidateDuration(duration, nameof(duration));
        _options.ExpireAfterWrite = duration;
        return this;
    }

    /// <summary>Enables expire-after-access.</summary>
    /// <remarks>
    /// Lock-free fixed-expiration hits may coalesce accesses within a tolerance of at most
    /// duration / 2^20, capped at one millisecond. Expiration can occur this much early.
    /// See <see cref="IFixedExpirationPolicy{TKey}"/> for policy age and duration-change semantics.
    /// </remarks>
    public CacheBuilder<TKey, TValue> ExpireAfterAccess(TimeSpan duration)
    {
        CacheEngine<TKey, TValue>.ValidateDuration(duration, nameof(duration));
        _options.ExpireAfterAccess = duration;
        return this;
    }

    /// <summary>Enables request-triggered refresh after a successful publication.</summary>
    public CacheBuilder<TKey, TValue> RefreshAfterWrite(TimeSpan duration)
    {
        CacheEngine<TKey, TValue>.ValidateDuration(duration, nameof(duration));
        _options.RefreshAfterWrite = duration;
        return this;
    }

    /// <summary>Sets the cache-owned load and refresh flight deadline.</summary>
    public CacheBuilder<TKey, TValue> LoadTimeout(TimeSpan duration)
    {
        CacheEngine<TKey, TValue>.ValidateDuration(duration, nameof(duration));
        _options.LoadTimeout = duration;
        return this;
    }

    /// <summary>Sets the automatic refresh failure retry backoff.</summary>
    public CacheBuilder<TKey, TValue> RefreshFailureBackoff(TimeSpan duration)
    {
        CacheEngine<TKey, TValue>.ValidateDuration(duration, nameof(duration));
        _options.RefreshFailureBackoff = duration;
        return this;
    }

    /// <summary>Enables variable expiration callbacks.</summary>
    public CacheBuilder<TKey, TValue> ExpireAfter(IExpiry<TKey, TValue> expiry)
    {
        ArgumentNullException.ThrowIfNull(expiry);
        _options.Expiry = expiry;
        return this;
    }

    /// <summary>
    /// Enables one cache-owned prompt expiration timer backed by the configured
    /// <see cref="System.TimeProvider"/>.
    /// </summary>
    public CacheBuilder<TKey, TValue> EnableExpirationScheduler()
    {
        _options.EnableExpirationScheduler = true;
        return this;
    }

    /// <summary>
    /// Uses a shared coarse clock for eligible lock-free expire-after-write hits.
    /// Disabled by default; requires <see cref="System.TimeProvider.System"/>.
    /// </summary>
    /// <remarks>
    /// Only fixed TTL without TTI uses this clock. Other read paths, writes,
    /// refresh, load timeout and expiration scheduling retain precise timestamps.
    /// Expiration detection may be delayed without an upper bound. The shared
    /// background ticker starts on demand and runs for the process lifetime.
    /// </remarks>
    public CacheBuilder<TKey, TValue> EnableCoarseExpirationChecks()
    {
        _options.EnableCoarseExpirationChecks = true;
        return this;
    }

    /// <summary>
    /// Enables opt-in memory-pressure eviction driven by a cache-owned timer.
    /// The trim is a bounded count-based eviction in approximate cold policy
    /// order; it is not a JVM <c>SoftReference</c> view.
    /// </summary>
    /// <param name="samplingInterval">The positive interval between samples.</param>
    /// <param name="pressureThreshold">
    /// The normalized load ratio at which trimming starts, from greater than
    /// zero through one.
    /// </param>
    /// <param name="trimFraction">The resident fraction to trim per sample.</param>
    /// <param name="maximumTrimCount">The maximum entries removed by one sample.</param>
    public CacheBuilder<TKey, TValue> MemoryPressureEviction(
        TimeSpan samplingInterval,
        double pressureThreshold = 0.9,
        double trimFraction = 0.1,
        int maximumTrimCount = 256
    )
    {
        MemoryPressureController<TKey, TValue>.ValidateOptions(
            samplingInterval,
            pressureThreshold,
            trimFraction,
            maximumTrimCount
        );
        _options.MemoryPressureSamplingInterval = samplingInterval;
        _options.MemoryPressureThreshold = pressureThreshold;
        _options.MemoryPressureTrimFraction = trimFraction;
        _options.MemoryPressureMaximumTrimCount = maximumTrimCount;
        return this;
    }

    /// <summary>Sets the source used by the memory-pressure policy.</summary>
    /// <remarks>
    /// The source is called outside cache locks and must not force a collection.
    /// </remarks>
    public CacheBuilder<TKey, TValue> MemoryPressureSource(IMemoryPressureSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _options.MemoryPressureSource = source;
        return this;
    }

    /// <summary>Sets the time provider used by expiration checks.</summary>
    public CacheBuilder<TKey, TValue> TimeProvider(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _options.TimeProvider = timeProvider;
        return this;
    }

    /// <summary>Sets the comparer used for every key operation.</summary>
    public CacheBuilder<TKey, TValue> Comparer(IEqualityComparer<TKey> comparer)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        _options.Comparer = comparer;
        return this;
    }

    /// <summary>Enables cache statistics.</summary>
    public CacheBuilder<TKey, TValue> RecordStatistics()
    {
        _options.RecordStatistics = true;
        return this;
    }

    /// <summary>Registers a bounded asynchronous notification for every removal cause.</summary>
    /// <remarks>Runs outside cache locks. Notifications may be dropped under pressure or shutdown.</remarks>
    public CacheBuilder<TKey, TValue> RemovalListener(
        Action<RemovalNotification<TKey, TValue>> listener
    )
    {
        ArgumentNullException.ThrowIfNull(listener);
        _options.RemovalListener = listener;
        return this;
    }

    /// <summary>Registers a reliable callback for policy-driven removals.</summary>
    /// <remarks>
    /// The callback runs synchronously after the cache has detached the entry and released its
    /// internal locks, on the thread whose maintenance pass evicted the entry. Under contention
    /// that can be a different thread from the one that inserted the new entry. Callback
    /// exceptions are observed in cache statistics and do not corrupt cache state. This callback
    /// is a diagnostic notification, not a value-disposal guarantee.
    /// </remarks>
    public CacheBuilder<TKey, TValue> EvictionListener(
        Action<RemovalNotification<TKey, TValue>> listener
    )
    {
        ArgumentNullException.ThrowIfNull(listener);
        _options.EvictionListener = listener;
        return this;
    }

    /// <summary>Sets the listener queue capacity. The default is 1024 notifications.</summary>
    public CacheBuilder<TKey, TValue> NotificationCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _options.NotificationCapacity = capacity;
        return this;
    }

    /// <summary>Enables optional System.Diagnostics.Metrics instruments for this cache.</summary>
    /// <param name="cacheName">A stable, low-cardinality name. Never use request, user or tenant identifiers.</param>
    public CacheBuilder<TKey, TValue> EnableMetrics(string cacheName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheName);
        _options.EnableMetrics = true;
        _options.MetricsName = cacheName;
        return this;
    }

    /// <summary>Builds a manual synchronous cache.</summary>
    public ICache<TKey, TValue> Build() =>
        new Cache<TKey, TValue>(CreateEngine(supportsBulkLoading: false, supportsRefresh: false));

    /// <summary>Builds a synchronous loading cache.</summary>
    public ILoadingCache<TKey, TValue> BuildLoading(Func<TKey, TValue> loader)
    {
        ArgumentNullException.ThrowIfNull(loader);
        return new LoadingCache<TKey, TValue>(
            CreateEngine(hasFixedLoader: true, supportsBulkLoading: false),
            loader
        );
    }

    /// <summary>Builds a synchronous loading cache from a load/reload contract.</summary>
    public ILoadingCache<TKey, TValue> BuildLoading(ISyncCacheLoader<TKey, TValue> loader)
    {
        ArgumentNullException.ThrowIfNull(loader);
        var bulkLoader = loader as IBulkSyncCacheLoader<TKey, TValue>;
        ValidateBulkCapability(bulkLoader is not null);
        return new LoadingCache<TKey, TValue>(
            CreateEngine(hasFixedLoader: true, supportsBulkLoading: bulkLoader is not null),
            loader.Load,
            loader.Reload,
            bulkLoader is null ? null : bulkLoader.LoadAll
        );
    }

    /// <summary>Builds a manual asynchronous cache.</summary>
    public IAsyncCache<TKey, TValue> BuildAsync() =>
        new AsyncCache<TKey, TValue>(
            CreateEngine(isAsync: true, supportsBulkLoading: false, supportsRefresh: false)
        );

    /// <summary>Builds an asynchronous loading cache.</summary>
    public IAsyncLoadingCache<TKey, TValue> BuildAsyncLoading(
        Func<TKey, CancellationToken, Task<TValue>> loader
    )
    {
        ArgumentNullException.ThrowIfNull(loader);
        return new AsyncLoadingCache<TKey, TValue>(
            CreateEngine(hasFixedLoader: true, isAsync: true, supportsBulkLoading: false),
            loader
        );
    }

    /// <summary>Builds an asynchronous loading cache from a load/reload contract.</summary>
    public IAsyncLoadingCache<TKey, TValue> BuildAsyncLoading(
        IAsyncCacheLoader<TKey, TValue> loader
    )
    {
        ArgumentNullException.ThrowIfNull(loader);
        var bulkLoader = loader as IBulkAsyncCacheLoader<TKey, TValue>;
        ValidateBulkCapability(bulkLoader is not null);
        return new AsyncLoadingCache<TKey, TValue>(
            CreateEngine(
                hasFixedLoader: true,
                isAsync: true,
                supportsBulkLoading: bulkLoader is not null
            ),
            loader.LoadAsync,
            loader.ReloadAsync,
            bulkLoader is null ? null : bulkLoader.LoadAllAsync
        );
    }

    internal CacheEngine<TKey, TValue> CreateEngine(
        LoadingCacheTestHooks? testHooks = null,
        bool hasFixedLoader = false,
        bool isAsync = false,
        bool supportsBulkLoading = true,
        bool supportsRefresh = true
    )
    {
        ValidateBuild(hasFixedLoader);
        if (_options.WeakValues && isAsync)
        {
            throw new InvalidOperationException(
                "Weak values cannot be used with asynchronous caches."
            );
        }
        return new CacheEngine<TKey, TValue>(
            _options with
            {
                SupportsBulkLoading = supportsBulkLoading,
                SupportsRefresh = supportsRefresh,
                TestHooks = testHooks,
            }
        );
    }

    private void ValidateBuild(bool hasFixedLoader)
    {
        if (
            _options.EnableCoarseExpirationChecks
            && !ReferenceEquals(_options.TimeProvider, System.TimeProvider.System)
        )
        {
            throw new InvalidOperationException(
                "EnableCoarseExpirationChecks requires TimeProvider.System; custom time providers are not supported."
            );
        }

        if (_options.WeakKeys && _options.Comparer is not null)
        {
            throw new InvalidOperationException(
                "Weak keys use identity equality and cannot use a custom comparer."
            );
        }

        if (_options.MaximumBulkKeys > _options.MaxPendingLoadKeys)
        {
            throw new InvalidOperationException(
                "MaximumBulkKeys cannot exceed MaxPendingLoadKeys."
            );
        }

        if (
            _options.Expiry is not null
            && (_options.ExpireAfterWrite.HasValue || _options.ExpireAfterAccess.HasValue)
        )
        {
            throw new InvalidOperationException(
                "Variable expiration cannot be combined with fixed expiration."
            );
        }

        if (_options.RefreshAfterWrite.HasValue && !hasFixedLoader)
        {
            throw new InvalidOperationException(
                "RefreshAfterWrite requires a fixed loading cache loader."
            );
        }
    }

    private void ValidateBulkCapability(bool hasBulkLoader)
    {
        if (
            hasBulkLoader
            && (!_options.MaxPendingLoadKeys.HasValue || !_options.MaximumBulkKeys.HasValue)
        )
        {
            throw new InvalidOperationException(
                "Bulk loaders require explicit MaxPendingLoadKeys and MaximumBulkKeys limits."
            );
        }
    }
}
