namespace Muonroi.RuleEngine.Abstractions;

/// <summary>
/// Stores facts shared between rules during orchestration.
/// </summary>
public class FactBag
{
    private readonly Dictionary<string, object?> _facts = [];

    /// <summary>
    /// Gets or sets a fact value associated with the specified key.
    /// </summary>
    /// <param name="key">The key of the fact.</param>
    /// <returns>The fact value if it exists; otherwise, <c>null</c>.</returns>
    public object? this[string key]
    {
        get => _facts.TryGetValue(key, out object? value) ? value : null;
#pragma warning disable MSTD0002 // FactBag intentionally stores object? values; null-forgiving cast preserves the nullable dict contract without blocking null entries
        set => _facts[key] = value!;
#pragma warning restore MSTD0002
    }

    /// <summary>
    /// Attempts to retrieve a fact and cast it to the specified type.
    /// </summary>
    /// <typeparam name="T">The type to cast the fact to.</typeparam>
    /// <param name="key">The key of the fact.</param>
    /// <param name="value">When this method returns, contains the fact value cast to <typeparamref name="T"/> if found; otherwise, the default value of <typeparamref name="T"/>.</param>
    /// <returns><c>true</c> if the fact was found and cast successfully; otherwise, <c>false</c>.</returns>
    public bool TryGet<T>(string key, out T? value)
    {
        if (_facts.TryGetValue(key, out object? obj) && obj is T typed)
        {
            value = typed;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Adds or updates a fact.</summary>
    public void Set<T>(string key, T value)
    {
        _facts[key] = value;
    }

    /// <summary>Retrieves a fact by key.</summary>
    public T? Get<T>(string key)
    {
        if (!_facts.TryGetValue(key, out object? value) || value == null) return default;
        if (value is T t) return t;

        // Handle JsonElement from external engines (like Microsoft RulesEngine)
        if (value is System.Text.Json.JsonElement je)
        {
            try
            {
                object? converted = je.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.Number when typeof(T) == typeof(int) => je.GetInt32(),
                    System.Text.Json.JsonValueKind.Number when typeof(T) == typeof(long) => je.GetInt64(),
                    System.Text.Json.JsonValueKind.Number when typeof(T) == typeof(double) => je.GetDouble(),
                    System.Text.Json.JsonValueKind.Number when typeof(T) == typeof(decimal) => je.GetDecimal(),
                    System.Text.Json.JsonValueKind.String => je.GetString(),
                    System.Text.Json.JsonValueKind.True => true,
                    System.Text.Json.JsonValueKind.False => false,
                    _ => null
                };
                if (converted is T typed) return typed;
            }
            catch { /* ignore conversion errors and return default */ }
        }

        return default;
    }

    /// <summary>Returns a read-only view of stored facts.</summary>
    public IReadOnlyDictionary<string, object?> AsReadOnly()
    {
        return _facts;
    }

    /// <summary>
    /// Returns an independent copy of the current facts, suitable as a
    /// before/after snapshot for <see cref="DecisionTraceDiff"/>.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Snapshot()
    {
        return new Dictionary<string, object?>(_facts, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Removes a fact from the bag.</summary>
    /// <param name="key">The fact key to remove.</param>
    /// <returns><c>true</c> when the fact existed and was removed.</returns>
    public bool Remove(string key)
    {
        return _facts.Remove(key);
    }

    /// <summary>
    /// Gets a collection of keys present in the fact bag.
    /// </summary>
    public IEnumerable<string> Keys => _facts.Keys;

    /// <summary>Gets the number of facts currently stored.</summary>
    public int Count => _facts.Count;

    /// <summary>
    /// Creates a shallow copy of this bag. Values themselves are shared, so
    /// mutating a mutable fact value is visible through both bags; adding,
    /// replacing or removing entries is not.
    /// </summary>
    /// <returns>An independent bag holding the same fact values.</returns>
    public FactBag Clone()
    {
        FactBag copy = new();
        foreach ((string key, object? value) in _facts)
        {
#pragma warning disable MSTD0002 // Same nullable-dict contract as the indexer setter: null fact values are legitimate entries.
            copy._facts[key] = value!;
#pragma warning restore MSTD0002
        }

        return copy;
    }
}