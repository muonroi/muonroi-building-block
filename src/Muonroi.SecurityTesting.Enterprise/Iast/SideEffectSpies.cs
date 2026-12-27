using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Immutable record of an outbound integration/domain message captured by <see cref="InMemoryMessageRouterSpy"/>.
/// </summary>
/// <param name="MessageType">Full CLR type name of the published/routed message.</param>
/// <param name="PayloadJson">Serialized JSON payload of the message.</param>
/// <param name="TenantId">Ambient tenant identifier, if available.</param>
/// <param name="CorrelationId">Ambient correlation identifier, if available.</param>
/// <param name="EndpointId">Active endpoint identifier when published, if known.</param>
/// <param name="ObservedAtUtc">UTC timestamp when captured.</param>
public sealed record CapturedRoutedMessage(
    string MessageType,
    string PayloadJson,
    string? TenantId,
    string? CorrelationId,
    string? EndpointId,
    DateTimeOffset ObservedAtUtc);

/// <summary>
/// Immutable record of a scheduled or enqueued background job captured by <see cref="InMemoryBackgroundJobSpy"/>.
/// </summary>
/// <param name="JobId">Synthetic job identifier returned to the caller.</param>
/// <param name="JobTypeName">Target job handler CLR type name.</param>
/// <param name="ExpressionSummary">String representation of the scheduled call expression.</param>
/// <param name="ExtractedArgumentsText">Evaluated constant/closure argument values inspected for sensitive leaks.</param>
/// <param name="EndpointId">Active endpoint identifier when scheduled, if known.</param>
/// <param name="ObservedAtUtc">UTC timestamp when scheduled.</param>
public sealed record CapturedBackgroundJob(
    string JobId,
    string JobTypeName,
    string ExpressionSummary,
    string ExtractedArgumentsText,
    string? EndpointId,
    DateTimeOffset ObservedAtUtc);

/// <summary>
/// Singleton in-memory spy capturing all messages routed through <see cref="IMessageRouter{TMessage}"/> or <see cref="IEventOutboxStore"/>
/// to detect unauthorized side-effect leaks (<c>MSEC101</c>/<c>MSEC102</c>) and sensitive data leaks (<c>MSEC107</c>).
/// </summary>
public sealed class InMemoryMessageRouterSpy
{
    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly SensitiveLeakLogSpy? _leakSpy;
    private readonly IMLog<InMemoryMessageRouterSpy>? _logger;
    private readonly SandboxMessageRouterSpy? _ossMessageSpy;
    private readonly ConcurrentQueue<CapturedRoutedMessage> _messages = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryMessageRouterSpy"/> class.
    /// </summary>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    /// <param name="leakSpy">Optional sensitive data leak inspector.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    /// <param name="ossMessageSpy">Optional OSS message router sandbox spy to mirror captured messages into.</param>
    public InMemoryMessageRouterSpy(
        SecurityProbeCaptureContext? captureContext = null,
        SensitiveLeakLogSpy? leakSpy = null,
        IMLog<InMemoryMessageRouterSpy>? logger = null,
        SandboxMessageRouterSpy? ossMessageSpy = null)
    {
        _captureContext = captureContext;
        _leakSpy = leakSpy;
        _logger = logger;
        _ossMessageSpy = ossMessageSpy;
    }

    /// <summary>Gets all messages captured across <see cref="IMessageRouter{TMessage}"/> and outbox sinks.</summary>
    public IReadOnlyCollection<CapturedRoutedMessage> PublishedMessages => _messages;

    /// <summary>
    /// Clears all captured messages.
    /// </summary>
    public void Reset()
    {
        while (_messages.TryDequeue(out _))
        {
        }
    }

    /// <summary>
    /// Records a message published or routed during request execution.
    /// </summary>
    /// <typeparam name="TMessage">The message CLR type.</typeparam>
    /// <param name="message">The message instance.</param>
    /// <param name="tenantId">Optional tenant identifier.</param>
    /// <param name="correlationId">Optional correlation identifier.</param>
    public void RecordMessage<TMessage>(
        TMessage message,
        string? tenantId = null,
        string? correlationId = null)
        where TMessage : class
    {
        MGuard.NotNull(message);

        string messageType = message.GetType().FullName ?? typeof(TMessage).Name;
        string payloadJson = SerializeSafe(message, messageType);
        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;

        CapturedRoutedMessage record = new(
            MessageType: messageType,
            PayloadJson: payloadJson,
            TenantId: tenantId,
            CorrelationId: correlationId,
            EndpointId: scope?.Endpoint.EndpointId,
            ObservedAtUtc: DateTimeOffset.UtcNow);

        _messages.Enqueue(record);
        _ossMessageSpy?.Record(new SandboxRoutedMessageRecord(
            messageType,
            message,
            tenantId,
            correlationId ?? string.Empty,
            record.ObservedAtUtc));
        scope?.RecordPublishedMessage($"{messageType} (tenant={tenantId ?? "n/a"})");
        _leakSpy?.InspectSinkPayload(payloadJson, "IMessageRouter", messageType);
    }

