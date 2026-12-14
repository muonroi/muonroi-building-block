using Muonroi.Core.Abstractions.Exceptions;

namespace Muonroi.Logging.Exceptions;

/// <summary>
/// Decides the log level, outcome and kind of an exception, so every boundary logs the same failure the same way.
/// </summary>
public static class MExceptionLogPolicy
{
    private const int MaxUnwrapDepth = 16;
    private const string Failure = "failure";
    private const string Unknown = "unknown";

    /// <summary>
    /// Peels wrappers that add no information: an <see cref="AggregateException"/> with exactly one inner exception
    /// and a <see cref="TargetInvocationException"/>, up to 16 levels.
    /// </summary>
    /// <param name="exception">The exception as caught.</param>
    public static Exception Unwrap(Exception exception)
    {
        Exception current = MGuard.NotNull(exception);
        for (int depth = 0; depth < MaxUnwrapDepth; depth++)
        {
            Exception? inner = current switch
            {
                AggregateException { InnerExceptions.Count: 1 } aggregate => aggregate.InnerExceptions[0],
                TargetInvocationException { InnerException: { } invoked } => invoked,
                _ => null
            };
            if (inner == null)
            {
                break;
            }

            current = inner;
        }

        return current;
    }

    /// <summary>Decides how to log <paramref name="exception"/>.</summary>
    /// <param name="exception">The exception as caught.</param>
    /// <param name="cancellationExpected">
    /// Whether the boundary's caller asked for cancellation (client abort, stopping host). A cancellation nobody
    /// asked for, such as an HTTP client timeout, is an incident.
    /// </param>
    public static MExceptionLogDecision Decide(Exception exception, bool cancellationExpected)
    {
        Exception unwrapped = Unwrap(exception);

        // A client that disconnects mid-request often surfaces as an IOException ("client reset the stream").
        if (cancellationExpected && unwrapped is System.IO.IOException)
        {
            return new MExceptionLogDecision(LogLevel.Information, Unknown, MExceptionLogKind.Cancelled);
        }

        if (unwrapped is OperationCanceledException)
        {
            return cancellationExpected
                ? new MExceptionLogDecision(LogLevel.Information, Unknown, MExceptionLogKind.Cancelled)
                : Incident;
        }

        if (unwrapped is MException mexception)
        {
            // A 5xx MException (MInternalException from MGuard.State/Fail) is a bug, whatever its category.
            if (mexception.HttpStatusCode >= 500 && mexception.Category is MExceptionCategory.Validation or MExceptionCategory.Domain)
            {
                return Incident;
            }

            return mexception.Category switch
            {
                MExceptionCategory.Validation or MExceptionCategory.Domain => Expected,
                MExceptionCategory.Security => new MExceptionLogDecision(LogLevel.Error, Failure, MExceptionLogKind.Classified),
                _ => Incident
            };
        }

        // Matched by name so Muonroi.Logging needs no FluentValidation reference.
        string? typeName = unwrapped.GetType().FullName;
        return typeName is "FluentValidation.ValidationException" or "System.ComponentModel.DataAnnotations.ValidationException"
            ? Expected
            : Incident;
    }

    private static MExceptionLogDecision Expected => new(LogLevel.Warning, Failure, MExceptionLogKind.Expected);

    private static MExceptionLogDecision Incident => new(LogLevel.Error, Failure, MExceptionLogKind.Incident);
}
