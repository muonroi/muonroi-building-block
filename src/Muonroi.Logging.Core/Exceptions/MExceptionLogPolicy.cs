namespace Muonroi.Logging.Exceptions;

/// <summary>
/// Decides the log level, outcome and kind of an exception, so every boundary logs the same failure the same way.
/// Classifies both standard .NET exceptions and Muonroi <c>MException</c> hierarchies without requiring a compile-time
/// reference to <c>Muonroi.Core.Abstractions</c>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards.")]
public static class MExceptionLogPolicy
{
    private const int MaxUnwrapDepth = 16;
    private const string Failure = "failure";
    private const string Unknown = "unknown";
    private const string MuonroiExceptionFullName = "Muonroi.Core.Abstractions.Exceptions.MException";

    private static volatile PropertyInfo? _cachedCategoryProperty;
    private static volatile PropertyInfo? _cachedHttpStatusCodeProperty;

    /// <summary>
    /// Peels wrappers that add no information: an <see cref="AggregateException"/> with exactly one inner exception
    /// and a <see cref="TargetInvocationException"/>, up to 16 levels.
    /// </summary>
    /// <param name="exception">The exception as caught.</param>
    public static Exception Unwrap(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Exception current = exception;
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
        if (cancellationExpected && unwrapped is IOException)
        {
            return new MExceptionLogDecision(LogLevel.Information, Unknown, MExceptionLogKind.Cancelled);
        }

        if (unwrapped is OperationCanceledException)
        {
            return cancellationExpected
                ? new MExceptionLogDecision(LogLevel.Information, Unknown, MExceptionLogKind.Cancelled)
                : Incident;
        }

        if (TryReadMuonroiException(unwrapped, out string? categoryName, out int httpStatusCode))
        {
            // A 5xx MException (MInternalException from MGuard.State/Fail) is a bug, whatever its category.
            if (httpStatusCode >= 500 && categoryName is "Validation" or "Domain")
            {
                return Incident;
            }

            return categoryName switch
            {
                "Validation" or "Domain" => Expected,
                "Security" => new MExceptionLogDecision(LogLevel.Error, Failure, MExceptionLogKind.Classified),
                _ => Incident
            };
        }

        // Matched by name so Muonroi.Logging.Core needs no FluentValidation reference.
        string? typeName = unwrapped.GetType().FullName;
        return typeName is "FluentValidation.ValidationException" or "System.ComponentModel.DataAnnotations.ValidationException"
            ? Expected
            : Incident;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Reads Category and HttpStatusCode only when Muonroi.Core.Abstractions.Exceptions.MException is loaded and in the exception's inheritance hierarchy.")]
    private static bool TryReadMuonroiException(Exception exception, out string? categoryName, out int httpStatusCode)
    {
        categoryName = null;
        httpStatusCode = 500;

        Type? baseType = FindMuonroiExceptionBaseType(exception.GetType());
        if (baseType == null)
        {
            return false;
        }

        try
        {
            PropertyInfo? categoryProp = _cachedCategoryProperty;
            if (categoryProp == null || categoryProp.DeclaringType != baseType)
            {
                categoryProp = baseType.GetProperty("Category", BindingFlags.Public | BindingFlags.Instance);
                _cachedCategoryProperty = categoryProp;
            }

            PropertyInfo? statusProp = _cachedHttpStatusCodeProperty;
            if (statusProp == null || statusProp.DeclaringType != baseType)
            {
                statusProp = baseType.GetProperty("HttpStatusCode", BindingFlags.Public | BindingFlags.Instance);
                _cachedHttpStatusCodeProperty = statusProp;
            }

            object? categoryValue = categoryProp?.GetValue(exception);
            object? statusValue = statusProp?.GetValue(exception);

            categoryName = categoryValue?.ToString();
            if (statusValue is int code)
            {
                httpStatusCode = code;
            }

            return categoryName != null;
        }
        catch (Exception ex)
        {
            MLogSelfDiagnostics.Report("ExceptionPolicy.Inspect", ex);
            return false;
        }
    }

    private static Type? FindMuonroiExceptionBaseType(Type type)
    {
        for (Type? current = type; current != null && current != typeof(Exception); current = current.BaseType)
        {
            if (string.Equals(current.FullName, MuonroiExceptionFullName, StringComparison.Ordinal))
            {
                return current;
            }
        }

        return null;
    }

    private static MExceptionLogDecision Expected => new(LogLevel.Warning, Failure, MExceptionLogKind.Expected);

    private static MExceptionLogDecision Incident => new(LogLevel.Error, Failure, MExceptionLogKind.Incident);
}
