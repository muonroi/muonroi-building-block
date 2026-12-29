namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Immutable record of an unredacted <c>[MTraceSensitive]</c> canary leak (<c>MSEC107</c>).
/// </summary>
/// <param name="SinkKind">Sink where the secret leaked (<c>HttpResponse</c>, <c>IInterceptedLogWriter</c>, <c>ITraceSessionStore</c>, <c>IMessageRouter</c>, or <c>IBackgroundJobScheduler</c>).</param>
/// <param name="PropertyName">Logical sensitive property name associated with the canary secret.</param>
/// <param name="SinkTarget">Category name, session ID, or endpoint identifier where the leak occurred.</param>
/// <param name="ObservedAtUtc">UTC timestamp when the leak was detected.</param>
public sealed record SensitiveDataLeakHit(
    string SinkKind,
    string PropertyName,
    string SinkTarget,
    DateTimeOffset ObservedAtUtc);

/// <summary>
/// Multi-sink inspector and dynamic <c>IInterceptedLogWriter</c> spy backend that tracks
/// <c>[MTraceSensitive]</c> canary secrets and emits <c>MSEC107</c> whenever raw sensitive values appear
/// unredacted in HTTP responses, logs, diagnostic trace sessions, published messages, or scheduled jobs.
/// </summary>
public sealed class SensitiveLeakLogSpy
{
    /// <summary>Default deterministic sensitive secret canary value.</summary>
    public const string DefaultSensitiveCanary = "__MUONROI_SENSITIVE_SECRET_991__";

