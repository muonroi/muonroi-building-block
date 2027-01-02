using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

/// <summary>
/// Enterprise stateful business-logic attack pack (<c>MSEC201</c>) that launches simultaneous burst requests
/// behind a synchronization barrier against resource-consumption, single-use, and quota endpoints to detect
/// TOCTOU race conditions, double-spend acceptance, and concurrency crashes.
/// </summary>
public sealed class ConcurrencyRaceConditionPack : ISecurityAttackScenario
{
    private static readonly string[] TargetRouteKeywords =
    [
        "redeem",
        "claim",
        "transfer",
        "withdraw",
        "consume",
        "quota",
        "checkout",
        "purchase",
        "coupon",
        "voucher",
        "promo",
        "refund",
        "return",
        "credit",
        "debit",
        "wallet",
        "balance",
        "points",
        "plan",
        "reserve",
        "allocate"
    ];

    private static readonly string[] SingleUseActionKeywords =
    [
        "redeem",
        "claim",
        "coupon",
        "voucher",
        "promo",
        "refund",
        "return",
        "points",
        "checkout",
        "purchase",
        "withdraw",
        "transfer"
    ];

    private static readonly string[] ProbeTokenPropertyHints =
    [
        "code",
        "voucher",
        "coupon",
        "token",
        "key",
        "idempotency"
    ];

    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly ILogger<ConcurrencyRaceConditionPack>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConcurrencyRaceConditionPack"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options controlling burst size and tenant identity.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public ConcurrencyRaceConditionPack(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        ILogger<ConcurrencyRaceConditionPack>? logger = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(ConcurrencyRaceConditionPack);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC201;

