using System.Collections;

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
/// Captures details of an external outbound HTTP call intercepted and blocked by the security test sandbox.
/// </summary>
/// <param name="HttpMethod">HTTP verb of the attempted outbound request.</param>
/// <param name="RequestUri">Target external URI.</param>
/// <param name="InterceptedAtUtc">UTC timestamp when the call was intercepted.</param>
public sealed record SandboxOutboundHttpRequestRecord(
    string HttpMethod,
    Uri RequestUri,
    DateTimeOffset InterceptedAtUtc);

/// <summary>
/// Collects all outbound <see cref="HttpClient"/> calls intercepted inside the security test sandbox.
/// </summary>
public sealed class SandboxOutboundHttpSpy
{
    private readonly ThreadSafeSandboxList<Uri> _uris = new();
    private readonly ThreadSafeSandboxList<SandboxOutboundHttpRequestRecord> _requests = new();

    /// <summary>Gets the recorded outbound target URIs in chronological order.</summary>
    public IReadOnlyList<Uri> AttemptedUris => _uris;

    /// <summary>Gets the recorded outbound HTTP request descriptors in chronological order.</summary>
    public IReadOnlyList<SandboxOutboundHttpRequestRecord> AttemptedRequests => _requests;

    /// <summary>
    /// Records an intercepted outbound HTTP request.
    /// </summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="requestUri">Target URI.</param>
    public void Record(string method, Uri requestUri)
    {
        MGuard.NotEmpty(method);
        MGuard.NotNull(requestUri);

        _uris.Add(requestUri);
        _requests.Add(new SandboxOutboundHttpRequestRecord(method, requestUri, DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Clears all recorded outbound requests and URIs.
    /// </summary>
    public void Reset()
    {
        _uris.Clear();
        _requests.Clear();
    }
}

/// <summary>
/// Delegating handler injected into all <see cref="IHttpClientFactory"/> pipelines to block external internet
/// calls deterministically while recording attempted URIs in <see cref="SandboxOutboundHttpSpy"/>.
/// </summary>
public sealed class SandboxOutboundHttpInterceptingHandler : DelegatingHandler
{
    private readonly SandboxOutboundHttpSpy _spy;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxOutboundHttpInterceptingHandler"/> class.
    /// </summary>
    /// <param name="spy">Shared outbound HTTP spy collector.</param>
    public SandboxOutboundHttpInterceptingHandler(SandboxOutboundHttpSpy spy)
    {
        _spy = MGuard.NotNull(spy);
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        MGuard.NotNull(request);

        Uri uri = request.RequestUri ?? new Uri("http://unknown.sandbox.invalid/");
        _spy.Record(request.Method.Method, uri);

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
}

/// <summary>
/// <see cref="IHttpMessageHandlerBuilderFilter"/> that attaches <see cref="SandboxOutboundHttpInterceptingHandler"/>
/// to every <see cref="HttpClient"/> constructed via <see cref="IHttpClientFactory"/> in the host under test.
/// </summary>
public sealed class SandboxHttpMessageHandlerBuilderFilter : IHttpMessageHandlerBuilderFilter
{
    private readonly SandboxOutboundHttpSpy _spy;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxHttpMessageHandlerBuilderFilter"/> class.
    /// </summary>
    /// <param name="spy">Shared outbound HTTP spy collector.</param>
    public SandboxHttpMessageHandlerBuilderFilter(SandboxOutboundHttpSpy spy)
    {
        _spy = MGuard.NotNull(spy);
    }

    /// <inheritdoc />
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
    {
        MGuard.NotNull(next);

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
/// Deterministic in-memory recorder backing <see cref="SandboxMessageRouterSpy{TMessage}"/> registrations.
/// </summary>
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
        MGuard.NotNull(record);
        _messages.Add(record);
    }

    /// <summary>
    /// Clears all captured messages.
    /// </summary>
    public void Reset() => _messages.Clear();
}

/// <summary>
/// Open-generic <see cref="IMessageRouter{TMessage}"/> spy that captures outgoing messages in memory
/// without requiring an external broker.
/// </summary>
/// <typeparam name="TMessage">Message type.</typeparam>
public sealed class SandboxMessageRouterSpy<TMessage> : IMessageRouter<TMessage>
    where TMessage : class
{
    private readonly SandboxMessageRouterSpy _recorder;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxMessageRouterSpy{TMessage}"/> class.
    /// </summary>
    /// <param name="recorder">Shared singleton message recorder.</param>
    public SandboxMessageRouterSpy(SandboxMessageRouterSpy recorder)
    {
        _recorder = MGuard.NotNull(recorder);
    }

    /// <inheritdoc />
    public int Order => 0;

    /// <inheritdoc />
    public string Code => "Muonroi.SecurityTesting.SandboxMessageRouterSpy";

    /// <inheritdoc />
    public Task<IRoutingDecision> RouteAsync(
        TMessage message,
        IRoutingContext context,
        CancellationToken ct = default)
    {
        MGuard.NotNull(message);
        MGuard.NotNull(context);

        _recorder.Record(new SandboxRoutedMessageRecord(
            typeof(TMessage).FullName ?? typeof(TMessage).Name,
            message,
            context.TenantId,
            context.CorrelationId,
            DateTimeOffset.UtcNow));

        return Task.FromResult(RoutingDecision.PassThrough);
    }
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
/// Deterministic in-memory <see cref="IBackgroundJobScheduler"/> spy that captures scheduled and recurring jobs
/// without dispatching external background workers.
/// </summary>
public sealed class SandboxBackgroundJobSpy : IBackgroundJobScheduler
{
    private readonly ThreadSafeSandboxList<SandboxScheduledJobRecord> _jobs = new();
    private int _counter;

    /// <summary>Gets all background job operations recorded during test execution.</summary>
    public IReadOnlyList<SandboxScheduledJobRecord> ScheduledJobs => _jobs;

    /// <inheritdoc />
    public string Enqueue<T>(Expression<Func<T, Task>> methodCall)
    {
        MGuard.NotNull(methodCall);
        string id = NextJobId();
        _jobs.Add(new SandboxScheduledJobRecord(
            id,
            "Enqueue",
            typeof(T).FullName ?? typeof(T).Name,
            methodCall.ToString(),
            null,
            null,
            DateTimeOffset.UtcNow));
        return id;
    }

    /// <inheritdoc />
    public string Schedule<T>(Expression<Func<T, Task>> methodCall, DateTimeOffset enqueueAt)
    {
        MGuard.NotNull(methodCall);
        string id = NextJobId();
        _jobs.Add(new SandboxScheduledJobRecord(
            id,
            "Schedule",
            typeof(T).FullName ?? typeof(T).Name,
            methodCall.ToString(),
            enqueueAt,
            null,
            DateTimeOffset.UtcNow));
        return id;
    }

    /// <inheritdoc />
    public void AddOrUpdateRecurring<T>(
        string recurringJobId,
        Expression<Func<T, Task>> methodCall,
        string cronExpression)
    {
        MGuard.NotEmpty(recurringJobId);
        MGuard.NotNull(methodCall);
        MGuard.NotEmpty(cronExpression);

        _jobs.Add(new SandboxScheduledJobRecord(
            recurringJobId,
            "AddOrUpdateRecurring",
            typeof(T).FullName ?? typeof(T).Name,
            methodCall.ToString(),
            null,
            cronExpression,
            DateTimeOffset.UtcNow));
    }

    /// <inheritdoc />
    public void RemoveRecurring(string recurringJobId)
    {
        MGuard.NotEmpty(recurringJobId);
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
