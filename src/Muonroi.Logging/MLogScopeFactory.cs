namespace Muonroi.Logging;

/// <summary>
/// A factory for creating logging scopes: properties go to the Muonroi ambient store and to a provider scope.
/// </summary>
/// <param name="loggerFactory">The logger factory used to create loggers for the scopes.</param>
public sealed class MLogScopeFactory(ILoggerFactory loggerFactory) : ILogScopeFactory
{
    private readonly ILogger _logger = MGuard.NotNull(loggerFactory).CreateLogger("Muonroi.Scope");

    /// <inheritdoc />
    public IDisposable? BeginScope(IReadOnlyDictionary<string, object?> properties)
    {
        IDisposable ambient = MLogAmbientContext.Push(properties);
        return new MLogContextScope(ambient, _logger.BeginScope(properties));
    }
}
