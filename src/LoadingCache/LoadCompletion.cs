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
    private volatile bool _committed;

    private bool _manyTokens;

    // Separate later joins only when the initial list actually contends.
    // One token can serve many producers, or one producer many tokens.
    // A registered callback always keeps its original list and monitor.
    private const int GroupCount = 16;
    private Group?[]? _groups;

    // Keep no flight or caller alive on a worker. A collision can only
    // serialize a registration that would otherwise run independently.
    [ThreadStatic]
    private static int _recentJoin;

    private sealed class Group(LoadCompletion<TValue> owner)
    {
        internal readonly LoadCompletion<TValue> Owner = owner;
        internal Waiter? First;
        internal bool ManyTokens;
    }

    // A timer may release a reservation on this observation. The
    // selected result alone does not imply that the shared task is terminal.
    internal bool IsCompleted => _committed && ExistingTask is not { IsCompleted: false };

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
                if (flight._committed)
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
        if (groups is null)
        {
            if (_committed)
                return SharedTask;
            var table = new Group?[GroupCount];
            groups = Interlocked.CompareExchange(ref _groups, table, null) ?? table;
        }
        // The first waiter can still be registering with its token source
        // under the flight monitor. Publish each group independently.
        var group = Volatile.Read(ref groups[index]);
        if (group is null)
        {
            var created = new Group(this);
            group = Interlocked.CompareExchange(ref groups[index], created, null) ?? created;
        }
        // Many producers can repeatedly join one flight with one token.
        // Keep distinct waiter lists for delivery, but avoid making all
        // of them spin on the same cancellation source. Hash only our
        // table, since a caller can override the source's GetHashCode.
        object? registrationGate = null;
        if (Volatile.Read(ref _first) is { } first && first.Token == token)
        {
            int id = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(groups);
            if (_recentJoin == id)
                registrationGate = groups;
            _recentJoin = id;
        }
        Monitor.Enter(group);
        return RegisterAndExit(group, token, registrationGate);
    }

    private Task<TValue> RegisterAndExit(
        Group? group,
        CancellationToken token,
        object? registrationGate = null
    )
    {
        object gate = (object?)group ?? this;
        Waiter waiter;
        bool serial = false;
        try
        {
            if (_committed)
                return SharedTask;
            ref var head = ref Head(group);
            var candidate = head;
            if (candidate is not null && candidate.Token != token)
            {
                ref bool many = ref (group is null ? ref _manyTokens : ref group.ManyTokens);
                candidate = many ? null : FindOther(candidate.Next, ref many, token);
            }

            // Take the extra gate only on a repeat within this group.
            // Cancellation and completion need only the group's monitor.
            if (registrationGate is not null && candidate is not null)
                Monitor.Enter(registrationGate, ref serial);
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
            if (serial)
                Monitor.Exit(registrationGate!);
            Monitor.Exit(gate);
        }
        waiter.SetCanceled(token);
        return waiter.Task;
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
            _committed = true;
            // Order commit before delivery scans the groups. The group CAS
            // orders installation before the join checks _committed. At
            // least one side must see the other even on a weakly ordered CPU.
            Interlocked.MemoryBarrier();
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
        for (int i = 0; i < groups.Length; i++)
        {
            var group = Volatile.Read(ref groups[i]);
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
