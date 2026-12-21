namespace Muonroi.Logging.Exceptions;

/// <summary>How a failure is classified for logging.</summary>
public enum MExceptionLogKind
{
    /// <summary>An expected rejection (validation, domain rule): the caller's input, not the system, failed.</summary>
    Expected,

    /// <summary>A classified failure that is not an outage (security).</summary>
    Classified,

    /// <summary>An unexpected failure or outage (infrastructure, timeout, unknown exception).</summary>
    Incident,

    /// <summary>The operation was cancelled because its caller asked for it.</summary>
    Cancelled
}

/// <summary>The policy decision for one exception.</summary>
/// <param name="Level">The log level to write.</param>
/// <param name="Outcome">The ECS <c>event.outcome</c>: <c>failure</c> or <c>unknown</c>.</param>
/// <param name="Kind">The failure kind.</param>
public readonly record struct MExceptionLogDecision(LogLevel Level, string Outcome, MExceptionLogKind Kind);
