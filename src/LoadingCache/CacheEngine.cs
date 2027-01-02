using LoadingCache.Diagnostics;
using LoadingCache.Expiration;
using LoadingCache.Maintenance;
using LoadingCache.Policy;
using LoadingCache.ReferenceStorage;

namespace LoadingCache;

/// <summary>
/// The four cache personalities share mapping and flight ownership.
/// Key owners publish exact mapping identities. A single maintenance
/// owner reconciles them with the global eviction policy.
/// </summary>
internal sealed partial class CacheEngine<TKey, TValue> : IDisposable
    where TKey : notnull
    where TValue : notnull
{
    private readonly EntryStore _entries;
    private readonly object _gate = new();
    private readonly Func<TKey, TValue, long>? _weigher;
    private readonly Action<TValue>? _onValueRetired;
    private readonly int _maxConcurrentLoads;
    private readonly bool _supportsBulkLoading;
    private Durations _durations;
    private readonly long _accessTouchToleranceCap;
    private readonly long _loadTimeoutTicks;
    private readonly long _refreshFailureBackoffTicks;
    private readonly IExpiry<TKey, TValue>? _expiry;
    private readonly TimeProvider _timeProvider;
    private readonly CoarseExpirationClock? _coarseExpirationClock;
    private readonly bool _requiresReadTime;
    private readonly bool _useAtomicResidentReads;
    private readonly bool _useUntimedResidentWrites;
    private readonly bool _canReplaceUnderEntry;
    private readonly bool _useFixedResidentReads;
    private readonly bool _immutableWeakReads;
    private readonly bool _useFixedWriteSnapshots;
    private readonly bool _hasAutomaticRefresh;
    private readonly bool _deferWriteMaintenance;

    // Every write of these configurations is due for maintenance at once.
    private readonly bool _assistImmediateWrites;
    private readonly bool _recordStatistics;
    private readonly ITimer? _expirationTimer;
    private readonly MemoryPressureController<TKey, TValue>? _memoryPressureController;
    private readonly object _expirationTimerGate = new();
    private readonly FixedExpirationIndex? _fixedExpiration;
    private readonly bool _hasExpiration;
    private TimerWheel<VariableOrRefreshEntry>? _expirationWheel;
    private readonly long _expirationOriginTimestamp;
    private ulong _expirationNow;

    // The clock sample behind _expirationNow. One policy pass uses it throughout.
    private long _expirationTimestamp;
    private int _expirationTimerRunning;
    private int _expirationTimerRearmRequested;
    private readonly FixedAlarm? _fixedAlarm;
    private const int ExpirationAdvanceBudget = 128;
    private const long NormalizedExpirationTickMilliseconds = 1;
    private readonly LoadingCacheTestHooks? _testHooks;
    private readonly WindowTinyLfuEnginePolicy _policy;
    private readonly MaintenanceCoordinator _maintenanceCoordinator;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly TaskCompletionSource<object?> _disposeCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Logical call chains may outlive the engine. The opaque token
    // identifies this cache without retaining it or its key comparer.
    internal LoadChainContext<TKey> LoadChain { get; }
    private readonly WeakReference<CacheEngine<TKey, TValue>> _observationOwner;

    private PolicyOwner _epoch = new();
    private int _disposed;
    private int _shutdownCancellationCompleted;
    private int _shutdownSourceDisposed;

    private enum ExpirationKind
    {
        Access,
        Write,
        Refresh,
        Variable,
    }

    internal CacheEngine(CacheEngineOptions<TKey, TValue> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options is { WeakKeys: true, Comparer: not null })
        {
            throw new ArgumentException(
                "Weak keys use identity equality and cannot use a custom comparer.",
                nameof(options)
            );
        }

        _weakKeys = options.WeakKeys;
        _weakValues = options.WeakValues;
        Comparer = _weakKeys
            ? ReferenceIdentityComparer<TKey>.Instance
            : options.Comparer ?? EqualityComparer<TKey>.Default;
        LoadChain = new LoadChainContext<TKey>(Comparer);
        _observationOwner = new WeakReference<CacheEngine<TKey, TValue>>(this);

        if (_weakKeys && typeof(TKey).IsValueType)
        {
            throw new ArgumentException("Weak keys require a reference type.", nameof(options));
        }

        if (_weakValues && typeof(TValue).IsValueType)
        {
            throw new ArgumentException("Weak values require a reference type.", nameof(options));
        }

        if (options.MaximumSize is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaximumSize must be positive.");
        }

        if (options.MaximumWeight is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "MaximumWeight must be positive."
            );
        }

        if (options.MaximumSize is not null && options.MaximumWeight is not null)
        {
            throw new ArgumentException(
                "MaximumSize and MaximumWeight are mutually exclusive.",
                nameof(options)
            );
        }

        if (options.MaximumWeight is not null && options.MaximumResidentCount is null)
        {
            throw new ArgumentException(
                "A weighted cache must also configure MaximumResidentCount.",
                nameof(options)
            );
        }

        if (options.MaximumResidentCount is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "MaximumResidentCount must be positive."
            );
        }

        if (options.MaximumWeight is not null && options.Weigher is null)
        {
            throw new ArgumentException(
                "A weighted cache must configure a weigher.",
                nameof(options)
            );
        }

        if (options.MaximumSize is null && options.MaximumWeight is null)
        {
            throw new ArgumentException(
                "A cache must configure MaximumSize or MaximumWeight.",
                nameof(options)
            );
        }

        if (options.MaxConcurrentLoads is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "MaxConcurrentLoads must be positive."
            );
        }

        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        if (options.MemoryPressureSamplingInterval is { } pressureInterval)
        {
            ArgumentNullException.ThrowIfNull(options.MemoryPressureSource);
            MemoryPressureController<TKey, TValue>.ValidateOptions(
                pressureInterval,
                options.MemoryPressureThreshold,
                options.MemoryPressureTrimFraction,
                options.MemoryPressureMaximumTrimCount
            );
        }
        ValidateDuration(options.ExpireAfterWrite, nameof(options.ExpireAfterWrite));
        ValidateDuration(options.ExpireAfterAccess, nameof(options.ExpireAfterAccess));
        ValidateDuration(options.RefreshAfterWrite, nameof(options.RefreshAfterWrite));
        ValidateDuration(options.LoadTimeout, nameof(options.LoadTimeout));
        ValidateDuration(options.RefreshFailureBackoff, nameof(options.RefreshFailureBackoff));
        if (
            options.Expiry is not null
            && (options.ExpireAfterWrite.HasValue || options.ExpireAfterAccess.HasValue)
        )
        {
            throw new ArgumentException(
                "Variable expiration cannot be combined with fixed expiration.",
                nameof(options)
            );
        }

        _weigher = options.Weigher;
        _onValueRetired = options.OnValueRetired;
        // Unset limits use the counter's representational ceiling, not a configured quota.
        // No storage is allocated from this value.
        _maxConcurrentLoads = options.MaxConcurrentLoads ?? int.MaxValue;
        _supportsBulkLoading = options.SupportsBulkLoading;
        (_bulkPendingKeyLimit, _bulkInputKeyLimit, _fallbackInputLimit) = ValidateBulkLimits(
            _maxConcurrentLoads,
            options.MaxPendingLoadKeys,
            options.MaximumBulkKeys
        );
        _loadTimeoutTicks = options.LoadTimeout?.Ticks ?? -1;
        _refreshFailureBackoffTicks = options.RefreshFailureBackoff.Ticks;
        _expiry = options.Expiry;
        _timeProvider = options.TimeProvider;
        _hasAutomaticRefresh = options.RefreshAfterWrite.HasValue;
        _durations = CreateDurations(
            options.ExpireAfterWrite?.Ticks ?? -1,
            options.ExpireAfterAccess?.Ticks ?? -1,
            options.RefreshAfterWrite?.Ticks ?? -1
        );
        // The policy view exposes only features enabled at construction, so a cache without
        // these policies cannot acquire a read-side clock dependency through policy mutation.
        _hasExpiration =
            options.Expiry is not null
            || options.ExpireAfterWrite.HasValue
            || options.ExpireAfterAccess.HasValue;
        _requiresReadTime = _hasExpiration || _hasAutomaticRefresh;
        _useAtomicResidentReads =
            !_requiresReadTime
            && options is { WeakKeys: false, WeakValues: false, OnValueRetired: null }
            && Entry.SupportsAtomicStrongValue;
        // Without refresh or a clock, every ready weak mapping is
        // immutable. Replacement always installs a new identity.
        _immutableWeakReads =
            (_weakKeys || _weakValues)
            && !_requiresReadTime
            && !options.SupportsRefresh
            && options.OnValueRetired is null;
        _useFixedResidentReads =
            (
                _hasAutomaticRefresh
                || options.ExpireAfterWrite.HasValue
                || options.ExpireAfterAccess.HasValue
            )
            // TTI with automatic refresh requires an exact touch.
            && (!_hasAutomaticRefresh || options.ExpireAfterAccess is null)
            // Lock-free access touches race locked plain reads, atomic only on 64-bit.
            && (options.ExpireAfterAccess is null || Environment.Is64BitProcess)
            && options
                is { Expiry: null, WeakKeys: false, WeakValues: false, OnValueRetired: null };
        _useFixedWriteSnapshots =
            _useFixedResidentReads && (options.SupportsRefresh || _hasAutomaticRefresh);
        _accessTouchToleranceCap =
            _useFixedResidentReads && options.ExpireAfterAccess.HasValue
                ? _timeProvider.TimestampFrequency / 1_000
                : 0;
        _coarseExpirationClock =
            options.EnableCoarseExpirationChecks
            && _useFixedResidentReads
            && !_hasAutomaticRefresh
            && options.ExpireAfterAccess is null
                ? options.TestHooks?.CoarseExpirationClock ?? CoarseExpirationClock.Shared
                : null;
        _recordStatistics = options.RecordStatistics;
        _testHooks = options.TestHooks;
        int processorStripes = ProcessorStripeCount();
        int maintenanceReadStripeCount = options.MaintenanceReadStripeCount ?? processorStripes;
        int maintenanceReadStripeCapacity = options.MaintenanceReadStripeCapacity ?? 64;
        bool enableColdStart = CanUseColdStartPolicy(options);
        _deferWriteMaintenance =
            options
                is {
                    MaintenanceScheduler: null,
                    MaximumWeight: null,
                    ExpireAfterWrite: null,
                    ExpireAfterAccess: null,
                    Expiry: null,
                    EnableExpirationScheduler: false,
                    RemovalListener: null,
                    EvictionListener: null,
                };
        _assistImmediateWrites = !_deferWriteMaintenance && options.MaintenanceScheduler is null;
        // Fixed deadlines can share an earlier alarm across stripes.
        // A prompt variable wheel still needs the policy owner on each change.
        // A bulk loader still uses the coordinated directory. A Get for
        // just one key may start privately there too. A batch joining
        // that key promotes the same reservation into the shared registry.
        bool privateLoad =
            options
                is {
                    WeakKeys: false,
                    WeakValues: false,
                    OnValueRetired: null,
                    MaintenanceScheduler: null,
                }
            && (!options.EnableExpirationScheduler || (_hasExpiration && options.Expiry is null));
        // A replacement can publish a removal and an insertion under
        // the same key lock. Tiny or irregular internal buffers keep
        // their configured FIFO instead of rounding up their bound.
        int maximum = options.MaximumSize ?? options.MaximumResidentCount!.Value;
        int journalCapacity = options.MaintenanceWriteBufferCapacity
            ?? ConcurrentWriteCapacity(maximum);
        bool canStripe =
            journalCapacity >= 4 * MinimumStripeCount
            && System.Numerics.BitOperations.IsPow2(journalCapacity);
        _deferSyncFlight =
            privateLoad
            && (!options.EnableExpirationScheduler || canStripe)
            && _loadTimeoutTicks < 0
            && _testHooks?.AfterFlightInstalled is null;
        bool independent = privateLoad && !options.SupportsBulkLoading && canStripe;
        // A striped load can lend its eviction scope to the ready entry
        // until callbacks return. Timer handoff and coordinated eviction
        // still need a shared flight from the start.
        _deferAsyncFlight =
            _deferSyncFlight
            && !options.EnableExpirationScheduler
            && (options.EvictionListener is null || independent);
        int stripes = independent ? KeyStripeCount(journalCapacity, processorStripes) : 1;
        _stripeCapacity = independent ? journalCapacity / stripes : 0;
        _singleLoadLimit = independent
            ? Math.Min(_maxConcurrentLoads, _bulkPendingKeyLimit)
            : int.MaxValue;
        // An eviction listener observes the value at retirement. A
        // replacement itself is visible only to a removal listener.
        _useUntimedResidentWrites =
            !options.SupportsBulkLoading
            && !_requiresReadTime
            && (independent || options.EvictionListener is null)
            && options
                is {
                    WeakKeys: false,
                    WeakValues: false,
                    OnValueRetired: null,
                    RemovalListener: null,
                };
        // A fixed renewal moves the next visit forward. Only the value,
        // task view and timestamps change, all under the entry monitor.
        // Keep structural publication and victim retirement on the timed path.
        _canReplaceUnderEntry =
            _useUntimedResidentWrites
            || (
                independent
                && _useFixedResidentReads
                && !_hasAutomaticRefresh
                && (_useFixedWriteSnapshots || Entry.SupportsAtomicStrongValue)
                && !options.EnableExpirationScheduler
                && options.RemovalListener is null
                && ReferenceEquals(_timeProvider, TimeProvider.System)
            );
        // Configuration permits the shortcut. The stripe still validates
        // ownership independently before and after user code runs.
        _directPublication =
            independent
            && _deferSyncFlight
            && (_canReplaceUnderEntry || _expiry is not null)
            && !_hasAutomaticRefresh
            && options is { EnableExpirationScheduler: false, RemovalListener: null }
            && ReferenceEquals(_timeProvider, TimeProvider.System);
        // Server GC can afford fresh entries under concurrent pressure.
        // Use a small pool only on stripes still applying writes inline
        // after a whole eviction interval without a window hit.
        bool reusableExpiry =
            !_hasAutomaticRefresh && (_useFixedResidentReads || _expiry is not null);
        if (
            independent
            && (_useAtomicResidentReads || reusableExpiry)
            && Entry.SupportsAtomicStrongValue
            && Atomic<TKey>.Supported
        )
        {
            // The journal floor covers concurrent publishers even on a tiny
            // cache. Spare storage needs no floor. Budget at most N/8 in all.
            int budget = maximum / (8 * stripes);
            _reuseColdEntriesOnly =
                _testHooks?.SpareCapacity is null && System.Runtime.GCSettings.IsServerGC;
            if (_reuseColdEntriesOnly)
                budget = Math.Min(8, budget);
            _spareCapacity = Math.Min(_stripeCapacity, _testHooks?.SpareCapacity ?? budget);
        }
        _entries = new EntryStore(_weakKeys, Comparer, stripes, _spareCapacity != 0);
        if (!independent)
            InitializeStripes();
        if (_recordStatistics || options.EnableMetrics)
        {
            _counters = new StripedCacheCounters();
        }

        _policy = new WindowTinyLfuEnginePolicy(
            options.MaximumWeight ?? options.MaximumSize!.Value,
            options.MaximumResidentCount ?? options.MaximumSize,
            RemoveEvictedEntry,
            RequestPolicyMaintenance,
            options.TestHooks?.BeforePolicyMaintenance,
            options.TestHooks?.BeforeMaintenanceSignalClear,
            maintenanceReadStripeCount,
            maintenanceReadStripeCapacity,
            options.MaintenanceWriteBufferCapacity ?? DefaultWriteCapacity,
            owner: _epoch,
            coordinationGate: _gate,
            enableColdStart: enableColdStart,
            unitWeight: options.MaximumWeight is null && _weigher is null,
            counters: _counters,
            deferWriteMaintenance: _deferWriteMaintenance,
            readPacingClock: options.TestHooks?.ReadPacingClock
                ?? (
                    options.MaintenanceScheduler is null
                    && ReferenceEquals(_timeProvider, TimeProvider.System)
                        ? TimeProvider.System
                        : null
                )
        );
        _maintenanceCoordinator = new MaintenanceCoordinator(
            DrainPolicyMaintenance,
            options.MaintenanceScheduler,
            options.MaintenanceMaxPasses,
            DrainRejectedPolicyWrites
        );
        Policy = new CachePolicyView(this, options.MaximumWeight.HasValue);

        if (_hasExpiration)
        {
            _expirationOriginTimestamp = _timeProvider.GetTimestamp();
            _oldestDictionaryWrite = _oldestDictionaryAccess = _expirationOriginTimestamp;
            _expirationTimestamp = _expirationOriginTimestamp;
            if (_expiry is not null)
                _expirationWheel = new TimerWheel<VariableOrRefreshEntry>();
            else
                _fixedExpiration = new FixedExpirationIndex(
                    options.ExpireAfterWrite.HasValue,
                    options.ExpireAfterAccess.HasValue
                );
            if (options.EnableExpirationScheduler)
            {
                if (_expiry is null)
                    _fixedAlarm = new FixedAlarm();
                _expirationTimer = CreateExpirationTimer();
            }
        }

        // A fixed alarm or listener can require a handoff after
        // publication. Diagnostics installs the listener below.
        _publishUnderKey = independent && _fixedAlarm is null && options.EvictionListener is null;

        if (options.MemoryPressureSamplingInterval is { } samplingInterval)
        {
            try
            {
                _memoryPressureController = new MemoryPressureController<TKey, TValue>(
                    this,
                    _timeProvider,
                    samplingInterval,
                    options.MemoryPressureThreshold,
                    options.MemoryPressureTrimFraction,
                    options.MemoryPressureMaximumTrimCount,
                    options.MemoryPressureSource
                );
            }
            catch
            {
                _expirationTimer?.Dispose();
                _maintenanceCoordinator.Dispose();
                _policy.Dispose();
                DisposeDiagnostics();
                _shutdownCts.Dispose();
                throw;
            }
        }

        // Publish diagnostics only after the policy, maintenance coordinator,
        // expiration state, and optional pressure timer are fully initialized.
        // A MeterListener can observe instruments synchronously during setup.
        try
        {
            InitializeDiagnostics(options);
        }
        catch
        {
            _memoryPressureController?.Dispose();
            _expirationTimer?.Dispose();
            _maintenanceCoordinator.Dispose();
            _policy.Dispose();
            DisposeDiagnostics();
            _shutdownCts.Dispose();
            throw;
        }
    }

    private static bool CanUseColdStartPolicy(CacheEngineOptions<TKey, TValue> options) =>
        options
            is {
                MaximumSize: not null,
                MaximumWeight: null,
                WeakKeys: false,
                WeakValues: false,
                ExpireAfterWrite: null,
                ExpireAfterAccess: null,
                Expiry: null,
                RefreshAfterWrite: null,
            };

    private static int ProcessorStripeCount()
    {
        int processorCount = Math.Max(1, Environment.ProcessorCount);
        int powerOfTwo = 1;
        while (powerOfTwo < processorCount && powerOfTwo <= 1 << 28)
        {
            powerOfTwo <<= 1;
        }

        return powerOfTwo > int.MaxValue >> 2 ? 1 << 30 : powerOfTwo << 2;
    }

    internal long EstimatedCount
    {
        get
        {
            ThrowIfDisposed();
            if (!_weakKeys && !_weakValues)
                return _entries.ResidentCount;

            // Weak configurations already use this owner for all mutations.
            // Do not count a live suffix twice while its buckets are moving.
            lock (_gate)
                return _entries.CountMaterialized();
        }
    }

    internal ICachePolicy<TKey, TValue> Policy { get; }

    internal long WindowMaximumForTesting
    {
        get
        {
            lock (_gate)
                return _policy.WindowMaximum;
        }
    }

    internal MaintenanceStatistics GetMaintenanceStatistics() =>
        _maintenanceCoordinator.GetStatistics();

    internal StripedReadBuffer<PolicyEntry> ReadBufferForTesting => _policy.ReadBufferForTesting;

    internal ReadBufferStatistics GetPolicyReadBufferStatistics() =>
        _policy.GetReadBufferStatistics();

    internal WriteBufferStatistics GetPolicyWriteBufferStatistics() => ChangesSnapshot();

    internal bool IsCoordinationLockHeldForTesting =>
        Monitor.IsEntered(_gate)
        || Monitor.IsEntered(_expirationTimerGate)
        || (
            HasKeyStripes
            && Volatile.Read(ref _stripes).Any(static stripe => Monitor.IsEntered(stripe))
        );

    internal IEqualityComparer<TKey> Comparer { get; }

    internal CacheStatistics GetStatistics()
    {
        ThrowIfDisposed();
        return GetStatisticsSnapshot(exposeCounters: _recordStatistics);
    }

    internal ValueTask DisposeAsync()
    {
        Dispose();
        return new ValueTask(_disposeCompletion.Task);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Flight[] flights;
        ITimer[] timeoutTimers;
        using (EnterExclusive())
        {
            Volatile.Write(ref _epoch, new PolicyOwner());
            ClearEntriesLocked();
            flights =
            [
                .. _stripes
                    .Where(static stripe => stripe.Active is not null)
                    .SelectMany(static stripe => stripe.Active!)
                    .Select(static item => item.Flight),
            ];
            timeoutTimers = DetachFlightTimeoutTimersLocked(flights);
        }

        _maintenanceCoordinator.Dispose();
        _policy.Dispose();
        _memoryPressureController?.Dispose();
        StopExpirationTimer();
        DisposeDiagnostics();

        foreach (Flight flight in flights)
        {
            if (!CompleteBulkDisposed(flight))
            {
                flight.SetDisposed();
            }
        }

        // A custom timer may block in Dispose. Terminal promises must be visible first.
        Volatile.Read(ref _writeMaintenanceBackstop)?.Dispose();
        Volatile.Read(ref _readMaintenanceBackstop)?.Dispose();
        DisposeFlightTimeoutTimers(timeoutTimers);

        _ = CancelShutdownAsync(_shutdownCts, _observationOwner);
        _disposeCompletion.TrySetResult(null);
    }

    internal void AssertInvariants()
    {
        using (EnterExclusive())
        {
            _policy.AssertInvariants();
            if (_stripeCapacity >= FullJournalThreshold)
            {
                int slots = _unclaimedSlots;
                foreach (var stripe in _stripes)
                {
                    int charged = stripe.Charged;
                    if (
                        stripe.Borrowed < 0
                        || (!stripe.Buffered && stripe.Borrowed != 0)
                        || charged < 0
                        || charged > stripe.Changes.Length
                        || charged > stripe.Dedicated + stripe.Borrowed
                    )
                        throw new InvalidOperationException("Invalid journal reservation.");
                    slots += stripe.Borrowed;
                }
                if (_unclaimedSlots < 0 || slots != _stripes.Length * SharedSlotsPerStripe)
                    throw new InvalidOperationException("Inconsistent shared journal budget.");
            }
            WriteBufferStatistics writes = ChangesSnapshot();
            if (
                writes.Queued > writes.Capacity
                || (
                    writes.Enqueued < long.MaxValue
                    && writes.Enqueued
                        != writes.Dequeued
                            + writes.Queued
                            + writes.DroppedClear
                            + writes.DroppedShutdown
                )
            )
                throw new InvalidOperationException("Unaccounted policy write.");
            bool quiescent = writes.Queued == 0;
            AssertExpirationInvariantsLocked(quiescent);
            int mappedResidents = 0;
            int reserved = 0;
            int privateRunning = _stripes.Sum(static stripe => stripe.Executing);
            int privateLoads = _stripes.Sum(static stripe => stripe.Reserved);
            int running = privateRunning;
            int executing = 0;
            foreach (Entry entry in _entries.Snapshot())
            {
                if (entry.Generation < 0 || entry.Retired)
                    throw new InvalidOperationException(
                        "A retired entry remained in the directory."
                    );
                if (entry.Epoch != _epoch)
                {
                    throw new InvalidOperationException(
                        "An entry from a retired epoch remained in the current state."
                    );
                }

                if (Volatile.Read(ref entry.IsReady))
                {
                    if (!entry.PolicyDetached)
                    {
                        mappedResidents++;
                        if (
                            quiescent
                            && (
                                entry.Node is not { IsAlive: true } node
                                || !ReferenceEquals(node.Value, entry)
                            )
                        )
                            throw new InvalidOperationException(
                                "A quiescent resident mapping has no live policy node."
                            );
                    }
                    if (entry.Flight is { IsRefresh: false } || entry.IsPrivateLoadRunning)
                    {
                        throw new InvalidOperationException(
                            "A resident entry retained a flight ownership record."
                        );
                    }
                }
                else if (entry.IsPrivateLoadRunning)
                    executing++;
                else if (
                    entry.Flight is not { IsRefresh: false } current
                    || ForHash(current.RegistryHash).Active is not { } active
                    || (uint)current.RegistryIndex >= (uint)active.Count
                    || !ReferenceEquals(active[current.RegistryIndex].Flight, current)
                    || (
                        GetBulkGroup(current) is null
                        && !ReferenceEquals(MappingLocked(current), entry)
                    )
                )
                {
                    throw new InvalidOperationException(
                        "A loading entry lost its flight ownership record."
                    );
                }
            }

            if (quiescent && mappedResidents != _policy.ResidentCount)
                throw new InvalidOperationException(
                    "Quiescent mapping and policy membership differ."
                );
            if (mappedResidents != _entries.ResidentCount)
            {
                throw new InvalidOperationException("Resident count differs from ready mappings.");
            }

            foreach (var stripe in _stripes)
            {
                int spares = 0;
                for (var spare = stripe.Spare; spare is not null; spare = (Entry?)spare.Next)
                {
                    if (
                        ++spares > _spareCapacity
                        || spare.Epoch != _epoch
                        || !ReferenceEquals(ForHash(spare.Hash), stripe)
                        || !spare.IsEmptySpare
                    )
                        throw new InvalidOperationException("Invalid spare entry.");
                }
                if (spares != stripe.SpareCount)
                    throw new InvalidOperationException(
                        "Spare count differs from the stripe list."
                    );

                if (stripe.Active is null)
                    continue;
                int index = 0;
                foreach (var (flight, _) in stripe.Active)
                {
                    if (
                        flight.RegistryIndex != index++
                        || !ReferenceEquals(ForHash(flight.RegistryHash), stripe)
                    )
                        throw new InvalidOperationException("A flight lost its registry position.");
                    if (flight.Executing)
                        running++;
                    reserved++;
                }
            }

            int pending = PendingLoadKeyCountLocked();
            if (
                running != RunningLoadCount
                || privateLoads != privateRunning
                || executing > privateRunning
                || ReservationCountLocked > _maxConcurrentLoads
                || (_singleLoadLimit != int.MaxValue && _claimedLoads != ReservationCountLocked)
                || _bulkGroupCount < 0
                || _bulkGroupCount > reserved
                || _bulkPendingKeyCount < 0
                || pending < 0
                || pending > _bulkPendingKeyLimit
            )
            {
                throw new InvalidOperationException(
                    "The cache load permit invariant was violated."
                );
            }
        }
    }

    // A cancellation callback may never return. Keep its source alive,
    // but do not root the disposed engine or unrelated flights through an
    // async state machine. As with a pending backend, a live owner still
    // coordinates disposal of its token source with the last retirement.
    private static async Task CancelShutdownAsync(
        CancellationTokenSource source,
        WeakReference<CacheEngine<TKey, TValue>> owner
    )
    {
        try
        {
            await source.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Cancellation callbacks are user code. Observe their failures.
        }
        if (owner.TryGetTarget(out var engine))
            engine.FinishShutdownCancellation();
    }

    private void FinishShutdownCancellation()
    {
        using (EnterExclusive())
        {
            _shutdownCancellationCompleted = 1;
            if (!TryClaimShutdownSourceLocked())
                return;
        }
        _shutdownCts.Dispose();
    }

    private static ITimer[] DetachFlightTimeoutTimersLocked(Flight[] flights)
    {
        if (flights.Length == 0)
        {
            return [];
        }

        var timers = new List<ITimer>(flights.Length);
        foreach (Flight flight in flights)
        {
            if (flight.Deadline?.DetachTimer() is { } timer)
            {
                timers.Add(timer);
            }
        }

        return [.. timers];
    }

    private void DisposeFlightTimeoutTimers(ITimer[] timers)
    {
        foreach (ITimer timer in timers)
        {
            DisposeFlightTimeoutTimer(timer);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, nameof(LoadingCache));
    }

    private void ThrowIfDisposedLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, nameof(LoadingCache));
    }

    private static void InvokeHook(Action? hook)
    {
        hook?.Invoke();
    }

    private void RecordHit()
    {
        RecordCounter(CacheCounterKind.Hits);
    }

    private void RecordMiss()
    {
        RecordCounter(CacheCounterKind.Misses);
    }

    private void RecordCoalescedWaiter()
    {
        RecordCounter(CacheCounterKind.CoalescedWaiters);
    }
}
