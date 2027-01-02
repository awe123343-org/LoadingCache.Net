using System.Diagnostics;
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

    private void RequestExpirationTimer(bool committingFlight = false, bool refreshBounds = false)
    {
        if (_expirationTimer is not { } timer)
            return;

        if (_fixedAlarm is { } alarm)
        {
            if (!HasKeyStripes || refreshBounds)
            {
                lock (_gate)
                    RefreshAlarmBoundsLocked(alarm, refreshBounds);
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
                    CleanUpExpirationLocked();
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
        internal bool MustRearm;
        internal bool Requested;
        internal ArmedDeadline? Armed;

        // Publication has already entered the index or the stripe journal.
        // Most writes can reuse a successfully submitted earlier alarm.
        internal void Observe(TimedEntry entry, Durations limits)
        {
            long write = entry.WriteTimestamp;
            long access = Volatile.Read(ref entry.AccessTimestamp);
            if (Volatile.Read(ref Armed)?.Covers(write, access) == true)
                return;

            lock (this)
            {
                bool lowerWrite =
                    limits.Write >= 0 && (Write is not { } w || unchecked(write - w) < 0);
                bool lowerAccess =
                    limits.Access >= 0 && (Access is not { } a || unchecked(access - a) < 0);
                if (!lowerWrite && !lowerAccess)
                    return;
                if (lowerWrite)
                    Write = write;
                if (lowerAccess)
                    Access = access;
                MustRearm = true;
                Volatile.Write(ref Armed, null);
            }
        }
    }

    private sealed class ArmedDeadline(long? write, long? access, Durations limits)
    {
        // A confirmed alarm can wake early and sample the current limits.
        // Either clock moving earlier than its submitted limit needs an arm.
        internal bool Covers(Durations current) =>
            limits.Write <= current.Write && limits.Access <= current.Access;

        internal bool Covers(long written, long accessed) =>
            (limits.Write < 0 || (write is { } w && unchecked(written - w) >= 0))
            && (limits.Access < 0 || (access is { } a && unchecked(accessed - a) >= 0));
    }

    private void RefreshAlarmBoundsLocked(FixedAlarm alarm, bool force)
    {
        lock (alarm)
        {
            alarm.MustRearm |= force;
            if (HasKeyStripes)
            {
                // Pairs with Record's full fence. Either we see the queued
                // publication or its writer sees the invalidated alarm.
                // An undrained suffix can still contain an older timestamp.
                Interlocked.Exchange(ref alarm.Armed, null);
                foreach (var stripe in Volatile.Read(ref _stripes))
                    if (stripe.Backlog != 0)
                        return;
            }
            long? write = _fixedExpiration!.OldestWrite;
            long? access = _fixedExpiration.OldestAccess;
            alarm.MustRearm |= alarm.Write != write || alarm.Access != access;
            alarm.Write = write;
            alarm.Access = access;
        }
    }

    private bool IsAlarmConfirmed(FixedAlarm alarm) =>
        Volatile.Read(ref alarm.Armed)?.Covers(Volatile.Read(ref _durations)) == true;

    private void RequestFixedTimer(FixedAlarm alarm, bool committingFlight = false)
    {
        if (IsAlarmConfirmed(alarm))
            return;
        lock (alarm)
        {
            // The previous owner may have armed the timer while we entered.
            if (alarm.Armed?.Covers(Volatile.Read(ref _durations)) == true)
                return;
            // A flight without coverage must observe its own timer failure.
            // Other writers leave a request in case this submission fails.
            if (!committingFlight && alarm.Owners != 0)
            {
                alarm.Requested = true;
                return;
            }
            Volatile.Write(ref alarm.Armed, null);
            alarm.Owners++;
        }

        ExceptionDispatchInfo? failure = null;
        bool retried = false;
        while (true)
        {
            long? write;
            long? access;
            lock (alarm)
            {
                alarm.MustRearm = false;
                alarm.Requested = false;
                write = alarm.Write;
                access = alarm.Access;
            }
            var limits = Volatile.Read(ref _durations);
            bool armed = false;
            ArmedDeadline? submitted = null;
            try
            {
                // ITimer supports concurrent Change and Dispose. Never
                // park a committing flight behind another submission.
                if (Volatile.Read(ref _disposed) == 0)
                    armed = ArmExpirationTimer(
                        _expirationTimer!,
                        GetFixedTimerDelay(write, access, limits)
                    );
                if (armed && HasKeyStripes)
                    submitted = new ArmedDeadline(write, access, limits);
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
                    alarm.MustRearm = true;
                else if (
                    alarm.MustRearm || (alarm.Requested && limits != Volatile.Read(ref _durations))
                )
                    continue;
                // Covered writes can ask for one retry on failure. Replaying
                // every request could keep this owner here indefinitely.
                else if (alarm.Requested && !armed && !retried)
                {
                    retried = true;
                    continue;
                }
                else if (submitted is not null)
                    Volatile.Write(ref alarm.Armed, submitted);
                alarm.Owners--;
                break;
            }
        }
        failure?.Throw();
    }

    private bool ArmExpirationTimer(ITimer timer, TimeSpan delay)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        if (Volatile.Read(ref _expirationTimerRunning) != 0)
        {
            Volatile.Write(ref _expirationTimerRearmRequested, 1);
            return false;
        }

        InvokeHook(_testHooks?.BeforeExpirationTimerArm);
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        try
        {
            return timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposal won the race with a prompt re-arm.
            return false;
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
                    CleanUpCore(assistExpiration: pass == 0);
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
                RequestExpirationTimer(refreshBounds: true);
            }
        }
    }

    // An overdue fixed alarm costs another timer tick. Amortize that wait
    // across a short idle burst without enlarging a critical section or
    // delaying delivery of a batch of removal callbacks.
    private void ContinueFixedExpiration()
    {
        if (_fixedAlarm is null || _observesRemovals || _onValueRetired is not null)
            return;

        const int extraSlices = 16;
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < extraSlices; i++)
        {
            if (Volatile.Read(ref _capacityWaiters) != 0 || !Monitor.TryEnter(_gate))
                return;
            try
            {
                if (_disposed != 0 || !CleanUpExpirationLocked(opportunistic: true))
                    return;
            }
            finally
            {
                Monitor.Exit(_gate);
            }
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMicroseconds(250))
                return;
        }
    }

    private static TimeSpan GetTimerDelay(TimerWheel<VariableOrRefreshEntry> wheel)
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

    private TimeSpan GetFixedTimerDelay(long? oldestWrite, long? oldestAccess, Durations durations)
    {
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
