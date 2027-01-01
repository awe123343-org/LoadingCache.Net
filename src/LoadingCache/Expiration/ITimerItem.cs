namespace LoadingCache.Expiration;

// A positive slot belongs to exactly one wheel. Zero is detached and
// negative is terminal for this timer. The item owns its deadline so
// read-side coverage checks never have to follow a recycled slot.
internal interface ITimerItem
{
    int TimerSlot { get; set; }

    // Only the owning wheel can use this index, and only for a live slot.
    int TimerBucket { get; set; }

    ulong TimerDeadline { get; set; }
}
