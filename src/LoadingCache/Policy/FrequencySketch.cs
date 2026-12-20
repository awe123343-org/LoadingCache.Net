using System.Numerics;

namespace LoadingCache.Policy;

// Copyright 2015 Ben Manes. Portions of the sketch algorithm and constants are
// adapted from Caffeine 3.2.4's FrequencySketch.java (Apache-2.0,
// commit 836b65c0a83e5d1641ded9c6de578654bc04b2e9):
// https://github.com/ben-manes/caffeine/blob/836b65c0a83e5d1641ded9c6de578654bc04b2e9/caffeine/src/main/java/com/github/benmanes/caffeine/cache/FrequencySketch.java
// The uint hashing, bounded table, and caller-selected seed are original .NET integration
// choices. This is an algorithm adaptation, not a source-compatible port or an upstream
// endorsement.
internal sealed class FrequencySketch
{
    private const ulong ResetMask = 0x7777777777777777UL;
    private const ulong OneMask = 0x1111111111111111UL;
    private const int CounterMask = 0xF;
    private const int MinimumTableLength = 8;
    private const int MaximumTableLength = 1 << 20;

    private readonly uint _seed;
    private ulong[]? _table;
    private int _blockMask;

    internal FrequencySketch(uint seed)
    {
        _seed = seed;
    }

    internal int Capacity => _table?.Length ?? 0;

    internal bool IsInitialized => Volatile.Read(ref _table) is not null;

    internal long SampleSize { get; private set; }

    internal long SampleCount { get; private set; }

    internal void EnsureCapacity(long estimatedEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(estimatedEntries);

        long sampleSize =
            estimatedEntries > int.MaxValue / 10L
                ? int.MaxValue
                : Math.Max(10L, estimatedEntries * 10L);
        int tableLength = TableLengthFor(estimatedEntries);

        if (_table is not null && _table.Length >= tableLength)
        {
            SampleSize = sampleSize;
            SampleCount = Math.Min(SampleCount, Math.Max(0, SampleSize - 1));
            return;
        }

        ulong[] table = new ulong[tableLength];
        _blockMask = (tableLength >> 3) - 1;
        SampleSize = sampleSize;
        SampleCount = 0;
        Volatile.Write(ref _table, table);
    }

    internal void ResetSampleCount()
    {
        SampleCount = 0;
    }

    internal int Frequency(uint hash)
    {
        ulong[]? table = _table;
        if (table is null)
        {
            return 0;
        }

        uint blockHash = Spread(hash ^ _seed);
        uint counterHash = Rehash(blockHash);
        int block = checked((int)(blockHash & (uint)_blockMask)) << 3;
        // Each of four byte lanes picks one word from an adjacent
        // pair and a four-bit counter within it, all in a single block.
        int a = Math.Min(
            ReadAt(table, block, counterHash),
            ReadAt(table, block + 2, counterHash >> 8)
        );
        int b = Math.Min(
            ReadAt(table, block + 4, counterHash >> 16),
            ReadAt(table, block + 6, counterHash >> 24)
        );
        return Math.Min(a, b);
    }

    private static int ReadAt(ulong[] table, int pair, uint lane) =>
        (int)((table[pair + (int)(lane & 1)] >> (int)((lane << 1) & 60)) & CounterMask);

    internal void Increment(uint hash)
    {
        ulong[]? table = _table;
        if (table is null)
        {
            return;
        }

        uint blockHash = Spread(hash ^ _seed);
        uint counterHash = Rehash(blockHash);
        int block = checked((int)(blockHash & (uint)_blockMask)) << 3;

        // Update every lane even when one of its neighbours is saturated.
        bool incremented =
            IncrementAt(table, block, counterHash)
            | IncrementAt(table, block + 2, counterHash >> 8)
            | IncrementAt(table, block + 4, counterHash >> 16)
            | IncrementAt(table, block + 6, counterHash >> 24);

        if (incremented && ++SampleCount >= SampleSize)
        {
            Reset();
        }
    }

    // A replay performs one recency move but counts every hit. Each lane
    // saturates independently, so the largest delta is exactly the number
    // of increments that changed at least one counter.
    internal void IncrementMany(uint hash, int hits)
    {
        ulong[]? table = _table;
        if (table is null)
            return;
        if (SampleCount + hits >= SampleSize)
        {
            // A reset in the middle can reopen a saturated lane.
            for (int i = 0; i < hits; ++i)
                Increment(hash);
            return;
        }

        uint blockHash = Spread(hash ^ _seed);
        uint counterHash = Rehash(blockHash);
        int block = checked((int)(blockHash & (uint)_blockMask)) << 3;
        int a = Math.Max(
            IncreaseAt(table, block, counterHash, hits),
            IncreaseAt(table, block + 2, counterHash >> 8, hits)
        );
        int b = Math.Max(
            IncreaseAt(table, block + 4, counterHash >> 16, hits),
            IncreaseAt(table, block + 6, counterHash >> 24, hits)
        );
        SampleCount += Math.Max(a, b);
    }

    private static int IncreaseAt(ulong[] table, int pair, uint lane, int hits)
    {
        int slot = pair + (int)(lane & 1);
        int offset = (int)((lane << 1) & 60);
        int current = (int)((table[slot] >> offset) & CounterMask);
        int delta = Math.Min(hits, CounterMask - current);
        table[slot] += (ulong)delta << offset;
        return delta;
    }

    private void Reset()
    {
        ulong[]? table = _table;
        if (table is null)
        {
            return;
        }

        long oddCounters = 0;
        for (int i = 0; i < table.Length; i++)
        {
            ulong value = table[i];
            oddCounters += BitOperations.PopCount(value & OneMask);
            table[i] = (value >> 1) & ResetMask;
        }

        SampleCount = Math.Max(0, (SampleCount - (oddCounters >> 2)) >> 1);
    }

    private static int TableLengthFor(long estimatedEntries)
    {
        if (estimatedEntries <= MinimumTableLength)
        {
            return MinimumTableLength;
        }

        long target = Math.Min(estimatedEntries, MaximumTableLength);
        int length = MinimumTableLength;
        while (length < target)
        {
            length <<= 1;
        }

        return length;
    }

    private static bool IncrementAt(ulong[] table, int pair, uint lane)
    {
        int slot = pair + (int)(lane & 1);
        int offset = (int)((lane << 1) & 60);
        ulong mask = (ulong)CounterMask << offset;
        if ((table[slot] & mask) == mask)
        {
            return false;
        }

        table[slot] += 1UL << offset;
        return true;
    }

    private static uint Spread(uint value)
    {
        unchecked
        {
            value ^= value >> 17;
            value *= 0xED5AD4BBu;
            value ^= value >> 11;
            value *= 0xAC4C1B51u;
            value ^= value >> 15;
            return value;
        }
    }

    private static uint Rehash(uint value)
    {
        unchecked
        {
            value *= 0x31848BABu;
            value ^= value >> 14;
            return value;
        }
    }
}
