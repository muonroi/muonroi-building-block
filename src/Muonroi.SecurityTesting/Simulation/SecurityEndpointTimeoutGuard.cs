namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Per-audit registry of endpoints that exceeded <c>PerRequestTimeout</c>. Once an endpoint times out,
/// it is recorded once as <c>NotEvaluated</c> with reason <see cref="SecurityEndpointTimeoutGuard.RequestTimedOutReason"/>
/// and skipped across all subsequent rules, packs, and deep-simulation modules for the remainder of the scan.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public sealed class SecurityEndpointTimeoutRegistry
{
    private readonly ConcurrentDictionary<string, SecurityOracleVerificationRecord> _timedOutByEndpointId =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _sync = new();
    private readonly List<SecurityOracleVerificationRecord> _oracleVerifications = [];

    /// <summary>
    /// Gets all <c>NotEvaluated</c> (<c>RequestTimedOut</c>) oracle verification records emitted for timed-out endpoints.
    /// </summary>
    public IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications
    {
        get
        {
            lock (_sync)
            {
                return [.. _oracleVerifications];
            }
        }
    }

    /// <summary>
    /// Gets the distinct endpoint identifiers currently marked as timed out.
    /// </summary>
    public IReadOnlyCollection<string> TimedOutEndpointIds => [.. _timedOutByEndpointId.Keys];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="endpointId"/> has already timed out during this audit run.
    /// </summary>
    /// <param name="endpointId">Endpoint identifier (<c>METHOD /route</c>).</param>
    public bool IsTimedOut(string? endpointId)
        => !string.IsNullOrWhiteSpace(endpointId) && _timedOutByEndpointId.ContainsKey(endpointId.Trim());

    /// <summary>
    /// Marks <paramref name="endpointId"/> as timed out and records a single <c>NotEvaluated</c> oracle entry
    /// with reason <see cref="SecurityEndpointTimeoutGuard.RequestTimedOutReason"/>.
    /// </summary>
    /// <param name="endpointId">Endpoint identifier (<c>METHOD /route</c>).</param>
    /// <param name="ruleId">Rule identifier that observed the timeout.</param>
    /// <param name="persona">Persona name active during the timed-out probe.</param>
    /// <param name="timeout">Configured per-request timeout that elapsed.</param>
    /// <param name="requestUri">Sanitized request URI attempted.</param>
    /// <returns><see langword="true"/> when this call is the first timeout recorded for <paramref name="endpointId"/>.</returns>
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

        SecurityOracleVerificationRecord record = new(
            RuleId: effectiveRule,
            Persona: effectivePersona,
            EndpointId: normalizedEndpointId,
            Outcome: "NotEvaluated",
            StatusCode: StatusCodes.Status408RequestTimeout,
            Reason: SecurityEndpointTimeoutGuard.RequestTimedOutReason,
            Details: $"PerRequestTimeout={timeout.TotalMilliseconds:F0}ms; RequestUri={requestUri ?? "N/A"}; EndpointSkippedInSubsequentPasses=True");

        if (!_timedOutByEndpointId.TryAdd(normalizedEndpointId, record))
        {
            return false;
        }

        lock (_sync)
        {
            _oracleVerifications.Add(record);
        }

        return true;
    }
}

/// <summary>
/// Shared helper enforcing <c>PerRequestTimeout</c> on probe HTTP requests and short-circuiting any endpoint
/// already recorded in the active <see cref="SecurityEndpointTimeoutRegistry"/>.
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
    /// Default per-request HTTP timeout applied when no explicit timeout is configured.
    /// </summary>
    public static readonly TimeSpan DefaultPerRequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Retrieves or lazily creates the shared <see cref="SecurityEndpointTimeoutRegistry"/> stored on
    /// <paramref name="hostContext"/>.
    /// </summary>
    public static SecurityEndpointTimeoutRegistry GetOrCreateRegistry(ISecurityTestHostContext hostContext)
    {
        ArgumentNullException.ThrowIfNull(hostContext);

        if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.TimedOutEndpointRegistry, out object? raw)
            && raw is SecurityEndpointTimeoutRegistry existing)
        {
            return existing;
        }

        SecurityEndpointTimeoutRegistry created = new();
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
    /// Returns <see langword="true"/> when <paramref name="endpointId"/> has already timed out in this audit run.
    /// </summary>
    public static bool IsTimedOut(ISecurityTestHostContext? hostContext, string? endpointId)
        => TryGetRegistry(hostContext)?.IsTimedOut(endpointId) == true;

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

    /// <summary>
    /// Sends <paramref name="request"/> through <paramref name="client"/> bounded by the resolved
    /// <c>PerRequestTimeout</c>. If <paramref name="endpointId"/> already timed out earlier in the scan,
    /// returns immediately with <c>TimedOut = true</c> without issuing an HTTP request. On first timeout,
    /// marks <paramref name="endpointId"/> in <see cref="SecurityEndpointTimeoutRegistry"/> so it emits
    /// <c>NotEvaluated</c> (<see cref="RequestTimedOutReason"/>) and is skipped across all subsequent passes.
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

        TimeSpan timeout = ResolveEffectiveTimeout(hostContext, timeoutOverride);
        if (!IsTimeoutEnabled(timeout))
        {
            HttpResponseMessage unboundedResponse = await client
                .SendAsync(request, outerCancellationToken)
                .ConfigureAwait(false);
            return (unboundedResponse, false);
        }

        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerCancellationToken);
        linkedCts.CancelAfter(timeout);

        try
        {
            HttpResponseMessage response = await client
                .SendAsync(request, linkedCts.Token)
                .ConfigureAwait(false);
            return (response, false);
        }
        catch (OperationCanceledException ex) when (!outerCancellationToken.IsCancellationRequested)
        {
            bool firstTimeout = hostContext is not null
                && !string.IsNullOrWhiteSpace(endpointId)
                && GetOrCreateRegistry(hostContext).TryMarkTimedOut(
                    endpointId,
                    ruleId,
                    persona,
                    timeout,
                    request.RequestUri?.ToString());

            if (firstTimeout)
            {
                (logger ?? NullLogger.Instance).LogWarning(
                    ex,
                    "[SecurityEndpointTimeoutGuard] Probe timed out after {TimeoutMs}ms on '{EndpointId}' (Rule={RuleId}, Persona={Persona}); recorded NotEvaluated ({Reason}) and skipping endpoint in all subsequent passes.",
                    timeout.TotalMilliseconds,
                    endpointId,
                    ruleId,
                    persona,
                    RequestTimedOutReason);
            }

            return (null, true);
        }
    }
}
