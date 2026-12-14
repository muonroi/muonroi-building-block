namespace Muonroi.Logging;

/// <summary>
/// Implementation of <see cref="IMLogContextScope"/> that ends both the ambient and the provider scope.
/// </summary>
/// <param name="ambient">The Muonroi ambient scope.</param>
/// <param name="loggerScope">The provider scope returned by <see cref="ILogger.BeginScope{TState}"/>.</param>
internal sealed class MLogContextScope(IDisposable? ambient, IDisposable? loggerScope) : IMLogContextScope
{
    /// <inheritdoc />
    public void Dispose()
    {
        loggerScope?.Dispose();
        ambient?.Dispose();
    }
}