    private readonly object? _innerWriter;
    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly ConcurrentDictionary<string, string> _trackedCanaries = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SensitiveDataLeakHit> _leaks = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SensitiveLeakLogSpy"/> class.
    /// </summary>
    /// <param name="innerWriter">Optional inner host <c>IInterceptedLogWriter</c> to forward log events to dynamically.</param>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    public SensitiveLeakLogSpy(
        object? innerWriter = null,
        SecurityProbeCaptureContext? captureContext = null)
    {
        _innerWriter = innerWriter;
        _captureContext = captureContext;
        _trackedCanaries[DefaultSensitiveCanary] = "SensitiveProperty";
    }

    /// <summary>Gets all sensitive data leak hits recorded across monitored sinks.</summary>
    public IReadOnlyCollection<SensitiveDataLeakHit> Leaks => _leaks;

    /// <summary>Gets all <c>MSEC107</c> findings emitted by this spy.</summary>
    public IReadOnlyCollection<MSecurityFinding> Findings => _findings;

    /// <summary>
    /// Creates and registers a deterministic sensitive canary secret for the specified property name.
    /// </summary>
    /// <param name="propertyName">The sensitive property name.</param>
    /// <param name="customCanary">Optional explicit canary value overriding the generated token.</param>
    /// <returns>The tracked canary secret string.</returns>
    public string TrackSensitiveCanary(string propertyName, string? customCanary = null)
    {
        string normalizedProp = string.IsNullOrWhiteSpace(propertyName) ? "SensitiveProperty" : propertyName.Trim();
        string canary = !string.IsNullOrWhiteSpace(customCanary)
            ? customCanary.Trim()
            : $"__MUONROI_SENSITIVE_{SanitizeToken(normalizedProp)}_991__";
        _trackedCanaries[canary] = normalizedProp;
        return canary;
    }

    /// <summary>
    /// Clears recorded leak hits and findings while keeping the default canary registered.
    /// </summary>
    public void Reset()
    {
        while (_leaks.TryDequeue(out _))
        {
        }

        while (_findings.TryDequeue(out _))
        {
        }

        _trackedCanaries.Clear();
        _trackedCanaries[DefaultSensitiveCanary] = "SensitiveProperty";
    }

    /// <summary>Inspects and forwards a structured log write event.</summary>
    public void Write(
        string categoryName,
        LogLevel level,
        ILogger? logger,
        string messageTemplate,
        params object?[] properties)
    {
        InspectLogEvent(categoryName, null, messageTemplate, properties);

        if (_innerWriter is not null)
        {
            MethodInfo? innerMethod = _innerWriter.GetType().GetMethod(
                "Write",
                [typeof(string), typeof(LogLevel), typeof(ILogger), typeof(string), typeof(object?[])]);
            if (innerMethod is not null)
            {
                _ = innerMethod.Invoke(_innerWriter, [categoryName, level, logger, messageTemplate, properties]);
                return;
            }
        }

        if (logger is not null && logger.IsEnabled(level))
        {
#pragma warning disable MSTD0003 // Justification: Enterprise scanner has zero dependency on Muonroi.Logging.Abstractions (GAP 132-1) and delegates directly to Microsoft.Extensions.Logging.ILogger.
            logger.Log(level, messageTemplate, properties);
#pragma warning restore MSTD0003
        }
    }

    /// <summary>Inspects and forwards a structured exception log write event.</summary>
    public void Write(
        string categoryName,
        LogLevel level,
        ILogger? logger,
        Exception exception,
        string messageTemplate,
        params object?[] properties)
    {
        InspectLogEvent(categoryName, exception, messageTemplate, properties);

        if (_innerWriter is not null)
        {
            MethodInfo? innerMethod = _innerWriter.GetType().GetMethod(
                "Write",
                [typeof(string), typeof(LogLevel), typeof(ILogger), typeof(Exception), typeof(string), typeof(object?[])]);
            if (innerMethod is not null)
            {
                _ = innerMethod.Invoke(_innerWriter, [categoryName, level, logger, exception, messageTemplate, properties]);
                return;
            }
        }

        if (logger is not null && logger.IsEnabled(level))
        {
#pragma warning disable MSTD0003 // Justification: Enterprise scanner has zero dependency on Muonroi.Logging.Abstractions (GAP 132-1) and delegates directly to Microsoft.Extensions.Logging.ILogger.
            logger.Log(level, exception, messageTemplate, properties);
#pragma warning restore MSTD0003
        }
    }

    /// <summary>
    /// Inspects an HTTP response body for unredacted sensitive canary values.
    /// </summary>
    /// <param name="responseBody">The raw HTTP response payload.</param>
    /// <param name="endpointId">The endpoint identifier that returned the response.</param>
    public void InspectHttpResponseBody(string? responseBody, string endpointId)
    {
        if (string.IsNullOrEmpty(responseBody))
        {
            return;
        }

        ScanText(responseBody, "HttpResponse", endpointId);
    }

    /// <summary>
    /// Inspects an outbound message or background job payload for unredacted sensitive canary values.
    /// </summary>
    /// <param name="payloadText">Serialized payload or argument text.</param>
    /// <param name="sinkKind">Sink name (<c>IMessageRouter</c> or <c>IBackgroundJobScheduler</c>).</param>
    /// <param name="sinkTarget">Target message or job type name.</param>
    public void InspectSinkPayload(string? payloadText, string sinkKind, string sinkTarget)
    {
        if (string.IsNullOrEmpty(payloadText))
        {
            return;
        }

        ScanText(payloadText, sinkKind, sinkTarget);
    }

    /// <summary>
    /// Inspects an exported trace session record (e.g. host <c>MTraceSessionRecord</c>) for unredacted sensitive canary values.
    /// </summary>
    /// <param name="session">The saved trace session record.</param>
    public void InspectTraceSession(object session)
    {
        SecurityGuard.NotNull(session);
        string sessionId = ReadStringProperty(session, "SessionId") ?? "session";
        if (ReadProperty(session, "Nodes") is System.Collections.IEnumerable nodes)
        {
            foreach (object? node in nodes)
            {
                if (node is not null)
                {
                    InspectTraceNode(node, sessionId, depth: 0);
                }
            }
        }
    }

    private void InspectTraceNode(object node, string sessionId, int depth)
    {
        if (depth > 16)
        {
            return;
        }

        string nodeName = ReadStringProperty(node, "Name") ?? "node";
        string target = $"TraceSession:{sessionId}/{nodeName}";
        ScanText(ReadStringProperty(node, "RequestJson"), "ITraceSessionStore", target);
        ScanText(ReadStringProperty(node, "ResponseJson"), "ITraceSessionStore", target);
        ScanText(ReadStringProperty(node, "InputFactsJson"), "ITraceSessionStore", target);
        ScanText(ReadStringProperty(node, "OutputFactsJson"), "ITraceSessionStore", target);
        ScanText(ReadStringProperty(node, "ErrorReason"), "ITraceSessionStore", target);

        if (ReadProperty(node, "LineTraces") is System.Collections.IEnumerable lineTraces)
        {
            foreach (object? line in lineTraces)
            {
                if (line is not null)
                {
                    ScanText(ReadStringProperty(line, "ValueJson"), "ITraceSessionStore", target);
                    ScanText(ReadStringProperty(line, "Condition"), "ITraceSessionStore", target);
                }
            }
        }

        if (ReadProperty(node, "Events") is System.Collections.IEnumerable events)
        {
            foreach (object? evt in events)
            {
                if (evt is not null)
                {
                    ScanText(ReadStringProperty(evt, "Message"), "ITraceSessionStore", target);
                    ScanText(ReadStringProperty(evt, "PayloadJson"), "ITraceSessionStore", target);
                }
            }
        }

        if (ReadProperty(node, "Children") is System.Collections.IEnumerable children)
        {
            foreach (object? child in children)
            {
                if (child is not null)
                {
                    InspectTraceNode(child, sessionId, depth + 1);
                }
            }
        }
    }

    private static object? ReadProperty(object instance, string propertyName) =>
        instance.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(instance);

    private static string? ReadStringProperty(object instance, string propertyName) =>
        ReadProperty(instance, propertyName)?.ToString();

    private void InspectLogEvent(
        string categoryName,
        Exception? exception,
        string? messageTemplate,
        object?[]? properties)
    {
        ScanText(messageTemplate, "IInterceptedLogWriter", categoryName);
        if (exception is not null)
        {
            ScanText(exception.Message, "IInterceptedLogWriter", categoryName);
        }

        if (properties is null)
        {
            return;
        }

        foreach (object? prop in properties)
        {
            InspectObjectValue(prop, "IInterceptedLogWriter", categoryName, depth: 0);
        }
    }

    private void InspectObjectValue(object? value, string sinkKind, string sinkTarget, int depth)
    {
        if (value is null || depth > 3)
        {
            return;
        }

        if (value is string str)
        {
            ScanText(str, sinkKind, sinkTarget);
            return;
        }

        Type type = value.GetType();
        if (type.IsPrimitive || type.IsEnum || value is decimal or Guid or DateTime or DateTimeOffset or TimeSpan)
        {
            return;
        }

        if (value is System.Collections.IEnumerable enumerable and not string)
        {
            int count = 0;
            foreach (object? item in enumerable)
            {
                if (++count > 32)
                {
                    break;
                }

                InspectObjectValue(item, sinkKind, sinkTarget, depth + 1);
            }

            return;
        }

        ScanText(value.ToString(), sinkKind, sinkTarget);

        PropertyInfo[] props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (PropertyInfo prop in props)
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            object? propVal = prop.GetValue(value);
            InspectObjectValue(propVal, sinkKind, sinkTarget, depth + 1);
        }
    }

    private void ScanText(string? text, string sinkKind, string sinkTarget)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        foreach (KeyValuePair<string, string> entry in _trackedCanaries)
        {
            if (text.Contains(entry.Key, StringComparison.Ordinal))
            {
                RecordLeak(sinkKind, entry.Value, sinkTarget);
            }
        }
    }

    private void RecordLeak(string sinkKind, string propertyName, string sinkTarget)
    {
        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;
        string endpointId = scope?.Endpoint.EndpointId ?? sinkTarget;

        SensitiveDataLeakHit hit = new(
            SinkKind: sinkKind,
            PropertyName: propertyName,
            SinkTarget: sinkTarget,
            ObservedAtUtc: DateTimeOffset.UtcNow);
        _leaks.Enqueue(hit);

        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC107,
            Severity = MSecuritySeverity.Critical,
            OwaspApiCategory = "API3:2023",
            OwaspTop10Category = "A02:2025",
            CweId = "CWE-200",
            EndpointId = endpointId,
            LocationType = scope?.Endpoint.Transport.ControllerTypeName,
            LocationMember = propertyName,
            Message = $"Sensitive property '{propertyName}' ([MTraceSensitive]) leaked unredacted to sink '{sinkKind}' ({sinkTarget}).",
            Evidence = $"Unredacted [MTraceSensitive] value for '{propertyName}' observed in {sinkKind} ({sinkTarget}).",
            IsRuntimeFinding = true
        };

        _findings.Enqueue(finding);
        scope?.RecordFinding(finding);
    }

    private static string SanitizeToken(string value)
    {
        StringBuilder sb = new(value.Length);
        foreach (char ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : '_');
        }

        return sb.ToString();
    }
}

