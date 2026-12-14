namespace Muonroi.Logging.Ecs;

/// <summary>
/// Elastic Common Schema field names and allowed values used by the Muonroi ECS writer. Every field ECS
/// defines is written under its ECS name; everything Muonroi-specific is written under <see cref="Extra"/>.
/// </summary>
/// <remarks>
/// Source: https://www.elastic.co/docs/reference/ecs (field reference for ECS 9.6.0, retrieved 2026-12-14).
/// </remarks>
public static class MEcsFields
{
    /// <summary>The ECS version the field names follow (ecs-field-reference, retrieved 2026-12-14).</summary>
    public const string EcsVersion = "9.6.0";

    /// <summary><c>@timestamp</c>: the time of the original log call.</summary>
    public const string Timestamp = "@timestamp";

    /// <summary><c>message</c>: the rendered, masked message.</summary>
    public const string Message = "message";

    /// <summary><c>log.level</c>: a free keyword (ecs-log); Muonroi writes trace/debug/info/warn/error/fatal.</summary>
    public const string LogLevel = "log.level";

    /// <summary><c>log.logger</c>: the logger category.</summary>
    public const string LogLogger = "log.logger";

    /// <summary><c>error.type</c>: the exception type name (ecs-error).</summary>
    public const string ErrorType = "error.type";

    /// <summary><c>error.message</c>: the masked exception message (ecs-error).</summary>
    public const string ErrorMessage = "error.message";

    /// <summary><c>error.stack_trace</c>: the masked exception text including inner exceptions (ecs-error).</summary>
    public const string ErrorStackTrace = "error.stack_trace";

    /// <summary><c>error.code</c>: the classified error code (ecs-error).</summary>
    public const string ErrorCode = "error.code";

    /// <summary><c>log.origin.function</c>: the calling member (ecs-log).</summary>
    public const string LogOriginFunction = "log.origin.function";

    /// <summary><c>log.origin.file.name</c>: the calling source file (ecs-log).</summary>
    public const string LogOriginFileName = "log.origin.file.name";

    /// <summary><c>log.origin.file.line</c>: the calling source line (ecs-log).</summary>
    public const string LogOriginFileLine = "log.origin.file.line";

    /// <summary><c>trace.id</c> (ecs-tracing).</summary>
    public const string TraceId = "trace.id";

    /// <summary><c>span.id</c> (ecs-tracing).</summary>
    public const string SpanId = "span.id";

    /// <summary><c>user.id</c> (ecs-user).</summary>
    public const string UserId = "user.id";

    /// <summary><c>organization.id</c> (ecs-organization): the Muonroi tenant id.</summary>
    public const string OrganizationId = "organization.id";

    /// <summary><c>event.kind</c> (ecs-event); allowed values in <see cref="EventKindValues"/>.</summary>
    public const string EventKind = "event.kind";

    /// <summary><c>event.action</c> (ecs-event): the audit action.</summary>
    public const string EventAction = "event.action";

    /// <summary><c>event.outcome</c> (ecs-event); allowed values in <see cref="EventOutcomeValues"/>.</summary>
    public const string EventOutcome = "event.outcome";

    /// <summary><c>service.name</c> (ecs-service).</summary>
    public const string ServiceName = "service.name";

    /// <summary><c>service.version</c> (ecs-service).</summary>
    public const string ServiceVersion = "service.version";

    /// <summary><c>service.environment</c> (ecs-service).</summary>
    public const string ServiceEnvironment = "service.environment";

    /// <summary><c>host.name</c> (ecs-host).</summary>
    public const string HostName = "host.name";

    /// <summary><c>process.pid</c> (ecs-process).</summary>
    public const string ProcessPid = "process.pid";

    /// <summary><c>ecs.version</c> (ecs-ecs).</summary>
    public const string EcsVersionField = "ecs.version";

    /// <summary>
    /// The custom object for everything ECS does not define (owner decision 2026-12-14). ECS defines no field
    /// set named <c>extra</c> (ecs-field-reference, retrieved 2026-12-14).
    /// </summary>
    public const string Extra = "extra";

    /// <summary><c>extra.data</c>: structured payloads (objects, arrays), kept apart from scalars.</summary>
    public const string ExtraData = "data";

    /// <summary><c>extra.audit</c>: audit details that have no ECS field.</summary>
    public const string ExtraAudit = "audit";

    /// <summary><c>extra.message_template</c>: the message template, for grouping records on boards.</summary>
    public const string ExtraMessageTemplate = "message_template";

    /// <summary><c>extra.correlation_id</c>: the Muonroi correlation id.</summary>
    public const string ExtraCorrelationId = "correlation_id";

    /// <summary>The <c>event.kind</c> written for audit records: <c>audit</c> is not an allowed value.</summary>
    public const string AuditEventKind = "event";

    /// <summary>Allowed <c>event.kind</c> values (ecs-allowed-values-event-kind, retrieved 2026-12-14).</summary>
    public static IReadOnlySet<string> EventKindValues { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "alert", "asset", "enrichment", "event", "metric", "state", "pipeline_error", "signal"
    };

    /// <summary>Allowed <c>event.outcome</c> values (ecs-allowed-values-event-outcome, retrieved 2026-12-14).</summary>
    public static IReadOnlySet<string> EventOutcomeValues { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "failure", "success", "unknown"
    };

    /// <summary>Every ECS leaf path the writer may emit; anything else must be under <see cref="Extra"/>.</summary>
    public static IReadOnlySet<string> AllPaths { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Timestamp, Message, LogLevel, LogLogger, LogOriginFunction, LogOriginFileName, LogOriginFileLine,
        ErrorType, ErrorMessage, ErrorStackTrace, ErrorCode, TraceId, SpanId,
        UserId, OrganizationId, EventKind, EventAction, EventOutcome, ServiceName, ServiceVersion,
        ServiceEnvironment, HostName, ProcessPid, EcsVersionField
    };
}
