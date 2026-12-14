namespace Muonroi.Logging;

/// <summary>
/// Implements <see cref="IMLogContext"/>: properties are pushed to the Muonroi ambient store and to a
/// provider scope created through <see cref="ILoggerFactory"/>.
/// </summary>
/// <param name="factory">The <see cref="ILoggerFactory"/> used to create the internal logger.</param>
/// <param name="masker">Masks sensitive values before they are pushed; defaults to the default masking options.</param>
/// <param name="serializer">Turns object values into masked JSON; defaults to the default payload options.</param>
public sealed class MLogContext(ILoggerFactory factory, MLogMasker? masker = null, MLogPayloadSerializer? serializer = null) : IMLogContext
{
    private readonly MLogMasker _masker = masker ?? new MLogMasker(new MLogMaskingOptions());
    private readonly MLogPayloadSerializer _serializer = serializer ?? new MLogPayloadSerializer(new MLogPayloadOptions(), masker ?? new MLogMasker(new MLogMaskingOptions()));
    private readonly ILogger _logger = MGuard.NotNull(factory).CreateLogger("Muonroi.LogContext");

    /// <inheritdoc />
    public IMLogContextScope PushProperty(string key, object? value)
    {
        return PushProperties(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            [key] = value
        });
    }

    /// <inheritdoc />
    public IMLogContextScope PushProperties(IReadOnlyDictionary<string, object?> properties)
    {
        IReadOnlyDictionary<string, object?> masked = MLogDetach.Scope(MGuard.NotNull(properties), _masker, _serializer);
        IDisposable ambient = MLogAmbientContext.Push(masked);
        IDisposable? loggerScope = _logger.BeginScope(masked);
        return new MLogContextScope(ambient, loggerScope);
    }
}
