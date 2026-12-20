using LoadingCache.Maintenance;
using LoadingCache.Notifications;

namespace LoadingCache;

internal sealed record CacheEngineOptions<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    internal int? MaximumSize { get; init; }
    internal long? MaximumWeight { get; init; }
    internal int? MaximumResidentCount { get; init; }
    internal Func<TKey, TValue, long>? Weigher { get; init; }

    // Used exclusively by the manual lease-owning facade. This callback only
    // retires its internal ownership token; it never executes user code.
    internal Action<TValue>? OnValueRetired { get; init; }
    internal int? MaxConcurrentLoads { get; set; }
    internal int? MaxPendingLoadKeys { get; set; }
    internal int? MaximumBulkKeys { get; set; }

    // Direct/internal engines remain conservative unless their facade rules out
    // bulk loading or in-place refresh of a timed entry.
    internal bool SupportsBulkLoading { get; init; } = true;
    internal bool SupportsRefresh { get; init; } = true;
    internal bool WeakKeys { get; set; }
    internal bool WeakValues { get; set; }
    internal TimeSpan? ExpireAfterWrite { get; set; }
    internal TimeSpan? ExpireAfterAccess { get; set; }
    internal TimeSpan? RefreshAfterWrite { get; set; }
    internal TimeSpan? LoadTimeout { get; set; }
    internal TimeSpan RefreshFailureBackoff { get; set; } = TimeSpan.FromSeconds(1);
    internal IExpiry<TKey, TValue>? Expiry { get; set; }
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;
    internal bool RecordStatistics { get; set; }
    internal bool EnableExpirationScheduler { get; set; }
    internal bool EnableCoarseExpirationChecks { get; set; }
    internal TimeSpan? MemoryPressureSamplingInterval { get; set; }
    internal double MemoryPressureThreshold { get; set; } = 0.9;
    internal double MemoryPressureTrimFraction { get; set; } = 0.1;
    internal int MemoryPressureMaximumTrimCount { get; set; } = 256;
    internal IMemoryPressureSource MemoryPressureSource { get; set; } =
        GcMemoryPressureSource.Instance;
    internal IEqualityComparer<TKey>? Comparer { get; set; }
    internal LoadingCacheTestHooks? TestHooks { get; init; }
    internal IMaintenanceScheduler? MaintenanceScheduler { get; init; }
    internal int MaintenanceMaxPasses { get; init; } = 32;

    // Null selects the production default: a lazily allocated first stripe, up to a bounded
    // power-of-two table derived from the processor count. Tests can set both values explicitly.
    internal int? MaintenanceReadStripeCount { get; init; }
    internal int? MaintenanceReadStripeCapacity { get; init; }

    // An explicit bound applies to both the serial FIFO and all
    // concurrent batches combined.
    internal int? MaintenanceWriteBufferCapacity { get; init; }

    // M5 diagnostics. Public builder methods map directly to these fields;
    // the engine keeps callbacks behind a bounded, lock-outside dispatcher.
    internal Action<RemovalNotification<TKey, TValue>>? RemovalListener { get; set; }
    internal Action<RemovalNotification<TKey, TValue>>? EvictionListener { get; set; }
    internal int NotificationCapacity { get; set; } = 1024;
    internal bool EnableMetrics { get; set; }
    internal string? MetricsName { get; set; }
    internal INotificationScheduler? NotificationScheduler { get; init; }
}
