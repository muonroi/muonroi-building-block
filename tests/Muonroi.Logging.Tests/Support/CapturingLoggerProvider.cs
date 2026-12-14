namespace Muonroi.Logging.Tests.Support;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

/// <summary>One log call as seen by a provider: level, rendered message and the flattened scopes active at that moment.</summary>
public sealed record CapturedLog(
    string Category,
    LogLevel Level,
    string Message,
    IReadOnlyDictionary<string, string?> Scope,
    string? OriginalFormat);

/// <summary>
/// Provider that records every log call together with the external scopes that MEL exposes at the
/// moment of the call. Scopes that are key/value lists are flattened; later keys win.
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<CapturedLog> Records { get; } = new();

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scope = new Dictionary<string, string?>(StringComparer.Ordinal);
            owner._scopes.ForEachScope(static (s, acc) => Flatten(s, acc), scope);

            string? originalFormat = null;
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (KeyValuePair<string, object?> pair in pairs)
                {
                    if (pair.Key == "{OriginalFormat}")
                    {
                        originalFormat = pair.Value?.ToString();
                    }
                }
            }

            owner.Records.Enqueue(new CapturedLog(category, logLevel, formatter(state, exception), scope, originalFormat));
        }

        private static void Flatten(object? state, Dictionary<string, string?> acc)
        {
            switch (state)
            {
                case IEnumerable<KeyValuePair<string, object?>> pairs:
                    foreach (KeyValuePair<string, object?> kv in pairs)
                    {
                        acc[kv.Key] = kv.Value?.ToString();
                    }
                    break;
                default:
                    acc["scope"] = state?.ToString();
                    break;
            }
        }
    }
}
