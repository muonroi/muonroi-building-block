// Public only as a cross-package internal contract ([EditorBrowsable(Never)]); not consumer API.
#pragma warning disable CS1591
namespace Muonroi.Logging;

/// <summary>
/// Implementation of <see cref="IMLogContextScope"/> that ends both the ambient and the provider scope.
/// </summary>
/// <param name="ambient">The Muonroi ambient scope.</param>
/// <param name="loggerScope">The provider scope returned by <see cref="ILogger.BeginScope{TState}"/>.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class MLogContextScope(IDisposable? ambient, IDisposable? loggerScope) : IMLogContextScope
{
    /// <inheritdoc />
    public void Dispose()
    {
        loggerScope?.Dispose();
        ambient?.Dispose();
    }
}
