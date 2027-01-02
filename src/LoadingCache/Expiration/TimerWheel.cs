/*
 * Copyright 2017 Ben Manes. All Rights Reserved.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Numerics;

namespace LoadingCache.Expiration;

internal static class TimerWheelMetadata
{
    internal static readonly int[] BucketCounts = [64, 64, 32, 4, 1];
    internal static readonly ulong[] BucketSpans = [1, 64, 4_096, 131_072, 524_288];
}

// Hierarchy and bucket-cascade design adapted from Caffeine 3.2.4's
// TimerWheel.java at commit 836b65c0a83e5d1641ded9c6de578654bc04b2e9:
// https://github.com/ben-manes/caffeine/blob/836b65c0a83e5d1641ded9c6de578654bc04b2e9/caffeine/src/main/java/com/github/benmanes/caffeine/cache/TimerWheel.java
// This .NET implementation redefines the ownership, normalized tick, bounded
// advancement, and callback boundary for this repository's engine.

/// <summary>
/// A five-level hierarchical timer wheel for monotonic normalized timestamps.
/// </summary>
/// <typeparam name="T">The value associated with each timer node.</typeparam>
internal sealed class TimerWheel<T>
    where T : class, ITimerItem
{
    // The base unit is one normalized tick. The parent engine converts its
    // TimeProvider timestamp into this unit before crossing the module boundary.
    private readonly Bucket[] _buckets;
    private readonly Queue<byte> _work = new();
    private List<T>? _spare;
    private readonly Level[] _levels;
    private const int PageShift = 7;
    private const int PageSize = 1 << PageShift;
    private Link[]?[] _pages = [];
    internal ulong CurrentTime { get; private set; }
    internal int Count { get; private set; }

    internal TimerWheel(ulong initialTime = 0)
    {
        CurrentTime = initialTime;
        _buckets = new Bucket[TimerWheelMetadata.BucketCounts.Sum()];
        _levels = new Level[TimerWheelMetadata.BucketCounts.Length];

        int offset = 0;
        for (int level = 0; level < TimerWheelMetadata.BucketCounts.Length; level++)
        {
            _levels[level].Offset = offset;
            for (int index = 0; index < TimerWheelMetadata.BucketCounts[level]; index++)
            {
                _buckets[offset + index] = new Bucket(offset + index, level, index);
            }

            offset += TimerWheelMetadata.BucketCounts[level];
        }
    }

    private bool HasPendingWork => _work.Count != 0;

    internal void Schedule(T node, ulong deadline)
    {
        ArgumentNullException.ThrowIfNull(node);
        ValidateDeadline(deadline);
        if (node.TimerSlot != 0)
            throw new InvalidOperationException(
                "A retired or scheduled timer cannot be scheduled."
            );
        int id = TakeSlot();
        node.TimerDeadline = deadline;
        node.TimerSlot = id;
        At(id).Item = node;
        LinkToWheel(id, deadline);
        Count++;
    }

    // An unvisited bucket has no active frontier. Retarget its link without
    // moving the last slot or changing the order of any surviving timers.
    internal bool TrySubstitute(T previous, T next, ulong deadline)
    {
        int slot = previous.TimerSlot;
        if (next.TimerSlot != 0 || !Owns(previous, slot) || IsDue(deadline, CurrentTime))
            return false;

        ValidateDeadline(deadline);
        int level = FindLevel(deadline);
        ref Bucket bucket = ref GetBucket(level, BucketIndex(level, deadline));
        if (bucket.Visit != Visit.None || previous.TimerBucket != bucket.Id)
            return false;

        previous.TimerSlot = -1;
        At(slot).Item = next;
        next.TimerBucket = bucket.Id;
        next.TimerDeadline = deadline;
        next.TimerSlot = slot;
        return true;
    }

    internal bool Deschedule(T node)
    {
        ArgumentNullException.ThrowIfNull(node);
        int id = node.TimerSlot;
        if (!Owns(node, id))
            return false;
        Unlink(id);
        ReleaseSlot(id, node);
        return true;
    }

    internal bool Reschedule(T node, ulong deadline)
    {
        ArgumentNullException.ThrowIfNull(node);
        ValidateDeadline(deadline);
        int id = node.TimerSlot;
        if (!Owns(node, id))
            return false;
        Unlink(id);
        node.TimerDeadline = deadline;
        LinkToWheel(id, deadline);
        return true;
    }

    internal bool Retire(T node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.TimerSlot < 0 || (node.TimerSlot > 0 && !Deschedule(node)))
            return false;
        node.TimerSlot = -1;
        return true;
    }

    internal void RetireAll()
    {
        for (int id = 1; id <= Count; id++)
            At(id).Item!.TimerSlot = -1;
        foreach (ref var bucket in _buckets.AsSpan())
        {
            bucket.Head = bucket.Tail = bucket.Frontier = 0;
            bucket.Visit = Visit.None;
        }
        foreach (ref var level in _levels.AsSpan())
            level.Occupied = 0;
        _pages = [];
        Count = 0;
        _work.Clear();
        _spare = null;
    }

    // The wheel owns all linkage. Issuing a timer spends one slot, and
    // repeated reschedules and constant occupancy churn reuse that storage.
    private ref Link At(int id) => ref _pages[(id - 1) >> PageShift]![(id - 1) & (PageSize - 1)];

    private int TakeSlot()
    {
        if ((Count & (PageSize - 1)) == 0)
        {
            int index = Count >> PageShift;
            if (index >= _pages.Length)
                Array.Resize(ref _pages, Math.Max(1, index * 2));
            _pages[index] ??= new Link[PageSize];
        }
        return checked(Count + 1);
    }

    private bool Owns(T node, int id) =>
        id > 0 && id <= Count && ReferenceEquals(At(id).Item, node);

    internal int GetBucketId(T node) => Owns(node, node.TimerSlot) ? node.TimerBucket : -1;

    // The link identity is the entry, never its position. Move the last
    // link into the hole, preserving bucket order and any pending boundary.
    // At most one empty page survives a drop in the number of timers.
    private void ReleaseSlot(int id, T node)
    {
        node.TimerSlot = 0;
        int last = Count--;
        if (id != last)
        {
            ref var moved = ref At(id);
            moved = At(last);
            moved.Item!.TimerSlot = id;
            ref var bucket = ref _buckets[moved.Item.TimerBucket];
            if (bucket.Frontier == last)
                bucket.Frontier = id;
            if (moved.Previous == 0)
                bucket.Head = id;
            else
                At(moved.Previous).Next = id;
            if (moved.Next == 0)
                bucket.Tail = id;
            else
                At(moved.Next).Previous = id;
        }
        At(last) = default;
        if ((Count & (PageSize - 1)) == 0)
        {
            int spare = (Count >> PageShift) + 1;
            if (spare < _pages.Length)
                _pages[spare] = null;
        }
    }

    /// <summary>
    /// Advances to a monotonic normalized timestamp and returns due nodes.
    /// </summary>
    /// <param name="now">The new timestamp, represented as an unchecked <see cref="ulong"/>.</param>
    /// <param name="budget">The maximum number of nodes to visit in this call.</param>
    /// <returns>A bounded batch and continuation state.</returns>
    internal TimerAdvanceResult<T> Advance(ulong now, int budget)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budget);
        ValidateAdvance(now);

        ulong previous = CurrentTime;
        if (IsForward(previous, now))
        {
            EnqueueElapsedBuckets(previous, now);
            CurrentTime = now;
        }
        // Backward clock movement leaves CurrentTime unchanged. Existing due work
        // can still be drained at the current monotonic time.

        if (_work.Count == 0)
        {
            int current = BucketIndex(0, CurrentTime);
            if (budget > 0 && (_levels[0].Occupied & (1UL << current)) == 0)
            {
                return new TimerAdvanceResult<T>(Array.Empty<T>(), false);
            }
            Enqueue(0, current);
        }

        List<T>? dueNodes = null;

        while (budget > 0 && _work.Count != 0)
        {
            ProcessBucket(ref _buckets[_work.Dequeue()], ref budget, ref dueNodes);
        }

        // A non-empty result owns its list even if a later advance runs before enumeration.
        return new TimerAdvanceResult<T>(
            dueNodes is null ? Array.Empty<T>() : dueNodes,
            HasPendingWork
        );
    }

    // Ownership transfers only when the caller has finished with the
    // whole result. A nested advance cannot reuse an outstanding batch.
    internal void ReturnBatch(TimerAdvanceResult<T> result)
    {
        if (result.DueNodes is List<T> batch)
        {
            batch.Clear();
            _spare = batch;
        }
    }

    internal ulong GetNextDelay()
    {
        if (HasPendingWork)
        {
            return 0;
        }

        ulong minimum = ulong.MaxValue;
        for (int level = 0; level < _levels.Length; level++)
        {
            ulong occupied = _levels[level].Occupied;
            if (occupied == 0)
            {
                continue;
            }
            ulong span = TimerWheelMetadata.BucketSpans[level];
            int count = TimerWheelMetadata.BucketCounts[level];
            int current = BucketIndex(level, CurrentTime);
            // The first occupied bucket in cyclic order gives the minimum for this
            // level. Wrap at the actual level width, including the single outer bucket.
            ulong ahead = occupied >> current;
            int distance =
                ahead != 0
                    ? BitOperations.TrailingZeroCount(ahead)
                    : count - current + BitOperations.TrailingZeroCount(occupied);
            if (distance == 0 && level == 0)
            {
                return 0;
            }
            // The current slot on a coarser level wakes at its next boundary.
            ulong delay = (ulong)Math.Max(1, distance) * span - CurrentTime % span;
            minimum = Math.Min(minimum, delay);
        }

        return minimum;
    }

    internal void AssertInvariants()
    {
        HashSet<int> seen = [];
        HashSet<byte> visits = [.. _work];
        if (visits.Count != _work.Count)
            throw new InvalidOperationException("A bucket was queued twice.");
        foreach (Bucket bucket in _buckets)
        {
            bool occupied = (_levels[bucket.Level].Occupied & (1UL << bucket.Index)) != 0;
            if (occupied != (bucket.Head != 0))
                throw new InvalidOperationException("Timer bucket occupancy is inconsistent.");
            int previous = 0;
            bool foundFrontier = bucket.Frontier == 0;
            for (int id = bucket.Head; id != 0; id = At(id).Next)
            {
                ref var link = ref At(id);
                if (
                    id > Count
                    || link.Item?.TimerSlot != id
                    || !seen.Add(id)
                    || link.Item.TimerBucket != bucket.Id
                    || link.Previous != previous
                )
                    throw new InvalidOperationException("A timer bucket link is inconsistent.");
                previous = id;
                foundFrontier |= id == bucket.Frontier;
            }

            if (
                !foundFrontier
                || (bucket.Frontier != 0 && bucket.Visit != Visit.Resume)
                || visits.Remove(bucket.Id) != (bucket.Visit != Visit.None)
            )
                throw new InvalidOperationException("A pending timer prefix is inconsistent.");

            if (bucket.Tail != previous)
                throw new InvalidOperationException("A timer bucket tail is inconsistent.");
        }

        if (seen.Count != Count || visits.Count != 0)
            throw new InvalidOperationException("Timer wheel count is inconsistent.");
    }

    private void ProcessBucket(ref Bucket bucket, ref int budget, ref List<T>? dueNodes)
    {
        // One pass stops at its original tail, even when the tail moves
        // or is unlinked between slices. New links wait for another visit.
        if (bucket.Visit == Visit.Fresh)
            bucket.Frontier = bucket.Tail;
        bucket.Visit = Visit.None;
        while (bucket.Frontier != 0)
        {
            int id = bucket.Head;
            var node = At(id).Item!;
            Unlink(id);
            if (IsDue(node.TimerDeadline, CurrentTime))
            {
                ReleaseSlot(id, node);
                if (dueNodes is null)
                {
                    dueNodes = _spare ?? [];
                    _spare = null;
                }
                dueNodes.Add(node);
            }
            else
                LinkToWheel(id, node.TimerDeadline);
            if (--budget == 0)
            {
                bucket.Visit = Visit.Resume;
                _work.Enqueue(bucket.Id);
                break;
            }
        }
    }

    private void EnqueueElapsedBuckets(ulong previous, ulong now)
    {
        ulong distance = now - previous;
        if (distance == 0)
        {
            return;
        }

        for (int level = TimerWheelMetadata.BucketCounts.Length - 1; level >= 0; level--)
        {
            ulong span = TimerWheelMetadata.BucketSpans[level];
            ulong previousTick = previous / span;
            ulong currentTick = now / span;
            ulong tickDelta = currentTick - previousTick;
            if (tickDelta == 0)
            {
                continue;
            }

            // Visit only occupied buckets, still in elapsed order. An empty one
            // has nothing to expire or cascade.
            int width = TimerWheelMetadata.BucketCounts[level];
            ulong count = Math.Min((ulong)width, tickDelta + 1);
            int first = (int)(previousTick & (ulong)(width - 1));
            ulong occupied = _levels[level].Occupied;
            ulong elapsed = occupied >> first;
            if (first != 0)
                elapsed |= occupied << (width - first);
            if (count < 64)
                elapsed &= (1UL << (int)count) - 1;
            for (; elapsed != 0; elapsed &= elapsed - 1)
                Enqueue(level, (first + BitOperations.TrailingZeroCount(elapsed)) & (width - 1));
        }
    }

    private void Enqueue(int level, int index)
    {
        ref Bucket bucket = ref GetBucket(level, index);
        if (bucket.Visit == Visit.None)
            _work.Enqueue(bucket.Id);

        // Time can move past a partially drained bucket. Refresh its
        // boundary so recently added timers do not wait a rotation.
        bucket.Visit = Visit.Fresh;
        bucket.Frontier = 0;
    }

    private void LinkToWheel(int id, ulong deadline)
    {
        int level = FindLevel(deadline);
        int index = IsDue(deadline, CurrentTime)
            ? BucketIndex(0, CurrentTime)
            : BucketIndex(level, deadline);
        ref Bucket bucket = ref GetBucket(level, index);
        ref var link = ref At(id);
        link.Item!.TimerBucket = bucket.Id;
        link.Previous = bucket.Tail;
        link.Next = 0;
        if (bucket.Tail == 0)
        {
            bucket.Head = id;
            _levels[level].Occupied |= 1UL << index;
        }
        else
            At(bucket.Tail).Next = id;

        bucket.Tail = id;
    }

    private void Unlink(int id)
    {
        ref var link = ref At(id);
        ref Bucket bucket = ref _buckets[link.Item!.TimerBucket];
        // Shrink only the captured prefix. If the last eligible item
        // was its head, the next slice must leave all newcomers alone.
        if (bucket.Frontier == id)
            bucket.Frontier = link.Previous;
        if (link.Previous == 0)
        {
            bucket.Head = link.Next;
            if (link.Next == 0)
                _levels[bucket.Level].Occupied &= ~(1UL << bucket.Index);
        }
        else
            At(link.Previous).Next = link.Next;
        if (link.Next == 0)
            bucket.Tail = link.Previous;
        else
            At(link.Next).Previous = link.Previous;
    }

    private ref Bucket GetBucket(int level, int index) =>
        ref _buckets[_levels[level].Offset + index];

    private int FindLevel(ulong deadline)
    {
        ulong distance = deadline - CurrentTime;
        if (unchecked((long)distance) <= 0)
        {
            return 0;
        }

        for (int level = 0; level < TimerWheelMetadata.BucketSpans.Length - 1; level++)
        {
            if (distance < TimerWheelMetadata.BucketSpans[level + 1])
            {
                return level;
            }
        }

        return TimerWheelMetadata.BucketSpans.Length - 1;
    }

    private static int BucketIndex(int level, ulong time)
    {
        return (int)(
            (time / TimerWheelMetadata.BucketSpans[level])
            & (ulong)(TimerWheelMetadata.BucketCounts[level] - 1)
        );
    }

    private static bool IsDue(ulong deadline, ulong now)
    {
        return unchecked((long)(deadline - now)) <= 0;
    }

    private static bool IsForward(ulong previous, ulong current)
    {
        return unchecked((long)(current - previous)) >= 0;
    }

    private void ValidateDeadline(ulong deadline)
    {
        if (deadline > CurrentTime && deadline - CurrentTime > long.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deadline),
                deadline,
                "A timer deadline must be within long.MaxValue normalized ticks of the wheel clock."
            );
        }
    }

    private void ValidateAdvance(ulong now)
    {
        if (now > CurrentTime && now - CurrentTime > long.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(now),
                now,
                "A timer advance must not exceed long.MaxValue normalized ticks."
            );
        }
    }

    private enum Visit : byte
    {
        None,
        Fresh,
        Resume,
    }

    private struct Level
    {
        internal int Offset;
        internal ulong Occupied;
    }

    private struct Link
    {
        internal T? Item;
        internal int Previous;
        internal int Next;
    }

    private struct Bucket(int id, int level, int index)
    {
        // The five levels have 165 buckets in total.
        internal readonly byte Id = checked((byte)id);
        internal Visit Visit;
        internal readonly byte Level = checked((byte)level);
        internal readonly byte Index = checked((byte)index);
        internal int Head;
        internal int Tail;
        internal int Frontier;
    }
}
