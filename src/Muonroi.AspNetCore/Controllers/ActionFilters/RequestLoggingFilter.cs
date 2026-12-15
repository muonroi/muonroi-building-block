namespace Muonroi.AspNetCore.Controllers.ActionFilters;

/// <inheritdoc />
public class RequestLoggingFilter(
    IMLog<RequestLoggingFilter>? logger,
    IMJsonSerializeService jsonSerialize,
    MAuthenticateInfoContext authContext,
    IConfiguration configuration,
    IHostEnvironment hostEnvironment,
    ILogSanitizer? logSanitizer = null) : IAsyncActionFilter
{
/// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        HttpRequest request = context.HttpContext.Request;
        Stopwatch watch = Stopwatch.StartNew();
        // Sanitize a copy: a sanitizer that edits its input must never change the arguments the action receives.
        IDictionary<string, object?> argumentsCopy = new Dictionary<string, object?>(context.ActionArguments);
        IDictionary<string, object?> sanitizedArguments = logSanitizer?.Sanitize(argumentsCopy) ?? argumentsCopy;

        MLogEntry entry = new()
        {
            TransactionId = context.HttpContext.TraceIdentifier,
            SiteCode = configuration["SiteCode"],
            TenantId = TenantContext.CurrentTenantId,
            LogType = "Info",
            Server = Environment.MachineName,
            Caller = authContext.Caller,
            Client = context.HttpContext.Connection.RemoteIpAddress?.ToString(),
            Username = authContext.CurrentUsername,
            Location = context.ActionDescriptor.DisplayName,
            Data = SerializeArgumentsSafe(sanitizedArguments),
            ApplicationInfo = hostEnvironment.ApplicationName,
            Message = $"Incoming {request.Method} {request.Path}"
        };
        logger?.Info("{@Entry}", entry);

        ActionExecutedContext executed = await next();
        watch.Stop();

        entry.Elapsed = watch.ElapsedMilliseconds;
        entry.Message = $"Completed {request.Method} {request.Path}";
        entry.LogType = executed.Exception is null ? "Info" : "Error";
        // The stack trace belongs to the exception record (one owner per failure), not to the request entry.
        entry.ErrorCode = executed.Exception is MException mex ? mex.ErrorCode : executed.Exception?.GetType().Name;
        entry.LogTrace = null;

        logger?.Info("{@Entry}", entry);
    }

    private string SerializeArgumentsSafe(IDictionary<string, object?> arguments)
    {
        Dictionary<string, string?> serialized = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, object? value) in arguments)
        {
            serialized[key] = ConvertArgumentToSafeString(value);
        }

        return jsonSerialize.Serialize(serialized);
    }

    private string? ConvertArgumentToSafeString(object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is CancellationToken)
        {
            return "[CancellationToken]";
        }

        if (value is HttpContext or HttpRequest or HttpResponse)
        {
            return $"[{value.GetType().Name}]";
        }

        if (value is ClaimsPrincipal)
        {
            return "[ClaimsPrincipal]";
        }

        if (value is Stream)
        {
            return $"[{value.GetType().Name}]";
        }

        if (value is WaitHandle)
        {
            return "[WaitHandle]";
        }

        Type type = value.GetType();
        if (type.IsPrimitive ||
            type.IsEnum ||
            value is string ||
            value is decimal ||
            value is DateTime ||
            value is DateTimeOffset ||
            value is TimeSpan ||
            value is Guid)
        {
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        try
        {
            return jsonSerialize.Serialize(value);
        }
        catch (Exception ex)
        {
            // The exception message may contain argument data, so only the types are logged.
            logger?.Warn("Argument serialization failed for {ArgumentType}: {ExceptionType}", type.FullName, ex.GetType().FullName);
            return $"[{type.FullName}]";
        }
    }
}
