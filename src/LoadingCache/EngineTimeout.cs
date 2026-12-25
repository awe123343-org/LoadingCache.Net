using LoadingCache.Diagnostics;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private bool PrepareDeadline(Flight flight, ref CancellationToken token)
    {
        try
        {
            var deadline = new FlightTimeoutState(this, flight, _timeProvider.GetTimestamp());
            flight.Deadline = deadline;
            if (flight is AsyncFlight)
            {
                deadline.WorkCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                // A provider can time out and dispose the CTS inside CreateTimer.
                token = deadline.WorkCancellation.Token;
            }
            ArmFlightTimeout(deadline);
            return true;
        }
        catch (Exception exception)
        {
            CompleteFailure(flight, exception);
            return false;
        }
    }

    private void ArmFlightTimeout(FlightTimeoutState deadline)
    {
        Flight flight = deadline.Flight;
        TimeSpan due = ClampTimerDueTime(TimeSpan.FromTicks(_loadTimeoutTicks));
        ITimer CreateTimer() =>
            _timeProvider.CreateTimer(
                static state => ((FlightTimeoutState)state!).Fire(),
                deadline,
                due,
                Timeout.InfiniteTimeSpan
            );

        ITimer timer;
        if (ExecutionContext.IsFlowSuppressed())
            timer = CreateTimer();
        else
        {
            using (ExecutionContext.SuppressFlow())
                timer = CreateTimer();
        }

        bool dispose = false;
        using (EnterFlight(flight))
        {
            if (
                _disposed != 0
                || flight.IsRetired
                || Volatile.Read(ref flight.TerminalClaimed) != 0
            )
            {
                deadline.DetachTimer();
                dispose = true;
            }
            else
            {
                deadline.Timer = timer;
            }
        }

        if (dispose)
        {
            DisposeFlightTimeoutTimer(timer);
        }
    }

    private void OnFlightTimeout(FlightTimeoutState deadline)
    {
        Flight flight = deadline.Flight;
        ITimer? timer;
        CancellationTokenSource? cancellation;
        bool removeExpired = false;
        bool reattached = false;
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();

        using (EnterFlight(flight, 1))
        {
            if (
                _disposed != 0
                || flight.IsRetired
                || Volatile.Read(ref flight.TerminalClaimed) != 0
            )
            {
                return;
            }

            TimeSpan elapsed = _timeProvider.GetElapsedTime(
                deadline.StartTimestamp,
                _timeProvider.GetTimestamp()
            );
            TimeSpan timeout = TimeSpan.FromTicks(_loadTimeoutTicks);
            if (elapsed < timeout)
            {
                timer = deadline.Timer;
                timer?.Change(ClampTimerDueTime(timeout - elapsed), Timeout.InfiniteTimeSpan);

                return;
            }

            if (Interlocked.CompareExchange(ref flight.TerminalClaimed, 1, 0) != 0)
            {
                return;
            }

            Entry? refreshEntry = flight.Mapping;
            bool ownsRefresh =
                flight.IsRefresh
                && refreshEntry is not null
                && IsCurrentRefreshFlightLocked(refreshEntry, flight);

            Volatile.Write(ref flight.PublishRevoked, 1);
            timer = deadline.DetachTimer();
            cancellation = deadline.WorkCancellation;
            deadline.WorkCancellation = null;
            deadline.CancellationPending = cancellation is not null;
            deadline.NotificationPending = true;

            if (ownsRefresh)
            {
                lock (refreshEntry!.Sync)
                {
                    if (ReferenceEquals(refreshEntry.RefreshFlight, flight))
                    {
                        refreshEntry.RefreshFlight = null;
                        refreshEntry.RecordRefreshFailure(_timeProvider.GetTimestamp());
                        removeExpired = IsExpiredForRemovalLocked(
                            refreshEntry,
                            _timeProvider.GetTimestamp()
                        );
                    }
                }

                if (removeExpired)
                {
                    RemoveExpiredEntryLocked(refreshEntry);
                }
                else
                {
                    reattached = ReattachPolicyLocked(refreshEntry);
                }
            }
            else if (!flight.IsRefresh)
            {
                RemoveCurrentEntryLocked(flight);
            }

            RecordCounter(CacheCounterKind.LoadTimeouts);
            if (flight.IsRefresh)
            {
                if (TryRecordFlightDuration(flight))
                {
                    RecordCounter(CacheCounterKind.RefreshFailures);
                }
            }
            else
            {
                TryRecordFlightDuration(flight);
            }
        }

        evictionScope.Dispatch();
        if (reattached)
            RearmAfterRefreshFailure();

        DisposeFlightTimeoutTimer(timer);

        if (cancellation is not null)
        {
            deadline.CancellationTask = CancelAndDisposeAsync(deadline, cancellation);
        }

        try
        {
            CompleteTimeoutPromise(flight);
        }
        finally
        {
            using (EnterFlight(flight))
            {
                deadline.NotificationPending = false;
            }

            RetireFlight(flight);
        }
    }

    private void CompleteTimeoutPromise(Flight flight)
    {
        var exception = new TimeoutException("The cache loading flight exceeded its deadline.");
        FailBulkFlight(flight, exception);
        try
        {
            InvokeHook(_testHooks?.BeforeCompletion);
            flight.SetError(exception);
        }
        catch (Exception hookException)
        {
            flight.SetError(hookException);
        }
    }

    private async Task CancelAndDisposeAsync(
        FlightTimeoutState deadline,
        CancellationTokenSource cancellation
    )
    {
        try
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Cancellation callbacks are user code.  Their failure must not
            // become an unobserved task fault or affect cache ownership.
        }
        finally
        {
            cancellation.Dispose();
            using (EnterFlight(deadline.Flight))
            {
                deadline.CancellationPending = false;
            }

            // Cancellation cleanup is part of the flight's reservation
            // lifetime.  This call only finalizes the flight when the
            // underlying loader has also been observed to finish.
            RetireFlight(deadline.Flight);
        }
    }

    private void DisposeFlightTimeoutTimer(ITimer? timer)
    {
        try
        {
            timer?.Dispose();
        }
        catch
        {
            // A provider's cleanup failure must not replace the selected loader
            // outcome or leave a timeout promise pending. This records the failed
            // attempt; it cannot guarantee that the provider released its resource.
            RecordCounter(CacheCounterKind.TimerDisposalFailures);
        }
    }

    // The timer callback and the retirement owner share one state object.
    // Only a flight with a configured timeout needs any of these fields.
    private sealed class FlightTimeoutState(
        CacheEngine<TKey, TValue> owner,
        Flight flight,
        long started
    )
    {
        internal Flight Flight { get; } = flight;
        internal long StartTimestamp { get; } = started;
        internal ITimer? Timer;
        internal CancellationTokenSource? WorkCancellation;
        internal bool CancellationPending;
        internal bool NotificationPending;
        internal bool CleanupStarted;
        internal bool CleanupCompleted;

        // Root cache-owned cancellation until retirement, including asynchronous callbacks.
        internal Task? CancellationTask;

        // A live deadline must still signal a detached waiter. Once disarmed,
        // an uncooperative backend must not retain the whole cache through it.
        private CacheEngine<TKey, TValue>? _owner = owner;

        internal void Fire() => Volatile.Read(ref _owner)?.OnFlightTimeout(this);

        internal ITimer? DetachTimer()
        {
            Volatile.Write(ref _owner, null);
            ITimer? timer = Timer;
            Timer = null;
            return timer;
        }
    }
}
