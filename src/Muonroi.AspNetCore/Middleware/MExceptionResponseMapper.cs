namespace Muonroi.AspNetCore.Middleware;

/// <summary>
/// Maps an exception to the HTTP status and <see cref="MErrorResponse"/> body. Shared by
/// <see cref="MExceptionMiddleware"/>, the MVC <c>GlobalExceptionFilter</c> and the <c>UseExceptionHandler</c> handler,
/// so a controller exception gets the same status as one caught by the middleware.
/// </summary>
internal static class MExceptionResponseMapper
{
    /// <summary>The de-facto status for a request the client closed (nginx convention, used by ASP.NET Core too).</summary>
    public const int ClientClosedRequest = 499;

    /// <summary>
    /// Whether <paramref name="exception"/> is the client going away: the request was aborted and the failure is a
    /// cancellation or an I/O error on the connection.
    /// </summary>
    public static bool IsClientAbort(HttpContext context, Exception exception) =>
        context.RequestAborted.IsCancellationRequested
        && MExceptionLogPolicy.Unwrap(exception) is OperationCanceledException or IOException;

    /// <summary>Builds the error response for <paramref name="exception"/>.</summary>
    /// <param name="exception">The exception.</param>
    /// <param name="isDevelopment">Whether details may be shown.</param>
    /// <param name="traceId">The trace id written into the response.</param>
    public static MErrorResponse Map(Exception exception, bool isDevelopment, string? traceId)
    {
        MGuard.NotNull(exception);
        if (exception is MException mex)
        {
            var response = new MErrorResponse
            {
                StatusCode = mex.HttpStatusCode,
                ErrorCode = mex.ErrorCode,
                TraceId = traceId,
                Message = mex.Message,
                Details = isDevelopment ? mex.Details : null
            };

            if (mex is MValidationException validationEx)
            {
                response.ErrorCode = "VALIDATION_FAILED";
                response.Errors = [.. validationEx.Errors.Select(e => new MErrorDetail
                {
                    Field = e.Field,
                    Message = e.Message,
                    AttemptedValue = isDevelopment ? e.AttemptedValue : null
                })];
            }

            return response;
        }

        if (exception is ValidationException fluentEx)
        {
            return new MErrorResponse
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ErrorCode = "VALIDATION_FAILED",
                TraceId = traceId,
                Message = "One or more validation failures have occurred.",
                Errors = [.. fluentEx.Errors.Select(e => new MErrorDetail
                {
                    Field = e.PropertyName,
                    Message = e.ErrorMessage,
                    AttemptedValue = isDevelopment ? e.AttemptedValue : null
                })]
            };
        }

        // Well-known framework exceptions keep the statuses UseExceptionHandler has always answered with.
        // InvalidOperationException is not one of them: it usually means a bug, so it stays a 500.
        (int status, string code) = exception switch
        {
            UnauthorizedAccessException => (StatusCodes.Status401Unauthorized, "UNAUTHORIZED"),
            KeyNotFoundException => (StatusCodes.Status404NotFound, "NOT_FOUND"),
            ArgumentException => (StatusCodes.Status400BadRequest, "INVALID_ARGUMENT"),
            _ => (StatusCodes.Status500InternalServerError, "UNHANDLED_EXCEPTION")
        };

        return new MErrorResponse
        {
            StatusCode = status,
            ErrorCode = code,
            TraceId = traceId,
            Message = isDevelopment ? exception.Message : "An unexpected error occurred."
        };
    }
}
