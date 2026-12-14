namespace Muonroi.Logging.Ecs;

/// <summary>Options for <see cref="MEcsConsoleFormatter"/>: the console options plus the ECS service identity.</summary>
public sealed class MEcsConsoleFormatterOptions : ConsoleFormatterOptions
{
    /// <summary><c>service.name</c>. Default: the entry assembly name.</summary>
    public string? ServiceName { get; set; }

    /// <summary><c>service.version</c>. Default: the entry assembly informational version.</summary>
    public string? ServiceVersion { get; set; }

    /// <summary><c>service.environment</c>. Default: not written.</summary>
    public string? ServiceEnvironment { get; set; }
}

/// <summary>
/// Console formatter <c>muonroi-ecs</c>: writes every record as one ECS JSON line (see
/// <see cref="MEcsDocumentWriter"/>), ready for Filebeat/Elastic Agent → Kibana or Promtail/Alloy → Loki → Grafana.
/// </summary>
public sealed class MEcsConsoleFormatter : ConsoleFormatter, IDisposable
{
    /// <summary>The formatter name to set in <see cref="ConsoleLoggerOptions.FormatterName"/>.</summary>
    public const string FormatterName = "muonroi-ecs";

    private const string TextScopeKey = "scope";
    private const string OriginalFormat = "{OriginalFormat}";

    private readonly MLogMasker _masker;
    private readonly IDisposable? _reload;
    private MEcsDocumentWriter _writer;

    /// <summary>Creates the formatter.</summary>
    /// <param name="options">The formatter options (service identity).</param>
    /// <param name="masking">The masking options used for messages, exception text and values.</param>
    public MEcsConsoleFormatter(IOptionsMonitor<MEcsConsoleFormatterOptions> options, IOptions<MLogMaskingOptions> masking)
        : base(FormatterName)
    {
        MGuard.NotNull(options);
        _masker = new MLogMasker(MGuard.NotNull(masking).Value);
        _writer = CreateWriter(options.CurrentValue);
        _reload = options.OnChange(updated => _writer = CreateWriter(updated));
    }

    /// <inheritdoc />
    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        MGuard.NotNull(textWriter);
        var properties = new List<KeyValuePair<string, object?>>();
        List<string>? textScopes = null;
        scopeProvider?.ForEachScope((scope, _) =>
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
        if (logEntry.State is IEnumerable<KeyValuePair<string, object?>> state)
        {
            properties.AddRange(state);
        }

        string message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception) ?? string.Empty;
        var record = new MEcsLogRecord(DateTimeOffset.UtcNow, logEntry.LogLevel, logEntry.Category, message, null, logEntry.Exception, properties);
        textWriter.Write(_writer.Format(record));
        textWriter.WriteLine();
    }

    /// <inheritdoc />
    public void Dispose() => _reload?.Dispose();

    private MEcsDocumentWriter CreateWriter(MEcsConsoleFormatterOptions options) => new(
        new MEcsOptions
        {
            ServiceName = options.ServiceName,
            ServiceVersion = options.ServiceVersion,
            ServiceEnvironment = options.ServiceEnvironment
        },
        _masker);
}

/// <summary>Registers the <c>muonroi-ecs</c> console formatter.</summary>
public static class MEcsConsoleLoggingExtensions
{
    /// <summary>
    /// Adds the console logger with the <c>muonroi-ecs</c> formatter: one ECS JSON line per record.
    /// </summary>
    /// <param name="builder">The logging builder.</param>
    /// <param name="configure">Optional formatter configuration (service name/version/environment).</param>
    /// <returns>The same builder.</returns>
    public static ILoggingBuilder AddMuonroiEcsConsole(this ILoggingBuilder builder, Action<MEcsConsoleFormatterOptions>? configure = null)
    {
        MGuard.NotNull(builder);
        builder.AddConsole(options => options.FormatterName = MEcsConsoleFormatter.FormatterName);
        builder.AddConsoleFormatter<MEcsConsoleFormatter, MEcsConsoleFormatterOptions>(configure ?? (_ => { }));
        return builder;
    }
}
