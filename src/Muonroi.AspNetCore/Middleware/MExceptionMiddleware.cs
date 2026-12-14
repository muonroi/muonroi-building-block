namespace Muonroi.AspNetCore.Middleware;

/// <summary>
/// Middleware for handling unhandled exceptions and providing a standardized error response.
/// </summary>
/// <param name="next">The next delegate in the middleware pipeline.</param>
public class MExceptionMiddleware(RequestDelegate next)
{
    private readonly RequestDelegate _next = MGuard.NotNull(next);

    /// <summary>
    /// Invokes the middleware.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="logger">The logger for this middleware.</param>
    /// <param name="serializeService">The JSON serialization service.</param>
    /// <param name="authContext">The authentication info context.</param>
    /// <param name="environment">The host environment.</param>
    /// <param name="tenantContext">The optional tenant context.</param>
    /// <param name="causalChainOptions">Optional causal chain options. When provided, a serialized chain is written to the muonroi-causal-chain response header on MException errors.</param>
    /// <returns>A task that represents the completion of the middleware invocation.</returns>
    public async Task InvokeAsync(
        HttpContext context,
        IMLog<MExceptionMiddleware> logger,
        IMJsonSerializeService serializeService,
        MAuthenticateInfoContext authContext,
        IHostEnvironment environment,
        ITenantContext? tenantContext = null,
        IOptions<MCausalChainOptions>? causalChainOptions = null)
    {
        // The request is the boundary: one owner per failure, and a client abort is an expected cancellation.
        using IDisposable boundary = MExceptionLogScope.BeginBoundary(() => context.RequestAborted.IsCancellationRequested);
        try
        {
            await _next(context);
        }
        catch (Exception ex) when (IsClientAbort(context, ex))
        {
            logger.ReportException(ex, "Request aborted by the client");
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = ClientClosedRequest;
            }
        }
        catch (Exception ex) when (context.Response.HasStarted)
        {
            // Headers and part of the body are gone: no error body can be written.
            logger.ReportException(ex, "Unhandled exception after the response started");
            throw;
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(context, ex, logger, serializeService, authContext, environment, tenantContext, causalChainOptions?.Value);
        }
    }

    /// <summary>The de-facto status for a request the client closed (nginx convention, used by ASP.NET Core too).</summary>
    private const int ClientClosedRequest = 499;

    private static bool IsClientAbort(HttpContext context, Exception exception) =>
        context.RequestAborted.IsCancellationRequested && MExceptionLogPolicy.Unwrap(exception) is OperationCanceledException;

    private Task HandleExceptionAsync(
        HttpContext context,
        Exception ex,
        IMLog<MExceptionMiddleware> logger,
        IMJsonSerializeService serializeService,
        MAuthenticateInfoContext authContext,
        IHostEnvironment environment,
        ITenantContext? tenantContext,
        MCausalChainOptions? causalChainOptions = null)
    {
        MGuard.NotNull(ex);

        context.Response.ContentType = "application/json";
        var traceId = Activity.Current?.Id ?? context.TraceIdentifier;

        // D-03: Track exception metric
        if (ex is MException mexTrack)
        {
            MuonroiMetrics.ExceptionCount.Add(1,
                new KeyValuePair<string, object?>("category", mexTrack.Category.ToString()),
                new KeyValuePair<string, object?>("error_code", mexTrack.ErrorCode));
        }

        // Layer detection logic
        string layer = GetLayer(context);
        string? tenantId = tenantContext?.TenantId ?? authContext.TenantId;
        string? userId = context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                        ?? context.User?.FindFirst("sub")?.Value
                        ?? authContext.CurrentUserGuid;

        // Enrich structured log scope (EXC-03, EXC-04, EXC-05)
        var logScope = new Dictionary<string, object?>
        {
            ["Layer"] = layer,
            ["TenantId"] = tenantId,
            ["UserId"] = userId,
        };

        if (ex is MException mExInfo)
        {
            // D-07: Override HTTP-level layer with architectural layer from MException
            logScope["Layer"] = mExInfo.Layer.ToString();
            logScope["ErrorCode"] = mExInfo.ErrorCode;
            logScope["SourcePackage"] = mExInfo.SourcePackage;
            logScope["CallerMethod"] = mExInfo.CallerMethod;
            logScope["CallerFile"] = mExInfo.CallerFile;
            logScope["CallerLine"] = mExInfo.CallerLine;
            logScope["MTraceId"] = mExInfo.TraceId;
            logScope["MSpanId"] = mExInfo.SpanId;
        }

        using (logger.BeginScope(logScope))
        {
            MErrorResponse response = MExceptionResponseMapper.Map(ex, environment.IsDevelopment(), traceId);
            context.Response.StatusCode = response.StatusCode;

            if (ex is MException mex)
            {
                // D-06: layer-enriched format; the level comes from the exception policy.
                logger.ReportException(mex, "{ErrorCode} | {Layer} | {SourcePackage}.{CallerMethod} | {Message}", mex.ErrorCode, mex.Layer, mex.SourcePackage, mex.CallerMethod, mex.Message);

                // Per D-06: Serialize causal chain to response header for upstream consumers.
                // CRITICAL: Must be set BEFORE WriteAsync — headers cannot be modified after body starts.
                if (causalChainOptions is not null && causalChainOptions.PropagateInHeaders)
                {
                    MCausalChain chain = new()
                    {
                        OriginService = causalChainOptions.ServiceName,
                        OriginErrorCode = mex.ErrorCode,
                        OriginLayer = mex.Layer,
                        OriginMessage = causalChainOptions.IncludeMessageInChain ? mex.Message : null,
                        Cause = mex.CausalChain,
                        Timestamp = DateTimeOffset.UtcNow
                    };
                    context.Response.Headers["muonroi-causal-chain"] = MCausalChain.Serialize(chain);
                }

                return context.Response.WriteAsync(serializeService.Serialize(response));
            }

            // Branch 2 — FluentValidation.ValidationException
            if (ex is ValidationException fluentEx)
            {
                logger.ReportException(fluentEx, "Validation exception from FluentValidation. Message: {Message}", fluentEx.Message);
                return context.Response.WriteAsync(serializeService.Serialize(response));
            }

            // Branch 3 — Fallback (untyped Exception):
            logger.ReportException(ex, "An unhandled exception occurred.");
            return context.Response.WriteAsync(serializeService.Serialize(response));
        }
    }

    private static string GetLayer(HttpContext context)
    {
        if (context.Request.Headers.ContentType.ToString().Contains("application/grpc", StringComparison.OrdinalIgnoreCase))
        {
            return "grpc";
        }

        var endpoint = context.GetEndpoint();
        if (endpoint != null)
        {
            return "api";
        }

        return "web";
    }
}
