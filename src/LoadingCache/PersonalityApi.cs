using System.Diagnostics.CodeAnalysis;
using JetBrains.Annotations;

namespace LoadingCache;

/// <summary>
/// Operations on materialized entries shared by manual and loading caches.
/// Reading an entry here never starts or waits for a load.
/// </summary>
[PublicAPI]
public interface ICacheEntries<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    /// <summary>Reads a live value. A pending load is a miss.</summary>
    bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value);

    /// <summary>Reads the live values among the distinct requested keys.</summary>
    IReadOnlyDictionary<TKey, TValue> GetAllPresent(IEnumerable<TKey> keys);

    /// <summary>Stores a value and supersedes any pending publication for the key.</summary>
    void Put(TKey key, TValue value);

    /// <summary>Stores a value with an explicit duration for a variable expiration policy.</summary>
    /// <remarks>Nonpositive durations expire immediately. Use <see cref="TimeSpan.MaxValue"/> for no deadline.</remarks>
    void Put(TKey key, TValue value, TimeSpan duration);

    /// <summary>Validates the input snapshot, then stores each value independently.</summary>
    void PutAll(IEnumerable<KeyValuePair<TKey, TValue>> values);

    /// <summary>Removes a mapping and revokes its right to publish a pending result.</summary>
    bool Invalidate(TKey key);

    /// <summary>Invalidates distinct keys independently and returns the number removed.</summary>
    int InvalidateAll(IEnumerable<TKey> keys);

    /// <summary>Removes all mappings and revokes outstanding publications.</summary>
    void Clear();

    /// <summary>Performs available expiration and policy maintenance.</summary>
    void CleanUp();

    /// <summary>Gets the approximate number of resident values, excluding pending loads.</summary>
    long EstimatedCount { get; }

    /// <summary>
    /// Gets the number of outstanding load reservations, including refreshes and
    /// work still finishing after a timeout or invalidation. A bulk load counts once.
    /// Stop producers before using zero as a drain condition.
    /// </summary>
    int ReservedLoadCount { get; }

    /// <summary>Gets a snapshot of counters and live gauges.</summary>
    CacheStatistics Statistics { get; }

    /// <summary>Gets listener dispatch statistics, including shutdown drops after disposal.</summary>
    CacheNotificationStatistics NotificationStatistics { get; }

    /// <summary>Gets the policy view for this cache.</summary>
    ICachePolicy<TKey, TValue> Policy { get; }
}

/// <summary>A synchronous cache with per-call value factories.</summary>
[PublicAPI]
public interface ICache<TKey, TValue> : ICacheEntries<TKey, TValue>, IDisposable
    where TKey : notnull
    where TValue : notnull
{
    /// <summary>Returns a live value or joins or starts the shared computation for this key.</summary>
    TValue GetOrAdd(TKey key, Func<TKey, TValue> valueFactory);

    /// <summary>Gets a mutable dictionary view of live entries. Reads never invoke a loader.</summary>
    SyncCacheDictionary<TKey, TValue> AsDictionary();
}

/// <summary>A synchronous cache with a fixed loader.</summary>
[PublicAPI]
public interface ILoadingCache<TKey, TValue> : ICache<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    /// <summary>Gets a value, invoking the configured loader on a miss.</summary>
    [SuppressMessage(
        "Naming",
        "CA1716:Identifiers should not match keywords",
        Justification = "Get is the synchronous counterpart of GetAsync."
    )]
    TValue Get(TKey key);

    /// <summary>Gets a snapshot in request order, retaining the first representative of each distinct key.</summary>
    IReadOnlyDictionary<TKey, TValue> GetAll(IEnumerable<TKey> keys);

    /// <summary>Reloads or loads a key. Cancellation stops only this caller's wait.</summary>
    Task<TValue> RefreshAsync(TKey key, CancellationToken cancellationToken = default);
}

