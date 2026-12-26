using System.Collections;

using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Sandbox;

/// <summary>
/// Canonical dictionary keys populated in <see cref="ISecurityTestHostContext.Properties"/> by the OSS sandbox spies.
/// </summary>
public static class SandboxPropertyKeys
{
    /// <summary>Key mapping to <see cref="IReadOnlyList{T}"/> of <see cref="Uri"/> instances intercepted on outbound HTTP clients.</summary>
    public const string OutboundHttpUris = "OutboundHttpUris";

    /// <summary>Key mapping to <see cref="IReadOnlyList{T}"/> of <see cref="SandboxOutboundHttpRequestRecord"/> entries.</summary>
    public const string OutboundHttpRequests = "OutboundHttpRequests";

    /// <summary>Key mapping to <see cref="IReadOnlyList{T}"/> of <see cref="SandboxRoutedMessageRecord"/> entries.</summary>
    public const string RoutedMessages = "RoutedMessages";

    /// <summary>Key mapping to <see cref="IReadOnlyList{T}"/> of <see cref="SandboxScheduledJobRecord"/> entries.</summary>
    public const string ScheduledJobs = "ScheduledJobs";

    /// <summary>Internal property bag key storing the active <see cref="SandboxMessageRouterSpy"/> instance for host customizers.</summary>
    internal const string MessageRouterSpyInstance = "__Muonroi.SecurityTesting.MessageRouterSpy";

    /// <summary>Internal property bag key storing the active <see cref="SandboxBackgroundJobSpy"/> instance for host customizers.</summary>
    internal const string BackgroundJobSpyInstance = "__Muonroi.SecurityTesting.BackgroundJobSpy";
}

