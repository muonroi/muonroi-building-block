namespace Muonroi.Mediator.Mediator.Context;

/// <summary>
/// A scoped, per-request property bag that allows pipeline behaviors to share data
/// without direct coupling. Resolved from DI as a scoped service.
/// </summary>
public interface IRequestContextBag
{
    /// <summary>Sets a value by key. Overwrites any existing value for the same key.</summary>
    void Set<T>(string key, T value);

    /// <summary>Returns the value for the given key, or default(T) if not present.</summary>
    T? Get<T>(string key);

    /// <summary>Returns true if the given key exists in the bag.</summary>
    bool Contains(string key);
}

/// <summary>
/// Default in-memory <see cref="IRequestContextBag"/> implementation backed by a <see cref="Dictionary{TKey, TValue}"/>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mediator.Core uses standard .NET guards.")]
public sealed class MRequestContextBag : IRequestContextBag
{
    private readonly Dictionary<string, object?> _data = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public void Set<T>(string key, T value)
    {
        ArgumentNullException.ThrowIfNull(key);
        _data[key] = value;
    }

    /// <inheritdoc/>
    public T? Get<T>(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _data.TryGetValue(key, out object? v) && v is T typed ? typed : default;
    }

    /// <inheritdoc/>
    public bool Contains(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _data.ContainsKey(key);
    }
}
