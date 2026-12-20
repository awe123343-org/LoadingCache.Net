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
        lock (this)
        {
            if (_completed)
                return;
            _value = value;
            _error = error;
            _canceled = canceled;
            if (_mirror is not null)
                Signal(_mirror);
            Volatile.Write(ref _completed, true);
            if (_hasWaiters)
                Monitor.PulseAll(this);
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
