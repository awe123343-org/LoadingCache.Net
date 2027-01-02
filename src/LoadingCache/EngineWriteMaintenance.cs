using LoadingCache.Diagnostics;
using LoadingCache.Maintenance;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private MaintenanceBackstop? _writeMaintenanceBackstop;
    private MaintenanceBackstop? _readMaintenanceBackstop;
    private int _previousImmediateWriter;

    private void FlushPolicyChanges()
    {
        if (HasKeyStripes)
            DrainChanges();
        else
            _policy.FlushWrites();
    }

    internal void CleanUp() => CleanUpCore(assistExpiration: false);

    private void CleanUpCore(bool assistExpiration)
    {
        ThrowIfDisposed();
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        bool more;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            FlushPolicyChanges();
            CleanUpCollectedReferencesLocked();
            more = CleanUpExpirationLocked();

            _policy.RequestReadDrain(explicitCleanup: true);
        }

        if (assistExpiration && more)
            ContinueFixedExpiration();

        MaintenanceCleanupResult cleanup = _maintenanceCoordinator.CleanUp();
        if (cleanup.FallbackRequired)
        {
            DrainRejectedPolicyWrites();
        }

        evictionScope.Dispatch();
        RequestExpirationTimer(refreshBounds: true);
    }

    private bool RequestPolicyMaintenance()
    {
        MaintenanceRequestResult result = _maintenanceCoordinator.Request();
        if (result != MaintenanceRequestResult.ScheduleRejected)
        {
            return false;
        }

        // A rejected scheduler must not turn a resident hit into an unbounded
        // drain loop. One coordinator invocation already has its own bounded
        // pass budget; a remaining lossy read batch is retried by a later hit
        // or explicit CleanUp.
        _policy.RequestReadDrain();
        MaintenanceCleanupResult cleanup = _maintenanceCoordinator.CleanUp();
        if (cleanup.FallbackRequired)
        {
            DrainRejectedPolicyWrites();
        }
        return cleanup.FallbackRequired;
    }

    // Called by mutation scopes only after releasing their coordination locks.
    // An inline/rejected scheduler must never dispatch a callback beneath an
    // outer engine lock. A nested internal step leaves the request to its owner.
    private void CompletePolicyWriteBoundary(bool force = false)
    {
        if (
            Volatile.Read(ref _disposed) != 0
            || !_policy.HasPendingWrites
            || Monitor.IsEntered(_gate)
            || Monitor.IsEntered(_expirationTimerGate)
        )
        {
            return;
        }

        if (_evictionListener is not null)
        {
            // Preserve synchronous eviction delivery before this operation's
            // promise/return. Events stay in its existing scope and FIFO batch.
            lock (_gate)
            {
                if (_disposed == 0)
                {
                    _policy.FlushWrites();
                }
            }
        }
        else if (
            _assistImmediateWrites
            && !_policy.WriteMaintenanceRequested
            && IsRepeatedWriter()
            && Monitor.TryEnter(_gate)
        )
        {
            // A worker would need the gate that this writer has just released
            // and its next write wants, so run the first pass here. Several
            // writers leave their batch to one worker.
            bool remaining;
            try
            {
                remaining = _disposed == 0 && _policy.HasPendingWrites && _policy.CleanUp();
            }
            finally
            {
                Monitor.Exit(_gate);
            }
            if (
                remaining
                && _maintenanceCoordinator.Request() == MaintenanceRequestResult.ScheduleRejected
            )
            {
                DrainRejectedPolicyWrites();
            }
        }
        else if (!force && _policy.ShouldDeferWriteMaintenance && _maintenanceCoordinator.IsIdle)
        {
            DeferPolicyWriteMaintenance();
        }
        else if (
            _policy.TryRequestWriteMaintenance()
            && _maintenanceCoordinator.Request() == MaintenanceRequestResult.ScheduleRejected
        )
        {
            DrainRejectedPolicyWrites();
        }
    }

    // A racy batching hint. It conveys no right to publish or retire an entry.
    private bool IsRepeatedWriter()
    {
        int writer = Environment.CurrentManagedThreadId;
        if (_previousImmediateWriter == writer)
            return true;
        _previousImmediateWriter = writer;
        return false;
    }

    private void DrainRejectedPolicyWrites()
    {
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope(
            completePolicyWrites: false
        );
        lock (_gate)
        {
            if (_disposed == 0)
            {
                FlushPolicyChanges();
            }
        }
        _policy.ResetReadMaintenanceSignalAfterFallback();
        evictionScope.Dispatch();
    }

    private bool DrainPolicyMaintenance()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope(
            completePolicyWrites: false
        );
        bool moreWork;
        bool defer;
        lock (_gate)
        {
            bool replayedWrites = HasKeyStripes && _disposed == 0 && DrainChanges();
            defer = _disposed == 0 && _policy.ShouldPaceReadsLocked();
            int reads = 0;
            moreWork = !defer && _disposed == 0 && _policy.CleanUp(replayedWrites, out reads);
            if (!replayedWrites && reads > 0)
                _fixedExpiration?.RepairAfterReads(reads);
        }

        if (defer)
        {
            return !TryArmMaintenance(ref _readMaintenanceBackstop, reads: true);
        }

        evictionScope.Dispatch();
        InvokeHook(_testHooks?.AfterPolicyMaintenance);
        return moreWork;
    }

    private void DeferPolicyWriteMaintenance()
    {
        if (!TryArmMaintenance(ref _writeMaintenanceBackstop, reads: false))
        {
            // Timer-provider failure cannot make reliable progress depend on later traffic.
            DrainRejectedPolicyWrites();
        }
    }

    private bool TryArmMaintenance(ref MaintenanceBackstop? slot, bool reads)
    {
        MaintenanceBackstop? backstop = Volatile.Read(ref slot);
        if (backstop is null)
        {
            var clock = (reads ? _testHooks?.ReadPacingClock : _testHooks?.WritePacingClock)
                ?? TimeProvider.System;
            var created = new MaintenanceBackstop(this, clock, reads);
            backstop = Interlocked.CompareExchange(ref slot, created, null) ?? created;
        }

        // Disposal may have observed a null holder before this producer installed it.
        if (Volatile.Read(ref _disposed) != 0)
        {
            backstop.Dispose();
            return true;
        }

        return backstop.TryArm();
    }

    private sealed class MaintenanceBackstop(
        CacheEngine<TKey, TValue> owner,
        TimeProvider timeProvider,
        bool reads
    ) : IDisposable
    {
        private const int Idle = 0;
        private const int Armed = 1;
        private const int Disabled = 2;
        private const int Disposed = 3;

        // Keep the immutable delay shared instead of adding a TimeSpan to every backstop; owner and timer state remain instance-owned.
        // ReSharper disable once StaticMemberInGenericType
        private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(1);
        private readonly WeakReference<CacheEngine<TKey, TValue>> _owner = new(owner);
        private ITimer? _timer;
        private int _state;

        internal bool TryArm()
        {
            int state = Volatile.Read(ref _state);
            // Keep these measured state gates in order before CAS; disabled owners must not arm timers (ADR 0013).
            // ReSharper disable once MergeIntoLogicalPattern, ConvertIfStatementToSwitchStatement
            if (state == Armed || state == Disposed)
                return true;
            if (state == Disabled)
                return false;
            state = Interlocked.CompareExchange(ref _state, Armed, Idle);
            if (state != Idle)
                return state != Disabled;

            try
            {
                ITimer? timer = Volatile.Read(ref _timer);
                if (timer is null)
                {
                    // Only the idle-to-armed winner creates a timer. Start it inactive so an
                    // eager provider callback before installation cannot consume this arm.
                    timer = CreateTimer();
                    Volatile.Write(ref _timer, timer);
                    if (Volatile.Read(ref _state) == Disposed)
                    {
                        DisposeTimer(Interlocked.Exchange(ref _timer, null));
                        return true;
                    }
                }

                // Provider code and a synchronous callback both run outside cache locks.
                // Later producers observe Armed and never postpone this deadline.
                if (timer.Change(Delay, Timeout.InfiniteTimeSpan))
                    return true;
            }
            catch (Exception)
            {
                // The caller resumes bounded maintenance without depending on another timer.
            }

            int observed;
            do
            {
                observed = Volatile.Read(ref _state);
                if (observed == Disposed)
                    return true;
            } while (Interlocked.CompareExchange(ref _state, Disabled, observed) != observed);
            DisposeTimer(Interlocked.Exchange(ref _timer, null));
            return false;
        }

        private ITimer CreateTimer()
        {
            if (ExecutionContext.IsFlowSuppressed())
                return Create();

            using (ExecutionContext.SuppressFlow())
                return Create();

            ITimer Create() =>
                timeProvider.CreateTimer(
                    static state => ((MaintenanceBackstop)state!).OnTimer(),
                    this,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan
                );
        }

        private void OnTimer()
        {
            if (Volatile.Read(ref _timer) is null || !_owner.TryGetTarget(out var cache))
                return;
            if (!reads && cache.HasKeyStripes)
            {
                using SynchronousEvictionScope evictionScope =
                    cache.BeginSynchronousEvictionScope();
                // Keep the deadline claimed while waiting behind a busy
                // policy owner. Disarm before acquiring any published tail.
                lock (cache._gate)
                {
                    cache._testHooks?.BeforeWriteDeadlineDrain?.Invoke();
                    if (
                        Interlocked.CompareExchange(ref _state, Idle, Armed) == Armed
                        && cache._disposed == 0
                    )
                        cache.DrainChanges();
                }
                return;
            }

            // A racing producer can arm the next deadline before the
            // coordinator runs. Redundant requests are coalesced there.
            if (Interlocked.CompareExchange(ref _state, Idle, Armed) != Armed)
                return;
            if (!reads)
                cache.CompletePolicyWriteBoundary(force: true);
            else if (cache.RequestPolicyMaintenance())
                cache._policy.ResetReadMaintenanceSignalAfterFallback();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _state, Disposed);
            DisposeTimer(Interlocked.Exchange(ref _timer, null));
        }

        private void DisposeTimer(ITimer? timer)
        {
            try
            {
                timer?.Dispose();
            }
            catch (Exception)
            {
                // A provider cleanup failure is secondary, as for flight timeout timers.
                if (_owner.TryGetTarget(out CacheEngine<TKey, TValue>? cache))
                    cache.RecordCounter(CacheCounterKind.TimerDisposalFailures);
            }
        }
    }
}
