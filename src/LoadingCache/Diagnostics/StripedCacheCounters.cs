using System.Runtime.CompilerServices;

namespace LoadingCache.Diagnostics;

/// <summary>
/// The opt-in counters maintained by <see cref="StripedCacheCounters"/>.
/// </summary>
internal enum CacheCounterKind : byte
{
    Hits,
    Misses,
    DroppedFull,
    DroppedFailed,
    LoadsStarted,
    LoadSuccesses,
    LoadFailures,
    LoadCancellations,
    LoadTimeouts,
    TotalLoadTimeTicks,
    BulkLoads,
    RefreshAttempts,
    RefreshSuccesses,
    RefreshFailures,
    RefreshSkipped,
    RefreshBackoff,
    CoalescedWaiters,
    LoadRejections,
    ExplicitRemovals,
    ReplacedRemovals,
    ExpiredRemovals,
    ClearedRemovals,
    SizeRemovals,
    WeightRemovals,
    MemoryPressureRemovals,
    EvictedWeight,
    Collected,
    ListenerFailures,
    TimerDisposalFailures,
    Count,
}

/// <summary>
/// A bounded, fixed-stripe counter set for an enabled cache statistics path.
/// </summary>
/// <remarks>
/// The owner must not instantiate this type when statistics are disabled. Each
/// increment updates one fixed stripe with saturating arithmetic, so the
/// hot path has no global counter and no per-event allocation. Snapshot values
/// are independent point-in-time reads and may be weakly consistent with one
/// another.
/// </remarks>
internal sealed class StripedCacheCounters
{
    private const int MaximumStripeCount = 64;

    // Stripes share one flat array. A 16-long gap before every stripe keeps each stripe's
    // counters at least 128 bytes from both a neighbouring stripe and the array length read by
    // every bounds check, without assuming array-base alignment.
    private const int StripePadding = 16;
    private const int StripeStride = StripePadding + (int)CacheCounterKind.Count;

    // A cache with statistics can be registered well before its first
    // request. Reading an empty snapshot does not allocate the stripes.
    private long[]? _storage;
    private readonly int _stripeMask;

    internal StripedCacheCounters(int? stripeCount = null)
    {
        int count = stripeCount ?? NormalizeStripeCount(Environment.ProcessorCount);
        ValidateStripeCount(count);

        _stripeMask = count - 1;
    }

    /// <summary>Gets the fixed number of counter stripes.</summary>
    internal int StripeCount => _stripeMask + 1;

    /// <summary>
    /// Gets the bounded number of counter slots available to this instance.
    /// </summary>
    internal int CounterSlotCount => StripeCount * (int)CacheCounterKind.Count;

    /// <summary>
    /// Adds a non-negative delta to a counter selected by the current managed thread.
    /// </summary>
    internal void Add(CacheCounterKind counter, long delta = 1)
    {
        ValidateCounter(counter);
        ValidateDelta(delta);
        if (delta == 0)
        {
            return;
        }

        AddToStripe(SelectStripe(Environment.CurrentManagedThreadId), counter, delta);
    }

    /// <summary>
    /// Reads all counters with saturating aggregation.
    /// </summary>
    internal CacheCounterSnapshot Snapshot() => new(this);

    internal long Read(CacheCounterKind counter)
    {
        ValidateCounter(counter);
        var values = Volatile.Read(ref _storage);
        if (values is null)
            return 0;
        long total = 0;
        for (int index = StripePadding + (int)counter; index < values.Length; index += StripeStride)
            total = SaturatingAdd(total, SaturatingCounter.Read(ref values[index]));
        return total;
    }

    internal void ResetForTesting(CacheCounterKind counter)
    {
        ValidateCounter(counter);
        var values = Volatile.Read(ref _storage);
        if (values is null)
            return;
        for (int i = StripePadding + (int)counter; i < values.Length; i += StripeStride)
            Volatile.Write(ref values[i], 0);
    }

