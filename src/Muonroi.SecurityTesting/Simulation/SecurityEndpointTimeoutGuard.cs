using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Per-audit registry of endpoints that exceeded <c>PerRequestTimeout</c> or triggered an <c>OutboundEscaped</c>
/// connection.
/// <para>
/// Timeout counts accumulate monotonically across the entire audit and are <strong>never cleared</strong> by
/// intermediate successful responses. Once an endpoint reaches <see cref="MaxTimeoutsBeforeSkip"/> total timeouts
/// (default <c>2</c>, allowing one cold-start retry), or immediately on its first <c>OutboundEscaped</c> event,
/// it is permanently skipped across all remaining rules, packs, probes, and deep-simulation modules while preserving
/// any earlier findings and verdicts.
/// </para>
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class SecurityEndpointTimeoutRegistry
{
    private readonly ConcurrentDictionary<string, int> _timeoutCountsByEndpoint =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, byte> _completedAnyProbeByEndpoint =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, SecurityOracleVerificationRecord> _latestTimeoutByEndpoint =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, SecurityOracleVerificationRecord> _skippedByEndpoint =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _sync = new();
    private readonly List<SecurityOracleVerificationRecord> _skippedOrder = [];
    private readonly ConcurrentDictionary<string, SecurityOracleVerificationRecord> _dependencyBlockedByEndpoint =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityEndpointTimeoutRegistry"/> class.
    /// </summary>
    /// <param name="maxTimeoutsBeforeSkip">
    /// Total number of per-request timeouts on an endpoint before it is permanently skipped across all remaining
    /// passes. Values below <c>1</c> are clamped to <c>1</c>. Defaults to <c>2</c>.
    /// </param>
    public SecurityEndpointTimeoutRegistry(int maxTimeoutsBeforeSkip = SecurityEndpointTimeoutGuard.DefaultMaxTimeoutsPerEndpoint)
    {
        MaxTimeoutsBeforeSkip = Math.Max(1, maxTimeoutsBeforeSkip);
    }

    /// <summary>
    /// Gets the maximum total timeouts tolerated on a single endpoint before permanent skip.
    /// </summary>
    public int MaxTimeoutsBeforeSkip { get; }

    /// <summary>
    /// Gets all <c>NotEvaluated</c> (<c>RequestTimedOut</c> / <c>OutboundEscaped</c>) oracle verification records
    /// emitted for skipped endpoints, plus any single-timeout endpoint that never completed any probe.
    /// </summary>
    public IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications
    {
        get
        {
            List<SecurityOracleVerificationRecord> result;
            lock (_sync)
            {
                result = [.. _skippedOrder];
            }

            foreach (KeyValuePair<string, SecurityOracleVerificationRecord> kv in _latestTimeoutByEndpoint)
            {
                if (!_skippedByEndpoint.ContainsKey(kv.Key) && !_completedAnyProbeByEndpoint.ContainsKey(kv.Key))
                {
                    result.Add(kv.Value);
                }
            }

            foreach (SecurityOracleVerificationRecord depBlocked in _dependencyBlockedByEndpoint.Values)
            {
                result.Add(depBlocked);
            }

            return result;
        }
    }

    /// <summary>
    /// Gets the distinct endpoint identifiers currently marked as permanently skipped (timed out or outbound escaped).
    /// </summary>
    public IReadOnlyCollection<string> TimedOutEndpointIds => [.. _skippedByEndpoint.Keys];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="endpointId"/> has been permanently skipped
    /// (either by reaching <see cref="MaxTimeoutsBeforeSkip"/> total timeouts or by triggering an outbound escape).
    /// </summary>
    /// <param name="endpointId">Endpoint identifier (<c>METHOD /route</c>).</param>
    public bool IsTimedOut(string? endpointId)
        => !string.IsNullOrWhiteSpace(endpointId) && _skippedByEndpoint.ContainsKey(endpointId.Trim());

    /// <summary>
    /// Returns the cumulative timeout count observed for <paramref name="endpointId"/> across this audit.
    /// </summary>
    public int GetTimeoutCount(string? endpointId)
        => !string.IsNullOrWhiteSpace(endpointId) && _timeoutCountsByEndpoint.TryGetValue(endpointId.Trim(), out int count)
            ? count
            : 0;

    /// <summary>
    /// Records that at least one probe completed without timing out on <paramref name="endpointId"/>.
    /// Does <strong>not</strong> clear or reset the cumulative timeout counter for <paramref name="endpointId"/>.
    /// </summary>
    public void RecordCompletedProbe(string? endpointId)
    {
        if (!string.IsNullOrWhiteSpace(endpointId))
        {
            _completedAnyProbeByEndpoint.TryAdd(endpointId.Trim(), 0);
        }
    }

    /// <summary>
    /// Increments the cumulative timeout counter for <paramref name="endpointId"/> and permanently skips it
    /// once it reaches <see cref="MaxTimeoutsBeforeSkip"/> total timeouts.
    /// </summary>
    /// <param name="endpointId">Endpoint identifier (<c>METHOD /route</c>).</param>
    /// <param name="ruleId">Rule identifier that observed the timeout.</param>
    /// <param name="persona">Persona name active during the timed-out probe.</param>
    /// <param name="timeout">Configured per-request timeout that elapsed.</param>
    /// <param name="requestUri">Sanitized request URI attempted.</param>
    /// <returns><see langword="true"/> when this timeout caused <paramref name="endpointId"/> to transition into permanently skipped state.</returns>
    public bool TryMarkTimedOut(
        string endpointId,
        string ruleId,
        string persona,
        TimeSpan timeout,
        string? requestUri = null)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return false;
        }

        string normalizedEndpointId = endpointId.Trim();
        string effectiveRule = string.IsNullOrWhiteSpace(ruleId) ? "MSEC000" : ruleId.Trim();
        string effectivePersona = string.IsNullOrWhiteSpace(persona) ? "Unknown" : persona.Trim();

        int timeoutCount = _timeoutCountsByEndpoint.AddOrUpdate(normalizedEndpointId, 1, static (_, existing) => existing + 1);
        bool nowSkipped = timeoutCount >= MaxTimeoutsBeforeSkip;

        SecurityOracleVerificationRecord record = new(
            RuleId: effectiveRule,
            Persona: effectivePersona,
            EndpointId: normalizedEndpointId,
            Outcome: "NotEvaluated",
            StatusCode: StatusCodes.Status408RequestTimeout,
            Reason: SecurityEndpointTimeoutGuard.RequestTimedOutReason,
            Details: $"Timeouts={timeoutCount}/{MaxTimeoutsBeforeSkip}; PerRequestTimeout={timeout.TotalMilliseconds:F0}ms; RequestUri={requestUri ?? "N/A"}; EndpointSkippedInSubsequentPasses={(nowSkipped ? "True" : "False")}");

        _latestTimeoutByEndpoint[normalizedEndpointId] = record;

        if (!nowSkipped)
        {
            return false;
        }

        if (!_skippedByEndpoint.TryAdd(normalizedEndpointId, record))
        {
            return false;
        }

        lock (_sync)
        {
            _skippedOrder.Add(record);
        }

        return true;
    }

    /// <summary>
    /// Immediately marks <paramref name="endpointId"/> as permanently skipped across all subsequent passes because
    /// it triggered an outbound network connection that escaped the proxy guard.
    /// </summary>
    public bool TryMarkOutboundEscaped(
        string endpointId,
        string address,
        string transport,
        string? persona = null)
    {
        if (string.IsNullOrWhiteSpace(endpointId)
            || string.Equals(endpointId.Trim(), "background", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string normalizedEndpointId = endpointId.Trim();
        string effectivePersona = string.IsNullOrWhiteSpace(persona) ? "Unknown" : persona.Trim();

        SecurityOracleVerificationRecord record = new(
            RuleId: "MSEC000",
            Persona: effectivePersona,
            EndpointId: normalizedEndpointId,
            Outcome: "NotEvaluated",
            StatusCode: 0,
            Reason: SecurityEndpointTimeoutGuard.OutboundEscapedReason,
            Details: $"Address={address}; Transport={transport}; EndpointSkippedInSubsequentPasses=True");

        if (!_skippedByEndpoint.TryAdd(normalizedEndpointId, record))
        {
            return false;
        }

        lock (_sync)
        {
            _skippedOrder.Add(record);
        }

        return true;
    }

    /// <summary>
    /// Records a <c>NotEvaluated</c> (<c>DependencyBlockedByScan</c>) oracle entry when an endpoint returned
    /// HTTP 5xx on a request whose trace/correlation ID matched a recorded blocked or escaped outbound call.
    /// Does not skip the endpoint globally (other inputs/branches may not hit the blocked external call).
    /// </summary>
    public bool TryRecordDependencyBlockedByScan(
        string endpointId,
        string ruleId,
        string persona,
        int statusCode,
        string? details = null)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return false;
        }

        string normalized = endpointId.Trim();
        string effectiveRule = string.IsNullOrWhiteSpace(ruleId) ? MSecurityRuleIds.MSEC307 : ruleId.Trim();
        string key = $"{effectiveRule}|{normalized}";
        SecurityOracleVerificationRecord record = new(
            RuleId: effectiveRule,
            Persona: string.IsNullOrWhiteSpace(persona) ? "Unknown" : persona.Trim(),
            EndpointId: normalized,
            Outcome: "NotEvaluated",
            StatusCode: statusCode,
            Reason: RuntimeFailureClassifier.DependencyBlockedByScanReason,
            Details: details ?? "MatchedRecordedBlockedOrEscapedOutboundCall=True");

        return _dependencyBlockedByEndpoint.TryAdd(key, record);
    }
}

