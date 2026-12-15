using System.IO;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Payload;
using Serilog.Formatting;
using Serilog.Formatting.Json;

namespace Muonroi.Observability.Logging;

/// <summary>
/// Serilog formatter that writes each event as one Elastic Common Schema JSON line through
/// <see cref="MEcsDocumentWriter"/>. Property names written by the Muonroi enrichers (<c>TenantId</c>,
/// <c>UserId</c>, <c>CorrelationId</c>, <c>TraceId</c>, <c>SpanId</c>, <c>SourceContext</c>) are mapped to
/// their ECS fields; structured values go to <c>extra.data</c>.
/// </summary>
/// <param name="writer">The ECS writer; it provides the service identity.</param>
public sealed class MEcsSerilogFormatter(MEcsDocumentWriter writer) : ITextFormatter
{
    private const string SourceContext = "SourceContext";

    // Same bound as MLogPayloadOptions.MaxBytes: a larger structure is replaced by an omission marker.
    private const int MaxPayloadChars = 16_384;

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["TenantId"] = "tenant.id",
        ["UserId"] = "user.id",
        ["CorrelationId"] = "trace.correlation_id",
        ["TraceId"] = "trace.id",
        ["SpanId"] = "span.id"
    };

    // Service and host identity come from the writer; the enricher copies would only duplicate them.
    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "service.name", "service.environment", "service.version", "host.hostname", "host.name"
    };

    private readonly MEcsDocumentWriter _writer = MGuard.NotNull(writer);
    private readonly JsonValueFormatter _valueFormatter = new(typeTagName: null);

    /// <inheritdoc />
    public void Format(LogEvent logEvent, TextWriter output)
    {
        MGuard.NotNull(logEvent);
        MGuard.NotNull(output);

        string category = string.Empty;
        var properties = new List<KeyValuePair<string, object?>>(logEvent.Properties.Count + 2);
        foreach (KeyValuePair<string, LogEventPropertyValue> property in logEvent.Properties)
        {
            if (property.Key == SourceContext && property.Value is ScalarValue { Value: string source })
            {
                category = source;
                continue;
            }

            if (Dropped.Contains(property.Key))
            {
                continue;
            }

            string key = Aliases.TryGetValue(property.Key, out string? alias) ? alias : property.Key;
            properties.Add(new(key, ToValue(property.Value)));
        }

        if (logEvent.TraceId is { } traceId && !logEvent.Properties.ContainsKey("TraceId"))
        {
            properties.Add(new("trace.id", traceId.ToHexString()));
        }

        if (logEvent.SpanId is { } spanId && !logEvent.Properties.ContainsKey("SpanId"))
        {
            properties.Add(new("span.id", spanId.ToHexString()));
        }

        var record = new MEcsLogRecord(
            logEvent.Timestamp,
            ToLevel(logEvent.Level),
            category,
            logEvent.RenderMessage(System.Globalization.CultureInfo.InvariantCulture),
            logEvent.MessageTemplate.Text,
            logEvent.Exception,
            properties);
        output.Write(_writer.Format(record));
        output.WriteLine();
    }

    private object? ToValue(LogEventPropertyValue value)
    {
        if (value is ScalarValue scalar)
        {
            return scalar.Value;
        }

        // Structures, sequences and dictionaries become JSON, written under extra.data.
        using var json = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        _valueFormatter.Format(value, json);
        string text = json.ToString();
        // The writer masks MLogJson values again, so Serilog-destructured secrets are masked too.
        return text.Length > MaxPayloadChars ? $"[OMITTED: payload of {text.Length} chars]" : new MLogJson(text);
    }

    private static LogLevel ToLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => LogLevel.Trace,
        LogEventLevel.Debug => LogLevel.Debug,
        LogEventLevel.Information => LogLevel.Information,
        LogEventLevel.Warning => LogLevel.Warning,
        LogEventLevel.Error => LogLevel.Error,
        _ => LogLevel.Critical
    };
}
