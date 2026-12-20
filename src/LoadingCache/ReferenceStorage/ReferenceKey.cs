using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace LoadingCache.ReferenceStorage;

// Stable identity survives collection. Only the exact handle can match a
// dead key. A live lookup never needs to allocate a strong probe wrapper.
internal sealed class ReferenceKey<TKey>
    where TKey : notnull
{
    private readonly WeakReference<object> _weakTarget;

    private ReferenceKey(TKey key, int identityHash)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (typeof(TKey).IsValueType)
            throw new InvalidOperationException("Weak keys require a reference type.");
        IdentityHash = identityHash;
        _weakTarget = new WeakReference<object>(key);
    }

    internal int IdentityHash { get; }
    internal bool IsCollected => !_weakTarget.TryGetTarget(out _);

    internal static ReferenceKey<TKey> CreateWeak(TKey key) =>
        new(key, RuntimeHelpers.GetHashCode(key));

    internal static ReferenceKey<TKey> CreateWeakForTesting(TKey key, int identityHash) =>
        new(key, identityHash);

    internal bool TryGetTarget([MaybeNullWhen(false)] out TKey target)
    {
        if (_weakTarget.TryGetTarget(out object? value) && value is TKey typed)
        {
            target = typed;
            return true;
        }

        target = default!;
        return false;
    }

    /// <summary>
    /// Tests whether a live candidate is the same object as this key target.
    /// </summary>
    internal bool Matches(TKey candidate)
    {
        if (candidate is null)
        {
            throw new ArgumentNullException(nameof(candidate));
        }

        return TryGetTarget(out TKey? target) && ReferenceEquals(target, candidate);
    }

    /// <summary>
    /// Tests exact wrapper identity or live target identity.
    /// </summary>
    internal bool IsSameIdentity(ReferenceKey<TKey> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (IdentityHash != other.IdentityHash)
        {
            return false;
        }

        if (!TryGetTarget(out TKey? left) || !other.TryGetTarget(out TKey? right))
        {
            return false;
        }

        return ReferenceEquals(left, right);
    }
}

// Bulk prefetch fencing stores weak handles and probes them with raw keys.
internal sealed class WeakKeyObjectComparer<TKey> : IEqualityComparer<object>
    where TKey : notnull
{
    internal static WeakKeyObjectComparer<TKey> Instance { get; } = new();

    public new bool Equals(object? x, object? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x is null || y is null)
        {
            return false;
        }

        if (GetHashCode(x) != GetHashCode(y))
        {
            return false;
        }

        if (x is ReferenceKey<TKey> xReference)
        {
            return y is ReferenceKey<TKey> yReference
                ? xReference.IsSameIdentity(yReference)
                : y is TKey yKey && xReference.Matches(yKey);
        }

        if (y is ReferenceKey<TKey> yReferenceOnly)
        {
            return x is TKey xKey && yReferenceOnly.Matches(xKey);
        }

        return ReferenceEquals(x, y);
    }

    public int GetHashCode(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return obj is ReferenceKey<TKey> reference
            ? reference.IdentityHash
            : RuntimeHelpers.GetHashCode(obj);
    }
}

/// <summary>Reference-identity comparer for public key snapshots in weak-key mode.</summary>
internal sealed class ReferenceIdentityComparer<TKey> : IEqualityComparer<TKey>
    where TKey : notnull
{
    internal static ReferenceIdentityComparer<TKey> Instance { get; } = new();

    public bool Equals(TKey? x, TKey? y) => ReferenceEquals(x, y);

    public int GetHashCode(TKey obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return RuntimeHelpers.GetHashCode(obj);
    }
}
