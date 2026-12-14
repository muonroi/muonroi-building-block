namespace Muonroi.AspNetCore.Middleware;

/// <summary>
/// Maps an exception to the HTTP status and <see cref="MErrorResponse"/> body. Shared by
/// <see cref="MExceptionMiddleware"/>, the MVC <c>GlobalExceptionFilter</c> and the <c>UseExceptionHandler</c> handler,
/// so a controller exception gets the same status as one caught by the middleware.
/// </summary>
internal static class MExceptionResponseMapper
{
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

        return new MErrorResponse
        {
            StatusCode = StatusCodes.Status500InternalServerError,
            ErrorCode = "UNHANDLED_EXCEPTION",
            TraceId = traceId,
            Message = isDevelopment ? exception.Message : "An unexpected error occurred."
        };
    }
}