/// <summary>An asynchronous cache with per-call value factories.</summary>
[PublicAPI]
public interface IAsyncCache<TKey, TValue> : ICacheEntries<TKey, TValue>, IAsyncDisposable
    where TKey : notnull
    where TValue : notnull
{
    /// <summary>Attempts to obtain a task for the resident value or current load.</summary>
    bool TryGetTask(TKey key, [NotNullWhen(true)] out Task<TValue>? valueTask);

    /// <summary>Gets a value or shares a computation. Cancellation stops only this caller's wait.</summary>
    ValueTask<TValue> GetOrAddAsync(
        TKey key,
        Func<TKey, CancellationToken, Task<TValue>> valueFactory,
        CancellationToken cancellationToken = default
    );

    /// <summary>Installs a pending load and publishes the task's result if it still owns the key.</summary>
    void PutTask(TKey key, Task<TValue> valueTask);

    /// <summary>Gets a mutable dictionary view of live entries. Pending loads are absent.</summary>
    AsyncCacheDictionary<TKey, TValue> AsDictionary();
}

/// <summary>An asynchronous cache with a fixed loader. Caller cancellation affects only that wait.</summary>
[PublicAPI]
public interface IAsyncLoadingCache<TKey, TValue> : IAsyncCache<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    /// <summary>Gets a value, invoking the configured loader on a miss.</summary>
    ValueTask<TValue> GetAsync(TKey key, CancellationToken cancellationToken = default);

    /// <summary>Gets a snapshot in request order, retaining the first representative of each distinct key.</summary>
    ValueTask<IReadOnlyDictionary<TKey, TValue>> GetAllAsync(
        IEnumerable<TKey> keys,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reloads or loads a key and observes the shared refresh result.</summary>
    ValueTask<TValue> RefreshAsync(TKey key, CancellationToken cancellationToken = default);
}

internal abstract class CacheEntries<TKey, TValue>(CacheEngine<TKey, TValue> engine)
    : ICacheEntries<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    internal readonly CacheEngine<TKey, TValue> Engine = engine;

    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value) =>
        Engine.TryGet(key, out value);

    public IReadOnlyDictionary<TKey, TValue> GetAllPresent(IEnumerable<TKey> keys) =>
        Engine.GetAllPresent(keys);

    public void Put(TKey key, TValue value) => Engine.Put(key, value);

    public void Put(TKey key, TValue value, TimeSpan duration) => Engine.Put(key, value, duration);

    public void PutAll(IEnumerable<KeyValuePair<TKey, TValue>> values) => Engine.PutAll(values);

    public bool Invalidate(TKey key) => Engine.Invalidate(key);

    public int InvalidateAll(IEnumerable<TKey> keys) => Engine.InvalidateAll(keys);

    public void Clear() => Engine.Clear();

    public void CleanUp() => Engine.CleanUp();

    public long EstimatedCount => Engine.EstimatedCount;
    public int ReservedLoadCount => Engine.ReservedLoadCount;
    public CacheStatistics Statistics => Engine.GetStatistics();
    public CacheNotificationStatistics NotificationStatistics => Engine.GetNotificationStatistics();
    public ICachePolicy<TKey, TValue> Policy => Engine.Policy;

    internal void AssertInvariants() => Engine.AssertInvariants();
}

internal class Cache<TKey, TValue>(CacheEngine<TKey, TValue> engine)
    : CacheEntries<TKey, TValue>(engine),
        ICache<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    public TValue GetOrAdd(TKey key, Func<TKey, TValue> valueFactory) =>
        Engine.GetOrAdd(key, valueFactory);

    public SyncCacheDictionary<TKey, TValue> AsDictionary() => new(Engine);

    public void Dispose()
    {
        Engine.Dispose();
        GC.SuppressFinalize(this);
    }
}

