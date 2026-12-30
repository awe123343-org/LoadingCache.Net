using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace LoadingCache;

internal class LoadCompletion<TValue>
    where TValue : notnull
{
    // One terminal state serves both personalities. Only a real async
    // waiter or task view needs a Task. Creating that mirror and replaying
    // an earlier result use the same private monitor as completion.
    private TaskCompletionSource<TValue>? _mirror;
    private Waiter? _first;
    private TValue _value = default!;
    private Exception? _error;
    private bool _canceled;
    private bool _hasWaiters;
    private bool _completed;

    internal bool IsCompleted => Volatile.Read(ref _completed);

    internal Task<TValue>? ExistingTask => Volatile.Read(ref _mirror)?.Task;

    internal Task<TValue> SharedTask
    {
        get
        {
            if (ExistingTask is { } task)
                return task;
            lock (this)
            {
                if (_mirror is null)
                {
                    var mirror = new TaskCompletionSource<TValue>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    if (_completed)
                        Signal(mirror);
                    Volatile.Write(ref _mirror, mirror);
                }
                return _mirror.Task;
            }
        }
    }

    // A caller with cancellation owns a separate result. Complete it
    // directly so a shared promise does not queue a work item per waiter
    // before that waiter's own asynchronous continuation can run.
    private sealed class Waiter(LoadCompletion<TValue> owner)
        : TaskCompletionSource<TValue>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal Waiter? Previous;
        internal Waiter? Next;
        internal CancellationTokenRegistration Registration;

        internal void Cancel(CancellationToken token)
        {
            lock (owner)
            {
                if (owner._completed)
                    return;
                if (Previous is null)
                    owner._first = Next;
                else
                    Previous.Next = Next;
                if (Next is not null)
                    Next.Previous = Previous;
            }
            SetCanceled(token);
        }
    }

    internal Task<TValue> WaitAsync(CancellationToken token)
    {
        if (!token.CanBeCanceled)
            return SharedTask;
        lock (this)
        {
            if (_completed)
                return SharedTask;

            // Equal tokens can span a source reset. Only share the
            // pending result if we can replace its live registration.
            Waiter waiter;
            if (
                _first is { } head
                && head.Registration.Token == token
                && head.Registration.Unregister()
            )
            {
                waiter = head;
            }
            else
            {
                waiter = new Waiter(this) { Next = _first };
                if (_first is not null)
                    _first.Previous = waiter;
                _first = waiter;
            }
            // Registration can immediately reenter Cancel. Link first,
            // so the same unlink works when cancellation has already won.
            waiter.Registration = token.UnsafeRegister(
                static (state, canceled) => ((Waiter)state!).Cancel(canceled),
                waiter
            );
            return waiter.Task;
        }
    }

    internal bool TryGetResult([MaybeNullWhen(false)] out TValue value)
    {
        // The acquire pairs with the last write in Complete, including
        // when a multi-word result needs more than one machine load.
        if (IsCompleted && _error is null)
        {
            value = _value;
            return true;
        }
        value = default;
        return false;
    }

    internal TValue Wait()
    {
        if (TryGetResult(out var value))
            return value;
        lock (this)
        {
            while (!_completed)
            {
                _hasWaiters = true;
                Monitor.Wait(this);
            }
        }
        if (_error is not null)
            ExceptionDispatchInfo.Capture(_error).Throw();
        return _value;
    }

    internal void SetResult(TValue value) => Complete(value, null, false);

    internal void SetError(Exception error, bool canceled = false) =>
        Complete(default!, error, canceled);

    internal void SetDisposed() => SetError(new ObjectDisposedException(nameof(LoadingCache)));

    private void Complete(TValue value, Exception? error, bool canceled)
    {
        Waiter? waiter;
        lock (this)
        {
            if (_completed)
                return;
            _value = value;
            _error = error;
            _canceled = canceled;
            if (_mirror is not null)
                Signal(_mirror);
            waiter = _first;
            _first = null;
            Volatile.Write(ref _completed, true);
            if (_hasWaiters)
                Monitor.PulseAll(this);
        }

        // Cancellation now observes the completed owner and cannot
        // modify this list. Never wait for a running token callback.
        while (waiter is not null)
        {
            waiter.Registration.Unregister();
            Signal(waiter);
            waiter = waiter.Next;
        }
    }

    private void Signal(TaskCompletionSource<TValue> mirror)
    {
        if (_error is null)
            mirror.SetResult(_value);
        else if (_canceled && _error is OperationCanceledException cancellation)
            mirror.SetCanceled(CancellationTokenFor(cancellation));
        else
        {
            mirror.SetException(_error);
            _ = mirror.Task.Exception;
        }
    }

    internal static CancellationToken CancellationTokenFor(OperationCanceledException error) =>
        error.CancellationToken.IsCancellationRequested
            ? error.CancellationToken
            : new CancellationToken(true);
}
