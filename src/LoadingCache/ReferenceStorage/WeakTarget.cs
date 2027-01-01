using System.Diagnostics.CodeAnalysis;

namespace LoadingCache.ReferenceStorage;

// A mapping already owns its hash and identity. Store only the GC handle
// here. The default target means this side of the mapping is strong.
internal readonly struct WeakTarget<T>
    where T : notnull
{
    private readonly WeakReference<object>? _reference;

    internal WeakTarget(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (typeof(T).IsValueType)
            throw new InvalidOperationException("Weak targets require a reference type.");
        _reference = new WeakReference<object>(value);
    }

    internal bool IsWeak => _reference is not null;

    internal bool IsCollected => _reference is not null && !_reference.TryGetTarget(out _);

    internal bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        if (
            _reference is not null
            && _reference.TryGetTarget(out object? target)
            && target is T typed
        )
        {
            value = typed;
            return true;
        }

        value = default;
        return false;
    }
}