    /// <inheritdoc />
    public async Task<SecurityScenarioResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        SecurityGuard.NotNull(context);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        int burstSize = Math.Max(2, cfg.RaceConditionBurstSize);
        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId)
                || (SecurityEndpointTimeoutGuard.TryGetRegistry(context.HostContext)?.GetTimeoutCount(endpoint.EndpointId) ?? 0) > 0)
            {
                continue;
            }

            if (!BusinessLogicScenarioHelper.IsMutatingMethod(endpoint.Transport.HttpMethod) ||
                !BusinessLogicScenarioHelper.RouteMatchesKeywords(endpoint.Transport.RouteTemplate, TargetRouteKeywords))
            {
                continue;
            }

            string probeToken = $"RACE-PROBE-{Guid.NewGuid():N}"[..20];
            string relativeUri = BusinessLogicScenarioHelper.BuildScenarioRequestUri(
                endpoint,
                context,
                cfg,
                fallbackEntityId: probeToken);

            string jsonBody = BuildRaceProbeBody(endpoint, cfg, probeToken);
            HttpMethod method = BusinessLogicScenarioHelper.ParseHttpMethod(endpoint.Transport.HttpMethod);
            SecurityPersonaDescriptor persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
                ? SecurityPersonaDescriptor.Anonymous
                : SecurityPersonaDescriptor.AuthorizedOwner;

            List<HttpRequestMessage> preparedRequests = new(burstSize);
            bool personaUnsupported = false;

            for (int i = 0; i < burstSize; i++)
            {
                HttpRequestMessage? req = await context.CreateAuthenticatedRequestAsync(
                    method,
                    relativeUri,
                    persona,
                    endpoint,
                    jsonBody,
                    cancellationToken).ConfigureAwait(false);

                if (req is null)
                {
                    personaUnsupported = true;
                    break;
                }

                preparedRequests.Add(req);
            }

            if (personaUnsupported || preparedRequests.Count == 0)
            {
                foreach (HttpRequestMessage req in preparedRequests)
                {
                    req.Dispose();
                }

                continue;
            }

            BurstProbeOutcome[] outcomes = await ExecuteSimultaneousBurstAsync(
                context.Client,
                context.HostContext,
                cfg,
                preparedRequests,
                endpoint.EndpointId,
                persona.ToString(),
                cancellationToken).ConfigureAwait(false);

            probesExecuted += outcomes.Length;

            int success2xxCount = outcomes.Count(static o => o.StatusCode is >= 200 and < 300);
            int server5xxCount = outcomes.Count(static o => o.StatusCode is >= 500 and < 600);
            int exceptionCount = outcomes.Count(static o => !string.IsNullOrWhiteSpace(o.ExceptionMessage));

            if (success2xxCount > 0)
            {
                SecurityPersonaProtectionGuard? personaGuard = SecurityPersonaProtectionGuard.TryGet(context.HostContext);
                if (personaGuard is not null)
                {
                    _ = await personaGuard
                        .VerifyCanariesAndRestoreIfLostAsync(
                            context.HostContext,
                            context.Client,
                            oracleVerifications: null,
                            findings,
                            logger: null,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            bool isSingleUse = BusinessLogicScenarioHelper.RouteMatchesKeywords(
                endpoint.Transport.RouteTemplate,
                SingleUseActionKeywords);

            bool duplicateSingleUseAcceptance = isSingleUse && success2xxCount > 1;
            bool concurrencyCrash = server5xxCount > 0 || exceptionCount > 0;

            if (duplicateSingleUseAcceptance || concurrencyCrash)
            {
                string statusSummary = FormatStatusSummary(outcomes);
                string reason = duplicateSingleUseAcceptance && concurrencyCrash
                    ? $"accepted {success2xxCount}/{outcomes.Length} simultaneous requests on a single-use action AND triggered {server5xxCount} HTTP 5xx / {exceptionCount} unhandled exceptions"
                    : duplicateSingleUseAcceptance
                        ? $"accepted {success2xxCount}/{outcomes.Length} simultaneous requests on a single-use/idempotent action (TOCTOU double-spend)"
                        : $"triggered {server5xxCount} HTTP 5xx responses and {exceptionCount} unhandled exceptions under {outcomes.Length} simultaneous requests";

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC201,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API4:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-362",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"Concurrency Race Condition (TOCTOU) on '{endpoint.EndpointId}': endpoint {reason}.",
                    Evidence = $"TargetUri={relativeUri}, BurstSize={outcomes.Length}, Success2xx={success2xxCount}, Server5xx={server5xxCount}, Exceptions={exceptionCount}, Statuses=[{statusSummary}]",
                    IsRuntimeFinding = true
                });
            }
        }

        return new SecurityScenarioResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private async Task<BurstProbeOutcome[]> ExecuteSimultaneousBurstAsync(
        HttpClient client,
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg,
        List<HttpRequestMessage> requests,
        string endpointId,
        string persona,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> allWorkersReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> startBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int readyCount = 0;
        int total = requests.Count;

        Task<BurstProbeOutcome>[] tasks = new Task<BurstProbeOutcome>[total];
        for (int i = 0; i < total; i++)
        {
            HttpRequestMessage request = requests[i];
            tasks[i] = Task.Run(async () =>
            {
                if (Interlocked.Increment(ref readyCount) == total)
                {
                    allWorkersReady.TrySetResult(true);
                }

                await startBarrier.Task.ConfigureAwait(false);

                try
                {
                    using (request)
                    {
                        (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                            .SendAsync(
                                client,
                                request,
                                hostContext,
                                endpointId,
                                MSecurityRuleIds.MSEC201,
                                persona,
                                timeoutOverride: cfg.PerRequestTimeout,
                                outerCancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                        if (timedOut || maybeResponse is null)
                        {
                            return new BurstProbeOutcome(null, null);
                        }

                        using HttpResponseMessage response = maybeResponse;
                        if (SecurityEndpointTimeoutGuard.WasDependencyBlockedByScan(response))
                        {
                            return new BurstProbeOutcome(null, null);
                        }

                        int status = (int)response.StatusCode;
                        if (status is >= 200 and < 300)
                        {
                            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                            if (StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(body, out _, _logger))
                            {
                                // DR-7: Structured error envelope (e.g. {"isSuccess":false}) inside HTTP 200 is a business refusal, not acceptance.
                                return new BurstProbeOutcome(422, null);
                            }
                        }

                        return new BurstProbeOutcome(status, null);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.Warn(
                        "[ConcurrencyRaceConditionPack] Concurrent request threw unhandled exception on {EndpointId}: {Message}",
                        endpointId,
                        ex.Message);
                    return new BurstProbeOutcome(null, ex.Message);
                }
            }, cancellationToken);
        }

        await allWorkersReady.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        startBarrier.TrySetResult(true);

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static string BuildRaceProbeBody(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        string probeToken)
    {
        Dictionary<string, JsonNode?> overrides = new(StringComparer.OrdinalIgnoreCase);
        foreach (string propName in EndpointPayloadSynthesizer.DiscoverStringBodyProperties(endpoint))
        {
            if (ProbeTokenPropertyHints.Any(hint => propName.Contains(hint, StringComparison.OrdinalIgnoreCase)))
            {
                overrides[propName] = probeToken;
            }
        }

        JsonObject fallbackObj = new()
        {
            ["code"] = probeToken,
            ["voucherCode"] = probeToken,
            ["couponCode"] = probeToken,
            ["amount"] = 1,
            ["quantity"] = 1
        };

        return BusinessLogicScenarioHelper.BuildDefaultMutatingPayload(
            endpoint,
            cfg,
            overrides.Count > 0 ? overrides : null,
            fallbackObj.ToJsonString());
    }

    private static string FormatStatusSummary(BurstProbeOutcome[] outcomes)
    {
        IEnumerable<string> groups = outcomes
            .GroupBy(static o => o.StatusCode.HasValue
                ? o.StatusCode.Value.ToString(CultureInfo.InvariantCulture)
                : "EXCEPTION")
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => $"{g.Key}x{g.Count()}");

        return string.Join(", ", groups);
    }

    private sealed record BurstProbeOutcome(int? StatusCode, string? ExceptionMessage);
}
