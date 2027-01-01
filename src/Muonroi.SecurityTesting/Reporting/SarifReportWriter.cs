namespace Muonroi.SecurityTesting.Reporting;

/// <summary>
/// Serializes an <see cref="MSecurityAuditReport"/> to OASIS Static Analysis Results Interchange Format
/// (SARIF) v2.1.0 JSON with full OWASP API Security 2023, OWASP Top 10:2025, and CWE rule metadata.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SarifReportWriter
{
    private const string SarifSchemaUri = "https://json.schemastore.org/sarif-2.1.0.json";
    private const string SarifVersion = "2.1.0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly IReadOnlyList<SarifReportingDescriptor> CanonicalRules = BuildCanonicalRules();

    private readonly ILogger<SarifReportWriter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SarifReportWriter"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public SarifReportWriter(ILogger<SarifReportWriter>? logger = null)
    {
        _logger = logger ?? NullLogger<SarifReportWriter>.Instance;
    }

    /// <summary>
    /// Serializes <paramref name="report"/> to a SARIF v2.1.0 JSON string.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <returns>Formatted SARIF v2.1.0 JSON text.</returns>
    public string Serialize(MSecurityAuditReport report) =>
        Serialize(report, userNameOverride: null, machineNameOverride: null, userProfileOverride: null);

    internal string Serialize(
        MSecurityAuditReport report,
        string? userNameOverride,
        string? machineNameOverride,
        string? userProfileOverride = null)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (report.Coverage.Disclosure is null)
        {
            DevReadyReportReconciler.PopulateDisclosureAndCategoryCounts(report.Coverage, report.Graph, report.Findings);
        }

        string toolVersion = typeof(SarifReportWriter).Assembly.GetName().Version?.ToString() ?? "1.0.0";
        List<SarifResult> results = report.Findings.Select(MapFindingToSarifResult).ToList();

        SarifLogDocument sarif = new()
        {
            Schema = SarifSchemaUri,
            Version = SarifVersion,
            Runs =
            [
                new SarifRun
                {
                    Tool = new SarifTool
                    {
                        Driver = new SarifToolComponent
                        {
                            Name = "Muonroi.SecurityTesting",
                            InformationUri = "https://github.com/muonroi/muonroi-building-block",
                            Version = toolVersion,
                            Rules = CanonicalRules
                        }
                    },
                    Results = results,
                    Properties = new Dictionary<string, object?>
                    {
                        ["applicationName"] = report.Graph.ApplicationName,
                        ["generatedAtUtc"] = report.Graph.GeneratedAtUtc,
                        ["totalEndpoints"] = report.Coverage.TotalEndpoints,
                        ["boundaryMutationsExecuted"] = report.Coverage.BoundaryMutationsExecuted,
                        ["personaProbesExecuted"] = report.Coverage.PersonaProbesExecuted,
                        ["iastProbesExecuted"] = report.Coverage.IastProbesExecuted,
                        ["businessLogicProbesExecuted"] = report.Coverage.BusinessLogicProbesExecuted,
                        ["simulationFlowChainsExecuted"] = report.Coverage.SimulationFlowChainsExecuted,
                        ["simulationFlowChainsAttempted"] = report.Coverage.SimulationFlowChainsAttempted,
                        ["simulationFlowChainsCompleted"] = report.Coverage.SimulationFlowChainsCompleted,
                        ["simulationFlowChainsEvaluated"] = report.Coverage.SimulationFlowChainsEvaluated,
                        ["simulationFlowChainsByType"] = report.Coverage.SimulationFlowChainsByType,
                        ["flowGraphEdgesBySource"] = report.Coverage.FlowGraphEdgesBySource,
                        ["authenticatedOwnerEndpointsTotal"] = report.Coverage.AuthenticatedOwnerEndpointsTotal,
                        ["authenticatedOwnerEndpointsReached"] = report.Coverage.AuthenticatedOwnerEndpointsReached,
                        ["authenticatedOwnerEndpointsReachedWithoutOverrides"] = report.Coverage.AuthenticatedOwnerEndpointsReachedWithoutOverrides,
                        ["authenticatedOwnerEndpointsUsingOverrides"] = report.Coverage.AuthenticatedOwnerEndpointsUsingOverrides,
                        ["authenticatedOwnerEndpointsReachedViaVirtualizedDownstream"] = report.Coverage.AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream,
                        ["authenticatedOwnerReachRatio"] = report.Coverage.AuthenticatedOwnerReachRatio,
                        ["authenticatedOwnerReachRatioWithoutOverrides"] = report.Coverage.AuthenticatedOwnerReachRatioWithoutOverrides,
                        ["flowCoverageStatus"] = report.Coverage.FlowCoverageStatus,
                        ["flowCoverageInsufficientReason"] = report.Coverage.FlowCoverageInsufficientReason,
                        ["simulationSeed"] = report.Coverage.SimulationSeed,
                        ["simulationSeedHex"] = report.Coverage.SimulationSeedHex ?? $"0x{report.Coverage.SimulationSeed:X16}",
                        ["personaOperationalStatuses"] = report.Coverage.PersonaOperationalStatuses,
                        ["personaResourceCapabilities"] = report.Coverage.PersonaResourceCapabilities ?? [],
                        ["personaEndpointCapabilities"] = report.Coverage.PersonaEndpointCapabilities ?? report.Coverage.PersonaResourceCapabilities ?? [],
                        ["ownershipUnverifiedEndpoints"] = report.Coverage.OwnershipUnverifiedEndpoints ?? [],
                        ["simulationRequestsUsed"] = report.Coverage.SimulationRequestsUsed,
                        ["simulationMaxRequests"] = report.Coverage.SimulationMaxRequests,
                        ["budgetExhaustedChainsCount"] = report.Coverage.BudgetExhaustedChainsCount,
                        ["budgetExhaustedChainsByType"] = report.Coverage.BudgetExhaustedChainsByType ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                        ["tokenRevocationEndpointDeclared"] = report.Coverage.TokenRevocationEndpointDeclared,
                        ["tokenRevocationCoverageWarning"] = report.Coverage.TokenRevocationCoverageWarning,
                        ["dependencyVersionDrift"] = report.Coverage.DependencyVersionDrift ?? [],
                        ["fidelityViolations"] = report.Coverage.FidelityViolations ?? [],
                        ["hasFidelityViolations"] = report.Coverage.HasFidelityViolations,
                        ["coverageDisclosure"] = report.Coverage.Disclosure,
                        ["devViewFindingsCount"] = report.Coverage.DevViewFindingsCount,
                        ["resilienceFindingsCount"] = report.Coverage.ResilienceFindingsCount,
                        ["hygieneFindingsCount"] = report.Coverage.HygieneFindingsCount
                    }
                }
            ]
        };

        string rawJson = JsonSerializer.Serialize(sarif, JsonOptions);
        return ArtifactPrivacyRedactor.Redact(rawJson, userNameOverride, machineNameOverride, userProfileOverride, _logger);
    }

    /// <summary>
    /// Serializes <paramref name="report"/> and writes the SARIF v2.1.0 JSON document to <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="report">The consolidated security audit report.</param>
    /// <param name="outputPath">Target file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task WriteToFileAsync(
        MSecurityAuditReport report,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string fullPath = Path.GetFullPath(outputPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = Serialize(report);
        await File.WriteAllTextAsync(fullPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "[SarifReportWriter] Exported SARIF v2.1.0 report with {ResultCount} results to {OutputPath}.",
            report.Findings.Count,
            fullPath);
    }

    private static SarifResult MapFindingToSarifResult(MSecurityFinding finding)
    {
        List<SarifLogicalLocation> logicalLocations = [];

        if (!string.IsNullOrWhiteSpace(finding.LocationType))
        {
            string fullyQualified = !string.IsNullOrWhiteSpace(finding.LocationMember)
                ? $"{finding.LocationType}.{finding.LocationMember}"
                : finding.LocationType;

            logicalLocations.Add(new SarifLogicalLocation
            {
                Name = finding.LocationMember ?? finding.LocationType,
                FullyQualifiedName = fullyQualified,
                Kind = !string.IsNullOrWhiteSpace(finding.LocationMember) ? "member" : "type"
            });
        }
        else if (!string.IsNullOrWhiteSpace(finding.LocationMember))
        {
            logicalLocations.Add(new SarifLogicalLocation
            {
                Name = finding.LocationMember,
                FullyQualifiedName = finding.LocationMember,
                Kind = "member"
            });
        }

        if (!string.IsNullOrWhiteSpace(finding.EndpointId))
        {
            logicalLocations.Add(new SarifLogicalLocation
            {
                Name = finding.EndpointId,
                FullyQualifiedName = finding.EndpointId,
                Kind = "endpoint"
            });
        }

        List<SarifSuppression>? suppressions = finding.IsSuppressedByBaseline
            ?
            [
                new SarifSuppression
                {
                    Kind = "external",
                    Justification = "Suppressed via security-baseline.json"
                }
            ]
            : null;

        Dictionary<string, object?> props = new()
        {
            ["endpointId"] = finding.EndpointId,
            ["locationType"] = finding.LocationType,
            ["locationMember"] = finding.LocationMember,
            ["severity"] = finding.Severity.ToString(),
            ["category"] = finding.Category.ToString(),
            ["devViewIncluded"] = finding.IsDevViewIncluded,
            ["affectedEndpoints"] = finding.AffectedEndpoints.Count > 0 ? finding.AffectedEndpoints : null,
            ["affectedPersonas"] = finding.AffectedPersonas.Count > 0 ? finding.AffectedPersonas : null,
            ["owaspApi2023"] = finding.OwaspApiCategory,
            ["owaspTop10_2025"] = finding.OwaspTop10Category,
            ["cwe"] = finding.CweId,
            ["isRuntimeFinding"] = finding.IsRuntimeFinding,
            ["evidence"] = finding.Evidence
        };

        if (!string.IsNullOrWhiteSpace(finding.DevViewExclusionReason))
        {
            props["devViewExclusionReason"] = finding.DevViewExclusionReason;
        }

        return new SarifResult
        {
            RuleId = finding.RuleId,
            Level = MapSeverityToSarifLevel(finding.Severity),
            Message = new SarifMessage { Text = finding.Message },
            Locations = logicalLocations.Count > 0
                ? [new SarifLocation { LogicalLocations = logicalLocations }]
                : [],
            Suppressions = suppressions,
            Properties = props
        };
    }

    private static string MapSeverityToSarifLevel(MSecuritySeverity severity) => severity switch
    {
        MSecuritySeverity.Critical or MSecuritySeverity.High => "error",
        MSecuritySeverity.Medium or MSecuritySeverity.Low => "warning",
        _ => "note"
    };

    private static IReadOnlyList<SarifReportingDescriptor> BuildCanonicalRules() =>
    [
        CreateRule(
            MSecurityRuleIds.MSEC001,
            "MissingEndpointAuthenticationOrPublicDeclaration",
            "Endpoint lacks authentication/authorization gates without [MPublicEndpoint].",
            "Every API endpoint must declare [Authorize], a Muonroi permission attribute, Mediator [MAuthorize], or an explicit [MPublicEndpoint(\"reason\")].",
            "error",
            "API5:2023",
            "A01:2025",
            "CWE-306"),
        CreateRule(
            MSecurityRuleIds.MSEC002,
            "DirectDomainEntityTransportExposure",
            "Endpoint binds or directly returns a domain MEntity on the HTTP transport boundary.",
            "Binding MEntity directly enables Mass Assignment; returning MEntity with [MTraceSensitive] members leaks sensitive storage fields.",
            "error",
            "API3:2023",
            "A01:2025",
            "CWE-915"),
        CreateRule(
            MSecurityRuleIds.MSEC003,
            "ValidationBoundaryDriftOrUnhandledServerCrash",
            "DTO validation drifts from EF Core column constraints, lacks pagination bounds, or crashes with HTTP 5xx on boundary input.",
            "Request DTO validation constraints and pagination bounds must align with EF Core relational column constraints and reject malformed inputs with 4xx.",
            "warning",
            "API4:2023",
            "A10:2025",
            "CWE-20"),
        CreateRule(
            MSecurityRuleIds.MSEC004,
            "InsecureRuntimeSecurityPosture",
            "Host runtime posture exposes public Swagger, allows external deep tracing in non-Development, or relaxes tenant claim enforcement.",
            "Non-Development environments must restrict Swagger/OpenAPI, block external X-Muonroi-Trace deep headers, and enforce RequireTenantClaimForAuthenticatedUser.",
            "warning",
            "API8:2023",
            "A02:2025",
            "CWE-16"),
        CreateRule(
            MSecurityRuleIds.MSEC005,
            "DeprecatedOrShadowApiExposed",
            "Deprecated or [Obsolete] API endpoint remains actively routable (OWASP API9 Improper Inventory Management).",
            "Decommission deprecated API versions or enforce explicit Sunset/blocking policies so legacy Shadow APIs cannot bypass newer security controls.",
            "warning",
            "API9:2023",
            "A05:2025",
            "CWE-1059"),
        CreateRule(
            MSecurityRuleIds.MSEC101,
            "BrokenAuthenticationRuntimeBypass",
            "Protected endpoint accepted an anonymous, expired, revoked, invalid-algorithm, or mismatched-tenant token.",
            "Runtime authentication verification ensures protected endpoints strictly reject malformed, expired, revoked, or forged tokens.",
            "error",
            "API2:2023",
            "A07:2025",
            "CWE-287"),
        CreateRule(
            MSecurityRuleIds.MSEC102,
            "BrokenFunctionLevelAuthorization",
            "Endpoint permitted execution or side effects for a persona lacking required permissions or roles.",
            "Function-level RBAC and permission bitmasks must reject unauthorized personas before mutating state or emitting side effects.",
            "error",
            "API5:2023",
            "A01:2025",
            "CWE-285"),
        CreateRule(
            MSecurityRuleIds.MSEC103,
            "BrokenObjectLevelAuthorization",
            "Cross-tenant or intra-tenant owner-scoped BOLA probe accessed or mutated another principal's resource.",
            "Tenant isolation and [MOwnerScoped] ownership checks must prevent cross-tenant and cross-owner object access.",
            "error",
            "API1:2023",
            "A01:2025",
            "CWE-639"),
        CreateRule(
            MSecurityRuleIds.MSEC104,
            "MassAssignmentProtectedColumnMutation",
            "Over-posted JSON properties mutated protected tenant, ownership, or soft-delete entity columns.",
            "Transport DTOs and entity mappers must ignore client-supplied TenantId, CreatorUserId, IsDeleted, and sensitive fields.",
            "error",
            "API3:2023",
            "A01:2025",
            "CWE-915"),
        CreateRule(
            MSecurityRuleIds.MSEC105,
            "IastSqlOrExpressionInjectionSink",
            "Unparameterized SQL command or dynamic rule expression sink received an unescaped canary taint token.",
            "All SQL queries and dynamic rule evaluations must parameterize untrusted user input.",
            "error",
            "API8:2023",
            "A05:2025",
            "CWE-89"),
        CreateRule(
            MSecurityRuleIds.MSEC106,
            "IastOutboundHttpSsrfOrUrlInjectionSink",
            "Outbound HTTP sink received user-controlled input causing cross-host/metadata SSRF, downstream path traversal, or downstream query-parameter injection.",
            "Outbound HTTP connectors must validate schemes/hosts, block private/loopback/metadata IP ranges, and encode all dynamic path segments with Uri.EscapeDataString.",
            "error",
            "API7:2023",
            "A01:2025",
            "CWE-918"),
        CreateRule(
            MSecurityRuleIds.MSEC107,
            "IastSensitiveDataLeakSink",
            "Value of a [MTraceSensitive] property leaked to HTTP response, log sink, trace store, or message bus.",
            "Fields marked [MTraceSensitive] must be redacted across HTTP responses, structured logs, diagnostic traces, and events.",
            "error",
            "API3:2023",
            "A02:2025",
            "CWE-200"),
        CreateRule(
            MSecurityRuleIds.MSEC108,
            "IastExpressionOrTemplateInjectionSink",
            "Expression, template (SSTI), or rule-engine sink evaluated attacker-controlled input.",
            "Dynamic expression evaluators, template engines, and rule engines must never compile or evaluate untrusted user input as executable expressions or templates.",
            "error",
            "API8:2023",
            "A05:2025",
            "CWE-94"),
        CreateRule(
            MSecurityRuleIds.MSEC109,
            "IastFileUploadPathTraversalOrActiveContent",
            "File upload accepted path traversal, Zip-Slip, dangerous double extension, or active SVG/HTML script content.",
            "File upload handlers must sanitize filenames, reject path traversal and archive Zip-Slip entries, enforce allowlisted extensions/signatures, and block active HTML/SVG scripts.",
            "error",
            "API8:2023",
            "A01:2025",
            "CWE-434"),
        CreateRule(
            MSecurityRuleIds.MSEC110,
            "IastPdfOrHtmlRendererSsrfOrLfi",
            "PDF or HTML rendering engine performed outbound SSRF or local file inclusion (file:// or cloud metadata).",
            "HTML-to-PDF and server-side document renderers must disable local file access and block outbound requests to loopback, private, and cloud metadata endpoints.",
            "error",
            "API7:2023",
            "A01:2025",
            "CWE-918"),
        CreateRule(
            MSecurityRuleIds.MSEC111,
            "IastUnsafeDeserializationOrDeepNestingDos",
            "Endpoint accepted unsafe polymorphic $type deserialization or crashed with HTTP 5xx on deeply nested JSON.",
            "JSON and object deserializers must disable unrestricted polymorphic type resolution (TypeNameHandling), reject untrusted $type activation, and reject excessively deep JSON payloads with HTTP 400.",
            "error",
            "API8:2023",
            "A08:2025",
            "CWE-502"),
        CreateRule(
            MSecurityRuleIds.MSEC112,
            "SignalRHubMissingAuthorization",
            "SignalR real-time hub lacked authorization gates and permitted unauthenticated connection negotiation.",
            "Every SignalR hub must declare [Authorize] or an explicit [MPublicEndpoint(\"reason\")] and reject unauthenticated /negotiate requests with HTTP 401 or 403.",
            "error",
            "API2:2023",
            "A01:2025",
            "CWE-306"),
        CreateRule(
            MSecurityRuleIds.MSEC113,
            "OpenRedirectOrMissingSecurityHeaders",
            "Endpoint redirected to an unvalidated external host (Open Redirect) or omitted strict security response headers.",
            "Redirect parameters must be validated with Url.IsLocalUrl() or an explicit host allowlist to prevent phishing redirects (CWE-601), and HTTP responses should include X-Content-Type-Options: nosniff and framing protection headers (CWE-693).",
            "error",
            "API8:2023",
            "A05:2025",
            "CWE-601"),
        CreateRule(
            MSecurityRuleIds.MSEC201,
            "BusinessLogicConcurrencyRaceCondition",
            "Endpoint is vulnerable to concurrency race condition, double-spend, or quota bypass under simultaneous burst requests (TOCTOU).",
            "State-mutating operations enforcing single-use tokens, quotas, balances, or inventory limits must use atomic synchronization, optimistic concurrency, or distributed locks to prevent time-of-check/time-of-use (TOCTOU) race conditions.",
            "error",
            "API6:2023",
            "A04:2025",
            "CWE-362"),
        CreateRule(
            MSecurityRuleIds.MSEC202,
            "BusinessLogicPrivilegeEscalationOrMissingPrivilegeAuthPolicy",
            "Privilege or impersonation endpoint permitted unauthorized escalation or allowed unprivileged callers to reach handler logic without HTTP 401/403 authorization rejection.",
            "Privilege-management endpoints must enforce explicit admin role/permission authorization gates rejecting unprivileged callers with HTTP 403 before executing handler logic, and derive caller identity solely from verified tokens.",
            "error",
            "API5:2023",
            "A01:2025",
            "CWE-269"),
        CreateRule(
            MSecurityRuleIds.MSEC203,
            "WebhookForgeryOrReplayAcceptance",
            "Webhook or callback endpoint accepted an unsigned payload, forged HMAC signature, or stale replay timestamp.",
            "Webhook and callback receivers must verify cryptographic HMAC signatures over the raw request body using constant-time comparison and enforce a narrow timestamp replay window.",
            "error",
            "API8:2023",
            "A07:2025",
            "CWE-345"),
        CreateRule(
            MSecurityRuleIds.MSEC204,
            "WorkflowStateMachineSkippingOrDuplicateTransition",
            "Endpoint permitted skipping mandatory workflow states or re-executing a terminal state transition.",
            "Multi-step business workflows must enforce valid state-machine transitions server-side and reject out-of-order, skipped, or duplicate terminal transitions.",
            "error",
            "API6:2023",
            "A04:2025",
            "CWE-841"),
        CreateRule(
            MSecurityRuleIds.MSEC205,
            "BulkAmplificationOrMissingRateLimit",
            "Batch or bulk endpoint accepted an unbounded item payload or crashed with HTTP 5xx under bulk amplification.",
            "Batch, bulk, and import endpoints must enforce explicit maximum item count limits, reject oversized arrays with HTTP 400/413/422/429, and apply rate-limiting to prevent resource exhaustion.",
            "error",
            "API4:2023",
            "A04:2025",
            "CWE-770"),
        CreateRule(
            MSecurityRuleIds.MSEC206,
            "AuthBruteForceOrMissingRateLimit",
            "Authentication or OTP verification endpoint accepted repeated invalid attempts without HTTP 429 rate-limiting or account lockout.",
            "Login, OTP verification, and password-recovery endpoints must enforce strict per-IP/per-account rate limits (HTTP 429) or progressive lockout (HTTP 423) to prevent credential stuffing and OTP brute-force attacks.",
            "error",
            "API2:2023",
            "A07:2025",
            "CWE-307"),
        CreateRule(
            MSecurityRuleIds.MSEC301,
            "DiContainerOrStartupLifecycleDefect",
            "DI container or startup lifecycle defect such as missing registration, captive Scoped-in-Singleton dependency, or root disposable leak.",
            "ASP.NET Core dependency injection graphs must satisfy ValidateScopes and ValidateOnBuild so missing registrations, captive Scoped dependencies inside Singletons, and disposable leaks from the root provider are caught before deployment.",
            "error",
            "API8:2023",
            "A02:2025",
            "CWE-664"),
        CreateRule(
            MSecurityRuleIds.MSEC302,
            "MiddlewarePipelineDefectOrCrossRequestStateBleed",
            "Middleware pipeline swallowed an unhandled exception returning 200 or bled AsyncLocal, tenant, or header state across requests.",
            "HTTP middleware pipelines must propagate or map unhandled exceptions to error responses and isolate per-request tenant, authentication, and AsyncLocal context to prevent cross-request data bleed.",
            "error",
            "API8:2023",
            "A10:2025",
            "CWE-362"),
        CreateRule(
            MSecurityRuleIds.MSEC303,
            "CombinatorialMultiStepApiFlowVulnerability",
            "Multi-step API flow permitted post-transition mutation, cross-resource BOLA pivot, use-after-delete zombie action, post-revoke replay, or cross-endpoint race.",
            "Stateful API workflows must enforce resource lifecycle invariants, ownership and tenant boundaries across linked entities, immediate revocation invalidation, and cross-endpoint concurrency controls.",
            "error",
            "API6:2023",
            "A04:2025",
            "CWE-841"),
        CreateRule(
            MSecurityRuleIds.MSEC304,
            "InsideOutDifferentialOrRestContractDefect",
            "Safe HTTP GET mutated persistent database state, a domain exception leaked HTTP 500 or stack trace, or strict REST semantics were violated.",
            "Safe HTTP methods (GET/HEAD) must remain read-only without database mutations, domain exceptions must map cleanly to 4xx ProblemDetails without stack trace leaks, and REST endpoints must honor status-code contracts.",
            "error",
            "API8:2023",
            "A10:2025",
            "CWE-755"),
        CreateRule(
            MSecurityRuleIds.MSEC305,
            "CrossServiceMeshConfusedDeputyContextLoss",
            "Cross-service HTTP hop dropped or mutated tenant or authorization context across a microservice boundary (Confused Deputy).",
            "Outbound service-to-service HTTP calls must faithfully propagate caller tenant and authentication context so downstream services cannot be tricked into operating on the wrong tenant or unauthenticated identity.",
            "error",
            "API1:2023",
            "A01:2025",
            "CWE-441"),
        CreateRule(
            MSecurityRuleIds.MSEC306,
            "CrossServiceDuplicateEventOrDownstreamResilienceFailure",
            "Cross-service consumer corrupted state on duplicate event delivery or failed to degrade gracefully on downstream 503, timeout, or malformed JSON faults.",
            "Event consumers must deduplicate duplicate deliveries by EventId for idempotency, and HTTP callers must treat downstream services as zero-trust by mapping 503, timeout, and malformed JSON failures to graceful error responses without unhandled 500 crashes.",
            "error",
            "API10:2023",
            "A10:2025",
            "CWE-755"),
        CreateRule(
            MSecurityRuleIds.MSEC307,
            "BranchGuidedOrCoverageFuzzUnhandledServerError",
            "IL branch-seeded or coverage-guided fuzz input reached an internal branch that threw an unhandled HTTP 500 or excessive latency.",
            "Validate boundary, null, negative, and extreme inputs explicitly before invoking domain or database operations, and map downstream faults to 502/503 instead of 500.",
            "error",
            "API8:2023",
            "A10:2025",
            "CWE-755"),
        CreateRule(
            MSecurityRuleIds.MSEC308,
            "SecondOrderInjectionOrStoredTaintChaining",
            "Second-order injection or stored taint payload accepted at one API endpoint triggered a SQL, SSRF, template, or PDF sink at a downstream endpoint.",
            "Data retrieved from persistent storage must be treated as untrusted and safely parameterized or encoded before entering SQL queries, outbound HTTP requests, template engines, or HTML/PDF renderers.",
            "error",
            "API8:2023",
            "A05:2025",
            "CWE-89"),
        CreateRule(
            MSecurityRuleIds.MSEC309,
            "GrpcServerBrokenAuthenticationOrTenantIsolation",
            "Inbound gRPC server method accepted unauthenticated, forged-token, or cross-tenant spoofed metadata requests.",
            "Protect all non-public gRPC services and methods with [Authorize] or a server-side authentication/authorization interceptor and validate tenant identity from verified credentials rather than untrusted request metadata.",
            "error",
            "API1:2023",
            "A01:2025",
            "CWE-306"),
        CreateRule(
            MSecurityRuleIds.MSEC310,
            "GrpcServerProtobufFuzzCrashOrStackTraceLeak",
            "Inbound gRPC server method returned unhandled INTERNAL (13) / HTTP 500 or leaked internal exception details under Protobuf fuzzing or malformed gRPC frames.",
            "Validate Protobuf request fields explicitly and return StatusCode.InvalidArgument (3) or FailedPrecondition (9) rather than letting unhandled exceptions surface as INTERNAL (13) with internal details.",
            "error",
            "API8:2023",
            "A10:2025",
            "CWE-755"),
        CreateRule(
            MSecurityRuleIds.MSEC311,
            "EventConsumerPoisonPillCrashOrTenantContextViolation",
            "Inbound event or queue consumer crashed with an unhandled runtime exception on poison-pill payloads or violated tenant isolation in an ambient-free scope.",
            "Validate deserialized event payloads defensively to prevent poison-pill partition stalls, avoid relying on HttpContext inside async consumers, and explicitly establish and verify tenant scope before mutating persistent state.",
            "error",
            "API8:2023",
            "A01:2025",
            "CWE-755"),
        CreateRule(
            MSecurityRuleIds.MSEC312,
            "EventConsumerMissingIdempotencyOnRedelivery",
            "Inbound event or queue consumer executed duplicate persistent inserts when the same event message was redelivered.",
            "Implement an idempotent inbox or deduplication store keyed by EventId/MessageId (or unique natural key constraints) so at-least-once broker redeliveries never duplicate business mutations.",
            "error",
            "API10:2023",
            "A04:2025",
            "CWE-841"),
        CreateRule(
            MSecurityRuleIds.MSEC313,
            "BackgroundJobTenantIsolationOrIdempotencyDefect",
            "Background job crashed without HttpContext, mutated multi-tenant data without tenant filtering, or duplicated business inserts across consecutive executions.",
            "Design background jobs to run cleanly without HttpContext, iterate or filter explicitly per tenant when touching multi-tenant entities, catch transient downstream errors cleanly, and ensure idempotency across overlapping or repeated triggers.",
            "error",
            "API8:2023",
            "A01:2025",
            "CWE-664")
    ];

    private static SarifReportingDescriptor CreateRule(
        string id,
        string name,
        string shortDescription,
        string fullDescription,
        string defaultLevel,
        string owaspApi2023,
        string owaspTop10_2025,
        string cwe)
    {
        return new SarifReportingDescriptor
        {
            Id = id,
            Name = name,
            ShortDescription = new SarifMessage { Text = shortDescription },
            FullDescription = new SarifMessage { Text = fullDescription },
            HelpUri = $"https://docs.muonroi.com/security/rules/{id}",
            DefaultConfiguration = new SarifReportingConfiguration { Level = defaultLevel },
            Properties = new Dictionary<string, string>
            {
                ["owaspApi2023"] = owaspApi2023,
                ["owaspTop10_2025"] = owaspTop10_2025,
                ["cwe"] = cwe
            }
        };
    }

    private sealed class SarifLogDocument
    {
        [JsonPropertyName("$schema")]
        public string Schema { get; init; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; init; } = string.Empty;

        [JsonPropertyName("runs")]
        public IReadOnlyList<SarifRun> Runs { get; init; } = [];
    }

    private sealed class SarifRun
    {
        [JsonPropertyName("tool")]
        public SarifTool Tool { get; init; } = new();

        [JsonPropertyName("results")]
        public IReadOnlyList<SarifResult> Results { get; init; } = [];

        [JsonPropertyName("properties")]
        public Dictionary<string, object?>? Properties { get; init; }
    }

    private sealed class SarifTool
    {
        [JsonPropertyName("driver")]
        public SarifToolComponent Driver { get; init; } = new();
    }

    private sealed class SarifToolComponent
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("informationUri")]
        public string InformationUri { get; init; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; init; } = string.Empty;

        [JsonPropertyName("rules")]
        public IReadOnlyList<SarifReportingDescriptor> Rules { get; init; } = [];
    }

    private sealed class SarifReportingDescriptor
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("shortDescription")]
        public SarifMessage ShortDescription { get; init; } = new();

        [JsonPropertyName("fullDescription")]
        public SarifMessage FullDescription { get; init; } = new();

        [JsonPropertyName("helpUri")]
        public string HelpUri { get; init; } = string.Empty;

        [JsonPropertyName("defaultConfiguration")]
        public SarifReportingConfiguration DefaultConfiguration { get; init; } = new();

        [JsonPropertyName("properties")]
        public Dictionary<string, string> Properties { get; init; } = [];
    }

    private sealed class SarifReportingConfiguration
    {
        [JsonPropertyName("level")]
        public string Level { get; init; } = "warning";
    }

    private sealed class SarifResult
    {
        [JsonPropertyName("ruleId")]
        public string RuleId { get; init; } = string.Empty;

        [JsonPropertyName("level")]
        public string Level { get; init; } = "warning";

        [JsonPropertyName("message")]
        public SarifMessage Message { get; init; } = new();

        [JsonPropertyName("locations")]
        public IReadOnlyList<SarifLocation> Locations { get; init; } = [];

        [JsonPropertyName("suppressions")]
        public IReadOnlyList<SarifSuppression>? Suppressions { get; init; }

        [JsonPropertyName("properties")]
        public Dictionary<string, object?>? Properties { get; init; }
    }

    private sealed class SarifMessage
    {
        [JsonPropertyName("text")]
        public string Text { get; init; } = string.Empty;
    }

    private sealed class SarifLocation
    {
        [JsonPropertyName("logicalLocations")]
        public IReadOnlyList<SarifLogicalLocation> LogicalLocations { get; init; } = [];
    }

    private sealed class SarifLogicalLocation
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("fullyQualifiedName")]
        public string FullyQualifiedName { get; init; } = string.Empty;

        [JsonPropertyName("kind")]
        public string Kind { get; init; } = "member";
    }

    private sealed class SarifSuppression
    {
        [JsonPropertyName("kind")]
        public string Kind { get; init; } = "external";

        [JsonPropertyName("justification")]
        public string? Justification { get; init; }
    }
}
