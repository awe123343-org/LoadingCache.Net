using System.Runtime.ExceptionServices;
using LoadingCache.Expiration;

namespace LoadingCache;

internal sealed partial class CacheEngine<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    private ITimer CreateExpirationTimer()
    {
        static void OnTimer(object? state)
        {
            ((CacheEngine<TKey, TValue>)state!).OnExpirationTimer();
        }

        if (ExecutionContext.IsFlowSuppressed())
        {
            // The provider reference is readonly; its thread-safe clock/timer API is used in both lock contexts.
            // ReSharper disable once InconsistentlySynchronizedField
            return _timeProvider.CreateTimer(
                OnTimer,
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );
        }

        using (ExecutionContext.SuppressFlow())
        {
            // The provider reference is readonly; its thread-safe clock/timer API is used in both lock contexts.
            // ReSharper disable once InconsistentlySynchronizedField
            return _timeProvider.CreateTimer(
                OnTimer,
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );
        }
    }

    private void RequestExpirationTimer(bool committingFlight = false)
    {
        if (_expirationTimer is not { } timer)
            return;

        if (_fixedAlarm is { } alarm)
        {
            // Copy the latest heads in policy order. A duration change
            // can rearm from this copy without acquiring the policy gate.
            lock (_gate)
            {
                lock (alarm)
                {
                    alarm.Write = _fixedExpiration!.OldestWrite;
                    alarm.Access = _fixedExpiration!.OldestAccess;
                }
            }
            RequestFixedTimer(alarm, committingFlight);
            return;
        }

        // Only advancing a variable wheel can create another batch of
        // notifications. Dispatch them after releasing both gates.
        using SynchronousEvictionScope evictionScope = BeginSynchronousEvictionScope();
        try
        {
            lock (_expirationTimerGate)
            {
                TimeSpan delay;
                lock (_gate)
                {
                    if (_disposed != 0)
                        return;
                    AdvanceExpirationLocked();
                    delay = GetTimerDelay(_expirationWheel!);
                }
                ArmExpirationTimer(timer, delay);
            }
        }
        finally
        {
            evictionScope.Dispatch();
        }
    }

    // Only the prompt scheduler needs this state. Its short lock protects
    // the head samples and the handoff, never a call to the time provider.
    private sealed class FixedAlarm
    {
        internal long? Write;
        internal long? Access;
        internal int Owners;
        internal bool Pending;
    }

    private void RequestFixedTimer(FixedAlarm alarm, bool committingFlight = false)
    {
        lock (alarm)
        {
            // A flight must observe its own timer failure before completing
            // its promise. Other writers and edits can leave a request for
            // the current owner without waiting for ITimer.Change.
            if (!committingFlight && alarm.Owners != 0)
            {
                alarm.Pending = true;
                return;
            }
            alarm.Owners++;
        }

        ExceptionDispatchInfo? failure = null;
        while (true)
        {
            long? write;
            long? access;
            lock (alarm)
            {
                alarm.Pending = false;
                write = alarm.Write;
                access = alarm.Access;
            }
            try
            {
                // ITimer supports concurrent Change and Dispose. Never
                // park a committing flight behind another submission.
                if (Volatile.Read(ref _disposed) == 0)
                    ArmExpirationTimer(_expirationTimer!, GetFixedTimerDelay(write, access));
            }
            catch (Exception error)
            {
                // A failed submission must not lose a concurrent request.
                failure ??= ExceptionDispatchInfo.Capture(error);
            }
            lock (alarm)
            {
                // Overlapping Change calls may take effect in either
                // order. The last owner resubmits the current heads.
                if (alarm.Owners > 1)
                    alarm.Pending = true;
                else if (alarm.Pending)
                    continue;
                alarm.Owners--;
                break;
            }
        }
        failure?.Throw();
    }

    private void ArmExpirationTimer(ITimer timer, TimeSpan delay)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Volatile.Read(ref _expirationTimerRunning) != 0)
        {
            Volatile.Write(ref _expirationTimerRearmRequested, 1);
            return;
        }

        InvokeHook(_testHooks?.BeforeExpirationTimerArm);
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposal won the race with a prompt re-arm.
        }
    }

    private void OnExpirationTimer()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _expirationTimerRunning, 1) != 0)
        {
            Volatile.Write(ref _expirationTimerRearmRequested, 1);
            return;
        }

        try
        {
            // A maintenance pass can discover a new earlier deadline while a
            // write races with the timer callback.  Re-arm at most once in the
            // same callback; the next timer tick handles another bounded pass.
            for (int pass = 0; pass < 2; pass++)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                Volatile.Write(ref _expirationTimerRearmRequested, 0);
                try
                {
                    CleanUp();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (Volatile.Read(ref _expirationTimerRearmRequested) == 0)
                {
                    break;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _expirationTimerRunning, 0);
            if (Volatile.Read(ref _disposed) == 0)
            {
                RequestExpirationTimer();
            }
        }
    }

    private static TimeSpan GetTimerDelay(TimerWheel<Entry> wheel)
    {
        ulong delay = wheel.GetNextDelay();
        if (delay == ulong.MaxValue)
        {
            return Timeout.InfiniteTimeSpan;
        }

        TimeSpan duration =
            delay > long.MaxValue
                ? TimeSpan.MaxValue
                : TimeSpan.FromMilliseconds((long)delay * NormalizedExpirationTickMilliseconds);
        return ClampTimerDueTime(duration);
    }

    private TimeSpan GetFixedTimerDelay(long? oldestWrite, long? oldestAccess)
    {
        var durations = Volatile.Read(ref _durations);
        long now = _timeProvider.GetTimestamp();
        TimeSpan delay = TimeSpan.MaxValue;
        if (oldestWrite is { } write)
            delay = Remaining(write, now, durations.Write);
        if (oldestAccess is { } lastAccess)
        {
            var access = Remaining(lastAccess, now, durations.Access);
            if (access < delay)
                delay = access;
        }
        if (delay == TimeSpan.MaxValue)
            return Timeout.InfiniteTimeSpan;
        // A zero delay can run synchronously on custom providers. Give
        // overdue batches a separate tick, and never truncate a fraction
        // of a millisecond to a busy loop on the system timer.
        long ticks = ClampTimerDueTime(delay).Ticks;
        const long unit = TimeSpan.TicksPerMillisecond;
        return TimeSpan.FromTicks(Math.Max(1, (ticks + unit - 1) / unit) * unit);
    }

    private static TimeSpan ClampTimerDueTime(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        // System.Threading.Timer and the TimeProvider timer implementations
        // accept a finite due time only up to UInt32.MaxValue - 1 ms.
        TimeSpan bclMaximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1d);
        return duration > bclMaximum ? bclMaximum : duration;
    }

    private void StopExpirationTimer()
    {
        ITimer? timer = _expirationTimer;
        if (timer is null)
        {
            return;
        }

        lock (_expirationTimerGate)
        {
            try
            {
                timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException) { }

            timer.Dispose();
        }
    }
}
