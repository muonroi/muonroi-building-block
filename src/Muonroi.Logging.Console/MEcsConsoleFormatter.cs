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
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Console uses standard .NET guards.")]
public sealed class MEcsConsoleFormatter : ConsoleFormatter, IDisposable
{
    /// <summary>The formatter name to set in <see cref="ConsoleLoggerOptions.FormatterName"/>.</summary>
    public const string FormatterName = "muonroi-ecs";

    private readonly MLogMasker _masker;
    private readonly IDisposable? _reload;
    private MEcsDocumentWriter _writer;

    /// <summary>Creates the formatter.</summary>
    /// <param name="options">The formatter options (service identity).</param>
    /// <param name="masking">The masking options used for messages, exception text and values.</param>
    public MEcsConsoleFormatter(IOptionsMonitor<MEcsConsoleFormatterOptions> options, IOptions<MLogMaskingOptions> masking)
        : base(FormatterName)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(masking);
        _masker = new MLogMasker(masking.Value);
        _writer = CreateWriter(options.CurrentValue);
        _reload = options.OnChange(updated => _writer = CreateWriter(updated));
    }

    /// <inheritdoc />
    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        ArgumentNullException.ThrowIfNull(textWriter);
        MEcsLogRecord record = MEcsMelRecord.Create(
            DateTimeOffset.UtcNow, logEntry.LogLevel, logEntry.Category, logEntry.State, logEntry.Exception, logEntry.Formatter, scopeProvider);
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
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Console uses standard .NET guards.")]
public static class MEcsConsoleLoggingExtensions
{
    /// <summary>
    /// Adds the console logger with the <c>muonroi-ecs</c> formatter: one ECS JSON line per record.
    /// </summary>
    /// <param name="builder">The logging builder.</param>
    /// <param name="configure">Optional formatter configuration (service name/version/environment).</param>
    /// <returns>The same builder.</returns>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "MEcsConsoleFormatterOptions is a concrete options type with primitive string properties.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "MEcsConsoleFormatterOptions is a concrete options type with primitive string properties.")]
    public static ILoggingBuilder AddMuonroiEcsConsole(this ILoggingBuilder builder, Action<MEcsConsoleFormatterOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddConsole(options => options.FormatterName = MEcsConsoleFormatter.FormatterName);
        builder.AddConsoleFormatter<MEcsConsoleFormatter, MEcsConsoleFormatterOptions>(configure ?? (_ => { }));
        return builder;
    }
}
