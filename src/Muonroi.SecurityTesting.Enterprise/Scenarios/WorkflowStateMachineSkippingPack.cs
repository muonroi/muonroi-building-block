using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

/// <summary>
/// Enterprise stateful business-logic attack pack (<c>MSEC204</c>) that invokes terminal workflow transition
/// endpoints (such as <c>refund</c>, <c>cancel</c>, <c>approve</c>, <c>finalize</c>) twice sequentially
/// against the same entity to detect missing state-machine guards and duplicate terminal transition acceptance.
/// </summary>
public sealed class WorkflowStateMachineSkippingPack : ISecurityAttackScenario
{
    private static readonly string[] TerminalTransitionKeywords =
    [
        "refund",
        "cancel",
        "approve",
        "reject",
        "finalize",
        "complete",
        "close",
        "settle",
        "archive",
        "publish"
    ];

    private const string DefaultWorkflowProbeJson = "{\"reason\":\"security-audit-duplicate-transition-probe\"}";

    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly IMLog<WorkflowStateMachineSkippingPack>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowStateMachineSkippingPack"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public WorkflowStateMachineSkippingPack(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        IMLog<WorkflowStateMachineSkippingPack>? logger = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(WorkflowStateMachineSkippingPack);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC204;

    /// <inheritdoc />
    public async Task<SecurityScenarioResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(context);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!BusinessLogicScenarioHelper.IsMutatingMethod(endpoint.Transport.HttpMethod) ||
                !BusinessLogicScenarioHelper.RouteMatchesKeywords(endpoint.Transport.RouteTemplate, TerminalTransitionKeywords))
            {
                continue;
            }

            string fallbackId = $"WORKFLOW-PROBE-{Guid.NewGuid():N}"[..24];
            string relativeUri = BusinessLogicScenarioHelper.BuildScenarioRequestUri(
                endpoint,
                context,
                cfg,
                fallbackEntityId: fallbackId);

            string jsonBody = BusinessLogicScenarioHelper.BuildDefaultMutatingPayload(
                endpoint,
                cfg,
                propertyOverrides: null,
                fallbackJson: DefaultWorkflowProbeJson);

            HttpMethod method = BusinessLogicScenarioHelper.ParseHttpMethod(endpoint.Transport.HttpMethod);
            SecurityPersonaDescriptor persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
                ? SecurityPersonaDescriptor.Anonymous
                : SecurityPersonaDescriptor.AuthorizedOwner;

            (int? firstStatus, bool firstLogicalOk) = await SendTransitionCallAsync(
                context,
                endpoint,
                method,
                relativeUri,
                persona,
                jsonBody,
                attemptNumber: 1,
                cancellationToken).ConfigureAwait(false);

            if (!firstStatus.HasValue)
            {
                continue;
            }

            probesExecuted++;
            if (!firstLogicalOk)
            {
                continue;
            }

            (int? secondStatus, bool secondLogicalOk) = await SendTransitionCallAsync(
                context,
                endpoint,
                method,
                relativeUri,
                persona,
                jsonBody,
                attemptNumber: 2,
                cancellationToken).ConfigureAwait(false);

            if (!secondStatus.HasValue)
            {
                continue;
            }

            probesExecuted++;

            if (secondLogicalOk)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC204,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API6:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-841",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"Workflow State-Machine Bypass on '{endpoint.EndpointId}': endpoint accepted duplicate sequential terminal transition (HTTP {firstStatus.Value} followed by HTTP {secondStatus.Value}).",
                    Evidence = $"TargetUri={relativeUri}, FirstStatus={firstStatus.Value}, SecondStatus={secondStatus.Value}, Persona={persona}",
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

    private async Task<(int? StatusCode, bool IsLogicalSuccess)> SendTransitionCallAsync(
        SecurityScenarioContext context,
        MApiSecurityEndpointNode endpoint,
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        string jsonBody,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
            method,
            relativeUri,
            persona,
            endpoint,
            jsonBody,
            cancellationToken).ConfigureAwait(false);

        if (request is null)
        {
            return (null, false);
        }

        try
        {
            using HttpResponseMessage response = await context.Client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            int statusCode = (int)response.StatusCode;
            if (statusCode is < 200 or >= 300)
            {
                return (statusCode, false);
            }

            string body = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            return (statusCode, !IsLogicalFailureEnvelope(body));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[WorkflowStateMachineSkippingPack] Transition attempt {Attempt} threw unhandled exception on {EndpointId}: {Message}",
                attemptNumber,
                endpoint.EndpointId,
                ex.Message);
            return (null, false);
        }
    }

    private static bool IsLogicalFailureEnvelope(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if ((prop.Name.Equals("isOK", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("isOk", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("success", StringComparison.OrdinalIgnoreCase)) &&
                    prop.Value.ValueKind == JsonValueKind.False)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }
}
