using System.Diagnostics;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Continuous coverage-guided grey-box fuzzing engine (<c>MSEC307</c>) inspired by AFL/LibFuzzer.
/// Combines explicit per-request branch-hit tracking (<see cref="SecurityBranchCoverageTracker"/>) with
/// zero-instrumentation behavioral coverage (HTTP status, response structure/error-code hash, exception type)
/// to evolve a corpus of mutated inputs that progressively penetrate nested <c>if</c>/<c>else</c>/<c>switch</c> branches
/// across single or multi-field combinations until the iteration or wall-clock time budget expires.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class CoverageGuidedFuzzEngine(
    MuonroiSecurityTestOptions? options = null,
    ILogger<CoverageGuidedFuzzEngine>? logger = null) : ISecurityDeepSimulationModule
{
    private const int MaxCorpusEntriesPerEndpoint = 64;

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly Regex GuidOrNumberNormalizationRegex = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|\b\d{3,}\b",
        RegexOptions.Compiled);

    private static readonly string[] HavocStringDictionary =
    [
        string.Empty,
        "   ",
        "' OR 1=1; -- \" \\ \0\r\n",
        "<script>alert(1)</script>\u202E../../etc/passwd",
        "{{1337*7331}}",
        "admin",
        "true",
        "false",
        "-1",
        "0",
        "999999999",
        new string('A', 2048)
    ];

    private static readonly long[] HavocNumberDictionary =
    [
        0L, 1L, -1L, -2L, 2L, 100L, -100L, short.MaxValue, int.MaxValue, int.MinValue
    ];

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

    private static readonly string[] SafeAblationCandidates =
    [
        "dGVzdA==",
        "11111111-1111-1111-1111-111111111111",
        "{}",
        "1",
        string.Empty
    ];

    private readonly FluentValidationBoundaryExtractor _boundaryExtractor = new();
    private readonly IlBranchSeedExtractor _ilExtractor = new();

    /// <inheritdoc />
    public string Name => nameof(CoverageGuidedFuzzEngine);

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        MuonroiSecurityTestOptions effectiveOptions = options
            ?? context.HostContext.Services.GetService<MuonroiSecurityTestOptions>()
            ?? new MuonroiSecurityTestOptions();

        ulong seed = SimulationSeedResolver.ResolveForModule(context.HostContext, effectiveOptions);

        if (!effectiveOptions.EnableCoverageGuidedFuzzing || effectiveOptions.MaxCoverageFuzzIterations <= 0)
        {
            return new SecurityDeepSimulationModuleResult
            {
                SimulationSeed = seed
            };
        }

        ILogger effectiveLogger = logger
            ?? context.HostContext.Services.GetService<ILogger<CoverageGuidedFuzzEngine>>()
            ?? (ILogger)NullLogger<CoverageGuidedFuzzEngine>.Instance;

        string environmentName = context.HostContext.Services.GetService<IHostEnvironment>()?.EnvironmentName
            ?? context.Graph.Posture.EnvironmentName
            ?? "Production";
        bool isDevelopment = string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);

        TimeSpan timeBudget = effectiveOptions.SimulationTimeBudget > TimeSpan.Zero
            ? effectiveOptions.SimulationTimeBudget
            : TimeSpan.FromMinutes(15);

        int maxIterations = Math.Max(1, effectiveOptions.MaxCoverageFuzzIterations);
        ulong prng = seed ^ 0x517CC1B727220A95UL;

        IReadOnlyDictionary<string, EndpointBranchSeedCorpus> branchSeeds = GetOrExtractBranchSeeds(context);

        List<EndpointFuzzTarget> targets = BuildFuzzTargets(context, branchSeeds);
        if (targets.Count == 0)
        {
            return new SecurityDeepSimulationModuleResult
            {
                SimulationSeed = seed
            };
        }

        List<MSecurityFinding> findings = [];
        List<SecurityOracleVerificationRecord> oracleVerifications = [];
        HashSet<string> reportedCrashKeys = new(StringComparer.OrdinalIgnoreCase);
        Stopwatch totalStopwatch = Stopwatch.StartNew();
        int probesExecuted = 0;
        int totalEdgesDiscovered = 0;

        for (int iteration = 0; iteration < maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (totalStopwatch.Elapsed >= timeBudget)
            {
                break;
            }

            if (effectiveOptions.MaxSimulationWorkingSetMb > 0
                && (iteration % 32) == 0
                && ExceedsMemoryLimit(effectiveOptions.MaxSimulationWorkingSetMb, effectiveLogger, iteration))
            {
                break;
            }

            EndpointFuzzTarget target = targets[iteration % targets.Count];
            if (reportedCrashKeys.Contains(target.Endpoint.EndpointId)
                || SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, target.Endpoint.EndpointId))
            {
                continue;
            }

            CorpusSeed parent = SelectWeightedSeed(target.Corpus, ref prng);
            CorpusSeed mutated = MutateSeed(target, parent, ref prng);

            probesExecuted++;
            Stopwatch reqSw = Stopwatch.StartNew();
            int outboundBefore = 0;
            long virtualGrpcBefore = 0L;
            bool sendAttempted = false;
            string probeId = MiddlewareLifecycleProbe.CreateProbeId();
            using Activity fuzzActivity = new Activity("Muonroi.CoverageFuzzProbe")
                .SetIdFormat(ActivityIdFormat.W3C)
                .Start();
            string probeTraceId = fuzzActivity.TraceId.ToString();
            int statusCode = 0;
            string responseBody = string.Empty;
            string? exceptionTypeName = null;
            string? exceptionMessage = null;
            IReadOnlyList<int> hitBranches = [];

            using (SecurityProbeCorrelationContext.BeginScope(probeId, probeTraceId, target.Endpoint.EndpointId, "AuthorizedOwner"))
            using (SecurityBranchCoverageTracker.SecurityBranchCoverageScope branchScope = SecurityBranchCoverageTracker.BeginScope())
            {
                try
                {
                    using HttpRequestMessage request = await BuildRequestAsync(
                            context,
                            target.Endpoint,
                            mutated,
                            cancellationToken)
                        .ConfigureAwait(false);
                    request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, probeId);
                    request.Headers.Remove("X-Correlation-Id");
                    request.Headers.TryAddWithoutValidation("X-Correlation-Id", probeId);
                    if (!string.IsNullOrWhiteSpace(fuzzActivity.Id))
                    {
                        request.Headers.Remove("traceparent");
                        request.Headers.TryAddWithoutValidation("traceparent", fuzzActivity.Id);
                    }

                    // Snapshot outbound/virtual gRPC counters strictly around SendAsync (after auth request construction).
                    outboundBefore = GetOutboundHttpCount(context.HostContext);
                    virtualGrpcBefore = RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(context.HostContext);
                    sendAttempted = true;

                    (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            request,
                            context.HostContext,
                            target.Endpoint.EndpointId,
                            MSecurityRuleIds.MSEC307,
                            "AuthorizedOwner",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: effectiveLogger)
                        .ConfigureAwait(false);

                    if (timedOut || maybeResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage response = maybeResponse;

                    statusCode = (int)response.StatusCode;
                    responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogDebug(
                        ex,
                        "[CoverageGuidedFuzzEngine] Unhandled exception on {EndpointId} (iteration {Iteration}): {Message}",
                        target.Endpoint.EndpointId,
                        iteration + 1,
                        ex.Message);
                    statusCode = 500;
                    exceptionTypeName = ex.GetType().Name;
                    exceptionMessage = RuntimeFailureClassifier.CollectExceptionChainText(ex);
                }
                finally
                {
                    reqSw.Stop();
                    hitBranches = branchScope.GetHitBranches();
                }
            }

            // Evaluate coverage expansion (explicit branch IDs + universal behavioral signature)
            bool discoveredNewCoverage = false;
            foreach (int branchId in hitBranches)
            {
                if (target.SeenBranchIds.Add(branchId))
                {
                    discoveredNewCoverage = true;
                    totalEdgesDiscovered++;
                }
            }

            string behavioralEdge = ComputeBehavioralSignature(statusCode, responseBody, exceptionTypeName);
            if (target.SeenBehavioralEdges.Add(behavioralEdge))
            {
                discoveredNewCoverage = true;
                totalEdgesDiscovered++;
            }

            if (discoveredNewCoverage && target.Corpus.Count < MaxCorpusEntriesPerEndpoint)
            {
                target.Corpus.Add(mutated with
                {
                    Energy = Math.Min(16, parent.Energy + 3),
                    Generation = parent.Generation + 1
                });
            }

            bool triggeredCorrelatedDependencyBlock = sendAttempted
                && RuntimeFailureClassifier.HasBlockedOrEscapedOutboundForProbe(
                    context.HostContext,
                    probeId,
                    probeTraceId);
            bool triggeredSandboxOutboundBlock = triggeredCorrelatedDependencyBlock
                || (sendAttempted && GetOutboundHttpCount(context.HostContext) > outboundBefore);
            bool hitVirtualGrpc = sendAttempted
                && RuntimeFailureClassifier.GetVirtualGrpcInterceptCount(context.HostContext) > virtualGrpcBefore;
            IReadOnlyList<Mesh.CapturedGrpcCallRecord> interceptedGrpcCalls = hitVirtualGrpc
                ? RuntimeFailureClassifier.GetVirtualGrpcCallsSince(context.HostContext, virtualGrpcBefore)
                : [];
            bool isCrash = statusCode >= 500 || exceptionTypeName is not null;
            bool leaksStack = !isDevelopment && ContainsStackTrace(responseBody);
            bool isLatencyAnomaly = effectiveOptions.MaxLatencyAnomalyMilliseconds > 0
                && reqSw.ElapsedMilliseconds >= effectiveOptions.MaxLatencyAnomalyMilliseconds;

            if (isCrash && triggeredCorrelatedDependencyBlock)
            {
                if (reportedCrashKeys.Add(target.Endpoint.EndpointId))
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC307,
                        Persona: "AuthorizedOwner",
                        EndpointId: target.Endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: statusCode,
                        Reason: RuntimeFailureClassifier.DependencyBlockedByScanReason,
                        Details: $"ProbeId={probeId}; TraceId={probeTraceId}; MatchedRecordedBlockedOrEscapedOutboundCall=True"));
                }

                continue;
            }

            if (isCrash || leaksStack)
            {
                if (reportedCrashKeys.Add(target.Endpoint.EndpointId))
                {
                    string? probeDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, probeId);
                    string exceptionSegment = string.IsNullOrWhiteSpace(probeDiagnostics)
                        ? string.Empty
                        : $"; {probeDiagnostics}";
                    string combinedDiagnostics = string.IsNullOrWhiteSpace(exceptionMessage)
                        ? (probeDiagnostics ?? string.Empty)
                        : $"{probeDiagnostics} {exceptionTypeName}: {exceptionMessage}";

                    bool isDownstreamSandboxFault = isCrash
                        && (triggeredSandboxOutboundBlock
                            || RuntimeFailureClassifier.ContainsSandboxBlockedDownstreamMarker(responseBody, combinedDiagnostics))
                        && !leaksStack;
                    bool isDownstreamMethodUnimplemented = !isDownstreamSandboxFault
                        && !leaksStack
                        && RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(combinedDiagnostics, responseBody);
                    bool isVirtualDownstreamArtifact = !isDownstreamSandboxFault
                        && !isDownstreamMethodUnimplemented
                        && !leaksStack
                        && RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                            hitVirtualGrpc,
                            statusCode,
                            responseBody,
                            combinedDiagnostics,
                            interceptedGrpcCalls);
                    string? missingObject = null;
                    bool isSchemaGap = !isDownstreamSandboxFault
                        && !isDownstreamMethodUnimplemented
                        && !isVirtualDownstreamArtifact
                        && !leaksStack
                        && RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(responseBody, combinedDiagnostics, out missingObject);
                    bool isDownstreamUnavailable = !isDownstreamSandboxFault
                        && !isDownstreamMethodUnimplemented
                        && !isVirtualDownstreamArtifact
                        && !isSchemaGap
                        && !leaksStack
                        && RuntimeFailureClassifier.IsDownstreamUnavailable(statusCode, responseBody, combinedDiagnostics);
                    string? missingLabel = isSchemaGap
                        ? (string.IsNullOrWhiteSpace(missingObject) ? "unknown" : missingObject)
                        : null;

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
                                        : "ApplicationUnhandledError";

                    string failureDetail = exceptionTypeName is not null
                        ? $"unhandled {exceptionTypeName}: {Truncate(exceptionMessage, 220)}"
                        : $"HTTP {statusCode}";

                    bool escapedUnhandledException = exceptionTypeName is not null;
                    MSecuritySeverity severity = (isDownstreamSandboxFault || isVirtualDownstreamArtifact || isDownstreamUnavailable || isSchemaGap)
                        ? MSecuritySeverity.Info
                        : isDownstreamMethodUnimplemented
                            ? MSecuritySeverity.Medium
                            : (leaksStack || (escapedUnhandledException && target.Endpoint.EndpointAuth.HasAllowAnonymous))
                                ? MSecuritySeverity.High
                                : MSecuritySeverity.Medium;

                    string causalAttributionSegment = string.Empty;
                    if (string.Equals(cause, "ApplicationUnhandledError", StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(mutated.JsonBody)
                        && target.Corpus.Count > 0
                        && !string.IsNullOrWhiteSpace(target.Corpus[0].JsonBody))
                    {
                        (string? attributedField, string? attributionTag, int extraProbes) =
                            await ResolveBaselineCausalAttributionAsync(
                                    context,
                                    target,
                                    statusCode,
                                    exceptionTypeName,
                                    responseBody,
                                    combinedDiagnostics,
                                    effectiveLogger,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        probesExecuted += extraProbes;
                        if (!string.IsNullOrWhiteSpace(attributedField) && !string.IsNullOrWhiteSpace(attributionTag))
                        {
                            causalAttributionSegment = $"; Field={attributedField}; CausalAttribution={attributionTag}";
                        }
                    }

                    string message = isDownstreamSandboxFault
                        ? $"{target.Endpoint.EndpointId}: downstream HTTP service failure (sandbox-blocked) propagated as {failureDetail} instead of 502 Bad Gateway / 503 Service Unavailable."
                        : isDownstreamMethodUnimplemented
                            ? $"{target.Endpoint.EndpointId}: Downstream gRPC method is unimplemented (StatusCode=Unimplemented), causing HTTP {statusCode} instead of 501/503."
                            : isVirtualDownstreamArtifact
                                ? $"{target.Endpoint.EndpointId}: virtual gRPC downstream stub reply triggered a contract-parsing exception ({failureDetail}) during coverage-guided fuzzing; artifact of synthetic downstream payload."
                                : isDownstreamUnavailable
                                    ? $"{target.Endpoint.EndpointId}: graceful downstream dependency unavailability ({failureDetail}) observed during coverage-guided fuzzing; not an unhandled application 500."
                                    : isSchemaGap
                                        ? $"{target.Endpoint.EndpointId}: database schema provisioning gap — missing object '{missingLabel}' caused {failureDetail} (environment/migration gap, not an input-validation or security defect)."
                                        : $"{target.Endpoint.EndpointId}: Coverage-guided fuzzing (gen={mutated.Generation}, iteration={iteration + 1}) reached a failing internal branch ({failureDetail}).";

                    string schemaSegment = isSchemaGap ? $"; MissingObject={missingLabel}" : string.Empty;

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC307,
                        Severity = severity,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = leaksStack ? "CWE-209" : "CWE-755",
                        EndpointId = target.Endpoint.EndpointId,
                        LocationType = target.Endpoint.Transport.ControllerTypeName ?? nameof(CoverageGuidedFuzzEngine),
                        LocationMember = target.Endpoint.Transport.ActionMethodName ?? Name,
                        Message = message,
                        Evidence =
                            $"ProbeId={probeId}; Cause={cause}{schemaSegment}{causalAttributionSegment}; Mutation={mutated.MutationTrace}; Url={mutated.Url}; Body={Truncate(mutated.JsonBody, 260)}; Status={statusCode}; HitBranches={hitBranches.Count}; UniqueEdges={target.SeenBranchIds.Count + target.SeenBehavioralEdges.Count}; LeakedStackTrace={leaksStack}{exceptionSegment}",
                        IsRuntimeFinding = true,
                        IsSuppressedByBaseline = false
                    });
                }
            }
            else if (isLatencyAnomaly && reportedCrashKeys.Add($"{target.Endpoint.EndpointId}|latency"))
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC307,
                    Severity = MSecuritySeverity.Medium,
                    OwaspApiCategory = "API4:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-400",
                    EndpointId = target.Endpoint.EndpointId,
                    LocationType = target.Endpoint.Transport.ControllerTypeName ?? nameof(CoverageGuidedFuzzEngine),
                    LocationMember = target.Endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"{target.Endpoint.EndpointId}: Coverage-guided fuzzing triggered a latency anomaly ({reqSw.ElapsedMilliseconds}ms >= {effectiveOptions.MaxLatencyAnomalyMilliseconds}ms threshold), indicating potential algorithmic or delay DoS.",
                    Evidence =
                        $"ElapsedMs={reqSw.ElapsedMilliseconds}; ThresholdMs={effectiveOptions.MaxLatencyAnomalyMilliseconds}; Mutation={mutated.MutationTrace}; Url={mutated.Url}; Body={Truncate(mutated.JsonBody, 220)}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
            }
        }

        effectiveLogger.LogInformation(
            "[CoverageGuidedFuzzEngine] Executed {Probes} coverage-guided iterations across {Targets} endpoints; discovered {Edges} unique branch/behavioral edges and emitted {Findings} MSEC307 findings.",
            probesExecuted,
            targets.Count,
            totalEdgesDiscovered,
            findings.Count);

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            SimulationSeed = seed,
            OracleVerifications = oracleVerifications
        };
    }

    private IReadOnlyDictionary<string, EndpointBranchSeedCorpus> GetOrExtractBranchSeeds(SecurityScenarioContext context)
    {
        if (context.HostContext.Properties.TryGetValue(IlBranchSeedExtractor.BranchSeedsPropertyKey, out object? raw)
            && raw is IReadOnlyDictionary<string, EndpointBranchSeedCorpus> existing)
        {
            return existing;
        }

        Dictionary<string, EndpointBranchSeedCorpus> extracted = new(StringComparer.OrdinalIgnoreCase);
        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            extracted[endpoint.EndpointId] = _ilExtractor.Extract(endpoint, context.HostContext.Services);
        }

        context.HostContext.Properties[IlBranchSeedExtractor.BranchSeedsPropertyKey] = extracted;
        return extracted;
    }

    private List<EndpointFuzzTarget> BuildFuzzTargets(
        SecurityScenarioContext context,
        IReadOnlyDictionary<string, EndpointBranchSeedCorpus> branchSeeds)
    {
        List<EndpointFuzzTarget> targets = [];

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            string verb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();
            string baseUrl = MaterializeRoute(endpoint.Transport.RouteTemplate);

            List<FuzzFieldSpec> bodyFields = CollectBodyFields(endpoint);
            List<MApiParameterDescriptor> queryParams = endpoint.Transport.Parameters
                .Where(static p => string.Equals(p.Source, "Query", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (bodyFields.Count == 0 && queryParams.Count == 0)
            {
                continue;
            }

            branchSeeds.TryGetValue(endpoint.EndpointId, out EndpointBranchSeedCorpus? ilCorpus);

            string? baselineJson = null;
            if (verb is "POST" or "PUT" or "PATCH" && bodyFields.Count > 0)
            {
                JsonObject baselineObj = _boundaryExtractor.BuildBaselinePayload(endpoint) ?? new JsonObject();
                foreach (FuzzFieldSpec field in bodyFields)
                {
                    if (!baselineObj.ContainsKey(field.JsonKey))
                    {
                        baselineObj[field.JsonKey] = CreateInitialNode(field);
                    }
                }

                baselineJson = baselineObj.ToJsonString();
            }

            Dictionary<string, string> baselineQuery = new(StringComparer.OrdinalIgnoreCase);
            foreach (MApiParameterDescriptor qp in queryParams)
            {
                baselineQuery[qp.Name] = IsNumericType(qp.TypeName) ? "1" : "sample";
            }

            EndpointFuzzTarget target = new(
                endpoint,
                baseUrl,
                bodyFields,
                queryParams,
                ilCorpus);

            target.Corpus.Add(new CorpusSeed(
                Url: AppendQueryDictionary(baseUrl, baselineQuery),
                QueryValues: baselineQuery,
                JsonBody: baselineJson,
                Energy: 4,
                Generation: 0,
                MutationTrace: "Baseline"));

            targets.Add(target);
        }

        return targets;
    }

    private static CorpusSeed SelectWeightedSeed(List<CorpusSeed> corpus, ref ulong prng)
    {
        if (corpus.Count == 1)
        {
            return corpus[0];
        }

        int totalWeight = 0;
        foreach (CorpusSeed seed in corpus)
        {
            totalWeight += Math.Max(1, seed.Energy);
        }

        int pick = (int)(NextRandom(ref prng) % (ulong)Math.Max(1, totalWeight));
        int cumulative = 0;
        foreach (CorpusSeed seed in corpus)
        {
            cumulative += Math.Max(1, seed.Energy);
            if (pick < cumulative)
            {
                return seed;
            }
        }

        return corpus[^1];
    }

    private static CorpusSeed MutateSeed(EndpointFuzzTarget target, CorpusSeed parent, ref ulong prng)
    {
        List<string> traceParts = [];

        // Mutate 1 to 2 fields simultaneously (supports unlocking nested multi-condition branches!)
        int mutationCount = (target.BodyFields.Count + target.QueryParams.Count) >= 2 && (NextRandom(ref prng) % 3UL) == 0UL
            ? 2
            : 1;

        JsonObject? bodyObj = !string.IsNullOrWhiteSpace(parent.JsonBody)
            ? (JsonNode.Parse(parent.JsonBody)?.AsObject() ?? new JsonObject())
            : null;

        Dictionary<string, string> queryValues = new(parent.QueryValues, StringComparer.OrdinalIgnoreCase);

        for (int m = 0; m < mutationCount; m++)
        {
            bool mutateBody = bodyObj is not null
                && target.BodyFields.Count > 0
                && (target.QueryParams.Count == 0 || (NextRandom(ref prng) % 4UL) != 0UL);

            if (mutateBody && bodyObj is not null)
            {
                // Cross-seed splice: 20% chance when corpus has >= 2 entries to splice a field from another promoted seed
                if (target.Corpus.Count >= 2 && (NextRandom(ref prng) % 5UL) == 0UL)
                {
                    CorpusSeed donor = target.Corpus[(int)(NextRandom(ref prng) % (ulong)target.Corpus.Count)];
                    if (!string.IsNullOrWhiteSpace(donor.JsonBody))
                    {
                        JsonObject? donorObj = JsonNode.Parse(donor.JsonBody)?.AsObject();
                        FuzzFieldSpec spliceField = target.BodyFields[(int)(NextRandom(ref prng) % (ulong)target.BodyFields.Count)];
                        if (donorObj is not null && donorObj.TryGetPropertyValue(spliceField.JsonKey, out JsonNode? donorVal))
                        {
                            bodyObj[spliceField.JsonKey] = donorVal?.DeepClone();
                            traceParts.Add($"Splice({spliceField.Name})");
                            continue;
                        }
                    }
                }

                FuzzFieldSpec field = target.BodyFields[(int)(NextRandom(ref prng) % (ulong)target.BodyFields.Count)];
                (JsonNode? mutatedVal, string label) = GenerateMutatedFieldValue(field, target.IlCorpus, ref prng);
                bodyObj[field.JsonKey] = mutatedVal;
                traceParts.Add($"{field.Name}={label}");
            }
            else if (target.QueryParams.Count > 0)
            {
                MApiParameterDescriptor qp = target.QueryParams[(int)(NextRandom(ref prng) % (ulong)target.QueryParams.Count)];
                string mutatedQueryVal = GenerateMutatedQueryValue(qp, target.IlCorpus, ref prng);
                queryValues[qp.Name] = mutatedQueryVal;
                traceParts.Add($"query:{qp.Name}={Truncate(mutatedQueryVal, 24)}");
            }
        }

        string nextUrl = AppendQueryDictionary(target.BaseUrl, queryValues);
        string? nextBody = bodyObj?.ToJsonString();

        return new CorpusSeed(
            Url: nextUrl,
            QueryValues: queryValues,
            JsonBody: nextBody,
            Energy: 1,
            Generation: parent.Generation + 1,
            MutationTrace: string.Join(" + ", traceParts));
    }

    private static (JsonNode? Value, string Label) GenerateMutatedFieldValue(
        FuzzFieldSpec field,
        EndpointBranchSeedCorpus? ilCorpus,
        ref ulong prng)
    {
        if (field.Kind == FuzzFieldKind.String)
        {
            // 60% bias toward IL-extracted string/enum literals so nested branch checks unlock rapidly
            if (ilCorpus is not null)
            {
                if (ilCorpus.EnumSeedsByField.TryGetValue(field.Name, out IReadOnlyList<string>? fieldEnums)
                    && fieldEnums.Count > 0
                    && (NextRandom(ref prng) % 3UL) == 0UL)
                {
                    string picked = fieldEnums[(int)(NextRandom(ref prng) % (ulong)fieldEnums.Count)];
                    return (JsonValue.Create(picked), $"enum:{picked}");
                }

                if (ilCorpus.StringSeeds.Count > 0 && (NextRandom(ref prng) % 5UL) < 3UL)
                {
                    string picked = ilCorpus.StringSeeds[(int)(NextRandom(ref prng) % (ulong)ilCorpus.StringSeeds.Count)];
                    return (JsonValue.Create(picked), $"il:{Truncate(picked, 24)}");
                }
            }

            if ((NextRandom(ref prng) % 8UL) == 0UL)
            {
                return (null, "null");
            }

            string havoc = HavocStringDictionary[(int)(NextRandom(ref prng) % (ulong)HavocStringDictionary.Length)];
            return (JsonValue.Create(havoc), $"havoc:{Truncate(havoc, 20)}");
        }

        if (field.Kind == FuzzFieldKind.Integer)
        {
            if (ilCorpus is not null && ilCorpus.NumericSeeds.Count > 0 && (NextRandom(ref prng) % 5UL) < 3UL)
            {
                long picked = ilCorpus.NumericSeeds[(int)(NextRandom(ref prng) % (ulong)ilCorpus.NumericSeeds.Count)];
                return (JsonValue.Create(picked), $"il:{picked}");
            }

            long num = HavocNumberDictionary[(int)(NextRandom(ref prng) % (ulong)HavocNumberDictionary.Length)];
            return (JsonValue.Create(num), num.ToString(CultureInfo.InvariantCulture));
        }

        if (field.Kind == FuzzFieldKind.Decimal)
        {
            if (ilCorpus is not null && ilCorpus.DecimalSeeds.Count > 0 && (NextRandom(ref prng) % 2UL) == 0UL)
            {
                double picked = ilCorpus.DecimalSeeds[(int)(NextRandom(ref prng) % (ulong)ilCorpus.DecimalSeeds.Count)];
                return (JsonValue.Create(picked), $"il:{picked.ToString(CultureInfo.InvariantCulture)}");
            }

            double[] decPool = [-1.0, 0.0, 0.0001, 999999.99, -999999.99];
            double val = decPool[(int)(NextRandom(ref prng) % (ulong)decPool.Length)];
            return (JsonValue.Create(val), val.ToString(CultureInfo.InvariantCulture));
        }

        if (field.Kind == FuzzFieldKind.Boolean)
        {
            bool b = (NextRandom(ref prng) % 2UL) == 0UL;
            return (JsonValue.Create(b), b ? "true" : "false");
        }

        if (field.Kind == FuzzFieldKind.DateTime)
        {
            string[] dates =
            [
                "2020-01-01T00:00:00Z",
                "2035-12-31T23:59:59Z",
                "0001-01-01T00:00:00Z",
                "9999-12-31T23:59:59Z"
            ];
            string d = dates[(int)(NextRandom(ref prng) % (ulong)dates.Length)];
            return (JsonValue.Create(d), d);
        }

        // Guid
        string[] guids =
        [
            Guid.Empty.ToString(),
            "11111111-1111-1111-1111-111111111111",
            "ffffffff-ffff-ffff-ffff-ffffffffffff"
        ];
        string g = guids[(int)(NextRandom(ref prng) % (ulong)guids.Length)];
        return (JsonValue.Create(g), g);
    }

    private static string GenerateMutatedQueryValue(
        MApiParameterDescriptor param,
        EndpointBranchSeedCorpus? ilCorpus,
        ref ulong prng)
    {
        if (IsNumericType(param.TypeName))
        {
            if (ilCorpus is not null && ilCorpus.NumericSeeds.Count > 0 && (NextRandom(ref prng) % 2UL) == 0UL)
            {
                return ilCorpus.NumericSeeds[(int)(NextRandom(ref prng) % (ulong)ilCorpus.NumericSeeds.Count)]
                    .ToString(CultureInfo.InvariantCulture);
            }

            return HavocNumberDictionary[(int)(NextRandom(ref prng) % (ulong)HavocNumberDictionary.Length)]
                .ToString(CultureInfo.InvariantCulture);
        }

        if (ilCorpus is not null && ilCorpus.StringSeeds.Count > 0 && (NextRandom(ref prng) % 2UL) == 0UL)
        {
            return ilCorpus.StringSeeds[(int)(NextRandom(ref prng) % (ulong)ilCorpus.StringSeeds.Count)];
        }

        return HavocStringDictionary[(int)(NextRandom(ref prng) % (ulong)HavocStringDictionary.Length)];
    }

    private static List<FuzzFieldSpec> CollectBodyFields(MApiSecurityEndpointNode endpoint)
    {
        List<FuzzFieldSpec> specs = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.GetIndexParameters().Length > 0 || !seen.Add(prop.Name))
                    {
                        continue;
                    }

                    Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    FuzzFieldKind? kind = ClassifyClrType(unwrapped);
                    if (kind.HasValue)
                    {
                        specs.Add(new FuzzFieldSpec(prop.Name, ToCamelCase(prop.Name), kind.Value));
                    }
                }
            }
        }

        foreach (MFieldConstraintDescriptor fc in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (!fc.FieldPath.Contains('.', StringComparison.Ordinal) && seen.Add(fc.FieldPath))
            {
                FuzzFieldKind? kind = ClassifyTypeName(fc.TypeName);
                if (kind.HasValue)
                {
                    specs.Add(new FuzzFieldSpec(fc.FieldPath, ToCamelCase(fc.FieldPath), kind.Value));
                }
            }
        }

        return specs;
    }

    private static FuzzFieldKind? ClassifyClrType(Type type)
    {
        if (type == typeof(string) || type.IsEnum)
        {
            return FuzzFieldKind.String;
        }

        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte))
        {
            return FuzzFieldKind.Integer;
        }

        if (type == typeof(decimal) || type == typeof(double) || type == typeof(float))
        {
            return FuzzFieldKind.Decimal;
        }

        if (type == typeof(bool))
        {
            return FuzzFieldKind.Boolean;
        }

        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
        {
            return FuzzFieldKind.DateTime;
        }

        if (type == typeof(Guid))
        {
            return FuzzFieldKind.Guid;
        }

        return null;
    }

    private static FuzzFieldKind? ClassifyTypeName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        if (typeName.Contains("String", StringComparison.OrdinalIgnoreCase))
        {
            return FuzzFieldKind.String;
        }

        if (typeName.Contains("Int32", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Int64", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Int16", StringComparison.OrdinalIgnoreCase))
        {
            return FuzzFieldKind.Integer;
        }

        if (typeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Double", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Single", StringComparison.OrdinalIgnoreCase))
        {
            return FuzzFieldKind.Decimal;
        }

        if (typeName.Contains("Boolean", StringComparison.OrdinalIgnoreCase))
        {
            return FuzzFieldKind.Boolean;
        }

        if (typeName.Contains("DateTime", StringComparison.OrdinalIgnoreCase))
        {
            return FuzzFieldKind.DateTime;
        }

        if (typeName.Contains("Guid", StringComparison.OrdinalIgnoreCase))
        {
            return FuzzFieldKind.Guid;
        }

        return null;
    }

    private static JsonNode CreateInitialNode(FuzzFieldSpec field)
        => field.Kind switch
        {
            FuzzFieldKind.Integer => JsonValue.Create(1),
            FuzzFieldKind.Decimal => JsonValue.Create(10.0),
            FuzzFieldKind.Boolean => JsonValue.Create(true),
            FuzzFieldKind.DateTime => JsonValue.Create(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
            FuzzFieldKind.Guid => JsonValue.Create("11111111-1111-1111-1111-111111111111"),
            _ => JsonValue.Create("valid-sample")
        };

    private static string ComputeBehavioralSignature(int statusCode, string responseBody, string? exceptionTypeName)
    {
        int lenBucket = responseBody.Length switch
        {
            0 => 0,
            < 32 => 1,
            < 128 => 2,
            < 512 => 3,
            < 2048 => 4,
            _ => 5
        };

        string normalized = responseBody.Length > 256 ? responseBody[..256] : responseBody;
        normalized = GuidOrNumberNormalizationRegex.Replace(normalized, "#");
        uint bodyHash = ComputeFnv1a(normalized);
        return $"{statusCode}|{lenBucket}|{exceptionTypeName ?? "-"}|{bodyHash:X8}";
    }

    private static uint ComputeFnv1a(string text)
    {
        unchecked
        {
            uint hash = 2166136261U;
            foreach (char ch in text)
            {
                hash ^= ch;
                hash *= 16777619U;
            }

            return hash;
        }
    }

    private static bool ExceedsMemoryLimit(long maxWorkingSetMb, ILogger activeLogger, int iteration)
    {
        long limitBytes = maxWorkingSetMb * 1024L * 1024L;
        long current = Process.GetCurrentProcess().WorkingSet64;
        if (current < limitBytes)
        {
            return false;
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        current = Process.GetCurrentProcess().WorkingSet64;
        if (current < limitBytes)
        {
            return false;
        }

        activeLogger.LogWarning(
            "[CoverageGuidedFuzzEngine] MemoryWatchdog halted fuzz loop at iteration {Iteration}: WorkingSet={WorkingSetMb} MB >= {LimitMb} MB.",
            iteration,
            current / (1024L * 1024L),
            maxWorkingSetMb);
        return true;
    }

    private static async Task<HttpRequestMessage> BuildRequestAsync(
        SecurityScenarioContext context,
        MApiSecurityEndpointNode endpoint,
        CorpusSeed seed,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage request = new(new HttpMethod(endpoint.Transport.HttpMethod), seed.Url);
        if (seed.JsonBody is not null)
        {
            request.Content = new StringContent(seed.JsonBody, Encoding.UTF8, "application/json");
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
                        TenantId = context.TenantAId,
                        HeaderTenantId = context.TenantAId,
                        UserId = context.UserAId,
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

    private static int GetOutboundHttpCount(ISecurityTestHostContext hostContext)
        => RuntimeFailureClassifier.GetBlockedOutboundHttpCount(hostContext);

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

    private static string AppendQueryDictionary(string baseUrl, IReadOnlyDictionary<string, string> query)
    {
        if (query.Count == 0)
        {
            return baseUrl;
        }

        string qs = string.Join(
            "&",
            query.Select(static kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        string sep = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{baseUrl}{sep}{qs}";
    }

    private static bool IsNumericType(string? typeName)
        => !string.IsNullOrWhiteSpace(typeName)
            && (typeName.Contains("Int32", StringComparison.OrdinalIgnoreCase)
                || typeName.Contains("Int64", StringComparison.OrdinalIgnoreCase)
                || typeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase)
                || typeName.Contains("Double", StringComparison.OrdinalIgnoreCase));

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

    private static ulong NextRandom(ref ulong state)
    {
        state ^= state >> 12;
        state ^= state << 25;
        state ^= state >> 27;
        return state * 0x2545F4914F6CDD1DUL;
    }

    private static async Task<(string? Field, string? AttributionTag, int ExtraProbes)> ResolveBaselineCausalAttributionAsync(
        SecurityScenarioContext context,
        EndpointFuzzTarget target,
        int probeStatusCode,
        string? probeExceptionTypeName,
        string probeResponseBody,
        string probeCombinedDiagnostics,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        CorpusSeed baselineSeed = target.Corpus[0];
        if (string.IsNullOrWhiteSpace(baselineSeed.JsonBody))
        {
            return (null, null, 0);
        }

        int extraProbes = 1;
        string baselineProbeId = MiddlewareLifecycleProbe.CreateProbeId();
        bool baselineCrashed = false;
        int baselineStatusCode = 0;
        string baselineBody = string.Empty;
        string? baselineExceptionType = null;
        string? baselineDiagnostics = null;

        try
        {
            using HttpRequestMessage baseReq = await BuildRequestAsync(
                    context,
                    target.Endpoint,
                    baselineSeed,
                    cancellationToken)
                .ConfigureAwait(false);
            baseReq.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, baselineProbeId);

            (HttpResponseMessage? maybeBaseResp, bool baseTimedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    context.Client,
                    baseReq,
                    context.HostContext,
                    target.Endpoint.EndpointId,
                    MSecurityRuleIds.MSEC307,
                    "AuthorizedOwner",
                    timeoutOverride: null,
                    outerCancellationToken: cancellationToken,
                    logger: logger)
                .ConfigureAwait(false);
            if (baseTimedOut || maybeBaseResp is null)
            {
                return (null, null, extraProbes);
            }

            using HttpResponseMessage baseResp = maybeBaseResp;
            baselineStatusCode = (int)baseResp.StatusCode;
            baselineBody = await baseResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            baselineCrashed = baselineStatusCode >= 500;
            if (baselineCrashed)
            {
                baselineDiagnostics = MiddlewareLifecycleProbe.TryFindProbeException(context.HostContext, baselineProbeId);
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
                "[CoverageGuidedFuzzEngine] Unmutated baseline check threw {ExceptionType} on {EndpointId}: {Message}",
                ex.GetType().Name,
                target.Endpoint.EndpointId,
                ex.Message);
            baselineCrashed = true;
            baselineStatusCode = 500;
            baselineExceptionType = ex.GetType().Name;
            baselineBody = ex.Message;
            baselineDiagnostics = $"ServerException={ex.GetType().Name}: {ex.Message}";
        }

        if (!baselineCrashed)
        {
            return (null, null, extraProbes);
        }

        string? probeEx = ExtractShortExceptionType(probeCombinedDiagnostics, probeExceptionTypeName);
        string? baseEx = ExtractShortExceptionType(baselineDiagnostics, baselineExceptionType);
        string probeSig = ValidationCoverageRunner.ComputeFailureSignature(probeStatusCode, probeEx, probeResponseBody, logger);
        string baseSig = ValidationCoverageRunner.ComputeFailureSignature(baselineStatusCode, baseEx, baselineBody, logger);

        bool sameRootCause = (!string.IsNullOrWhiteSpace(probeEx) && !string.IsNullOrWhiteSpace(baseEx))
            ? string.Equals(probeEx, baseEx, StringComparison.OrdinalIgnoreCase)
            : string.Equals(probeSig, baseSig, StringComparison.OrdinalIgnoreCase);

        if (!sameRootCause)
        {
            return (null, null, extraProbes);
        }

        JsonObject? baselineObj = JsonNode.Parse(baselineSeed.JsonBody)?.AsObject();
        if (baselineObj is not null)
        {
            foreach (FuzzFieldSpec field in target.BodyFields)
            {
                if (field.Kind != FuzzFieldKind.String)
                {
                    continue;
                }

                string currentVal = baselineObj[field.JsonKey]?.ToString() ?? string.Empty;
                foreach (string candidate in SafeAblationCandidates)
                {
                    if (string.Equals(currentVal, candidate, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    JsonObject? clone = JsonNode.Parse(baselineSeed.JsonBody)?.AsObject();
                    if (clone is null)
                    {
                        continue;
                    }

                    clone[field.JsonKey] = candidate;
                    CorpusSeed ablationSeed = baselineSeed with
                    {
                        JsonBody = clone.ToJsonString(),
                        MutationTrace = $"Ablation:{field.Name}"
                    };

                    extraProbes++;
                    try
                    {
                        using HttpRequestMessage req = await BuildRequestAsync(
                                context,
                                target.Endpoint,
                                ablationSeed,
                                cancellationToken)
                            .ConfigureAwait(false);
                        (HttpResponseMessage? maybeResp, bool ablationTimedOut) = await SecurityEndpointTimeoutGuard
                            .SendAsync(
                                context.Client,
                                req,
                                context.HostContext,
                                target.Endpoint.EndpointId,
                                MSecurityRuleIds.MSEC307,
                                "AuthorizedOwner",
                                timeoutOverride: null,
                                outerCancellationToken: cancellationToken,
                                logger: logger)
                            .ConfigureAwait(false);
                        if (ablationTimedOut || maybeResp is null)
                        {
                            return (null, null, extraProbes);
                        }

                        using HttpResponseMessage resp = maybeResp;

                        if ((int)resp.StatusCode < 500)
                        {
                            return (field.Name, "VerifiedByBaselineAblation", extraProbes);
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
                            "[CoverageGuidedFuzzEngine] Ablation candidate for {EndpointId} field '{Field}' still threw {ExceptionType}: {Message}",
                            target.Endpoint.EndpointId,
                            field.Name,
                            ex.GetType().Name,
                            ex.Message);
                    }
                }
            }
        }

        return ("BaselinePayload", "UnmutatedBaselineCrashed", extraProbes);
    }

    private static string? ExtractShortExceptionType(string? diagnostics, string? fallback)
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

        if (!string.IsNullOrWhiteSpace(fallback))
        {
            int dotIdx = fallback.LastIndexOf('.');
            return dotIdx >= 0 ? fallback[(dotIdx + 1)..].Trim() : fallback.Trim();
        }

        return null;
    }

    private static string ToCamelCase(string name)
        => string.IsNullOrEmpty(name) || char.IsLower(name[0])
            ? name
            : char.ToLowerInvariant(name[0]) + name[1..];

    private static string Truncate(string? value, int maxLength)
        => string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Length <= maxLength ? value : value[..maxLength] + "...";

    private enum FuzzFieldKind
    {
        String,
        Integer,
        Decimal,
        Boolean,
        DateTime,
        Guid
    }

    private sealed record FuzzFieldSpec(string Name, string JsonKey, FuzzFieldKind Kind);

    private sealed record CorpusSeed(
        string Url,
        Dictionary<string, string> QueryValues,
        string? JsonBody,
        int Energy,
        int Generation,
        string MutationTrace);

    private sealed class EndpointFuzzTarget(
        MApiSecurityEndpointNode endpoint,
        string baseUrl,
        List<FuzzFieldSpec> bodyFields,
        List<MApiParameterDescriptor> queryParams,
        EndpointBranchSeedCorpus? ilCorpus)
    {
        public MApiSecurityEndpointNode Endpoint { get; } = endpoint;
        public string BaseUrl { get; } = baseUrl;
        public List<FuzzFieldSpec> BodyFields { get; } = bodyFields;
        public List<MApiParameterDescriptor> QueryParams { get; } = queryParams;
        public EndpointBranchSeedCorpus? IlCorpus { get; } = ilCorpus;
        public List<CorpusSeed> Corpus { get; } = [];
        public HashSet<int> SeenBranchIds { get; } = [];
        public HashSet<string> SeenBehavioralEdges { get; } = new(StringComparer.Ordinal);
    }
}
