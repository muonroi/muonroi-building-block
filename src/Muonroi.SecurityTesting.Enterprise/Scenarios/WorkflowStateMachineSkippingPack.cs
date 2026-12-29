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
    /// <summary>
    /// Host context property key storing <see cref="SecurityOracleVerificationRecord"/> entries emitted
    /// by <see cref="WorkflowStateMachineSkippingPack"/> (such as <c>StateHeldByVirtualizedDependency</c>).
    /// </summary>
    public const string ScenarioOracleVerificationsPropertyKey =
        "Muonroi.EnterpriseSecurity.WorkflowStateMachineOracleVerifications";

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
    private readonly ILogger<WorkflowStateMachineSkippingPack>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowStateMachineSkippingPack"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public WorkflowStateMachineSkippingPack(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        ILogger<WorkflowStateMachineSkippingPack>? logger = null)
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
        SecurityGuard.NotNull(context);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        List<MSecurityFinding> findings = [];
        List<SecurityOracleVerificationRecord> oracleVerifications = [];
        int probesExecuted = 0;
        Muonroi.SecurityTesting.Enterprise.Iast.DbCommandTaintInterceptor? hostDbInterceptor =
            context.HostContext.Services.GetService<Muonroi.SecurityTesting.Enterprise.Iast.DbCommandTaintInterceptor>();
        bool hostHasDatabase = hostDbInterceptor?.HasObservedAnySqlCommands == true
            || HasRegisteredDbContext(context.HostContext.Services, _logger);

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Muonroi.SecurityTesting.Simulation.SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            if (!BusinessLogicScenarioHelper.IsMutatingMethod(endpoint.Transport.HttpMethod) ||
                !BusinessLogicScenarioHelper.RouteMatchesKeywords(endpoint.Transport.RouteTemplate, TerminalTransitionKeywords))
            {
                continue;
            }

            string fallbackId = BuildFallbackTransitionEntityId(endpoint);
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

            (int? firstStatus, bool firstLogicalOk, bool firstHitVirtualHttp, bool firstHitVirtualGrpc, bool firstObservedSubstantiveWrite) = await SendTransitionCallAsync(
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

            (int? secondStatus, bool secondLogicalOk, bool secondHitVirtualHttp, bool secondHitVirtualGrpc, bool secondObservedSubstantiveWrite) = await SendTransitionCallAsync(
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

            // DR-8 / V1: Unified virtualized-downstream & app-store state proof law:
            // (1) When the handler proxies to an outbound/virtualized HTTP or gRPC dependency without
            //     substantive domain SQL writes in the app's own store on both transitions, state lives
            //     externally -> NotEvaluated: StateHeldByVirtualizedDependency.
            // (2) When the host has a database and NEITHER transition produced any substantive SQL write
            //     in the app's own store, a duplicate 200 does not prove a state-machine bypass ->
            //     NotEvaluated: NoObservedStateChangeInAppStore.
            bool anyVirtualOrOutbound = firstHitVirtualHttp || secondHitVirtualHttp || firstHitVirtualGrpc || secondHitVirtualGrpc;
            if (secondLogicalOk && anyVirtualOrOutbound && !(firstObservedSubstantiveWrite && secondObservedSubstantiveWrite))
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC204,
                    Persona: persona.ToString(),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: secondStatus.Value,
                    Reason: "StateHeldByVirtualizedDependency",
                    Details: $"TargetUri={relativeUri}; FirstStatus={firstStatus.Value}; SecondStatus={secondStatus.Value}; HitOutboundHttp={firstHitVirtualHttp || secondHitVirtualHttp}; HitVirtualGrpc={firstHitVirtualGrpc || secondHitVirtualGrpc}; ObservedLocalSqlWrites=({firstObservedSubstantiveWrite},{secondObservedSubstantiveWrite})"));
                _logger?.Debug(
                    "[WorkflowStateMachineSkippingPack] Skipping MSEC204 on '{EndpointId}': StateHeldByVirtualizedDependency.",
                    endpoint.EndpointId);
                continue;
            }

            if (secondLogicalOk && hostHasDatabase && !firstObservedSubstantiveWrite && !secondObservedSubstantiveWrite)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC204,
                    Persona: persona.ToString(),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: secondStatus.Value,
                    Reason: "NoObservedStateChangeInAppStore",
                    Details: $"TargetUri={relativeUri}; FirstStatus={firstStatus.Value}; SecondStatus={secondStatus.Value}; HostHasDatabase=True; ObservedLocalSqlWrites=False"));
                _logger?.Debug(
                    "[WorkflowStateMachineSkippingPack] Skipping MSEC204 on '{EndpointId}': NoObservedStateChangeInAppStore.",
                    endpoint.EndpointId);
                continue;
            }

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
                    Evidence = $"TargetUri={relativeUri}, FirstStatus={firstStatus.Value}, SecondStatus={secondStatus.Value}, Persona={persona}, ObservedLocalSqlWrites=({firstObservedSubstantiveWrite},{secondObservedSubstantiveWrite})",
                    IsRuntimeFinding = true
                });
            }
        }

        if (oracleVerifications.Count > 0)
        {
            context.HostContext.Properties[ScenarioOracleVerificationsPropertyKey] = oracleVerifications;
        }

        return new SecurityScenarioResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private async Task<(int? StatusCode, bool IsLogicalSuccess, bool HitVirtualHttp, bool HitVirtualGrpc, bool ObservedSubstantiveSqlWrite)> SendTransitionCallAsync(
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
            return (null, false, false, false, false);
        }

        string probeCorrelationId = $"msec-wf-{Guid.NewGuid():N}"[..24];
        request.Headers.Remove("X-Correlation-Id");
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", probeCorrelationId);
        using Activity probeActivity = new Activity("Muonroi.SecurityWorkflowProbe")
            .SetIdFormat(ActivityIdFormat.W3C)
            .Start();
        string probeTraceId = probeActivity.TraceId.ToString();
        if (!string.IsNullOrWhiteSpace(probeActivity.Id))
        {
            request.Headers.Remove("traceparent");
            request.Headers.TryAddWithoutValidation("traceparent", probeActivity.Id);
        }

        int outboundHttpBefore = Muonroi.SecurityTesting.Simulation.RuntimeFailureClassifier.GetOutboundHttpRequestSnapshotCount(context.HostContext);
        Muonroi.SecurityTesting.Enterprise.Iast.SsrfHttpSpyStore? ssrfStore =
            context.HostContext.Services.GetService<Muonroi.SecurityTesting.Enterprise.Iast.SsrfHttpSpyStore>();
        int ssrfVirtualHttpBefore = ssrfStore?.GetVirtualizedHttpHitSnapshotCount() ?? 0;
        int ssrfRecordedHitsBefore = ssrfStore?.RecordedHits.Count ?? 0;
        long virtualGrpcBefore = Muonroi.SecurityTesting.Simulation.RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(context.HostContext);
        Muonroi.SecurityTesting.Enterprise.Iast.DbCommandTaintInterceptor? dbInterceptor =
            context.HostContext.Services.GetService<Muonroi.SecurityTesting.Enterprise.Iast.DbCommandTaintInterceptor>();
        int sqlStatementsBefore = dbInterceptor?.SqlStatements.Count ?? 0;
        Muonroi.SecurityTesting.Enterprise.Iast.SecurityProbeCaptureContext? captureContext =
            context.HostContext.Services.GetService<Muonroi.SecurityTesting.Enterprise.Iast.SecurityProbeCaptureContext>();
        Muonroi.SecurityTesting.Enterprise.Auth.SecurityPersonaKind capturePersona = persona == SecurityPersonaDescriptor.Anonymous
            ? Muonroi.SecurityTesting.Enterprise.Auth.SecurityPersonaKind.Anonymous
            : Muonroi.SecurityTesting.Enterprise.Auth.SecurityPersonaKind.AuthorizedOwner;

        try
        {
            using IDisposable? captureScope = captureContext?.BeginScope(endpoint, capturePersona);
            using IDisposable corrScope = Muonroi.SecurityTesting.Simulation.SecurityProbeCorrelationContext.BeginScope(
                probeCorrelationId,
                probeTraceId);
            (HttpResponseMessage? maybeResponse, bool timedOut) = await Muonroi.SecurityTesting.Simulation.SecurityEndpointTimeoutGuard
                .SendAsync(
                    context.Client,
                    request,
                    context.HostContext,
                    endpoint.EndpointId,
                    MSecurityRuleIds.MSEC204,
                    persona.ToString(),
                    timeoutOverride: _options.Value.PerRequestTimeout,
                    outerCancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (timedOut || maybeResponse is null)
            {
                return (null, false, false, false, false);
            }

            using HttpResponseMessage response = maybeResponse;

            bool hitVirtualHttp = Muonroi.SecurityTesting.Simulation.RuntimeFailureClassifier.HasVirtualizedOutboundHttpForProbe(
                    context.HostContext,
                    outboundHttpBefore,
                    probeCorrelationId,
                    probeTraceId)
                || (ssrfStore is not null
                    && (ssrfStore.HasVirtualizedHttpHitForProbe(
                            ssrfVirtualHttpBefore,
                            probeCorrelationId,
                            probeTraceId)
                        || ssrfStore.RecordedHits.Count > ssrfRecordedHitsBefore))
                || Muonroi.SecurityTesting.Simulation.RuntimeFailureClassifier.GetOutboundHttpRequestSnapshotCount(context.HostContext) > outboundHttpBefore;
            bool hitVirtualGrpc = Muonroi.SecurityTesting.Simulation.RuntimeFailureClassifier.GetVirtualGrpcCallsForProbe(
                context.HostContext.Services,
                virtualGrpcBefore,
                probeCorrelationId,
                probeTraceId).Count > 0;
            bool observedSubstantiveSqlWrite = HasProvenTargetWriteSince(
                dbInterceptor,
                sqlStatementsBefore,
                endpoint,
                context.HostContext.Services,
                _logger);

            int statusCode = (int)response.StatusCode;
            if (statusCode is < 200 or >= 300)
            {
                return (statusCode, false, hitVirtualHttp, hitVirtualGrpc, observedSubstantiveSqlWrite);
            }

            string body = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            return (statusCode, !IsLogicalFailureEnvelope(body), hitVirtualHttp, hitVirtualGrpc, observedSubstantiveSqlWrite);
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
            return (null, false, false, false, false);
        }
    }

    private static bool HasProvenTargetWriteSince(
        Muonroi.SecurityTesting.Enterprise.Iast.DbCommandTaintInterceptor? dbInterceptor,
        int statementsBefore,
        MApiSecurityEndpointNode endpoint,
        IServiceProvider? hostServices,
        ILogger? logger)
    {
        if (dbInterceptor is null)
        {
            return false;
        }

        IReadOnlyList<Muonroi.SecurityTesting.Simulation.SqlStatementEvidenceRecord> all = dbInterceptor.SqlStatements;
        if (all.Count <= statementsBefore)
        {
            return false;
        }

        List<Muonroi.SecurityTesting.Simulation.SqlStatementEvidenceRecord> slice = new(all.Count - statementsBefore);
        for (int i = statementsBefore; i < all.Count; i++)
        {
            slice.Add(all[i]);
        }

        if (slice.Count == 0)
        {
            return false;
        }

        IReadOnlyList<Muonroi.SecurityTesting.Simulation.EntityTableSchemaInfo> schemas =
            ExtractLocalSchemaInfos(hostServices, logger);

        return Muonroi.SecurityTesting.Simulation.SqlStatementProofOracle.EvaluateTargetWriteProof(
            slice,
            endpoint.Transport.RouteTemplate,
            endpoint.Transport.ControllerTypeName,
            victimEntityId: null,
            seededTargetTables: null,
            schemaInfos: schemas).HasProof;
    }

    private static bool HasRegisteredDbContext(IServiceProvider? hostServices, ILogger? logger)
    {
        if (hostServices is null)
        {
            return false;
        }

        try
        {
            using IServiceScope scope = hostServices.CreateScope();
            return Execution.EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider).Count > 0;
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[WorkflowStateMachineSkippingPack] Could not inspect registered DbContexts: {Message}",
                ex.Message);
            return false;
        }
    }

    private static IReadOnlyList<Muonroi.SecurityTesting.Simulation.EntityTableSchemaInfo> ExtractLocalSchemaInfos(
        IServiceProvider? hostServices,
        ILogger? logger)
    {
        if (hostServices is null)
        {
            return [];
        }

        try
        {
            using IServiceScope scope = hostServices.CreateScope();
            IReadOnlyList<DbContext> contexts = Execution.EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);
            return Muonroi.SecurityTesting.Simulation.SqlStatementSqlParser.ExtractSchemaInfoFromDbContexts(contexts);
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[WorkflowStateMachineSkippingPack] Could not inspect EF Core IModel schema: {Message}",
                ex.Message);
            return [];
        }
    }

    private static string BuildFallbackTransitionEntityId(MApiSecurityEndpointNode endpoint)
    {
        string template = endpoint.Transport.RouteTemplate;
        if (!string.IsNullOrWhiteSpace(template) && template.Contains('{', StringComparison.Ordinal))
        {
            int idx = 0;
            while (idx < template.Length)
            {
                int open = template.IndexOf('{', idx);
                if (open < 0)
                {
                    break;
                }

                int close = template.IndexOf('}', open + 1);
                if (close < 0)
                {
                    break;
                }

                string rawToken = template[(open + 1)..close];
                idx = close + 1;

                int colon = rawToken.IndexOf(':');
                string paramName = (colon >= 0 ? rawToken[..colon] : rawToken).TrimStart('*').TrimEnd('?');
                string? constraint = colon >= 0 && colon + 1 < rawToken.Length
                    ? rawToken[(colon + 1)..].TrimEnd('?')
                    : null;

                if (string.IsNullOrWhiteSpace(paramName)
                    || string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                MApiParameterDescriptor? descriptor = endpoint.Transport.Parameters
                    .FirstOrDefault(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase));
                string? typeHint = constraint ?? descriptor?.TypeName;

                if (paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(typeHint)
                        && typeHint.Contains("guid", StringComparison.OrdinalIgnoreCase)))
                {
                    return Guid.NewGuid().ToString("D");
                }
            }
        }

        return $"WORKFLOW-PROBE-{Guid.NewGuid():N}"[..24];
    }

    private bool IsLogicalFailureEnvelope(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        if (StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(responseBody, out _, _logger))
        {
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool hasSuccessTrue = false;
            bool hasExplicitError = false;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if ((prop.Name.Equals("isSuccess", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("isOK", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("isOk", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("succeeded", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("success", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("ok", StringComparison.OrdinalIgnoreCase)) &&
                    prop.Value.ValueKind == JsonValueKind.True)
                {
                    hasSuccessTrue = true;
                }
                else if ((prop.Name.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                          prop.Name.Equals("errorCode", StringComparison.OrdinalIgnoreCase)) &&
                         ((prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString())) ||
                          (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.EnumerateObject().MoveNext())))
                {
                    hasExplicitError = true;
                }
                else if ((prop.Name.Equals("errors", StringComparison.OrdinalIgnoreCase) ||
                          prop.Name.Equals("errorMessages", StringComparison.OrdinalIgnoreCase)) &&
                         ((prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0) ||
                          (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.EnumerateObject().MoveNext())))
                {
                    hasExplicitError = true;
                }
            }

            return !hasSuccessTrue && hasExplicitError;
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[WorkflowStateMachineSkippingPack] Response body was not valid JSON when checking logical error envelope: {Message}",
                ex.Message);
            return false;
        }
    }
}
