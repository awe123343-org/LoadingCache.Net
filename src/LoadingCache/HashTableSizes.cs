namespace LoadingCache;

internal static class HashTableSizes
{
    // Primes just above powers of two keep adjacent hashes together
    // without funnelling regular key strides into the same few buckets.
    private static ReadOnlySpan<int> Capacities =>
        [
            2,
            3,
            5,
            7,
            11,
            13,
            17,
            37,
            67,
            131,
            257,
            521,
            1031,
            2053,
            4099,
            8209,
            16411,
            32771,
            65537,
            131101,
            262147,
            524309,
            1048583,
            2097169,
            4194319,
            8388617,
            16777259,
            33554467,
            67108879,
            134217757,
            268435459,
            536870923,
            1073741827,
        ];

    internal static int AtLeast(long requested)
    {
        foreach (int capacity in Capacities)
            if (capacity >= requested)
                return capacity;
        return Array.MaxLength;
    }
}
