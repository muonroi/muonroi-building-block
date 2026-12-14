namespace Muonroi.Logging;

/// <summary>
/// A factory for creating logging scopes: properties go to the Muonroi ambient store and to a provider scope.
/// </summary>
/// <param name="loggerFactory">The logger factory used to create loggers for the scopes.</param>
/// <param name="masker">Masks sensitive values before they are pushed; defaults to the default masking options.</param>
public sealed class MLogScopeFactory(ILoggerFactory loggerFactory, MLogMasker? masker = null) : ILogScopeFactory
{
    private readonly MLogMasker _masker = masker ?? new MLogMasker(new MLogMaskingOptions());
    private readonly ILogger _logger = MGuard.NotNull(loggerFactory).CreateLogger("Muonroi.Scope");

    /// <inheritdoc />
    public IDisposable? BeginScope(IReadOnlyDictionary<string, object?> properties)
    {
        IReadOnlyDictionary<string, object?> masked = MLogContext.MaskProperties(_masker, properties);
        IDisposable ambient = MLogAmbientContext.Push(masked);
        return new MLogContextScope(ambient, _logger.BeginScope(masked));
    }
}
