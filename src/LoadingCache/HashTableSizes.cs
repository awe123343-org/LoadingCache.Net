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

    // Near the expected population, allow an intermediate prime just
    // above 1.5 times each power of two. Using these sizes during normal
    // growth would double the number of full directory transfers.
    private static ReadOnlySpan<int> Intermediate =>
        [
            53,
            97,
            193,
            389,
            769,
            1543,
            3079,
            6151,
            12289,
            24593,
            49157,
            98317,
            196613,
            393241,
            786433,
            1572869,
            3145739,
            6291469,
            12582917,
            25165843,
            50331653,
            100663319,
            201326611,
            402653189,
            805306457,
            1610612741,
        ];

    internal static int AtLeast(long requested, bool nearCapacity = false)
    {
        int regular = Select(Capacities, requested);
        return nearCapacity ? Math.Min(regular, Select(Intermediate, requested)) : regular;
    }

    private static int Select(ReadOnlySpan<int> choices, long requested)
    {
        foreach (int capacity in choices)
            if (capacity >= requested)
                return capacity;
        return Array.MaxLength;
    }
}
