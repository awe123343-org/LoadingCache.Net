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
    private bool _committed;

    private bool _manyTokens;

    // Separate later joins only when the initial list actually contends.
    // One token can serve many producers, or one producer many tokens.
    // A registered callback always keeps its original list and monitor.
    private const int GroupCount = 16;
    private Group?[]? _groups;

    private sealed class Group(LoadCompletion<TValue> owner)
    {
        internal readonly LoadCompletion<TValue> Owner = owner;
        internal Waiter? First;
        internal bool ManyTokens;
    }

    // A timer may release a reservation on this observation. The
    // selected result alone does not imply that the shared task is terminal.
    internal bool IsCompleted =>
        Volatile.Read(ref _committed) && ExistingTask is not { IsCompleted: false };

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
                    if (_committed)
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
    private sealed class Waiter(object gate, CancellationToken token)
        : TaskCompletionSource<TValue>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal readonly CancellationToken Token = token;
        internal Waiter? Previous;
        internal Waiter? Next;
        internal CancellationTokenRegistration Registration;

        internal void Cancel(CancellationToken token)
        {
            lock (gate)
            {
                var group = gate as Group;
                var flight = group?.Owner ?? (LoadCompletion<TValue>)gate;
                if (Volatile.Read(ref flight._committed))
                    return;
                if (Previous is null)
                    flight.Head(group) = Next;
                else
                    Previous.Next = Next;
                if (Next is not null)
                    Next.Previous = Previous;
                Previous = Next = null;
            }
            // UnsafeRegister can call back inline while replacing a
            // registration on an already observed task. In that case
            // the registering thread still owns the outer lock.
            if (!Monitor.IsEntered(gate))
                SetCanceled(token);
        }
    }

    private ref Waiter? Head(Group? group) => ref (group is null ? ref _first : ref group.First);

    internal Task<TValue> WaitAsync(CancellationToken token)
    {
        if (!token.CanBeCanceled)
            return SharedTask;
        if (Volatile.Read(ref _groups) is not null || !Monitor.TryEnter(this))
            return WaitContendedAsync(token);
        return RegisterAndExit(null, token);
    }

    internal Task<TValue> WaitContendedAsync(CancellationToken token)
    {
        int index = Environment.CurrentManagedThreadId & (GroupCount - 1);
        var groups = Volatile.Read(ref _groups);
        var group = groups is null ? null : Volatile.Read(ref groups[index]);
        group ??= GetOrCreateGroup(index);
        if (group is null)
            return SharedTask;
        Monitor.Enter(group);
        return RegisterAndExit(group, token);
    }

    private Task<TValue> RegisterAndExit(Group? group, CancellationToken token)
    {
        object gate = (object?)group ?? this;
        Waiter waiter;
        try
        {
            if (Volatile.Read(ref _committed))
                return SharedTask;
            ref var head = ref Head(group);
            var candidate = head;
            if (candidate is not null && candidate.Token != token)
            {
                ref bool many = ref (group is null ? ref _manyTokens : ref group.ManyTokens);
                candidate = many ? null : FindOther(candidate.Next, ref many, token);
            }

            // A reset can leave the same token with a new lifetime.
            if (candidate is not null && candidate.Registration.Unregister())
                waiter = candidate;
            else
            {
                waiter = new Waiter(gate, token) { Next = head };
                if (head is not null)
                    head.Previous = waiter;
                head = waiter;
            }
            // Registration can immediately reenter Cancel. Link first,
            // so the same unlink works when cancellation has already won.
            waiter.Registration = token.UnsafeRegister(
                static (state, canceled) => ((Waiter)state!).Cancel(canceled),
                waiter
            );
            // Only inline cancellation can detach this waiter while
            // registering. Its links are then both clear.
            if (waiter.Previous is not null || ReferenceEquals(head, waiter))
                return waiter.Task;
        }
        finally
        {
            Monitor.Exit(gate);
        }
        waiter.SetCanceled(token);
        return waiter.Task;
    }

    private Group? GetOrCreateGroup(int index)
    {
        // Only install groups before commit. All previously attached
        // callbacks keep their original monitor, even across expansion.
        lock (this)
        {
            if (_committed)
                return null;
            if (_groups is null)
                Volatile.Write(ref _groups, new Group?[GroupCount]);
            var current = _groups[index];
            if (current is null)
                Volatile.Write(ref _groups[index], current = new Group(this));
            return current;
        }
    }

    // A reset or an unrelated join can leave a matching token deeper
    // in the list. Bound the search when every caller has its own token.
    private static Waiter? FindOther(Waiter? current, ref bool many, CancellationToken token)
    {
        const int MaxSources = 16;
        int remaining = MaxSources - 1; // The head has already been checked.
        while (current is not null)
        {
            if (current.Token == token)
                return current;
            if (--remaining == 0)
            {
                many = true;
                break;
            }
            current = current.Next;
        }
        return null;
    }

    internal bool TryGetResult([MaybeNullWhen(false)] out TValue value)
    {
        // The acquire pairs with the result commit, including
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
            while (!_committed)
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
        Commit(value, error, canceled);
        Deliver();
    }

    // Choose the result and wake synchronous callers under ownership.
    // A late task view can replay it without registering another waiter.
    internal void Commit(TValue value, Exception? error = null, bool canceled = false)
    {
        lock (this)
        {
            if (_committed)
                return;
            _value = error is null ? value : default!;
            _error = error;
            _canceled = canceled;
            Volatile.Write(ref _committed, true);
            if (_hasWaiters)
                Monitor.PulseAll(this);
        }
    }

    // Even asynchronous continuations can synchronously call the
    // consumer's SynchronizationContext.Post. Dispatch outside both the
    // key and waiter locks. Leave each list reachable until its last
    // signal so shutdown can help deliver that same outcome.
    internal void Deliver()
    {
        if (Volatile.Read(ref _mirror) is { } mirror)
            Signal(mirror);
        DeliverWaiters(Volatile.Read(ref _first), ref _first);
        if (Volatile.Read(ref _groups) is not { } groups)
            return;
        foreach (var group in groups)
        {
            if (group is null)
                continue;
            // Commit prevents new registrations. Synchronise with one
            // that already saw an open flight, then post outside locks.
            Waiter? first;
            lock (group)
                first = group.First;
            DeliverWaiters(first, ref group.First);
        }
        Volatile.Write(ref _groups, null);
    }

    private void DeliverWaiters(Waiter? waiter, ref Waiter? head)
    {
        if (waiter is null)
            return;
        do
        {
            waiter.Registration.Unregister();
            Signal(waiter);
            waiter = waiter.Next;
        } while (waiter is not null);
        Volatile.Write(ref head, null);
    }

    private void Signal(TaskCompletionSource<TValue> mirror)
    {
        if (_error is null)
            mirror.TrySetResult(_value);
        else if (_canceled && _error is OperationCanceledException cancellation)
            mirror.TrySetCanceled(CancellationTokenFor(cancellation));
        else if (mirror.TrySetException(_error))
            _ = mirror.Task.Exception;
    }

    internal static CancellationToken CancellationTokenFor(OperationCanceledException error) =>
        error.CancellationToken.IsCancellationRequested
            ? error.CancellationToken
            : new CancellationToken(true);
}