/// <summary>
/// Dynamic <c>ITraceSessionStore</c> spy backend that inspects saved trace session snapshots
/// via <see cref="SensitiveLeakLogSpy"/> to detect <c>MSEC107</c> diagnostic trace leaks.
/// </summary>
public sealed class SensitiveLeakTraceStoreSpy(
    SensitiveLeakLogSpy leakSpy,
    object? innerStore = null)
{
    private readonly SensitiveLeakLogSpy _leakSpy = SecurityGuard.NotNull(leakSpy);
    private readonly object? _innerStore = innerStore;
    private readonly ConcurrentDictionary<string, object> _fallbackSessions = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the inner application <c>ITraceSessionStore</c> wrapped by this spy, or <see langword="null"/> when none was registered by the host.
    /// </summary>
    public object? InnerStore => _innerStore;

    /// <summary>Inspects and persists a trace session record.</summary>
    public Task SaveAsync(object session, TimeSpan? ttl = null, CancellationToken ct = default)
    {
        SecurityGuard.NotNull(session);
        _leakSpy.InspectTraceSession(session);

        if (_innerStore is not null)
        {
            MethodInfo? innerSave = _innerStore.GetType().GetMethod("SaveAsync", BindingFlags.Public | BindingFlags.Instance);
            if (innerSave?.Invoke(_innerStore, [session, ttl, ct]) is Task task)
            {
                return task;
            }
        }

        string tenantId = session.GetType().GetProperty("TenantId")?.GetValue(session)?.ToString() ?? "global";
        string sessionId = session.GetType().GetProperty("SessionId")?.GetValue(session)?.ToString() ?? Guid.NewGuid().ToString("N");
        _fallbackSessions[$"{tenantId}:{sessionId}"] = session;
        return Task.CompletedTask;
    }