    private string SerializeSafe(object message, string messageType)
    {
        try
        {
            return JsonSerializer.Serialize(message);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[InMemoryMessageRouterSpy] Fallback ToString serialization for message {MessageType}: {Error}",
                messageType,
                ex.Message);
            return message.ToString() ?? messageType;
        }
    }
}

/// <summary>
/// Open-generic <see cref="IMessageRouter{TMessage}"/> spy forwarding routed messages to <see cref="InMemoryMessageRouterSpy"/>.
/// </summary>
/// <typeparam name="TMessage">The routed message type.</typeparam>
public sealed class InMemoryMessageRouterSpy<TMessage>(InMemoryMessageRouterSpy rootSpy) : IMessageRouter<TMessage>
    where TMessage : class
{
    private readonly InMemoryMessageRouterSpy _rootSpy = MGuard.NotNull(rootSpy);

    /// <inheritdoc />
    public int Order => int.MinValue;

    /// <inheritdoc />
    public string Code => "muonroi.security.message-spy";

    /// <inheritdoc />
    public Task<IRoutingDecision> RouteAsync(
        TMessage message,
        IRoutingContext context,
        CancellationToken ct = default)
    {
        MGuard.NotNull(message);
        _rootSpy.RecordMessage(message, context?.TenantId, context?.CorrelationId);
        return Task.FromResult(RoutingDecision.PassThrough);
    }
}

/// <summary>
/// <see cref="IEventOutboxStore"/> spy decorator that captures outbox persistence events into <see cref="InMemoryMessageRouterSpy"/>.
/// </summary>
public sealed class InMemoryEventOutboxSpy(
    InMemoryMessageRouterSpy messageSpy,
    IEventOutboxStore? innerStore = null) : IEventOutboxStore
{
    private readonly InMemoryMessageRouterSpy _messageSpy = MGuard.NotNull(messageSpy);
    private readonly IEventOutboxStore? _innerStore = innerStore;
    private readonly ConcurrentQueue<EventOutbox> _fallbackItems = new();

    /// <inheritdoc />
    public IQueryable<EventOutbox> EventOutboxes =>
        _innerStore is not null ? _innerStore.EventOutboxes : _fallbackItems.AsQueryable();

    /// <inheritdoc />
    public Task AddAsync(EventOutbox outbox, CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(outbox);
        _messageSpy.RecordMessage(outbox);

        if (_innerStore is not null)
        {
            return _innerStore.AddAsync(outbox, cancellationToken);
        }

        _fallbackItems.Enqueue(outbox);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return _innerStore is not null
            ? _innerStore.SaveChangesAsync(cancellationToken)
            : Task.FromResult(_fallbackItems.Count);
    }
}

/// <summary>
/// In-memory <see cref="IBackgroundJobScheduler"/> spy capturing enqueued, delayed, and recurring background jobs
/// to detect side-effect leaks (<c>MSEC101</c>/<c>MSEC102</c>) and sensitive argument leaks (<c>MSEC107</c>).
/// </summary>
public sealed class InMemoryBackgroundJobSpy : IBackgroundJobScheduler
{
    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly SensitiveLeakLogSpy? _leakSpy;
    private readonly IMLog<InMemoryBackgroundJobSpy>? _logger;
    private readonly SandboxBackgroundJobSpy? _ossJobSpy;
    private readonly ConcurrentQueue<CapturedBackgroundJob> _jobs = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryBackgroundJobSpy"/> class.
    /// </summary>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    /// <param name="leakSpy">Optional sensitive data leak inspector.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    /// <param name="ossJobSpy">Optional OSS background job sandbox spy to mirror scheduled jobs into.</param>
    public InMemoryBackgroundJobSpy(
        SecurityProbeCaptureContext? captureContext = null,
        SensitiveLeakLogSpy? leakSpy = null,
        IMLog<InMemoryBackgroundJobSpy>? logger = null,
        SandboxBackgroundJobSpy? ossJobSpy = null)
    {
        _captureContext = captureContext;
        _leakSpy = leakSpy;
        _logger = logger;
        _ossJobSpy = ossJobSpy;
    }

