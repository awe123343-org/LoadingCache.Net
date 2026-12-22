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
    internal static long NextOwnerId;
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
    where T : notnull
{
    // The base unit is one normalized tick. The parent engine converts its
    // TimeProvider timestamp into this unit before crossing the module boundary.
    private readonly Bucket[] _buckets;
    private readonly Queue<BucketWork> _work = new();
    private readonly Level[] _levels;
    private readonly long _ownerId = Interlocked.Increment(ref TimerWheelMetadata.NextOwnerId);
    internal ulong CurrentTime { get; private set; }
    private ulong _nextLinkSequence;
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

    internal void Schedule(IdentityTimerNode<T> node, ulong deadline)
    {
        ArgumentNullException.ThrowIfNull(node);
        ValidateDeadline(deadline);
        if (node.IsRetired)
        {
            throw new InvalidOperationException("A retired timer node cannot be scheduled.");
        }

        if (node.IsScheduled || node.OwnerId != 0)
        {
            throw new InvalidOperationException("A timer node is already scheduled.");
        }

        node.SetDeadline(deadline);
        LinkToWheel(node);
        Count++;
    }

    internal bool Deschedule(IdentityTimerNode<T> node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!IsOwned(node) || !node.IsScheduled)
        {
            return false;
        }

        Unlink(node);
        Count--;
        return true;
    }

    internal bool Reschedule(IdentityTimerNode<T> node, ulong deadline)
    {
        ArgumentNullException.ThrowIfNull(node);
        ValidateDeadline(deadline);
        if (node.IsRetired || !IsOwned(node) || !node.IsScheduled)
        {
            return false;
        }

        Unlink(node);
        Count--;
        node.SetDeadline(deadline);
        LinkToWheel(node);
        Count++;
        return true;
    }

    internal bool Retire(IdentityTimerNode<T> node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.IsRetired || (node.IsScheduled && !IsOwned(node)))
        {
            return false;
        }

        Deschedule(node);
        node.Retire();
        return true;
    }

    // Teardown only: unlike Advance, retiring the entire wheel is deliberately unbounded.
    // Detached due nodes already belong to the caller and are not reachable through buckets.
    internal void RetireAll()
    {
        for (int id = 0; id < _buckets.Length; id++)
        {
            while (_buckets[id].Head is { } node)
            {
                Retire(node);
            }
        }

        _work.Clear();
        for (int level = 0; level < _levels.Length; level++)
        {
            _levels[level].Queued = 0;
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
                return new TimerAdvanceResult<T>(Array.Empty<IdentityTimerNode<T>>(), false);
            }
            Enqueue(0, current);
        }

        List<IdentityTimerNode<T>>? dueNodes = null;

        while (budget > 0 && _work.Count != 0)
        {
            BucketWork work = _work.Dequeue();
            _levels[work.Level].Queued &= ~(1UL << work.Index);
            ProcessBucket(work, ref budget, ref dueNodes);
        }

        // A non-empty result owns its list even if a later advance runs before enumeration.
        return new TimerAdvanceResult<T>(
            dueNodes is null ? Array.Empty<IdentityTimerNode<T>>() : dueNodes,
            HasPendingWork
        );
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
        HashSet<IdentityTimerNode<T>> seen = [];
        int count = 0;

        foreach (Bucket bucket in _buckets)
        {
            bool occupied = (_levels[bucket.Level].Occupied & (1UL << bucket.Index)) != 0;
            if (occupied != (bucket.Head is not null))
            {
                throw new InvalidOperationException("Timer bucket occupancy is inconsistent.");
            }
            IdentityTimerNode<T>? previous = null;
            ulong previousSequence = 0;
            for (IdentityTimerNode<T>? node = bucket.Head; node is not null; node = node.Next)
            {
                if (!seen.Add(node))
                {
                    throw new InvalidOperationException("A timer node appears more than once.");
                }

                if (
                    node.BucketId != bucket.Id
                    || node.OwnerId != _ownerId
                    || node.LinkSequence == 0
                    || node.LinkSequence <= previousSequence
                    || node.Previous != previous
                    || node.IsRetired
                )
                {
                    throw new InvalidOperationException("A timer bucket link is inconsistent.");
                }

                previous = node;
                previousSequence = node.LinkSequence;
                count++;
            }

            if (bucket.Tail != previous)
            {
                throw new InvalidOperationException("A timer bucket tail is inconsistent.");
            }
        }

        if (count != Count)
        {
            throw new InvalidOperationException("Timer wheel count is inconsistent.");
        }
    }

    private void ProcessBucket(
        BucketWork work,
        ref int budget,
        ref List<IdentityTimerNode<T>>? dueNodes
    )
    {
        ref Bucket bucket = ref GetBucket(work.Level, work.Index);
        IdentityTimerNode<T>? node = bucket.Head;
        ulong frontier = work.FrontierSequence;
        if (frontier == 0)
        {
            frontier = bucket.Tail?.LinkSequence ?? 0;
        }

        while (node is not null)
        {
            IdentityTimerNode<T>? next = node.Next;

            // Nodes linked after this work item was captured belong to a later
            // logical batch. They must not be consumed by this continuation,
            // even when the original tail was descheduled or rescheduled.
            if (node.LinkSequence > frontier)
            {
                // Every link is appended at the bucket tail with a strictly
                // increasing sequence. The first post-frontier node proves
                // that no later node belongs to this work item, so stop rather
                // than scanning an unbounded suffix without consuming budget.
                break;
            }

            Unlink(node);
            Count--;

            budget--;
            Process(node, ref dueNodes);

            if (budget == 0)
            {
                Enqueue(work.Level, work.Index, frontier);
                break;
            }

            node = next;
        }
    }

    private void Process(IdentityTimerNode<T> node, ref List<IdentityTimerNode<T>>? dueNodes)
    {
        if (node.IsRetired)
        {
            return;
        }

        if (IsDue(node.Deadline, CurrentTime))
        {
            node.BucketId = IdentityTimerNode<T>.NotScheduled;
            node.OwnerId = 0;
            node.Previous = null;
            node.Next = null;
            (dueNodes ??= []).Add(node);
            return;
        }

        LinkToWheel(node);
        Count++;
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

    private void Enqueue(int level, int index, ulong frontierSequence = 0)
    {
        ulong mask = 1UL << index;
        if ((_levels[level].Queued & mask) != 0)
        {
            return;
        }

        _levels[level].Queued |= mask;
        _work.Enqueue(new BucketWork(level, index, frontierSequence));
    }

    private void LinkToWheel(IdentityTimerNode<T> node)
    {
        int level = FindLevel(node.Deadline);
        int index = IsDue(node.Deadline, CurrentTime)
            ? BucketIndex(0, CurrentTime)
            : BucketIndex(level, node.Deadline);
        ref Bucket bucket = ref GetBucket(level, index);

        if (_nextLinkSequence == ulong.MaxValue)
        {
            throw new InvalidOperationException("Timer link sequence exhausted.");
        }

        node.BucketId = bucket.Id;
        node.OwnerId = _ownerId;
        node.LinkSequence = ++_nextLinkSequence;
        node.Previous = bucket.Tail;
        node.Next = null;
        if (bucket.Tail is null)
        {
            bucket.Head = node;
            _levels[level].Occupied |= 1UL << index;
        }
        else
        {
            bucket.Tail.Next = node;
        }

        bucket.Tail = node;
    }

    private void Unlink(IdentityTimerNode<T> node)
    {
        if (node.BucketId < 0)
        {
            return;
        }

        ref Bucket bucket = ref _buckets[node.BucketId];
        IdentityTimerNode<T>? previousNode = node.Previous;
        IdentityTimerNode<T>? nextNode = node.Next;
        if (previousNode is null)
        {
            bucket.Head = nextNode;
            if (nextNode is null)
            {
                _levels[bucket.Level].Occupied &= ~(1UL << bucket.Index);
            }
        }
        else
        {
            previousNode.Next = nextNode;
        }

        if (nextNode is null)
        {
            bucket.Tail = previousNode;
        }
        else
        {
            nextNode.Previous = previousNode;
        }

        node.BucketId = IdentityTimerNode<T>.NotScheduled;
        node.OwnerId = 0;
        node.LinkSequence = 0;
        node.Previous = null;
        node.Next = null;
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

    private bool IsOwned(IdentityTimerNode<T> node)
    {
        return node.OwnerId == _ownerId;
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

    private readonly record struct BucketWork(int Level, int Index, ulong FrontierSequence);

    // The wheel has at most 64 buckets at each level. Queued continuations
    // outlive unlinks, so occupancy and the work queue need independent masks.
    private struct Level
    {
        internal int Offset;
        internal ulong Occupied;
        internal ulong Queued;
    }

    private struct Bucket(int id, int level, int index)
    {
        internal readonly int Id = id;
        internal readonly byte Level = checked((byte)level);
        internal readonly byte Index = checked((byte)index);
        internal IdentityTimerNode<T>? Head;
        internal IdentityTimerNode<T>? Tail;
    }
}
