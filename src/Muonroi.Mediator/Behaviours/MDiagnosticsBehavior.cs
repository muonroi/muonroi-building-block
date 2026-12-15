namespace Muonroi.Mediator.Behaviours;

/// <summary>
/// Represents the MDiagnostics Behavior.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0002", Justification = "traceContext.Current is checked via the traceContext.Begin pattern; null-forgiving required after confirmed non-null context.")]
public sealed class MDiagnosticsBehavior<TRequest, TResponse>(
    IMLog<MDiagnosticsBehavior<TRequest, TResponse>> logger,
    IMTraceContext traceContext,
    ITraceSessionStore sessionStore,
    ISystemExecutionContextAccessor contextAccessor,
    IHttpContextAccessor? httpContextAccessor = null,
    MSlowCallMonitor? slowCalls = null)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private const string TraceHeader = "X-Muonroi-Trace";

    /// <summary>
    /// Executes the Handle operation.
    /// </summary>
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        ISystemExecutionContext context = contextAccessor.Get();
        ActivationLevel activationLevel = GetActivationLevel();

        string requestName = typeof(TRequest).Name;

        // One "still running" warning when the call passes MLogBoundaryOptions.SlowCallThreshold (off by default).
        using IDisposable? slowCall = slowCalls?.Track(requestName, logger);
        if (activationLevel == ActivationLevel.None)
        {
            // Level 0: one start record, one completion record with the real duration, the failure reported once.
            using IDisposable operation = MExceptionLogScope.BeginOperation();
            Stopwatch elapsed = Stopwatch.StartNew();
            logger.Info("[MEDIATOR] Starting {RequestName} (Session: {CorrelationId})", requestName, context.CorrelationId);
            try
            {
                return await next();
            }
            catch (Exception ex)
            {
                logger.ReportException(ex, "[MEDIATOR] Failed {RequestName} in {Elapsed}ms", requestName, elapsed.ElapsedMilliseconds);
                throw;
            }
            finally
            {
                logger.Info("[MEDIATOR] Finished {RequestName} in {Elapsed}ms", requestName, elapsed.ElapsedMilliseconds);
            }
        }

        // Level 1 or 2: Full Diagnostic Trace
        using IDisposable sessionScope = traceContext.Begin(context.CorrelationId, context.TenantId, context.UserId, activationLevel == ActivationLevel.Deep);
        ITraceSession session = traceContext.Current!;
        using IDisposable nodeScope = session.BeginNode(typeof(TRequest).Name, MTraceNodeType.MediatorRequest);
        // Capture Request Body (unless sensitive)
        if (IsSensitive(typeof(TRequest)))
        {
            session.Record("Request body redacted (Sensitive)");
        }
        else
        {
            session.Record("Request body captured", request);
        }

        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            TResponse? response = await next();

            // Capture Response Body (unless sensitive)
            if (IsSensitive(typeof(TResponse)))
            {
                session.Record("Response body redacted (Sensitive)");
            }
            else
            {
                session.Record("Response body captured", response);
            }

            return response;
        }
        catch (Exception ex)
        {
            session.MarkFailed(ex.Message, ex);
            logger.ReportException(ex, "[MEDIATOR] Failed {RequestName} in {Elapsed}ms", requestName, sw.ElapsedMilliseconds);
            throw;
        }
        finally
        {
            // Close node and save session
            sw.Stop();
            MTraceSessionRecord exportedSession = session.Export();
            await sessionStore.SaveAsync(exportedSession, TimeSpan.FromHours(24), cancellationToken);

            logger.Info("[MEDIATOR] [DIAGNOSTICS] Trace captured for {RequestName}. SessionId: {SessionId}", typeof(TRequest).Name, session.SessionId);
        }
    }

    private ActivationLevel GetActivationLevel()
    {
        if (httpContextAccessor?.HttpContext?.Request.Headers.TryGetValue(TraceHeader, out Microsoft.Extensions.Primitives.StringValues values) == true)
        {
            string value = values.ToString().ToLowerInvariant();
            if (value == "deep")
            {
                return ActivationLevel.Deep;
            }

            if (value == "true")
            {
                return ActivationLevel.Debug;
            }

            if (value == "off")
            {
                return ActivationLevel.None;
            }
        }

        // Fallback or tenant-level check can be added here
        return ActivationLevel.None;
    }

    private static bool IsSensitive(Type type)
    {
        // Placeholder for [MTraceSensitive] attribute check in Phase 4
        _ = type;
        return false;
    }

    private enum ActivationLevel { None, Debug, Deep }
}
