namespace Muonroi.SecurityTesting.Internal;

/// <summary>
/// Captures service descriptor metadata inspected at host-configuration time so <see cref="IApiAnatomyScanner"/>
/// can deterministically resolve all registered <see cref="DbContext"/> types and pipeline behaviors.
/// </summary>
internal sealed class RegisteredHostServiceCatalog
{
    public IReadOnlyList<Type> DbContextTypes { get; init; } = [];

    public bool HasDiagnosticsPipelineBehavior { get; init; }

    public bool HasRealTraceSessionStore { get; init; }
}