/// <summary>
/// Thread-safe append-only list exposed in <see cref="ISecurityTestHostContext.Properties"/>.
/// </summary>
/// <typeparam name="T">Recorded item type.</typeparam>
internal sealed class ThreadSafeSandboxList<T> : IReadOnlyList<T>
{
    private readonly object _sync = new();
    private readonly List<T> _items = [];

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _items.Count;
            }
        }
    }

    public T this[int index]
    {
        get
        {
            lock (_sync)
            {
                return _items[index];
            }
        }
    }

    public void Add(T item)
    {
        lock (_sync)
        {
            _items.Add(item);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _items.Clear();
        }
    }

    public IEnumerator<T> GetEnumerator()
    {
        List<T> snapshot;
        lock (_sync)
        {
            snapshot = [.. _items];
        }

        return snapshot.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Captures details of an external outbound HTTP call intercepted by the security test sandbox.
/// </summary>
/// <param name="HttpMethod">HTTP verb of the attempted outbound request.</param>
/// <param name="RequestUri">Target external URI.</param>
/// <param name="InterceptedAtUtc">UTC timestamp when the call was intercepted.</param>
/// <param name="TraceId">Optional distributed <see cref="System.Diagnostics.Activity"/> TraceId active when the outbound call occurred.</param>
/// <param name="WasBlocked">Whether the sandbox returned a blocking error response (403/502) rather than a virtualized 200 OK response.</param>
/// <param name="CorrelationId">Optional probe correlation ID positively attributed from request headers or the probe's async flow; <see langword="null"/> when unattributed.</param>
/// <param name="SequenceNumber">Monotonic process-wide sequence number captured when this outbound HTTP call started (Aspect 1).</param>
/// <param name="BlockReason">Optional machine-readable named reason explaining how and why the outbound call was blocked (for example <c>BypassedHttpClientFactoryBlockedByProcessProxy</c> or <c>BlockedByHttpClientFactorySandbox</c>).</param>
public sealed record SandboxOutboundHttpRequestRecord(
    string HttpMethod,
    Uri RequestUri,
    DateTimeOffset InterceptedAtUtc,
    string? TraceId = null,
    bool WasBlocked = true,
    string? CorrelationId = null,
    long SequenceNumber = 0,
    string? BlockReason = null);

/// <summary>
/// Collects all outbound <see cref="HttpClient"/> calls intercepted inside the security test sandbox.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public sealed class SandboxOutboundHttpSpy
{
    private readonly ThreadSafeSandboxList<Uri> _uris = new();
    private readonly ThreadSafeSandboxList<SandboxOutboundHttpRequestRecord> _requests = new();
    private readonly ThreadSafeSandboxList<SecurityOutboundEscapeRecord> _escapedCalls = new();

    /// <summary>Gets the recorded outbound target URIs in chronological order.</summary>
    public IReadOnlyList<Uri> AttemptedUris => _uris;

    /// <summary>Gets the recorded outbound HTTP request descriptors in chronological order.</summary>
    public IReadOnlyList<SandboxOutboundHttpRequestRecord> AttemptedRequests => _requests;

    /// <summary>Gets outbound connections or HTTP requests observed escaping the proxy guard via the process-wide socket/HTTP monitor.</summary>
    public IReadOnlyList<SecurityOutboundEscapeRecord> EscapedCalls => _escapedCalls;

    /// <summary>
    /// Records an intercepted outbound HTTP request.
    /// </summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="requestUri">Target URI.</param>
    /// <param name="traceId">Optional active trace identifier; falls back to <see cref="System.Diagnostics.Activity.Current"/>.</param>
    /// <param name="wasBlocked">Whether the outbound request was blocked with an error response (true) or virtualized with 200 OK (false).</param>
    /// <param name="correlationId">Optional explicit probe correlation ID from request headers; falls back to the active probe's ambient flow only.</param>
    /// <param name="blockReason">Optional machine-readable named reason explaining why the outbound call was blocked.</param>
    public void Record(
        string method,
        Uri requestUri,
        string? traceId = null,
        bool wasBlocked = true,
        string? correlationId = null,
        string? blockReason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(requestUri);

        string? resolvedTraceId = !string.IsNullOrWhiteSpace(traceId)
            ? traceId.Trim()
            : (System.Diagnostics.Activity.Current is { TraceId: var tid } && tid != default
                ? tid.ToString()
                : SecurityProbeCorrelationContext.CurrentProbeTraceId);
        string? resolvedCorrelationId = !string.IsNullOrWhiteSpace(correlationId)
            ? correlationId.Trim()
            : (!string.IsNullOrWhiteSpace(SecurityProbeCorrelationContext.CurrentProbeCorrelationId)
                ? SecurityProbeCorrelationContext.CurrentProbeCorrelationId
                : null);
        string? resolvedBlockReason = !string.IsNullOrWhiteSpace(blockReason)
            ? blockReason.Trim()
            : (wasBlocked ? "BlockedByHttpClientFactorySandbox" : null);

        _uris.Add(requestUri);
        _requests.Add(new SandboxOutboundHttpRequestRecord(
            method,
            requestUri,
            DateTimeOffset.UtcNow,
            resolvedTraceId,
            wasBlocked,
            resolvedCorrelationId,
            SqlStatementSqlParser.NextSequenceNumber(),
            resolvedBlockReason));
    }

    /// <summary>
    /// Records an outbound connection or HTTP request that escaped the proxy guard.
    /// </summary>
    /// <param name="record">Observed escape record.</param>
    public void RecordEscape(SecurityOutboundEscapeRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _escapedCalls.Add(record);
    }

    /// <summary>
    /// Clears all recorded outbound requests, URIs, and escapes.
    /// </summary>
    public void Reset()
    {
        _uris.Clear();
        _requests.Clear();
        _escapedCalls.Clear();
    }
}

/// <summary>
/// Delegating handler injected into all <see cref="IHttpClientFactory"/> pipelines to block external internet
/// calls deterministically while recording attempted URIs in <see cref="SandboxOutboundHttpSpy"/>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public sealed class SandboxOutboundHttpInterceptingHandler : DelegatingHandler
{
    private readonly SandboxOutboundHttpSpy _spy;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxOutboundHttpInterceptingHandler"/> class.
    /// </summary>
    /// <param name="spy">Shared outbound HTTP spy collector.</param>
    public SandboxOutboundHttpInterceptingHandler(SandboxOutboundHttpSpy spy)
    {
        ArgumentNullException.ThrowIfNull(spy);
        _spy = spy;
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        Uri uri = request.RequestUri ?? new Uri("http://unknown.sandbox.invalid/");
        string? reqCorrId = TryExtractHeader(request, "X-Correlation-Id")
            ?? TryExtractHeader(request, "X-Request-Id");
        _spy.Record(request.Method.Method, uri, correlationId: reqCorrId);

        string payload = JsonSerializer.Serialize(new
        {
            sandboxBlocked = true,
            method = request.Method.Method,
            uri = uri.ToString()
        });

        HttpResponseMessage blockedResponse = new(HttpStatusCode.BadGateway)
        {
            RequestMessage = request,
            ReasonPhrase = "Blocked by Muonroi SecurityTesting Outbound Sandbox",
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        return Task.FromResult(blockedResponse);
    }

    private static string? TryExtractHeader(HttpRequestMessage request, string name)
    {
        if (request.Headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            string joined = string.Join(",", values).Trim();
            if (!string.IsNullOrWhiteSpace(joined))
            {
                return joined;
            }
        }

        return null;
    }
}

/// <summary>
/// <see cref="IHttpMessageHandlerBuilderFilter"/> that attaches <see cref="SandboxOutboundHttpInterceptingHandler"/>
/// to every <see cref="HttpClient"/> constructed via <see cref="IHttpClientFactory"/> in the host under test.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public sealed class SandboxHttpMessageHandlerBuilderFilter : IHttpMessageHandlerBuilderFilter
{
    private readonly SandboxOutboundHttpSpy _spy;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxHttpMessageHandlerBuilderFilter"/> class.
    /// </summary>
    /// <param name="spy">Shared outbound HTTP spy collector.</param>
    public SandboxHttpMessageHandlerBuilderFilter(SandboxOutboundHttpSpy spy)
    {
        ArgumentNullException.ThrowIfNull(spy);
        _spy = spy;
    }

    /// <inheritdoc />
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        ArgumentNullException.ThrowIfNull(next);

        return builder =>
        {
            next(builder);
            builder.AdditionalHandlers.Insert(0, new SandboxOutboundHttpInterceptingHandler(_spy));
        };
    }
}

/// <summary>
/// Represents a single message captured by <see cref="SandboxMessageRouterSpy"/> during security test execution.
/// </summary>
/// <param name="MessageTypeName">CLR full name of the routed message.</param>
/// <param name="Message">Captured message instance.</param>
/// <param name="TenantId">Ambient tenant identifier on the routing context, if any.</param>
/// <param name="CorrelationId">Correlation identifier on the routing context.</param>
/// <param name="RoutedAtUtc">UTC timestamp when routing was invoked.</param>
public sealed record SandboxRoutedMessageRecord(
    string MessageTypeName,
    object Message,
    string? TenantId,
    string CorrelationId,
    DateTimeOffset RoutedAtUtc);

/// <summary>
/// Deterministic in-memory recorder capturing routed messages during security test execution.
/// Framework-specific adapters (such as <c>Muonroi.SecurityTesting.Extensions.Muonroi</c>) forward
/// intercepted messages into this recorder.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public sealed class SandboxMessageRouterSpy
{
    private readonly ThreadSafeSandboxList<SandboxRoutedMessageRecord> _messages = new();

    /// <summary>Gets all routed messages captured during test execution.</summary>
    public IReadOnlyList<SandboxRoutedMessageRecord> RoutedMessages => _messages;

    /// <summary>
    /// Records a routed message instance.
    /// </summary>
    /// <param name="record">Captured routing record.</param>
    public void Record(SandboxRoutedMessageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _messages.Add(record);
    }

    /// <summary>
    /// Clears all captured messages.
    /// </summary>
    public void Reset() => _messages.Clear();
}

/// <summary>
/// Represents a background job invocation captured in memory by <see cref="SandboxBackgroundJobSpy"/>.
/// </summary>
/// <param name="JobId">Deterministic synthetic job identifier.</param>
/// <param name="Operation">Scheduler operation (<c>Enqueue</c>, <c>Schedule</c>, <c>AddOrUpdateRecurring</c>, or <c>RemoveRecurring</c>).</param>
/// <param name="JobTypeName">Target job CLR type name.</param>
/// <param name="ExpressionSummary">Serialized expression representation, if applicable.</param>
/// <param name="ScheduledForUtc">Scheduled execution timestamp, if delayed.</param>
/// <param name="CronExpression">CRON expression, if recurring.</param>
/// <param name="RecordedAtUtc">UTC timestamp when captured.</param>
public sealed record SandboxScheduledJobRecord(
    string JobId,
    string Operation,
    string JobTypeName,
    string? ExpressionSummary,
    DateTimeOffset? ScheduledForUtc,
    string? CronExpression,
    DateTimeOffset RecordedAtUtc);

/// <summary>
/// Deterministic in-memory background job spy that captures scheduled and recurring jobs
/// without dispatching external background workers.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public sealed class SandboxBackgroundJobSpy
{
    private readonly ThreadSafeSandboxList<SandboxScheduledJobRecord> _jobs = new();
    private int _counter;

    /// <summary>Gets all background job operations recorded during test execution.</summary>
    public IReadOnlyList<SandboxScheduledJobRecord> ScheduledJobs => _jobs;

    /// <summary>
    /// Records a background job operation with a generated synthetic job identifier.
    /// </summary>
    /// <param name="operation">Scheduler operation name.</param>
    /// <param name="jobTypeName">Target job CLR type name.</param>
    /// <param name="expressionSummary">Optional serialized expression summary.</param>
    /// <param name="scheduledForUtc">Optional scheduled UTC timestamp.</param>
    /// <param name="cronExpression">Optional CRON expression.</param>
    /// <returns>The synthetic job identifier assigned to the recorded entry.</returns>
    public string Record(
        string operation,
        string jobTypeName,
        string? expressionSummary = null,
        DateTimeOffset? scheduledForUtc = null,
        string? cronExpression = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobTypeName);

        string id = NextJobId();
        _jobs.Add(new SandboxScheduledJobRecord(
            id,
            operation,
            jobTypeName,
            expressionSummary,
            scheduledForUtc,
            cronExpression,
            DateTimeOffset.UtcNow));
        return id;
    }

    /// <summary>
    /// Records an immediate background job enqueue invocation.
    /// </summary>
    /// <typeparam name="T">Target job service type.</typeparam>
    /// <param name="methodCall">Job invocation expression.</param>
    /// <returns>The synthetic job identifier.</returns>
    public string Enqueue<T>(Expression<Func<T, Task>> methodCall)
    {
        ArgumentNullException.ThrowIfNull(methodCall);
        return Record(
            "Enqueue",
            typeof(T).FullName ?? typeof(T).Name,
            methodCall.ToString());
    }

    /// <summary>
    /// Records a delayed background job scheduling invocation.
    /// </summary>
    /// <typeparam name="T">Target job service type.</typeparam>
    /// <param name="methodCall">Job invocation expression.</param>
    /// <param name="enqueueAt">Scheduled execution timestamp.</param>
    /// <returns>The synthetic job identifier.</returns>
    public string Schedule<T>(Expression<Func<T, Task>> methodCall, DateTimeOffset enqueueAt)
    {
        ArgumentNullException.ThrowIfNull(methodCall);
        return Record(
            "Schedule",
            typeof(T).FullName ?? typeof(T).Name,
            methodCall.ToString(),
            enqueueAt);
    }

    /// <summary>
    /// Records a recurring background job registration or update.
    /// </summary>
    /// <typeparam name="T">Target job service type.</typeparam>
    /// <param name="recurringJobId">Recurring job identifier.</param>
    /// <param name="methodCall">Job invocation expression.</param>
    /// <param name="cronExpression">CRON schedule expression.</param>
    public void AddOrUpdateRecurring<T>(
        string recurringJobId,
        Expression<Func<T, Task>> methodCall,
        string cronExpression)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recurringJobId);
        ArgumentNullException.ThrowIfNull(methodCall);
        ArgumentException.ThrowIfNullOrWhiteSpace(cronExpression);

        _jobs.Add(new SandboxScheduledJobRecord(
            recurringJobId,
            "AddOrUpdateRecurring",
            typeof(T).FullName ?? typeof(T).Name,
            methodCall.ToString(),
            null,
            cronExpression,
            DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Records removal of a recurring background job.
    /// </summary>
    /// <param name="recurringJobId">Recurring job identifier.</param>
    public void RemoveRecurring(string recurringJobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recurringJobId);
        _jobs.Add(new SandboxScheduledJobRecord(
            recurringJobId,
            "RemoveRecurring",
            "RecurringJob",
            null,
            null,
            null,
            DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Clears all recorded job entries.
    /// </summary>
    public void Reset() => _jobs.Clear();

    private string NextJobId()
    {
        int next = Interlocked.Increment(ref _counter);
        return $"sandbox-job-{next.ToString(CultureInfo.InvariantCulture)}";
    }
}
