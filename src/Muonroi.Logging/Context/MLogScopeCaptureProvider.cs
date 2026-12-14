namespace Muonroi.Logging.Context;

/// <summary>
/// A logger provider that writes nothing. It exists to receive the <see cref="IExternalScopeProvider"/>
/// that <see cref="LoggerFactory"/> shares with providers, so scopes opened through any
/// <see cref="ILogger"/> (framework request scopes, <c>BeginScope</c> calls) can be snapshotted on the
/// calling thread before a record is queued. When the host replaces <see cref="ILoggerFactory"/>,
/// no scope provider is attached and <see cref="CopyTo"/> copies nothing.
/// </summary>
public sealed class MLogScopeCaptureProvider : ILoggerProvider, ISupportExternalScope
{
    private const string OriginalFormatKey = "{OriginalFormat}";
    private const string UnstructuredScopeKey = "scope";

    private volatile IExternalScopeProvider? _scopeProvider;

    /// <inheritdoc />
    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        _scopeProvider = scopeProvider;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        return global::Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    /// <summary>
    /// Copies the active scopes into <paramref name="target"/>: key/value scopes by key (inner scopes win,
    /// <c>{OriginalFormat}</c> skipped); any other scope state as text under the key <c>scope</c>.
    /// </summary>
    /// <param name="target">The dictionary that receives the scope values.</param>
    public void CopyTo(IDictionary<string, object?> target)
    {
        MGuard.NotNull(target);
        IExternalScopeProvider? provider = _scopeProvider;
        if (provider is null)
        {
            return;
        }

        List<string>? unstructured = null;
        provider.ForEachScope((state, dictionary) =>
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (KeyValuePair<string, object?> pair in pairs)
                {
                    if (pair.Key != OriginalFormatKey)
                    {
                        dictionary[pair.Key] = pair.Value;
                    }
                }
            }
            else if (state is not null)
            {
                (unstructured ??= []).Add(state.ToString() ?? string.Empty);
            }
        }, target);

        if (unstructured is not null)
        {
            target[UnstructuredScopeKey] = unstructured.ToArray();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Owns no resources: the scope provider belongs to the logger factory.
    }
}
