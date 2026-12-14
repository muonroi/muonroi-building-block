namespace Muonroi.AspNetCore.Filters;

/// <summary>
/// MVC filter that handles unhandled exceptions and returns a ProblemDetails response. The status comes from the
/// exception (an <see cref="MException"/> keeps its own status, a validation failure is 400), the same mapping the
/// exception middleware uses; the log level comes from the exception policy (see <c>ReportException</c>).
/// In non-development environments, the exception detail is sanitized to prevent information disclosure.
/// </summary>
public class GlobalExceptionFilter(IMLog<GlobalExceptionFilter> logger, IHostEnvironment environment) : AspNetExceptionFilter
{
    /// <inheritdoc />
    public void OnException(ExceptionContext context)
    {
        Exception exception = context.Exception;
        if (MExceptionResponseMapper.IsClientAbort(context.HttpContext, exception))
        {
            // The client is gone: no body, 499, logged as a cancellation (Information).
            logger?.ReportException(exception, "Request aborted by the client");
            context.Result = new StatusCodeResult(MExceptionResponseMapper.ClientClosedRequest);
            context.ExceptionHandled = true;
            return;
        }

        logger?.ReportException(exception, "Unhandled exception");

        bool isDevelopment = environment.IsDevelopment();
        MErrorResponse mapped = MExceptionResponseMapper.Map(exception, isDevelopment, Activity.Current?.Id ?? context.HttpContext.TraceIdentifier);
        ProblemDetails details = new()
        {
            Title = "An error occurred while processing your request.",
            Status = mapped.StatusCode,
            Detail = isDevelopment ? exception.Message : "An unexpected error occurred"
        };
        details.Extensions["errorCode"] = mapped.ErrorCode;
        details.Extensions["traceId"] = mapped.TraceId;
        if (mapped.Errors != null)
        {
            details.Extensions["errors"] = mapped.Errors;
        }

        context.Result = new ObjectResult(details) { StatusCode = details.Status };
        context.ExceptionHandled = true;
    }
}