    /// <summary>Gets all background jobs captured by this spy.</summary>
    public IReadOnlyCollection<CapturedBackgroundJob> ScheduledJobs => _jobs;

    /// <summary>
    /// Clears all captured background jobs.
    /// </summary>
    public void Reset()
    {
        while (_jobs.TryDequeue(out _))
        {
        }
    }

    /// <inheritdoc />
    public string Enqueue<T>(Expression<Func<T, Task>> methodCall)
    {
        MGuard.NotNull(methodCall);
        _ = _ossJobSpy?.Enqueue(methodCall);
        return CaptureJob(typeof(T), methodCall, $"enqueue:{Guid.NewGuid():N}");
    }

    /// <inheritdoc />
    public string Schedule<T>(Expression<Func<T, Task>> methodCall, DateTimeOffset enqueueAt)
    {
        MGuard.NotNull(methodCall);
        _ = _ossJobSpy?.Schedule(methodCall, enqueueAt);
        return CaptureJob(typeof(T), methodCall, $"schedule:{enqueueAt:O}:{Guid.NewGuid():N}");
    }

    /// <inheritdoc />
    public void AddOrUpdateRecurring<T>(string recurringJobId, Expression<Func<T, Task>> methodCall, string cronExpression)
    {
        MGuard.NotEmpty(recurringJobId);
        MGuard.NotNull(methodCall);
        if (!string.IsNullOrWhiteSpace(cronExpression))
        {
            _ossJobSpy?.AddOrUpdateRecurring(recurringJobId, methodCall, cronExpression);
        }

        _ = CaptureJob(typeof(T), methodCall, $"recurring:{recurringJobId}:{cronExpression}");
    }

    /// <inheritdoc />
    public void RemoveRecurring(string recurringJobId)
    {
        MGuard.NotEmpty(recurringJobId);
        _ossJobSpy?.RemoveRecurring(recurringJobId);
    }

    private string CaptureJob<T>(Type jobType, Expression<Func<T, Task>> methodCall, string jobId)
    {
        string typeName = jobType.FullName ?? jobType.Name;
        string summary = methodCall.ToString();
        string extractedArgs = ExtractCallArgumentsText(methodCall.Body);
        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;

        CapturedBackgroundJob job = new(
            JobId: jobId,
            JobTypeName: typeName,
            ExpressionSummary: summary,
            ExtractedArgumentsText: extractedArgs,
            EndpointId: scope?.Endpoint.EndpointId,
            ObservedAtUtc: DateTimeOffset.UtcNow);

        _jobs.Enqueue(job);
        scope?.RecordScheduledJob($"{typeName}: {summary}");
        _leakSpy?.InspectSinkPayload($"{summary} | {extractedArgs}", "IBackgroundJobScheduler", typeName);
        return jobId;
    }

    private string ExtractCallArgumentsText(Expression body)
    {
        if (body is not MethodCallExpression methodCall || methodCall.Arguments.Count == 0)
        {
            return string.Empty;
        }

        List<string> values = [];
        foreach (Expression arg in methodCall.Arguments)
        {
            if (arg is ConstantExpression constExpr && constExpr.Value is not null)
            {
                values.Add(constExpr.Value.ToString() ?? string.Empty);
                continue;
            }

            try
            {
                Delegate compiled = Expression.Lambda(arg).Compile();
                object? evaluated = compiled.DynamicInvoke();
                if (evaluated is not null)
                {
                    values.Add(JsonSerializer.Serialize(evaluated));
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[InMemoryBackgroundJobSpy] Unable to evaluate job expression argument '{Arg}': {Error}",
                    arg.ToString(),
                    ex.Message);
                values.Add(arg.ToString());
            }
        }

        return string.Join("; ", values);
    }
}

/// <summary>
/// Result produced by <see cref="CausalChainLayerOracle"/> when evaluating whether an unauthorized or forbidden probe
/// stopped cleanly at the Authentication/Authorization boundary without leaking side effects.
/// </summary>
/// <param name="StatusCode">Observed HTTP status code.</param>
/// <param name="StoppedCleanly">True when the request returned 401/403 (or non-2xx) with zero DB writes, zero messages, and zero background jobs.</param>
/// <param name="Accepted2xx">True when the server erroneously returned a 2xx success code.</param>
/// <param name="HasSideEffectLeak">True when DB writes, messages, or background jobs fired despite an unauthorized/insufficient-privilege persona.</param>
/// <param name="CausalChainLayer">Decoded <see cref="MExceptionLayer"/> from <c>muonroi-causal-chain</c> response header, if present.</param>
/// <param name="CausalErrorCode">Decoded origin error code from <c>muonroi-causal-chain</c> response header, if present.</param>
/// <param name="DiagnosticEvidence">Formatted evidence string suitable for <see cref="MSecurityFinding.Evidence"/>.</param>
public sealed record LayerOracleVerdict(
    HttpStatusCode StatusCode,
    bool StoppedCleanly,
    bool Accepted2xx,
    bool HasSideEffectLeak,
    MExceptionLayer? CausalChainLayer,
    string? CausalErrorCode,
    string DiagnosticEvidence);

