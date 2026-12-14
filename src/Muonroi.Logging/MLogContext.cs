namespace Muonroi.Logging;

/// <summary>
/// Implements <see cref="IMLogContext"/>: properties are pushed to the Muonroi ambient store and to a
/// provider scope created through <see cref="ILoggerFactory"/>.
/// </summary>
/// <param name="factory">The <see cref="ILoggerFactory"/> used to create the internal logger.</param>
public sealed class MLogContext(ILoggerFactory factory) : IMLogContext
{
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
        IDisposable ambient = MLogAmbientContext.Push(properties);
        IDisposable? loggerScope = _logger.BeginScope(properties);
        return new MLogContextScope(ambient, loggerScope);
    }
}
