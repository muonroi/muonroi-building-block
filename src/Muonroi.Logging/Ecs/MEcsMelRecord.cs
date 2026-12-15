namespace Muonroi.Logging.Ecs;

/// <summary>Builds an <see cref="MEcsLogRecord"/> from what an MEL provider receives (state, formatter, scopes), so every
/// Muonroi ECS output (console formatter, ECS file sink) maps a record the same way.</summary>
public static class MEcsMelRecord
{
    private const string TextScopeKey = "scope";
    private const string OriginalFormat = "{OriginalFormat}";

    /// <summary>
    /// Collects the properties: key/value scopes in order (a scope's <c>{OriginalFormat}</c> skipped), text-valued
    /// scopes as text, any other scope joined with <c>" => "</c> under <c>scope</c>, then the state pairs last so
    /// message args win over scope values with the same key.
    /// </summary>
    /// <typeparam name="TState">The MEL state type.</typeparam>
    /// <param name="timestamp">The record time.</param>
    /// <param name="level">The log level.</param>
    /// <param name="category">The logger category.</param>
    /// <param name="state">The MEL state (message args and <c>{OriginalFormat}</c>).</param>
    /// <param name="exception">The exception, if any.</param>
    /// <param name="formatter">The MEL formatter that renders the message.</param>
    /// <param name="scopes">The active scopes, if the provider supports them.</param>
    /// <returns>The provider-neutral record.</returns>
    public static MEcsLogRecord Create<TState>(
        DateTimeOffset timestamp,
        LogLevel level,
        string category,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string>? formatter,
        IExternalScopeProvider? scopes)
    {
        var properties = new List<KeyValuePair<string, object?>>();
        List<string>? textScopes = null;
        scopes?.ForEachScope((scope, _) =>
        {
            if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (KeyValuePair<string, object?> pair in pairs)
                {
                    // A scope's template is not the record's template.
                    if (pair.Key != OriginalFormat)
                    {
                        properties.Add(pair);
                    }
                }
            }
            else if (scope is IEnumerable<KeyValuePair<string, string?>> texts)
            {
                foreach (KeyValuePair<string, string?> pair in texts)
                {
                    properties.Add(new(pair.Key, pair.Value));
                }
            }
            else if (scope != null)
            {
                (textScopes ??= []).Add(Convert.ToString(scope, CultureInfo.InvariantCulture) ?? string.Empty);
            }
        }, properties);

        if (textScopes != null)
        {
            properties.Add(new(TextScopeKey, string.Join(" => ", textScopes)));
        }

        // State last: message args win over scope values with the same key.
        if (state is IEnumerable<KeyValuePair<string, object?>> args)
        {
            properties.AddRange(args);
        }

        string message = formatter?.Invoke(state, exception) ?? string.Empty;
        return new MEcsLogRecord(timestamp, level, category, message, null, exception, properties);
    }
}
