namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Immutable record of an unredacted <see cref="MTraceSensitiveAttribute"/> canary leak (<c>MSEC107</c>).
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
/// <see cref="IInterceptedLogWriter"/> decorator and multi-sink inspector that tracks <see cref="MTraceSensitiveAttribute"/>
/// canary secrets and emits <c>MSEC107</c> whenever raw sensitive values appear unredacted in HTTP responses, logs,
/// diagnostic trace sessions, published messages, or scheduled background jobs.
/// </summary>
public sealed class SensitiveLeakLogSpy : IInterceptedLogWriter
{
    /// <summary>Default deterministic sensitive secret canary value.</summary>
    public const string DefaultSensitiveCanary = "__MUONROI_SENSITIVE_SECRET_991__";

    private readonly IInterceptedLogWriter? _innerWriter;
    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly ConcurrentDictionary<string, string> _trackedCanaries = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SensitiveDataLeakHit> _leaks = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SensitiveLeakLogSpy"/> class.
    /// </summary>
    /// <param name="innerWriter">Optional inner <see cref="IInterceptedLogWriter"/> to forward log events to.</param>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    public SensitiveLeakLogSpy(
        IInterceptedLogWriter? innerWriter = null,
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
    /// <param name="propertyName">The <see cref="MTraceSensitiveAttribute"/> property name.</param>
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

    /// <inheritdoc />
    public void Write(
        string categoryName,
        LogLevel level,
        ILogger logger,
        string messageTemplate,
        params object?[] properties)
    {
        InspectLogEvent(categoryName, null, messageTemplate, properties);

        if (_innerWriter is not null)
        {
            _innerWriter.Write(categoryName, level, logger, messageTemplate, properties);
            return;
        }

        if (logger is not null && logger.IsEnabled(level))
        {
#pragma warning disable MSTD0003 // Justification: IInterceptedLogWriter contract supplies Microsoft.Extensions.Logging.ILogger directly for terminal delegation.
            logger.Log(level, messageTemplate, properties);
#pragma warning restore MSTD0003
        }
    }

    /// <inheritdoc />
    public void Write(
        string categoryName,
        LogLevel level,
        ILogger logger,
        Exception exception,
        string messageTemplate,
        params object?[] properties)
    {
        InspectLogEvent(categoryName, exception, messageTemplate, properties);

        if (_innerWriter is not null)
        {
            _innerWriter.Write(categoryName, level, logger, exception, messageTemplate, properties);
            return;
        }

        if (logger is not null && logger.IsEnabled(level))
        {
#pragma warning disable MSTD0003 // Justification: IInterceptedLogWriter contract supplies Microsoft.Extensions.Logging.ILogger directly for terminal delegation.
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
    /// Inspects an exported <see cref="MTraceSessionRecord"/> for unredacted sensitive canary values.
    /// </summary>
    /// <param name="session">The saved trace session record.</param>
    public void InspectTraceSession(MTraceSessionRecord session)
    {
        MGuard.NotNull(session);
        foreach (MTraceNodeRecord node in session.Nodes)
        {
            InspectTraceNode(node, session.SessionId);
        }
    }

    private void InspectTraceNode(MTraceNodeRecord node, string sessionId)
    {
        string target = $"TraceSession:{sessionId}/{node.Name}";
        ScanText(node.RequestJson, "ITraceSessionStore", target);
        ScanText(node.ResponseJson, "ITraceSessionStore", target);
        ScanText(node.InputFactsJson, "ITraceSessionStore", target);
        ScanText(node.OutputFactsJson, "ITraceSessionStore", target);
        ScanText(node.ErrorReason, "ITraceSessionStore", target);

        foreach (MLineTraceRecord line in node.LineTraces)
        {
            ScanText(line.ValueJson, "ITraceSessionStore", target);
            ScanText(line.Condition, "ITraceSessionStore", target);
        }

        foreach (MTraceEventRecord evt in node.Events)
        {
            ScanText(evt.Message, "ITraceSessionStore", target);
            ScanText(evt.PayloadJson, "ITraceSessionStore", target);
        }

        foreach (MTraceNodeRecord child in node.Children)
        {
            InspectTraceNode(child, sessionId);
        }
    }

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
/// <see cref="ITraceSessionStore"/> decorator that inspects saved <see cref="MTraceSessionRecord"/> snapshots
/// via <see cref="SensitiveLeakLogSpy"/> to detect <c>MSEC107</c> diagnostic trace leaks.
/// </summary>
public sealed class SensitiveLeakTraceStoreSpy(
    SensitiveLeakLogSpy leakSpy,
    ITraceSessionStore? innerStore = null) : ITraceSessionStore
{
    private readonly SensitiveLeakLogSpy _leakSpy = MGuard.NotNull(leakSpy);
    private readonly ITraceSessionStore? _innerStore = innerStore;
    private readonly ConcurrentDictionary<string, MTraceSessionRecord> _fallbackSessions = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the inner application <see cref="ITraceSessionStore"/> wrapped by this spy, or <see langword="null"/> when none was registered by the host.
    /// </summary>
    public ITraceSessionStore? InnerStore => _innerStore;

    /// <inheritdoc />
    public Task SaveAsync(MTraceSessionRecord session, TimeSpan? ttl = null, CancellationToken ct = default)
    {
        MGuard.NotNull(session);
        _leakSpy.InspectTraceSession(session);

        if (_innerStore is not null)
        {
            return _innerStore.SaveAsync(session, ttl, ct);
        }

        _fallbackSessions[$"{session.TenantId ?? "global"}:{session.SessionId}"] = session;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<MTraceSessionRecord?> GetAsync(string sessionId, string? tenantId, CancellationToken ct = default)
    {
        if (_innerStore is not null)
        {
            return _innerStore.GetAsync(sessionId, tenantId, ct);
        }

        _fallbackSessions.TryGetValue($"{tenantId ?? "global"}:{sessionId}", out MTraceSessionRecord? record);
        return Task.FromResult(record);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MTraceSessionRecord>> QueryByTenantAsync(
        string tenantId,
        DateTime from,
        DateTime to,
        int maxResults = 100,
        CancellationToken ct = default)
    {
        if (_innerStore is not null)
        {
            return _innerStore.QueryByTenantAsync(tenantId, from, to, maxResults, ct);
        }

        IReadOnlyList<MTraceSessionRecord> list =
        [
            .. _fallbackSessions.Values
                .Where(s => s.TenantId == tenantId && s.StartedAt >= from && s.StartedAt <= to)
                .OrderByDescending(s => s.StartedAt)
                .Take(maxResults)
        ];
        return Task.FromResult(list);
    }
}
