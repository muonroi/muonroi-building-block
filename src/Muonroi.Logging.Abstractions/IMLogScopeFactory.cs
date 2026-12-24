namespace Muonroi.Logging.Abstractions;

/// <summary>
/// Defines a standalone factory for creating structured logging scopes without depending on
/// ecosystem core abstractions.
/// </summary>
public interface IMLogScopeFactory
{
    /// <summary>
    /// Begins a new logging scope with the specified properties.
    /// </summary>
    /// <param name="properties">The properties to include in the scope.</param>
    /// <returns>An <see cref="IDisposable"/> that ends the scope when disposed, or <see langword="null"/> if a scope could not be created.</returns>
    IDisposable? BeginScope(IReadOnlyDictionary<string, object?> properties);
}
