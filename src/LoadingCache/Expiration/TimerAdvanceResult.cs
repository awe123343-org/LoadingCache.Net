namespace LoadingCache.Expiration;

/// <summary>
/// The bounded result of advancing a timer wheel.
/// </summary>
/// <typeparam name="T">The value associated with timer entries.</typeparam>
internal readonly struct TimerAdvanceResult<T>
    where T : class, ITimerItem
{
    internal TimerAdvanceResult(IReadOnlyList<T> dueNodes, bool hasPending)
    {
        DueNodes = dueNodes;
        HasPending = hasPending;
    }

    internal IReadOnlyList<T> DueNodes { get; }

    internal bool HasPending { get; }
}