internal sealed class LoadingCache<TKey, TValue> : Cache<TKey, TValue>, ILoadingCache<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private readonly Func<TKey, TValue> _loader;
    private readonly Func<TKey, TValue, TValue> _reload;
    private readonly Func<
        IReadOnlyCollection<TKey>,
        IReadOnlyDictionary<TKey, TValue>
    >? _bulkLoader;

    internal LoadingCache(
        CacheEngine<TKey, TValue> engine,
        Func<TKey, TValue> loader,
        Func<TKey, TValue, TValue>? reload = null,
        Func<IReadOnlyCollection<TKey>, IReadOnlyDictionary<TKey, TValue>>? bulkLoader = null
    )
        : base(engine)
    {
        _loader = loader;
        _reload = reload ?? Reload;
        _bulkLoader = bulkLoader;
    }

    private TValue Reload(TKey key, TValue _) => _loader(key);

    /// <summary>Gets a value, invoking the fixed synchronous loader when absent.</summary>
    public TValue Get(TKey key) => Engine.GetOrAdd(key, _loader, _reload);

    /// <summary>Gets all requested values with the fixed loader.</summary>
    public IReadOnlyDictionary<TKey, TValue> GetAll(IEnumerable<TKey> keys) =>
        Engine.GetAll(keys, _loader, _reload, _bulkLoader);

    /// <summary>Reloads or loads a key without converting an async loader to sync code.</summary>
    public Task<TValue> RefreshAsync(TKey key, CancellationToken cancellationToken = default) =>
        Engine.RefreshSyncAsync(key, _loader, _reload, cancellationToken);
}

internal class AsyncCache<TKey, TValue>(CacheEngine<TKey, TValue> engine)
    : CacheEntries<TKey, TValue>(engine),
        IAsyncCache<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    public bool TryGetTask(TKey key, [NotNullWhen(true)] out Task<TValue>? valueTask) =>
        Engine.TryGetTask(key, out valueTask);

    public ValueTask<TValue> GetOrAddAsync(
        TKey key,
        Func<TKey, CancellationToken, Task<TValue>> valueFactory,
        CancellationToken cancellationToken = default
    ) => Engine.GetAsync(key, valueFactory, cancellationToken);

    public void PutTask(TKey key, Task<TValue> valueTask) => Engine.PutTask(key, valueTask);

    public AsyncCacheDictionary<TKey, TValue> AsDictionary() => new(Engine);

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return Engine.DisposeAsync();
    }
}

internal sealed class AsyncLoadingCache<TKey, TValue>
    : AsyncCache<TKey, TValue>,
        IAsyncLoadingCache<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private readonly Func<TKey, CancellationToken, Task<TValue>> _loader;
    private readonly Func<TKey, TValue, CancellationToken, Task<TValue>> _reload;
    private readonly Func<
        IReadOnlyCollection<TKey>,
        CancellationToken,
        Task<IReadOnlyDictionary<TKey, TValue>>
    >? _bulkLoader;

    internal AsyncLoadingCache(
        CacheEngine<TKey, TValue> engine,
        Func<TKey, CancellationToken, Task<TValue>> loader,
        Func<TKey, TValue, CancellationToken, Task<TValue>>? reload = null,
        Func<
            IReadOnlyCollection<TKey>,
            CancellationToken,
            Task<IReadOnlyDictionary<TKey, TValue>>
        >? bulkLoader = null
    )
        : base(engine)
    {
        _loader = loader;
        _reload = reload ?? ReloadAsync;
        _bulkLoader = bulkLoader;
    }

    private Task<TValue> ReloadAsync(TKey key, TValue _, CancellationToken cancellationToken) =>
        _loader(key, cancellationToken);

    /// <summary>Gets a value, invoking the fixed asynchronous loader when absent.</summary>
    public ValueTask<TValue> GetAsync(TKey key, CancellationToken cancellationToken = default) =>
        Engine.GetAsync(key, _loader, _reload, cancellationToken);

    /// <summary>Reloads or loads a key and observes the shared refresh result.</summary>
    public ValueTask<TValue> RefreshAsync(
        TKey key,
        CancellationToken cancellationToken = default
    ) => Engine.RefreshAsync(key, _loader, _reload, cancellationToken);

    /// <summary>Gets and loads a sequence of keys.</summary>
    public ValueTask<IReadOnlyDictionary<TKey, TValue>> GetAllAsync(
        IEnumerable<TKey> keys,
        CancellationToken cancellationToken = default
    ) => Engine.GetAllAsync(_loader, _reload, _bulkLoader, keys, cancellationToken);
}
