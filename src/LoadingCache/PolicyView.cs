using System.Diagnostics.CodeAnalysis;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    // The enabled policies are fixed at construction. Views read current
    // values from the engine, including changes made through other views.
    private sealed class CachePolicyView(CacheEngine<TKey, TValue> engine, bool weighted)
        : ICachePolicy<TKey, TValue>
    {
        public IEvictionPolicy<TKey, TValue> Eviction { get; } =
            new EngineEvictionView(engine, weighted);

        public IFixedExpirationPolicy<TKey>? ExpireAfterAccess { get; } =
            engine._durations.Access < 0
                ? null
                : new FixedExpirationView(engine, ExpirationKind.Access);

        public IFixedExpirationPolicy<TKey>? ExpireAfterWrite { get; } =
            engine._durations.Write < 0
                ? null
                : new FixedExpirationView(engine, ExpirationKind.Write);

        public IFixedExpirationPolicy<TKey>? RefreshAfterWrite { get; } =
            engine._durations.Refresh < 0
                ? null
                : new FixedExpirationView(engine, ExpirationKind.Refresh);

        public IVariableExpirationPolicy<TKey>? VariableExpiration { get; } =
            engine._expiry is null ? null : new VariableExpirationView(engine);

        public MemoryPressureStatistics? MemoryPressureStatistics =>
            engine.GetPublicMemoryPressureStatistics();

        public bool TryGetQuietly(TKey key, [MaybeNullWhen(false)] out TValue value) =>
            engine.TryGetQuietly(key, out value);
    }

    private sealed class FixedExpirationView(CacheEngine<TKey, TValue> engine, ExpirationKind kind)
        : IFixedExpirationPolicy<TKey>
    {
        public TimeSpan Duration =>
            TimeSpan.FromTicks(Volatile.Read(ref engine._durations).Ticks(kind));

        public void SetDuration(TimeSpan duration) => engine.SetFixedDuration(kind, duration);

        public TimeSpan? GetExpiresAfter(TKey key) => engine.GetExpiresAfter(key, kind);

        public TimeSpan? AgeOf(TKey key) => engine.GetAgeOf(key, kind);
    }

    private sealed class VariableExpirationView(CacheEngine<TKey, TValue> engine)
        : IVariableExpirationPolicy<TKey>
    {
        public TimeSpan? GetExpiresAfter(TKey key) =>
            engine.GetExpiresAfter(key, ExpirationKind.Variable);

        public TimeSpan? AgeOf(TKey key) => engine.GetAgeOf(key, ExpirationKind.Variable);

        public bool SetExpiresAfter(TKey key, TimeSpan duration) =>
            engine.SetVariableExpiresAfter(key, duration);
    }
}
