namespace Muonroi.Logging;

/// <summary>
/// Standalone factory for creating logging scopes: properties are masked and pushed to both the Muonroi ambient store
/// and a provider scope.
/// </summary>
/// <param name="loggerFactory">The logger factory used to create loggers for the scopes.</param>
/// <param name="masker">Masks sensitive values before they are pushed; defaults to the default masking options.</param>
/// <param name="serializer">Turns object values into masked JSON; defaults to the default payload options.</param>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public sealed class StandaloneLogScopeFactory(
    ILoggerFactory loggerFactory,
    MLogMasker? masker = null,
    MLogPayloadSerializer? serializer = null) : IMLogScopeFactory
{
    private readonly MLogMasker _masker = masker ?? new MLogMasker(new MLogMaskingOptions());
    private readonly MLogPayloadSerializer _serializer = serializer ?? new MLogPayloadSerializer(new MLogPayloadOptions(), masker ?? new MLogMasker(new MLogMaskingOptions()));
    private readonly ILogger _logger = (loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory))).CreateLogger("Muonroi.Scope");

    /// <inheritdoc />
    public IDisposable? BeginScope(IReadOnlyDictionary<string, object?> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        IReadOnlyDictionary<string, object?> masked = MLogDetach.Scope(properties, _masker, _serializer);
        IDisposable ambient = MLogAmbientContext.Push(masked);
        return new MLogContextScope(ambient, _logger.BeginScope(masked));
    }
}
