namespace Muonroi.Logging.Exceptions;

/// <summary>Policy-driven exception logging for boundaries (middleware, filters, behaviors, consumers).</summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public static class MExceptionLogExtensions
{
    /// <summary>
    /// Writes <paramref name="exception"/> at the level <see cref="MExceptionLogPolicy"/> decides, with
    /// <c>event.outcome</c> and <c>failure.kind</c>. Inside a boundary, a failure already written by an inner layer
    /// is not written again (see <see cref="MExceptionLogScope"/>).
    /// </summary>
    /// <param name="log">The logger.</param>
    /// <param name="exception">The exception.</param>
    /// <param name="messageTemplate">The message template.</param>
    /// <param name="args">The template arguments.</param>
    public static void ReportException(this IMLog log, Exception exception, string messageTemplate, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(exception);
        MExceptionLogDecision decision = MExceptionLogPolicy.Decide(exception, MExceptionLogScope.CancellationExpected);
        using IDisposable? scope = log.BeginScope(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [LogPropertyConventions.EventOutcome] = decision.Outcome,
            [LogPropertyConventions.FailureKind] = KindName(decision.Kind)
        });
        log.Log(decision.Level, exception, messageTemplate, args);
    }

    private static string KindName(MExceptionLogKind kind) => kind switch
    {
        MExceptionLogKind.Expected => "expected",
        MExceptionLogKind.Classified => "classified",
        MExceptionLogKind.Cancelled => "cancelled",
        _ => "incident"
    };
}
