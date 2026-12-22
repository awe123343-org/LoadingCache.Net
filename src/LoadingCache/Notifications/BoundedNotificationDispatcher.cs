namespace LoadingCache.Notifications;

/// <summary>
/// Dispatches notifications through one handler with a bounded FIFO backlog.
/// </summary>
/// <typeparam name="TNotification">The notification payload type.</typeparam>
/// <remarks>
/// This is an internal infrastructure primitive for removal and eviction events. It does not
/// dispose payload values and does not promise exactly-once delivery. A successfully enqueued
/// item is invoked at most once; queue-full, scheduling-rejection, and shutdown policies may drop
/// it. The handler always runs outside the dispatcher lock.
/// </remarks>
internal sealed class BoundedNotificationDispatcher<TNotification> : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<TNotification> _queue;
    private readonly int _capacity;
    private readonly Action<TNotification> _handler;
    private readonly INotificationScheduler _scheduler;
    private readonly Action _drainCallback;
    private readonly Action? _afterDrainReleaseHook;

    private bool _drainScheduled;
    private bool _drainActive;
    private bool _handlerRunning;
    private bool _disposed;
    private long _enqueued;
    private long _invoked;
    private long _delivered;
    private long _handlerFailures;
    private long _droppedFull;
    private long _droppedSchedule;
    private long _droppedShutdown;
    private long _scheduleRejections;

    internal BoundedNotificationDispatcher(
        int capacity,
        Action<TNotification> handler,
        INotificationScheduler? scheduler = null,
        Action? afterDrainReleaseHook = null
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentNullException.ThrowIfNull(handler);

        _capacity = capacity;
        _queue = new Queue<TNotification>(capacity);
        _handler = handler;
        _scheduler = scheduler ?? ThreadPoolNotificationScheduler.Instance;
        _drainCallback = Drain;
        _afterDrainReleaseHook = afterDrainReleaseHook;
    }

    /// <summary>
    /// Attempts to admit one notification without waiting for the handler.
    /// </summary>
    /// <returns>
    /// <see langword="true" /> when the item was admitted to the bounded FIFO; otherwise it was
    /// dropped because the dispatcher is disposed, full, or unable to schedule its drain.
    /// </returns>
    internal bool TryEnqueue(TNotification notification) =>
        Enqueue(new ReadOnlySpan<TNotification>(in notification)) == 1;

    /// <summary>Admits a prefix of the given notifications and drops the rest.</summary>
    /// <returns>The number admitted.</returns>
    internal int Enqueue(ReadOnlySpan<TNotification> notifications)
    {
        bool shouldSchedule = false;
        int admitted;
        lock (_gate)
        {
            if (_disposed)
            {
                _droppedShutdown = SaturatingAdd(_droppedShutdown, notifications.Length);
                return 0;
            }

            admitted = Math.Min(notifications.Length, _capacity - _queue.Count);
            _droppedFull = SaturatingAdd(_droppedFull, notifications.Length - admitted);
            foreach (TNotification notification in notifications[..admitted])
                _queue.Enqueue(notification);
            _enqueued = SaturatingAdd(_enqueued, admitted);
            if (admitted != 0 && !_drainScheduled)
            {
                _drainScheduled = true;
                shouldSchedule = true;
            }
        }

        if (!shouldSchedule || TryScheduleWithoutContextCapture())
        {
            return admitted;
        }

        RejectScheduledBatch();
        return 0;
    }

    /// <summary>
    /// Gets a consistent snapshot of queue, delivery, failure, and drop counters.
    /// </summary>
    internal NotificationDispatchStatistics GetStatistics()
    {
        lock (_gate)
        {
            return new NotificationDispatchStatistics(
                _queue.Count,
                _disposed,
                _handlerRunning,
                _enqueued,
                _invoked,
                _delivered,
                _handlerFailures,
                _droppedFull,
                _droppedSchedule,
                _droppedShutdown,
                _scheduleRejections
            );
        }
    }

    /// <summary>
    /// Stops admission and drops queued notifications without waiting for a running user handler.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _drainScheduled = false;
            DropQueuedLocked(ref _droppedShutdown);
        }
    }

    private bool TryScheduleWithoutContextCapture()
    {
        try
        {
            if (ExecutionContext.IsFlowSuppressed())
            {
                return _scheduler.TrySchedule(_drainCallback);
            }

            using (ExecutionContext.SuppressFlow())
            {
                return _scheduler.TrySchedule(_drainCallback);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void RejectScheduledBatch()
    {
        lock (_gate)
        {
            _scheduleRejections = SaturatingIncrement(_scheduleRejections);
            if (!_drainScheduled)
            {
                return;
            }

            _drainScheduled = false;
            DropQueuedLocked(ref _droppedSchedule);
        }
    }

    private void Drain()
    {
        bool ownsActiveDrain;
        lock (_gate)
        {
            if (_drainActive)
            {
                return;
            }

            _drainActive = true;
            ownsActiveDrain = true;
        }

        // Each lock both settles the previous handler call and takes the next
        // event, so a drain meets its producer once per event.
        bool settling = false;
        bool failed = false;
        try
        {
            while (true)
            {
                TNotification notification = default!;
                Action? afterDrainReleaseHook = null;
                bool shouldReturn = false;
                lock (_gate)
                {
                    if (settling)
                    {
                        _handlerRunning = false;
                        if (failed)
                            _handlerFailures = SaturatingIncrement(_handlerFailures);
                        else
                            _delivered = SaturatingIncrement(_delivered);
                    }
                    if (_disposed)
                    {
                        _drainScheduled = false;
                        DropQueuedLocked(ref _droppedShutdown);
                        _drainActive = false;
                        ownsActiveDrain = false;
                        shouldReturn = true;
                    }
                    else if (_queue.Count == 0)
                    {
                        _drainScheduled = false;
                        afterDrainReleaseHook = _afterDrainReleaseHook;
                        _drainActive = false;
                        ownsActiveDrain = false;
                        shouldReturn = true;
                    }
                    else
                    {
                        notification = _queue.Dequeue();
                        _handlerRunning = true;
                        _invoked = SaturatingIncrement(_invoked);
                    }
                }

                if (shouldReturn)
                {
                    afterDrainReleaseHook?.Invoke();
                    return;
                }

                settling = true;
                try
                {
                    _handler(notification);
                    failed = false;
                }
                catch (Exception)
                {
                    failed = true;
                }
            }
        }
        finally
        {
            if (ownsActiveDrain)
            {
                lock (_gate)
                {
                    _drainActive = false;
                }
            }
        }
    }

    private void DropQueuedLocked(ref long counter)
    {
        counter = SaturatingAdd(counter, _queue.Count);
        _queue.Clear();
    }

    private static long SaturatingIncrement(long value) =>
        value == long.MaxValue ? value : value + 1;

    private static long SaturatingAdd(long left, int right) =>
        right >= long.MaxValue - left ? long.MaxValue : left + right;
}
