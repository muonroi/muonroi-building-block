namespace Muonroi.Logging;

/// <summary>
/// Implements <see cref="IMLogContext"/>: properties are pushed to the Muonroi ambient store and to a
/// provider scope created through <see cref="ILoggerFactory"/>.
/// </summary>
/// <param name="factory">The <see cref="ILoggerFactory"/> used to create the internal logger.</param>
/// <param name="masker">Masks sensitive values before they are pushed; defaults to the default masking options.</param>
public sealed class MLogContext(ILoggerFactory factory, MLogMasker? masker = null) : IMLogContext
{
    private readonly MLogMasker _masker = masker ?? new MLogMasker(new MLogMaskingOptions());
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
        IReadOnlyDictionary<string, object?> masked = MaskProperties(_masker, properties);
        IDisposable ambient = MLogAmbientContext.Push(masked);
        IDisposable? loggerScope = _logger.BeginScope(masked);
        return new MLogContextScope(ambient, loggerScope);
    }

    internal static IReadOnlyDictionary<string, object?> MaskProperties(MLogMasker masker, IReadOnlyDictionary<string, object?> properties)
    {
        var masked = new Dictionary<string, object?>(properties.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in MGuard.NotNull(properties))
        {
            masked[pair.Key] = masker.MaskValue(pair.Key, pair.Value);
        }

        return masked;
    }
}
