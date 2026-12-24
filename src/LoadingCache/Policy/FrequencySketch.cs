using System.Numerics;
using System.Runtime.CompilerServices;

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
    private const int WordsPerBlock = 8;
    private const int MaximumTableLength = 1 << 20;

    // Keep the four word pairs together. One indexed block lookup
    // establishes the bounds of all four constant lane offsets.
    [InlineArray(WordsPerBlock)]
    private struct Block
    {
        private ulong _first;
    }

    private readonly uint _seed;
    private Block[]? _table;

    internal FrequencySketch(uint seed)
    {
        _seed = seed;
    }

    internal int Capacity => (_table?.Length ?? 0) * WordsPerBlock;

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

        if (Capacity >= tableLength)
        {
            SampleSize = sampleSize;
            SampleCount = Math.Min(SampleCount, Math.Max(0, SampleSize - 1));
            return;
        }

        Block[] table = new Block[tableLength / WordsPerBlock];
        SampleSize = sampleSize;
        SampleCount = 0;
        Volatile.Write(ref _table, table);
    }

    internal void ResetSampleCount()
    {
        SampleCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int Frequency(uint hash)
    {
        Block[]? table = _table;
        if (table is null)
        {
            return 0;
        }

        uint blockHash = Spread(hash ^ _seed);
        uint counterHash = Rehash(blockHash);
        ref Block block = ref table[blockHash & (uint)(table.Length - 1)];
        // Each of four byte lanes picks one word from an adjacent
        // pair and a four-bit counter within it, all in a single block.
        int a = Math.Min(ReadAt(ref block, 0, counterHash), ReadAt(ref block, 2, counterHash >> 8));
        int b = Math.Min(
            ReadAt(ref block, 4, counterHash >> 16),
            ReadAt(ref block, 6, counterHash >> 24)
        );
        return Math.Min(a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadAt(ref Block block, int pair, uint lane) =>
        (int)((block[pair + (int)(lane & 1)] >> (int)((lane << 1) & 60)) & CounterMask);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Increment(uint hash)
    {
        Block[]? table = _table;
        if (table is null)
        {
            return;
        }

        uint blockHash = Spread(hash ^ _seed);
        uint counterHash = Rehash(blockHash);
        ref Block block = ref table[blockHash & (uint)(table.Length - 1)];

        // Update every lane even when one of its neighbours is saturated.
        bool incremented =
            IncrementAt(ref block, 0, counterHash)
            | IncrementAt(ref block, 2, counterHash >> 8)
            | IncrementAt(ref block, 4, counterHash >> 16)
            | IncrementAt(ref block, 6, counterHash >> 24);

        if (incremented && ++SampleCount >= SampleSize)
        {
            Reset();
        }
    }

    // A replay performs one recency move but counts every hit. Each lane
    // saturates independently, so the largest delta is exactly the number
    // of increments that changed at least one counter.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementMany(uint hash, int hits)
    {
        Block[]? table = _table;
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
        ref Block block = ref table[blockHash & (uint)(table.Length - 1)];
        int a = Math.Max(
            IncreaseAt(ref block, 0, counterHash, hits),
            IncreaseAt(ref block, 2, counterHash >> 8, hits)
        );
        int b = Math.Max(
            IncreaseAt(ref block, 4, counterHash >> 16, hits),
            IncreaseAt(ref block, 6, counterHash >> 24, hits)
        );
        SampleCount += Math.Max(a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int IncreaseAt(ref Block block, int pair, uint lane, int hits)
    {
        int slot = pair + (int)(lane & 1);
        int offset = (int)((lane << 1) & 60);
        int current = (int)((block[slot] >> offset) & CounterMask);
        int delta = Math.Min(hits, CounterMask - current);
        block[slot] += (ulong)delta << offset;
        return delta;
    }

    private void Reset()
    {
        Block[]? table = _table;
        if (table is null)
        {
            return;
        }

        long oddCounters = 0;
        for (int i = 0; i < table.Length; i++)
        {
            ref Block block = ref table[i];
            for (int j = 0; j < WordsPerBlock; j++)
            {
                ulong value = block[j];
                oddCounters += BitOperations.PopCount(value & OneMask);
                block[j] = (value >> 1) & ResetMask;
            }
        }

        SampleCount = Math.Max(0, (SampleCount - (oddCounters >> 2)) >> 1);
    }

    private static int TableLengthFor(long estimatedEntries)
    {
        if (estimatedEntries <= WordsPerBlock)
        {
            return WordsPerBlock;
        }

        long target = Math.Min(estimatedEntries, MaximumTableLength);
        int length = WordsPerBlock;
        while (length < target)
        {
            length <<= 1;
        }

        return length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IncrementAt(ref Block block, int pair, uint lane)
    {
        int slot = pair + (int)(lane & 1);
        int offset = (int)((lane << 1) & 60);
        ulong mask = (ulong)CounterMask << offset;
        if ((block[slot] & mask) == mask)
        {
            return false;
        }

        block[slot] += 1UL << offset;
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
