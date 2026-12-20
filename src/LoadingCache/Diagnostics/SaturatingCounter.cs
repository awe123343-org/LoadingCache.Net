namespace LoadingCache.Diagnostics;

// One atomic add in the common case. Negative encodings mean saturation
// while an overflowing producer restores MaxValue. A producer must restore
// the sentinel before it can increment again. Other deltas use CAS, treating
// this entire range as full. Only concurrently pending increments
// can move farther into the range, at most one per running thread.
// All snapshot readers normalize the encoding with Read below.
internal static class SaturatingCounter
{
    internal static void Increment(ref long value)
    {
        if (Interlocked.Increment(ref value) < 0)
            Volatile.Write(ref value, long.MaxValue);
    }

    internal static long Read(ref long value)
    {
        long current = Volatile.Read(ref value);
        return current < 0 ? long.MaxValue : current;
    }
}