/// <summary>
/// Shared helper enforcing <c>PerRequestTimeout</c> on probe HTTP requests, propagating endpoint/persona headers
/// for outbound escape attribution, and short-circuiting any endpoint already skipped in
/// <see cref="SecurityEndpointTimeoutRegistry"/>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static class SecurityEndpointTimeoutGuard
{
    /// <summary>
    /// Canonical oracle reason code emitted when a probe request exceeds <c>PerRequestTimeout</c>.
    /// </summary>
    public const string RequestTimedOutReason = "RequestTimedOut";

    /// <summary>
    /// Canonical oracle reason code emitted when an endpoint triggers an outbound connection escaping the proxy guard.
    /// </summary>
    public const string OutboundEscapedReason = "OutboundEscaped";

    /// <summary>
    /// Default per-request HTTP timeout applied when no explicit timeout is configured.
    /// </summary>
    public static readonly TimeSpan DefaultPerRequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Default cumulative timeout threshold per endpoint before permanent skip across subsequent passes.
    /// </summary>
    public const int DefaultMaxTimeoutsPerEndpoint = 2;

    /// <summary>
    /// Retrieves or lazily creates the shared <see cref="SecurityEndpointTimeoutRegistry"/> stored on
    /// <paramref name="hostContext"/>.
    /// </summary>
    public static SecurityEndpointTimeoutRegistry GetOrCreateRegistry(ISecurityTestHostContext hostContext)
    {
        ArgumentNullException.ThrowIfNull(hostContext);

        int configuredMaxTimeouts = ResolveMaxTimeoutsPerEndpoint(hostContext);
        if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.TimedOutEndpointRegistry, out object? raw)
            && raw is SecurityEndpointTimeoutRegistry existing
            && existing.MaxTimeoutsBeforeSkip == configuredMaxTimeouts)
        {
            return existing;
        }

        SecurityEndpointTimeoutRegistry created = new(configuredMaxTimeouts);
        hostContext.Properties[SimulationPropertyKeys.TimedOutEndpointRegistry] = created;
        return created;
    }

    /// <summary>
    /// Returns the existing <see cref="SecurityEndpointTimeoutRegistry"/> on <paramref name="hostContext"/>, if any.
    /// </summary>
    public static SecurityEndpointTimeoutRegistry? TryGetRegistry(ISecurityTestHostContext? hostContext)
    {
        if (hostContext is null)
        {
            return null;
        }

        return hostContext.Properties.TryGetValue(SimulationPropertyKeys.TimedOutEndpointRegistry, out object? raw)
            && raw is SecurityEndpointTimeoutRegistry existing
                ? existing
                : null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="endpointId"/> has been permanently skipped
    /// (timed out at threshold or outbound escaped) in this audit run.
    /// </summary>
    public static bool IsTimedOut(ISecurityTestHostContext? hostContext, string? endpointId)
        => TryGetRegistry(hostContext)?.IsTimedOut(endpointId) == true;

    /// <summary>
    /// Resolves the configured maximum total timeouts per endpoint from <paramref name="hostContext"/>.
    /// </summary>
    public static int ResolveMaxTimeoutsPerEndpoint(ISecurityTestHostContext? hostContext)
    {
        if (hostContext is not null
            && hostContext.Properties.TryGetValue(SimulationPropertyKeys.MaxTimeoutsPerEndpoint, out object? raw)
            && raw is int configured
            && configured >= 1)
        {
            return configured;
        }

        return DefaultMaxTimeoutsPerEndpoint;
    }

    /// <summary>
    /// Resolves the active per-request HTTP timeout from <paramref name="explicitOverride"/>, then
    /// <see cref="SimulationPropertyKeys.PerRequestTimeout"/> on <paramref name="hostContext"/>, falling back
    /// to <see cref="DefaultPerRequestTimeout"/>.
    /// </summary>
    public static TimeSpan ResolveEffectiveTimeout(
        ISecurityTestHostContext? hostContext,
        TimeSpan? explicitOverride = null)
    {
        if (explicitOverride.HasValue)
        {
            return explicitOverride.Value;
        }

        if (hostContext is not null
            && hostContext.Properties.TryGetValue(SimulationPropertyKeys.PerRequestTimeout, out object? raw)
            && raw is TimeSpan configured)
        {
            return configured;
        }

        return DefaultPerRequestTimeout;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="timeout"/> represents a finite positive bound.
    /// </summary>
    public static bool IsTimeoutEnabled(TimeSpan timeout)
        => timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan;

    private static readonly ConditionalWeakTable<HttpResponseMessage, StrongBox<bool>> s_dependencyBlockedResponses = new();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="response"/> was a 5xx response correlated by
    /// <c>TraceId</c> or <c>CorrelationId</c> to a recorded blocked or escaped outbound call.
    /// </summary>
    public static bool WasDependencyBlockedByScan(HttpResponseMessage? response)
        => response is not null
           && s_dependencyBlockedResponses.TryGetValue(response, out StrongBox<bool>? flag)
           && flag.Value;

    /// <summary>
    /// Sends <paramref name="request"/> through <paramref name="client"/> bounded by the resolved
    /// <c>PerRequestTimeout</c>. Automatically propagates correlation/W3C trace headers so outbound blocks and
    /// escapes correlate cleanly, runs statement-driven persona restoration immediately after mutating requests,
    /// and tags 5xx responses caused by recorded blocked/escaped outbound calls as <c>DependencyBlockedByScan</c>.
    /// </summary>
    public static async Task<(HttpResponseMessage? Response, bool TimedOut)> SendAsync(
        HttpClient client,
        HttpRequestMessage request,
        ISecurityTestHostContext? hostContext,
        string? endpointId,
        string ruleId,
        string persona,
        TimeSpan? timeoutOverride = null,
        CancellationToken outerCancellationToken = default,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);

        if (IsTimedOut(hostContext, endpointId))
        {
            return (null, true);
        }

        string correlationId = EnsureCorrelationIdHeader(request);
        (Activity? ownedActivity, string traceId) = EnsureW3CTraceActivity(request);

        if (!string.IsNullOrWhiteSpace(endpointId)
            && !request.Headers.Contains(SecurityProbeCorrelationContext.ProbeEndpointHeaderName))
        {
            request.Headers.TryAddWithoutValidation(
                SecurityProbeCorrelationContext.ProbeEndpointHeaderName,
                endpointId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(persona)
            && !request.Headers.Contains(SecurityProbeCorrelationContext.ProbePersonaHeaderName))
        {
            request.Headers.TryAddWithoutValidation(
                SecurityProbeCorrelationContext.ProbePersonaHeaderName,
                persona.Trim());
        }

        SecurityPersonaProtectionGuard? personaGuard = SecurityPersonaProtectionGuard.TryGet(hostContext);
        bool isMutatingRequest = IsMutatingHttpMethod(request.Method);

        using (ownedActivity)
        using (SecurityProbeCorrelationContext.BeginScope(
            correlationId: correlationId,
            traceId: traceId,
            endpointId: endpointId,
            persona: persona))
        using (SecurityPersonaProtectionGuard.MutatingRequestCapture? personaCapture = isMutatingRequest && personaGuard is not null
            ? personaGuard.BeginMutatingRequestCapture()
            : null)
        {
            TimeSpan timeout = ResolveEffectiveTimeout(hostContext, timeoutOverride);
            if (!IsTimeoutEnabled(timeout))
            {
                HttpResponseMessage unboundedResponse = await client
                    .SendAsync(request, outerCancellationToken)
                    .ConfigureAwait(false);
                TryGetRegistry(hostContext)?.RecordCompletedProbe(endpointId);

                if (personaGuard is not null && personaCapture is not null)
                {
                    _ = await personaGuard
                        .RestoreIfMutatedAsync(hostContext, personaCapture, logger, outerCancellationToken)
                        .ConfigureAwait(false);
                }

                CheckAndTagDependencyBlockedByScan(hostContext, unboundedResponse, endpointId, ruleId, persona, traceId, correlationId);
                return (unboundedResponse, false);
            }

            CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerCancellationToken);
            linkedCts.CancelAfter(timeout);

            Task<HttpResponseMessage> sendTask = client.SendAsync(request, linkedCts.Token);
            Task timeoutTask = Task.Delay(timeout, outerCancellationToken);
            Task completed = await Task.WhenAny(sendTask, timeoutTask).ConfigureAwait(false);

            if (ReferenceEquals(completed, sendTask))
            {
                try
                {
                    HttpResponseMessage response = await sendTask.ConfigureAwait(false);
                    TryGetRegistry(hostContext)?.RecordCompletedProbe(endpointId);

                    if (personaGuard is not null && personaCapture is not null)
                    {
                        _ = await personaGuard
                            .RestoreIfMutatedAsync(hostContext, personaCapture, logger, outerCancellationToken)
                            .ConfigureAwait(false);
                    }

                    CheckAndTagDependencyBlockedByScan(hostContext, response, endpointId, ruleId, persona, traceId, correlationId);
                    return (response, false);
                }
                catch (OperationCanceledException ex) when (!outerCancellationToken.IsCancellationRequested)
                {
                    if (personaGuard is not null && personaCapture is not null)
                    {
                        _ = await personaGuard
                            .RestoreIfMutatedAsync(hostContext, personaCapture, logger, outerCancellationToken)
                            .ConfigureAwait(false);
                    }

                    RecordTimeoutAndLog(hostContext, endpointId, ruleId, persona, timeout, request.RequestUri?.ToString(), logger, ex);
                    return (null, true);
                }
                finally
                {
                    linkedCts.Dispose();
                }
            }

            outerCancellationToken.ThrowIfCancellationRequested();

            // Timeout elapsed while the in-process handler is still running (for example an endpoint that
            // ignores HttpContext.RequestAborted). Signal cancellation, observe the abandoned task in the
            // background so no unobserved exception leaks, and return immediately without awaiting the app.
            try
            {
                linkedCts.Cancel();
            }
            catch (ObjectDisposedException ex)
            {
                (logger ?? NullLogger.Instance).LogDebug(
                    ex,
                    "[SecurityEndpointTimeoutGuard] Timeout cancellation token source already disposed on '{EndpointId}'.",
                    endpointId ?? "unknown");
            }

            ObserveAbandonedSendTask(sendTask, linkedCts, endpointId, logger);
            RecordTimeoutAndLog(hostContext, endpointId, ruleId, persona, timeout, request.RequestUri?.ToString(), logger, cause: null);
            return (null, true);
        }
    }

    private static bool IsMutatingHttpMethod(HttpMethod method)
        => method == HttpMethod.Post
           || method == HttpMethod.Put
           || method == HttpMethod.Patch
           || method == HttpMethod.Delete;

    private static string EnsureCorrelationIdHeader(HttpRequestMessage request)
    {
        if (request.Headers.TryGetValues(SecurityProbeCorrelationContext.CorrelationHeaderName, out IEnumerable<string>? existingValues)
            && existingValues is not null)
        {
            string? existing = existingValues.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v))?.Trim();
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return existing;
            }
        }

        string? ambient = SecurityProbeCorrelationContext.CurrentProbeCorrelationId;
        string correlationId = !string.IsNullOrWhiteSpace(ambient)
            ? ambient.Trim()
            : $"msec-{Guid.NewGuid():N}"[..13];

        request.Headers.TryAddWithoutValidation(SecurityProbeCorrelationContext.CorrelationHeaderName, correlationId);
        return correlationId;
    }

    private static (Activity? OwnedActivity, string TraceId) EnsureW3CTraceActivity(HttpRequestMessage request)
    {
        Activity? current = Activity.Current;
        Activity? owned = null;
        string traceId;

        if (current is not null && current.TraceId != default)
        {
            traceId = current.TraceId.ToString();
            if (!request.Headers.Contains("traceparent") && !string.IsNullOrWhiteSpace(current.Id))
            {
                request.Headers.TryAddWithoutValidation("traceparent", current.Id);
            }
        }
        else
        {
            owned = new Activity("Muonroi.SecurityProbe")
                .SetIdFormat(ActivityIdFormat.W3C)
                .Start();
            traceId = owned.TraceId.ToString();
            if (!request.Headers.Contains("traceparent") && !string.IsNullOrWhiteSpace(owned.Id))
            {
                request.Headers.TryAddWithoutValidation("traceparent", owned.Id);
            }
        }

        return (owned, traceId);
    }

    private static void CheckAndTagDependencyBlockedByScan(
        ISecurityTestHostContext? hostContext,
        HttpResponseMessage response,
        string? endpointId,
        string ruleId,
        string persona,
        string traceId,
        string correlationId)
    {
        int statusCode = (int)response.StatusCode;
        if (statusCode < 500 || hostContext is null)
        {
            return;
        }

        if (RuntimeFailureClassifier.HasBlockedOrEscapedOutboundForProbe(
            hostContext,
            probeCorrelationId: correlationId,
            probeTraceId: traceId))
        {
            s_dependencyBlockedResponses.AddOrUpdate(response, new StrongBox<bool>(true));
            if (!string.IsNullOrWhiteSpace(endpointId))
            {
                _ = GetOrCreateRegistry(hostContext).TryRecordDependencyBlockedByScan(
                    endpointId,
                    ruleId,
                    persona,
                    statusCode,
                    $"TraceId={traceId}; CorrelationId={correlationId}");
            }
        }
    }

    private static void ObserveAbandonedSendTask(
        Task<HttpResponseMessage> sendTask,
        CancellationTokenSource linkedCts,
        string? endpointId,
        ILogger? logger)
    {
        _ = sendTask.ContinueWith(
            static (completedTask, state) =>
            {
                if (state is not ValueTuple<CancellationTokenSource, string?, ILogger?> ctx)
                {
                    return;
                }

                (CancellationTokenSource cts, string? epId, ILogger? log) = ctx;
                ILogger effectiveLogger = log ?? NullLogger.Instance;
                try
                {
                    if (completedTask.IsFaulted)
                    {
                        effectiveLogger.LogDebug(
                            completedTask.Exception,
                            "[SecurityEndpointTimeoutGuard] Abandoned timed-out request on '{EndpointId}' faulted after timeout: {Message}",
                            epId ?? "unknown",
                            completedTask.Exception?.GetBaseException().Message);
                    }
                    else if (completedTask.IsCanceled)
                    {
                        effectiveLogger.LogDebug(
                            "[SecurityEndpointTimeoutGuard] Abandoned timed-out request on '{EndpointId}' canceled after timeout.",
                            epId ?? "unknown");
                    }
                    else if (completedTask.IsCompletedSuccessfully)
                    {
                        try
                        {
                            int lateStatus = (int)completedTask.Result.StatusCode;
                            completedTask.Result.Dispose();
                            effectiveLogger.LogDebug(
                                "[SecurityEndpointTimeoutGuard] Abandoned timed-out request on '{EndpointId}' finished late with HTTP {StatusCode} and was disposed.",
                                epId ?? "unknown",
                                lateStatus);
                        }
                        catch (Exception disposeEx)
                        {
                            effectiveLogger.LogDebug(
                                disposeEx,
                                "[SecurityEndpointTimeoutGuard] Error disposing late response for abandoned request on '{EndpointId}': {Message}",
                                epId ?? "unknown",
                                disposeEx.Message);
                        }
                    }
                }
                finally
                {
                    try
                    {
                        cts.Dispose();
                    }
                    catch (ObjectDisposedException ex)
                    {
                        effectiveLogger.LogDebug(
                            ex,
                            "[SecurityEndpointTimeoutGuard] Timeout CTS already disposed after abandoned request on '{EndpointId}'.",
                            epId ?? "unknown");
                    }
                }
            },
            (linkedCts, endpointId, logger),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void RecordTimeoutAndLog(
        ISecurityTestHostContext? hostContext,
        string? endpointId,
        string ruleId,
        string persona,
        TimeSpan timeout,
        string? requestUri,
        ILogger? logger,
        Exception? cause)
    {
        if (hostContext is null || string.IsNullOrWhiteSpace(endpointId))
        {
            return;
        }

        SecurityEndpointTimeoutRegistry registry = GetOrCreateRegistry(hostContext);
        bool nowSkipped = registry.TryMarkTimedOut(
            endpointId,
            ruleId,
            persona,
            timeout,
            requestUri);
        int totalTimeouts = registry.GetTimeoutCount(endpointId);

        if (nowSkipped)
        {
            (logger ?? NullLogger.Instance).LogWarning(
                cause,
                "[SecurityEndpointTimeoutGuard] Probe timed out ({Count}/{Max}) after {TimeoutMs}ms on '{EndpointId}' (Rule={RuleId}, Persona={Persona}); recorded NotEvaluated ({Reason}) and skipping endpoint in all subsequent passes.",
                totalTimeouts,
                registry.MaxTimeoutsBeforeSkip,
                timeout.TotalMilliseconds,
                endpointId,
                ruleId,
                persona,
                RequestTimedOutReason);
        }
        else if (totalTimeouts < registry.MaxTimeoutsBeforeSkip)
        {
            (logger ?? NullLogger.Instance).LogWarning(
                cause,
                "[SecurityEndpointTimeoutGuard] Probe timed out ({Count}/{Max}) after {TimeoutMs}ms on '{EndpointId}' (Rule={RuleId}, Persona={Persona}); allowing one remaining retry before skipping endpoint.",
                totalTimeouts,
                registry.MaxTimeoutsBeforeSkip,
                timeout.TotalMilliseconds,
                endpointId,
                ruleId,
                persona);
        }
    }
}
