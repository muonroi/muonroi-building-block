namespace Muonroi.Logging.Abstractions;

/// <summary>
/// Immutable snapshot of execution-context identifiers attached to structured log records
/// (correlation, tenant, user, and request identifiers).
/// </summary>
/// <param name="CorrelationId">The correlation identifier for cross-service tracing, if available.</param>
/// <param name="TenantId">The active tenant identifier, if available.</param>
/// <param name="UserId">The active user identifier, if available.</param>
/// <param name="RequestId">The active request identifier, if available.</param>
public readonly record struct LogExecutionContextSnapshot(
    string? CorrelationId,
    string? TenantId,
    string? UserId,
    string? RequestId)
{
    /// <summary>An empty snapshot with no identifiers populated.</summary>
    public static readonly LogExecutionContextSnapshot Empty = default;

    /// <summary>
    /// Gets a value indicating whether all context identifiers in this snapshot are null or empty.
    /// </summary>
    public bool IsEmpty =>
        string.IsNullOrEmpty(CorrelationId)
        && string.IsNullOrEmpty(TenantId)
        && string.IsNullOrEmpty(UserId)
        && string.IsNullOrEmpty(RequestId);
}

/// <summary>
/// Provides ambient execution-context identifiers to standalone logging pipelines without
/// coupling to a specific application framework or host context model.
/// </summary>
public interface ILogExecutionContextProvider
{
    /// <summary>
    /// Captures the current execution-context snapshot for the active asynchronous flow.
    /// </summary>
    /// <returns>The current snapshot, or <see cref="LogExecutionContextSnapshot.Empty"/> when none is active.</returns>
    LogExecutionContextSnapshot GetCurrent();
}

/// <summary>
/// Default no-op <see cref="ILogExecutionContextProvider"/> that always returns <see cref="LogExecutionContextSnapshot.Empty"/>.
/// </summary>
public sealed class NullLogExecutionContextProvider : ILogExecutionContextProvider
{
    /// <summary>Gets the shared singleton instance.</summary>
    public static readonly NullLogExecutionContextProvider Instance = new();

    private NullLogExecutionContextProvider()
    {
    }

    /// <inheritdoc />
    public LogExecutionContextSnapshot GetCurrent() => LogExecutionContextSnapshot.Empty;
}
