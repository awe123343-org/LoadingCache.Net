namespace LoadingCache.Notifications;

/// <summary>
/// Captures a bounded FIFO of removals and delivers each accepted batch on one worker.
/// </summary>
/// <remarks>
/// Producers use only the inbox. The worker trades its empty queue for the inbox
/// under both locks, in delivery-to-inbox order. A snapshot therefore sees each
/// event in exactly one queue, executing, or settled. No scheduler or handler
/// runs under either lock.
/// </remarks>
internal sealed class BoundedNotificationDispatcher<TNotification> : IDisposable
{
    private const int SmallBatchSize = 8;

    private sealed class Inbox
    {
        internal Queue<TNotification> Pending = new();
        internal bool Scheduled;
        internal bool Disposed;
        internal long Enqueued;
        internal long DroppedFull;
        internal long DroppedShutdown;
    }

    private readonly object _delivery = new();
    private readonly Inbox _inbox = new();
    private Queue<TNotification> _batch = new();
    private readonly int _capacity;
    private readonly Action<TNotification> _handler;
    private readonly INotificationScheduler _scheduler;
    private readonly Action _drainCallback;
    private readonly Action? _afterDrainReleaseHook;

    private bool _handlerRunning;
    private long _invoked;
    private long _delivered;
    private long _handlerFailures;
    private long _droppedSchedule;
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
        _handler = handler;
        _scheduler = scheduler ?? ThreadPoolNotificationScheduler.Instance;
        _drainCallback = Drain;
        _afterDrainReleaseHook = afterDrainReleaseHook;
    }

    internal bool TryEnqueue(TNotification notification, bool underCacheLock = false)
    {
        lock (_inbox)
        {
            if (_inbox.Disposed)
            {
                _inbox.DroppedShutdown = SaturatingIncrement(_inbox.DroppedShutdown);
                return false;
            }
            if (_inbox.Pending.Count == _capacity)
            {
                _inbox.DroppedFull = SaturatingIncrement(_inbox.DroppedFull);
                return false;
            }

            _inbox.Pending.Enqueue(notification);
            _inbox.Enqueued = SaturatingIncrement(_inbox.Enqueued);
            if (_inbox.Scheduled)
                return true;
            _inbox.Scheduled = true;
        }

        return ScheduleDrain(underCacheLock);
    }

    internal CacheNotificationStatistics GetStatistics()
    {
        lock (_delivery)
            lock (_inbox)
            {
                return new CacheNotificationStatistics(
                    (int)Math.Min(int.MaxValue, (long)_inbox.Pending.Count + _batch.Count),
                    _inbox.Disposed,
                    _handlerRunning,
                    _inbox.Enqueued,
                    _invoked,
                    _delivered,
                    _handlerFailures,
                    _inbox.DroppedFull,
                    _droppedSchedule,
                    _inbox.DroppedShutdown,
                    _scheduleRejections
                );
            }
    }

    public void Dispose()
    {
        lock (_delivery)
            lock (_inbox)
            {
                if (_inbox.Disposed)
                    return;

                _inbox.Disposed = true;
                DropQueuedLocked(ref _inbox.DroppedShutdown);
            }
    }

    private bool ScheduleDrain(bool underCacheLock)
    {
        if (TrySchedule(underCacheLock))
            return true;

        lock (_delivery)
            lock (_inbox)
            {
                _scheduleRejections = SaturatingIncrement(_scheduleRejections);
                if (_inbox.Scheduled)
                    DropQueuedLocked(ref _droppedSchedule);
            }
        return false;
    }

    private bool TrySchedule(bool underCacheLock)
    {
        try
        {
            // Only the built-in scheduler is guaranteed to queue asynchronously
            // without capturing the request. Custom schedulers can run inline.
            if (_scheduler is ThreadPoolNotificationScheduler)
                return _scheduler.TrySchedule(_drainCallback);
            if (underCacheLock)
                return ThreadPool.UnsafeQueueUserWorkItem(
                    static owner => owner.ScheduleDrain(underCacheLock: false),
                    this,
                    preferLocal: true
                );
            if (ExecutionContext.IsFlowSuppressed())
                return _scheduler.TrySchedule(_drainCallback);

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

    private void Drain()
    {
        bool settling = false;
        bool failed = false;
        while (true)
        {
            bool coalesce = false;
            TNotification notification;
            lock (_delivery)
            {
                // The current handler owns the next dequeue. A duplicate
                // scheduler callback cannot take over while it runs.
                if (settling)
                {
                    _handlerRunning = false;
                    if (failed)
                        _handlerFailures = SaturatingIncrement(_handlerFailures);
                    else
                        _delivered = SaturatingIncrement(_delivered);
                }
                else if (_handlerRunning)
                {
                    return;
                }

                if (_batch.Count == 0)
                {
                    if (!TakeBatchLocked())
                        break;
                    coalesce =
                        settling
                        && _batch.Count < SmallBatchSize
                        && _capacity >= SmallBatchSize
                        && Environment.ProcessorCount > 1;
                }
                notification = _batch.Dequeue();
                _handlerRunning = true;
                _invoked = SaturatingIncrement(_invoked);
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

            // Fast handlers can trade queues with a writer on every removal.
            // Give it one bounded pause to fill the inbox on a small refill.
            // Neither lock is held. A one-off notification never spins.
            if (coalesce)
                Thread.SpinWait(32);
        }
        _afterDrainReleaseHook?.Invoke();
    }

    private bool TakeBatchLocked()
    {
        lock (_inbox)
        {
            if (_inbox.Pending.Count == 0)
            {
                _inbox.Scheduled = false;
                return false;
            }

            (_batch, _inbox.Pending) = (_inbox.Pending, _batch);
            return true;
        }
    }

    private void DropQueuedLocked(ref long counter)
    {
        _inbox.Scheduled = false;
        counter = SaturatingAdd(SaturatingAdd(counter, _batch.Count), _inbox.Pending.Count);
        _batch.Clear();
        _inbox.Pending.Clear();
    }

    private static long SaturatingIncrement(long value) =>
        value == long.MaxValue ? value : value + 1;

    private static long SaturatingAdd(long left, int right) =>
        right >= long.MaxValue - left ? long.MaxValue : left + right;
}
