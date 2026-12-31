using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using LoadingCache.Diagnostics;
using LoadingCache.Maintenance;
using LoadingCache.Notifications;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private readonly StripedCacheCounters? _counters;
    private EngineMetrics? _metrics;
    private BoundedNotificationDispatcher<RemovalNotification<TKey, TValue>>? _listenerDispatcher;
    private Action<RemovalNotification<TKey, TValue>>? _evictionListener;
    private List<RemovalNotification<TKey, TValue>>? _largeEvictionBatch;
    private bool _observesRemovals;

    [ThreadStatic]
    private static EvictionScope? _currentEvictionScope;

    [ThreadStatic]
    private static EvictionScope? _spareEvictionScope;

    private void InitializeDiagnostics(CacheEngineOptions<TKey, TValue> options)
    {
        _evictionListener = options.EvictionListener;
        if (options.RemovalListener is not null || _evictionListener is not null)
        {
            if (options.NotificationCapacity <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "NotificationCapacity must be positive."
                );
            }

            _observesRemovals = true;
            if (options.RemovalListener is not null)
            {
                _listenerDispatcher = new BoundedNotificationDispatcher<
                    RemovalNotification<TKey, TValue>
                >(
                    options.NotificationCapacity,
                    options.RemovalListener,
                    options.NotificationScheduler
                );
            }
        }

        if (options.EnableMetrics)
        {
            _metrics = new EngineMetrics(options.MetricsName, GetMetricsSnapshot, () =>
                RunningLoadCount
            );
        }
    }

    // Unlike the executing-load gauge, this includes reserved automatic refreshes which have
    // not started, and revoked flights from an older mapping or epoch. A caller must stop new
    // producers before using zero reservations as a quiescence boundary.
    internal bool HasActiveFlights => ReservedLoadCount != 0;

    internal int ReservedLoadCount
    {
        get
        {
            using (EnterExclusive())
            {
                return ReservationCountLocked;
            }
        }
    }

    private int RunningLoadCount
    {
        get
        {
            int result = 0;
            foreach (var stripe in Volatile.Read(ref _stripes))
                result += Volatile.Read(ref stripe.Running);
            return result;
        }
    }

    // As with the bounded recent-hit set, only a diagnostics reader
    // scans the published slots. Normal hits never update a shared gauge.
    private int PendingChangeHits()
    {
        if (!HasKeyStripes)
            return 0;
        int hits = 0;
        foreach (var stripe in _stripes)
        {
            int head = Volatile.Read(ref stripe.Cut);
            int count = Math.Clamp(
                unchecked(Volatile.Read(ref stripe.Tail) - head),
                0,
                stripe.Changes.Length
            );
            for (int i = 0; i < count; i++)
            {
                if (
                    Volatile.Read(
                        ref stripe.Changes[unchecked(head + i) & (stripe.Changes.Length - 1)]
                    )
                        is { } entry
                    && !Volatile.Read(ref entry.Retired)
                    && Volatile.Read(ref entry.Observed) is < -1 and var observed
                    && PolicyEntry.ProtectedSlot(observed) < 0
                )
                    hits += PolicyEntry.Hits(observed);
            }
        }
        return hits;
    }

    private WriteBufferStatistics ChangesSnapshot()
    {
        lock (_gate)
        {
            var baseStats = _policy.GetWriteBufferStatistics();
            if (!HasKeyStripes)
                return baseStats;
            long offered = baseStats.Enqueued,
                applied = baseStats.Dequeued,
                full = baseStats.Full,
                discarded = baseStats.DroppedClear;
            int backlog = baseStats.Queued;
            foreach (var stripe in _stripes)
            {
                offered = SaturatingAdd(offered, Volatile.Read(ref stripe.Offered));
                applied = SaturatingAdd(applied, Volatile.Read(ref stripe.Applied));
                full = SaturatingAdd(full, Volatile.Read(ref stripe.Full));
                discarded = SaturatingAdd(discarded, Volatile.Read(ref stripe.Discarded));
                backlog += stripe.Backlog;
            }
            return new(
                baseStats.IsDisposed,
                _stripeCapacity * _entries.WriterCount,
                backlog,
                offered,
                applied,
                full,
                discarded,
                baseStats.DroppedShutdown
            );
        }
    }

    private CacheStatistics GetStatisticsSnapshot(bool exposeCounters)
    {
        CacheCounterSnapshot counters =
            exposeCounters && _counters is not null ? _counters.Snapshot() : default;
        ReadBufferStatistics readBuffer = _policy.GetReadBufferStatistics();
        WriteBufferStatistics writeBuffer = ChangesSnapshot();
        MaintenanceStatistics maintenance = _maintenanceCoordinator.GetStatistics();
        CacheNotificationStatistics notifications =
            exposeCounters && _listenerDispatcher is not null
                ? _listenerDispatcher.GetStatistics()
                : default;

        // The removal causes partition the evictions. Derive both totals
        // from this sample instead of updating redundant hot counters.
        long evictions = SaturatingAdd(
            counters[CacheCounterKind.MemoryPressureRemovals],
            SaturatingAdd(
                counters[CacheCounterKind.SizeRemovals],
                counters[CacheCounterKind.WeightRemovals]
            )
        );
        long evictedWeight = _weigher is not null
            ? counters[CacheCounterKind.EvictedWeight]
            : evictions;
        return new CacheStatistics(
            counters[CacheCounterKind.Hits],
            counters[CacheCounterKind.Misses],
            counters[CacheCounterKind.LoadsStarted],
            counters[CacheCounterKind.LoadSuccesses],
            counters[CacheCounterKind.LoadFailures],
            counters[CacheCounterKind.LoadCancellations],
            counters[CacheCounterKind.LoadTimeouts],
            counters[CacheCounterKind.CoalescedWaiters],
            evictions,
            RunningLoadCount,
            counters[CacheCounterKind.TotalLoadTimeTicks],
            counters[CacheCounterKind.BulkLoads],
            counters[CacheCounterKind.RefreshAttempts],
            counters[CacheCounterKind.RefreshSuccesses],
            counters[CacheCounterKind.RefreshFailures],
            counters[CacheCounterKind.RefreshSkipped],
            counters[CacheCounterKind.RefreshBackoff],
            counters[CacheCounterKind.LoadRejections],
            evictedWeight,
            counters[CacheCounterKind.Collected],
            counters[CacheCounterKind.ExplicitRemovals],
            counters[CacheCounterKind.ReplacedRemovals],
            counters[CacheCounterKind.ExpiredRemovals],
            counters[CacheCounterKind.ClearedRemovals],
            counters[CacheCounterKind.SizeRemovals],
            counters[CacheCounterKind.WeightRemovals],
            counters[CacheCounterKind.MemoryPressureRemovals],
            notifications.Dropped,
            SaturatingAdd(
                counters[CacheCounterKind.ListenerFailures],
                notifications.HandlerFailures
            ),
            SaturatingAdd(
                SaturatingAdd(readBuffer.Queued, writeBuffer.Queued),
                _policy.PendingRecentHits + PendingChangeHits()
            ),
            exposeCounters ? readBuffer.Dropped : 0,
            exposeCounters ? maintenance.ScheduleRejections : 0,
            exposeCounters
                ? SaturatingAdd(
                    maintenance.DrainFaults,
                    counters[CacheCounterKind.TimerDisposalFailures]
                )
                : 0,
            writeBuffer.Queued,
            exposeCounters ? writeBuffer.Full : 0
        );
    }

    private CacheStatistics GetMetricsSnapshot() => GetStatisticsSnapshot(exposeCounters: true);

    internal CacheNotificationStatistics GetNotificationStatistics() =>
        _listenerDispatcher?.GetStatistics()
        ?? default(CacheNotificationStatistics) with
        {
            IsDisposed = Volatile.Read(ref _disposed) != 0,
        };

    private void RecordCounter(CacheCounterKind kind, long delta = 1)
    {
        _counters?.Add(kind, delta);
    }

    private void RecordFlightStarted(Flight flight)
    {
        if (_counters is null)
        {
            return;
        }

        flight.LoadStartTimestamp = _timeProvider.GetTimestamp();
        Volatile.Write(ref flight.StatisticsStarted, true);
        RecordCounter(CacheCounterKind.LoadsStarted);
        if (flight.IsRefresh)
        {
            RecordCounter(CacheCounterKind.RefreshAttempts);
        }
    }

    private bool RecordFlightResult(Flight flight, CacheCounterKind outcome)
    {
        if (!TryRecordFlightDuration(flight))
        {
            return false;
        }

        RecordCounter(outcome);
        return true;
    }

    private bool TryRecordFlightDuration(Flight flight)
    {
        if (_counters is null)
        {
            return false;
        }

        if (!Volatile.Read(ref flight.StatisticsStarted))
        {
            return false;
        }

        if (Interlocked.Exchange(ref flight.StatisticsRecorded, 1) != 0)
        {
            return false;
        }

        RecordDuration(flight.LoadStartTimestamp);
        return true;
    }

    private void RecordDuration(long start, long? end = null)
    {
        try
        {
            long now = end ?? _timeProvider.GetTimestamp();
            TimeSpan elapsed = _timeProvider.GetElapsedTime(start, now);
            if (elapsed >= TimeSpan.Zero)
            {
                RecordCounter(CacheCounterKind.TotalLoadTimeTicks, elapsed.Ticks);
            }
        }
        catch
        {
            // A failing diagnostic clock must not alter the flight result.
        }
    }

    /// <summary>
    /// Creates the exact removal notification under structural ownership of the mapping.
    /// A policy eviction is captured by the current operation-owned scope, or returned to the
    /// caller for lock-outside dispatch when no scope is active. A removal-listener copy is
    /// admitted independently to the bounded asynchronous dispatcher. This keeps reliable
    /// eviction delivery separate from the intentionally lossy removal notification queue.
    /// </summary>
    private bool QueueRemovalNotificationLocked(
        Entry entry,
        RemovalCause cause,
        bool eviction,
        out RemovalNotification<TKey, TValue> synchronousEviction,
        bool omitValue = false
    )
    {
        synchronousEviction = default;

        if (entry.RemovalNotified)
        {
            return false;
        }

        if (!_observesRemovals)
        {
            return false;
        }

        entry.RemovalNotified = true;
        bool hasKey = entry.TryGetKey(out TKey? key);
        TValue? value = default;
        bool hasValue = !omitValue && entry.TryGetValue(out value);
        var notification = new RemovalNotification<TKey, TValue>(
            hasKey ? key : default,
            hasValue ? value : default,
            cause,
            entry.ResidentWeight
        );

        // The removal listener has an independent bounded delivery path.
        // Reliable eviction delivery must not depend on its queue.
        QueueRemovalLocked(notification);
        if (eviction && _evictionListener is not null)
        {
            EvictionScope? scope = _currentEvictionScope;
            if (scope is not null && ReferenceEquals(scope.Owner, this))
            {
                scope.Add(notification);
                return false;
            }

            synchronousEviction = notification;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Invokes one captured eviction callback after the caller has released engine/entry locks.
    /// Callback failures are observed in cache statistics and do not alter authoritative state.
    /// </summary>
    private void DispatchSynchronousEviction(RemovalNotification<TKey, TValue> notification)
    {
        Action<RemovalNotification<TKey, TValue>>? listener = _evictionListener;
        if (listener is null)
        {
            return;
        }

        try
        {
            // Let the context flow. Work that the listener waits for must see
            // the loads it runs under, or it could join one of them.
            listener(notification);
        }
        catch
        {
            RecordCounter(CacheCounterKind.ListenerFailures);
        }
    }

    private SynchronousEvictionScope BeginSynchronousEvictionScope(bool completePolicyWrites = true)
    {
        // Key stripes schedule their own writes at key release. Only the
        // coordinated configuration has a separate write FIFO.
        completePolicyWrites &= !HasKeyStripes;
        if (_evictionListener is null)
        {
            return new SynchronousEvictionScope(completePolicyWrites ? this : null, null);
        }

        // Most operations capture nothing. Keep one released scope per thread
        // instead of allocating for each of them.
        EvictionScope scope = _spareEvictionScope ?? new EvictionScope();
        _spareEvictionScope = null;
        scope.Owner = this;
        scope.Parent = _currentEvictionScope;
        _currentEvictionScope = scope;
        return new SynchronousEvictionScope(completePolicyWrites ? this : null, scope);
    }

    private sealed class EvictionScope
    {
        private const int MaxRetainedNotifications = 256;
        private const int MaxSharedBytes = 64 * 1024;
        private List<RemovalNotification<TKey, TValue>>? _notifications;

        internal CacheEngine<TKey, TValue>? Owner { get; set; }

        internal EvictionScope? Parent { get; set; }

        // A task view or refresh can arrive between the ready store
        // and the last synchronous callback. Only that observer needs
        // a promise. It transfers the pending reservation under the key.
        internal AsyncFlight? Observer { get; private set; }

        internal Task<TValue> GetTaskLocked(Entry entry)
        {
            System.Diagnostics.Debug.Assert(Monitor.IsEntered(Owner!.KeyOwner(entry.Hash)));
            if (Observer is null)
            {
                Observer = new AsyncFlight(entry.StrongKey, entry.Epoch, null)
                {
                    TerminalClaimed = 1,
                };
                Owner!.RegisterPrivateObserverLocked(entry, Observer);
            }
            return Observer.SharedTask;
        }

        // A callback can run other operations of this cache, which then use
        // scopes of their own. This one must not keep the cache alive.
        internal void Release()
        {
            Owner = null;
            Parent = null;
            Observer = null;
            _spareEvictionScope = this;
        }

        // A buffered size eviction has already detached these entries
        // from both the directory and policy. Their links can serve one
        // delivery. Drop each link before handing control to user code.
        private Entry? _first;
        private Entry? _last;
        private int _captured;

        private bool HasCopies => _notifications is { Count: > 0 };
        internal bool HasPending => _first is not null || HasCopies;

        // One ordinary notification changes the rest of this scope to
        // snapshots, preserving delivery order across both representations.
        internal bool TryCapture(Entry retired)
        {
            if (HasCopies || _captured == 3 * MaxConcurrentWriteCapacity)
                return false;
            retired.KeepIdentityLocked();
            retired.RemovalNotified = true;
            if (_last is { } previous)
                previous.Next = retired;
            else
                _first = retired;
            _last = retired;
            _captured++;
            return true;
        }

        // Stop after two journals. A final batch may carry up to a
        // third one. The hard limit above also covers unrelated drains.
        internal bool CanContinue(CacheEngine<TKey, TValue> owner) =>
            ReferenceEquals(Owner, owner)
            && _captured > 0
            && !HasCopies
            && _captured
                < 2
                    * Math.Min(
                        owner._stripeCapacity * owner._stripes.Length,
                        MaxConcurrentWriteCapacity
                    );

        internal void Add(RemovalNotification<TKey, TValue> notification) =>
            (
                _notifications ??= Interlocked.Exchange(ref Owner!._largeEvictionBatch, null) ?? []
            ).Add(notification);

        internal void Dispatch()
        {
            bool restore = ReferenceEquals(_currentEvictionScope, this);
            if (restore)
            {
                _currentEvictionScope = Parent;
            }

            if (_first is { } item)
            {
                _first = _last = null;
                _captured = 0;
                while (item is not null)
                {
                    var next = (Entry?)item.Next;
                    item.Next = null;
                    Owner!.DispatchSynchronousEviction(
                        new(
                            item.StrongKey,
                            item.ImmutableStrongValue,
                            RemovalCause.Size,
                            item.ResidentWeight
                        )
                    );
                    item = next;
                }
            }

            if (_notifications is { Count: > 0 } notifications)
            {
                _notifications = null;
                try
                {
                    foreach (RemovalNotification<TKey, TValue> notification in notifications)
                    {
                        Owner!.DispatchSynchronousEviction(notification);
                    }
                }
                finally
                {
                    notifications.Clear();
                    if (notifications.Capacity <= MaxRetainedNotifications)
                        _notifications ??= notifications;
                    // A drain can collect every stripe's victims. Share one
                    // cleared overflow list per cache instead of retaining
                    // a full journal on every producing thread. Return it
                    // only after all callbacks, including re-entry, finish.
                    else if (
                        notifications.Capacity <= MaxConcurrentWriteCapacity
                        && notifications.Capacity
                            <= MaxSharedBytes / Unsafe.SizeOf<RemovalNotification<TKey, TValue>>()
                    )
                        Interlocked.CompareExchange(
                            ref Owner!._largeEvictionBatch,
                            notifications,
                            null
                        );
                }
            }

            if (restore && ReferenceEquals(_currentEvictionScope, Parent))
            {
                _currentEvictionScope = this;
            }
        }
    }

    private readonly struct SynchronousEvictionScope(
        CacheEngine<TKey, TValue>? mutationOwner,
        EvictionScope? scope
    ) : IDisposable
    {
        internal EvictionScope? PendingDelivery => scope;
        internal bool HasPending => scope is not null && scope.HasPending;

        internal void Dispatch(bool force = false)
        {
            mutationOwner?.CompletePolicyWriteBoundary(force);
            scope?.Dispatch();
        }

        public void Dispose()
        {
            mutationOwner?.CompletePolicyWriteBoundary();
            if (scope is null)
            {
                return;
            }

            if (ReferenceEquals(_currentEvictionScope, scope))
            {
                _currentEvictionScope = scope.Parent;
            }

            // Dispose is the final safety net for exceptional/early-return paths. The scope is
            // detached before invoking user code, so callback re-entry cannot append to a batch
            // that is currently being drained.
            scope.Dispatch();
            scope.Release();
        }
    }

    private void QueueReplacementNotificationLocked(
        Flight flight,
        RefreshPublicationSnapshot previousSnapshot
    )
    {
        if (Interlocked.Exchange(ref flight.ReplacementNotificationRecorded, 1) != 0)
        {
            return;
        }

        QueueReplacementNotificationLocked(
            flight.Key,
            previousSnapshot.Value,
            previousSnapshot.Weight
        );
    }

    private void QueueReplacementNotificationLocked(TKey key, TValue value, long weight)
    {
        RecordRemovalCounter(RemovalCause.Replaced);
        if (_listenerDispatcher is null)
        {
            return;
        }

        var notification = new RemovalNotification<TKey, TValue>(
            key,
            value,
            RemovalCause.Replaced,
            weight
        );
        QueueRemovalLocked(notification);
    }

    private void QueueRemovalLocked(RemovalNotification<TKey, TValue> notification) =>
        _listenerDispatcher?.TryEnqueue(notification, underCacheLock: true);

    private void RecordRemovalCounter(RemovalCause cause)
    {
        CacheCounterKind? counter = cause switch
        {
            RemovalCause.Explicit => CacheCounterKind.ExplicitRemovals,
            RemovalCause.Replaced => CacheCounterKind.ReplacedRemovals,
            RemovalCause.Expired => CacheCounterKind.ExpiredRemovals,
            RemovalCause.Cleared => CacheCounterKind.ClearedRemovals,
            RemovalCause.Size => CacheCounterKind.SizeRemovals,
            RemovalCause.Weight => CacheCounterKind.WeightRemovals,
            RemovalCause.MemoryPressure => CacheCounterKind.MemoryPressureRemovals,
            RemovalCause.Collected => CacheCounterKind.Collected,
            _ => null,
        };

        if (counter.HasValue)
        {
            RecordCounter(counter.Value);
        }
    }

    private void DisposeDiagnostics()
    {
        _listenerDispatcher?.Dispose();
        _metrics?.Dispose();
    }

    private sealed class EngineMetrics : IDisposable
    {
        private readonly Meter _meter;
        private readonly string _cacheName;

        internal EngineMetrics(
            string? name,
            Func<CacheStatistics> snapshot,
            Func<long> inFlightLoads
        )
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(inFlightLoads);
            _cacheName = string.IsNullOrWhiteSpace(name) ? "default" : name;
            _meter = new Meter(CacheMetrics.MeterName, CacheMetrics.MeterVersion);

            try
            {
                _meter.CreateObservableCounter(
                    "loadingcache.requests",
                    () =>
                    {
                        CacheStatistics values = snapshot();
                        return new Measurement<long>[]
                        {
                            new(values.Hits, Tags("hit")),
                            new(values.Misses, Tags("miss")),
                        };
                    },
                    unit: "{request}",
                    description: "Cache requests by outcome."
                );
                _meter.CreateObservableCounter(
                    "loadingcache.loads",
                    () =>
                    {
                        CacheStatistics values = snapshot();
                        return new Measurement<long>[]
                        {
                            new(values.LoadsStarted, Tags("started")),
                            new(values.LoadSuccesses, Tags("success")),
                            new(values.LoadFailures, Tags("failure")),
                            new(values.LoadCancellations, Tags("cancelled")),
                            new(values.LoadTimeouts, Tags("timeout")),
                        };
                    },
                    unit: "{load}",
                    description: "Cache loader invocations by outcome."
                );
                _meter.CreateObservableGauge(
                    "loadingcache.inflight",
                    () =>
                        new Measurement<long>(
                            inFlightLoads(),
                            new KeyValuePair<string, object?>("cache.name", _cacheName)
                        ),
                    unit: "{load}",
                    description: "Current in-flight cache loads."
                );
                _meter.CreateObservableCounter(
                    "loadingcache.removals",
                    () =>
                    {
                        CacheStatistics values = snapshot();
                        return new Measurement<long>[]
                        {
                            new(values.ExplicitRemovals, CauseTags("explicit")),
                            new(values.ReplacedRemovals, CauseTags("replaced")),
                            new(values.ExpiredRemovals, CauseTags("expired")),
                            new(values.SizeRemovals, CauseTags("size")),
                            new(values.WeightRemovals, CauseTags("weight")),
                            new(values.ClearedRemovals, CauseTags("cleared")),
                            new(values.MemoryPressureRemovals, CauseTags("memory-pressure")),
                            new(values.Collected, CauseTags("collected")),
                        };
                    },
                    unit: "{removal}",
                    description: "Cache removals by cause."
                );
                _meter.CreateObservableCounter<double>(
                    "loadingcache.load.duration",
                    () =>
                    {
                        CacheStatistics values = snapshot();
                        return
                        [
                            new Measurement<double>(
                                values.TotalLoadTime.TotalSeconds,
                                new KeyValuePair<string, object?>("cache.name", _cacheName)
                            ),
                        ];
                    },
                    unit: "s",
                    description: "Aggregate cache loader duration."
                );
                _meter.CreateObservableGauge(
                    "loadingcache.writes.pending",
                    () =>
                        new Measurement<long>(
                            snapshot().WriteBufferBacklog,
                            new KeyValuePair<string, object?>("cache.name", _cacheName)
                        ),
                    unit: "{event}",
                    description: "Reliable policy writes awaiting maintenance."
                );
                _meter.CreateObservableCounter(
                    "loadingcache.writes.pressure",
                    () =>
                        new Measurement<long>(
                            snapshot().WriteBufferPressure,
                            new KeyValuePair<string, object?>("cache.name", _cacheName)
                        ),
                    unit: "{encounter}",
                    description: "Full write-buffer encounters requiring producer assistance."
                );
            }
            catch
            {
                _meter.Dispose();
                throw;
            }
        }

        private KeyValuePair<string, object?>[] Tags(string value) =>
            [new("cache.name", _cacheName), new("outcome", value)];

        private KeyValuePair<string, object?>[] CauseTags(string value) =>
            [new("cache.name", _cacheName), new("cause", value)];

        public void Dispose() => _meter.Dispose();
    }

    private static long SaturatingAdd(long left, long right) =>
        right >= long.MaxValue - left ? long.MaxValue : left + right;
}