    /// <summary>Retrieves a trace session record by identifier and tenant.</summary>
    public async Task<object?> GetAsync(string sessionId, string? tenantId, CancellationToken ct = default)
    {
        if (_innerStore is not null)
        {
            MethodInfo? innerGet = _innerStore.GetType().GetMethod("GetAsync", BindingFlags.Public | BindingFlags.Instance);
            if (innerGet?.Invoke(_innerStore, [sessionId, tenantId, ct]) is Task task)
            {
                await task.ConfigureAwait(false);
                return task.GetType().GetProperty("Result")?.GetValue(task);
            }
        }

        return TryGetFallbackSession(sessionId, tenantId);
    }

    /// <summary>Queries trace session records by tenant and time window.</summary>
    public async Task<IReadOnlyList<object>> QueryByTenantAsync(
        string tenantId,
        DateTime from,
        DateTime to,
        int maxResults = 100,
        CancellationToken ct = default)
    {
        if (_innerStore is not null)
        {
            MethodInfo? innerQuery = _innerStore.GetType().GetMethod("QueryByTenantAsync", BindingFlags.Public | BindingFlags.Instance);
            if (innerQuery?.Invoke(_innerStore, [tenantId, from, to, maxResults, ct]) is Task task)
            {
                await task.ConfigureAwait(false);
                object? res = task.GetType().GetProperty("Result")?.GetValue(task);
                if (res is System.Collections.IEnumerable enumerable)
                {
                    List<object> items = [];
                    foreach (object? item in enumerable)
                    {
                        if (item is not null)
                        {
                            items.Add(item);
                        }
                    }

                    return items;
                }
            }
        }

        return QueryFallbackByTenant(tenantId, from, to, maxResults);
    }

    /// <summary>Retrieves a trace session record by identifier and tenant.</summary>
    public object? TryGetFallbackSession(string sessionId, string? tenantId)
    {
        _fallbackSessions.TryGetValue($"{tenantId ?? "global"}:{sessionId}", out object? record);
        return record;
    }

    /// <summary>Queries fallback trace session records by tenant and time window.</summary>
    public IReadOnlyList<object> QueryFallbackByTenant(string tenantId, DateTime from, DateTime to, int maxResults = 100)
    {
        return _fallbackSessions.Values
            .Where(s =>
            {
                string? t = s.GetType().GetProperty("TenantId")?.GetValue(s)?.ToString();
                object? startedObj = s.GetType().GetProperty("StartedAt")?.GetValue(s);
                DateTime started = startedObj is DateTime dt ? dt : DateTime.MinValue;
                return string.Equals(t, tenantId, StringComparison.Ordinal) && started >= from && started <= to;
            })
            .OrderByDescending(s => s.GetType().GetProperty("StartedAt")?.GetValue(s) is DateTime dt ? dt : DateTime.MinValue)
            .Take(maxResults)
            .ToList();
    }
}
