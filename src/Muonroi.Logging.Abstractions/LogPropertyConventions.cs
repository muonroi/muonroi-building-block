namespace Muonroi.Logging.Abstractions;

/// <summary>
/// Defines standard property keys for structured logging in Muonroi.
/// </summary>
public static class LogPropertyConventions
{
    /// <summary>Tenant identifier property key.</summary>
    public const string TenantId = "tenant.id";
    /// <summary>User identifier property key.</summary>
    public const string UserId = "user.id";
    /// <summary>Correlation identifier property key.</summary>
    public const string CorrelationId = "trace.correlation_id";
    /// <summary>Trace session identifier property key.</summary>
    public const string TraceSessionId = "trace.session_id";
    /// <summary>Rule code property key.</summary>
    public const string RuleCode = "muonroi.rule.code";
    /// <summary>Request name property key.</summary>
    public const string RequestName = "http.request.name";
    
    /// <summary>Event kind property key (e.g., audit, event, alert, metric, state).</summary>
    public const string EventKind = "event.kind";
    
    /// <summary>Event category property key (e.g., authentication, database, driver, file, network, process, web).</summary>
    public const string EventCategory = "event.category";

    /// <summary>W3C trace identifier of the <c>Activity</c> active when the record was written.</summary>
    public const string TraceId = "trace.id";

    /// <summary>W3C span identifier of the <c>Activity</c> active when the record was written.</summary>
    public const string SpanId = "span.id";

    /// <summary>Time the record was created on the calling thread (ISO 8601 round-trip format).</summary>
    public const string EventCreated = "event.created";

    /// <summary>The classified error code of an exception record (ECS <c>error.code</c>).</summary>
    public const string ErrorCode = "error.code";

    /// <summary>The ECS <c>event.outcome</c> of a reported failure: <c>failure</c> or <c>unknown</c>.</summary>
    public const string EventOutcome = "event.outcome";

    /// <summary>The failure kind decided by the exception policy: expected, classified, incident or cancelled.</summary>
    public const string FailureKind = "failure.kind";
}