/// <summary>
/// Inspects the <c>muonroi-causal-chain</c> HTTP response header together with <see cref="SecurityProbeCaptureScope"/>
/// SQL write, message bus, and background job spies to prove whether unauthorized probes halted cleanly before business side effects.
/// </summary>
public sealed class CausalChainLayerOracle
{
    private const string CausalChainHeaderName = "muonroi-causal-chain";

    /// <summary>
    /// Evaluates an <see cref="HttpResponseMessage"/> and its captured <see cref="SecurityProbeCaptureScope"/>.
    /// </summary>
    /// <param name="response">The HTTP response returned by the server under test.</param>
    /// <param name="scope">The captured probe telemetry scope.</param>
    /// <returns>The computed <see cref="LayerOracleVerdict"/>.</returns>
    public LayerOracleVerdict Evaluate(HttpResponseMessage response, SecurityProbeCaptureScope scope)
    {
        MGuard.NotNull(response);
        MGuard.NotNull(scope);

        int code = (int)response.StatusCode;
        scope.RecordResponseStatusCode(code);
        bool is2xx = code is >= 200 and < 300;
        bool hasSideEffectLeak = scope.HasSideEffects;

        MExceptionLayer? originLayer = null;
        string? originErrorCode = null;

        if (response.Headers.TryGetValues(CausalChainHeaderName, out IEnumerable<string>? headerValues))
        {
            string? rawChain = headerValues.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(rawChain))
            {
                MCausalChain? chain = MCausalChain.TryDeserialize(rawChain);
                if (chain is not null)
                {
                    originLayer = chain.OriginLayer;
                    originErrorCode = chain.OriginErrorCode;
                }
            }
        }

        bool stoppedCleanly = !is2xx && !hasSideEffectLeak;

        StringBuilder evidence = new();
        evidence.Append($"Persona={scope.Persona}, HTTP={code} ({response.StatusCode})");
        if (originLayer.HasValue)
        {
            evidence.Append($", CausalLayer={originLayer.Value}, CausalError={originErrorCode}");
        }

        // Gate item 5: DbWrites counts substantive mutations only; passive journaling
        // (write-only sink or table outside registered DbContext models) is reported separately
        // along with its explicit PassiveReason for auditability.
        IReadOnlyCollection<string> substantiveWrites = scope.ExecutedWriteSqlCommands;
        IReadOnlyList<PassiveWriteClassificationRecord> passiveWrites = scope.PassiveWriteClassifications;
        evidence.Append($", DbReads={scope.ExecutedSqlCommands.Count - substantiveWrites.Count - passiveWrites.Count}");
        evidence.Append($", DbWrites={substantiveWrites.Count}");
        if (passiveWrites.Count > 0)
        {
            evidence.Append($", PassiveDbWrites={passiveWrites.Count}");
            string passiveReasons = string.Join(
                "|",
                passiveWrites.Select(static p => p.Reason.ToString()).Distinct(StringComparer.Ordinal));
            evidence.Append($", PassiveReason={passiveReasons}");
        }
        evidence.Append($", MessagesPublished={scope.PublishedMessages.Count}");
        evidence.Append($", JobsScheduled={scope.ScheduledJobs.Count}");

        if (scope.PublishedMessages.Count > 0)
        {
            evidence.Append($", LeakedMessages=[{string.Join(", ", scope.PublishedMessages)}]");
        }

        if (scope.ScheduledJobs.Count > 0)
        {
            evidence.Append($", LeakedJobs=[{string.Join(", ", scope.ScheduledJobs)}]");
        }

        if (substantiveWrites.Count > 0)
        {
            evidence.Append($", LeakedSqlWrites=[{string.Join(" | ", substantiveWrites)}]");
        }

        return new LayerOracleVerdict(
            StatusCode: response.StatusCode,
            StoppedCleanly: stoppedCleanly,
            Accepted2xx: is2xx,
            HasSideEffectLeak: hasSideEffectLeak,
            CausalChainLayer: originLayer,
            CausalErrorCode: originErrorCode,
            DiagnosticEvidence: evidence.ToString());
    }
}
