using System.Diagnostics;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module (<c>MSEC307</c>) that extracts literal constants and enum values from
/// controller and MediatR handler IL via <see cref="IlBranchSeedExtractor"/> and drives targeted HTTP requests
/// into internal <c>if</c>/<c>switch</c> branches to expose hidden crashes or stack-trace leaks.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class BranchGuidedFuzzSimulationModule(
    MuonroiSecurityTestOptions? options = null,
    ILogger<BranchGuidedFuzzSimulationModule>? logger = null) : ISecurityDeepSimulationModule
{
    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly string[] StackTraceMarkers =
    [
        "   at ",
        "System.NullReferenceException",
        "System.InvalidOperationException",
        "System.ArgumentException",
        "System.FormatException",
        "System.DivideByZeroException",
        "System.IndexOutOfRangeException",
        "StackTrace",
        "Microsoft.AspNetCore."
    ];

    private static readonly string[] DefaultAblationCandidates =
    [
        "dGVzdA==",
        "11111111-1111-1111-1111-111111111111",
        "{}",
        "1",
        string.Empty
    ];

    private readonly IlBranchSeedExtractor _extractor = new();

    /// <inheritdoc />
    public string Name => nameof(BranchGuidedFuzzSimulationModule);

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        MuonroiSecurityTestOptions effectiveOptions = options
            ?? context.HostContext.Services.GetService<MuonroiSecurityTestOptions>()
            ?? new MuonroiSecurityTestOptions();

        if (!effectiveOptions.EnableIlBranchSeedFuzzing)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        ILogger effectiveLogger = logger
            ?? context.HostContext.Services.GetService<ILogger<BranchGuidedFuzzSimulationModule>>()
            ?? (ILogger)NullLogger<BranchGuidedFuzzSimulationModule>.Instance;

        string environmentName = context.HostContext.Services.GetService<IHostEnvironment>()?.EnvironmentName
            ?? context.Graph.Posture.EnvironmentName
            ?? "Production";
        bool isDevelopment = string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);
        IConfiguration? configuration = context.HostContext.Services.GetService<IConfiguration>();

        int maxPerEndpoint = Math.Clamp(effectiveOptions.MaxBranchSeedProbesPerEndpoint, 1, 64);
        int maxTotalBudget = effectiveOptions.MaxSimulationRequests > 0
            ? Math.Max(32, effectiveOptions.MaxSimulationRequests / 3)
            : 400;
        TimeSpan timeBudget = effectiveOptions.SimulationTimeBudget > TimeSpan.Zero
            ? effectiveOptions.SimulationTimeBudget
            : TimeSpan.FromMinutes(15);

        Dictionary<string, EndpointBranchSeedCorpus> corpusByEndpoint = new(StringComparer.OrdinalIgnoreCase);
        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            corpusByEndpoint[endpoint.EndpointId] = _extractor.Extract(endpoint, context.HostContext.Services);
        }

        // Share extracted branch-seed corpus so downstream flow-matrix & adaptive-walk modules can reuse it.
        context.HostContext.Properties[IlBranchSeedExtractor.BranchSeedsPropertyKey] = corpusByEndpoint;

        List<MSecurityFinding> findings = [];
        List<SecurityOracleVerificationRecord> oracleVerifications = [];
        HashSet<string> reportedEndpoints = new(StringComparer.OrdinalIgnoreCase);
        Stopwatch stopwatch = Stopwatch.StartNew();
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (probesExecuted >= maxTotalBudget || stopwatch.Elapsed >= timeBudget)
            {
                break;
            }

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            if (!corpusByEndpoint.TryGetValue(endpoint.EndpointId, out EndpointBranchSeedCorpus? corpus)
                || !corpus.HasAnySeeds)
            {
                continue;
            }

            (IReadOnlyList<BranchProbePlan> plans, BaselineBodyContext? baselineContext) =
                BuildProbePlans(endpoint, corpus, maxPerEndpoint);
            BaselineProbeOutcome? cachedBaselineOutcome = null;

            foreach (BranchProbePlan plan in plans)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (probesExecuted >= maxTotalBudget || stopwatch.Elapsed >= timeBudget)
                {
                    break;
                }

                if (reportedEndpoints.Contains(endpoint.EndpointId))
                {
                    break;
                }

                int outboundBefore = 0;
                long virtualGrpcBefore = 0L;
                bool sendAttempted = false;
                string probeId = MiddlewareLifecycleProbe.CreateProbeId();
                using System.Diagnostics.Activity probeActivity = new System.Diagnostics.Activity("Muonroi.BranchFuzzProbe")
                    .SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C)
                    .Start();
                string probeTraceId = probeActivity.TraceId.ToString();
                try
                {
                    using HttpRequestMessage request = await BuildRequestAsync(context, endpoint, plan, cancellationToken)
                        .ConfigureAwait(false);
                    request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, probeId);
                    request.Headers.Remove("X-Correlation-Id");
                    request.Headers.TryAddWithoutValidation("X-Correlation-Id", probeId);
                    if (!string.IsNullOrWhiteSpace(probeActivity.Id))
                    {
                        request.Headers.Remove("traceparent");
                        request.Headers.TryAddWithoutValidation("traceparent", probeActivity.Id);
                    }

                    // Snapshot outbound/virtual gRPC counters strictly around the probe request itself (after
                    // BuildRequestAsync/AuthenticateAsync completes) so auth setup calls cannot pollute the delta.
                    outboundBefore = GetOutboundHttpCount(context.HostContext);
                    virtualGrpcBefore = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(context.HostContext);
                    sendAttempted = true;

                    HttpResponseMessage? maybeResponse;
                    bool timedOut;
                    using (SecurityProbeCorrelationContext.BeginScope(probeId, probeTraceId, endpoint.EndpointId, "AuthorizedOwner"))
                    {
                        (maybeResponse, timedOut) = await SecurityEndpointTimeoutGuard
                            .SendAsync(
                                context.Client,
                                request,
                                context.HostContext,
                                endpoint.EndpointId,
                                MSecurityRuleIds.MSEC307,
                                "AuthorizedOwner",
                                timeoutOverride: null,
                                outerCancellationToken: cancellationToken,
                                logger: effectiveLogger)
                            .ConfigureAwait(false);
                    }
                    if (timedOut || maybeResponse is null)
                    {
                        break;
                    }

                    using HttpResponseMessage response = maybeResponse;
                    bool triggeredCorrelatedDependencyBlock = RuntimeFailureClassifier.HasBlockedOrEscapedOutboundForProbe(
                        context.HostContext,
                        probeId,
                        probeTraceId);
                    bool triggeredSandboxOutboundBlock = triggeredCorrelatedDependencyBlock
                        || GetOutboundHttpCount(context.HostContext) > outboundBefore;
                    long virtualGrpcAfter = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(context.HostContext);
                    bool hitVirtualGrpc = virtualGrpcAfter > virtualGrpcBefore;
                    IReadOnlyList<Mesh.CapturedGrpcCallRecord> interceptedGrpcCalls = hitVirtualGrpc
                        ? RuntimeFailureClassifier.GetVirtualGrpcCallsSince(context.HostContext, virtualGrpcBefore)
                        : [];

                    probesExecuted++;
                    int statusCode = (int)response.StatusCode;
                    string responseBody = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    bool isUnhandled5xx = statusCode >= 500;
                    bool leaksTrace = !isDevelopment && ContainsStackTrace(responseBody);

                    if (isUnhandled5xx && triggeredCorrelatedDependencyBlock)
                    {
                        if (reportedEndpoints.Add(endpoint.EndpointId))
                        {
                            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC307,
                                Persona: "AuthorizedOwner",
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: statusCode,
                                Reason: RuntimeFailureClassifier.DependencyBlockedByScanReason,
                                Details: $"ProbeId={probeId}; TraceId={probeTraceId}; MatchedRecordedBlockedOrEscapedOutboundCall=True"));
                        }

                        break;
                    }

                    if (isUnhandled5xx || leaksTrace)
                    {
                        reportedEndpoints.Add(endpoint.EndpointId);
                        string? probeDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, probeId);
                        string exceptionSegment = string.IsNullOrWhiteSpace(probeDiagnostics)
                            ? string.Empty
                            : $"; {probeDiagnostics}";
                        bool isDownstreamSandboxFault = isUnhandled5xx
                            && (triggeredSandboxOutboundBlock
                                || RuntimeFailureClassifier.ContainsSandboxBlockedDownstreamMarker(responseBody, probeDiagnostics))
                            && !leaksTrace;
                        bool isDownstreamMethodUnimplemented = !isDownstreamSandboxFault
                            && !leaksTrace
                            && RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(probeDiagnostics, responseBody);
                        bool isVirtualDownstreamArtifact = !isDownstreamSandboxFault
                            && !isDownstreamMethodUnimplemented
                            && !leaksTrace
                            && RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                                hitVirtualGrpc,
                                statusCode,
                                responseBody,
                                probeDiagnostics,
                                interceptedGrpcCalls);
                        string? missingObject = null;
                        bool isSchemaGap = !isDownstreamSandboxFault
                            && !isDownstreamMethodUnimplemented
                            && !isVirtualDownstreamArtifact
                            && !leaksTrace
                            && RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(responseBody, probeDiagnostics, out missingObject);
                        bool isDownstreamUnavailable = !isDownstreamSandboxFault
                            && !isDownstreamMethodUnimplemented
                            && !isVirtualDownstreamArtifact
                            && !isSchemaGap
                            && !leaksTrace
                            && RuntimeFailureClassifier.IsDownstreamUnavailable(statusCode, responseBody, probeDiagnostics);
                        string? missingService = null;
                        string? disabledConfigFlags = null;
                        bool isServiceRegistrationGap = !isDownstreamSandboxFault
                            && !isDownstreamMethodUnimplemented
                            && !isVirtualDownstreamArtifact
                            && !isSchemaGap
                            && !isDownstreamUnavailable
                            && !leaksTrace
                            && RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
                                responseBody,
                                probeDiagnostics,
                                configuration,
                                out missingService,
                                out disabledConfigFlags);
                        string? missingLabel = isSchemaGap
                            ? (string.IsNullOrWhiteSpace(missingObject) ? "unknown" : missingObject)
                            : null;
                        string? missingServiceLabel = isServiceRegistrationGap
                            ? (string.IsNullOrWhiteSpace(missingService) ? "unknown" : missingService)
                            : null;
                        string disabledFlagsClause = isServiceRegistrationGap && !string.IsNullOrWhiteSpace(disabledConfigFlags)
                            ? $" (disabled config flags: {disabledConfigFlags})"
                            : string.Empty;

                        string cause = isDownstreamSandboxFault
                            ? "DownstreamHttpBlockedInSandbox"
                            : isDownstreamMethodUnimplemented
                                ? "DownstreamMethodUnimplemented"
                                : isVirtualDownstreamArtifact
                                    ? "VirtualDownstreamContractArtifact"
                                    : isDownstreamUnavailable
                                        ? "DownstreamUnavailable"
                                        : isSchemaGap
                                            ? "SchemaProvisioningGap"
                                            : isServiceRegistrationGap
                                                ? "ServiceRegistrationGap"
                                                : "ApplicationUnhandledError";

                        MSecuritySeverity severity = (isDownstreamSandboxFault || isVirtualDownstreamArtifact || isDownstreamUnavailable || isSchemaGap)
                            ? MSecuritySeverity.Info
                            : isServiceRegistrationGap
                                ? MSecuritySeverity.Low
                                : isDownstreamMethodUnimplemented
                                    ? MSecuritySeverity.Medium
                                    : leaksTrace
                                        ? MSecuritySeverity.High
                                        : MSecuritySeverity.Medium;

                        string attributedField = plan.TargetField;
                        string attributedSeedValue = plan.SeedValue;
                        string? causalAttribution = null;
                        bool baselineAlwaysFails = false;

                        if (string.Equals(cause, "ApplicationUnhandledError", StringComparison.Ordinal))
                        {
                            if (IsOwnerBaselineFailed5xxEndpoint(context.HostContext, endpoint.EndpointId))
                            {
                                baselineAlwaysFails = true;
                                attributedField = "BaselineControl";
                                attributedSeedValue = "(owner-baseline-5xx)";
                                causalAttribution = "OwnerBaselineAlwaysFails";
                            }
                            else if (plan.JsonBody is not null && baselineContext is not null)
                            {
                                (CausalAttributionResult attribution, BaselineProbeOutcome baselineOutcome, int extraProbes) =
                                    await ResolveCausalAttributionAsync(
                                            context,
                                            endpoint,
                                            baselineContext,
                                            cachedBaselineOutcome,
                                            plan,
                                            statusCode,
                                            exceptionTypeName: null,
                                            responseBody,
                                            probeDiagnostics,
                                            effectiveLogger,
                                            cancellationToken)
                                        .ConfigureAwait(false);
                                cachedBaselineOutcome = baselineOutcome;
                                probesExecuted += extraProbes;
                                attributedField = attribution.TargetField;
                                attributedSeedValue = attribution.SeedValue;
                                causalAttribution = attribution.AttributionTag;
                                if (string.Equals(causalAttribution, "UnmutatedBaselineCrashed", StringComparison.OrdinalIgnoreCase))
                                {
                                    baselineAlwaysFails = true;
                                }
                            }
                            else if (plan.JsonBody is null)
                            {
                                (bool queryBaselineCrashed, BaselineProbeOutcome queryBaselineOutcome, int extraProbes) =
                                    await CheckBodylessBaselineFailureAsync(
                                            context,
                                            endpoint,
                                            cachedBaselineOutcome,
                                            statusCode,
                                            exceptionTypeName: null,
                                            responseBody,
                                            probeDiagnostics,
                                            effectiveLogger,
                                            cancellationToken)
                                        .ConfigureAwait(false);
                                cachedBaselineOutcome = queryBaselineOutcome;
                                probesExecuted += extraProbes;
                                if (queryBaselineCrashed)
                                {
                                    baselineAlwaysFails = true;
                                    attributedField = "BaselineControl";
                                    attributedSeedValue = "(unmutated-baseline)";
                                    causalAttribution = "OwnerBaselineAlwaysFails";
                                }
                            }
                        }

                        string message = isDownstreamSandboxFault
                            ? $"{endpoint.EndpointId}: downstream HTTP service failure (sandbox-blocked) propagated as HTTP {statusCode} instead of 502 Bad Gateway / 503 Service Unavailable (seed {attributedField}='{attributedSeedValue}')."
                            : isDownstreamMethodUnimplemented
                                ? $"{endpoint.EndpointId}: Downstream gRPC method is unimplemented (StatusCode=Unimplemented), causing HTTP {statusCode} instead of 501/503."
                                : isVirtualDownstreamArtifact
                                    ? $"{endpoint.EndpointId}: virtual gRPC downstream stub reply triggered a contract-parsing exception (HTTP {statusCode}) on IL branch-seeded probe; artifact of synthetic downstream payload."
                                    : isDownstreamUnavailable
                                        ? $"{endpoint.EndpointId}: graceful downstream dependency unavailability (HTTP {statusCode}) observed on IL branch-seeded probe; not an unhandled application 500."
                                        : isSchemaGap
                                            ? $"{endpoint.EndpointId}: database schema provisioning gap — missing object '{missingLabel}' caused HTTP {statusCode} (environment/migration gap, not an input-validation or security defect)."
                                            : isServiceRegistrationGap
                                                ? $"{endpoint.EndpointId}: DI/module service registration gap — missing service '{missingServiceLabel}'{disabledFlagsClause} caused HTTP {statusCode} (configuration/module-mode defect, not an input-validation crash)."
                                                : baselineAlwaysFails
                                                    ? $"{endpoint.EndpointId}: fails on valid owner baseline with HTTP {statusCode} regardless of branch input" +
                                                      (leaksTrace ? " and exposed a raw stack trace." : ".")
                                                    : $"{endpoint.EndpointId}: IL branch-seeded payload ({attributedField}='{attributedSeedValue}') reached an internal code branch that threw HTTP {statusCode}" +
                                                      (leaksTrace ? " and exposed a raw stack trace." : ".");

                        string schemaSegment = isSchemaGap ? $"; MissingObject={missingLabel}" : string.Empty;
                        string diGapSegment = isServiceRegistrationGap
                            ? $"; MissingService={missingServiceLabel}{(string.IsNullOrWhiteSpace(disabledConfigFlags) ? string.Empty : $"; DisabledConfigFlags={disabledConfigFlags}")}"
                            : string.Empty;
                        string causalSegment = string.IsNullOrWhiteSpace(causalAttribution)
                            ? string.Empty
                            : $"; CausalAttribution={causalAttribution}";
                        string baselineFlagSegment = baselineAlwaysFails ? "; BaselineAlwaysFails=True" : string.Empty;

                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC307,
                            Severity = severity,
                            OwaspApiCategory = "API8:2023",
                            OwaspTop10Category = "A10:2025",
                            CweId = leaksTrace ? "CWE-209" : "CWE-755",
                            EndpointId = endpoint.EndpointId,
                            LocationType = endpoint.Transport.ControllerTypeName ?? nameof(BranchGuidedFuzzSimulationModule),
                            LocationMember = endpoint.Transport.ActionMethodName ?? attributedField,
                            Message = message,
                            Evidence =
                                $"ProbeId={probeId}; ProbeUrl={plan.Url}; Cause={cause}{baselineFlagSegment}{schemaSegment}{diGapSegment}; Field={attributedField}; SeedValue={attributedSeedValue}; SeedKind={plan.SeedKind}{causalSegment}; InspectedIlMethods={corpus.InspectedMethodCount}; Status=HTTP {statusCode}; LeakedStackTrace={leaksTrace}{exceptionSegment}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[BranchGuidedFuzzSimulationModule] Unhandled host exception on {EndpointId} for IL seed {Field}='{Seed}': {Message}",
                        endpoint.EndpointId,
                        plan.TargetField,
                        plan.SeedValue,
                        ex.Message);

                    if (reportedEndpoints.Add(endpoint.EndpointId))
                    {
                        bool triggeredCorrelatedDependencyBlock = sendAttempted
                            && RuntimeFailureClassifier.HasBlockedOrEscapedOutboundForProbe(
                                context.HostContext,
                                probeId,
                                probeTraceId);
                        if (triggeredCorrelatedDependencyBlock)
                        {
                            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC307,
                                Persona: "AuthorizedOwner",
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: 500,
                                Reason: RuntimeFailureClassifier.DependencyBlockedByScanReason,
                                Details: $"ProbeId={probeId}; TraceId={probeTraceId}; MatchedRecordedBlockedOrEscapedOutboundCall=True"));
                            break;
                        }

                        bool triggeredSandboxOutboundBlock = sendAttempted
                            && GetOutboundHttpCount(context.HostContext) > outboundBefore;
                        bool hitVirtualGrpc = sendAttempted
                            && RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(context.HostContext) > virtualGrpcBefore;
                        IReadOnlyList<Mesh.CapturedGrpcCallRecord> interceptedGrpcCalls = hitVirtualGrpc
                            ? RuntimeFailureClassifier.GetVirtualGrpcCallsSince(context.HostContext, virtualGrpcBefore)
                            : [];
                        string exText = RuntimeFailureClassifier.CollectExceptionChainText(ex);
                        bool isDownstreamSandboxFault = triggeredSandboxOutboundBlock
                            || RuntimeFailureClassifier.ContainsSandboxBlockedDownstreamMarker(null, exText);
                        bool isDownstreamMethodUnimplemented = !isDownstreamSandboxFault
                            && RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(
                                exText,
                                null);
                        bool isVirtualDownstreamArtifact = !isDownstreamSandboxFault
                            && !isDownstreamMethodUnimplemented
                            && RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                                hitVirtualGrpc,
                                500,
                                null,
                                exText,
                                interceptedGrpcCalls);
                        bool isDownstreamUnavailable = !isDownstreamSandboxFault
                            && !isDownstreamMethodUnimplemented
                            && !isVirtualDownstreamArtifact
                            && RuntimeFailureClassifier.IsDownstreamUnavailable(500, null, exText);
                        string? missingObject = null;
                        bool isSchemaGap = !isDownstreamSandboxFault
                            && !isDownstreamMethodUnimplemented
                            && !isVirtualDownstreamArtifact
                            && !isDownstreamUnavailable
                            && RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(null, exText, out missingObject);
                        string? missingService = null;
                        string? disabledConfigFlags = null;
                        bool isServiceRegistrationGap = !isDownstreamSandboxFault
                            && !isDownstreamMethodUnimplemented
                            && !isVirtualDownstreamArtifact
                            && !isDownstreamUnavailable
                            && !isSchemaGap
                            && RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
                                null,
                                exText,
                                configuration,
                                out missingService,
                                out disabledConfigFlags);
                        string? missingLabel = isSchemaGap
                            ? (string.IsNullOrWhiteSpace(missingObject) ? "unknown" : missingObject)
                            : null;
                        string? missingServiceLabel = isServiceRegistrationGap
                            ? (string.IsNullOrWhiteSpace(missingService) ? "unknown" : missingService)
                            : null;
                        string disabledFlagsClause = isServiceRegistrationGap && !string.IsNullOrWhiteSpace(disabledConfigFlags)
                            ? $" (disabled config flags: {disabledConfigFlags})"
                            : string.Empty;
                        string diGapSegment = isServiceRegistrationGap
                            ? $"; MissingService={missingServiceLabel}{(string.IsNullOrWhiteSpace(disabledConfigFlags) ? string.Empty : $"; DisabledConfigFlags={disabledConfigFlags}")}"
                            : string.Empty;
                        string cause = isDownstreamSandboxFault
                            ? "DownstreamHttpBlockedInSandbox"
                            : isDownstreamMethodUnimplemented
                                ? "DownstreamMethodUnimplemented"
                                : isVirtualDownstreamArtifact
                                    ? "VirtualDownstreamContractArtifact"
                                    : isDownstreamUnavailable
                                        ? "DownstreamUnavailable"
                                        : isSchemaGap
                                            ? "SchemaProvisioningGap"
                                            : isServiceRegistrationGap
                                                ? "ServiceRegistrationGap"
                                                : "ApplicationUnhandledError";

                        string attributedField = plan.TargetField;
                        string attributedSeedValue = plan.SeedValue;
                        string? causalAttribution = null;
                        bool baselineAlwaysFails = false;

                        if (string.Equals(cause, "ApplicationUnhandledError", StringComparison.Ordinal))
                        {
                            if (IsOwnerBaselineFailed5xxEndpoint(context.HostContext, endpoint.EndpointId))
                            {
                                baselineAlwaysFails = true;
                                attributedField = "BaselineControl";
                                attributedSeedValue = "(owner-baseline-5xx)";
                                causalAttribution = "OwnerBaselineAlwaysFails";
                            }
                            else if (plan.JsonBody is not null && baselineContext is not null)
                            {
                                (CausalAttributionResult attribution, BaselineProbeOutcome baselineOutcome, int extraProbes) =
                                    await ResolveCausalAttributionAsync(
                                            context,
                                            endpoint,
                                            baselineContext,
                                            cachedBaselineOutcome,
                                            plan,
                                            statusCode: 500,
                                            exceptionTypeName: ex.GetType().Name,
                                            responseBody: ex.Message,
                                            probeDiagnostics: $"ServerException={ex.GetType().Name}: {ex.Message}",
                                            effectiveLogger,
                                            cancellationToken)
                                        .ConfigureAwait(false);
                                cachedBaselineOutcome = baselineOutcome;
                                probesExecuted += extraProbes;
                                attributedField = attribution.TargetField;
                                attributedSeedValue = attribution.SeedValue;
                                causalAttribution = attribution.AttributionTag;
                                if (string.Equals(causalAttribution, "UnmutatedBaselineCrashed", StringComparison.OrdinalIgnoreCase))
                                {
                                    baselineAlwaysFails = true;
                                }
                            }
                            else if (plan.JsonBody is null)
                            {
                                (bool queryBaselineCrashed, BaselineProbeOutcome queryBaselineOutcome, int extraProbes) =
                                    await CheckBodylessBaselineFailureAsync(
                                            context,
                                            endpoint,
                                            cachedBaselineOutcome,
                                            statusCode: 500,
                                            exceptionTypeName: ex.GetType().Name,
                                            responseBody: ex.Message,
                                            probeDiagnostics: $"ServerException={ex.GetType().Name}: {ex.Message}",
                                            effectiveLogger,
                                            cancellationToken)
                                        .ConfigureAwait(false);
                                cachedBaselineOutcome = queryBaselineOutcome;
                                probesExecuted += extraProbes;
                                if (queryBaselineCrashed)
                                {
                                    baselineAlwaysFails = true;
                                    attributedField = "BaselineControl";
                                    attributedSeedValue = "(unmutated-baseline)";
                                    causalAttribution = "OwnerBaselineAlwaysFails";
                                }
                            }
                        }

                        string causalSegment = string.IsNullOrWhiteSpace(causalAttribution)
                            ? string.Empty
                            : $"; CausalAttribution={causalAttribution}";
                        string baselineFlagSegment = baselineAlwaysFails ? "; BaselineAlwaysFails=True" : string.Empty;

                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC307,
                            Severity = (isDownstreamSandboxFault || isVirtualDownstreamArtifact || isDownstreamUnavailable || isSchemaGap)
                                ? MSecuritySeverity.Info
                                : isServiceRegistrationGap
                                    ? MSecuritySeverity.Low
                                    : isDownstreamMethodUnimplemented
                                        ? MSecuritySeverity.Medium
                                        : endpoint.EndpointAuth.HasAllowAnonymous
                                            ? MSecuritySeverity.High
                                            : MSecuritySeverity.Medium,
                            OwaspApiCategory = "API8:2023",
                            OwaspTop10Category = "A10:2025",
                            CweId = "CWE-755",
                            EndpointId = endpoint.EndpointId,
                            LocationType = endpoint.Transport.ControllerTypeName ?? nameof(BranchGuidedFuzzSimulationModule),
                            LocationMember = endpoint.Transport.ActionMethodName ?? attributedField,
                            Message = isDownstreamSandboxFault
                                ? $"{endpoint.EndpointId}: downstream HTTP service failure (sandbox-blocked) propagated as unhandled {ex.GetType().Name} instead of 502 Bad Gateway / 503 Service Unavailable (seed {attributedField}='{attributedSeedValue}')."
                                : isDownstreamMethodUnimplemented
                                ? $"{endpoint.EndpointId}: Downstream gRPC method is unimplemented (StatusCode=Unimplemented), causing HTTP 500 instead of 501/503."
                                : isVirtualDownstreamArtifact
                                    ? $"{endpoint.EndpointId}: virtual gRPC downstream stub reply triggered a contract-parsing exception ({ex.GetType().Name}) on IL branch-seeded probe; artifact of synthetic downstream payload."
                                    : isDownstreamUnavailable
                                        ? $"{endpoint.EndpointId}: downstream dependency unavailable ({ex.GetType().Name}) during IL branch-seeded probe."
                                        : isSchemaGap
                                            ? $"{endpoint.EndpointId}: database schema provisioning gap — missing object '{missingLabel}' ({ex.GetType().Name})."
                                            : isServiceRegistrationGap
                                                ? $"{endpoint.EndpointId}: DI/module service registration gap — missing service '{missingServiceLabel}'{disabledFlagsClause} ({ex.GetType().Name}; configuration/module-mode defect, not an input-validation crash)."
                                                : baselineAlwaysFails
                                                    ? $"{endpoint.EndpointId}: fails on valid owner baseline with HTTP 500 regardless of branch input ({ex.GetType().Name})."
                                                    : $"{endpoint.EndpointId}: IL branch-seeded payload ({attributedField}='{attributedSeedValue}') caused an unhandled server exception ({ex.GetType().Name}).",
                            Evidence =
                                $"ProbeUrl={plan.Url}; Cause={cause}{baselineFlagSegment}{(isSchemaGap ? $"; MissingObject={missingLabel}" : string.Empty)}{diGapSegment}; Field={attributedField}; SeedValue={attributedSeedValue}; SeedKind={plan.SeedKind}{causalSegment}; Exception={ex.GetType().FullName}: {ex.Message}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });
                    }
                }
            }
        }

        effectiveLogger.LogInformation(
            "[BranchGuidedFuzzSimulationModule] Inspected {EndpointCount} endpoints; executed {Probes} IL branch-seeded probes; emitted {Findings} MSEC307 findings.",
            context.Graph.Endpoints.Count,
            probesExecuted,
            findings.Count);

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            OracleVerifications = oracleVerifications
        };
    }

    private static (IReadOnlyList<BranchProbePlan> Plans, BaselineBodyContext? BaselineContext) BuildProbePlans(
        MApiSecurityEndpointNode endpoint,
        EndpointBranchSeedCorpus corpus,
        int maxPerEndpoint)
    {
        List<BranchProbePlan> plans = [];
        BaselineBodyContext? baselineContext = null;
        string baseUrl = MaterializeRoute(endpoint.Transport.RouteTemplate);
        string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
        bool supportsBody = verb is "POST" or "PUT" or "PATCH";

        // A. Query / Route parameter branch seeds
        List<MApiParameterDescriptor> queryParams = endpoint.Transport.Parameters
            .Where(static p => string.Equals(p.Source, "Query", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (MApiParameterDescriptor qp in queryParams)
        {
            if (plans.Count >= maxPerEndpoint)
            {
                break;
            }

            if (corpus.EnumSeedsByField.TryGetValue(qp.Name, out IReadOnlyList<string>? enumValues))
            {
                foreach (string ev in enumValues.Take(3))
                {
                    if (plans.Count >= maxPerEndpoint)
                    {
                        break;
                    }

                    plans.Add(new BranchProbePlan(
                        AppendQuery(baseUrl, qp.Name, ev),
                        null,
                        qp.Name,
                        ev,
                        "EnumQuery"));
                }
            }

            if (IsStringType(qp.TypeName))
            {
                foreach (string seed in corpus.StringSeeds.Take(4))
                {
                    if (plans.Count >= maxPerEndpoint)
                    {
                        break;
                    }

                    plans.Add(new BranchProbePlan(
                        AppendQuery(baseUrl, qp.Name, seed),
                        null,
                        qp.Name,
                        seed,
                        "IlStringQuery"));
                }
            }
            else if (IsIntegralType(qp.TypeName))
            {
                foreach (long num in corpus.NumericSeeds.Take(4))
                {
                    if (plans.Count >= maxPerEndpoint)
                    {
                        break;
                    }

                    string raw = num.ToString(CultureInfo.InvariantCulture);
                    plans.Add(new BranchProbePlan(
                        AppendQuery(baseUrl, qp.Name, raw),
                        null,
                        qp.Name,
                        raw,
                        "IlNumericQuery"));
                }
            }
        }

        // B. JSON Body DTO property branch seeds
        if (supportsBody && !string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                PropertyInfo[] writableProps = bodyType
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(static p => p.CanWrite && p.GetIndexParameters().Length == 0)
                    .ToArray();

                JsonObject baseline = BuildBaselineJsonObject(writableProps, endpoint.ValidationAndStorage.FieldConstraints);
                List<(string PropertyName, string JsonKey)> stringFields = [];
                foreach (PropertyInfo prop in writableProps)
                {
                    Type unwrappedProp = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    if (unwrappedProp == typeof(string))
                    {
                        stringFields.Add((prop.Name, ToCamelCase(prop.Name)));
                    }
                }

                baselineContext = new BaselineBodyContext(baseUrl, baseline, stringFields);

                foreach (PropertyInfo prop in writableProps)
                {
                    if (plans.Count >= maxPerEndpoint)
                    {
                        break;
                    }

                    Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;

                    if (unwrapped.IsEnum && corpus.EnumSeedsByField.TryGetValue(prop.Name, out IReadOnlyList<string>? enumNames))
                    {
                        foreach (string ev in enumNames.Take(2))
                        {
                            if (plans.Count >= maxPerEndpoint)
                            {
                                break;
                            }

                            JsonObject mutated = CloneJsonObject(baseline);
                            mutated[ToCamelCase(prop.Name)] = ev;
                            plans.Add(new BranchProbePlan(baseUrl, mutated.ToJsonString(), prop.Name, ev, "EnumBody"));
                        }
                    }
                    else if (unwrapped == typeof(string))
                    {
                        foreach (string seed in corpus.StringSeeds.Take(4))
                        {
                            if (plans.Count >= maxPerEndpoint)
                            {
                                break;
                            }

                            JsonObject mutated = CloneJsonObject(baseline);
                            mutated[ToCamelCase(prop.Name)] = seed;
                            plans.Add(new BranchProbePlan(baseUrl, mutated.ToJsonString(), prop.Name, seed, "IlStringBody"));
                        }
                    }
                    else if (unwrapped == typeof(int) || unwrapped == typeof(long) || unwrapped == typeof(short))
                    {
                        foreach (long num in corpus.NumericSeeds.Take(3))
                        {
                            if (plans.Count >= maxPerEndpoint)
                            {
                                break;
                            }

                            JsonObject mutated = CloneJsonObject(baseline);
                            mutated[ToCamelCase(prop.Name)] = num;
                            plans.Add(new BranchProbePlan(
                                baseUrl,
                                mutated.ToJsonString(),
                                prop.Name,
                                num.ToString(CultureInfo.InvariantCulture),
                                "IlNumericBody"));
                        }
                    }
                    else if (unwrapped == typeof(decimal) || unwrapped == typeof(double) || unwrapped == typeof(float))
                    {
                        IEnumerable<double> candidates = corpus.DecimalSeeds
                            .Concat(corpus.NumericSeeds.Select(static n => (double)n))
                            .Distinct()
                            .Take(3);

                        foreach (double num in candidates)
                        {
                            if (plans.Count >= maxPerEndpoint)
                            {
                                break;
                            }

                            JsonObject mutated = CloneJsonObject(baseline);
                            mutated[ToCamelCase(prop.Name)] = num;
                            plans.Add(new BranchProbePlan(
                                baseUrl,
                                mutated.ToJsonString(),
                                prop.Name,
                                num.ToString(CultureInfo.InvariantCulture),
                                "IlDecimalBody"));
                        }
                    }
                }
            }
        }

        return (plans, baselineContext);
    }

    private static async Task<(CausalAttributionResult Attribution, BaselineProbeOutcome BaselineOutcome, int ExtraProbes)>
        ResolveCausalAttributionAsync(
            SecurityScenarioContext context,
            MApiSecurityEndpointNode endpoint,
            BaselineBodyContext baselineContext,
            BaselineProbeOutcome? cachedBaseline,
            BranchProbePlan plan,
            int statusCode,
            string? exceptionTypeName,
            string responseBody,
            string? probeDiagnostics,
            ILogger logger,
            CancellationToken cancellationToken)
    {
        int extraProbes = 0;
        BaselineProbeOutcome baselineOutcome;

        if (cachedBaseline is not null)
        {
            baselineOutcome = cachedBaseline;
        }
        else
        {
            baselineOutcome = await ProbeUnmutatedBaselineAsync(
                    context,
                    endpoint,
                    baselineContext,
                    logger,
                    cancellationToken)
                .ConfigureAwait(false);
            extraProbes++;
        }

        if (!baselineOutcome.Crashed)
        {
            return (new CausalAttributionResult(plan.TargetField, plan.SeedValue, null), baselineOutcome, extraProbes);
        }

        string? probeExType = ExtractExceptionShortName(probeDiagnostics, exceptionTypeName);
        string? baselineExType = ExtractExceptionShortName(baselineOutcome.Diagnostics, baselineOutcome.ExceptionTypeName);
        string probeSig = ValidationCoverageRunner.ComputeFailureSignature(statusCode, probeExType, responseBody, logger);
        string baselineSig = ValidationCoverageRunner.ComputeFailureSignature(
            baselineOutcome.StatusCode,
            baselineExType,
            baselineOutcome.ResponseBody,
            logger);

        bool sameRootCause = (!string.IsNullOrWhiteSpace(probeExType) && !string.IsNullOrWhiteSpace(baselineExType))
            ? string.Equals(probeExType, baselineExType, StringComparison.OrdinalIgnoreCase)
            : string.Equals(probeSig, baselineSig, StringComparison.OrdinalIgnoreCase);

        if (!sameRootCause)
        {
            return (new CausalAttributionResult(plan.TargetField, plan.SeedValue, null), baselineOutcome, extraProbes);
        }

        // Unmutated baseline itself crashed with the same root cause — do NOT blame an unrelated mutated field.
        // Run fast generic single-field ablation over the baseline's string fields to isolate the true causal field.
        string[] candidates = OrderAblationCandidates(probeDiagnostics, responseBody);
        foreach ((string propertyName, string jsonKey) in baselineContext.StringFields)
        {
            string originalValue = baselineContext.BaselineJson[jsonKey]?.ToString() ?? "valid-sample-value";
            foreach (string candidate in candidates)
            {
                if (string.Equals(originalValue, candidate, StringComparison.Ordinal))
                {
                    continue;
                }

                JsonObject ablated = CloneJsonObject(baselineContext.BaselineJson);
                ablated[jsonKey] = candidate;
                BranchProbePlan ablationPlan = new(
                    baselineContext.BaseUrl,
                    ablated.ToJsonString(),
                    propertyName,
                    candidate,
                    "BaselineAblation");

                extraProbes++;
                try
                {
                    using HttpRequestMessage ablationRequest = await BuildRequestAsync(
                            context,
                            endpoint,
                            ablationPlan,
                            cancellationToken)
                        .ConfigureAwait(false);
                    (HttpResponseMessage? maybeAblationResponse, bool ablationTimedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            ablationRequest,
                            context.HostContext,
                            endpoint.EndpointId,
                            MSecurityRuleIds.MSEC307,
                            "AuthorizedOwner",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: logger)
                        .ConfigureAwait(false);
                    if (ablationTimedOut || maybeAblationResponse is null)
                    {
                        break;
                    }

                    using HttpResponseMessage ablationResponse = maybeAblationResponse;

                    if ((int)ablationResponse.StatusCode < 500)
                    {
                        logger.LogInformation(
                            "[BranchGuidedFuzzSimulationModule] Baseline ablation on {EndpointId} isolated causal field '{Field}' (substituting '{Candidate}' resolved HTTP 5xx; suppressed misattribution to '{OriginalField}').",
                            endpoint.EndpointId,
                            propertyName,
                            candidate,
                            plan.TargetField);
                        return (
                            new CausalAttributionResult(propertyName, originalValue, "VerifiedByBaselineAblation"),
                            baselineOutcome,
                            extraProbes);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[BranchGuidedFuzzSimulationModule] Ablation candidate for {EndpointId} field '{Field}' still threw {ExceptionType}: {Message}",
                        endpoint.EndpointId,
                        propertyName,
                        ex.GetType().Name,
                        ex.Message);
                }
            }
        }

        logger.LogInformation(
            "[BranchGuidedFuzzSimulationModule] Unmutated baseline on {EndpointId} crashed with the same signature and ablation did not isolate a single field; attributing to BaselinePayload instead of '{OriginalField}'.",
            endpoint.EndpointId,
            plan.TargetField);

        return (
            new CausalAttributionResult("BaselinePayload", "(unmutated-baseline)", "UnmutatedBaselineCrashed"),
            baselineOutcome,
            extraProbes);
    }

    private static bool IsOwnerBaselineFailed5xxEndpoint(
        ISecurityTestHostContext hostContext,
        string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)
            || !hostContext.Properties.TryGetValue(SimulationPropertyKeys.OwnerBaselineFailed5xxRoutes, out object? raw)
            || raw is null)
        {
            return false;
        }

        if (raw is IReadOnlySet<string> roSet)
        {
            return roSet.Contains(endpointId);
        }

        if (raw is ISet<string> set)
        {
            return set.Contains(endpointId);
        }

        if (raw is IReadOnlyDictionary<string, string> dict)
        {
            return dict.ContainsKey(endpointId);
        }

        if (raw is IEnumerable<string> enumerable)
        {
            return enumerable.Any(e => string.Equals(e, endpointId, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static async Task<(bool BaselineAlwaysFails, BaselineProbeOutcome BaselineOutcome, int ExtraProbes)>
        CheckBodylessBaselineFailureAsync(
            SecurityScenarioContext context,
            MApiSecurityEndpointNode endpoint,
            BaselineProbeOutcome? cachedBaseline,
            int statusCode,
            string? exceptionTypeName,
            string responseBody,
            string? probeDiagnostics,
            ILogger logger,
            CancellationToken cancellationToken)
    {
        int extraProbes = 0;
        BaselineProbeOutcome baselineOutcome;

        if (cachedBaseline is not null)
        {
            baselineOutcome = cachedBaseline;
        }
        else
        {
            FluentValidationBoundaryExtractor boundaryExtractor = new();
            IReadOnlyDictionary<string, IReadOnlyList<string>>? seededResourceIds =
                context.HostContext.Properties.TryGetValue(SimulationPropertyKeys.SeededResourceIds, out object? rawRes)
                && rawRes is IReadOnlyDictionary<string, IReadOnlyList<string>> typedRes
                    ? typedRes
                    : null;
            string baselineUrl = boundaryExtractor.BuildBaselineRequestPathAndQuery(
                endpoint,
                seededResourceIds,
                context.SeededEntityIds);
            string baselineProbeId = MiddlewareLifecycleProbe.CreateProbeId();
            BranchProbePlan baselinePlan = new(
                baselineUrl,
                JsonBody: null,
                TargetField: "BaselineControl",
                SeedValue: "(unmutated-baseline)",
                SeedKind: "Baseline");

            extraProbes++;
            try
            {
                using HttpRequestMessage baselineRequest = await BuildRequestAsync(
                        context,
                        endpoint,
                        baselinePlan,
                        cancellationToken)
                    .ConfigureAwait(false);
                baselineRequest.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, baselineProbeId);

                (HttpResponseMessage? maybeResponse, bool baseTimedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        context.Client,
                        baselineRequest,
                        context.HostContext,
                        endpoint.EndpointId,
                        MSecurityRuleIds.MSEC307,
                        "AuthorizedOwner",
                        timeoutOverride: null,
                        outerCancellationToken: cancellationToken,
                        logger: logger)
                    .ConfigureAwait(false);
                if (baseTimedOut || maybeResponse is null)
                {
                    return (false, new BaselineProbeOutcome(false, 0, null, string.Empty, null), extraProbes);
                }

                using HttpResponseMessage response = maybeResponse;
                int baseStatus = (int)response.StatusCode;
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                string? diagnostics = baseStatus >= 500
                    ? MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, baselineProbeId)
                    : null;
                baselineOutcome = new BaselineProbeOutcome(baseStatus >= 500, baseStatus, null, body, diagnostics);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[BranchGuidedFuzzSimulationModule] Unmutated GET/query baseline probe threw {ExceptionType} on {EndpointId}: {Message}",
                    ex.GetType().Name,
                    endpoint.EndpointId,
                    ex.Message);
                string? diagnostics = MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, baselineProbeId)
                    ?? $"ServerException={ex.GetType().Name}: {ex.Message}";
                baselineOutcome = new BaselineProbeOutcome(true, 500, ex.GetType().Name, ex.Message, diagnostics);
            }
        }

        if (!baselineOutcome.Crashed)
        {
            return (false, baselineOutcome, extraProbes);
        }

        string? probeExType = ExtractExceptionShortName(probeDiagnostics, exceptionTypeName);
        string? baselineExType = ExtractExceptionShortName(baselineOutcome.Diagnostics, baselineOutcome.ExceptionTypeName);
        string probeSig = ValidationCoverageRunner.ComputeFailureSignature(statusCode, probeExType, responseBody, logger);
        string baselineSig = ValidationCoverageRunner.ComputeFailureSignature(
            baselineOutcome.StatusCode,
            baselineExType,
            baselineOutcome.ResponseBody,
            logger);

        bool sameRootCause = (!string.IsNullOrWhiteSpace(probeExType) && !string.IsNullOrWhiteSpace(baselineExType))
            ? string.Equals(probeExType, baselineExType, StringComparison.OrdinalIgnoreCase)
            : string.Equals(probeSig, baselineSig, StringComparison.OrdinalIgnoreCase);

        return (sameRootCause, baselineOutcome, extraProbes);
    }

    private static async Task<BaselineProbeOutcome> ProbeUnmutatedBaselineAsync(
        SecurityScenarioContext context,
        MApiSecurityEndpointNode endpoint,
        BaselineBodyContext baselineContext,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string baselineProbeId = MiddlewareLifecycleProbe.CreateProbeId();
        BranchProbePlan baselinePlan = new(
            baselineContext.BaseUrl,
            baselineContext.BaselineJson.ToJsonString(),
            "BaselinePayload",
            "(unmutated-baseline)",
            "Baseline");

        try
        {
            using HttpRequestMessage baselineRequest = await BuildRequestAsync(
                    context,
                    endpoint,
                    baselinePlan,
                    cancellationToken)
                .ConfigureAwait(false);
            baselineRequest.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, baselineProbeId);

            (HttpResponseMessage? maybeResponse, bool baseTimedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    context.Client,
                    baselineRequest,
                    context.HostContext,
                    endpoint.EndpointId,
                    MSecurityRuleIds.MSEC307,
                    "AuthorizedOwner",
                    timeoutOverride: null,
                    outerCancellationToken: cancellationToken,
                    logger: logger)
                .ConfigureAwait(false);
            if (baseTimedOut || maybeResponse is null)
            {
                return new BaselineProbeOutcome(false, 0, null, string.Empty, null);
            }

            using HttpResponseMessage response = maybeResponse;
            int statusCode = (int)response.StatusCode;
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string? diagnostics = statusCode >= 500
                ? MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, baselineProbeId)
                : null;
            return new BaselineProbeOutcome(statusCode >= 500, statusCode, null, body, diagnostics);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[BranchGuidedFuzzSimulationModule] Unmutated baseline probe threw {ExceptionType} on {EndpointId}: {Message}",
                ex.GetType().Name,
                endpoint.EndpointId,
                ex.Message);
            string? diagnostics = MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, baselineProbeId)
                ?? $"ServerException={ex.GetType().Name}: {ex.Message}";
            return new BaselineProbeOutcome(true, 500, ex.GetType().Name, ex.Message, diagnostics);
        }
    }

    private static string[] OrderAblationCandidates(string? diagnostics, string? responseBody)
    {
        string combined = $"{diagnostics} {responseBody}";
        if (combined.Contains("Guid", StringComparison.OrdinalIgnoreCase))
        {
            return ["11111111-1111-1111-1111-111111111111", "dGVzdA==", "{}", "1", string.Empty];
        }

        if (combined.Contains("Json", StringComparison.OrdinalIgnoreCase))
        {
            return ["{}", "dGVzdA==", "11111111-1111-1111-1111-111111111111", "1", string.Empty];
        }

        return DefaultAblationCandidates;
    }

    private static string? ExtractExceptionShortName(string? diagnostics, string? fallbackTypeName)
    {
        if (!string.IsNullOrWhiteSpace(diagnostics))
        {
            const string marker = "ServerException=";
            int idx = diagnostics.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string rest = diagnostics[(idx + marker.Length)..].Trim();
                int endIdx = rest.IndexOfAny([':', ';', '\r', '\n']);
                string token = (endIdx >= 0 ? rest[..endIdx] : rest).Trim();
                int dotIdx = token.LastIndexOf('.');
                string shortName = dotIdx >= 0 ? token[(dotIdx + 1)..] : token;
                if (!string.IsNullOrWhiteSpace(shortName))
                {
                    return shortName;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackTypeName))
        {
            int dotIdx = fallbackTypeName.LastIndexOf('.');
            return dotIdx >= 0 ? fallbackTypeName[(dotIdx + 1)..].Trim() : fallbackTypeName.Trim();
        }

        return null;
    }

    private static JsonObject BuildBaselineJsonObject(
        PropertyInfo[] properties,
        IReadOnlyList<MFieldConstraintDescriptor> constraints)
    {
        Dictionary<string, MFieldConstraintDescriptor> byField = constraints
            .GroupBy(static c => c.FieldPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        JsonObject obj = new();
        foreach (PropertyInfo prop in properties)
        {
            Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            string jsonKey = ToCamelCase(prop.Name);

            if (unwrapped == typeof(string))
            {
                if (prop.Name.Contains("Email", StringComparison.OrdinalIgnoreCase)
                    || (byField.TryGetValue(prop.Name, out MFieldConstraintDescriptor? fc) && fc.IsEmail))
                {
                    obj[jsonKey] = "branchprobe@example.com";
                }
                else if (prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
                {
                    obj[jsonKey] = "11111111-1111-1111-1111-111111111111";
                }
                else
                {
                    obj[jsonKey] = "valid-sample-value";
                }
            }
            else if (unwrapped == typeof(Guid))
            {
                obj[jsonKey] = "11111111-1111-1111-1111-111111111111";
            }
            else if (unwrapped == typeof(bool))
            {
                obj[jsonKey] = true;
            }
            else if (unwrapped == typeof(int) || unwrapped == typeof(long) || unwrapped == typeof(short))
            {
                obj[jsonKey] = 1;
            }
            else if (unwrapped == typeof(decimal) || unwrapped == typeof(double) || unwrapped == typeof(float))
            {
                obj[jsonKey] = 10.0;
            }
            else if (unwrapped == typeof(DateTime) || unwrapped == typeof(DateTimeOffset))
            {
                obj[jsonKey] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            }
        }

        return obj;
    }

    private static async Task<HttpRequestMessage> BuildRequestAsync(
        SecurityScenarioContext context,
        MApiSecurityEndpointNode endpoint,
        BranchProbePlan plan,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage request = new(new HttpMethod(endpoint.Transport.HttpMethod), plan.Url);
        if (plan.JsonBody is not null)
        {
            request.Content = new StringContent(plan.JsonBody, Encoding.UTF8, "application/json");
        }

        if (context.AuthAdapter is not null && context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner))
        {
            SecurityAuthEnvelope envelope = await context.AuthAdapter
                .AuthenticateAsync(
                    new SecurityPersonaAuthRequest
                    {
                        Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                        Endpoint = endpoint,
                        HostServices = context.HostContext.Services,
                        TenantId = "tenant-a",
                        HeaderTenantId = "tenant-a",
                        UserId = "user-a",
                        HttpClient = context.Client
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (envelope.IsSupported)
            {
                envelope.ApplyTo(request);
            }
        }

        return request;
    }

    private static string MaterializeRoute(string? routeTemplate)
    {
        string template = string.IsNullOrWhiteSpace(routeTemplate) ? "/" : routeTemplate;
        if (!template.StartsWith('/'))
        {
            template = "/" + template;
        }

        return RoutePlaceholderRegex.Replace(template, match =>
        {
            string paramName = match.Groups[2].Value;
            string constraint = match.Groups[3].Value;
            if (string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase)
                || constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase)
                || constraint.Contains("int", StringComparison.OrdinalIgnoreCase)
                || constraint.Contains("long", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }

            return "11111111-1111-1111-1111-111111111111";
        });
    }

    private static string AppendQuery(string baseUrl, string key, string value)
    {
        string separator = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{baseUrl}{separator}{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
    }

    private static bool IsStringType(string? typeName)
        => string.Equals(typeName, typeof(string).FullName, StringComparison.Ordinal);

    private static bool IsIntegralType(string? typeName)
        => !string.IsNullOrWhiteSpace(typeName)
            && (typeName.Contains("System.Int32", StringComparison.Ordinal)
                || typeName.Contains("System.Int64", StringComparison.Ordinal)
                || typeName.Contains("System.Int16", StringComparison.Ordinal));

    private static bool ContainsStackTrace(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        foreach (string marker in StackTraceMarkers)
        {
            if (body.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static int GetOutboundHttpCount(ISecurityTestHostContext hostContext)
        => RuntimeFailureClassifier.GetBlockedOutboundHttpCount(hostContext);

    private static JsonObject CloneJsonObject(JsonObject source)
        => JsonNode.Parse(source.ToJsonString())?.AsObject() ?? new JsonObject();

    private static string ToCamelCase(string name)
        => string.IsNullOrEmpty(name) || char.IsLower(name[0])
            ? name
            : char.ToLowerInvariant(name[0]) + name[1..];

    private sealed record BranchProbePlan(
        string Url,
        string? JsonBody,
        string TargetField,
        string SeedValue,
        string SeedKind);

    private sealed record BaselineBodyContext(
        string BaseUrl,
        JsonObject BaselineJson,
        IReadOnlyList<(string PropertyName, string JsonKey)> StringFields);

    private sealed record BaselineProbeOutcome(
        bool Crashed,
        int StatusCode,
        string? ExceptionTypeName,
        string ResponseBody,
        string? Diagnostics);

    private sealed record CausalAttributionResult(
        string TargetField,
        string SeedValue,
        string? AttributionTag);
}
