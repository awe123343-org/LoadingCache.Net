using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
    private const int SparseDivisor = 32;

    // Keep the four word pairs together. One indexed block lookup
    // establishes the bounds of all four constant lane offsets.
    [InlineArray(WordsPerBlock)]
    private struct Block
    {
        private ulong _first;
    }

    private readonly uint _seed;
    private int _blockCount;
    private Block[]? _table;
    private Dictionary<int, Block>? _partial;

    internal FrequencySketch(uint seed)
    {
        _seed = seed;
    }

    internal int Capacity => _blockCount * WordsPerBlock;

    internal bool IsInitialized => Volatile.Read(ref _blockCount) != 0;

    internal long SampleSize { get; private set; }

    internal long SampleCount { get; private set; }

    internal void EnsureCapacity(long estimatedEntries, int residentCount = 0)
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

        // A weight or time bound can initialise the sketch before the first
        // admission. Preserve the final hash mask from that first sample.
        // Small tables and caches already past the crossover start dense.
        int blocks = tableLength / WordsPerBlock;
        bool sparse = tableLength > 8192 && residentCount < blocks / SparseDivisor;
        var table = sparse ? null : new Block[blocks];
        _partial = sparse ? new Dictionary<int, Block>() : null;
        SampleSize = sampleSize;
        SampleCount = 0;
        _table = table;
        Volatile.Write(ref _blockCount, blocks);
    }

    // A small sample can outlive a large table after SetMaximum. Allow
    // room for surviving counters and subsequent samples before growing
    // dense again. The hash mask and sample are independent of storage.
    private bool SmallSample => SampleSize <= _blockCount / 12;

    // Only the policy owner accesses counters.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ref Block GetPartialBlock(uint hash, bool insert)
    {
        int index = (int)(hash & (uint)(_blockCount - 1));
        var partial = _partial!;
        if (!insert)
            return ref CollectionsMarshal.GetValueRefOrNullRef(partial, index);
        int limit = SmallSample ? _blockCount / 4 : _blockCount / SparseDivisor;
        if (partial.Count < limit)
            return ref CollectionsMarshal.GetValueRefOrAddDefault(partial, index, out _);

        var table = new Block[_blockCount];
        foreach (var pair in partial)
            table[pair.Key] = pair.Value;
        _table = table;
        _partial = null;
        return ref table[index];
    }

    internal void ResetSampleCount()
    {
        SampleCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int Frequency(uint hash)
    {
        Block[]? table = _table;
        if (table is null && _partial is null)
        {
            return 0;
        }

        uint blockHash = Spread(hash ^ _seed);
        uint counterHash = Rehash(blockHash);
        ref Block block = ref (
            table is null
                ? ref GetPartialBlock(blockHash, insert: false)
                : ref table[blockHash & (uint)(table.Length - 1)]
        );
        if (Unsafe.IsNullRef(ref block))
            return 0;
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
        if (table is null && _partial is null)
        {
            return;
        }

        uint blockHash = Spread(hash ^ _seed);
        uint counterHash = Rehash(blockHash);
        ref Block block = ref (
            table is null
                ? ref GetPartialBlock(blockHash, insert: true)
                : ref table[blockHash & (uint)(table.Length - 1)]
        );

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
        if (table is null && _partial is null)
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
        ref Block block = ref (
            table is null
                ? ref GetPartialBlock(blockHash, insert: true)
                : ref table[blockHash & (uint)(table.Length - 1)]
        );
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Reset()
    {
        long oddCounters = 0;
        if (_table is { } table)
        {
            if (Vector.IsHardwareAccelerated && Unsafe.SizeOf<Block>() % Vector<byte>.Count == 0)
                oddCounters = HalveDense(table);
            else
                for (int i = 0; i < table.Length; i++)
                    oddCounters += Halve(ref table[i]);
            if (SmallSample)
                TryCompact(table);
        }
        else if (_partial is { } partial)
        {
            foreach (int key in partial.Keys)
            {
                ref Block block = ref CollectionsMarshal.GetValueRefOrNullRef(partial, key);
                oddCounters += Halve(ref block);
                if (Empty(ref block))
                    partial.Remove(key);
            }
        }

        SampleCount = Math.Max(0, (SampleCount - (oddCounters >> 2)) >> 1);
    }

    // Add at most 15 low bits per four-bit counter before reducing.
    // Each byte then sums to at most 30, each half word to 60, and
    // even the final horizontal sum cannot exceed 2^24 counters.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long HalveDense(Block[] table)
    {
        var words = MemoryMarshal.Cast<Block, Vector<uint>>(table);
        var lowBits = new Vector<uint>(0x11111111);
        var shifted = new Vector<uint>(0x77777777);
        var nibbles = new Vector<uint>(0x0F0F0F0F);
        var bytes = new Vector<uint>(0x00FF00FF);
        var totals = Vector<uint>.Zero;
        for (int i = 0; i < words.Length; )
        {
            int end = Math.Min(i + CounterMask, words.Length);
            var odd = Vector<uint>.Zero;
            do
            {
                var word = words[i];
                odd += word & lowBits;
                words[i++] = (word >> 1) & shifted;
            } while (i < end);
            var pairs = (odd & nibbles) + ((odd >> 4) & nibbles);
            var groups = (pairs & bytes) + ((pairs >> 8) & bytes);
            totals += (groups & new Vector<uint>(0xFFFF)) + (groups >> 16);
        }
        return Vector.Sum(totals);
    }

    // The four-bit counters shed their old population in a few resets.
    // Copy only blocks that still contain evidence. An early exit bounds
    // the extra work while the original population remains dense.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void TryCompact(Block[] table)
    {
        int count = 0;
        for (int i = 0; i < table.Length; i++)
            if (!Empty(ref table[i]) && ++count > table.Length / 16)
                return;

        try
        {
            var partial = new Dictionary<int, Block>(count + (int)SampleSize);
            for (int i = 0; i < table.Length; i++)
                if (!Empty(ref table[i]))
                    partial.Add(i, table[i]);
            _partial = partial;
            _table = null;
        }
        catch (OutOfMemoryException)
        {
            // Compaction is optional. The dense counters have already aged.
        }
    }

    private static bool Empty(ref Block b) =>
        (b[0] | b[1] | b[2] | b[3] | b[4] | b[5] | b[6] | b[7]) == 0;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long Halve(ref Block block)
    {
        long odd = 0;
        for (int i = 0; i < WordsPerBlock; i++)
        {
            ulong value = block[i];
            odd += BitOperations.PopCount(value & OneMask);
            block[i] = (value >> 1) & ResetMask;
        }
        return odd;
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