    /// <summary>
    /// Adds to an explicit stripe for deterministic primitive tests.
    /// </summary>
    /// <remarks>
    /// Engine code must use <see cref="Add"/>. This seam avoids relying on OS
    /// thread scheduling when testing aggregate saturation.
    /// </remarks>
    internal void AddToStripeForTesting(int stripe, CacheCounterKind counter, long delta = 1)
    {
        ValidateCounter(counter);
        ValidateDelta(delta);
        if ((uint)stripe >= (uint)StripeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(stripe));
        }

        if (delta != 0)
        {
            AddToStripe(stripe, counter, delta);
        }
    }

    /// <summary>
    /// Rounds the processor count to a bounded power-of-two stripe count.
    /// </summary>
    internal static int NormalizeStripeCount(int processorCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processorCount);

        int count = 1;
        while (count < processorCount && count < MaximumStripeCount)
        {
            count <<= 1;
        }

        return Math.Min(count, MaximumStripeCount);
    }

    private static int SelectStripe(int managedThreadId, int stripeMask)
    {
        return unchecked((int)(uint)managedThreadId) & stripeMask;
    }

    private long[] Allocate()
    {
        lock (this)
        {
            if (_storage is null)
                Volatile.Write(ref _storage, new long[StripeCount * StripeStride]);
            return _storage;
        }
    }

    private int SelectStripe(int managedThreadId)
    {
        return SelectStripe(managedThreadId, _stripeMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddToStripe(int stripe, CacheCounterKind counter, long delta)
    {
        // A non-null array is permanent. Updates depend only on that
        // reference and use atomic operations. A stale null takes the
        // allocation lock and rechecks the same field.
        var values = _storage ?? Allocate();
        ref long value = ref values[stripe * StripeStride + StripePadding + (int)counter];
        if (delta == 1)
            SaturatingCounter.Increment(ref value);
        else
            AddMany(ref value, delta);
    }

    private static void AddMany(ref long value, long delta)
    {
        while (true)
        {
            long current = Volatile.Read(ref value);
            if (current is < 0 or long.MaxValue)
            {
                return;
            }

            long available = long.MaxValue - current;
            long next = delta >= available ? long.MaxValue : current + delta;
            if (Interlocked.CompareExchange(ref value, next, current) == current)
            {
                return;
            }
        }
    }

    private static long SaturatingAdd(long left, long right)
    {
        long available = long.MaxValue - left;
        return right >= available ? long.MaxValue : left + right;
    }

    private static void ValidateCounter(CacheCounterKind counter)
    {
        if ((uint)counter >= (uint)CacheCounterKind.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(counter));
        }
    }

    private static void ValidateDelta(long delta)
    {
        if (delta < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(delta),
                delta,
                "Counter deltas must be non-negative."
            );
        }
    }

    private static void ValidateStripeCount(int stripeCount)
    {
        if (
            stripeCount <= 0
            || stripeCount > MaximumStripeCount
            || (stripeCount & (stripeCount - 1)) != 0
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(stripeCount),
                stripeCount,
                "Stripe count must be a positive power of two no greater than 64."
            );
        }
    }
}

/// <summary>
/// A weakly consistent snapshot of opt-in cache counters.
/// </summary>
internal readonly struct CacheCounterSnapshot
{
    [InlineArray((int)CacheCounterKind.Count)]
    private struct Values
    {
        private long _first;
    }

    private readonly Values _values;

    internal CacheCounterSnapshot(StripedCacheCounters counters)
    {
        for (int i = 0; i < (int)CacheCounterKind.Count; i++)
            _values[i] = counters.Read((CacheCounterKind)i);
    }

    /// <summary>Gets a counter value, or zero for a default snapshot.</summary>
    internal long this[CacheCounterKind counter]
    {
        get
        {
            if ((uint)counter >= (uint)CacheCounterKind.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(counter));
            }

            return _values[(int)counter];
        }
    }
}
