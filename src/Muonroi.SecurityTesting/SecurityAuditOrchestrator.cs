// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Security.Cryptography;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Probes;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Scenarios;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting;

/// <summary>
/// Orchestrates end-to-end OSS and optional Enterprise security auditing across eight execution phases:
/// anatomy scanning, static policy evaluation, baseline suppression, 1-at-a-time boundary mutation probing,
/// optional <see cref="ISecuritySuiteEnterprisePlugin"/> execution, business-logic attack scenarios
/// (<c>MSEC201</c>–<c>MSEC205</c> and custom scenarios), pluggable IAST sink probes
/// (<c>MSEC111</c>–<c>MSEC113</c>, DI-registered, and custom probes), optional deep runtime simulation
/// (<c>MSEC301</c>–<c>MSEC308</c>), and report/graph/reproducer export
/// (portable <c>security-graph.json</c>, SARIF v2.1.0, HTML executive report, and auto-generated finding reproducers).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityAuditOrchestrator
{
    private const string AuditProfilePropertyKey = "Muonroi.SecurityTesting.AuditProfile";
    private const string AuthAdapterPropertyKey = "Muonroi.SecurityTesting.AuthAdapter";
    private const string SeededEntityIdsPropertyKey = "Muonroi.EnterpriseSecurity.SeededEntityIds";
    private const string FlowTranscriptsPropertyKey = "Muonroi.SecurityTesting.FlowTranscripts";
    private const string SignalRSurfaceRecordsPropertyKey = "Muonroi.SecurityTesting.SignalRSurfaceRecords";
    private const string EnvironmentHealthGapsPropertyKey = "Muonroi.SecurityTesting.EnvironmentHealthGaps";
    private const string AuditOutputDirectoryPropertyKey = "Muonroi.SecurityTesting.AuditOutputDirectory";
    private const string StartupReadinessStatusPropertyKey = "Muonroi.SecurityTesting.StartupReadinessStatus";

    /// <summary>
    /// Property bag key under <see cref="ISecurityTestHostContext.Properties"/> storing live cross-service
    /// mesh call telemetry (<see cref="IEnumerable{T}"/> of <see cref="SecurityMeshCallTelemetry"/> or
    /// <see cref="MeshHttpCallRecord"/>) inspected during post-phase 5xx and gRPC 13/2 reconciliation.
    /// </summary>
    public const string MeshCrossServiceCallsPropertyKey = "Muonroi.SecurityTesting.MeshCrossServiceCalls";

    private static readonly string[] ReconciledStackTraceMarkers =
    [
        "   at ",
        "System.NullReferenceException",
        "System.InvalidOperationException",
        "System.ArgumentException",
        "System.FormatException",
        "System.DivideByZeroException",
        "System.IndexOutOfRangeException",
        "StackTrace",
        "Microsoft.AspNetCore.",
        "Grpc.Core.RpcException"
    ];

    private static readonly Regex W3cTraceParentRegex = new(
        @"^[0-9a-f]{2}-(?<traceId>[0-9a-f]{32})-[0-9a-f]{16}-[0-9a-f]{2}$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions GraphJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions CanonicalGraphJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly Regex JsonErrorCodeRegex = new(
        @"""(?:errorCode|error_code|code)""\s*:\s*""(?<code>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnhandledFailureExceptionRegex = new(
        @"Unhandled\s+(?<ex>[A-Za-z_][A-Za-z0-9_.]+Exception)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DriftQuotedFieldOnRegex = new(
        @"\bon\s+'([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DriftQuotedFieldAnyRegex = new(
        @"'([^']+)'",
        RegexOptions.Compiled);

    private readonly IApiAnatomyScanner _scanner;
    private readonly StaticPolicyAuditor _staticAuditor;
    private readonly SecurityBaselineStore _baselineStore;
    private readonly ValidationCoverageRunner _validationRunner;
    private readonly SarifReportWriter _sarifWriter;
    private readonly HtmlExecutiveReportWriter _htmlWriter;
    private readonly SecuritySummaryJsonWriter _summaryWriter;
    private readonly SecurityFindingReproducerWriter _reproducerWriter;
    private readonly ILogger<SecurityAuditOrchestrator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityAuditOrchestrator"/> class.
    /// </summary>
    /// <param name="scanner">Optional anatomy scanner.</param>
    /// <param name="staticAuditor">Optional static policy auditor.</param>
    /// <param name="baselineStore">Optional security baseline store.</param>
    /// <param name="validationRunner">Optional boundary validation coverage runner.</param>
    /// <param name="sarifWriter">Optional SARIF v2.1.0 report writer.</param>
    /// <param name="logger">Optional structured logger.</param>
    /// <param name="htmlWriter">Optional HTML executive report writer.</param>
    /// <param name="reproducerWriter">Optional security finding reproducer writer.</param>
    public SecurityAuditOrchestrator(
        IApiAnatomyScanner? scanner = null,
        StaticPolicyAuditor? staticAuditor = null,
        SecurityBaselineStore? baselineStore = null,
        ValidationCoverageRunner? validationRunner = null,
        SarifReportWriter? sarifWriter = null,
        ILogger<SecurityAuditOrchestrator>? logger = null,
        HtmlExecutiveReportWriter? htmlWriter = null,
        SecurityFindingReproducerWriter? reproducerWriter = null)
    {
        _scanner = scanner ?? new ApiAnatomyScanner();
        _staticAuditor = staticAuditor ?? new StaticPolicyAuditor();
        _baselineStore = baselineStore ?? new SecurityBaselineStore();
        _validationRunner = validationRunner ?? new ValidationCoverageRunner();
        _sarifWriter = sarifWriter ?? new SarifReportWriter();
        _logger = logger ?? NullLogger<SecurityAuditOrchestrator>.Instance;
        _htmlWriter = htmlWriter ?? new HtmlExecutiveReportWriter();
        _summaryWriter = new SecuritySummaryJsonWriter();
        _reproducerWriter = reproducerWriter ?? new SecurityFindingReproducerWriter();
    }

    /// <summary>
    /// Runs the full security and validation coverage audit against <paramref name="hostContext"/>.
    /// </summary>
    /// <param name="hostContext">Active in-process security test host context.</param>
    /// <param name="options">Optional execution options (resolved from host DI or defaults when <see langword="null"/>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The consolidated <see cref="MSecurityAuditReport"/>.</returns>
    public async Task<MSecurityAuditReport> RunAuditAsync(
        ISecurityTestHostContext hostContext,
        MuonroiSecurityTestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostContext);

        Dictionary<SecurityMeshHost, int> meshCallsBaselineByHost = CaptureActiveMeshCallBaselines(hostContext, _logger);

        MuonroiSecurityTestOptions effectiveOptions = options
            ?? hostContext.Services.GetService<MuonroiSecurityTestOptions>()
            ?? new MuonroiSecurityTestOptions();

        hostContext.Properties[SimulationPropertyKeys.PerRequestTimeout] = effectiveOptions.PerRequestTimeout;
        hostContext.Properties[SimulationPropertyKeys.MaxTimeoutsPerEndpoint] = effectiveOptions.MaxTimeoutsPerEndpoint;
        _ = SecurityEndpointTimeoutGuard.GetOrCreateRegistry(hostContext);

        using IDisposable? processOutboundGuard = effectiveOptions.BlockProcessOutboundHttp
            ? ProcessOutboundHttpGuard.Acquire(hostContext, _logger)
            : null;
        if (effectiveOptions.BlockProcessOutboundHttp)
        {
            ProcessOutboundHttpGuard.RefreshAllowedEndpoints(hostContext);
        }
        bool outboundEscapeMonitorActive = effectiveOptions.BlockProcessOutboundHttp
            && ProcessOutboundHttpGuard.IsEscapeMonitorActive;
        hostContext.Properties[SimulationPropertyKeys.OutboundEscapeMonitorActive] = outboundEscapeMonitorActive;

        ulong effectiveSeed = SimulationSeedResolver.ResolveOrGenerate(effectiveOptions.SimulationSeed);
        hostContext.Properties[SimulationPropertyKeys.EffectiveSimulationSeed] = effectiveSeed;

        hostContext.Properties[AuditProfilePropertyKey] = effectiveOptions.Profile;
        if (effectiveOptions.AuthAdapter is not null)
        {
            hostContext.Properties[AuthAdapterPropertyKey] = effectiveOptions.AuthAdapter;
        }

        if (effectiveOptions.DeclaredImmutableFieldsByResource is { Count: > 0 }
            && !hostContext.Properties.ContainsKey(SimulationPropertyKeys.DeclaredImmutableFieldsByResource))
        {
            hostContext.Properties[SimulationPropertyKeys.DeclaredImmutableFieldsByResource] =
                new Dictionary<string, IReadOnlySet<string>>(
                    effectiveOptions.DeclaredImmutableFieldsByResource,
                    StringComparer.OrdinalIgnoreCase);
        }

        if (effectiveOptions.DeclaredMutableUserReferenceFieldsByResource is { Count: > 0 }
            && !hostContext.Properties.ContainsKey(SimulationPropertyKeys.DeclaredMutableUserReferenceFieldsByResource))
        {
            hostContext.Properties[SimulationPropertyKeys.DeclaredMutableUserReferenceFieldsByResource] =
                new Dictionary<string, IReadOnlySet<string>>(
                    effectiveOptions.DeclaredMutableUserReferenceFieldsByResource,
                    StringComparer.OrdinalIgnoreCase);
        }

        if (effectiveOptions.SharedTenantResources is { Count: > 0 }
            && !hostContext.Properties.ContainsKey(SimulationPropertyKeys.SharedTenantResources))
        {
            hostContext.Properties[SimulationPropertyKeys.SharedTenantResources] =
                new HashSet<string>(effectiveOptions.SharedTenantResources, StringComparer.OrdinalIgnoreCase);
        }

        if (effectiveOptions.PersonaRoleIds is { Count: > 0 }
            && !hostContext.Properties.ContainsKey(SimulationPropertyKeys.PersonaRoleIds))
        {
            hostContext.Properties[SimulationPropertyKeys.PersonaRoleIds] =
                new Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>>(effectiveOptions.PersonaRoleIds);
        }

        if (effectiveOptions.ResourceTableMappings is { Count: > 0 }
            && !hostContext.Properties.ContainsKey(SimulationPropertyKeys.ResourceTableMappings))
        {
            hostContext.Properties[SimulationPropertyKeys.ResourceTableMappings] =
                new Dictionary<string, string>(
                    effectiveOptions.ResourceTableMappings,
                    StringComparer.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(effectiveOptions.TokenRevocationEndpointId)
            && !hostContext.Properties.ContainsKey(SimulationPropertyKeys.TokenRevocationEndpointId))
        {
            hostContext.Properties[SimulationPropertyKeys.TokenRevocationEndpointId] =
                effectiveOptions.TokenRevocationEndpointId.Trim();
        }

        if (effectiveOptions.PersonaOperationalCheckEndpoints is { Count: > 0 }
            && !hostContext.Properties.ContainsKey(SimulationPropertyKeys.PersonaOperationalCheckEndpoints))
        {
            hostContext.Properties[SimulationPropertyKeys.PersonaOperationalCheckEndpoints] =
                new Dictionary<SecurityPersonaDescriptor, string>(effectiveOptions.PersonaOperationalCheckEndpoints);
        }

        // A8: Propagate resolved audit output directory to hostContext.Properties before Enterprise plugin or evidence sealing.
        if (!hostContext.Properties.TryGetValue(AuditOutputDirectoryPropertyKey, out object? existingAuditDir)
            || existingAuditDir is not string existingDirStr
            || string.IsNullOrWhiteSpace(existingDirStr))
        {
            string? resolvedAuditDir = ResolveAuditOutputDirectory(effectiveOptions);
            if (!string.IsNullOrWhiteSpace(resolvedAuditDir))
            {
                hostContext.Properties[AuditOutputDirectoryPropertyKey] = resolvedAuditDir;
            }
        }

        // 1. Extract 5-layer security anatomy graph
        MApiSecurityGraph graph = _scanner is ApiAnatomyScanner concreteScanner
            ? concreteScanner.Scan(hostContext.Services, effectiveOptions)
            : _scanner.Scan(hostContext.Services);

        // 2. Run OSS static OWASP policy gate (MSEC001 - MSEC004)
        List<MSecurityFinding> allFindings = [.. _staticAuditor.Audit(graph, effectiveOptions, hostContext.Services)];

        // 2a. Verify handler-level Math.Clamp/Math.Max pagination clamping in IL to eliminate static MSEC003 FPs
        VerifyStaticPaginationClamping(hostContext.Services, graph, allFindings, _staticAuditor);

        // 2b. Behavioral Auth Verification for static MSEC001 findings (excluding [AllowAnonymous] endpoints)
        if (effectiveOptions.EnableBehavioralAuthVerification)
        {
            await VerifyStaticMissingAuthBehaviorallyAsync(
                    hostContext,
                    graph,
                    allFindings,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // 3. Load and apply security-baseline.json if configured
        SecurityBaselineDocument? baseline = null;
        if (!string.IsNullOrWhiteSpace(effectiveOptions.BaselineFilePath))
        {
            baseline = await _baselineStore
                .LoadAsync(effectiveOptions.BaselineFilePath, cancellationToken)
                .ConfigureAwait(false);
            _baselineStore.ApplyBaseline(allFindings, baseline);
        }

        List<SecurityOracleVerificationRecord> oracleVerifications = [];

        // Defect B (Aspect 2 Step 1c): Snapshot persona rows + referencing FK descendant rows, attach
        // statement-driven immediate restore listener, and capture working per-persona GET canaries.
        using SecurityPersonaProtectionGuard personaGuard = await SecurityPersonaProtectionGuard
            .InitializeAsync(hostContext, graph, effectiveOptions, _logger, cancellationToken)
            .ConfigureAwait(false);
        personaGuard.MarkGoodCheckpoint(oracleVerifications.Count, allFindings.Count);
        using HttpClient personaCanaryClient = hostContext.CreateClient();

        // 4. Run 1-at-a-time boundary mutation validation coverage runner
        int boundaryMutationsExecuted = 0;
        int boundaryMutationsPassedAuth = 0;
        int boundaryMutationsReachedValidation = 0;
        int boundaryMutationsReachedHandler = 0;
        int unhandledServerErrors = 0;

        if (effectiveOptions.EnableBoundaryValidationRunner)
        {
            ValidationCoverageRunResult boundaryResult = await _validationRunner
                .RunAsync(hostContext, graph, effectiveOptions, cancellationToken)
                .ConfigureAwait(false);

            boundaryMutationsExecuted = boundaryResult.BoundaryMutationsExecuted;
            boundaryMutationsPassedAuth = boundaryResult.BoundaryMutationsPassedAuth;
            boundaryMutationsReachedValidation = boundaryResult.BoundaryMutationsReachedValidation;
            boundaryMutationsReachedHandler = boundaryResult.BoundaryMutationsReachedHandler;
            unhandledServerErrors = boundaryResult.UnhandledServerErrors;
            allFindings.AddRange(boundaryResult.Findings);

            _ = await personaGuard
                .VerifyCanariesAndRestoreIfLostAsync(
                    hostContext,
                    personaCanaryClient,
                    oracleVerifications,
                    allFindings,
                    _logger,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // 5. Optional Enterprise plugin (7-persona BOLA/BFLA, Mass Assignment, IAST sinks, Evidence Pack)
        int personaProbesExecuted = 0;
        int iastProbesExecuted = 0;
        int enterpriseBusinessLogicProbes = 0;
        int preEnterpriseConsumerProbes = 0;
        bool eventConsumerSimulationExecuted = false;
        string? evidencePackPath = null;
        string? evidencePackSha256 = null;
        bool enterpriseActive = false;
        List<string> unsupportedPersonas = [];
        List<string> skippedRoleGatedEndpoints = [];
        List<SecurityAsyncSurfaceRecord> asyncSurfaceRecords = [];

        ISecuritySuiteEnterprisePlugin? enterprisePlugin = null;
        if (effectiveOptions.EnableEnterprisePluginIfRegistered)
        {
            enterprisePlugin = hostContext.Services.GetService<ISecuritySuiteEnterprisePlugin>();
            if (enterprisePlugin is not null)
            {
                // A4: Run EventConsumerSecuritySimulationModule BEFORE Enterprise BOLA so consumer-persisted SQL rows
                // are present in the database before stateful BOLA/BFLA probes execute (deduplicated in Phase 8).
                if (effectiveOptions.EnableEventConsumerSimulation)
                {
                    eventConsumerSimulationExecuted = true;
                    preEnterpriseConsumerProbes = await ExecutePreEnterpriseEventConsumerSimulationAsync(
                            hostContext,
                            graph,
                            effectiveOptions,
                            allFindings,
                            asyncSurfaceRecords,
                            oracleVerifications,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                enterpriseActive = true;
                hostContext.Properties["Muonroi.EnterpriseSecurity.DeferRuntimeRoleMatrixToPostSimulation"] = true;
                _logger.LogInformation(
                    "[SecurityAuditOrchestrator] Executing Enterprise security plugin {PluginType}.",
                    enterprisePlugin.GetType().FullName);

                MSecurityEnterpriseRunResult enterpriseResult = await enterprisePlugin
                    .ExecuteEnterpriseAuditAsync(hostContext, graph, cancellationToken)
                    .ConfigureAwait(false);

                allFindings.AddRange(enterpriseResult.Findings);
                personaProbesExecuted = enterpriseResult.PersonaProbesExecuted;
                iastProbesExecuted = enterpriseResult.IastProbesExecuted;
                enterpriseBusinessLogicProbes = enterpriseResult.BusinessLogicProbesExecuted;
                evidencePackPath = enterpriseResult.EvidencePackFilePath;
                evidencePackSha256 = enterpriseResult.EvidencePackSha256;
                if (enterpriseResult.UnsupportedPersonas.Count > 0)
                {
                    unsupportedPersonas.AddRange(enterpriseResult.UnsupportedPersonas);
                }

                if (enterpriseResult.SkippedRoleGatedEndpoints.Count > 0)
                {
                    skippedRoleGatedEndpoints.AddRange(enterpriseResult.SkippedRoleGatedEndpoints);
                }

                if (enterpriseResult.OracleVerifications.Count > 0)
                {
                    oracleVerifications.AddRange(enterpriseResult.OracleVerifications);
                }

                _ = await personaGuard
                    .VerifyCanariesAndRestoreIfLostAsync(
                        hostContext,
                        personaCanaryClient,
                        oracleVerifications,
                        allFindings,
                        _logger,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // 5a. Aspect 2 Step 2c: Behaviorally verify static GET MSEC202 candidates AFTER Enterprise has run
        // (so zero-setup PersonaTokenMinter, EnterpriseSecurityAuditOptions.AuthAdapter, and auto-seeded rows
        // are all active). Resolves active adapter identically to other checks; never returns silently.
        if (effectiveOptions.EnableBehavioralAuthVerification)
        {
            try
            {
                await VerifyStaticPrivilegeReadFindingsBehaviorallyAsync(
                        hostContext,
                        personaCanaryClient,
                        graph,
                        effectiveOptions,
                        allFindings,
                        oracleVerifications,
                        personaGuard,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordPhaseFailure(hostContext, oracleVerifications, "BehavioralAuthVerification", ex);
            }
        }

        // 6. Business-Logic Attack Scenarios (custom DSL scenarios, DI-registered scenarios, and built-in OSS packs)
        int ossScenarioProbes = 0;
        try
        {
            ossScenarioProbes = await ExecuteBusinessLogicScenariosAsync(
                    hostContext,
                    graph,
                    effectiveOptions,
                    allFindings,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordPhaseFailure(hostContext, oracleVerifications, "BusinessLogicScenarios", ex);
        }

        int businessLogicProbesExecuted = enterpriseBusinessLogicProbes + preEnterpriseConsumerProbes + ossScenarioProbes;

        if (ossScenarioProbes > 0)
        {
            try
            {
                _ = await personaGuard
                    .VerifyCanariesAndRestoreIfLostAsync(
                        hostContext,
                        personaCanaryClient,
                        oracleVerifications,
                        allFindings,
                        _logger,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordPhaseFailure(hostContext, oracleVerifications, "PersonaCanaryRestoreAfterScenarios", ex);
            }
        }

        // 7. Pluggable IAST Sink Probes (custom probes, DI-registered probes, and built-in OSS sink probes MSEC111-MSEC113)
        int ossIastProbes = 0;
        try
        {
            ossIastProbes = await ExecuteIastProbesAsync(
                    hostContext,
                    graph,
                    effectiveOptions,
                    allFindings,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordPhaseFailure(hostContext, oracleVerifications, "IastProbes", ex);
        }

        iastProbesExecuted += ossIastProbes;

        if (ossIastProbes > 0)
        {
            try
            {
                _ = await personaGuard
                    .VerifyCanariesAndRestoreIfLostAsync(
                        hostContext,
                        personaCanaryClient,
                        oracleVerifications,
                        allFindings,
                        _logger,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordPhaseFailure(hostContext, oracleVerifications, "PersonaCanaryRestoreAfterIast", ex);
            }
        }

        // 8. Deep Runtime Simulation (DI integrity, middleware lifecycle, combinatorial flows, inside-out oracle, custom modules)
        int simulationFlowChainsExecuted = 0;
        int simulationFlowChainsAttempted = 0;
        int simulationFlowChainsCompleted = 0;
        int simulationFlowChainsEvaluated = 0;
        IReadOnlyList<SecurityFlowTranscript> flowTranscripts = [];
        IReadOnlyDictionary<string, FlowChainTypeStats> flowChainsByType =
            new Dictionary<string, FlowChainTypeStats>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, int> flowGraphEdgesBySource =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<EndpointArchetypeSummaryRecord> endpointArchetypeSummary = [];
        IReadOnlyList<SecurityPersonaOperationalStatusRecord> personaOperationalStatuses = [];
        IReadOnlyList<SecurityPersonaResourceCapabilityRecord> personaResourceCapabilities = [];
        IReadOnlyList<string> ownershipUnverifiedEndpoints = [];
        bool tokenRevocationEndpointDeclared = !string.IsNullOrWhiteSpace(effectiveOptions.TokenRevocationEndpointId)
            || (hostContext.Properties.TryGetValue(SimulationPropertyKeys.TokenRevocationEndpointId, out object? rawTokenRevokeId)
                && rawTokenRevokeId is string rawTokenRevokeStr
                && !string.IsNullOrWhiteSpace(rawTokenRevokeStr));
        string? tokenRevocationCoverageWarning = null;
        int simulationRequestsUsed = 0;
        int simulationMaxRequests = 0;
        int budgetExhaustedChainsCount = 0;
        IReadOnlyDictionary<string, int> budgetExhaustedChainsByType =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (effectiveOptions.EnableDeepRuntimeSimulation)
        {
            try
            {
                (
                    int flowChains,
                    int flowChainsAttempted,
                    int flowChainsCompleted,
                    int flowChainsEvaluated,
                    int simulationProbes,
                    IReadOnlyList<SecurityFlowTranscript> capturedTranscripts,
                    IReadOnlyList<SecurityAsyncSurfaceRecord> simulationSurfaces,
                    IReadOnlyList<SecurityOracleVerificationRecord> simulationOracleVerifications,
                    IReadOnlyDictionary<string, FlowChainTypeStats> mergedFlowChainsByType,
                    IReadOnlyDictionary<string, int> mergedFlowGraphEdgesBySource,
                    IReadOnlyList<EndpointArchetypeSummaryRecord> mergedEndpointArchetypeSummary,
                    IReadOnlyList<SecurityPersonaOperationalStatusRecord> mergedPersonaOperationalStatuses,
                    IReadOnlyList<SecurityPersonaResourceCapabilityRecord> mergedPersonaResourceCapabilities,
                    IReadOnlyList<string> mergedOwnershipUnverifiedEndpoints,
                    bool mergedTokenRevocationDeclared,
                    string? mergedTokenRevocationWarning,
                    int mergedSimulationRequestsUsed,
                    int mergedSimulationMaxRequests,
                    int mergedBudgetExhaustedChainsCount,
                    IReadOnlyDictionary<string, int> mergedBudgetExhaustedChainsByType
                ) = await ExecuteDeepSimulationAsync(
                        hostContext,
                        graph,
                        effectiveOptions,
                        allFindings,
                        skipEventConsumerSimulation: eventConsumerSimulationExecuted,
                        cancellationToken)
                    .ConfigureAwait(false);

                simulationFlowChainsExecuted = flowChains;
                simulationFlowChainsAttempted = flowChainsAttempted;
                simulationFlowChainsCompleted = flowChainsCompleted;
                simulationFlowChainsEvaluated = flowChainsEvaluated;
                businessLogicProbesExecuted += simulationProbes;
                flowTranscripts = capturedTranscripts;
                flowChainsByType = mergedFlowChainsByType;
                flowGraphEdgesBySource = mergedFlowGraphEdgesBySource;
                endpointArchetypeSummary = mergedEndpointArchetypeSummary;
                personaOperationalStatuses = mergedPersonaOperationalStatuses;
                personaResourceCapabilities = mergedPersonaResourceCapabilities;
                ownershipUnverifiedEndpoints = mergedOwnershipUnverifiedEndpoints;
                tokenRevocationEndpointDeclared = tokenRevocationEndpointDeclared || mergedTokenRevocationDeclared;
                tokenRevocationCoverageWarning = tokenRevocationEndpointDeclared ? null : mergedTokenRevocationWarning;
                simulationRequestsUsed = mergedSimulationRequestsUsed;
                simulationMaxRequests = mergedSimulationMaxRequests;
                budgetExhaustedChainsCount = mergedBudgetExhaustedChainsCount;
                budgetExhaustedChainsByType = mergedBudgetExhaustedChainsByType;
                if (simulationSurfaces.Count > 0)
                {
                    asyncSurfaceRecords.AddRange(simulationSurfaces);
                }

                if (simulationOracleVerifications.Count > 0)
                {
                    oracleVerifications.AddRange(simulationOracleVerifications);
                }

                _ = await personaGuard
                    .VerifyCanariesAndRestoreIfLostAsync(
                        hostContext,
                        personaCanaryClient,
                        oracleVerifications,
                        allFindings,
                        _logger,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordPhaseFailure(hostContext, oracleVerifications, "DeepRuntimeSimulation", ex);
            }
        }

        // 7b. Execute deferred Enterprise Runtime Role Matrix LAST (after every other OSS, Enterprise,
        // business-logic, IAST, and deep-simulation phase has finished) so matrix write cells can NEVER
        // alter state needed by any other rule and findings corroborate/deduplicate cleanly against prior rules.
        if (enterprisePlugin is not null)
        {
            try
            {
                MSecurityEnterpriseRunResult? roleMatrixResult = await enterprisePlugin
                    .ExecutePostSimulationRoleMatrixAsync(hostContext, graph, allFindings, cancellationToken)
                    .ConfigureAwait(false);
                if (roleMatrixResult is not null)
                {
                    if (roleMatrixResult.Findings.Count > 0)
                    {
                        allFindings.AddRange(roleMatrixResult.Findings);
                    }

                    personaProbesExecuted += roleMatrixResult.PersonaProbesExecuted;
                    if (roleMatrixResult.OracleVerifications.Count > 0)
                    {
                        oracleVerifications.AddRange(roleMatrixResult.OracleVerifications);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordPhaseFailure(hostContext, oracleVerifications, "PostSimulationRoleMatrix", ex);
            }
        }

        // Merge PersonaLost fallback records emitted by SecurityPersonaProtectionGuard.
        IReadOnlyList<SecurityOracleVerificationRecord> personaGuardRecords = personaGuard.OracleVerifications;
        if (personaGuardRecords.Count > 0)
        {
            HashSet<string> existingPersonaGuardKeys = new(
                oracleVerifications
                    .Where(static r =>
                        string.Equals(r.Reason, SecurityPersonaProtectionGuard.PersonaLostReason, StringComparison.OrdinalIgnoreCase))
                    .Select(static r => $"{r.RuleId}|{r.EndpointId}|{r.Reason}|{r.Persona}"),
                StringComparer.OrdinalIgnoreCase);

            foreach (SecurityOracleVerificationRecord pgRec in personaGuardRecords)
            {
                if (existingPersonaGuardKeys.Add($"{pgRec.RuleId}|{pgRec.EndpointId}|{pgRec.Reason}|{pgRec.Persona}"))
                {
                    oracleVerifications.Add(pgRec);
                }
            }
        }

        // Merge any per-request timeout (RequestTimedOut) and OutboundEscaped NotEvaluated records captured across all phases.
        SecurityEndpointTimeoutRegistry? timeoutRegistry = SecurityEndpointTimeoutGuard.TryGetRegistry(hostContext);
        if (timeoutRegistry is not null)
        {
            HashSet<string> existingSkipKeys = new(
                oracleVerifications
                    .Where(static r =>
                        string.Equals(r.Reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(r.Reason, SecurityEndpointTimeoutGuard.OutboundEscapedReason, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(r.Reason, RuntimeFailureClassifier.DependencyBlockedByScanReason, StringComparison.OrdinalIgnoreCase))
                    .Select(static r => $"{r.RuleId}|{r.EndpointId}|{r.Reason}"),
                StringComparer.OrdinalIgnoreCase);

            foreach (SecurityOracleVerificationRecord skipRecord in timeoutRegistry.OracleVerifications)
            {
                if (existingSkipKeys.Add($"{skipRecord.RuleId}|{skipRecord.EndpointId}|{skipRecord.Reason}"))
                {
                    oracleVerifications.Add(skipRecord);
                }
            }
        }

        List<SecurityBlockedOutboundCallRecord> blockedOutboundExternalCalls = CollectBlockedOutboundExternalCalls(hostContext);
        List<SecurityOutboundEscapeRecord> outboundEscapedCalls = CollectOutboundEscapedCalls(hostContext);
        bool effectiveOutboundEscapeMonitorActive = outboundEscapeMonitorActive
            || (hostContext.Properties.TryGetValue(SimulationPropertyKeys.OutboundEscapeMonitorActive, out object? rawMonActive)
                && rawMonActive is true);

        // Merge SignalR surface records emitted by IAST probes (e.g. SignalRHubAuthorizationProbe)
        if (hostContext.Properties.TryGetValue(SignalRSurfaceRecordsPropertyKey, out object? rawSignalR)
            && rawSignalR is IEnumerable<SecurityAsyncSurfaceRecord> signalRSurfaces)
        {
            asyncSurfaceRecords.AddRange(signalRSurfaces);
        }

        graph.AsyncSurfaces = asyncSurfaceRecords;
        string finalGraphSha256 = ComputeCanonicalGraphSha256(graph);

        // Reconcile any unreported HTTP 5xx middleware observations and live peer gRPC 13/2 calls
        // BEFORE consolidation so reconciled findings participate in cross-rule deduplication.
        ReconcileUnreportedServerErrors(hostContext, graph, allFindings, meshCallsBaselineByHost, _logger, oracleVerifications);

        // Deduplicate static+runtime MSEC202/MSEC111, deduplicate SchemaProvisioningGap across MSEC303+MSEC307,
        // and collapse repeated sandbox-blocked / DownstreamUnavailable Info findings.
        ConsolidateFindings(allFindings);

        // Class A: Downgrade any runtime-promoted MSEC001 High to Info if the endpoint returned 401/403 for ANY
        // persona or input during the run (proving per-row/in-code authorization) without a proven private-row leak.
        ReconcileMsec001WithRuntimeAuthorizationEvidence(allFindings, oracleVerifications, flowTranscripts, graph);

        // Dev-Ready Report reconciliation (DR-1, DR-2, DR-3):
        // - DR-1: drop static-only authorization findings contradicted by runtime 401/403 refusal.
        // - DR-2: convert scan-environment MSEC307 5xx into NotEvaluated: DependencyUnavailableInScan and
        //         collapse systemic host failures (>=50% of endpoints) into one environment warning.
        // - DR-3: group MSEC101, MSEC306, and MSEC307 findings by shared root cause.
        DevReadyReportReconciler.Reconcile(allFindings, oracleVerifications, graph, hostContext);

        // Count unhandled application 5xx crashes observed across deep simulation modules as well as boundary probes
        // so Coverage.UnhandledServerErrors stays consistent with reported runtime crash findings.
        int simulationUnhandled5xx = CountSimulationUnhandledServerErrors(allFindings);
        unhandledServerErrors += simulationUnhandled5xx;

        ISecurityAuthAdapter? resolvedAuthAdapter = ResolveActiveAuthAdapter(hostContext, effectiveOptions);
        if (resolvedAuthAdapter is not null)
        {
            foreach (SecurityPersonaDescriptor persona in Enum.GetValues<SecurityPersonaDescriptor>())
            {
                if (!resolvedAuthAdapter.SupportsPersona(persona))
                {
                    string personaName = persona.ToString();
                    if (!unsupportedPersonas.Contains(personaName, StringComparer.OrdinalIgnoreCase))
                    {
                        unsupportedPersonas.Add(personaName);
                    }
                }
            }
        }

        string authSchemeName = !string.IsNullOrWhiteSpace(resolvedAuthAdapter?.SchemeName)
            ? resolvedAuthAdapter.SchemeName
            : (enterpriseActive ? "PersonaTokenMinter" : "Default");

        SecurityOwnerBaselineTelemetry? ownerBaselineTelemetry =
            hostContext.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawOwnerTelemetry)
            && rawOwnerTelemetry is SecurityOwnerBaselineTelemetry typedOwnerTelemetry
                ? typedOwnerTelemetry
                : null;

        MSecurityCoverageAxisReport coverage = BuildCoverageAxisReport(
            graph.Endpoints.Count,
            boundaryMutationsExecuted,
            unhandledServerErrors,
            personaProbesExecuted,
            iastProbesExecuted,
            businessLogicProbesExecuted,
            simulationFlowChainsExecuted,
            asyncSurfaceRecords,
            authSchemeName,
            unsupportedPersonas,
            skippedRoleGatedEndpoints,
            oracleVerifications,
            allFindings,
            ownerBaselineTelemetry,
            boundaryMutationsPassedAuth,
            boundaryMutationsReachedValidation,
            boundaryMutationsReachedHandler,
            simulationFlowChainsAttempted,
            simulationFlowChainsCompleted,
            simulationFlowChainsEvaluated,
            flowChainsByType,
            flowGraphEdgesBySource,
            endpointArchetypeSummary,
            effectiveSeed,
            personaOperationalStatuses,
            personaResourceCapabilities,
            ownershipUnverifiedEndpoints,
            tokenRevocationEndpointDeclared,
            tokenRevocationCoverageWarning,
            simulationRequestsUsed,
            simulationMaxRequests,
            budgetExhaustedChainsCount,
            budgetExhaustedChainsByType);

        coverage.DependencyVersionDrift = DependencyVersionDriftDetector.DetectForApplication(
            graph.ApplicationName,
            graph.Endpoints,
            _logger);
        coverage.FidelityViolations = DependencyVersionDriftDetector.ToFidelityViolations(
            coverage.DependencyVersionDrift);

        // DR-4 & DR-5: Populate coverage disclosure and dev-view / resilience / hygiene counts.
        DevReadyReportReconciler.PopulateDisclosureAndCategoryCounts(coverage, graph, allFindings);

        IReadOnlyList<SecurityRuntimeAssemblyProvenance> runtimeProvenance = CollectRuntimeProvenance(_logger);
        IReadOnlyList<string> environmentHealthGaps =
            hostContext.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? rawHealthGaps)
            && rawHealthGaps is IEnumerable<string> typedHealthGaps
                ? typedHealthGaps
                    .Where(static g => !string.IsNullOrWhiteSpace(g))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : [];
        string? startupReadinessStatus =
            hostContext.Properties.TryGetValue(StartupReadinessStatusPropertyKey, out object? rawReadinessStatus)
            && rawReadinessStatus is string readinessString
            && !string.IsNullOrWhiteSpace(readinessString)
                ? readinessString
                : null;

        MSecurityAuditReport report = new()
        {
            Graph = graph,
            Findings = allFindings,
            MinimumBlockingSeverity = effectiveOptions.MinimumBlockingSeverity,
            Coverage = coverage,
            EvidencePackFilePath = evidencePackPath,
            EvidencePackSha256 = evidencePackSha256,
            FlowTranscripts = flowTranscripts,
            AsyncSurfaceExecution = asyncSurfaceRecords,
            RuntimeProvenance = runtimeProvenance,
            OracleVerifications = oracleVerifications.AsReadOnly(),
            FinalGraphSha256 = finalGraphSha256,
            BlockedOutboundExternalCalls = blockedOutboundExternalCalls,
            OutboundEscapedCalls = outboundEscapedCalls,
            OutboundEscapeMonitorActive = effectiveOutboundEscapeMonitorActive,
            EnvironmentHealthGaps = environmentHealthGaps,
            StartupReadinessStatus = startupReadinessStatus
        };

        // 8b. Finalize Enterprise compliance evidence pack post-consolidation so it seals final findings,
        // FinalGraphSha256, and consolidated probe totals (including OSS IAST probes) before writing reports.
        if (enterprisePlugin is not null)
        {
            try
            {
                (string? finalPackPath, string? finalPackSha256) = await enterprisePlugin
                    .FinalizeEvidencePackAsync(report, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(finalPackPath))
                {
                    report.EvidencePackFilePath = finalPackPath;
                    report.EvidencePackSha256 = finalPackSha256;
                }
                else if (!string.IsNullOrWhiteSpace(finalPackSha256))
                {
                    report.EvidencePackSha256 = finalPackSha256;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordPhaseFailure(hostContext, oracleVerifications, "FinalizeEvidencePack", ex);
                if (hostContext.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? refreshedGapsObj)
                    && refreshedGapsObj is IEnumerable<string> refreshedGaps)
                {
                    report.EnvironmentHealthGaps = refreshedGaps
                        .Where(static g => !string.IsNullOrWhiteSpace(g))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                report.OracleVerifications = oracleVerifications.AsReadOnly();
            }
        }

        // 9. Export portable security-graph.json mindmap if requested
        if (!string.IsNullOrWhiteSpace(effectiveOptions.GraphOutputPath))
        {
            await WriteSecurityGraphAsync(report.Graph, effectiveOptions.GraphOutputPath, cancellationToken)
                .ConfigureAwait(false);
        }

        // 10. Export SARIF v2.1.0 report if requested
        if (!string.IsNullOrWhiteSpace(effectiveOptions.SarifOutputPath))
        {
            await _sarifWriter
                .WriteToFileAsync(report, effectiveOptions.SarifOutputPath, cancellationToken)
                .ConfigureAwait(false);
        }

        // 11. Export HTML executive report if requested
        if (!string.IsNullOrWhiteSpace(effectiveOptions.HtmlReportOutputPath))
        {
            await _htmlWriter
                .WriteToFileAsync(report, effectiveOptions.HtmlReportOutputPath, cancellationToken)
                .ConfigureAwait(false);
        }

        // 11b. Export canonical developer-ready summary JSON (explicit SummaryOutputPath or collision-free sibling of SARIF/HTML)
        string? canonicalSummaryPath = !string.IsNullOrWhiteSpace(effectiveOptions.SummaryOutputPath)
            ? effectiveOptions.SummaryOutputPath
            : SecuritySummaryJsonWriter.DeriveDefaultSummaryOutputPath(
                effectiveOptions.SarifOutputPath,
                effectiveOptions.HtmlReportOutputPath);
        if (!string.IsNullOrWhiteSpace(canonicalSummaryPath))
        {
            string resolvedSummaryPath = Path.GetFullPath(canonicalSummaryPath);
            await _summaryWriter
                .WriteToFileAsync(report, resolvedSummaryPath, cancellationToken)
                .ConfigureAwait(false);
            report.CanonicalSummaryOutputPath = resolvedSummaryPath;
        }

        // 12. Export finding reproducer bundle when blocking failures exist
        if (!string.IsNullOrWhiteSpace(effectiveOptions.ReproducerOutputDirectory) && report.HasBlockingFailures)
        {
            await _reproducerWriter
                .WriteAllAsync(
                    report,
                    effectiveOptions.ReproducerOutputDirectory,
                    effectiveOptions.ReproducerBaseUrl,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        _logger.LogInformation(
            "[SecurityAuditOrchestrator] Completed security audit for {ApplicationName}: {TotalFindings} findings (Blocking={HasBlockingFailures}).",
            graph.ApplicationName,
            report.Findings.Count,
            report.HasBlockingFailures);

        return report;
    }

    private async Task<int> ExecuteBusinessLogicScenariosAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions effectiveOptions,
        List<MSecurityFinding> allFindings,
        CancellationToken cancellationToken)
    {
        List<ISecurityAttackScenario> scenarios = [];
        HashSet<string> seenScenarioNames = new(StringComparer.OrdinalIgnoreCase);

        void AddScenarioIfUnique(ISecurityAttackScenario? scenario)
        {
            if (scenario is null || string.IsNullOrWhiteSpace(scenario.Name))
            {
                return;
            }

            if (seenScenarioNames.Add(scenario.Name))
            {
                scenarios.Add(scenario);
            }
        }

        foreach (ISecurityAttackScenario customScenario in effectiveOptions.CustomScenarios)
        {
            AddScenarioIfUnique(customScenario);
        }

        foreach (ISecurityAttackScenario registeredScenario in hostContext.Services.GetServices<ISecurityAttackScenario>())
        {
            AddScenarioIfUnique(registeredScenario);
        }

        if (effectiveOptions.EnableBuiltInBusinessLogicPacks)
        {
            AddScenarioIfUnique(new WebhookForgeryAndReplayScenario());
            AddScenarioIfUnique(new BulkAmplificationAndRateLimitScenario(effectiveOptions.BulkAmplificationItemCount));
        }

        if (scenarios.Count == 0)
        {
            return 0;
        }

        IReadOnlyDictionary<string, string> seededEntityIds =
            hostContext.Properties.TryGetValue(SeededEntityIdsPropertyKey, out object? rawSeeded)
            && rawSeeded is IReadOnlyDictionary<string, string> typedSeeded
                ? typedSeeded
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ISecurityAuthAdapter? activeAuthAdapter = ResolveActiveAuthAdapter(hostContext, effectiveOptions);

        using HttpClient scenarioClient = hostContext.CreateClient();
        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = scenarioClient,
            AuthAdapter = activeAuthAdapter,
            Profile = effectiveOptions.Profile,
            SeededEntityIds = seededEntityIds
        };

        int totalProbesExecuted = 0;

        foreach (ISecurityAttackScenario scenario in scenarios)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                SecurityScenarioResult result = await scenario
                    .ExecuteAsync(scenarioContext, cancellationToken)
                    .ConfigureAwait(false);

                if (result is not null)
                {
                    allFindings.AddRange(result.Findings);
                    totalProbesExecuted += result.ProbesExecuted;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[SecurityAuditOrchestrator] Business-logic attack scenario '{ScenarioName}' ({RuleId}) failed: {Message}",
                    scenario.Name,
                    scenario.RuleId,
                    ex.Message);
            }
        }

        return totalProbesExecuted;
    }

    private async Task<int> ExecuteIastProbesAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions effectiveOptions,
        List<MSecurityFinding> allFindings,
        CancellationToken cancellationToken)
    {
        List<ISecurityIastProbe> probes = [];
        HashSet<string> seenProbeNames = new(StringComparer.OrdinalIgnoreCase);

        void AddProbeIfUnique(ISecurityIastProbe? probe)
        {
            if (probe is null || string.IsNullOrWhiteSpace(probe.Name))
            {
                return;
            }

            if (seenProbeNames.Add(probe.Name))
            {
                probes.Add(probe);
            }
        }

        foreach (ISecurityIastProbe customProbe in effectiveOptions.CustomIastProbes)
        {
            AddProbeIfUnique(customProbe);
        }

        foreach (ISecurityIastProbe registeredProbe in hostContext.Services.GetServices<ISecurityIastProbe>())
        {
            AddProbeIfUnique(registeredProbe);
        }

        if (effectiveOptions.EnableBuiltInSinkProbes)
        {
            AddProbeIfUnique(new DeserializationAndNestingProbe());
            AddProbeIfUnique(new SignalRHubAuthorizationProbe());
            AddProbeIfUnique(new OpenRedirectAndHeadersProbe(effectiveOptions.EnforceStrictSecurityHeaders));
        }

        if (probes.Count == 0)
        {
            return 0;
        }

        IReadOnlyDictionary<string, string> seededEntityIds =
            hostContext.Properties.TryGetValue(SeededEntityIdsPropertyKey, out object? rawSeeded)
            && rawSeeded is IReadOnlyDictionary<string, string> typedSeeded
                ? typedSeeded
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ISecurityAuthAdapter? activeAuthAdapter = ResolveActiveAuthAdapter(hostContext, effectiveOptions);

        using HttpClient probeClient = hostContext.CreateClient();
        SecurityScenarioContext probeContext = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = probeClient,
            AuthAdapter = activeAuthAdapter,
            Profile = effectiveOptions.Profile,
            SeededEntityIds = seededEntityIds
        };

        int totalProbesExecuted = 0;

        foreach (ISecurityIastProbe probe in probes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                SecurityIastProbeResult result = await probe
                    .ProbeAsync(probeContext, cancellationToken)
                    .ConfigureAwait(false);

                if (result is not null)
                {
                    allFindings.AddRange(result.Findings);
                    totalProbesExecuted += result.ProbesExecuted;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[SecurityAuditOrchestrator] IAST sink probe '{ProbeName}' ({RuleId}) failed: {Message}",
                    probe.Name,
                    probe.RuleId,
                    ex.Message);
            }
        }

        return totalProbesExecuted;
    }

    private static string? ResolveAuditOutputDirectory(MuonroiSecurityTestOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ReproducerOutputDirectory))
        {
            string full = Path.GetFullPath(options.ReproducerOutputDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.GetDirectoryName(full) ?? full;
        }

        if (!string.IsNullOrWhiteSpace(options.SimulationCheckpointOutputPath))
        {
            return Path.GetDirectoryName(Path.GetFullPath(options.SimulationCheckpointOutputPath));
        }

        if (!string.IsNullOrWhiteSpace(options.HtmlReportOutputPath))
        {
            return Path.GetDirectoryName(Path.GetFullPath(options.HtmlReportOutputPath));
        }

        if (!string.IsNullOrWhiteSpace(options.SarifOutputPath))
        {
            return Path.GetDirectoryName(Path.GetFullPath(options.SarifOutputPath));
        }

        if (!string.IsNullOrWhiteSpace(options.GraphOutputPath))
        {
            return Path.GetDirectoryName(Path.GetFullPath(options.GraphOutputPath));
        }

        return null;
    }

    private async Task<(string TenantAId, string UserAId, string TenantBId, string UserBId)> ResolvePersonaIdentitiesFromAdapterAsync(
        ISecurityAuthAdapter? authAdapter,
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        CancellationToken cancellationToken)
    {
        string tenantA = "tenant-a";
        string userA = "user-a";
        string tenantB = "tenant-b";
        string userB = "user-b";

        if (authAdapter is null)
        {
            return (tenantA, userA, tenantB, userB);
        }

        MApiSecurityEndpointNode sampleEndpoint = graph.Endpoints.Count > 0
            ? graph.Endpoints[0]
            : new MApiSecurityEndpointNode { EndpointId = "GET /" };

        try
        {
            SecurityAuthEnvelope ownerEnvelope = await authAdapter
                .AuthenticateAsync(
                    new SecurityPersonaAuthRequest
                    {
                        Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                        Endpoint = sampleEndpoint,
                        HostServices = hostContext.Services,
                        TenantId = tenantA,
                        UserId = userA
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ownerEnvelope.ClaimTenantId))
            {
                tenantA = ownerEnvelope.ClaimTenantId;
            }
            else if (!string.IsNullOrWhiteSpace(ownerEnvelope.TenantHeaderValue))
            {
                tenantA = ownerEnvelope.TenantHeaderValue;
            }

            if (!string.IsNullOrWhiteSpace(ownerEnvelope.SubjectUserId))
            {
                userA = ownerEnvelope.SubjectUserId;
            }

            SecurityAuthEnvelope crossEnvelope = await authAdapter
                .AuthenticateAsync(
                    new SecurityPersonaAuthRequest
                    {
                        Persona = SecurityPersonaDescriptor.CrossTenantAttacker,
                        Endpoint = sampleEndpoint,
                        HostServices = hostContext.Services,
                        TenantId = tenantB,
                        UserId = userB
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(crossEnvelope.ClaimTenantId))
            {
                tenantB = crossEnvelope.ClaimTenantId;
            }
            else if (!string.IsNullOrWhiteSpace(crossEnvelope.TenantHeaderValue))
            {
                tenantB = crossEnvelope.TenantHeaderValue;
            }

            if (!string.IsNullOrWhiteSpace(crossEnvelope.SubjectUserId))
            {
                userB = crossEnvelope.SubjectUserId;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Could not resolve persona identities from AuthAdapter: {Message}",
                ex.Message);
        }

        return (tenantA, userA, tenantB, userB);
    }

    private async Task<int> ExecutePreEnterpriseEventConsumerSimulationAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions effectiveOptions,
        List<MSecurityFinding> allFindings,
        List<SecurityAsyncSurfaceRecord> asyncSurfaceRecords,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> seededEntityIds =
            hostContext.Properties.TryGetValue(SeededEntityIdsPropertyKey, out object? rawSeeded)
            && rawSeeded is IReadOnlyDictionary<string, string> typedSeeded
                ? typedSeeded
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ISecurityAuthAdapter? activeAuthAdapter = ResolveActiveAuthAdapter(hostContext, effectiveOptions);

        (string resolvedTenantAId, string resolvedUserAId, string resolvedTenantBId, string resolvedUserBId) =
            await ResolvePersonaIdentitiesFromAdapterAsync(activeAuthAdapter, hostContext, graph, cancellationToken).ConfigureAwait(false);

        using HttpClient consumerClient = hostContext.CreateClient();
        SecurityScenarioContext consumerContext = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = consumerClient,
            AuthAdapter = activeAuthAdapter,
            Profile = effectiveOptions.Profile,
            SeededEntityIds = seededEntityIds,
            TenantAId = resolvedTenantAId,
            UserAId = resolvedUserAId,
            TenantBId = resolvedTenantBId,
            UserBId = resolvedUserBId
        };

        EventConsumerSecuritySimulationModule consumerModule = new(effectiveOptions);
        try
        {
            SecurityDeepSimulationModuleResult result = await consumerModule
                .ExecuteAsync(consumerContext, cancellationToken)
                .ConfigureAwait(false);

            if (result is not null)
            {
                allFindings.AddRange(result.Findings);
                if (result.SurfaceRecords.Count > 0)
                {
                    asyncSurfaceRecords.AddRange(result.SurfaceRecords);
                }

                if (result.OracleVerifications.Count > 0)
                {
                    oracleVerifications.AddRange(result.OracleVerifications);
                }

                return result.ProbesExecuted;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[SecurityAuditOrchestrator] Pre-Enterprise EventConsumerSecuritySimulationModule failed: {Message}",
                ex.Message);
        }

        return 0;
    }

    private async Task<(
        int FlowChainsExecuted,
        int FlowChainsAttempted,
        int FlowChainsCompleted,
        int FlowChainsEvaluated,
        int ProbesExecuted,
        IReadOnlyList<SecurityFlowTranscript> Transcripts,
        IReadOnlyList<SecurityAsyncSurfaceRecord> SurfaceRecords,
        IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications,
        IReadOnlyDictionary<string, FlowChainTypeStats> FlowChainsByType,
        IReadOnlyDictionary<string, int> FlowGraphEdgesBySource,
        IReadOnlyList<EndpointArchetypeSummaryRecord> EndpointArchetypeSummary,
        IReadOnlyList<SecurityPersonaOperationalStatusRecord> PersonaOperationalStatuses,
        IReadOnlyList<SecurityPersonaResourceCapabilityRecord> PersonaResourceCapabilities,
        IReadOnlyList<string> OwnershipUnverifiedEndpoints,
        bool TokenRevocationEndpointDeclared,
        string? TokenRevocationCoverageWarning,
        int SimulationRequestsUsed,
        int SimulationMaxRequests,
        int BudgetExhaustedChainsCount,
        IReadOnlyDictionary<string, int> BudgetExhaustedChainsByType
    )> ExecuteDeepSimulationAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions effectiveOptions,
        List<MSecurityFinding> allFindings,
        bool skipEventConsumerSimulation,
        CancellationToken cancellationToken)
    {
        List<ISecurityDeepSimulationModule> modules = [];
        HashSet<string> seenModuleNames = new(StringComparer.OrdinalIgnoreCase);

        void AddModuleIfUnique(ISecurityDeepSimulationModule? module)
        {
            if (module is null || string.IsNullOrWhiteSpace(module.Name))
            {
                return;
            }

            if (skipEventConsumerSimulation
                && string.Equals(module.Name, "EventConsumerSecuritySimulationModule", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (seenModuleNames.Add(module.Name))
            {
                modules.Add(module);
            }
        }

        AddModuleIfUnique(new DiContainerIntegrityAuditor());
        AddModuleIfUnique(new MiddlewareLifecycleProbe());
        AddModuleIfUnique(new BranchGuidedFuzzSimulationModule(effectiveOptions));
        AddModuleIfUnique(new CoverageGuidedFuzzEngine(effectiveOptions));
        AddModuleIfUnique(new CombinatorialFlowMatrixRunner(effectiveOptions));
        AddModuleIfUnique(new InsideOutDifferentialOracle(effectiveOptions));
        AddModuleIfUnique(new GrpcServerSecuritySimulationModule(effectiveOptions));
        if (!skipEventConsumerSimulation)
        {
            AddModuleIfUnique(new EventConsumerSecuritySimulationModule(effectiveOptions));
        }

        AddModuleIfUnique(new BackgroundJobSecuritySimulationModule(effectiveOptions));

        foreach (ISecurityDeepSimulationModule customModule in effectiveOptions.CustomSimulationModules)
        {
            AddModuleIfUnique(customModule);
        }

        foreach (ISecurityDeepSimulationModule registeredModule in hostContext.Services.GetServices<ISecurityDeepSimulationModule>())
        {
            AddModuleIfUnique(registeredModule);
        }

        IReadOnlyDictionary<string, string> seededEntityIds =
            hostContext.Properties.TryGetValue(SeededEntityIdsPropertyKey, out object? rawSeeded)
            && rawSeeded is IReadOnlyDictionary<string, string> typedSeeded
                ? typedSeeded
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ISecurityAuthAdapter? activeAuthAdapter = ResolveActiveAuthAdapter(hostContext, effectiveOptions);

        (string simTenantAId, string simUserAId, string simTenantBId, string simUserBId) =
            await ResolvePersonaIdentitiesFromAdapterAsync(activeAuthAdapter, hostContext, graph, cancellationToken).ConfigureAwait(false);

        using HttpClient simulationClient = hostContext.CreateClient();
        SecurityScenarioContext simulationContext = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = simulationClient,
            AuthAdapter = activeAuthAdapter,
            Profile = effectiveOptions.Profile,
            SeededEntityIds = seededEntityIds,
            TenantAId = simTenantAId,
            UserAId = simUserAId,
            TenantBId = simTenantBId,
            UserBId = simUserBId
        };

        int totalFlowChainsExecuted = 0;
        int totalFlowChainsAttempted = 0;
        int totalFlowChainsCompleted = 0;
        int totalFlowChainsEvaluated = 0;
        int totalProbesExecuted = 0;
        List<SecurityFlowTranscript> capturedTranscripts = [];
        List<SecurityAsyncSurfaceRecord> capturedSurfaceRecords = [];
        List<SecurityOracleVerificationRecord> capturedOracleVerifications = [];
        Dictionary<string, FlowChainTypeStats> mergedFlowChainsByType = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> mergedFlowGraphEdgesBySource = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, EndpointArchetypeSummaryRecord> mergedArchetypesByEndpoint = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, SecurityPersonaOperationalStatusRecord> mergedPersonaStatuses = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<(string Persona, string EndpointOrFamily), SecurityPersonaResourceCapabilityRecord> mergedPersonaCapabilities = [];
        HashSet<string> mergedOwnershipUnverifiedEndpoints = new(StringComparer.OrdinalIgnoreCase);
        bool anyModuleTokenRevocationDeclared = false;
        string? mergedTokenRevocationCoverageWarning = null;
        int mergedSimulationRequestsUsed = 0;
        int mergedSimulationMaxRequests = 0;
        int mergedBudgetExhaustedChainsCount = 0;
        Dictionary<string, int> mergedBudgetExhaustedChainsByType = new(StringComparer.OrdinalIgnoreCase);

        foreach (ISecurityDeepSimulationModule module in modules)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                SecurityDeepSimulationModuleResult result = await module
                    .ExecuteAsync(simulationContext, cancellationToken)
                    .ConfigureAwait(false);

                if (result is not null)
                {
                    allFindings.AddRange(result.Findings);
                    int moduleExecuted = result.FlowChainsExecuted > 0
                        ? result.FlowChainsExecuted
                        : result.FlowChainsCompleted;
                    totalFlowChainsExecuted += moduleExecuted;
                    totalFlowChainsAttempted += result.FlowChainsAttempted;
                    totalFlowChainsCompleted += result.FlowChainsCompleted;
                    totalFlowChainsEvaluated += result.FlowChainsEvaluated;
                    totalProbesExecuted += result.ProbesExecuted;
                    if (result.Transcripts.Count > 0)
                    {
                        capturedTranscripts.AddRange(result.Transcripts);
                    }

                    if (result.SurfaceRecords.Count > 0)
                    {
                        capturedSurfaceRecords.AddRange(result.SurfaceRecords);
                    }

                    if (result.OracleVerifications.Count > 0)
                    {
                        capturedOracleVerifications.AddRange(result.OracleVerifications);
                    }

                    if (result.FlowChainsByType.Count > 0)
                    {
                        foreach ((string chainKey, FlowChainTypeStats stats) in result.FlowChainsByType)
                        {
                            if (mergedFlowChainsByType.TryGetValue(chainKey, out FlowChainTypeStats? existing))
                            {
                                mergedFlowChainsByType[chainKey] = new FlowChainTypeStats(
                                    ChainType: existing.ChainType,
                                    Attempted: existing.Attempted + stats.Attempted,
                                    Completed: existing.Completed + stats.Completed,
                                    Evaluated: existing.Evaluated + stats.Evaluated,
                                    Pass: existing.Pass + stats.Pass,
                                    Fail: existing.Fail + stats.Fail,
                                    NotEvaluated: existing.NotEvaluated + stats.NotEvaluated,
                                    BudgetExhausted: existing.BudgetExhausted + stats.BudgetExhausted,
                                    SkipReason: existing.SkipReason ?? stats.SkipReason);
                            }
                            else
                            {
                                mergedFlowChainsByType[chainKey] = stats;
                            }
                        }
                    }

                    if (result.FlowGraphEdgesBySource.Count > 0)
                    {
                        foreach ((string sourceKey, int edgeCount) in result.FlowGraphEdgesBySource)
                        {
                            mergedFlowGraphEdgesBySource[sourceKey] =
                                mergedFlowGraphEdgesBySource.GetValueOrDefault(sourceKey) + edgeCount;
                        }
                    }

                    if (result.EndpointArchetypeSummary.Count > 0)
                    {
                        foreach (EndpointArchetypeSummaryRecord rec in result.EndpointArchetypeSummary)
                        {
                            if (!string.IsNullOrWhiteSpace(rec.EndpointId))
                            {
                                mergedArchetypesByEndpoint[rec.EndpointId] = rec;
                            }
                        }
                    }

                    if (result.PersonaOperationalStatuses.Count > 0)
                    {
                        foreach (SecurityPersonaOperationalStatusRecord status in result.PersonaOperationalStatuses)
                        {
                            if (string.IsNullOrWhiteSpace(status.Persona))
                            {
                                continue;
                            }

                            if (!mergedPersonaStatuses.TryGetValue(status.Persona, out SecurityPersonaOperationalStatusRecord? existing))
                            {
                                mergedPersonaStatuses[status.Persona] = status;
                            }
                            else
                            {
                                bool isOperational = existing.IsOperational && status.IsOperational;
                                bool only401 = existing.OnlyReceived401AcrossRun || status.OnlyReceived401AcrossRun;
                                bool failedMidRun = existing.FailedMidRun || status.FailedMidRun;
                                string? warning = !string.IsNullOrWhiteSpace(status.Warning)
                                    ? status.Warning
                                    : existing.Warning;
                                mergedPersonaStatuses[status.Persona] = !status.IsOperational
                                    ? status with
                                    {
                                        IsOperational = isOperational,
                                        OnlyReceived401AcrossRun = only401,
                                        FailedMidRun = failedMidRun,
                                        Warning = warning
                                    }
                                    : existing with
                                    {
                                        IsOperational = isOperational,
                                        OnlyReceived401AcrossRun = only401,
                                        FailedMidRun = failedMidRun,
                                        Warning = warning
                                    };
                            }
                        }
                    }

                    IReadOnlyList<SecurityPersonaResourceCapabilityRecord>? moduleCaps =
                        result.PersonaEndpointCapabilities is { Count: > 0 }
                            ? result.PersonaEndpointCapabilities
                            : result.PersonaResourceCapabilities;
                    if (moduleCaps is { Count: > 0 })
                    {
                        foreach (SecurityPersonaResourceCapabilityRecord cap in moduleCaps)
                        {
                            if (string.IsNullOrWhiteSpace(cap.Persona))
                            {
                                continue;
                            }

                            string targetKey = !string.IsNullOrWhiteSpace(cap.EndpointId)
                                ? cap.EndpointId.Trim()
                                : cap.ResourceFamily.Trim();
                            if (string.IsNullOrWhiteSpace(targetKey))
                            {
                                continue;
                            }

                            (string Persona, string EndpointOrFamily) capKey = (
                                cap.Persona.ToUpperInvariant(),
                                targetKey.ToUpperInvariant());
                            if (!mergedPersonaCapabilities.TryGetValue(capKey, out SecurityPersonaResourceCapabilityRecord? existingCap)
                                || (!existingCap.IsCapable && cap.IsCapable))
                            {
                                mergedPersonaCapabilities[capKey] = cap;
                            }
                        }
                    }

                    if (result.OwnershipUnverifiedEndpoints is { Count: > 0 })
                    {
                        foreach (string unverifiedEp in result.OwnershipUnverifiedEndpoints)
                        {
                            if (!string.IsNullOrWhiteSpace(unverifiedEp))
                            {
                                mergedOwnershipUnverifiedEndpoints.Add(unverifiedEp.Trim());
                            }
                        }
                    }

                    if (result.TokenRevocationEndpointDeclared)
                    {
                        anyModuleTokenRevocationDeclared = true;
                        mergedTokenRevocationCoverageWarning = null;
                    }
                    else if (!anyModuleTokenRevocationDeclared
                        && !string.IsNullOrWhiteSpace(result.TokenRevocationCoverageWarning))
                    {
                        mergedTokenRevocationCoverageWarning = result.TokenRevocationCoverageWarning;
                    }

                    if (result.MaxSimulationRequests > 0)
                    {
                        mergedSimulationRequestsUsed += result.ProbesExecuted;
                        mergedSimulationMaxRequests += result.MaxSimulationRequests;
                    }

                    mergedBudgetExhaustedChainsCount += result.BudgetExhaustedChainsCount;
                    if (result.BudgetExhaustedChainsByType is { Count: > 0 })
                    {
                        foreach ((string chainTypeKey, int exhaustedCount) in result.BudgetExhaustedChainsByType)
                        {
                            if (!string.IsNullOrWhiteSpace(chainTypeKey) && exhaustedCount > 0)
                            {
                                mergedBudgetExhaustedChainsByType[chainTypeKey] =
                                    mergedBudgetExhaustedChainsByType.GetValueOrDefault(chainTypeKey) + exhaustedCount;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[SecurityAuditOrchestrator] Deep simulation module '{ModuleName}' failed: {Message}",
                    module.Name,
                    ex.Message);
            }

            // Restore the owner session between deep-simulation modules in case a fuzz or flow-matrix
            // module invoked a session-terminating endpoint (such as logout/revoke) before downstream
            // modules or MSEC305/MSEC306 chaos verification run.
            if (activeAuthAdapter is not null)
            {
                try
                {
                    await activeAuthAdapter
                        .TryRecoverOwnerSessionAsync(hostContext.Services, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(
                        ex,
                        "[SecurityAuditOrchestrator] Owner session recovery after module '{ModuleName}' failed: {Message}",
                        module.Name,
                        ex.Message);
                }
            }
        }

        // Auto-verify HTTP-to-gRPC Confused Deputy (MSEC305) & Chaos Resilience (MSEC306) when a VirtualGrpcDownstreamHandler is registered.
        if (effectiveOptions.EnableAutoGrpcDownstreamVerification)
        {
            VirtualGrpcDownstreamHandler? virtualGrpc = hostContext.Services.GetService<VirtualGrpcDownstreamHandler>();
            if (virtualGrpc is not null)
            {
                totalProbesExecuted += await ExecuteAutoGrpcDownstreamVerificationAsync(
                        simulationContext,
                        virtualGrpc,
                        allFindings,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        IReadOnlyList<SecurityFlowTranscript> readOnlyTranscripts = capturedTranscripts.AsReadOnly();
        hostContext.Properties[FlowTranscriptsPropertyKey] = readOnlyTranscripts;
        return (
            totalFlowChainsExecuted,
            totalFlowChainsAttempted,
            totalFlowChainsCompleted,
            totalFlowChainsEvaluated,
            totalProbesExecuted,
            readOnlyTranscripts,
            capturedSurfaceRecords.AsReadOnly(),
            capturedOracleVerifications.AsReadOnly(),
            mergedFlowChainsByType,
            mergedFlowGraphEdgesBySource,
            mergedArchetypesByEndpoint.Values
                .OrderBy(static r => r.EndpointId, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            mergedPersonaStatuses.Values
                .OrderBy(static p => p.Persona, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            mergedPersonaCapabilities.Values
                .OrderBy(static c => c.Persona, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static c => c.EndpointId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static c => c.ResourceFamily, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            mergedOwnershipUnverifiedEndpoints
                .OrderBy(static e => e, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            anyModuleTokenRevocationDeclared,
            mergedTokenRevocationCoverageWarning,
            mergedSimulationRequestsUsed,
            mergedSimulationMaxRequests,
            mergedBudgetExhaustedChainsCount,
            mergedBudgetExhaustedChainsByType);
    }

    private async Task<int> ExecuteAutoGrpcDownstreamVerificationAsync(
        SecurityScenarioContext context,
        VirtualGrpcDownstreamHandler virtualGrpc,
        List<MSecurityFinding> allFindings,
        CancellationToken cancellationToken)
    {
        VirtualGrpcDownstreamVerifier verifier = new();
        int probes = 0;

        // Probe up to 6 representative GET endpoints to verify outbound gRPC metadata propagation and chaos degradation.
        List<MApiSecurityEndpointNode> candidates = context.Graph.Endpoints
            .Where(static e => string.Equals(e.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            .Take(6)
            .ToList();

        foreach (MApiSecurityEndpointNode endpoint in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            string relativeUri = BuildAnonymousProbeUrl(endpoint);

            SecurityAuthEnvelope? ownerEnvelope = null;
            if (context.AuthAdapter is not null && context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner))
            {
                ownerEnvelope = await context.AuthAdapter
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
            }

            string tenantHeader = !string.IsNullOrWhiteSpace(ownerEnvelope?.TenantHeaderName)
                ? ownerEnvelope.TenantHeaderName
                : "X-Tenant-Id";
            string tenantValue = !string.IsNullOrWhiteSpace(ownerEnvelope?.TenantHeaderValue)
                ? ownerEnvelope.TenantHeaderValue
                : context.TenantAId;

            try
            {
                probes++;
                IReadOnlyList<MSecurityFinding> deputyFindings = await verifier
                    .VerifyConfusedDeputyMetadataAsync(
                        context.Client,
                        virtualGrpc,
                        HttpMethod.Get,
                        relativeUri,
                        tenantHeader,
                        tenantValue,
                        req => ownerEnvelope?.ApplyTo(req),
                        endpoint,
                        cancellationToken)
                    .ConfigureAwait(false);

                allFindings.AddRange(deputyFindings);

                // Only run 4 chaos faults on endpoints that actually triggered at least one outbound gRPC call.
                if (virtualGrpc.CapturedCalls.Count > 0)
                {
                    probes += 4;
                    IReadOnlyList<MSecurityFinding> resilienceFindings;
                    using (MiddlewareLifecycleProbe.BeginChaosFaultInjectionScope())
                    {
                        resilienceFindings = await verifier
                            .VerifyResilienceAsync(
                                context.Client,
                                virtualGrpc,
                                HttpMethod.Get,
                                relativeUri,
                                req =>
                                {
                                    req.Headers.TryAddWithoutValidation(tenantHeader, tenantValue);
                                    ownerEnvelope?.ApplyTo(req);
                                },
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    allFindings.AddRange(resilienceFindings);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                TimeSpan timeout = SecurityEndpointTimeoutGuard.ResolveEffectiveTimeout(context.HostContext);
                _ = SecurityEndpointTimeoutGuard
                    .GetOrCreateRegistry(context.HostContext)
                    .TryMarkTimedOut(
                        endpoint.EndpointId,
                        MSecurityRuleIds.MSEC305,
                        "AuthorizedOwner",
                        timeout,
                        relativeUri);
                _logger.LogWarning(
                    ex,
                    "[SecurityAuditOrchestrator] Auto gRPC downstream verification timed out for '{EndpointId}' after {TimeoutMs}ms; recorded NotEvaluated ({Reason}) and skipping endpoint in subsequent passes.",
                    endpoint.EndpointId,
                    timeout.TotalMilliseconds,
                    SecurityEndpointTimeoutGuard.RequestTimedOutReason);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[SecurityAuditOrchestrator] Auto gRPC downstream verification skipped for '{EndpointId}': {Message}",
                    endpoint.EndpointId,
                    ex.Message);
            }
        }

        return probes;
    }

    private async Task WriteSecurityGraphAsync(
        MApiSecurityGraph graph,
        string outputPath,
        CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(outputPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = ArtifactPrivacyRedactor.Redact(JsonSerializer.Serialize(graph, GraphJsonOptions), logger: _logger);
        await File.WriteAllTextAsync(fullPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "[SecurityAuditOrchestrator] Exported portable security graph ({EndpointCount} endpoints) to {GraphOutputPath}.",
            graph.Endpoints.Count,
            fullPath);
    }

    internal static string ComputeCanonicalGraphSha256(MApiSecurityGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        string canonicalJson = JsonSerializer.Serialize(graph, CanonicalGraphJsonOptions);
        byte[] bytes = Encoding.UTF8.GetBytes(canonicalJson);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void VerifyStaticPaginationClamping(
        IServiceProvider serviceProvider,
        MApiSecurityGraph graph,
        List<MSecurityFinding> findings,
        StaticPolicyAuditor staticAuditor)
    {
        Dictionary<string, MApiSecurityEndpointNode> endpointsById = graph.Endpoints
            .GroupBy(static e => e.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        IlBranchSeedExtractor extractor = new();
        Dictionary<string, (bool IsClamped, string? MethodLocation, string? Pattern)> clampCache =
            new(StringComparer.OrdinalIgnoreCase);

        foreach (MSecurityFinding finding in findings)
        {
            if (!string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
                || finding.IsRuntimeFinding
                || finding.IsSuppressedByBaseline
                || finding.IsBehavioralVerified
                || !(finding.Message?.StartsWith("Pagination query parameter", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            if (!endpointsById.TryGetValue(finding.EndpointId, out MApiSecurityEndpointNode? endpoint))
            {
                continue;
            }

            string paramName = finding.LocationMember ?? ExtractEvidenceValue(finding.Evidence, "Parameter=") ?? string.Empty;
            StaticPolicyAuditor.PaginationBoundsHandling paramBounds = !string.IsNullOrWhiteSpace(paramName)
                ? staticAuditor.AnalyzePaginationBoundsInHandler(endpoint, paramName, serviceProvider)
                : default;

            if (!clampCache.TryGetValue(endpoint.EndpointId, out (bool IsClamped, string? MethodLocation, string? Pattern) clampInfo))
            {
                (bool clamped, string? loc, string? pat) = extractor.FindNumericClampingProofInHandler(endpoint, serviceProvider);
                clampInfo = (clamped, loc, pat);
                clampCache[endpoint.EndpointId] = clampInfo;
            }

            bool hasHandlerBoundEvidence = paramBounds.HasLowerBoundNormalization || paramBounds.HasUpperBoundNormalization;
            if (!clampInfo.IsClamped && !hasHandlerBoundEvidence)
            {
                continue;
            }

            bool effectiveLower = paramBounds.HasLowerBoundNormalization
                || (clampInfo.IsClamped && (string.Equals(clampInfo.Pattern, "Math.Clamp", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(clampInfo.Pattern, "Math.Max", StringComparison.OrdinalIgnoreCase)));
            bool effectiveUpper = paramBounds.HasUpperBoundNormalization
                || (clampInfo.IsClamped && (string.Equals(clampInfo.Pattern, "Math.Clamp", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(clampInfo.Pattern, "Math.Min", StringComparison.OrdinalIgnoreCase)));

            List<string> normalizedAtParts = [];
            if (paramBounds.LowerBoundProof is { } lp)
            {
                normalizedAtParts.Add($"{lp.MethodLocation} [{lp.Pattern}]");
            }

            if (paramBounds.UpperBoundProof is { } up)
            {
                string upperEntry = $"{up.MethodLocation} [{up.Pattern}]";
                if (!normalizedAtParts.Contains(upperEntry, StringComparer.OrdinalIgnoreCase))
                {
                    normalizedAtParts.Add(upperEntry);
                }
            }

            if (normalizedAtParts.Count == 0 && !string.IsNullOrWhiteSpace(clampInfo.MethodLocation))
            {
                normalizedAtParts.Add($"{clampInfo.MethodLocation} [{clampInfo.Pattern ?? "Math.Clamp"}]");
            }

            string updatedEvidence = finding.Evidence ?? string.Empty;
            if (effectiveLower)
            {
                updatedEvidence = ReplaceEvidenceFlag(updatedEvidence, "HasLowerBound=False", "HasLowerBound=True (HandlerNormalized)");
            }

            if (effectiveUpper)
            {
                updatedEvidence = ReplaceEvidenceFlag(updatedEvidence, "HasUpperBound=False", "HasUpperBound=True (HandlerNormalized)");
            }

            if (normalizedAtParts.Count > 0 && !updatedEvidence.Contains("NormalizedAt=", StringComparison.OrdinalIgnoreCase))
            {
                string normalizedAtSegment = $"NormalizedAt={string.Join(", ", normalizedAtParts)}";
                updatedEvidence = string.IsNullOrWhiteSpace(updatedEvidence)
                    ? normalizedAtSegment
                    : $"{updatedEvidence}; {normalizedAtSegment}";
            }

            finding.Severity = MSecuritySeverity.Info;
            finding.IsBehavioralVerified = true;
            finding.Message = $"{finding.Message} (Verified clamped in handler/service IL via {string.Join(", ", normalizedAtParts.Count > 0 ? normalizedAtParts : ["Math.Clamp/Math.Max/Math.Min"])}.)";
            finding.Evidence = string.IsNullOrWhiteSpace(updatedEvidence)
                ? "HandlerClampingDetected=True"
                : $"{updatedEvidence}; HandlerClampingDetected=True";
        }
    }

    private static string ReplaceEvidenceFlag(string evidence, string oldToken, string newToken)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return newToken;
        }

        int idx = evidence.IndexOf(oldToken, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return evidence;
        }

        return string.Concat(evidence.AsSpan(0, idx), newToken, evidence.AsSpan(idx + oldToken.Length));
    }

    private async Task VerifyStaticMissingAuthBehaviorallyAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        Dictionary<string, MApiSecurityEndpointNode> endpointsById = graph.Endpoints
            .GroupBy(static e => e.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        List<(MSecurityFinding Finding, MApiSecurityEndpointNode Endpoint, bool PublicByDesignOnly)> candidates = [];
        foreach (MSecurityFinding finding in findings)
        {
            if (!string.Equals(finding.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase)
                || finding.IsSuppressedByBaseline
                || finding.IsBehavioralVerified)
            {
                continue;
            }

            if (!endpointsById.TryGetValue(finding.EndpointId, out MApiSecurityEndpointNode? endpoint))
            {
                continue;
            }

            if (endpoint.EndpointAuth.HasAllowAnonymous)
            {
                // DR-11: Even under MuonroiEnterprise (where [AllowAnonymous] without [MPublicEndpoint] emits MSEC001 Medium),
                // probe GET/HEAD public-by-design candidates (/, /.well-known/*, health/live/ready) so content-verified
                // non-data responses are excluded with DevViewExclusionReason="PublicByDesign".
                if (IsPublicByDesignProbeCandidate(endpoint))
                {
                    candidates.Add((finding, endpoint, PublicByDesignOnly: true));
                }

                continue;
            }

            candidates.Add((finding, endpoint, PublicByDesignOnly: false));
        }

        if (candidates.Count == 0)
        {
            return;
        }

        using HttpClient client = hostContext.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        _ = client.DefaultRequestHeaders.Remove("Cookie");

        foreach ((MSecurityFinding finding, MApiSecurityEndpointNode endpoint, bool publicByDesignOnly) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(hostContext, endpoint.EndpointId))
            {
                continue;
            }

            string probeUrl = BuildAnonymousProbeUrl(endpoint);
            using HttpRequestMessage request = BuildAnonymousProbeRequest(endpoint.Transport.HttpMethod, probeUrl);

            try
            {
                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        client,
                        request,
                        hostContext,
                        endpoint.EndpointId,
                        MSecurityRuleIds.MSEC001,
                        "Anonymous",
                        timeoutOverride: null,
                        outerCancellationToken: cancellationToken,
                        logger: _logger)
                    .ConfigureAwait(false);

                if (timedOut || maybeResponse is null)
                {
                    continue;
                }

                using HttpResponseMessage response = maybeResponse;

                if (!publicByDesignOnly && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    int statusCode = (int)response.StatusCode;
                    finding.Severity = MSecuritySeverity.Info;
                    finding.IsBehavioralVerified = true;
                    finding.DevViewExclusionReason = "RuntimeRefused";
                    finding.Message =
                        $"{finding.EndpointId}: Static authentication metadata was not detected, but runtime behavioral verification confirmed anonymous access is rejected (HTTP {statusCode} {response.StatusCode}) via middleware or custom filter. Register the custom gate via MuonroiSecurityTestOptions.RecognizedAuthAttributeNames, RecognizedAuthFilterTypeNames, or GlobalAuthMiddlewareEnabled to avoid static noise.";
                    finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                        ? $"BehavioralVerification=HTTP {statusCode} ({response.StatusCode}); AnonymousProbeUrl={probeUrl}"
                        : $"{finding.Evidence}; BehavioralVerification=HTTP {statusCode} ({response.StatusCode}); AnonymousProbeUrl={probeUrl}";

                    _logger.LogInformation(
                        "[SecurityAuditOrchestrator] Behavioral auth verification downgraded MSEC001 on {EndpointId} to Info after receiving HTTP {StatusCode}.",
                        finding.EndpointId,
                        statusCode);
                }
                else if ((int)response.StatusCode is >= 200 and < 300
                    || (response.StatusCode == HttpStatusCode.ServiceUnavailable
                        && IsHealthOrReadinessRoute(endpoint.Transport.RouteTemplate)))
                {
                    string? mediaType = response.Content.Headers.ContentType?.MediaType;
                    string responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                    // OpenAPI 3.x / Swagger 2.0 specification document returned by API doc middleware:
                    // API specification exposure belongs to MSEC004 posture, not leaked business data (MSEC001 High).
                    if (string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                        && IsOpenApiSpecificationDocument(responseBody, _logger))
                    {
                        finding.Severity = MSecuritySeverity.Info;
                        finding.IsBehavioralVerified = true;
                        finding.DevViewExclusionReason = "PublicByDesign";
                        finding.Message =
                            $"{finding.EndpointId}: Endpoint serves an OpenAPI/Swagger specification document; downgraded static MSEC001 to Info (OpenApiSpecificationDocument).";
                        finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                            ? $"BehavioralVerification=OpenApiSpecificationDocument; AnonymousProbeUrl={probeUrl}"
                            : $"{finding.Evidence}; BehavioralVerification=OpenApiSpecificationDocument; AnonymousProbeUrl={probeUrl}";

                        _logger.LogInformation(
                            "[SecurityAuditOrchestrator] Behavioral auth verification downgraded MSEC001 on {EndpointId} to Info (OpenApiSpecificationDocument).",
                            finding.EndpointId);
                    }
                    // DR-11: Public-by-design anonymous endpoints (JWKS with public keys only, health/readiness probes,
                    // static root landing page) carrying zero tenant/user data -> exclude with PublicByDesign.
                    else if ((string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(endpoint.Transport.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                        && TryClassifyPublicByDesignResponse(
                            endpoint.Transport.RouteTemplate,
                            mediaType,
                            responseBody,
                            _logger,
                            out string publicByDesignKind))
                    {
                        finding.Severity = MSecuritySeverity.Info;
                        finding.IsBehavioralVerified = true;
                        finding.DevViewExclusionReason = "PublicByDesign";
                        finding.Message =
                            $"{finding.EndpointId}: Public-by-design endpoint ({publicByDesignKind}) carries no tenant or user data; excluded from default Security dev view (PublicByDesign).";
                        finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                            ? $"BehavioralVerification=PublicByDesign({publicByDesignKind}; HTTP {(int)response.StatusCode}); AnonymousProbeUrl={probeUrl}"
                            : $"{finding.Evidence}; BehavioralVerification=PublicByDesign({publicByDesignKind}; HTTP {(int)response.StatusCode}); AnonymousProbeUrl={probeUrl}";

                        _logger.LogInformation(
                            "[SecurityAuditOrchestrator] Behavioral auth verification excluded public-by-design MSEC001 on {EndpointId} ({PublicKind}).",
                            finding.EndpointId,
                            publicByDesignKind);
                    }
                    // Aspect 2 Step 2b: Public static HTML SPA shell matches the real anonymous GET /
                    // or nonexistent fallback path response verbatim (zero HTML marker heuristics).
                    else if (string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
                        && await IsPublicHtmlShellMatchingAnonymousBaselineAsync(
                            client,
                            hostContext,
                            mediaType,
                            responseBody,
                            _logger,
                            cancellationToken).ConfigureAwait(false))
                    {
                        finding.Severity = MSecuritySeverity.Info;
                        finding.IsBehavioralVerified = true;
                        finding.DevViewExclusionReason = "PublicByDesign";
                        finding.Message =
                            $"{finding.EndpointId}: Endpoint serves the public static HTML SPA shell (text/html with no protected API payload); downgraded static MSEC001 to Info (PublicHtmlFallbackShell).";
                        finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                            ? $"BehavioralVerification=PublicHtmlFallbackShell; AnonymousProbeUrl={probeUrl}"
                            : $"{finding.Evidence}; BehavioralVerification=PublicHtmlFallbackShell; AnonymousProbeUrl={probeUrl}";

                        _logger.LogInformation(
                            "[SecurityAuditOrchestrator] Behavioral auth verification downgraded MSEC001 on {EndpointId} to Info (PublicHtmlFallbackShell).",
                            finding.EndpointId);
                    }
                    else if (!publicByDesignOnly
                        && (int)response.StatusCode is >= 200 and < 300
                        && HasRuntimeAnonymousSubstantiveData(mediaType, responseBody, _logger))
                    {
                        // Class A: Promote to High ONLY when the action contains no authorization decision of its own
                        // (no [Authorize], no policy/role, no authorization/permission call in IL). When an action
                        // authorizes per row in code, anonymous 200 means the probed row is public -> at most Info.
                        bool hasOwnAuthzDecision = endpoint.EndpointAuth.HasAuthorizeAttribute
                            || endpoint.EndpointAuth.Policies.Count > 0
                            || endpoint.EndpointAuth.Roles.Count > 0
                            || endpoint.EndpointAuth.HasInCodeAuthorizationDecision;

                        if (hasOwnAuthzDecision)
                        {
                            finding.Severity = MSecuritySeverity.Info;
                            finding.IsBehavioralVerified = true;
                            finding.DevViewExclusionReason = "RuntimeRefused";
                            string authzMarker = endpoint.EndpointAuth.InCodeAuthorizationEvidence ?? "DeclaredPolicyOrRole";
                            finding.Message =
                                $"{finding.EndpointId}: Action enforces per-row/in-code authorization ({authzMarker}); anonymous HTTP {(int)response.StatusCode} on this row indicates public content, downgraded static MSEC001 to Info.";
                            finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                                ? $"BehavioralVerification=InCodePerRowAuthorization({authzMarker}; HTTP {(int)response.StatusCode}); AnonymousProbeUrl={probeUrl}"
                                : $"{finding.Evidence}; BehavioralVerification=InCodePerRowAuthorization({authzMarker}; HTTP {(int)response.StatusCode}); AnonymousProbeUrl={probeUrl}";

                            _logger.LogInformation(
                                "[SecurityAuditOrchestrator] Behavioral auth verification downgraded MSEC001 on {EndpointId} to Info (InCodePerRowAuthorization: {AuthzMarker}).",
                                finding.EndpointId,
                                authzMarker);
                        }
                        else
                        {
                            // RO46 + Precision Class 1: Static absence of [Authorize] stays Medium without runtime proof,
                            // but an anonymous 2xx response carrying real non-shell, non-login data from an action with
                            // zero authorization logic IS runtime proof -> High.
                            if (finding.Severity < MSecuritySeverity.High)
                            {
                                finding.Severity = MSecuritySeverity.High;
                            }

                            finding.IsRuntimeFinding = true;
                            finding.IsBehavioralVerified = false;
                            finding.DevViewExclusionReason = null;
                            finding.Message =
                                $"{finding.EndpointId}: Unauthenticated anonymous request returned HTTP {(int)response.StatusCode} with substantive data payload ({mediaType ?? "unknown"}) while lacking [Authorize] and [MPublicEndpoint(\"reason\")].";
                            finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                                ? $"BehavioralVerification=RuntimeAnonymousDataExposed(HTTP {(int)response.StatusCode}; MediaType={mediaType ?? "unknown"}); AnonymousProbeUrl={probeUrl}"
                                : $"{finding.Evidence}; BehavioralVerification=RuntimeAnonymousDataExposed(HTTP {(int)response.StatusCode}; MediaType={mediaType ?? "unknown"}); AnonymousProbeUrl={probeUrl}";

                            _logger.LogInformation(
                                "[SecurityAuditOrchestrator] Behavioral auth verification promoted MSEC001 on {EndpointId} to High (RuntimeAnonymousDataExposed, HTTP {StatusCode}).",
                                finding.EndpointId,
                                (int)response.StatusCode);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[SecurityAuditOrchestrator] Behavioral auth verification probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                    finding.EndpointId,
                    probeUrl,
                    ex.Message);
            }
        }
    }

    private static readonly Regex HtmlNonVisibleBlockRegex = new(
        @"<(head|script|style|noscript)\b[^>]*>[\s\S]*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private static readonly Regex HtmlPasswordInputRegex = new(
        @"<input\b[^>]*\btype\s*=\s*[""']?password[""']?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Determines whether an anonymous HTTP 2xx response carries concrete runtime data (not an empty shell,
    /// not a password login form, not an error envelope, and not a trivial status/empty payload) suitable for
    /// promoting static <c>MSEC001</c> from <c>Medium</c> to <c>High</c>.
    /// </summary>
    internal static bool HasRuntimeAnonymousSubstantiveData(string? mediaType, string? responseBody, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
        {
            // Login / password-entry HTML pages are authentication UI, not leaked application data.
            if (HtmlPasswordInputRegex.IsMatch(trimmed))
            {
                return false;
            }

            string withoutNonVisible = HtmlNonVisibleBlockRegex.Replace(trimmed, " ");
            string visibleText = WebUtility.HtmlDecode(HtmlTagRegex.Replace(withoutNonVisible, " ")).Trim();
            return visibleText.Length >= 8;
        }

        if (mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true
            || trimmed.StartsWith('{')
            || trimmed.StartsWith('['))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    return root.GetArrayLength() > 0;
                }

                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (IsOpenApiSpecificationObject(root))
                    {
                        return false;
                    }

                    int substantiveProps = 0;
                    foreach (JsonProperty prop in root.EnumerateObject())
                    {
                        if ((string.Equals(prop.Name, "isSuccess", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(prop.Name, "succeeded", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(prop.Name, "success", StringComparison.OrdinalIgnoreCase))
                            && prop.Value.ValueKind == JsonValueKind.False)
                        {
                            return false;
                        }

                        if (string.Equals(prop.Name, "ok", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(prop.Name, "status", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(prop.Name, "healthy", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                        {
                            continue;
                        }

                        if (prop.Value.ValueKind == JsonValueKind.String
                            && string.IsNullOrWhiteSpace(prop.Value.GetString()))
                        {
                            continue;
                        }

                        if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() == 0)
                        {
                            continue;
                        }

                        substantiveProps++;
                    }

                    return substantiveProps > 0;
                }

                return false;
            }
            catch (JsonException ex)
            {
                logger?.LogDebug(
                    ex,
                    "[SecurityAuditOrchestrator] Could not parse anonymous JSON body for MSEC001 runtime proof check: {Message}",
                    ex.Message);
                return false;
            }
        }

        return false;
    }

    private static readonly HashSet<string> HealthRouteSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "health", "healthz", "live", "livez", "ready", "readyz", "ping", "alive", "status"
    };

    private static readonly HashSet<string> AllowedHealthJsonKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "ok", "healthy", "ready", "live", "alive", "checks", "entries", "results",
        "totalDuration", "duration", "timestamp", "utcTime", "uptime", "version", "service",
        "name", "description", "tags", "data", "dependencies", "message", "environment", "state"
    };

    private static readonly HashSet<string> AllowedRootServiceInfoKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "service", "name", "app", "application", "title", "version", "status", "message",
        "environment", "ok", "healthy", "timestamp", "utcTime", "docs", "documentation"
    };

    private static readonly HashSet<string> SensitiveTenantOrUserDataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId", "tenant", "tenants", "userId", "user", "users", "email", "emails",
        "username", "password", "passwordHash", "secret", "secretKey", "accessToken",
        "refreshToken", "token", "tokens", "apiKey", "connectionString", "roles",
        "permissions", "customers", "orders", "accounts", "records", "items", "privateKey"
    };

    private static readonly HashSet<string> PrivateJwkSingleLetterKeys = new(StringComparer.Ordinal)
    {
        "d", "p", "q", "k"
    };

    private static readonly HashSet<string> PrivateJwkMultiCharKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "dp", "dq", "qi", "oth", "privateKey", "secret", "passphrase"
    };

    private static bool IsPublicByDesignProbeCandidate(MApiSecurityEndpointNode endpoint)
    {
        if (!string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(endpoint.Transport.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string route = (endpoint.Transport.RouteTemplate ?? string.Empty).Trim();
        return IsRootLandingRoute(route)
            || IsWellKnownRoute(route)
            || IsHealthOrReadinessRoute(route);
    }

    private static bool IsRootLandingRoute(string? routeTemplate)
    {
        string normalized = (routeTemplate ?? string.Empty).Trim().Trim('/');
        return normalized.Length == 0
            || string.Equals(normalized, "index.html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "index.htm", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWellKnownRoute(string? routeTemplate)
    {
        string normalized = (routeTemplate ?? string.Empty).Trim().TrimStart('/');
        return normalized.StartsWith(".well-known/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/.well-known/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHealthOrReadinessRoute(string? routeTemplate)
    {
        string normalized = (routeTemplate ?? string.Empty).Trim().Trim('/');
        if (normalized.Length == 0)
        {
            return false;
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        // Require the final segment (or penultimate segment before a sub-probe) to be a known health/liveness/readiness probe segment.
        string last = segments[^1];
        if (HealthRouteSegments.Contains(last))
        {
            return true;
        }

        return segments.Length >= 2
            && (string.Equals(segments[^2], "health", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[^2], "healthz", StringComparison.OrdinalIgnoreCase))
            && !last.Contains('{');
    }

    /// <summary>
    /// DR-11: Content-verified classifier for public-by-design anonymous endpoints (public-only JWKS/OIDC discovery,
    /// health/readiness probes, and static root landing pages). Returns <see langword="false"/> whenever the response
    /// carries tenant/user data or private JWK key parameters (<c>d</c>, <c>p</c>, <c>q</c>, etc.).
    /// </summary>
    internal static bool TryClassifyPublicByDesignResponse(
        string? routeTemplate,
        string? mediaType,
        string? responseBody,
        ILogger? logger,
        out string kind)
    {
        kind = string.Empty;
        string body = responseBody ?? string.Empty;
        string trimmed = body.Trim();

        // 1. Public-only JWKS / OIDC discovery JSON (verified by content; private keys d/p/q/k NEVER excluded).
        if (trimmed.StartsWith('{') && TryClassifyPublicJwksOrDiscoveryJson(trimmed, logger, out kind))
        {
            return true;
        }

        // 2. Health / liveness / readiness probe (route + content verified; zero tenant/user data).
        if (IsHealthOrReadinessRoute(routeTemplate)
            && TryClassifyPublicHealthPayload(mediaType, trimmed, logger, out kind))
        {
            return true;
        }

        // 3. Root landing page (GET / or /index.html with static landing HTML, short welcome banner, or minimal service info).
        if (IsRootLandingRoute(routeTemplate)
            && TryClassifyPublicRootLandingPayload(mediaType, trimmed, logger, out kind))
        {
            return true;
        }

        return false;
    }

    private static bool TryClassifyPublicJwksOrDiscoveryJson(string trimmedJson, ILogger? logger, out string kind)
    {
        kind = string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmedJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (ContainsSensitiveTenantOrUserKeyRecursive(root, depth: 0))
            {
                return false;
            }

            // RFC 7517 JWKS: {"keys":[{ "kty": "...", ... }]} with ZERO private key parameters (d, p, q, dp, dq, qi, k, oth).
            if (root.TryGetProperty("keys", out JsonElement keysEl) && keysEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonProperty topProp in root.EnumerateObject())
                {
                    if (!string.Equals(topProp.Name, "keys", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(topProp.Name, "issuer", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                foreach (JsonElement keyItem in keysEl.EnumerateArray())
                {
                    if (keyItem.ValueKind != JsonValueKind.Object)
                    {
                        return false;
                    }

                    bool hasKty = false;
                    foreach (JsonProperty kp in keyItem.EnumerateObject())
                    {
                        if (string.Equals(kp.Name, "kty", StringComparison.OrdinalIgnoreCase))
                        {
                            hasKty = true;
                        }

                        if (PrivateJwkSingleLetterKeys.Contains(kp.Name)
                            || PrivateJwkMultiCharKeys.Contains(kp.Name))
                        {
                            return false;
                        }
                    }

                    if (!hasKty)
                    {
                        return false;
                    }
                }

                kind = "PublicJwksDocument";
                return true;
            }

            // OIDC Discovery document: {"issuer": "...", "jwks_uri" | "authorization_endpoint" | "token_endpoint": "..."}
            bool hasIssuer = root.TryGetProperty("issuer", out JsonElement issEl) && issEl.ValueKind == JsonValueKind.String;
            bool hasOidcEndpoint = root.TryGetProperty("jwks_uri", out _)
                || root.TryGetProperty("authorization_endpoint", out _)
                || root.TryGetProperty("token_endpoint", out _);
            if (hasIssuer && hasOidcEndpoint)
            {
                kind = "PublicOidcDiscoveryDocument";
                return true;
            }
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Could not parse response body while checking JWKS/OIDC shape: {Message}",
                ex.Message);
        }

        return false;
    }

    private static bool TryClassifyPublicHealthPayload(
        string? mediaType,
        string trimmedBody,
        ILogger? logger,
        out string kind)
    {
        kind = string.Empty;

        if (trimmedBody.Length == 0)
        {
            kind = "HealthProbeEmpty";
            return true;
        }

        if (trimmedBody.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmedBody);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (ContainsSensitiveTenantOrUserKeyRecursive(root, depth: 0))
                {
                    return false;
                }

                int propCount = 0;
                foreach (JsonProperty prop in root.EnumerateObject())
                {
                    propCount++;
                    if (!AllowedHealthJsonKeys.Contains(prop.Name))
                    {
                        return false;
                    }
                }

                if (propCount > 0)
                {
                    kind = "HealthProbeJson";
                    return true;
                }
            }
            catch (JsonException ex)
            {
                logger?.LogDebug(
                    ex,
                    "[SecurityAuditOrchestrator] Could not parse health probe JSON body: {Message}",
                    ex.Message);
                return false;
            }

            return false;
        }

        if (trimmedBody.StartsWith('['))
        {
            return false;
        }

        bool isPlainOrHtml = string.IsNullOrWhiteSpace(mediaType)
            || mediaType.Contains("text/plain", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase);
        if (isPlainOrHtml && trimmedBody.Length <= 128 && !ContainsSensitiveInlineMarkers(trimmedBody))
        {
            kind = "HealthProbeText";
            return true;
        }

        return false;
    }

    private static bool TryClassifyPublicRootLandingPayload(
        string? mediaType,
        string trimmedBody,
        ILogger? logger,
        out string kind)
    {
        kind = string.Empty;

        if (trimmedBody.Length == 0)
        {
            kind = "RootLandingEmpty";
            return true;
        }

        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
            || trimmedBody.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || trimmedBody.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsSensitiveInlineMarkers(trimmedBody))
            {
                return false;
            }

            kind = "RootLandingHtml";
            return true;
        }

        if (trimmedBody.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmedBody);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (ContainsSensitiveTenantOrUserKeyRecursive(root, depth: 0))
                {
                    return false;
                }

                int propCount = 0;
                foreach (JsonProperty prop in root.EnumerateObject())
                {
                    propCount++;
                    if (!AllowedRootServiceInfoKeys.Contains(prop.Name))
                    {
                        return false;
                    }
                }

                if (propCount > 0)
                {
                    kind = "RootLandingServiceInfoJson";
                    return true;
                }
            }
            catch (JsonException ex)
            {
                logger?.LogDebug(
                    ex,
                    "[SecurityAuditOrchestrator] Could not parse root landing JSON body: {Message}",
                    ex.Message);
                return false;
            }

            return false;
        }

        if (trimmedBody.StartsWith('['))
        {
            return false;
        }

        if ((string.IsNullOrWhiteSpace(mediaType)
                || mediaType.Contains("text/plain", StringComparison.OrdinalIgnoreCase))
            && trimmedBody.Length <= 200
            && !ContainsSensitiveInlineMarkers(trimmedBody))
        {
            kind = "RootLandingText";
            return true;
        }

        return false;
    }

    private static bool ContainsSensitiveTenantOrUserKeyRecursive(JsonElement element, int depth)
    {
        if (depth > 8)
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                if (SensitiveTenantOrUserDataKeys.Contains(prop.Name))
                {
                    return true;
                }

                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                    && ContainsSensitiveTenantOrUserKeyRecursive(prop.Value, depth + 1))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int checkedCount = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (checkedCount++ >= 32)
                {
                    break;
                }

                if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                    && ContainsSensitiveTenantOrUserKeyRecursive(item, depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ContainsSensitiveInlineMarkers(string text) =>
        text.Contains("\"tenantId\"", StringComparison.OrdinalIgnoreCase)
        || text.Contains("\"userId\"", StringComparison.OrdinalIgnoreCase)
        || text.Contains("\"email\":", StringComparison.OrdinalIgnoreCase)
        || text.Contains("\"password\":", StringComparison.OrdinalIgnoreCase)
        || text.Contains("\"accessToken\"", StringComparison.OrdinalIgnoreCase)
        || text.Contains("\"refreshToken\"", StringComparison.OrdinalIgnoreCase)
        || text.Contains("\"roles\":[", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="responseBody"/> is a valid OpenAPI 3.x or Swagger 2.0
    /// JSON specification document (<c>openapi</c>/<c>swagger</c> version string + <c>info</c> object + <c>paths</c> object).
    /// </summary>
    internal static bool IsOpenApiSpecificationDocument(string? responseBody, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && IsOpenApiSpecificationObject(doc.RootElement);
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Could not parse response body while checking OpenAPI document shape: {Message}",
                ex.Message);
            return false;
        }
    }

    private static bool IsOpenApiSpecificationObject(JsonElement root)
    {
        bool hasVersionString = false;
        if (root.TryGetProperty("openapi", out JsonElement openapiProp)
            && openapiProp.ValueKind == JsonValueKind.String
            && openapiProp.GetString()?.StartsWith("3.", StringComparison.Ordinal) == true)
        {
            hasVersionString = true;
        }
        else if (root.TryGetProperty("swagger", out JsonElement swaggerProp)
            && swaggerProp.ValueKind == JsonValueKind.String
            && swaggerProp.GetString()?.StartsWith("2.", StringComparison.Ordinal) == true)
        {
            hasVersionString = true;
        }

        if (!hasVersionString)
        {
            return false;
        }

        bool hasInfo = root.TryGetProperty("info", out JsonElement infoProp)
            && infoProp.ValueKind == JsonValueKind.Object;
        bool hasPaths = root.TryGetProperty("paths", out JsonElement pathsProp)
            && pathsProp.ValueKind == JsonValueKind.Object;
        return hasInfo && hasPaths;
    }

    private const string PublicRootHtmlPropertyKey = "Muonroi.SecurityTesting.PublicRootHtml";
    private const string PublicFallbackHtmlPropertyKey = "Muonroi.SecurityTesting.PublicFallbackHtml";
    private const string PublicFallbackProbePath = "/__muonroi_spa_fallback_probe_9f4b2c7e";

    /// <summary>
    /// Aspect 2 Step 2b: Determines whether an HTML response is the host's real public SPA fallback shell
    /// strictly by comparing it verbatim against the cached anonymous <c>GET /</c> body or the cached
    /// anonymous nonexistent-path fallback body (<see cref="PublicFallbackProbePath"/>). Zero HTML marker lists.
    /// </summary>
    public static async Task<bool> IsPublicHtmlShellMatchingAnonymousBaselineAsync(
        HttpClient client,
        ISecurityTestHostContext? hostContext,
        string? mediaType,
        string? htmlBody,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        if (hostContext is null
            || string.IsNullOrWhiteSpace(htmlBody)
            || !string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string trimmed = htmlBody.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        string cachedRootHtml = await GetOrFetchAnonymousPublicHtmlBaselineAsync(
                client,
                hostContext,
                PublicRootHtmlPropertyKey,
                probePath: "/",
                endpointId: "GET /",
                logger,
                cancellationToken)
            .ConfigureAwait(false);

        if (!string.IsNullOrEmpty(cachedRootHtml)
            && string.Equals(trimmed, cachedRootHtml, StringComparison.Ordinal))
        {
            return true;
        }

        string cachedFallbackHtml = await GetOrFetchAnonymousPublicHtmlBaselineAsync(
                client,
                hostContext,
                PublicFallbackHtmlPropertyKey,
                probePath: PublicFallbackProbePath,
                endpointId: $"GET {PublicFallbackProbePath}",
                logger,
                cancellationToken)
            .ConfigureAwait(false);

        return !string.IsNullOrEmpty(cachedFallbackHtml)
            && string.Equals(trimmed, cachedFallbackHtml, StringComparison.Ordinal);
    }

    private static async Task<string> GetOrFetchAnonymousPublicHtmlBaselineAsync(
        HttpClient client,
        ISecurityTestHostContext hostContext,
        string propertyKey,
        string probePath,
        string endpointId,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        if (hostContext.Properties.TryGetValue(propertyKey, out object? existing) && existing is string cached)
        {
            return cached;
        }

        string fetched = string.Empty;
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, probePath);
            (HttpResponseMessage? resp, bool timedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    client,
                    req,
                    hostContext,
                    endpointId: endpointId,
                    ruleId: MSecurityRuleIds.MSEC001,
                    persona: "Anonymous",
                    timeoutOverride: null,
                    outerCancellationToken: cancellationToken,
                    logger: logger)
                .ConfigureAwait(false);
            if (!timedOut && resp is not null)
            {
                using (resp)
                {
                    if ((int)resp.StatusCode is >= 200 and < 300
                        && string.Equals(resp.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                    {
                        fetched = (await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Anonymous public HTML baseline probe '{ProbePath}' failed: {Message}",
                probePath,
                ex.Message);
        }

        hostContext.Properties[propertyKey] = fetched;
        return fetched;
    }

    internal static ISecurityAuthAdapter? ResolveActiveAuthAdapter(
        ISecurityTestHostContext hostContext,
        MuonroiSecurityTestOptions? options)
    {
        if (options?.AuthAdapter is not null)
        {
            return options.AuthAdapter;
        }

        if (hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.AuthAdapter", out object? propAdapter)
            && propAdapter is ISecurityAuthAdapter contextAdapter)
        {
            return contextAdapter;
        }

        return hostContext.Services?.GetService<ISecurityAuthAdapter>();
    }

    private static void MarkStaticPrivilegeReadNotVerified(
        MSecurityFinding finding,
        string personaName,
        int statusCode,
        string reason,
        string details,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        bool appendNotVerifiedToMessage = true)
    {
        if (appendNotVerifiedToMessage
            && !finding.Message.Contains("not verified at runtime", StringComparison.OrdinalIgnoreCase))
        {
            finding.Message = $"{finding.Message} (not verified at runtime: {reason})";
        }

        string tag = $"BehavioralVerification=NotVerifiedAtRuntime({reason}); {details}";
        finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
            ? tag
            : $"{finding.Evidence}; {tag}";

        oracleVerifications.Add(new SecurityOracleVerificationRecord(
            RuleId: MSecurityRuleIds.MSEC202,
            Persona: personaName,
            EndpointId: finding.EndpointId,
            Outcome: "NotEvaluated",
            StatusCode: statusCode,
            Reason: reason,
            Details: details));
    }

    private async Task VerifyStaticPrivilegeReadFindingsBehaviorallyAsync(
        ISecurityTestHostContext hostContext,
        HttpClient client,
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions effectiveOptions,
        List<MSecurityFinding> allFindings,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        SecurityPersonaProtectionGuard personaGuard,
        CancellationToken cancellationToken)
    {
        Dictionary<string, MApiSecurityEndpointNode> endpointsById = graph.Endpoints
            .GroupBy(static e => e.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        List<(MSecurityFinding Finding, MApiSecurityEndpointNode Endpoint)> candidates = [];
        foreach (MSecurityFinding finding in allFindings)
        {
            if (finding.IsSuppressedByBaseline
                || finding.IsRuntimeFinding
                || finding.Severity != MSecuritySeverity.Medium
                || !string.Equals(finding.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase)
                || !endpointsById.TryGetValue(finding.EndpointId, out MApiSecurityEndpointNode? ep)
                || !string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            candidates.Add((finding, ep));
        }

        if (candidates.Count == 0)
        {
            return;
        }

        ISecurityAuthAdapter? authAdapter = ResolveActiveAuthAdapter(hostContext, effectiveOptions);
        if (authAdapter is null)
        {
            foreach ((MSecurityFinding finding, _) in candidates)
            {
                MarkStaticPrivilegeReadNotVerified(
                    finding,
                    personaName: nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole),
                    statusCode: 0,
                    reason: "NoActiveAuthAdapter",
                    details: "No ISecurityAuthAdapter configured in options, host properties, or DI",
                    oracleVerifications);
            }

            return;
        }

        SecurityPersonaDescriptor? lowPrivPersona = null;
        if (authAdapter.SupportsPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole))
        {
            lowPrivPersona = SecurityPersonaDescriptor.InsufficientPermissionOrRole;
        }
        else if (authAdapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner))
        {
            lowPrivPersona = SecurityPersonaDescriptor.IntraTenantNonOwner;
        }

        if (!lowPrivPersona.HasValue)
        {
            foreach ((MSecurityFinding finding, _) in candidates)
            {
                MarkStaticPrivilegeReadNotVerified(
                    finding,
                    personaName: nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole),
                    statusCode: 0,
                    reason: "NoUnprivilegedPersonaSupported",
                    details: $"AuthAdapter={authAdapter.SchemeName} supports neither InsufficientPermissionOrRole nor IntraTenantNonOwner",
                    oracleVerifications);
            }

            return;
        }

        SecurityEntityOwnershipResolver ownershipResolver = SecurityEntityOwnershipResolver.GetOrBuild(
            hostContext.Services,
            personaGuard.ParentPersonaTableNames,
            _logger);

        SecurityAuthEnvelope? lowPrivEnvelope = null;
        string? authFailureDetail = null;
        try
        {
            lowPrivEnvelope = await authAdapter.AuthenticateAsync(
                    new SecurityPersonaAuthRequest
                    {
                        Persona = lowPrivPersona.Value,
                        Endpoint = candidates[0].Endpoint,
                        HostServices = hostContext.Services,
                        TenantId = "tenant-a",
                        HeaderTenantId = "tenant-a",
                        UserId = "user-b",
                        HttpClient = client
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            authFailureDetail = $"{ex.GetType().Name}: {ex.Message}";
            _logger.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Could not authenticate {Persona} for static GET MSEC202 verification: {Message}",
                lowPrivPersona.Value,
                ex.Message);
        }

        if (lowPrivEnvelope is null || !lowPrivEnvelope.IsSupported)
        {
            string reasonDetail = authFailureDetail
                ?? lowPrivEnvelope?.UnsupportedReason
                ?? "AuthenticateAsync returned null or unsupported envelope";
            foreach ((MSecurityFinding finding, _) in candidates)
            {
                MarkStaticPrivilegeReadNotVerified(
                    finding,
                    personaName: lowPrivPersona.Value.ToString(),
                    statusCode: 0,
                    reason: "UnprivilegedPersonaAuthFailed",
                    details: $"AuthAdapter={authAdapter.SchemeName}; Error={reasonDetail}",
                    oracleVerifications);
            }

            return;
        }

        HashSet<string> seedCallerTokens = new(StringComparer.OrdinalIgnoreCase);
        CollectAuthEnvelopeIdentityTokens(lowPrivEnvelope, seedCallerTokens);
        HashSet<string> callerTokens = await ownershipResolver
            .ExpandCallerIdentityTokensAsync(hostContext.Services, seedCallerTokens, cancellationToken)
            .ConfigureAwait(false);

        (List<string> foreignUserIds, HashSet<string> foreignUserTokens, List<string> rbacEntityIds, Dictionary<string, string> rbacCandidateSources) = await ownershipResolver
            .ReadForeignUserAndRbacSamplesAsync(hostContext.Services, callerTokens, cancellationToken)
            .ConfigureAwait(false);

        HashSet<string> rbacGuidTokens = new(
            rbacEntityIds.Where(static id => Guid.TryParse(id, out _)),
            StringComparer.OrdinalIgnoreCase);

        // Also include owner persona tokens (if supported) as known foreign user tokens when distinct from caller.
        if (authAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner))
        {
            try
            {
                SecurityAuthEnvelope ownerEnvelope = await authAdapter.AuthenticateAsync(
                        new SecurityPersonaAuthRequest
                        {
                            Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                            Endpoint = candidates[0].Endpoint,
                            HostServices = hostContext.Services,
                            TenantId = "tenant-a",
                            HeaderTenantId = "tenant-a",
                            UserId = "user-a",
                            HttpClient = client
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                if (ownerEnvelope.IsSupported)
                {
                    HashSet<string> ownerSeeds = new(StringComparer.OrdinalIgnoreCase);
                    CollectAuthEnvelopeIdentityTokens(ownerEnvelope, ownerSeeds);
                    HashSet<string> ownerExpanded = await ownershipResolver
                        .ExpandCallerIdentityTokensAsync(hostContext.Services, ownerSeeds, cancellationToken)
                        .ConfigureAwait(false);
                    foreach (string tok in ownerExpanded)
                    {
                        if (!callerTokens.Contains(tok) && (tok.Length >= 3 || Guid.TryParse(tok, out _)))
                        {
                            foreignUserTokens.Add(tok);
                            if (Guid.TryParse(tok, out _)
                                && !foreignUserIds.Any(id => string.Equals(id, tok, StringComparison.OrdinalIgnoreCase)))
                            {
                                foreignUserIds.Add(tok);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    ex,
                    "[SecurityAuditOrchestrator] Could not authenticate AuthorizedOwner during static GET MSEC202 verification: {Message}",
                    ex.Message);
            }
        }

        // Order collection/list GET endpoints (no non-version route params) BEFORE parameterized GET endpoints so real
        // role/user IDs returned by list endpoints (e.g. GET /api/v1/auth/roles, GET /api/v1/auth/users) are harvested
        // and tried on dependent detail/child endpoints (role-permissions/{roleId}, role-users/{roleId}, users/{userId}).
        List<(MSecurityFinding Finding, MApiSecurityEndpointNode Endpoint)> orderedCandidates = candidates
            .OrderBy(static c => HasNonVersionRoutePlaceholder(c.Endpoint.Transport.RouteTemplate) ? 1 : 0)
            .ThenBy(static c => c.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        using ScopedEfSqlAuditListener sqlListener = new();
        foreach ((MSecurityFinding finding, MApiSecurityEndpointNode endpoint) in orderedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SecurityEndpointTimeoutGuard.IsTimedOut(hostContext, endpoint.EndpointId))
            {
                MarkStaticPrivilegeReadNotVerified(
                    finding,
                    personaName: lowPrivPersona.Value.ToString(),
                    statusCode: StatusCodes.Status408RequestTimeout,
                    reason: SecurityEndpointTimeoutGuard.RequestTimedOutReason,
                    details: $"Endpoint previously timed out; AuthAdapter={authAdapter.SchemeName}",
                    oracleVerifications);
                continue;
            }

            List<(string ProbeUrl, bool TargetedForeignUserId, bool TargetedVerifiedForeignId, string CandidateSource)> candidateProbes = BuildPrivilegeReadProbeUrls(
                endpoint,
                foreignUserIds,
                rbacEntityIds,
                rbacCandidateSources,
                maxCandidates: 20);

            bool resolvedFinding = false;
            int lastStatusCode = 0;
            string lastReason = "NoProbeCandidateAvailable";
            string lastProbeUrl = candidateProbes.Count > 0 ? candidateProbes[0].ProbeUrl : "/";
            int lastItemCount = 0;
            bool lastAppendNotVerified = true;
            int attemptsMade = 0;
            Dictionary<string, int> triedSourceCounts = new(StringComparer.OrdinalIgnoreCase);

            foreach ((string probeUrl, bool targetedForeignUserId, bool targetedVerifiedForeignId, string candidateSource) in candidateProbes)
            {
                attemptsMade++;
                lastProbeUrl = probeUrl;
                triedSourceCounts[candidateSource] = triedSourceCounts.TryGetValue(candidateSource, out int sc) ? sc + 1 : 1;

                try
                {
                    using HttpRequestMessage req = new(HttpMethod.Get, probeUrl);
                    lowPrivEnvelope.ApplyTo(req);

                    List<ObservedSqlCommand> observedSql;
                    HttpResponseMessage? response;
                    bool timedOut;
                    using (sqlListener.BeginCapture(out observedSql, allowFallbackAcrossThreads: true))
                    {
                        (response, timedOut) = await SecurityEndpointTimeoutGuard
                            .SendAsync(
                                client,
                                req,
                                hostContext,
                                endpoint.EndpointId,
                                MSecurityRuleIds.MSEC202,
                                lowPrivPersona.Value.ToString(),
                                timeoutOverride: null,
                                outerCancellationToken: cancellationToken,
                                logger: _logger)
                            .ConfigureAwait(false);
                    }

                    if (timedOut || response is null)
                    {
                        lastStatusCode = StatusCodes.Status408RequestTimeout;
                        lastReason = SecurityEndpointTimeoutGuard.RequestTimedOutReason;
                        lastAppendNotVerified = true;
                        break;
                    }

                    using (response)
                    {
                        int statusCode = (int)response.StatusCode;
                        lastStatusCode = statusCode;

                        if (statusCode is 401 or 403)
                        {
                            finding.Severity = MSecuritySeverity.Info;
                            finding.IsBehavioralVerified = true;
                            finding.DevViewExclusionReason = "RuntimeRefused";
                            finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                                ? $"BehavioralVerification=EnforcedAuthAtRuntime(HTTP {statusCode}); Persona={lowPrivPersona.Value}; AuthAdapter={authAdapter.SchemeName}; ProbeUrl={probeUrl}"
                                : $"{finding.Evidence}; BehavioralVerification=EnforcedAuthAtRuntime(HTTP {statusCode}); Persona={lowPrivPersona.Value}; AuthAdapter={authAdapter.SchemeName}; ProbeUrl={probeUrl}";
                            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC202,
                                Persona: lowPrivPersona.Value.ToString(),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "Pass",
                                StatusCode: statusCode,
                                Reason: "EnforcedAuthAtRuntime",
                                Details: $"ProbeUrl={probeUrl}; Attempts={attemptsMade}; AuthAdapter={authAdapter.SchemeName}"));
                            resolvedFinding = true;
                            break;
                        }

                        if (statusCode is < 200 or >= 300)
                        {
                            lastReason = $"ProbeHttp{statusCode}";
                            lastAppendNotVerified = true;
                            // Retry next candidate ID on 400 (e.g. UserHasNoPermissions / deleted candidate) or 404.
                            if (statusCode is 400 or 404 && attemptsMade < candidateProbes.Count)
                            {
                                continue;
                            }

                            break;
                        }

                        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(body) || IsLogicalErrorEnvelopeJson(body))
                        {
                            lastReason = string.IsNullOrWhiteSpace(body) ? "EmptyResponseBody" : "LogicalErrorEnvelope";
                            lastAppendNotVerified = false;
                            if (attemptsMade < candidateProbes.Count)
                            {
                                continue;
                            }

                            break;
                        }

                        if (!TryParseNonPrimitiveJsonPayload(body, out string unwrappedText, out int itemCount))
                        {
                            lastReason = "PrimitiveOrEmptyResponse";
                            lastItemCount = 0;
                            lastAppendNotVerified = false;
                            if (attemptsMade < candidateProbes.Count)
                            {
                                continue;
                            }

                            break;
                        }

                        lastItemCount = itemCount;

                        List<string> rbacTablesRead = [];
                        List<string> userTablesRead = [];
                        foreach (ObservedSqlCommand sqlCmd in observedSql)
                        {
                            if (!string.Equals(sqlCmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            IEnumerable<string> tables = sqlCmd.Statement is not null && sqlCmd.Statement.TablesReferenced.Count > 0
                                ? sqlCmd.Statement.TablesReferenced
                                : string.IsNullOrWhiteSpace(sqlCmd.TableName) ? [] : [sqlCmd.TableName];

                            foreach (string rawTable in tables)
                            {
                                TableUserOwnershipInfo? tInfo = ownershipResolver.GetTableOwnership(rawTable);
                                if (tInfo is null)
                                {
                                    continue;
                                }

                                if (tInfo.IsRbacTable && !rbacTablesRead.Contains(tInfo.TableName, StringComparer.OrdinalIgnoreCase))
                                {
                                    rbacTablesRead.Add(tInfo.TableName);
                                }
                                else if (tInfo.IsUserTable && !userTablesRead.Contains(tInfo.TableName, StringComparer.OrdinalIgnoreCase))
                                {
                                    userTablesRead.Add(tInfo.TableName);
                                }
                            }
                        }

                        // Harvest real foreign user IDs / role IDs from live HTTP 200 collection responses (ahead of
                        // synthetic fallback IDs) AND check for multi-user directory disclosure on user-directory endpoints.
                        (int distinctUserRecords, int foreignUserRecordsInResponse) = HarvestPrivilegeReadResponseIds(
                            body,
                            endpoint,
                            userTablesRead.Count > 0,
                            rbacTablesRead.Count > 0,
                            callerTokens,
                            foreignUserIds,
                            foreignUserTokens,
                            rbacEntityIds,
                            rbacGuidTokens,
                            rbacCandidateSources);

                        string? matchedForeignToken = FindForeignTokenInPayload(unwrappedText, foreignUserTokens);
                        string? matchedRbacGuid = FindForeignTokenInPayload(unwrappedText, rbacGuidTokens);
                        bool provenForeignAccount = !string.IsNullOrWhiteSpace(matchedForeignToken);
                        bool provenMultiUserDirectory = (userTablesRead.Count > 0 || distinctUserRecords >= 2)
                            && (distinctUserRecords >= 2 || foreignUserRecordsInResponse >= 1);
                        bool provenRbacDirectory = (rbacTablesRead.Count > 0 || !string.IsNullOrWhiteSpace(matchedRbacGuid)) && itemCount > 0;
                        bool provenForeignUserScopedRead = targetedForeignUserId
                            && (userTablesRead.Count > 0
                                || rbacTablesRead.Count > 0
                                || distinctUserRecords >= 1
                                || foreignUserRecordsInResponse >= 1
                                || (targetedVerifiedForeignId && observedSql.Count == 0))
                            && itemCount > 0;

                        if (provenForeignAccount || provenMultiUserDirectory || provenRbacDirectory || provenForeignUserScopedRead)
                        {
                            string proofReason = provenForeignAccount
                                ? "ForeignAccountInResponse(TokenMatch)"
                                : provenMultiUserDirectory
                                    ? userTablesRead.Count > 0
                                        ? $"ForeignUsersDirectoryRead([{string.Join(",", userTablesRead)}],DistinctUsers={distinctUserRecords},ForeignUsers={foreignUserRecordsInResponse})"
                                        : $"ForeignUsersDirectoryRead(DistinctUsers={distinctUserRecords},ForeignUsers={foreignUserRecordsInResponse})"
                                    : provenRbacDirectory
                                        ? rbacTablesRead.Count > 0
                                            ? $"RbacDirectoryRead([{string.Join(",", rbacTablesRead)}],Items={itemCount})"
                                            : $"RbacDirectoryRead(GuidMatch,Items={itemCount})"
                                        : $"ForeignUserScopedRead(Tables=[{string.Join(",", userTablesRead.Concat(rbacTablesRead))}],Items={itemCount})";

                            string sourcesSummary = FormatCandidateSourcesSummary(triedSourceCounts);
                            finding.Severity = MSecuritySeverity.High;
                            finding.IsBehavioralVerified = false;
                            finding.IsRuntimeFinding = true;
                            finding.DevViewExclusionReason = null;
                            finding.Message =
                                $"{endpoint.EndpointId} returned sensitive identity/RBAC data to unprivileged persona '{lowPrivPersona.Value}' ({proofReason}).";
                            finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                                ? $"BehavioralVerification=RuntimeProvenPrivilegeRead; Proof={proofReason}; Persona={lowPrivPersona.Value}; AuthAdapter={authAdapter.SchemeName}; Status={statusCode}; ProbeUrl={probeUrl}; Attempts={attemptsMade}; CandidateSources=[{sourcesSummary}]"
                                : $"{finding.Evidence}; BehavioralVerification=RuntimeProvenPrivilegeRead; Proof={proofReason}; Persona={lowPrivPersona.Value}; AuthAdapter={authAdapter.SchemeName}; Status={statusCode}; ProbeUrl={probeUrl}; Attempts={attemptsMade}; CandidateSources=[{sourcesSummary}]";
                            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC202,
                                Persona: lowPrivPersona.Value.ToString(),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "Fail",
                                StatusCode: statusCode,
                                Reason: "RuntimeProvenPrivilegeRead",
                                Details: $"Proof={proofReason}; ProbeUrl={probeUrl}; Attempts={attemptsMade}; CandidateSources=[{sourcesSummary}]; AuthAdapter={authAdapter.SchemeName}"));
                            resolvedFinding = true;
                            break;
                        }

                        lastReason = "NoForeignAccountOrRbacProof";
                        lastAppendNotVerified = false;
                        if (attemptsMade < candidateProbes.Count)
                        {
                            continue;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(
                        ex,
                        "[SecurityAuditOrchestrator] Static GET MSEC202 behavioral verification failed for '{EndpointId}' ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        probeUrl,
                        ex.Message);
                    lastStatusCode = 0;
                    lastReason = "ProbeExecutionException";
                    lastAppendNotVerified = true;
                    break;
                }
            }

            if (!resolvedFinding)
            {
                string sourcesSummary = FormatCandidateSourcesSummary(triedSourceCounts);
                MarkStaticPrivilegeReadNotVerified(
                    finding,
                    personaName: lowPrivPersona.Value.ToString(),
                    statusCode: lastStatusCode,
                    reason: lastReason,
                    details: $"ProbeUrl={lastProbeUrl}; Status={lastStatusCode}; ItemCount={lastItemCount}; Attempts={attemptsMade}; CandidateSources=[{sourcesSummary}]; AuthAdapter={authAdapter.SchemeName}",
                    oracleVerifications,
                    appendNotVerifiedToMessage: lastAppendNotVerified);
            }
        }
    }

    private static void CollectAuthEnvelopeIdentityTokens(SecurityAuthEnvelope envelope, HashSet<string> tokens)
    {
        if (!string.IsNullOrWhiteSpace(envelope.SubjectUserId))
        {
            tokens.Add(envelope.SubjectUserId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(envelope.BearerToken))
        {
            ExtractJwtClaimsIntoTokens(envelope.BearerToken.Trim(), tokens);
        }

        if (envelope.Headers is not null)
        {
            foreach (string hdr in new[] { "X-User-Id", "X-Test-User", "X-Dev-User", "X-Actor-Id" })
            {
                if (envelope.Headers.TryGetValue(hdr, out string? v) && !string.IsNullOrWhiteSpace(v))
                {
                    tokens.Add(v.Trim());
                }
            }

            if (envelope.Headers.TryGetValue("Authorization", out string? authVal)
                && !string.IsNullOrWhiteSpace(authVal)
                && authVal.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                ExtractJwtClaimsIntoTokens(authVal["Bearer ".Length..].Trim(), tokens);
            }
        }
    }

    private static void ExtractJwtClaimsIntoTokens(string jwt, HashSet<string> tokens)
    {
        string[] parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return;
        }

        try
        {
            string padded = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod > 0)
            {
                padded += new string('=', 4 - mod);
            }

            byte[] bytes = Convert.FromBase64String(padded);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (string claim in new[]
            {
                "sub",
                "nameid",
                "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier",
                "unique_name",
                "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name",
                "preferred_username",
                "email",
                "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress",
                "name",
                "username"
            })
            {
                if (doc.RootElement.TryGetProperty(claim, out JsonElement el) && el.ValueKind == JsonValueKind.String)
                {
                    string? v = el.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        tokens.Add(v);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Could not decode JWT claims during static MSEC202 verification: {Message}",
                ex.Message);
        }
    }

    private static bool HasNonVersionRoutePlaceholder(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        foreach (Match match in Regex.Matches(routeTemplate, @"\{([^}]+)\}"))
        {
            string raw = match.Groups[1].Value;
            int colon = raw.IndexOf(':');
            string paramName = (colon >= 0 ? raw[..colon] : raw).TrimStart('*').TrimEnd('?');
            string constraint = colon >= 0 ? raw[(colon + 1)..] : string.Empty;
            if (!paramName.Equals("version", StringComparison.OrdinalIgnoreCase)
                && !constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static (int DistinctUserRecords, int ForeignUserRecords) HarvestPrivilegeReadResponseIds(
        string body,
        MApiSecurityEndpointNode endpoint,
        bool readUserTable,
        bool readRbacTable,
        HashSet<string> callerTokens,
        List<string> foreignUserIds,
        HashSet<string> foreignUserTokens,
        List<string> rbacEntityIds,
        HashSet<string> rbacGuidTokens,
        Dictionary<string, string> rbacCandidateSources)
    {
        int distinctUserRecords = 0;
        int foreignUserRecords = 0;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement payload = UnwrapCommonJsonEnvelopeElement(doc.RootElement);
            List<JsonElement> objects = [];
            if (payload.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in payload.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        objects.Add(item);
                    }
                }
            }
            else if (payload.ValueKind == JsonValueKind.Object)
            {
                objects.Add(payload);
            }

            if (objects.Count == 0)
            {
                return (0, 0);
            }

            string route = endpoint.Transport.RouteTemplate ?? string.Empty;
            // Never harvest permission-item IDs (e.g. GET /permissions, GET /role-permissions/{roleId}) into role IDs;
            // otherwise 20+ permission GUIDs would push real user-role join roleIds past the probe cap!
            bool routeReturnsPermissions = route.Contains("permission", StringComparison.OrdinalIgnoreCase);
            bool routeLooksLikeRoles = !routeReturnsPermissions
                && (readRbacTable || route.Contains("role", StringComparison.OrdinalIgnoreCase));
            bool routeLooksLikeUsers = readUserTable
                || route.Contains("user", StringComparison.OrdinalIgnoreCase);

            HashSet<string> seenUserRecordKeys = new(StringComparer.OrdinalIgnoreCase);
            List<string> newlyHarvestedUserIds = [];
            List<string> newlyHarvestedRoleIds = [];

            foreach (JsonElement obj in objects)
            {
                string? entityIdVal = null;
                string? userHandleVal = null;
                string? emailVal = null;
                bool hasUserIdentityFields = false;
                List<string> objectIdentityTokens = [];

                foreach (JsonProperty prop in obj.EnumerateObject())
                {
                    string? strVal = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString()?.Trim()
                        : prop.Value.ValueKind == JsonValueKind.Number
                            ? prop.Value.GetRawText().Trim()
                            : null;
                    if (string.IsNullOrWhiteSpace(strVal))
                    {
                        continue;
                    }

                    if (prop.Name.Equals("entityId", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("userGuid", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("userId", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("roleGuid", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("roleId", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase))
                    {
                        if (entityIdVal is null || (Guid.TryParse(strVal, out _) && !Guid.TryParse(entityIdVal, out _)))
                        {
                            entityIdVal = strVal;
                        }

                        objectIdentityTokens.Add(strVal);
                    }

                    if (prop.Name.Equals("userName", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("username", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("loginName", StringComparison.OrdinalIgnoreCase)
                        || prop.Name.Equals("accountHandle", StringComparison.OrdinalIgnoreCase))
                    {
                        userHandleVal = strVal;
                        hasUserIdentityFields = true;
                        objectIdentityTokens.Add(strVal);
                    }
                    else if (prop.Name.Equals("email", StringComparison.OrdinalIgnoreCase)
                             || prop.Name.Equals("emailAddress", StringComparison.OrdinalIgnoreCase))
                    {
                        emailVal = strVal;
                        hasUserIdentityFields = true;
                        objectIdentityTokens.Add(strVal);
                    }
                }

                if ((routeLooksLikeUsers || hasUserIdentityFields) && (hasUserIdentityFields || readUserTable))
                {
                    string? recordKey = entityIdVal ?? userHandleVal ?? emailVal;
                    if (!string.IsNullOrWhiteSpace(recordKey) && seenUserRecordKeys.Add(recordKey))
                    {
                        distinctUserRecords++;
                        bool matchesCaller = objectIdentityTokens.Any(t => callerTokens.Contains(t));
                        if (!matchesCaller)
                        {
                            foreignUserRecords++;
                            if (!string.IsNullOrWhiteSpace(entityIdVal)
                                && !newlyHarvestedUserIds.Contains(entityIdVal, StringComparer.OrdinalIgnoreCase))
                            {
                                newlyHarvestedUserIds.Add(entityIdVal);
                            }

                            foreach (string tok in objectIdentityTokens)
                            {
                                if (tok.Length >= 3 || Guid.TryParse(tok, out _))
                                {
                                    foreignUserTokens.Add(tok);
                                }
                            }
                        }
                    }
                }

                if ((routeLooksLikeRoles || routeReturnsPermissions) && !hasUserIdentityFields && !string.IsNullOrWhiteSpace(entityIdVal))
                {
                    if (routeLooksLikeRoles && !newlyHarvestedRoleIds.Contains(entityIdVal, StringComparer.OrdinalIgnoreCase))
                    {
                        newlyHarvestedRoleIds.Add(entityIdVal);
                    }

                    if (Guid.TryParse(entityIdVal, out _))
                    {
                        rbacGuidTokens.Add(entityIdVal);
                    }
                }
            }

            // Prepend live API-harvested real IDs ahead of synthetic fallback IDs (e.g. 11111111-...).
            for (int i = newlyHarvestedUserIds.Count - 1; i >= 0; i--)
            {
                string uid = newlyHarvestedUserIds[i];
                foreignUserIds.RemoveAll(existing => string.Equals(existing, uid, StringComparison.OrdinalIgnoreCase));
                foreignUserIds.Insert(0, uid);
            }

            // Insert API-harvested role IDs AFTER UserRoleJoinTable IDs (so roles with active user assignments in
            // the DB join table always run first), while still ahead of unlinked/synthetic fallback IDs.
            int userRolePrefixCount = 0;
            while (userRolePrefixCount < rbacEntityIds.Count
                && rbacCandidateSources.TryGetValue(rbacEntityIds[userRolePrefixCount], out string? existingSrc)
                && string.Equals(existingSrc, "UserRoleJoinTable", StringComparison.OrdinalIgnoreCase))
            {
                userRolePrefixCount++;
            }

            for (int i = newlyHarvestedRoleIds.Count - 1; i >= 0; i--)
            {
                string rid = newlyHarvestedRoleIds[i];
                if (rbacCandidateSources.TryGetValue(rid, out string? existingSrc)
                    && string.Equals(existingSrc, "UserRoleJoinTable", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                rbacEntityIds.RemoveAll(existing => string.Equals(existing, rid, StringComparison.OrdinalIgnoreCase));
                rbacEntityIds.Insert(Math.Min(userRolePrefixCount, rbacEntityIds.Count), rid);
                rbacCandidateSources.TryAdd(rid, "HarvestedRoleList");
            }
        }
        catch (JsonException ex)
        {
            // Non-JSON body already handled by caller; log at debug level for traceability.
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Could not parse JSON body while harvesting privilege-read IDs for '{Route}': {Message}",
                endpoint.EndpointId,
                ex.Message);
        }

        return (distinctUserRecords, foreignUserRecords);
    }

    private static JsonElement UnwrapCommonJsonEnvelopeElement(JsonElement root)
    {
        JsonElement current = root;
        for (int depth = 0; depth < 3 && current.ValueKind == JsonValueKind.Object; depth++)
        {
            bool unwrapped = false;
            foreach (string key in new[] { "result", "data", "items", "value", "records", "list" })
            {
                foreach (JsonProperty prop in current.EnumerateObject())
                {
                    if (prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        current = prop.Value;
                        unwrapped = true;
                        break;
                    }
                }

                if (unwrapped)
                {
                    break;
                }
            }

            if (!unwrapped)
            {
                break;
            }
        }

        return current;
    }

    private static string FormatCandidateSourcesSummary(Dictionary<string, int> sourceCounts)
    {
        if (sourceCounts.Count == 0)
        {
            return "None";
        }

        return string.Join(
            ",",
            sourceCounts
                .OrderByDescending(static kv => kv.Value)
                .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static kv => $"{kv.Key}:{kv.Value}"));
    }

    private static List<(string ProbeUrl, bool TargetedForeignUserId, bool TargetedVerifiedForeignId, string CandidateSource)> BuildPrivilegeReadProbeUrls(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyList<string> foreignUserIds,
        IReadOnlyList<string> rbacEntityIds,
        IReadOnlyDictionary<string, string> rbacCandidateSources,
        int maxCandidates)
    {
        string route = endpoint.Transport.RouteTemplate ?? "/";
        if (!route.StartsWith('/'))
        {
            route = "/" + route;
        }

        if (!HasNonVersionRoutePlaceholder(route))
        {
            (string singleUrl, bool targeted, bool verified, string src) = BuildPrivilegeReadProbeUrl(
                endpoint,
                foreignUserIds,
                rbacEntityIds,
                rbacCandidateSources,
                candidateIndex: 0);
            return [(singleUrl, targeted, verified, src)];
        }

        List<(string ProbeUrl, bool TargetedForeignUserId, bool TargetedVerifiedForeignId, string CandidateSource)> urls = [];
        HashSet<string> seenUrls = new(StringComparer.OrdinalIgnoreCase);

        for (int idx = 0; idx < maxCandidates; idx++)
        {
            (string url, bool targeted, bool verified, string src) = BuildPrivilegeReadProbeUrl(
                endpoint,
                foreignUserIds,
                rbacEntityIds,
                rbacCandidateSources,
                candidateIndex: idx);
            if (seenUrls.Add(url))
            {
                urls.Add((url, targeted, verified, src));
            }
        }

        return urls;
    }

    private static (string ProbeUrl, bool TargetedForeignUserId, bool TargetedVerifiedForeignId, string CandidateSource) BuildPrivilegeReadProbeUrl(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyList<string> foreignUserIds,
        IReadOnlyList<string> rbacEntityIds,
        IReadOnlyDictionary<string, string> rbacCandidateSources,
        int candidateIndex = 0)
    {
        string route = endpoint.Transport.RouteTemplate ?? "/";
        if (!route.StartsWith('/'))
        {
            route = "/" + route;
        }

        bool targetedForeignUserId = false;
        bool targetedVerifiedForeignId = false;
        string candidateSource = "NoRouteParam";
        string resolved = Regex.Replace(
            route,
            @"\{([^}]+)\}",
            match =>
            {
                string raw = match.Groups[1].Value;
                int colon = raw.IndexOf(':');
                string paramName = (colon >= 0 ? raw[..colon] : raw).TrimStart('*').TrimEnd('?');
                string constraint = colon >= 0 ? raw[(colon + 1)..] : string.Empty;

                if (paramName.Equals("version", StringComparison.OrdinalIgnoreCase)
                    || constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase))
                {
                    return "1";
                }

                bool requiresGuid = constraint.Contains("guid", StringComparison.OrdinalIgnoreCase);
                bool requiresInt = constraint.Contains("int", StringComparison.OrdinalIgnoreCase)
                    || constraint.Contains("long", StringComparison.OrdinalIgnoreCase);

                bool isUserParam = paramName.Contains("user", StringComparison.OrdinalIgnoreCase)
                    || paramName.Contains("account", StringComparison.OrdinalIgnoreCase)
                    || (paramName.Equals("id", StringComparison.OrdinalIgnoreCase)
                        && route.Contains("user", StringComparison.OrdinalIgnoreCase));

                if (isUserParam)
                {
                    string? pickedUser = PickCompatibleCandidateId(foreignUserIds, candidateIndex, requiresGuid, requiresInt);
                    if (!string.IsNullOrWhiteSpace(pickedUser))
                    {
                        targetedForeignUserId = true;
                        targetedVerifiedForeignId = !IsSyntheticFallbackCandidateId(pickedUser);
                        candidateSource = targetedVerifiedForeignId ? "ForeignUserTable" : "Synthetic";
                        return Uri.EscapeDataString(pickedUser);
                    }
                }

                bool isRbacParam = paramName.Contains("role", StringComparison.OrdinalIgnoreCase)
                    || paramName.Contains("permission", StringComparison.OrdinalIgnoreCase)
                    || (paramName.Equals("id", StringComparison.OrdinalIgnoreCase)
                        && (route.Contains("role", StringComparison.OrdinalIgnoreCase)
                            || route.Contains("permission", StringComparison.OrdinalIgnoreCase)));

                if (isRbacParam)
                {
                    string? pickedRbac = PickCompatibleCandidateId(rbacEntityIds, candidateIndex, requiresGuid, requiresInt);
                    if (!string.IsNullOrWhiteSpace(pickedRbac))
                    {
                        candidateSource = rbacCandidateSources.TryGetValue(pickedRbac, out string? src)
                            ? src
                            : IsSyntheticFallbackCandidateId(pickedRbac)
                                ? "Synthetic"
                                : "RbacTable";
                        return Uri.EscapeDataString(pickedRbac);
                    }
                }

                if (requiresGuid)
                {
                    string? fromUser = PickCompatibleCandidateId(foreignUserIds, candidateIndex, requiresGuid: true, requiresInt: false);
                    if (!string.IsNullOrWhiteSpace(fromUser))
                    {
                        candidateSource = IsSyntheticFallbackCandidateId(fromUser) ? "Synthetic" : "ForeignUserTable";
                        return Uri.EscapeDataString(fromUser);
                    }

                    string? fromRbac = PickCompatibleCandidateId(rbacEntityIds, candidateIndex, requiresGuid: true, requiresInt: false);
                    if (!string.IsNullOrWhiteSpace(fromRbac))
                    {
                        candidateSource = rbacCandidateSources.TryGetValue(fromRbac, out string? src) ? src : "RbacTable";
                        return Uri.EscapeDataString(fromRbac);
                    }

                    candidateSource = "Synthetic";
                    return "11111111-1111-1111-1111-111111111111";
                }

                if (requiresInt)
                {
                    string? fromUser = PickCompatibleCandidateId(foreignUserIds, candidateIndex, requiresGuid: false, requiresInt: true);
                    if (!string.IsNullOrWhiteSpace(fromUser))
                    {
                        candidateSource = IsSyntheticFallbackCandidateId(fromUser) ? "Synthetic" : "ForeignUserTable";
                        return Uri.EscapeDataString(fromUser);
                    }

                    string? fromRbac = PickCompatibleCandidateId(rbacEntityIds, candidateIndex, requiresGuid: false, requiresInt: true);
                    if (!string.IsNullOrWhiteSpace(fromRbac))
                    {
                        candidateSource = rbacCandidateSources.TryGetValue(fromRbac, out string? src) ? src : "RbacTable";
                        return Uri.EscapeDataString(fromRbac);
                    }

                    candidateSource = "Synthetic";
                    return "1";
                }

                string? fallback = PickCompatibleCandidateId(foreignUserIds, candidateIndex, requiresGuid: false, requiresInt: false);
                if (!string.IsNullOrWhiteSpace(fallback))
                {
                    candidateSource = IsSyntheticFallbackCandidateId(fallback) ? "Synthetic" : "ForeignUserTable";
                    return Uri.EscapeDataString(fallback);
                }

                string? rbacFallback = PickCompatibleCandidateId(rbacEntityIds, candidateIndex, requiresGuid: false, requiresInt: false);
                if (!string.IsNullOrWhiteSpace(rbacFallback))
                {
                    candidateSource = rbacCandidateSources.TryGetValue(rbacFallback, out string? src) ? src : "RbacTable";
                    return Uri.EscapeDataString(rbacFallback);
                }

                candidateSource = "Synthetic";
                return "1";
            });

        return (resolved, targetedForeignUserId, targetedVerifiedForeignId, candidateSource);
    }

    private static bool IsSyntheticFallbackCandidateId(string candidateId)
    {
        if (string.IsNullOrWhiteSpace(candidateId))
        {
            return true;
        }

        string trimmed = candidateId.Trim();
        return trimmed.Equals("11111111-1111-1111-1111-111111111111", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("22222222-2222-2222-2222-222222222222", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("00000000-0000-0000-0000-000000000000", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("00000000-0000-0000-0000-000000000001", StringComparison.OrdinalIgnoreCase);
    }

    private static string? PickCompatibleCandidateId(
        IReadOnlyList<string> candidates,
        int candidateIndex,
        bool requiresGuid,
        bool requiresInt)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        List<string> filtered = [];
        foreach (string id in candidates)
        {
            if (requiresGuid && !Guid.TryParse(id, out _))
            {
                continue;
            }

            if (requiresInt && !long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            filtered.Add(id);
        }

        if (filtered.Count == 0)
        {
            return null;
        }

        return filtered[Math.Min(candidateIndex, filtered.Count - 1)];
    }

    private static bool IsLogicalErrorEnvelopeJson(string body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (string flag in new[] { "isOK", "isOk", "isSuccess", "success", "ok" })
            {
                if (doc.RootElement.TryGetProperty(flag, out JsonElement el)
                    && el.ValueKind == JsonValueKind.False)
                {
                    return true;
                }
            }

            return false;
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Non-JSON body in IsLogicalErrorEnvelopeJson: {Message}",
                ex.Message);
            return false;
        }
    }

    private static bool TryParseNonPrimitiveJsonPayload(string body, out string unwrappedText, out int itemCount)
    {
        unwrappedText = string.Empty;
        itemCount = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            if (!unwrapped.HasValue)
            {
                return false;
            }

            JsonElement el = unwrapped.Value;
            if (el.ValueKind == JsonValueKind.Array)
            {
                itemCount = el.GetArrayLength();
                if (itemCount == 0)
                {
                    return false;
                }

                unwrappedText = el.GetRawText();
                return true;
            }

            if (el.ValueKind == JsonValueKind.Object)
            {
                // Unwrap common paginated { items: [...] } or { data: [...] } collections if empty.
                foreach (string colProp in new[] { "items", "records", "results", "users", "roles", "permissions" })
                {
                    if (el.TryGetProperty(colProp, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        itemCount = arr.GetArrayLength();
                        if (itemCount == 0)
                        {
                            return false;
                        }

                        unwrappedText = arr.GetRawText();
                        return true;
                    }
                }

                int propCount = el.EnumerateObject().Count();
                if (propCount == 0)
                {
                    return false;
                }

                itemCount = propCount;
                unwrappedText = el.GetRawText();
                return true;
            }

            return false;
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Non-JSON body in TryParseNonPrimitiveJsonPayload: {Message}",
                ex.Message);
            return false;
        }
    }

    private static string? FindForeignTokenInPayload(string payloadText, HashSet<string> foreignUserTokens)
    {
        if (string.IsNullOrWhiteSpace(payloadText) || foreignUserTokens.Count == 0)
        {
            return null;
        }

        foreach (string tok in foreignUserTokens)
        {
            if (string.IsNullOrWhiteSpace(tok))
            {
                continue;
            }

            // Avoid matching bare 1-2 digit numeric IDs anywhere in JSON; require GUIDs or >= 3-char handles/emails
            // (or exact JSON-quoted string value match).
            bool isGuid = Guid.TryParse(tok, out _);
            bool isHandleOrEmail = !long.TryParse(tok, out _) && tok.Length >= 3;
            if ((isGuid || isHandleOrEmail)
                && payloadText.Contains(tok, StringComparison.OrdinalIgnoreCase))
            {
                return tok;
            }
        }

        return null;
    }

    private static HttpRequestMessage BuildAnonymousProbeRequest(string httpMethod, string probeUrl)
    {
        HttpMethod method = new(httpMethod);
        HttpRequestMessage request = new(method, probeUrl);
        if (string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            || string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static string BuildAnonymousProbeUrl(MApiSecurityEndpointNode endpoint)
    {
        Dictionary<string, string> routeParamTypes = endpoint.Transport.Parameters
            .Where(static p => string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase))
            .GroupBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First().TypeName, StringComparer.OrdinalIgnoreCase);

        string template = string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            ? "/"
            : endpoint.Transport.RouteTemplate;

        return RoutePlaceholderRegex.Replace(template, match =>
        {
            string paramName = match.Groups[2].Value;
            string constraint = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;
            routeParamTypes.TryGetValue(paramName, out string? paramType);

            if (constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Guid", StringComparison.OrdinalIgnoreCase)))
            {
                return Guid.NewGuid().ToString("D");
            }

            if (constraint.Contains("bool", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Boolean", StringComparison.OrdinalIgnoreCase)))
            {
                return "true";
            }

            if (constraint.Contains("alpha", StringComparison.OrdinalIgnoreCase))
            {
                return "sample";
            }

            return "1";
        });
    }

    internal static int CountSimulationUnhandledServerErrors(IReadOnlyCollection<MSecurityFinding> findings)
    {
        return findings.Count(static f =>
            f.IsRuntimeFinding
            && !f.IsSuppressedByBaseline
            && (f.Severity is MSecuritySeverity.Medium or MSecuritySeverity.High or MSecuritySeverity.Critical)
            && !(f.Evidence?.Contains("Cause=DownstreamUnavailable", StringComparison.OrdinalIgnoreCase) ?? false)
            && !(f.Evidence?.Contains("Cause=SchemaProvisioningGap", StringComparison.OrdinalIgnoreCase) ?? false)
            && !(f.Evidence?.Contains("Cause=DownstreamHttpBlockedInSandbox", StringComparison.OrdinalIgnoreCase) ?? false)
            && ((string.Equals(f.RuleId, MSecurityRuleIds.MSEC307, StringComparison.OrdinalIgnoreCase)
                 && (f.Evidence?.Contains("Cause=ApplicationUnhandledError", StringComparison.OrdinalIgnoreCase) ?? false))
                || (string.Equals(f.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                    && (f.Message?.Contains("HTTP 5", StringComparison.OrdinalIgnoreCase) ?? false))
                || (string.Equals(f.RuleId, MSecurityRuleIds.MSEC310, StringComparison.OrdinalIgnoreCase)
                    && (f.Evidence?.Contains("Cause=ApplicationUnhandledError", StringComparison.OrdinalIgnoreCase) ?? false))));
    }

    internal static MSecurityCoverageAxisReport BuildCoverageAxisReport(
        int totalEndpoints,
        int boundaryMutationsExecuted,
        int unhandledServerErrors,
        int personaProbesExecuted,
        int iastProbesExecuted,
        int businessLogicProbesExecuted,
        int simulationFlowChainsExecuted,
        IReadOnlyList<SecurityAsyncSurfaceRecord> asyncSurfaceRecords,
        string? authSchemeName,
        IReadOnlyList<string> unsupportedPersonas,
        IReadOnlyList<string> skippedRoleGatedEndpoints,
        IReadOnlyList<SecurityOracleVerificationRecord>? oracleVerifications = null,
        IReadOnlyList<MSecurityFinding>? findings = null,
        SecurityOwnerBaselineTelemetry? ownerBaselineTelemetry = null,
        int boundaryMutationsPassedAuth = 0,
        int boundaryMutationsReachedValidation = 0,
        int boundaryMutationsReachedHandler = 0,
        int simulationFlowChainsAttempted = 0,
        int simulationFlowChainsCompleted = 0,
        int simulationFlowChainsEvaluated = 0,
        IReadOnlyDictionary<string, FlowChainTypeStats>? simulationFlowChainsByType = null,
        IReadOnlyDictionary<string, int>? flowGraphEdgesBySource = null,
        IReadOnlyList<EndpointArchetypeSummaryRecord>? endpointArchetypeSummary = null,
        ulong simulationSeed = 0UL,
        IReadOnlyList<SecurityPersonaOperationalStatusRecord>? personaOperationalStatuses = null,
        IReadOnlyList<SecurityPersonaResourceCapabilityRecord>? personaResourceCapabilities = null,
        IReadOnlyList<string>? ownershipUnverifiedEndpoints = null,
        bool tokenRevocationEndpointDeclared = false,
        string? tokenRevocationCoverageWarning = null,
        int simulationRequestsUsed = 0,
        int simulationMaxRequests = 0,
        int budgetExhaustedChainsCount = 0,
        IReadOnlyDictionary<string, int>? budgetExhaustedChainsByType = null)
    {
        int grpcDiscovered = 0;
        int grpcProbed = 0;
        int consumersDiscovered = 0;
        int consumersReachedHandler = 0;
        int consumersCompleted = 0;
        int consumersCompletedWithWrites = 0;
        int consumersCompletedWithBusinessWrites = 0;
        int consumersFailedBeforeBusinessLogic = 0;
        int consumersInvalidSetup = 0;
        int consumersCrashed = 0;
        int jobsDiscovered = 0;
        int jobsExecuted = 0;
        HashSet<string> signalRHubKeys = new(StringComparer.OrdinalIgnoreCase);
        int signalRHubMethodsProbed = 0;

        foreach (SecurityAsyncSurfaceRecord record in asyncSurfaceRecords)
        {
            if (string.Equals(record.SurfaceKind, "GrpcMethod", StringComparison.OrdinalIgnoreCase))
            {
                grpcDiscovered++;
                if (record.ProbesRun > 0 || IsSurfaceProbedStatus(record.Status))
                {
                    grpcProbed++;
                }
            }
            else if (string.Equals(record.SurfaceKind, "EventConsumer", StringComparison.OrdinalIgnoreCase))
            {
                consumersDiscovered++;

                if (string.Equals(record.Status, "ReachedHandler", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.Status, "CompletedNoBusinessEffect", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.Status, "HandlerFailedBeforeBusinessLogic", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.Status, "Crashed", StringComparison.OrdinalIgnoreCase))
                {
                    consumersReachedHandler++;
                }

                SecurityAsyncPhaseOutcome? validPhase = record.PhaseOutcomes?.FirstOrDefault(
                    static p => string.Equals(p.Phase, "ValidEvent", StringComparison.OrdinalIgnoreCase));

                bool validCompleted = validPhase is not null
                    ? (string.Equals(validPhase.Outcome, "Completed", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(validPhase.Outcome, "CompletedNoBusinessEffect", StringComparison.OrdinalIgnoreCase))
                    : (string.Equals(record.Status, "ReachedHandler", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(record.Status, "CompletedNoBusinessEffect", StringComparison.OrdinalIgnoreCase));

                if (validCompleted)
                {
                    consumersCompleted++;

                    bool completedWithWrites = validPhase is not null
                        ? (string.Equals(validPhase.Outcome, "Completed", StringComparison.OrdinalIgnoreCase)
                            && (validPhase.SqlWrites > 0 || record.ObservedSqlWrites > 0))
                        : record.ObservedSqlWrites > 0;

                    if (completedWithWrites)
                    {
                        consumersCompletedWithWrites++;
                    }

                    if (HasCompletedWithBusinessWrites(record, validPhase))
                    {
                        consumersCompletedWithBusinessWrites++;
                    }
                }

                if (string.Equals(record.Status, "HandlerFailedBeforeBusinessLogic", StringComparison.OrdinalIgnoreCase))
                {
                    consumersFailedBeforeBusinessLogic++;
                }
                else if (string.Equals(record.Status, "InvalidProbeSetup", StringComparison.OrdinalIgnoreCase))
                {
                    consumersInvalidSetup++;
                }
                else if (string.Equals(record.Status, "Crashed", StringComparison.OrdinalIgnoreCase))
                {
                    consumersCrashed++;
                }
            }
            else if (string.Equals(record.SurfaceKind, "BackgroundJob", StringComparison.OrdinalIgnoreCase))
            {
                jobsDiscovered++;
                if (string.Equals(record.Status, "Executed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.Status, "ReachedHandler", StringComparison.OrdinalIgnoreCase))
                {
                    jobsExecuted++;
                }
            }
            else if (string.Equals(record.SurfaceKind, "SignalRHub", StringComparison.OrdinalIgnoreCase)
                || string.Equals(record.SurfaceKind, "SignalRHubMethod", StringComparison.OrdinalIgnoreCase))
            {
                string hubKey = !string.IsNullOrWhiteSpace(record.ServiceName) ? record.ServiceName : record.Target;
                if (!string.IsNullOrWhiteSpace(hubKey))
                {
                    signalRHubKeys.Add(hubKey);
                }

                bool isMethodRecord = string.Equals(record.SurfaceKind, "SignalRHubMethod", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(record.MemberName)
                        && !string.Equals(record.MemberName, "negotiate", StringComparison.OrdinalIgnoreCase));
                if (isMethodRecord && (record.ProbesRun > 0 || IsSurfaceProbedStatus(record.Status)))
                {
                    signalRHubMethodsProbed++;
                }
            }
        }

        int bolaOracleTotal = 0;
        int bolaOraclePass = 0;
        HashSet<string> bolaOracleEndpoints = new(StringComparer.OrdinalIgnoreCase);
        HashSet<(string EndpointId, string Persona)> bolaOracleEndpointPersonas = [];
        HashSet<(string EndpointId, string Persona)> bolaOraclePassEndpointPersonas = [];

        if (oracleVerifications is not null)
        {
            foreach (SecurityOracleVerificationRecord verification in oracleVerifications)
            {
                if (!string.Equals(verification.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bolaOracleTotal++;
                bool isPass = string.Equals(verification.Outcome, "Pass", StringComparison.OrdinalIgnoreCase);
                if (isPass)
                {
                    bolaOraclePass++;
                }

                string endpointId = verification.EndpointId ?? string.Empty;
                string persona = verification.Persona ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(endpointId))
                {
                    bolaOracleEndpoints.Add(endpointId);
                    if (!string.IsNullOrWhiteSpace(persona))
                    {
                        (string, string) key = (endpointId.ToUpperInvariant(), persona.ToUpperInvariant());
                        bolaOracleEndpointPersonas.Add(key);
                        if (isPass)
                        {
                            bolaOraclePassEndpointPersonas.Add(key);
                        }
                    }
                }
            }
        }

        int bolaFindingExtraTotal = 0;
        int bolaFindingEvaluated = 0;
        int deserializationNullBody5xxCount = 0;

        if (findings is not null)
        {
            foreach (MSecurityFinding finding in findings)
            {
                if (finding.IsSuppressedByBaseline || finding.IsBehavioralVerified)
                {
                    continue;
                }

                if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase))
                {
                    string endpointId = finding.EndpointId ?? string.Empty;
                    string? findingPersona = ExtractEvidenceValue(finding.Evidence, "Persona=");
                    bool alreadyInOracles;
                    bool alreadyCountedAsPass;

                    if (!string.IsNullOrWhiteSpace(endpointId) && !string.IsNullOrWhiteSpace(findingPersona))
                    {
                        (string, string) key = (endpointId.ToUpperInvariant(), findingPersona.ToUpperInvariant());
                        alreadyInOracles = bolaOracleEndpointPersonas.Contains(key);
                        alreadyCountedAsPass = bolaOraclePassEndpointPersonas.Contains(key);
                    }
                    else
                    {
                        alreadyInOracles = !string.IsNullOrWhiteSpace(endpointId) && bolaOracleEndpoints.Contains(endpointId);
                        alreadyCountedAsPass = false;
                    }

                    if (!alreadyInOracles)
                    {
                        bolaFindingExtraTotal++;
                    }

                    if (!alreadyCountedAsPass)
                    {
                        bolaFindingEvaluated++;
                    }
                }
                else if (finding.IsRuntimeFinding
                    && string.Equals(finding.RuleId, MSecurityRuleIds.MSEC111, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(finding.CweId, "CWE-476", StringComparison.OrdinalIgnoreCase)
                        || (finding.Evidence?.Contains("ProbeKind=UnboundNullBodyCrash", StringComparison.OrdinalIgnoreCase) ?? false)))
                {
                    deserializationNullBody5xxCount++;
                }
            }
        }

        int bolaProbesTotal = bolaOracleTotal + bolaFindingExtraTotal;
        int bolaProbesEvaluated = Math.Min(bolaProbesTotal, bolaOraclePass + bolaFindingEvaluated);

        int ownerTotal = ownerBaselineTelemetry?.AuthenticatedOwnerEndpointsTotal ?? 0;
        int ownerReached = ownerBaselineTelemetry?.AuthenticatedOwnerEndpointsReached ?? 0;
        int ownerUsingOverrides = ownerBaselineTelemetry?.AuthenticatedOwnerEndpointsUsingOverrides ?? 0;
        int ownerReachedViaVirtualDownstream = ownerBaselineTelemetry?.AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream ?? 0;
        int ownerReachedWithoutOverrides = ownerBaselineTelemetry is not null
            && (ownerBaselineTelemetry.AuthenticatedOwnerEndpointsReachedWithoutOverrides > 0
                || ownerBaselineTelemetry.AuthenticatedOwnerEndpointsUsingOverrides > 0
                || ownerReached == 0)
            ? ownerBaselineTelemetry.AuthenticatedOwnerEndpointsReachedWithoutOverrides
            : Math.Max(0, ownerReached - ownerUsingOverrides);
        double ownerReachRatioWithoutOverrides = ownerTotal > 0
            ? Math.Round((double)ownerReachedWithoutOverrides / ownerTotal, 4)
            : 0.0;
        double ownerReachRatio;
        string flowCoverageStatus;
        string? flowCoverageInsufficientReason;
        if (ownerTotal == 0)
        {
            ownerReachRatio = 0.0;
            flowCoverageStatus = "NotMeasured";
            flowCoverageInsufficientReason =
                "No authenticated owner endpoints were measured (AuthenticatedOwnerEndpointsTotal == 0); flow coverage cannot be evaluated.";
        }
        else
        {
            ownerReachRatio = Math.Round((double)ownerReached / ownerTotal, 4);
            bool insufficientOwnerCoverage = ownerReachRatio < 0.80;
            flowCoverageStatus = insufficientOwnerCoverage ? "InsufficientOwnerCoverage" : "Sufficient";
            flowCoverageInsufficientReason = insufficientOwnerCoverage
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "Owner reached {0}/{1} ({2:0.0}%) < 80.0% minimum threshold; flow coverage is insufficient to conclude the application is clean.",
                    ownerReached,
                    ownerTotal,
                    ownerReachRatio * 100.0)
                : null;
        }

        return new MSecurityCoverageAxisReport
        {
            TotalEndpoints = totalEndpoints,
            StaticAuditedEndpoints = totalEndpoints,
            BoundaryMutationsExecuted = boundaryMutationsExecuted,
            BoundaryMutationsPassedAuth = boundaryMutationsPassedAuth,
            BoundaryMutationsReachedValidation = boundaryMutationsReachedValidation,
            BoundaryMutationsReachedHandler = boundaryMutationsReachedHandler,
            UnhandledServerErrors = unhandledServerErrors,
            PersonaProbesExecuted = personaProbesExecuted,
            IastProbesExecuted = iastProbesExecuted,
            BusinessLogicProbesExecuted = businessLogicProbesExecuted,
            SimulationFlowChainsExecuted = simulationFlowChainsExecuted,
            SimulationFlowChainsAttempted = simulationFlowChainsAttempted,
            SimulationFlowChainsCompleted = simulationFlowChainsCompleted,
            SimulationFlowChainsEvaluated = simulationFlowChainsEvaluated,
            SimulationFlowChainsByType = simulationFlowChainsByType is not null
                ? new Dictionary<string, FlowChainTypeStats>(simulationFlowChainsByType, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, FlowChainTypeStats>(StringComparer.OrdinalIgnoreCase),
            FlowGraphEdgesBySource = flowGraphEdgesBySource is not null
                ? new Dictionary<string, int>(flowGraphEdgesBySource, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            EndpointArchetypeSummary = endpointArchetypeSummary is not null
                ? [.. endpointArchetypeSummary]
                : [],
            GrpcMethodsDiscovered = grpcDiscovered,
            GrpcMethodsProbed = grpcProbed,
            EventConsumersDiscovered = consumersDiscovered,
            EventConsumersReachedHandler = consumersReachedHandler,
            EventConsumersCompleted = consumersCompleted,
            EventConsumersCompletedWithWrites = consumersCompletedWithWrites,
            EventConsumersCompletedWithBusinessWrites = consumersCompletedWithBusinessWrites,
            EventConsumersFailedBeforeBusinessLogic = consumersFailedBeforeBusinessLogic,
            EventConsumersInvalidSetup = consumersInvalidSetup,
            EventConsumersCrashed = consumersCrashed,
            BolaProbesEvaluated = bolaProbesEvaluated,
            BolaProbesTotal = bolaProbesTotal,
            DeserializationNullBody5xxCount = deserializationNullBody5xxCount,
            BackgroundJobsDiscovered = jobsDiscovered,
            BackgroundJobsExecuted = jobsExecuted,
            SignalRHubsDiscovered = signalRHubKeys.Count,
            SignalRHubMethodsProbed = signalRHubMethodsProbed,
            AuthSchemeName = authSchemeName,
            UnsupportedPersonas = unsupportedPersonas
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            SkippedRoleGatedEndpoints = skippedRoleGatedEndpoints
                .Where(static e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static e => e, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            AuthenticatedOwnerEndpointsTotal = ownerTotal,
            AuthenticatedOwnerEndpointsReached = ownerReached,
            AuthenticatedOwnerEndpointsReachedWithoutOverrides = ownerReachedWithoutOverrides,
            AuthenticatedOwnerEndpointsUsingOverrides = ownerUsingOverrides,
            AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream = ownerReachedViaVirtualDownstream,
            AuthenticatedOwnerReachRatio = ownerReachRatio,
            AuthenticatedOwnerReachRatioWithoutOverrides = ownerReachRatioWithoutOverrides,
            OwnerReach = ownerBaselineTelemetry is not null && ownerBaselineTelemetry.AuthenticatedOwnerEndpointsTotal > 0
                ? ownerBaselineTelemetry.OwnerReach
                : ownerReachRatio,
            AuthenticatedGraphEndpointsTotal = ownerBaselineTelemetry?.AuthenticatedGraphEndpointsTotal ?? 0,
            AuthenticatedGraphOwnerReach = ownerBaselineTelemetry?.AuthenticatedGraphOwnerReach ?? 0.0,
            PhaseProbedOwnerEndpointsTotal = ownerBaselineTelemetry?.PhaseProbedOwnerEndpointsTotal ?? ownerTotal,
            PhaseProbedOwnerReach = ownerBaselineTelemetry?.PhaseProbedOwnerReach ?? ownerReachRatio,
            OwnerReachDenominatorDefinition = ownerBaselineTelemetry?.OwnerReachDenominatorDefinition ?? "AllProbedNonPublicEndpoints",
            OwnerReachMisses = ownerBaselineTelemetry?.OwnerReachMisses is { Count: > 0 }
                ? new Dictionary<string, int>(ownerBaselineTelemetry.OwnerReachMisses, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            FlowCoverageStatus = flowCoverageStatus,
            FlowCoverageInsufficientReason = flowCoverageInsufficientReason,
            SimulationSeed = simulationSeed,
            SimulationSeedHex = simulationSeed != 0UL ? $"0x{simulationSeed:X16}" : null,
            PersonaOperationalStatuses = personaOperationalStatuses is not null
                ? [.. personaOperationalStatuses]
                : [],
            PersonaResourceCapabilities = personaResourceCapabilities is not null
                ? [.. personaResourceCapabilities]
                : [],
            PersonaEndpointCapabilities = personaResourceCapabilities is not null
                ? [.. personaResourceCapabilities]
                : [],
            OwnershipUnverifiedEndpoints = ownershipUnverifiedEndpoints is not null
                ? [.. ownershipUnverifiedEndpoints]
                : [],
            TokenRevocationEndpointDeclared = tokenRevocationEndpointDeclared,
            TokenRevocationCoverageWarning = tokenRevocationEndpointDeclared ? null : tokenRevocationCoverageWarning,
            SimulationRequestsUsed = simulationRequestsUsed,
            SimulationMaxRequests = simulationMaxRequests,
            BudgetExhaustedChainsCount = budgetExhaustedChainsCount,
            BudgetExhaustedChainsByType = budgetExhaustedChainsByType is not null
                ? new Dictionary<string, int>(budgetExhaustedChainsByType, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            OwnerBaselineStatusDistribution = ownerBaselineTelemetry is not null
                ? new Dictionary<string, int>(ownerBaselineTelemetry.OwnerBaselineStatusDistribution, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            OwnerBaselineNon2xxReasons = ownerBaselineTelemetry is not null
                ? new Dictionary<string, string>(ownerBaselineTelemetry.OwnerBaselineNon2xxReasons, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            BodyIdBolaCandidateEndpoints = ownerBaselineTelemetry is not null
                ? [.. ownerBaselineTelemetry.BodyIdBolaCandidateEndpoints]
                : [],
            AutoSeededEmptyReadOnlyTables = ownerBaselineTelemetry?.AutoSeededEmptyReadOnlyTables is { Count: > 0 }
                ? [.. ownerBaselineTelemetry.AutoSeededEmptyReadOnlyTables]
                : []
        };
    }

    private static bool HasCompletedWithBusinessWrites(
        SecurityAsyncSurfaceRecord record,
        SecurityAsyncPhaseOutcome? validPhase)
    {
        if (validPhase is null)
        {
            return record.ObservedSqlWrites > 0
                && !(record.Notes?.Contains("BusinessEffect=InfraBusWritesOnly", StringComparison.OrdinalIgnoreCase) ?? false);
        }

        if (!string.Equals(validPhase.Outcome, "Completed", StringComparison.OrdinalIgnoreCase)
            || validPhase.SqlWrites <= 0)
        {
            return false;
        }

        if (record.Notes?.Contains("BusinessEffect=InfraBusWritesOnly", StringComparison.OrdinalIgnoreCase) == true)
        {
            return false;
        }

        string? details = validPhase.Details;
        if (string.IsNullOrWhiteSpace(details))
        {
            return true;
        }

        if (details.Contains("InfraBusWritesOnly=True", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (details.Contains("BusinessWriteTables=[", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        const string writeTablesPrefix = "WriteTables=[";
        int startIdx = details.IndexOf(writeTablesPrefix, StringComparison.OrdinalIgnoreCase);
        if (startIdx >= 0)
        {
            int contentStart = startIdx + writeTablesPrefix.Length;
            int endIdx = details.IndexOf(']', contentStart);
            if (endIdx > contentStart)
            {
                string tableList = details[contentStart..endIdx];
                string[] tables = tableList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tables.Length > 0)
                {
                    return true;
                }
            }
        }

        return true;
    }

    private static bool IsSurfaceProbedStatus(string? status)
    {
        return string.Equals(status, "AuthRejected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "ReachedHandler", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "Executed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "Crashed", StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<SecurityRuntimeAssemblyProvenance> CollectRuntimeProvenance(ILogger? logger = null)
    {
        Dictionary<string, SecurityRuntimeAssemblyProvenance> byName = new(StringComparer.OrdinalIgnoreCase);

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            AssemblyName asmName = assembly.GetName();
            string? name = asmName.Name;
            if (string.IsNullOrWhiteSpace(name)
                || !name.StartsWith("Muonroi.SecurityTesting", StringComparison.OrdinalIgnoreCase)
                || byName.ContainsKey(name))
            {
                continue;
            }

            string version = asmName.Version?.ToString() ?? "0.0.0.0";
            string infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? version;
            string sha256 = ComputeAssemblyFileSha256(assembly, logger);

            byName[name] = new SecurityRuntimeAssemblyProvenance(name, version, infoVersion, sha256);
        }

        return byName.Values
            .OrderBy(static p => p.AssemblyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ComputeAssemblyFileSha256(Assembly assembly, ILogger? logger)
    {
        if (assembly.IsDynamic)
        {
            return "dynamic";
        }

        try
        {
            string location = assembly.Location;
            if (string.IsNullOrWhiteSpace(location) || !File.Exists(location))
            {
                return "unavailable";
            }

            using FileStream stream = File.OpenRead(location);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (Exception ex)
        {
            logger?.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Unable to compute SHA-256 provenance for assembly {Assembly}: {Message}",
                assembly.FullName,
                ex.Message);
            return "unavailable";
        }
    }

    internal static void ReconcileUnreportedServerErrors(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        List<MSecurityFinding> allFindings)
        => ReconcileUnreportedServerErrors(
            hostContext,
            graph,
            allFindings,
            meshCallsBaselineByHost: null,
            logger: null);

    internal static void ReconcileUnreportedServerErrors(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        List<MSecurityFinding> allFindings,
        IReadOnlyDictionary<SecurityMeshHost, int>? meshCallsBaselineByHost,
        ILogger? logger,
        List<SecurityOracleVerificationRecord>? oracleVerifications = null)
    {
        ArgumentNullException.ThrowIfNull(hostContext);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(allFindings);

        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        IServiceProvider? services = hostContext.Services;
        bool isDevelopment = services?.GetService<IHostEnvironment>()?.IsDevelopment() ?? false;
        IConfiguration? configuration = services?.GetService<IConfiguration>();

        List<MiddlewareLifecycleObservation> observations = ReadMiddlewareObservations(hostContext);
        List<NormalizedMeshCall> allMeshCalls = CollectLiveAndRecordedMeshCalls(hostContext, meshCallsBaselineByHost, effectiveLogger);
        List<NormalizedMeshCall> livePeerGrpcInternalCalls = allMeshCalls
            .Where(static c => !c.IsVirtualized && IsGrpcInternalOrUnknownStatus(c.GrpcStatus))
            .ToList();
        List<SandboxOutboundHttpRequestRecord> sandboxOutboundRequests = ReadSandboxOutboundHttpRequests(hostContext);
        List<SecurityOutboundEscapeRecord> outboundEscapedCalls = CollectOutboundEscapedCalls(hostContext);
        IReadOnlyList<CapturedGrpcCallRecord> virtualGrpcCalls =
            services?.GetService<VirtualGrpcDownstreamHandler>()?.CapturedCalls ?? [];

        // Step A: Reconcile all HTTP >= 500 observations from MiddlewareLifecycleProbe.
        List<Unreported5xxCandidate> stepACandidates = [];
        HashSet<string> recordedScanBlockedEndpoints = new(StringComparer.OrdinalIgnoreCase);

        foreach (MiddlewareLifecycleObservation obs in observations)
        {
            if (obs.StatusCode < StatusCodes.Status500InternalServerError
                || obs.IsIntentionalFaultInjectionWindow)
            {
                continue;
            }

            // If an existing finding already triaged this exact ProbeId or TraceId (including Info causes),
            // do not re-emit it as an unreported crash.
            if (HasExistingFindingForProbeOrTrace(allFindings, obs.ProbeId, obs.TraceId))
            {
                continue;
            }

            if (IsObservationForTimedOutEndpoint(hostContext, graph, obs))
            {
                continue;
            }

            List<NormalizedMeshCall> correlatedLiveMeshCalls = FindCorrelatedMeshCalls(obs, allMeshCalls);
            NormalizedMeshCall? correlatedLiveGrpcInternal = correlatedLiveMeshCalls
                .FirstOrDefault(static c => !c.IsVirtualized && IsGrpcInternalOrUnknownStatus(c.GrpcStatus));
            bool correlatedLiveGrpcUnimplemented = correlatedLiveMeshCalls
                .Any(static c => !c.IsVirtualized && IsGrpcUnimplementedStatus(c.GrpcStatus));

            string responseBody = obs.ResponseBodySnippet ?? string.Empty;
            string diagnostics = BuildObservationDiagnostics(obs);
            bool leaksStack = !isDevelopment && ContainsReconciledStackTrace(responseBody);

            // A 5xx whose trace/correlation ID matches a recorded blocked or escaped outbound call is caused
            // by the scan itself (even when the app formats a stack trace in the 500 body): record NotEvaluated
            // with reason DependencyBlockedByScan and never emit a High finding.
            bool correlatedBlockedOrEscaped = correlatedLiveGrpcInternal is null
                && HasRecordedBlockedOrEscapedOutboundForObservation(obs, sandboxOutboundRequests, outboundEscapedCalls);
            if (correlatedBlockedOrEscaped)
            {
                MApiSecurityEndpointNode? blockedEndpoint = TryMatchEndpoint(graph, obs.Method, obs.Path);
                string blockedEndpointId = blockedEndpoint?.EndpointId
                    ?? $"{obs.Method.Trim().ToUpperInvariant()} {NormalizeRequestPath(obs.Path)}";
                if (oracleVerifications is not null && recordedScanBlockedEndpoints.Add(blockedEndpointId))
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC307,
                        Persona: "Unknown",
                        EndpointId: blockedEndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: obs.StatusCode,
                        Reason: RuntimeFailureClassifier.DependencyBlockedByScanReason,
                        Details: $"TraceId={obs.TraceId ?? "none"}; ProbeId={obs.ProbeId ?? "none"}; MatchedRecordedBlockedOrEscapedOutboundCall=True"));
                }

                continue;
            }

            bool isSandboxBlocked = !leaksStack
                && correlatedLiveGrpcInternal is null
                && IsObservationSandboxBlocked(obs, diagnostics, responseBody, sandboxOutboundRequests);
            if (isSandboxBlocked)
            {
                continue;
            }

            bool isUnimplemented = !leaksStack
                && (correlatedLiveGrpcUnimplemented
                    || RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(diagnostics, responseBody));
            if (isUnimplemented)
            {
                continue;
            }

            if (!leaksStack && correlatedLiveGrpcInternal is null && virtualGrpcCalls.Count > 0)
            {
                List<CapturedGrpcCallRecord> nearbyVirtualGrpc = FindNearbyVirtualGrpcCalls(obs, virtualGrpcCalls);
                if (nearbyVirtualGrpc.Count > 0
                    && RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                        hitVirtualGrpcDownstream: true,
                        obs.StatusCode,
                        responseBody,
                        diagnostics,
                        nearbyVirtualGrpc))
                {
                    continue;
                }
            }

            if (!leaksStack && RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(responseBody, diagnostics, out _))
            {
                continue;
            }

            if (!leaksStack && RuntimeFailureClassifier.IsDownstreamUnavailable(obs.StatusCode, responseBody, diagnostics))
            {
                continue;
            }

            if (!leaksStack
                && RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
                    responseBody,
                    diagnostics,
                    configuration,
                    out _,
                    out _))
            {
                continue;
            }

            MApiSecurityEndpointNode? matchedEndpoint = TryMatchEndpoint(graph, obs.Method, obs.Path);
            string normalizedPath = NormalizeRequestPath(obs.Path);
            string endpointId = matchedEndpoint?.EndpointId
                ?? $"{obs.Method.Trim().ToUpperInvariant()} {normalizedPath}";

            string? shortExceptionType = ExtractShortExceptionName(obs.DownstreamExceptionType);
            string? normalizedErrorCode = ExtractNormalizedErrorCode(responseBody);
            string groupErrorKey = !string.IsNullOrWhiteSpace(shortExceptionType)
                ? shortExceptionType
                : (!string.IsNullOrWhiteSpace(normalizedErrorCode)
                    ? normalizedErrorCode
                    : $"HTTP_{obs.StatusCode}");

            stepACandidates.Add(new Unreported5xxCandidate(
                Observation: obs,
                MatchedEndpoint: matchedEndpoint,
                EndpointId: endpointId,
                ShortExceptionType: shortExceptionType,
                NormalizedErrorCode: normalizedErrorCode,
                GroupErrorKey: groupErrorKey,
                LeaksStackTrace: leaksStack,
                CorrelatedLiveGrpcError: correlatedLiveGrpcInternal));
        }

        int stepAReconciledCount = 0;
        foreach (IGrouping<(string EndpointId, string GroupErrorKey), Unreported5xxCandidate> group in stepACandidates
            .GroupBy(static c => (
                EndpointId: c.EndpointId.ToUpperInvariant(),
                GroupErrorKey: c.GroupErrorKey.ToUpperInvariant())))
        {
            List<Unreported5xxCandidate> items = [.. group];
            Unreported5xxCandidate representative = items
                .OrderByDescending(static c => c.LeaksStackTrace)
                .ThenByDescending(static c => c.CorrelatedLiveGrpcError is not null)
                .ThenByDescending(static c => !string.IsNullOrWhiteSpace(c.Observation.TopAppFrame))
                .ThenByDescending(static c => !string.IsNullOrWhiteSpace(c.ShortExceptionType))
                .First();

            if (HasExistingCoveringRuntimeCrashFinding(
                allFindings,
                representative.EndpointId,
                representative.ShortExceptionType,
                representative.NormalizedErrorCode,
                items))
            {
                continue;
            }

            bool anyLeakedStack = items.Any(static c => c.LeaksStackTrace);
            MiddlewareLifecycleObservation obs = representative.Observation;
            string exceptionSummary = BuildReconciledExceptionSummary(
                obs.StatusCode,
                representative.ShortExceptionType,
                obs.DownstreamExceptionMessage,
                representative.NormalizedErrorCode);

            List<string> evidenceParts =
            [
                "Cause=ApplicationUnhandledError",
                "ReconciledFrom=MiddlewareLifecycleProbe"
            ];

            if (!string.IsNullOrWhiteSpace(obs.ProbeId))
            {
                evidenceParts.Add($"ProbeId={obs.ProbeId}");
            }

            if (!string.IsNullOrWhiteSpace(obs.TraceId))
            {
                evidenceParts.Add($"TraceId={obs.TraceId}");
            }

            evidenceParts.Add($"Path={obs.Path}");
            evidenceParts.Add($"Status=HTTP {obs.StatusCode}");
            evidenceParts.Add($"LeakedStackTrace={anyLeakedStack}");

            if (!string.IsNullOrWhiteSpace(representative.ShortExceptionType))
            {
                string exMsg = SanitizeSingleLine(obs.DownstreamExceptionMessage, 240);
                string serverEx = string.IsNullOrWhiteSpace(exMsg)
                    ? representative.ShortExceptionType
                    : $"{representative.ShortExceptionType}: {exMsg}";
                evidenceParts.Add($"ServerException={serverEx}");
            }

            evidenceParts.Add($"ObservedCount={items.Count}");

            if (!string.IsNullOrWhiteSpace(obs.TopAppFrame))
            {
                evidenceParts.Add($"TopAppFrame={obs.TopAppFrame}");
            }

            if (representative.CorrelatedLiveGrpcError is { } meshErr)
            {
                string grpcMethod = ExtractGrpcMethodPath(meshErr.RequestUri);
                string grpcStatus = NormalizeGrpcStatusValue(meshErr.GrpcStatus);
                evidenceParts.Add($"MatchedMeshGrpcError={grpcMethod}(GrpcStatus={grpcStatus})");
            }

            allFindings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = anyLeakedStack ? MSecuritySeverity.High : MSecuritySeverity.Medium,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A10:2025",
                CweId = anyLeakedStack ? "CWE-209" : "CWE-755",
                EndpointId = representative.EndpointId,
                LocationType = representative.MatchedEndpoint?.Transport.ControllerTypeName ?? nameof(MiddlewareLifecycleProbe),
                LocationMember = representative.MatchedEndpoint?.Transport.ActionMethodName ?? "MiddlewareReconciled5xx",
                Message =
                    $"{representative.EndpointId}: Unhandled HTTP {obs.StatusCode} server error observed during runtime audit and reconciled from middleware telemetry ({exceptionSummary}).",
                Evidence = string.Join("; ", evidenceParts),
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            });

            stepAReconciledCount++;
        }

        // Step B: Reconcile live peer mesh calls with gRPC Internal (13) or Unknown (2).
        int stepBReconciledCount = ReconcileLiveMeshGrpcInternalErrors(
            graph,
            allFindings,
            observations,
            livePeerGrpcInternalCalls);

        if (stepAReconciledCount > 0 || stepBReconciledCount > 0)
        {
            effectiveLogger.LogInformation(
                "[SecurityAuditOrchestrator] Reconciled {HttpReconciled} unreported HTTP 5xx middleware observation(s) and {MeshReconciled} live peer gRPC 13/2 call(s).",
                stepAReconciledCount,
                stepBReconciledCount);
        }
    }

    private static int ReconcileLiveMeshGrpcInternalErrors(
        MApiSecurityGraph graph,
        List<MSecurityFinding> allFindings,
        List<MiddlewareLifecycleObservation> observations,
        List<NormalizedMeshCall> livePeerGrpcInternalCalls)
    {
        if (livePeerGrpcInternalCalls.Count == 0)
        {
            return 0;
        }

        int emitted = 0;
        List<(NormalizedMeshCall Call, MiddlewareLifecycleObservation Observation, MApiSecurityEndpointNode? Endpoint, string EndpointId)> callerCorrelatedPending = [];
        List<NormalizedMeshCall> unmatchedPending = [];

        foreach (NormalizedMeshCall call in livePeerGrpcInternalCalls)
        {
            if (RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(call.ExceptionSummary, null))
            {
                continue;
            }

            string grpcMethod = ExtractGrpcMethodPath(call.RequestUri);
            string grpcStatus = NormalizeGrpcStatusValue(call.GrpcStatus);
            string normalizedTraceId = NormalizeTraceId(call.CorrelationId) ?? call.CorrelationId ?? string.Empty;

            // Check whether this live peer call occurred during an intentional chaos fault-injection window.
            MiddlewareLifecycleObservation? correlatedObs = FindCorrelatedObservation(call, observations);
            if (correlatedObs is { IsIntentionalFaultInjectionWindow: true })
            {
                continue;
            }

            // 1. Check if an existing finding (including Step-A reconciled findings) already correlates by TraceId.
            MSecurityFinding? traceMatchedFinding = FindFindingByCorrelatedTraceId(allFindings, call.CorrelationId);
            if (traceMatchedFinding is not null)
            {
                AppendMeshGrpcErrorToFinding(traceMatchedFinding, grpcMethod, grpcStatus, normalizedTraceId);
                continue;
            }

            // 2. If an HTTP caller observation correlates by TraceId (even if HTTP caller swallowed it or returned 500),
            // ensure that caller endpoint has a finding or enrich its existing finding's Evidence.
            if (correlatedObs is not null)
            {
                MApiSecurityEndpointNode? matchedEndpoint = TryMatchEndpoint(graph, correlatedObs.Method, correlatedObs.Path);
                string normalizedPath = NormalizeRequestPath(correlatedObs.Path);
                string callerEndpointId = matchedEndpoint?.EndpointId
                    ?? $"{correlatedObs.Method.Trim().ToUpperInvariant()} {normalizedPath}";

                MSecurityFinding? existingEndpointFinding = allFindings.FirstOrDefault(f =>
                    f.IsRuntimeFinding
                    && !string.IsNullOrWhiteSpace(f.EndpointId)
                    && string.Equals(f.EndpointId, callerEndpointId, StringComparison.OrdinalIgnoreCase)
                    && IsCrashCoveringRule(f));

                if (existingEndpointFinding is not null)
                {
                    AppendMeshGrpcErrorToFinding(existingEndpointFinding, grpcMethod, grpcStatus, normalizedTraceId);
                }
                else
                {
                    callerCorrelatedPending.Add((call, correlatedObs, matchedEndpoint, callerEndpointId));
                }

                continue;
            }

            // 3. If no HTTP observation matched, check if an MSEC310 finding on the peer service already reported this gRPC method.
            if (HasExistingMsec310ForGrpcMethod(allFindings, grpcMethod))
            {
                continue;
            }

            unmatchedPending.Add(call);
        }

        // Emit deduplicated caller-correlated live mesh gRPC 13/2 findings.
        foreach (var group in callerCorrelatedPending.GroupBy(static item => (
            EndpointId: item.EndpointId.ToUpperInvariant(),
            GrpcMethod: ExtractGrpcMethodPath(item.Call.RequestUri).ToUpperInvariant(),
            GrpcStatus: NormalizeGrpcStatusValue(item.Call.GrpcStatus).ToUpperInvariant())))
        {
            var items = group.ToList();
            var rep = items[0];
            string grpcMethod = ExtractGrpcMethodPath(rep.Call.RequestUri);
            string grpcStatus = NormalizeGrpcStatusValue(rep.Call.GrpcStatus);
            string? traceId = NormalizeTraceId(rep.Observation.TraceId)
                ?? NormalizeTraceId(rep.Call.CorrelationId)
                ?? rep.Call.CorrelationId;

            List<string> evidenceParts =
            [
                "Cause=ApplicationUnhandledError",
                "ReconciledFrom=LiveMeshGrpcInternal"
            ];

            if (!string.IsNullOrWhiteSpace(traceId))
            {
                evidenceParts.Add($"TraceId={traceId}");
            }

            evidenceParts.Add($"Path={rep.Observation.Path}");
            evidenceParts.Add($"Status=HTTP {rep.Observation.StatusCode}");
            evidenceParts.Add($"MeshGrpcError={grpcMethod}(GrpcStatus={grpcStatus})");
            evidenceParts.Add($"SourceService={rep.Call.SourceService}");
            evidenceParts.Add($"TargetService={rep.Call.TargetService}");
            evidenceParts.Add($"GrpcMethod={grpcMethod}");
            evidenceParts.Add($"GrpcStatus={grpcStatus}");
            evidenceParts.Add($"ObservedCount={items.Count}");

            if (!string.IsNullOrWhiteSpace(rep.Call.ExceptionSummary))
            {
                evidenceParts.Add($"ServerException={SanitizeSingleLine(rep.Call.ExceptionSummary, 240)}");
            }

            allFindings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A10:2025",
                CweId = "CWE-755",
                EndpointId = rep.EndpointId,
                LocationType = rep.Endpoint?.Transport.ControllerTypeName ?? rep.Call.SourceService,
                LocationMember = rep.Endpoint?.Transport.ActionMethodName ?? grpcMethod,
                Message =
                    $"{rep.EndpointId}: Live peer gRPC call '{grpcMethod}' on '{rep.Call.TargetService}' returned gRPC status {grpcStatus} during request execution (HTTP {rep.Observation.StatusCode}) and was reconciled from mesh telemetry.",
                Evidence = string.Join("; ", evidenceParts),
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            });

            emitted++;
        }

        // Emit deduplicated unmatched live peer gRPC 13/2 findings targeting the mesh RPC path.
        foreach (var group in unmatchedPending.GroupBy(static call => (
            TargetService: (call.TargetService ?? string.Empty).Trim().ToUpperInvariant(),
            GrpcMethod: ExtractGrpcMethodPath(call.RequestUri).ToUpperInvariant(),
            GrpcStatus: NormalizeGrpcStatusValue(call.GrpcStatus).ToUpperInvariant())))
        {
            List<NormalizedMeshCall> items = [.. group];
            NormalizedMeshCall rep = items[0];
            string grpcMethod = ExtractGrpcMethodPath(rep.RequestUri);
            string grpcStatus = NormalizeGrpcStatusValue(rep.GrpcStatus);
            string? traceId = NormalizeTraceId(rep.CorrelationId) ?? rep.CorrelationId;
            string endpointId = $"GRPC {grpcMethod}";

            List<string> evidenceParts =
            [
                "Cause=ApplicationUnhandledError",
                "ReconciledFrom=LiveMeshGrpcInternal"
            ];

            if (!string.IsNullOrWhiteSpace(traceId))
            {
                evidenceParts.Add($"TraceId={traceId}");
            }

            evidenceParts.Add($"SourceService={rep.SourceService}");
            evidenceParts.Add($"TargetService={rep.TargetService}");
            evidenceParts.Add($"GrpcMethod={grpcMethod}");
            evidenceParts.Add($"GrpcStatus={grpcStatus}");
            evidenceParts.Add($"ObservedCount={items.Count}");

            if (!string.IsNullOrWhiteSpace(rep.ExceptionSummary))
            {
                evidenceParts.Add($"ServerException={SanitizeSingleLine(rep.ExceptionSummary, 240)}");
            }

            allFindings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A10:2025",
                CweId = "CWE-755",
                EndpointId = endpointId,
                LocationType = string.IsNullOrWhiteSpace(rep.TargetService) ? nameof(SecurityMeshHost) : rep.TargetService,
                LocationMember = grpcMethod,
                Message =
                    $"{endpointId}: Live peer gRPC call from '{rep.SourceService}' to '{rep.TargetService}' returned gRPC status {grpcStatus} and was reconciled from mesh telemetry.",
                Evidence = string.Join("; ", evidenceParts),
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            });

            emitted++;
        }

        return emitted;
    }

    private static Dictionary<SecurityMeshHost, int> CaptureActiveMeshCallBaselines(
        ISecurityTestHostContext hostContext,
        ILogger logger)
    {
        Dictionary<SecurityMeshHost, int> baselines = new(ReferenceEqualityComparer.Instance);
        foreach (SecurityMeshHost meshHost in DiscoverActiveMeshHosts(hostContext, logger))
        {
            baselines[meshHost] = meshHost.RecordedCrossServiceCalls.Count;
        }

        return baselines;
    }

    private static List<SecurityMeshHost> DiscoverActiveMeshHosts(
        ISecurityTestHostContext hostContext,
        ILogger logger)
    {
        List<SecurityMeshHost> meshHosts = [];
        HashSet<SecurityMeshHost> seen = new(ReferenceEqualityComparer.Instance);
        IServiceProvider? services = hostContext.Services;
        if (services is null)
        {
            return meshHosts;
        }

        try
        {
            SecurityMeshHost? directHost = services.GetService<SecurityMeshHost>();
            if (directHost is not null && seen.Add(directHost))
            {
                meshHosts.Add(directHost);
            }

            foreach (IHttpMessageHandlerBuilderFilter filter in services.GetServices<IHttpMessageHandlerBuilderFilter>())
            {
                if (filter is null)
                {
                    continue;
                }

                Type filterType = filter.GetType();
                if (filterType.DeclaringType == typeof(SecurityMeshHost))
                {
                    PropertyInfo? meshProp = filterType.GetProperty(
                        "MeshHost",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (meshProp?.GetValue(filter) is SecurityMeshHost discoveredHost && seen.Add(discoveredHost))
                    {
                        meshHosts.Add(discoveredHost);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[SecurityAuditOrchestrator] Could not discover active SecurityMeshHost instances from host DI: {Message}",
                ex.Message);
        }

        return meshHosts;
    }

    private static List<NormalizedMeshCall> CollectLiveAndRecordedMeshCalls(
        ISecurityTestHostContext hostContext,
        IReadOnlyDictionary<SecurityMeshHost, int>? meshCallsBaselineByHost,
        ILogger logger)
    {
        List<NormalizedMeshCall> calls = [];
        HashSet<string> dedupKeys = new(StringComparer.OrdinalIgnoreCase);

        void TryAddCall(NormalizedMeshCall call)
        {
            string key = $"{call.SourceService}|{call.TargetService}|{call.RequestUri}|{call.CorrelationId}|{call.GrpcStatus}|{call.TimestampUtc.ToUnixTimeMilliseconds()}";
            if (dedupKeys.Add(key))
            {
                calls.Add(call);
            }
        }

        if (hostContext.Properties.TryGetValue(MeshCrossServiceCallsPropertyKey, out object? rawMeshCalls))
        {
            if (rawMeshCalls is IEnumerable<SecurityMeshCallTelemetry> telemetryCalls)
            {
                foreach (SecurityMeshCallTelemetry t in telemetryCalls)
                {
                    TryAddCall(new NormalizedMeshCall(
                        t.SourceService,
                        t.TargetService,
                        t.Method,
                        t.RequestUri,
                        t.StatusCode,
                        t.GrpcStatus,
                        t.TimestampUtc,
                        t.CorrelationId,
                        t.IsVirtualized,
                        t.ExceptionSummary));
                }
            }
            else if (rawMeshCalls is IEnumerable<MeshHttpCallRecord> recordCalls)
            {
                foreach (MeshHttpCallRecord r in recordCalls)
                {
                    TryAddCall(new NormalizedMeshCall(
                        r.SourceService,
                        r.TargetService,
                        r.Method,
                        r.RequestUri,
                        r.StatusCode,
                        r.GrpcStatus,
                        r.TimestampUtc,
                        r.CorrelationId,
                        r.IsVirtualized,
                        r.ExceptionSummary));
                }
            }
        }

        foreach (SecurityMeshHost meshHost in DiscoverActiveMeshHosts(hostContext, logger))
        {
            IReadOnlyList<MeshHttpCallRecord> recorded = meshHost.RecordedCrossServiceCalls;
            int startIndex = 0;
            if (meshCallsBaselineByHost is not null
                && meshCallsBaselineByHost.TryGetValue(meshHost, out int baseline)
                && baseline >= 0
                && baseline <= recorded.Count)
            {
                startIndex = baseline;
            }

            for (int i = startIndex; i < recorded.Count; i++)
            {
                MeshHttpCallRecord r = recorded[i];
                TryAddCall(new NormalizedMeshCall(
                    r.SourceService,
                    r.TargetService,
                    r.Method,
                    r.RequestUri,
                    r.StatusCode,
                    r.GrpcStatus,
                    r.TimestampUtc,
                    r.CorrelationId,
                    r.IsVirtualized,
                    r.ExceptionSummary));
            }
        }

        return calls;
    }

    private static List<MiddlewareLifecycleObservation> ReadMiddlewareObservations(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey, out object? raw)
            && raw is IEnumerable<MiddlewareLifecycleObservation> observations)
        {
            return [.. observations];
        }

        return [];
    }

    private static List<SandboxOutboundHttpRequestRecord> ReadSandboxOutboundHttpRequests(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(SandboxPropertyKeys.OutboundHttpRequests, out object? raw)
            && raw is IEnumerable<SandboxOutboundHttpRequestRecord> records)
        {
            return [.. records];
        }

        return [];
    }

    private static bool HasRecordedBlockedOrEscapedOutboundForObservation(
        MiddlewareLifecycleObservation obs,
        List<SandboxOutboundHttpRequestRecord> sandboxOutboundRequests,
        List<SecurityOutboundEscapeRecord> outboundEscapedCalls)
    {
        string? obsTrace = string.IsNullOrWhiteSpace(obs.TraceId) ? null : obs.TraceId.Trim();
        string? obsProbe = string.IsNullOrWhiteSpace(obs.ProbeId) ? null : obs.ProbeId.Trim();
        if (obsTrace is null && obsProbe is null)
        {
            return false;
        }

        foreach (SandboxOutboundHttpRequestRecord req in sandboxOutboundRequests)
        {
            if (!req.WasBlocked)
            {
                continue;
            }

            if ((obsTrace is not null
                    && !string.IsNullOrWhiteSpace(req.TraceId)
                    && string.Equals(req.TraceId.Trim(), obsTrace, StringComparison.OrdinalIgnoreCase))
                || (obsProbe is not null
                    && !string.IsNullOrWhiteSpace(req.CorrelationId)
                    && string.Equals(req.CorrelationId.Trim(), obsProbe, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        foreach (SecurityOutboundEscapeRecord esc in outboundEscapedCalls)
        {
            if ((obsTrace is not null
                    && !string.IsNullOrWhiteSpace(esc.TraceId)
                    && string.Equals(esc.TraceId.Trim(), obsTrace, StringComparison.OrdinalIgnoreCase))
                || (obsProbe is not null
                    && !string.IsNullOrWhiteSpace(esc.CorrelationId)
                    && string.Equals(esc.CorrelationId.Trim(), obsProbe, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsObservationSandboxBlocked(
        MiddlewareLifecycleObservation obs,
        string diagnostics,
        string responseBody,
        List<SandboxOutboundHttpRequestRecord> sandboxOutboundRequests)
    {
        if (RuntimeFailureClassifier.ContainsSandboxBlockedDownstreamMarker(responseBody, diagnostics))
        {
            return true;
        }

        if (sandboxOutboundRequests.Count == 0)
        {
            return false;
        }

        // Z2: Exact TraceId correlation between an HTTP 500 observation and a sandbox-blocked outbound call
        // proves the 500 occurred on a trace whose outbound HTTP dependency was blocked by the scanner
        // (regardless of how the app wrapped the 403/502 error message).
        if (!string.IsNullOrWhiteSpace(obs.TraceId)
            && sandboxOutboundRequests.Any(r =>
                r.WasBlocked
                && !string.IsNullOrWhiteSpace(r.TraceId)
                && string.Equals(r.TraceId, obs.TraceId, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (obs.ObservedAtUtc == default)
        {
            return false;
        }

        bool hasNearbySandboxBlock = sandboxOutboundRequests.Any(r =>
            r.WasBlocked
            && r.InterceptedAtUtc != default
            && r.InterceptedAtUtc <= obs.ObservedAtUtc.AddMilliseconds(100)
            && r.InterceptedAtUtc >= obs.ObservedAtUtc.AddSeconds(-2));

        if (!hasNearbySandboxBlock)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(obs.DownstreamExceptionType)
            || diagnostics.Contains("HttpRequestException", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("BadGateway", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("Forbidden", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("502", StringComparison.OrdinalIgnoreCase)
            || responseBody.Contains("BadGateway", StringComparison.OrdinalIgnoreCase)
            || responseBody.Contains("Forbidden", StringComparison.OrdinalIgnoreCase)
            || responseBody.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase);
    }

    private static List<CapturedGrpcCallRecord> FindNearbyVirtualGrpcCalls(
        MiddlewareLifecycleObservation obs,
        IReadOnlyList<CapturedGrpcCallRecord> virtualGrpcCalls)
    {
        List<CapturedGrpcCallRecord> matched = [];
        foreach (CapturedGrpcCallRecord call in virtualGrpcCalls)
        {
            bool traceMatched = false;
            if (!string.IsNullOrWhiteSpace(obs.TraceId))
            {
                if (call.Headers.TryGetValue("traceparent", out string? tp)
                    && TraceIdsCorrelate(obs.TraceId, tp))
                {
                    traceMatched = true;
                }
                else if (call.Headers.TryGetValue("X-Correlation-Id", out string? corr)
                    && TraceIdsCorrelate(obs.TraceId, corr))
                {
                    traceMatched = true;
                }
            }

            if (traceMatched)
            {
                matched.Add(call);
                continue;
            }

            if (obs.ObservedAtUtc != default
                && call.TimestampUtc != default
                && call.TimestampUtc <= obs.ObservedAtUtc.AddMilliseconds(100)
                && call.TimestampUtc >= obs.ObservedAtUtc.AddSeconds(-2))
            {
                matched.Add(call);
            }
        }

        return matched;
    }

    private static List<NormalizedMeshCall> FindCorrelatedMeshCalls(
        MiddlewareLifecycleObservation obs,
        List<NormalizedMeshCall> meshCalls)
    {
        if (meshCalls.Count == 0)
        {
            return [];
        }

        List<NormalizedMeshCall> matched = [];
        foreach (NormalizedMeshCall call in meshCalls)
        {
            if (TraceIdsCorrelate(obs.TraceId, call.CorrelationId)
                || TraceIdsCorrelate(obs.ProbeId, call.CorrelationId))
            {
                matched.Add(call);
            }
        }

        return matched;
    }

    private static MiddlewareLifecycleObservation? FindCorrelatedObservation(
        NormalizedMeshCall call,
        List<MiddlewareLifecycleObservation> observations)
    {
        if (observations.Count == 0 || string.IsNullOrWhiteSpace(call.CorrelationId))
        {
            return null;
        }

        MiddlewareLifecycleObservation? fallback = null;
        foreach (MiddlewareLifecycleObservation obs in observations)
        {
            if (!TraceIdsCorrelate(obs.TraceId, call.CorrelationId)
                && !TraceIdsCorrelate(obs.ProbeId, call.CorrelationId))
            {
                continue;
            }

            if (obs.StatusCode >= StatusCodes.Status500InternalServerError)
            {
                return obs;
            }

            fallback ??= obs;
        }

        if (fallback is not null)
        {
            return fallback;
        }

        // Temporal fallback (±2s): when the HTTP host emitted a different W3C TraceId than the mesh
        // probe correlation header, match an HTTP >= 500 observation that threw RpcException in the same window.
        if (call.TimestampUtc != default)
        {
            MiddlewareLifecycleObservation? closestRpc500 = null;
            TimeSpan bestDelta = TimeSpan.FromSeconds(2);
            foreach (MiddlewareLifecycleObservation obs in observations)
            {
                if (obs.StatusCode < StatusCodes.Status500InternalServerError
                    || string.IsNullOrWhiteSpace(obs.DownstreamExceptionType)
                    || !obs.DownstreamExceptionType.Contains("RpcException", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                TimeSpan delta = (obs.ObservedAtUtc - call.TimestampUtc).Duration();
                if (delta <= bestDelta)
                {
                    bestDelta = delta;
                    closestRpc500 = obs;
                }
            }

            if (closestRpc500 is not null)
            {
                return closestRpc500;
            }
        }

        return null;
    }

    private static MSecurityFinding? FindFindingByCorrelatedTraceId(
        List<MSecurityFinding> allFindings,
        string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId))
        {
            return null;
        }

        foreach (MSecurityFinding finding in allFindings)
        {
            if (!finding.IsRuntimeFinding || string.IsNullOrWhiteSpace(finding.Evidence))
            {
                continue;
            }

            string? findingTraceId = ExtractEvidenceValue(finding.Evidence, "TraceId=");
            if (TraceIdsCorrelate(findingTraceId, correlationId))
            {
                return finding;
            }
        }

        return null;
    }

    private static bool HasExistingFindingForProbeOrTrace(
        List<MSecurityFinding> allFindings,
        string? probeId,
        string? traceId)
    {
        if (string.IsNullOrWhiteSpace(probeId) && string.IsNullOrWhiteSpace(traceId))
        {
            return false;
        }

        foreach (MSecurityFinding finding in allFindings)
        {
            if (!finding.IsRuntimeFinding || string.IsNullOrWhiteSpace(finding.Evidence))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(probeId))
            {
                string? findingProbeId = ExtractEvidenceValue(finding.Evidence, "ProbeId=");
                if (string.Equals(findingProbeId, probeId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(traceId))
            {
                string? findingTraceId = ExtractEvidenceValue(finding.Evidence, "TraceId=");
                if (TraceIdsCorrelate(findingTraceId, traceId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasExistingCoveringRuntimeCrashFinding(
        List<MSecurityFinding> allFindings,
        string endpointId,
        string? obsExceptionType,
        string? obsErrorCode,
        List<Unreported5xxCandidate> groupItems)
    {
        foreach (MSecurityFinding finding in allFindings)
        {
            if (!finding.IsRuntimeFinding || !IsCrashCoveringRule(finding))
            {
                continue;
            }

            // Never treat latency anomalies (CWE-400) or concurrent tenant bleed (CWE-362) as covering a 5xx crash.
            if (string.Equals(finding.CweId, "CWE-400", StringComparison.OrdinalIgnoreCase)
                || string.Equals(finding.CweId, "CWE-362", StringComparison.OrdinalIgnoreCase)
                || (finding.Evidence?.Contains("ElapsedMs=", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            if (!string.Equals(finding.EndpointId?.Trim(), endpointId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            CrashFingerprint existingFp = ExtractCrashFingerprint(finding);

            // Check exact TraceId/ProbeId match first.
            foreach (Unreported5xxCandidate item in groupItems)
            {
                if (TraceIdsCorrelate(existingFp.TraceId, item.Observation.TraceId))
                {
                    return true;
                }
            }

            // Distinct known exception types on the same endpoint are separate bugs.
            if (!string.IsNullOrWhiteSpace(existingFp.ExceptionType)
                && !string.IsNullOrWhiteSpace(obsExceptionType)
                && !string.Equals(existingFp.ExceptionType, obsExceptionType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Distinct known error codes without matching exception type are separate bugs.
            bool matchingException = !string.IsNullOrWhiteSpace(existingFp.ExceptionType)
                && string.Equals(existingFp.ExceptionType, obsExceptionType, StringComparison.OrdinalIgnoreCase);

            if (!matchingException
                && !string.IsNullOrWhiteSpace(existingFp.ErrorCode)
                && !string.IsNullOrWhiteSpace(obsErrorCode)
                && !string.Equals(existingFp.ErrorCode, obsErrorCode, StringComparison.OrdinalIgnoreCase)
                && !ExceptionMatchesErrorCode(obsExceptionType, existingFp.ErrorCode)
                && !ExceptionMatchesErrorCode(existingFp.ExceptionType, obsErrorCode))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool IsCrashCoveringRule(MSecurityFinding finding)
        => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC307, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC111, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC306, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC302, StringComparison.OrdinalIgnoreCase);

    private static bool HasExistingMsec310ForGrpcMethod(List<MSecurityFinding> allFindings, string grpcMethod)
    {
        if (string.IsNullOrWhiteSpace(grpcMethod))
        {
            return false;
        }

        string trimmedMethod = grpcMethod.TrimStart('/');
        foreach (MSecurityFinding finding in allFindings)
        {
            if (!finding.IsRuntimeFinding
                || !string.Equals(finding.RuleId, MSecurityRuleIds.MSEC310, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if ((!string.IsNullOrWhiteSpace(finding.EndpointId)
                    && finding.EndpointId.Contains(trimmedMethod, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(finding.LocationMember)
                    && finding.LocationMember.Contains(trimmedMethod, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(finding.Evidence)
                    && finding.Evidence.Contains(trimmedMethod, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendMeshGrpcErrorToFinding(
        MSecurityFinding finding,
        string grpcMethod,
        string grpcStatus,
        string? traceId)
    {
        string evidence = finding.Evidence ?? string.Empty;
        string marker = $"{grpcMethod}(GrpcStatus={grpcStatus})";
        if (evidence.Contains($"MatchedMeshGrpcError={marker}", StringComparison.OrdinalIgnoreCase)
            || evidence.Contains($"MeshGrpcError={marker}", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        List<string> appended = [$"MeshGrpcError={marker}"];
        if (!string.IsNullOrWhiteSpace(traceId)
            && !evidence.Contains("TraceId=", StringComparison.OrdinalIgnoreCase))
        {
            appended.Add($"TraceId={traceId}");
        }

        string extra = string.Join("; ", appended);
        finding.Evidence = string.IsNullOrWhiteSpace(evidence)
            ? extra
            : $"{evidence}; {extra}";
    }

    private static MApiSecurityEndpointNode? TryMatchEndpoint(
        MApiSecurityGraph graph,
        string method,
        string path)
    {
        if (graph.Endpoints.Count == 0 || string.IsNullOrWhiteSpace(method))
        {
            return null;
        }

        string normalizedMethod = method.Trim();
        string normalizedPath = NormalizeRequestPath(path);
        string[] pathSegments = SplitPathSegments(normalizedPath);

        MApiSecurityEndpointNode? bestMatch = null;
        int bestLiteralScore = -1;

        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            if (!string.Equals(endpoint.Transport.HttpMethod, normalizedMethod, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalizedTemplate = NormalizeRequestPath(endpoint.Transport.RouteTemplate);
            if (string.Equals(normalizedTemplate, normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                return endpoint;
            }

            string[] templateSegments = SplitPathSegments(normalizedTemplate);
            if (TryMatchRouteTemplateSegments(templateSegments, pathSegments, out int literalScore)
                && literalScore > bestLiteralScore)
            {
                bestLiteralScore = literalScore;
                bestMatch = endpoint;
            }
        }

        return bestMatch;
    }

    private static bool TryMatchRouteTemplateSegments(
        string[] templateSegments,
        string[] pathSegments,
        out int literalScore)
    {
        literalScore = 0;
        int ti = 0;
        int pi = 0;

        while (ti < templateSegments.Length && pi < pathSegments.Length)
        {
            string tSeg = templateSegments[ti];
            string pSeg = pathSegments[pi];

            if (IsCatchAllPlaceholder(tSeg))
            {
                return true;
            }

            if (IsRoutePlaceholderSegment(tSeg))
            {
                ti++;
                pi++;
                continue;
            }

            if (string.Equals(tSeg, pSeg, StringComparison.OrdinalIgnoreCase))
            {
                literalScore++;
                ti++;
                pi++;
                continue;
            }

            // Z3: Support inline placeholder segments such as "v{version:apiVersion}" matching "v1"
            // so reconciled 5xx observations map back to the canonical route template instead of splitting
            // into per-concrete-ID endpoints (e.g. "jobtitle/-1" vs "jobtitle/{id:long}").
            if (MatchesInlinePlaceholderSegment(tSeg, pSeg))
            {
                ti++;
                pi++;
                continue;
            }

            return false;
        }

        if (pi < pathSegments.Length)
        {
            return false;
        }

        while (ti < templateSegments.Length)
        {
            if (IsOptionalOrCatchAllPlaceholder(templateSegments[ti]))
            {
                ti++;
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsRoutePlaceholderSegment(string segment)
        => segment.Length >= 3 && segment[0] == '{' && segment[^1] == '}';

    private static bool MatchesInlinePlaceholderSegment(string templateSegment, string pathSegment)
    {
        int openBrace = templateSegment.IndexOf('{');
        int closeBrace = openBrace >= 0 ? templateSegment.LastIndexOf('}') : -1;
        if (openBrace < 0 || closeBrace <= openBrace)
        {
            return false;
        }

        string prefix = templateSegment[..openBrace];
        string suffix = templateSegment[(closeBrace + 1)..];
        if (pathSegment.Length < prefix.Length + suffix.Length + 1)
        {
            return false;
        }

        return pathSegment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && pathSegment.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCatchAllPlaceholder(string segment)
        => IsRoutePlaceholderSegment(segment) && segment.Length >= 4 && segment[1] == '*';

    private static bool IsOptionalOrCatchAllPlaceholder(string segment)
        => IsRoutePlaceholderSegment(segment)
            && (segment[1] == '*' || segment.Contains('?', StringComparison.Ordinal) || segment.Contains('=', StringComparison.Ordinal));

    private static string NormalizeRequestPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return "/";
        }

        string trimmed = rawPath.Trim();
        int queryIdx = trimmed.IndexOf('?');
        if (queryIdx >= 0)
        {
            trimmed = trimmed[..queryIdx];
        }

        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    private static string[] SplitPathSegments(string normalizedPath)
        => normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static bool TraceIdsCorrelate(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        string trimmedA = a.Trim();
        string trimmedB = b.Trim();
        if (string.Equals(trimmedA, trimmedB, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? normA = NormalizeTraceId(trimmedA);
        string? normB = NormalizeTraceId(trimmedB);
        if (!string.IsNullOrWhiteSpace(normA)
            && !string.IsNullOrWhiteSpace(normB)
            && string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string? NormalizeTraceId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        Match w3cMatch = W3cTraceParentRegex.Match(trimmed);
        if (w3cMatch.Success)
        {
            return w3cMatch.Groups["traceId"].Value;
        }

        return trimmed;
    }

    private static bool IsGrpcInternalOrUnknownStatus(string? grpcStatus)
    {
        if (string.IsNullOrWhiteSpace(grpcStatus))
        {
            return false;
        }

        string trimmed = grpcStatus.Trim();
        return string.Equals(trimmed, "13", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Internal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "2", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGrpcUnimplementedStatus(string? grpcStatus)
    {
        if (string.IsNullOrWhiteSpace(grpcStatus))
        {
            return false;
        }

        string trimmed = grpcStatus.Trim();
        return string.Equals(trimmed, "12", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Unimplemented", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeGrpcStatusValue(string? grpcStatus)
    {
        if (string.IsNullOrWhiteSpace(grpcStatus))
        {
            return "unknown";
        }

        string trimmed = grpcStatus.Trim();
        if (string.Equals(trimmed, "Internal", StringComparison.OrdinalIgnoreCase))
        {
            return "13";
        }

        if (string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return "2";
        }

        return trimmed;
    }

    private static string ExtractGrpcMethodPath(string? requestUri)
    {
        if (string.IsNullOrWhiteSpace(requestUri))
        {
            return "/unknown";
        }

        string trimmed = requestUri.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? absUri))
        {
            return string.IsNullOrWhiteSpace(absUri.AbsolutePath) ? "/" : absUri.AbsolutePath;
        }

        return NormalizeRequestPath(trimmed);
    }

    private static string BuildObservationDiagnostics(MiddlewareLifecycleObservation obs)
    {
        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(obs.DownstreamExceptionType))
        {
            parts.Add(obs.DownstreamExceptionType);
        }

        if (!string.IsNullOrWhiteSpace(obs.DownstreamExceptionMessage))
        {
            parts.Add(obs.DownstreamExceptionMessage);
        }

        if (!string.IsNullOrWhiteSpace(obs.TopAppFrame))
        {
            parts.Add(obs.TopAppFrame);
        }

        return string.Join(": ", parts);
    }

    private static string BuildReconciledExceptionSummary(
        int statusCode,
        string? shortExceptionType,
        string? exceptionMessage,
        string? normalizedErrorCode)
    {
        if (!string.IsNullOrWhiteSpace(shortExceptionType))
        {
            string cleanMsg = SanitizeSingleLine(exceptionMessage, 140);
            return string.IsNullOrWhiteSpace(cleanMsg)
                ? shortExceptionType
                : $"{shortExceptionType}: {cleanMsg}";
        }

        if (!string.IsNullOrWhiteSpace(normalizedErrorCode))
        {
            return $"HTTP {statusCode}, ErrorCode={normalizedErrorCode}";
        }

        return $"HTTP {statusCode}";
    }

    private static string SanitizeSingleLine(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string normalized = value.ReplaceLineEndings(" ").Trim();
        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength] + "...";
    }

    private static bool ContainsReconciledStackTrace(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        foreach (string marker in ReconciledStackTraceMarkers)
        {
            if (body.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record NormalizedMeshCall(
        string SourceService,
        string TargetService,
        string Method,
        string RequestUri,
        int StatusCode,
        string? GrpcStatus,
        DateTimeOffset TimestampUtc,
        string? CorrelationId,
        bool IsVirtualized,
        string? ExceptionSummary);

    private sealed record Unreported5xxCandidate(
        MiddlewareLifecycleObservation Observation,
        MApiSecurityEndpointNode? MatchedEndpoint,
        string EndpointId,
        string? ShortExceptionType,
        string? NormalizedErrorCode,
        string GroupErrorKey,
        bool LeaksStackTrace,
        NormalizedMeshCall? CorrelatedLiveGrpcError);

    internal static void ConsolidateFindings(List<MSecurityFinding> allFindings)
    {
        if (allFindings.Count <= 1)
        {
            return;
        }

        // 1. Merge static + runtime MSEC202 findings targeting the same EndpointId so forensic evidence
        // is preserved without emitting redundant duplicate rows for the same endpoint.
        HashSet<MSecurityFinding> findingsToRemove = new(ReferenceEqualityComparer.Instance);

        IEnumerable<IGrouping<string, MSecurityFinding>> msec202ByEndpoint = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && string.Equals(f.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(f.EndpointId))
            .GroupBy(static f => f.EndpointId, StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<string, MSecurityFinding> endpointGroup in msec202ByEndpoint)
        {
            List<MSecurityFinding> staticMsec202 = [];
            List<MSecurityFinding> runtimeMsec202 = [];

            foreach (MSecurityFinding finding in endpointGroup)
            {
                if (finding.IsRuntimeFinding)
                {
                    runtimeMsec202.Add(finding);
                }
                else
                {
                    staticMsec202.Add(finding);
                }
            }

            if (staticMsec202.Count == 0 || runtimeMsec202.Count == 0)
            {
                continue;
            }

            MSecurityFinding primaryRuntime = runtimeMsec202
                .OrderByDescending(static f => f.Severity)
                .First();

            foreach (MSecurityFinding staticFinding in staticMsec202)
            {
                string staticDetail = string.IsNullOrWhiteSpace(staticFinding.Evidence)
                    ? staticFinding.Message
                    : staticFinding.Evidence;
                string staticSnippet = $"StaticAuditEvidence={staticFinding.CweId}: {staticDetail}";

                primaryRuntime.Evidence = string.IsNullOrWhiteSpace(primaryRuntime.Evidence)
                    ? staticSnippet
                    : $"{primaryRuntime.Evidence}; {staticSnippet}";

                if (staticFinding.Severity > primaryRuntime.Severity)
                {
                    primaryRuntime.Severity = staticFinding.Severity;
                }

                findingsToRemove.Add(staticFinding);
            }
        }

        // 1b. Merge static + runtime MSEC111 CWE-476 findings on the same EndpointId so there are no duplicate rows.
        IEnumerable<IGrouping<string, MSecurityFinding>> msec111Cwe476ByEndpoint = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && string.Equals(f.RuleId, MSecurityRuleIds.MSEC111, StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.CweId, "CWE-476", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(f.EndpointId))
            .GroupBy(static f => f.EndpointId, StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<string, MSecurityFinding> endpointGroup in msec111Cwe476ByEndpoint)
        {
            List<MSecurityFinding> staticItems = [];
            List<MSecurityFinding> runtimeItems = [];

            foreach (MSecurityFinding finding in endpointGroup)
            {
                if (finding.IsRuntimeFinding)
                {
                    runtimeItems.Add(finding);
                }
                else
                {
                    staticItems.Add(finding);
                }
            }

            if (staticItems.Count == 0 || runtimeItems.Count == 0)
            {
                continue;
            }

            MSecurityFinding primaryRuntime = runtimeItems[0];
            foreach (MSecurityFinding staticFinding in staticItems)
            {
                string staticDetail = string.IsNullOrWhiteSpace(staticFinding.Evidence)
                    ? staticFinding.Message
                    : staticFinding.Evidence;
                string staticSnippet = $"StaticAuditEvidence=CWE-476: {staticDetail}";

                primaryRuntime.Evidence = string.IsNullOrWhiteSpace(primaryRuntime.Evidence)
                    ? staticSnippet
                    : $"{primaryRuntime.Evidence}; {staticSnippet}";

                findingsToRemove.Add(staticFinding);
            }
        }

        // 1c. Merge static MSEC003 DTO-vs-DB MaxLength validation drift + runtime MSEC003 AboveDbColumnMaxLength
        // findings targeting the same (EndpointId, Field) into the runtime finding while preserving distinct fields.
        IEnumerable<IGrouping<string, MSecurityFinding>> msec003ByEndpoint = allFindings
            .Where(f => !f.IsSuppressedByBaseline
                && !findingsToRemove.Contains(f)
                && string.Equals(f.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(f.EndpointId))
            .GroupBy(static f => f.EndpointId.Trim(), StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<string, MSecurityFinding> endpointGroup in msec003ByEndpoint)
        {
            List<(MSecurityFinding Finding, string Field)> staticDriftItems = [];
            List<(MSecurityFinding Finding, string Field)> runtimeAboveMaxItems = [];

            foreach (MSecurityFinding finding in endpointGroup)
            {
                string evidence = finding.Evidence ?? string.Empty;
                if (!finding.IsRuntimeFinding
                    && evidence.Contains("DtoMaxLength=", StringComparison.OrdinalIgnoreCase)
                    && evidence.Contains("DbMaxLength=", StringComparison.OrdinalIgnoreCase))
                {
                    string? field = ExtractNormalizedDriftFieldName(finding);
                    if (!string.IsNullOrWhiteSpace(field))
                    {
                        staticDriftItems.Add((finding, field));
                    }
                }
                else if (finding.IsRuntimeFinding
                    && string.Equals(
                        ExtractEvidenceValue(evidence, "Mutation="),
                        "AboveDbColumnMaxLength",
                        StringComparison.OrdinalIgnoreCase))
                {
                    string? field = ExtractNormalizedDriftFieldName(finding);
                    if (!string.IsNullOrWhiteSpace(field))
                    {
                        runtimeAboveMaxItems.Add((finding, field));
                    }
                }
            }

            if (staticDriftItems.Count == 0 || runtimeAboveMaxItems.Count == 0)
            {
                continue;
            }

            foreach ((MSecurityFinding staticFinding, string staticField) in staticDriftItems)
            {
                MSecurityFinding? matchedRuntime = runtimeAboveMaxItems
                    .Where(rt => MatchesDriftFieldName(staticField, rt.Field))
                    .OrderByDescending(static rt => rt.Finding.Severity)
                    .Select(static rt => rt.Finding)
                    .FirstOrDefault();

                if (matchedRuntime is null)
                {
                    continue;
                }

                if (staticFinding.Severity > matchedRuntime.Severity)
                {
                    matchedRuntime.Severity = staticFinding.Severity;
                }

                string dtoMax = ExtractEvidenceValue(staticFinding.Evidence, "DtoMaxLength=") ?? "unknown";
                string dbCol = ExtractEvidenceValue(staticFinding.Evidence, "DbColumn=") ?? staticField;
                string dbMax = ExtractEvidenceValue(staticFinding.Evidence, "DbMaxLength=") ?? "unknown";

                string driftMessageSuffix =
                    $"[Confirmed static DTO/DB drift: DtoMaxLength={dtoMax}, DbColumn={dbCol}, DbMaxLength={dbMax}]";
                if (string.IsNullOrWhiteSpace(matchedRuntime.Message))
                {
                    matchedRuntime.Message = driftMessageSuffix;
                }
                else if (!matchedRuntime.Message.Contains("Confirmed static DTO/DB drift:", StringComparison.OrdinalIgnoreCase))
                {
                    matchedRuntime.Message = $"{matchedRuntime.Message} {driftMessageSuffix}";
                }

                string driftEvidenceSnippet =
                    $"StaticDriftEvidence=DtoMaxLength={dtoMax}; DbColumn={dbCol}; DbMaxLength={dbMax}; RuntimeConfirmed=True";
                if (string.IsNullOrWhiteSpace(matchedRuntime.Evidence))
                {
                    matchedRuntime.Evidence = driftEvidenceSnippet;
                }
                else if (!matchedRuntime.Evidence.Contains("StaticDriftEvidence=", StringComparison.OrdinalIgnoreCase))
                {
                    matchedRuntime.Evidence = $"{matchedRuntime.Evidence}; {driftEvidenceSnippet}";
                }

                findingsToRemove.Add(staticFinding);
            }
        }

        // 1d. Merge runtime MSEC003 JSON TypeMismatch* NullReferenceException findings into MSEC111
        // UnboundNullBodyCrash on the same EndpointId (same root cause: JSON deserialization failure leaves
        // [FromBody] null). Keep OmittedRequiredField, NullRequiredField, IntMaxPagination, and non-NRE
        // crashes as separate findings.
        Dictionary<string, MSecurityFinding> unboundNullBodyByEndpoint = new(StringComparer.OrdinalIgnoreCase);
        foreach (MSecurityFinding finding in allFindings)
        {
            if (finding.IsSuppressedByBaseline
                || findingsToRemove.Contains(finding)
                || !string.Equals(finding.RuleId, MSecurityRuleIds.MSEC111, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(finding.EndpointId)
                || !(finding.Evidence?.Contains("ProbeKind=UnboundNullBodyCrash", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            string endpointKey = finding.EndpointId.Trim();
            if (!unboundNullBodyByEndpoint.TryGetValue(endpointKey, out MSecurityFinding? existing)
                || (!existing.IsRuntimeFinding && finding.IsRuntimeFinding)
                || (existing.IsRuntimeFinding == finding.IsRuntimeFinding && finding.Severity > existing.Severity))
            {
                unboundNullBodyByEndpoint[endpointKey] = finding;
            }
        }

        if (unboundNullBodyByEndpoint.Count > 0)
        {
            foreach (MSecurityFinding finding in allFindings)
            {
                if (finding.IsSuppressedByBaseline
                    || findingsToRemove.Contains(finding)
                    || !finding.IsRuntimeFinding
                    || !string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(finding.EndpointId))
                {
                    continue;
                }

                string endpointKey = finding.EndpointId.Trim();
                if (!unboundNullBodyByEndpoint.TryGetValue(endpointKey, out MSecurityFinding? msec111Target))
                {
                    continue;
                }

                string? mutation = ExtractEvidenceValue(finding.Evidence, "Mutation=");
                if (string.IsNullOrWhiteSpace(mutation)
                    || !mutation.StartsWith("TypeMismatch", StringComparison.OrdinalIgnoreCase)
                    || mutation.StartsWith("TypeMismatchQuery", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? rawServerEx = ExtractEvidenceValue(finding.Evidence, "ServerException=");
                string? shortException = ExtractShortExceptionName(rawServerEx);
                if (!string.Equals(shortException, "NullReferenceException", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string field = ExtractEvidenceValue(finding.Evidence, "Field=")
                    ?? (!string.IsNullOrWhiteSpace(finding.LocationMember) ? finding.LocationMember.Trim() : "unknown");
                string traceId = ExtractEvidenceValue(finding.Evidence, "TraceId=") ?? "none";

                string triggerSnippet =
                    $"DeduplicatedBoundaryTrigger=MSEC003(Field={field}, Mutation={mutation}, TraceId={traceId})";
                msec111Target.Evidence = string.IsNullOrWhiteSpace(msec111Target.Evidence)
                    ? triggerSnippet
                    : $"{msec111Target.Evidence}; {triggerSnippet}";

                findingsToRemove.Add(finding);
            }
        }

        if (findingsToRemove.Count > 0)
        {
            allFindings.RemoveAll(f => findingsToRemove.Contains(f));
        }

        // 2. Aggregate repeated Info-severity DownstreamHttpBlockedInSandbox findings per RuleId
        // when more than 1 such finding exists (single-endpoint findings stay intact).
        List<IGrouping<string, MSecurityFinding>> sandboxGroups = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && f.Severity == MSecuritySeverity.Info
                && (f.Evidence?.Contains("Cause=DownstreamHttpBlockedInSandbox", StringComparison.OrdinalIgnoreCase) ?? false))
            .GroupBy(static f => f.RuleId, StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Count() > 1)
            .ToList();

        foreach (IGrouping<string, MSecurityFinding> group in sandboxGroups)
        {
            List<MSecurityFinding> groupItems = [.. group];
            HashSet<MSecurityFinding> groupSet = new(groupItems, ReferenceEqualityComparer.Instance);
            int insertIndex = allFindings.FindIndex(f => groupSet.Contains(f));

            List<string> distinctEndpoints = groupItems
                .Select(static f => f.EndpointId)
                .Where(static ep => !string.IsNullOrWhiteSpace(ep))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static ep => ep, StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<string> shownEndpoints = distinctEndpoints.Take(30).ToList();
            string showingClause = shownEndpoints.Count < distinctEndpoints.Count
                ? $", showing {shownEndpoints.Count}/{distinctEndpoints.Count}"
                : string.Empty;
            MSecurityFinding template = groupItems[0];

            MSecurityFinding summaryFinding = new()
            {
                RuleId = template.RuleId,
                Severity = MSecuritySeverity.Info,
                OwaspApiCategory = string.IsNullOrWhiteSpace(template.OwaspApiCategory) ? "API8:2023" : template.OwaspApiCategory,
                OwaspTop10Category = string.IsNullOrWhiteSpace(template.OwaspTop10Category) ? "A10:2025" : template.OwaspTop10Category,
                CweId = "CWE-755",
                EndpointId = $"SANDBOX ({distinctEndpoints.Count} endpoints)",
                LocationType = template.LocationType,
                LocationMember = "DownstreamHttpBlockedInSandboxSummary",
                Message = $"{distinctEndpoints.Count} unique endpoint(s) ({groupItems.Count} probe finding(s){showingClause}) propagated sandbox-blocked downstream HTTP failures as HTTP 500 instead of 502/503 (endpoints: {string.Join(", ", shownEndpoints)}).",
                Evidence = $"Cause=DownstreamHttpBlockedInSandbox; AffectedEndpointCount={distinctEndpoints.Count}; TotalSandboxFindings={groupItems.Count}; Endpoints=[{string.Join(", ", shownEndpoints)}]",
                IsRuntimeFinding = template.IsRuntimeFinding
            };

            allFindings.RemoveAll(f => groupSet.Contains(f));
            if (insertIndex >= 0 && insertIndex <= allFindings.Count)
            {
                allFindings.Insert(insertIndex, summaryFinding);
            }
            else
            {
                allFindings.Add(summaryFinding);
            }
        }

        // 3. Collapse multiple Info-severity DownstreamUnavailable (HTTP 503 / INFRA_*) findings into 1 concise Info summary.
        List<MSecurityFinding> downstreamUnavailableItems = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && f.Severity == MSecuritySeverity.Info
                && (f.Evidence?.Contains("Cause=DownstreamUnavailable", StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        if (downstreamUnavailableItems.Count > 1)
        {
            HashSet<MSecurityFinding> groupSet = new(downstreamUnavailableItems, ReferenceEqualityComparer.Instance);
            int insertIndex = allFindings.FindIndex(f => groupSet.Contains(f));

            List<string> distinctEndpoints = downstreamUnavailableItems
                .Select(static f => f.EndpointId)
                .Where(static ep => !string.IsNullOrWhiteSpace(ep))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static ep => ep, StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<string> shownEndpoints = distinctEndpoints.Take(30).ToList();
            List<string> rules = downstreamUnavailableItems
                .Select(static f => f.RuleId)
                .Where(static r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();
            MSecurityFinding template = downstreamUnavailableItems[0];

            MSecurityFinding summaryFinding = new()
            {
                RuleId = template.RuleId,
                Severity = MSecuritySeverity.Info,
                OwaspApiCategory = string.IsNullOrWhiteSpace(template.OwaspApiCategory) ? "API8:2023" : template.OwaspApiCategory,
                OwaspTop10Category = string.IsNullOrWhiteSpace(template.OwaspTop10Category) ? "A10:2025" : template.OwaspTop10Category,
                CweId = "CWE-755",
                EndpointId = $"DOWNSTREAM ({distinctEndpoints.Count} endpoints)",
                LocationType = template.LocationType,
                LocationMember = "DownstreamUnavailableSummary",
                Message = $"{distinctEndpoints.Count} unique endpoint(s) ({downstreamUnavailableItems.Count} probe hit(s)) gracefully returned HTTP 503 / downstream-unavailable status during testing (endpoints: {string.Join(", ", shownEndpoints)}).",
                Evidence = $"Cause=DownstreamUnavailable; AffectedEndpointCount={distinctEndpoints.Count}; TotalHits={downstreamUnavailableItems.Count}; Rules={string.Join(",", rules)}; Endpoints=[{string.Join(", ", shownEndpoints)}]",
                IsRuntimeFinding = template.IsRuntimeFinding
            };

            allFindings.RemoveAll(f => groupSet.Contains(f));
            if (insertIndex >= 0 && insertIndex <= allFindings.Count)
            {
                allFindings.Insert(insertIndex, summaryFinding);
            }
            else
            {
                allFindings.Add(summaryFinding);
            }
        }

        // 4. Deduplicate identical Info-severity SchemaProvisioningGap findings across MSEC303 + MSEC307
        // on the same (EndpointId, MissingObject) into a single Info finding preserving ALL TraceIds in Evidence.
        List<IGrouping<(string EndpointId, string MissingObject), MSecurityFinding>> schemaGapGroups = allFindings
            .Where(static f => !f.IsSuppressedByBaseline
                && f.Severity == MSecuritySeverity.Info
                && (f.Evidence?.Contains("Cause=SchemaProvisioningGap", StringComparison.OrdinalIgnoreCase) ?? false))
            .GroupBy(static f => (
                EndpointId: (f.EndpointId ?? string.Empty).Trim().ToUpperInvariant(),
                MissingObject: (ExtractEvidenceValue(f.Evidence, "MissingObject=") ?? "unknown").Trim().ToUpperInvariant()))
            .Where(static g => g.Count() > 1)
            .ToList();

        foreach (IGrouping<(string EndpointId, string MissingObject), MSecurityFinding> group in schemaGapGroups)
        {
            List<MSecurityFinding> groupItems = [.. group];
            MSecurityFinding primary = groupItems[0];
            HashSet<MSecurityFinding> duplicates = new(groupItems.Skip(1), ReferenceEqualityComparer.Instance);

            List<string> traceIds = [];
            List<string> probeIds = [];
            List<string> rules = [];
            foreach (MSecurityFinding item in groupItems)
            {
                if (!string.IsNullOrWhiteSpace(item.RuleId) && !rules.Contains(item.RuleId, StringComparer.OrdinalIgnoreCase))
                {
                    rules.Add(item.RuleId);
                }

                string? traceId = ExtractEvidenceValue(item.Evidence, "TraceId=");
                if (!string.IsNullOrWhiteSpace(traceId) && !traceIds.Contains(traceId, StringComparer.OrdinalIgnoreCase))
                {
                    traceIds.Add(traceId);
                }

                string? probeId = ExtractEvidenceValue(item.Evidence, "ProbeId=");
                if (!string.IsNullOrWhiteSpace(probeId) && !probeIds.Contains(probeId, StringComparer.OrdinalIgnoreCase))
                {
                    probeIds.Add(probeId);
                }
            }

            List<string> extraParts = [];
            if (rules.Count > 1)
            {
                extraParts.Add($"DeduplicatedRules={string.Join(",", rules)}");
            }

            if (traceIds.Count > 0)
            {
                extraParts.Add($"TraceIds={string.Join(",", traceIds)}");
            }

            if (probeIds.Count > 1)
            {
                extraParts.Add($"ProbeIds={string.Join(",", probeIds)}");
            }

            if (extraParts.Count > 0)
            {
                string extra = string.Join("; ", extraParts);
                primary.Evidence = string.IsNullOrWhiteSpace(primary.Evidence)
                    ? extra
                    : $"{primary.Evidence}; {extra}";
            }

            allFindings.RemoveAll(f => duplicates.Contains(f));
        }

        // 5. Cross-rule runtime crash deduplication across MSEC003 and MSEC307 (including multiple MSEC307
        // modules such as BranchGuidedFuzzSimulationModule + CoverageGuidedFuzzEngine) targeting the same
        // EndpointId and same crash root cause, preserving all forensic evidence and keeping distinct bugs separate.
        DeduplicateCrossRuleRuntimeCrashes(allFindings);
    }

    private static void DeduplicateCrossRuleRuntimeCrashes(List<MSecurityFinding> allFindings)
    {
        List<MSecurityFinding> eligible = allFindings
            .Where(IsEligibleRuntimeApplicationCrash)
            .ToList();

        if (eligible.Count <= 1)
        {
            return;
        }

        HashSet<MSecurityFinding> duplicatesToRemove = new(ReferenceEqualityComparer.Instance);

        foreach (IGrouping<string, MSecurityFinding> endpointGroup in eligible.GroupBy(
            static f => (f.EndpointId ?? string.Empty).Trim(),
            StringComparer.OrdinalIgnoreCase))
        {
            List<CrashFingerprint> fingerprints = endpointGroup
                .Select(ExtractCrashFingerprint)
                .ToList();

            if (fingerprints.Count <= 1)
            {
                continue;
            }

            List<List<CrashFingerprint>> clusters = [];
            foreach (CrashFingerprint candidate in fingerprints)
            {
                List<CrashFingerprint>? matchedCluster = null;
                foreach (List<CrashFingerprint> cluster in clusters)
                {
                    bool contradictsAny = cluster.Any(existing => ContradictsCrashRootCause(existing, candidate));
                    if (contradictsAny)
                    {
                        continue;
                    }

                    if (cluster.Any(existing => MatchesCrashRootCause(existing, candidate)))
                    {
                        matchedCluster = cluster;
                        break;
                    }
                }

                if (matchedCluster is not null)
                {
                    matchedCluster.Add(candidate);
                }
                else
                {
                    clusters.Add([candidate]);
                }
            }

            foreach (List<CrashFingerprint> cluster in clusters)
            {
                if (cluster.Count <= 1)
                {
                    continue;
                }

                CrashFingerprint winnerFp = cluster
                    .OrderByDescending(ComputeCanonicalWinnerScore)
                    .First();
                MSecurityFinding winner = winnerFp.Finding;

                List<CrashFingerprint> mergedOthers = cluster
                    .Where(fp => !ReferenceEquals(fp.Finding, winner))
                    .ToList();

                MergeForensicEvidenceIntoWinner(winner, winnerFp, mergedOthers);
                foreach (CrashFingerprint other in mergedOthers)
                {
                    duplicatesToRemove.Add(other.Finding);
                }
            }
        }

        if (duplicatesToRemove.Count > 0)
        {
            allFindings.RemoveAll(f => duplicatesToRemove.Contains(f));
        }
    }

    private static bool IsEligibleRuntimeApplicationCrash(MSecurityFinding finding)
    {
        if (finding.IsSuppressedByBaseline
            || !finding.IsRuntimeFinding
            || string.IsNullOrWhiteSpace(finding.EndpointId))
        {
            return false;
        }

        bool isCrashRule = string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC307, StringComparison.OrdinalIgnoreCase);
        if (!isCrashRule)
        {
            return false;
        }

        // Never merge latency anomaly (CWE-400) findings with crash findings.
        if (string.Equals(finding.CweId, "CWE-400", StringComparison.OrdinalIgnoreCase)
            || (finding.Evidence?.Contains("ElapsedMs=", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return false;
        }

        string? cause = ExtractEvidenceValue(finding.Evidence, "Cause=");
        if (!string.IsNullOrWhiteSpace(cause)
            && !string.Equals(cause, "ApplicationUnhandledError", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static CrashFingerprint ExtractCrashFingerprint(MSecurityFinding finding)
    {
        string evidence = finding.Evidence ?? string.Empty;
        string? rawServerEx = ExtractEvidenceValue(evidence, "ServerException=")
            ?? ExtractEvidenceValue(evidence, "Exception=");
        string? exceptionType = ExtractShortExceptionName(rawServerEx);

        if (string.IsNullOrWhiteSpace(exceptionType))
        {
            string? failure = ExtractEvidenceValue(evidence, "Failure=");
            if (!string.IsNullOrWhiteSpace(failure))
            {
                Match m = UnhandledFailureExceptionRegex.Match(failure);
                if (m.Success)
                {
                    exceptionType = ExtractShortExceptionName(m.Groups["ex"].Value);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(exceptionType) && !string.IsNullOrWhiteSpace(finding.Message))
        {
            Match m = UnhandledFailureExceptionRegex.Match(finding.Message);
            if (m.Success)
            {
                exceptionType = ExtractShortExceptionName(m.Groups["ex"].Value);
            }
        }

        string? topAppFrame = ExtractEvidenceValue(evidence, "TopAppFrame=");
        string? traceId = ExtractEvidenceValue(evidence, "TraceId=");
        string? errorCode = ExtractNormalizedErrorCode(evidence);
        string? primaryTriggerField = ExtractEvidenceValue(evidence, "PrimaryTriggerField=");
        string? field = ExtractEvidenceValue(evidence, "Field=");
        string? causalAttribution = ExtractEvidenceValue(evidence, "CausalAttribution=");
        bool leaksStackTrace = string.Equals(
            ExtractEvidenceValue(evidence, "LeakedStackTrace="),
            "True",
            StringComparison.OrdinalIgnoreCase);

        string producerKey = DetermineCrashProducerKey(finding, evidence);

        return new CrashFingerprint(
            Finding: finding,
            ExceptionType: exceptionType,
            RawServerException: rawServerEx,
            TopAppFrame: topAppFrame,
            TraceId: traceId,
            ErrorCode: errorCode,
            PrimaryTriggerField: primaryTriggerField,
            Field: field,
            CausalAttribution: causalAttribution,
            LeaksStackTrace: leaksStackTrace,
            ProducerKey: producerKey);
    }

    private static bool ContradictsCrashRootCause(CrashFingerprint a, CrashFingerprint b)
    {
        // Distinct exception types on the same endpoint represent genuinely distinct bugs.
        if (!string.IsNullOrWhiteSpace(a.ExceptionType)
            && !string.IsNullOrWhiteSpace(b.ExceptionType)
            && !string.Equals(a.ExceptionType, b.ExceptionType, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Distinct TopAppFrame locations represent genuinely distinct crash sites.
        if (!string.IsNullOrWhiteSpace(a.TopAppFrame)
            && !string.IsNullOrWhiteSpace(b.TopAppFrame)
            && !string.Equals(a.TopAppFrame, b.TopAppFrame, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Distinct JSON ErrorCodes without a shared ExceptionType or TopAppFrame represent distinct failures.
        bool sharesExOrFrame =
            (!string.IsNullOrWhiteSpace(a.ExceptionType)
                && string.Equals(a.ExceptionType, b.ExceptionType, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(a.TopAppFrame)
                && string.Equals(a.TopAppFrame, b.TopAppFrame, StringComparison.OrdinalIgnoreCase));

        if (!sharesExOrFrame
            && !string.IsNullOrWhiteSpace(a.ErrorCode)
            && !string.IsNullOrWhiteSpace(b.ErrorCode)
            && !string.Equals(a.ErrorCode, b.ErrorCode, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Two MSEC003 findings from ValidationCoverageRunner on distinct target fields (or distinct boundary
        // mutations such as NullRequiredField vs OmittedRequiredField) represent distinct validation defects
        // and must not be collapsed together even if they throw the same exception type (for example
        // DbUpdateException on two separate columns or NullReferenceException on two required fields).
        if (string.Equals(a.Finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.Finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase))
        {
            string? fieldA = !string.IsNullOrWhiteSpace(a.Field) ? a.Field : a.Finding.LocationMember;
            string? fieldB = !string.IsNullOrWhiteSpace(b.Field) ? b.Field : b.Finding.LocationMember;
            if (!string.IsNullOrWhiteSpace(fieldA)
                && !string.IsNullOrWhiteSpace(fieldB)
                && !string.Equals(fieldA, fieldB, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string? mutationA = ExtractEvidenceValue(a.Finding.Evidence, "Mutation=");
            string? mutationB = ExtractEvidenceValue(b.Finding.Evidence, "Mutation=");
            if (!string.IsNullOrWhiteSpace(mutationA)
                && !string.IsNullOrWhiteSpace(mutationB)
                && !string.Equals(mutationA, mutationB, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesCrashRootCause(CrashFingerprint a, CrashFingerprint b)
    {
        // 1. Same normalized ExceptionType on the same EndpointId.
        if (!string.IsNullOrWhiteSpace(a.ExceptionType)
            && string.Equals(a.ExceptionType, b.ExceptionType, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 2. Same TopAppFrame on the same EndpointId.
        if (!string.IsNullOrWhiteSpace(a.TopAppFrame)
            && string.Equals(a.TopAppFrame, b.TopAppFrame, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 3. ExceptionType stem matches ErrorCode (e.g. ServerException=FormatException <-> ErrorCode=DEV:Format).
        if (ExceptionMatchesErrorCode(a.ExceptionType, b.ErrorCode)
            || ExceptionMatchesErrorCode(b.ExceptionType, a.ErrorCode))
        {
            return true;
        }

        // 4. Same ErrorCode on the same EndpointId.
        if (!string.IsNullOrWhiteSpace(a.ErrorCode)
            && string.Equals(a.ErrorCode, b.ErrorCode, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 5. Cross-rule or cross-module runtime crashes on the same EndpointId with no contradicting
        // ExceptionType, TopAppFrame, or ErrorCode (e.g. one side lacks ServerException metadata).
        if (!string.Equals(a.ProducerKey, b.ProducerKey, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(a.ExceptionType) || string.IsNullOrWhiteSpace(b.ExceptionType)))
        {
            return true;
        }

        return false;
    }

    private static bool ExceptionMatchesErrorCode(string? exceptionType, string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(exceptionType) || string.IsNullOrWhiteSpace(errorCode))
        {
            return false;
        }

        string stem = exceptionType.EndsWith("Exception", StringComparison.OrdinalIgnoreCase)
            ? exceptionType[..^"Exception".Length]
            : exceptionType;

        if (stem.Length < 4)
        {
            return false;
        }

        string[] tokens = errorCode.Split(
            [':', '.', '_', '-', '/', ' '],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string token in tokens)
        {
            if (string.Equals(token, stem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, exceptionType, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int ComputeCanonicalWinnerScore(CrashFingerprint fp)
    {
        int score = 0;

        // S4: An endpoint proven to fail on valid baseline (BaselineAlwaysFails=True) must always win
        // over a misleading branch-seeded finding blaming an arbitrary input token.
        if (fp.Finding.Evidence?.Contains("BaselineAlwaysFails=True", StringComparison.OrdinalIgnoreCase) == true)
        {
            score += 150;
        }

        bool hasVerifiedSingleField = !string.IsNullOrWhiteSpace(fp.PrimaryTriggerField)
            || string.Equals(fp.CausalAttribution, "VerifiedByBaselineAblation", StringComparison.OrdinalIgnoreCase);
        if (hasVerifiedSingleField)
        {
            score += 100;
        }

        bool isSingleConcreteField = !string.IsNullOrWhiteSpace(fp.Field)
            && !string.Equals(fp.Field, "BaselinePayload", StringComparison.OrdinalIgnoreCase)
            && !fp.Field.Contains('+', StringComparison.Ordinal);
        if (isSingleConcreteField)
        {
            score += 30;
        }

        if (string.Equals(fp.Finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
            && isSingleConcreteField)
        {
            score += 25;
        }

        if (!string.IsNullOrWhiteSpace(fp.TopAppFrame))
        {
            score += 15;
        }

        if (!string.IsNullOrWhiteSpace(fp.RawServerException))
        {
            score += 10;
        }

        if (!string.IsNullOrWhiteSpace(fp.TraceId))
        {
            score += 5;
        }

        if (fp.LeaksStackTrace)
        {
            score += 4;
        }

        score += (int)fp.Finding.Severity;
        return score;
    }

    private static void MergeForensicEvidenceIntoWinner(
        MSecurityFinding winner,
        CrashFingerprint winnerFp,
        List<CrashFingerprint> mergedOthers)
    {
        List<string> appendedParts = [];

        foreach (CrashFingerprint other in mergedOthers)
        {
            if (other.Finding.Severity > winner.Severity)
            {
                winner.Severity = other.Finding.Severity;
            }

            if (other.LeaksStackTrace && !winnerFp.LeaksStackTrace)
            {
                winner.CweId = "CWE-209";
                if (!(winner.Evidence?.Contains("LeakedStackTrace=True", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    appendedParts.Add("LeakedStackTrace=True");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(winnerFp.RawServerException))
        {
            string? bestEx = mergedOthers
                .Select(static o => o.RawServerException)
                .FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s));
            if (!string.IsNullOrWhiteSpace(bestEx))
            {
                appendedParts.Add($"ServerException={bestEx}");
            }
        }

        if (string.IsNullOrWhiteSpace(winnerFp.TopAppFrame))
        {
            string? bestFrame = mergedOthers
                .Select(static o => o.TopAppFrame)
                .FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s));
            if (!string.IsNullOrWhiteSpace(bestFrame))
            {
                appendedParts.Add($"TopAppFrame={bestFrame}");
            }
        }

        if (string.IsNullOrWhiteSpace(winnerFp.TraceId))
        {
            string? bestTrace = mergedOthers
                .Select(static o => o.TraceId)
                .FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s));
            if (!string.IsNullOrWhiteSpace(bestTrace))
            {
                appendedParts.Add($"TraceId={bestTrace}");
            }
        }

        if (string.IsNullOrWhiteSpace(winnerFp.CausalAttribution))
        {
            CrashFingerprint? verifiedOther = mergedOthers.FirstOrDefault(static o =>
                string.Equals(o.CausalAttribution, "VerifiedByBaselineAblation", StringComparison.OrdinalIgnoreCase));
            if (verifiedOther is not null)
            {
                appendedParts.Add($"CausalAttribution={verifiedOther.CausalAttribution}");
                if (string.IsNullOrWhiteSpace(winnerFp.Field)
                    && !string.IsNullOrWhiteSpace(verifiedOther.Field))
                {
                    appendedParts.Add($"Field={verifiedOther.Field}");
                }
            }
        }

        List<string> alsoTriggeredBy = mergedOthers
            .Select(static o => o.Finding.RuleId)
            .Where(static r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (alsoTriggeredBy.Count > 0)
        {
            appendedParts.Add($"AlsoTriggeredBy=[{string.Join(",", alsoTriggeredBy)}]");
        }

        if (appendedParts.Count > 0)
        {
            string mergedSegment = string.Join("; ", appendedParts);
            winner.Evidence = string.IsNullOrWhiteSpace(winner.Evidence)
                ? mergedSegment
                : $"{winner.Evidence}; {mergedSegment}";
        }
    }

    private static string DetermineCrashProducerKey(MSecurityFinding finding, string evidence)
    {
        if (string.Equals(finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase))
        {
            return "MSEC003:ValidationCoverageRunner";
        }

        if (evidence.Contains("SeedKind=", StringComparison.OrdinalIgnoreCase))
        {
            return "MSEC307:BranchGuidedFuzz";
        }

        if (evidence.Contains("HitBranches=", StringComparison.OrdinalIgnoreCase)
            || evidence.Contains("UniqueEdges=", StringComparison.OrdinalIgnoreCase))
        {
            return "MSEC307:CoverageGuidedFuzz";
        }

        if (evidence.Contains("ReconciledFrom=MiddlewareLifecycleProbe", StringComparison.OrdinalIgnoreCase))
        {
            return "MSEC307:MiddlewareReconciled";
        }

        if (evidence.Contains("ReconciledFrom=LiveMeshGrpcInternal", StringComparison.OrdinalIgnoreCase))
        {
            return "MSEC307:LiveMeshReconciled";
        }

        return $"{finding.RuleId}:{finding.LocationType}";
    }

    private static string? ExtractShortExceptionName(string? rawException)
    {
        if (string.IsNullOrWhiteSpace(rawException))
        {
            return null;
        }

        string trimmed = rawException.Trim();
        int sepIdx = trimmed.IndexOfAny([':', ' ', ';', '\r', '\n']);
        string token = (sepIdx >= 0 ? trimmed[..sepIdx] : trimmed).Trim();
        int dotIdx = token.LastIndexOf('.');
        string shortName = dotIdx >= 0 ? token[(dotIdx + 1)..] : token;
        return string.IsNullOrWhiteSpace(shortName) ? null : shortName;
    }

    private static string? ExtractNormalizedErrorCode(string evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return null;
        }

        Match match = JsonErrorCodeRegex.Match(evidence);
        if (match.Success)
        {
            string code = match.Groups["code"].Value.Trim();
            return string.IsNullOrWhiteSpace(code) ? null : code;
        }

        return null;
    }

    private sealed record CrashFingerprint(
        MSecurityFinding Finding,
        string? ExceptionType,
        string? RawServerException,
        string? TopAppFrame,
        string? TraceId,
        string? ErrorCode,
        string? PrimaryTriggerField,
        string? Field,
        string? CausalAttribution,
        bool LeaksStackTrace,
        string ProducerKey);

    private static string? ExtractNormalizedDriftFieldName(MSecurityFinding finding)
    {
        string? field = ExtractEvidenceValue(finding.Evidence, "Field=")
            ?? ExtractEvidenceValue(finding.Evidence, "DbColumn=");

        if (string.IsNullOrWhiteSpace(field) && !string.IsNullOrWhiteSpace(finding.Message))
        {
            Match onMatch = DriftQuotedFieldOnRegex.Match(finding.Message);
            if (onMatch.Success)
            {
                field = onMatch.Groups[1].Value;
            }
            else
            {
                Match anyMatch = DriftQuotedFieldAnyRegex.Match(finding.Message);
                if (anyMatch.Success)
                {
                    field = anyMatch.Groups[1].Value;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(field) && !string.IsNullOrWhiteSpace(finding.LocationMember))
        {
            field = finding.LocationMember;
        }

        return string.IsNullOrWhiteSpace(field) ? null : field.Trim();
    }

    private static bool MatchesDriftFieldName(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        bool aHasDot = a.Contains('.', StringComparison.Ordinal);
        bool bHasDot = b.Contains('.', StringComparison.Ordinal);
        if (aHasDot != bHasDot)
        {
            string leafA = aHasDot ? a[(a.LastIndexOf('.') + 1)..].Trim() : a;
            string leafB = bHasDot ? b[(b.LastIndexOf('.') + 1)..].Trim() : b;
            return !string.IsNullOrWhiteSpace(leafA)
                && string.Equals(leafA, leafB, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string? ExtractEvidenceValue(string? evidence, string keyPrefix)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return null;
        }

        int idx = evidence.IndexOf(keyPrefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        int start = idx + keyPrefix.Length;
        int end = start;
        while (end < evidence.Length && evidence[end] != ';' && evidence[end] != '\r' && evidence[end] != '\n')
        {
            end++;
        }

        string value = evidence[start..end].Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static List<SecurityBlockedOutboundCallRecord> CollectBlockedOutboundExternalCalls(
        ISecurityTestHostContext hostContext)
    {
        List<SecurityBlockedOutboundCallRecord> result = [];
        IReadOnlyList<SandboxOutboundHttpRequestRecord>? requests = RuntimeFailureClassifier.GetOutboundHttpRequests(hostContext);
        if (requests is null || requests.Count == 0)
        {
            return result;
        }

        foreach (SandboxOutboundHttpRequestRecord req in requests)
        {
            if (!req.WasBlocked)
            {
                continue;
            }

            string sanitizedUri;
            try
            {
                sanitizedUri = req.RequestUri.IsAbsoluteUri
                    ? req.RequestUri.GetLeftPart(UriPartial.Path)
                    : req.RequestUri.OriginalString;
            }
            catch (Exception ex)
            {
                NullLogger<SecurityAuditOrchestrator>.Instance.LogDebug(
                    ex,
                    "[SecurityAuditOrchestrator] Could not sanitize blocked outbound URI '{Original}': {Message}",
                    req.RequestUri.OriginalString,
                    ex.Message);
                sanitizedUri = req.RequestUri.OriginalString;
            }

            result.Add(new SecurityBlockedOutboundCallRecord(
                HttpMethod: req.HttpMethod,
                RequestUri: sanitizedUri,
                Reason: !string.IsNullOrWhiteSpace(req.BlockReason)
                    ? req.BlockReason
                    : "BlockedByHttpClientFactorySandbox",
                InterceptedAtUtc: req.InterceptedAtUtc,
                TraceId: req.TraceId,
                CorrelationId: req.CorrelationId));
        }

        return result;
    }

    private static List<SecurityOutboundEscapeRecord> CollectOutboundEscapedCalls(
        ISecurityTestHostContext hostContext)
    {
        List<SecurityOutboundEscapeRecord> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AppendFrom(IEnumerable<SecurityOutboundEscapeRecord>? source)
        {
            if (source is null)
            {
                return;
            }

            foreach (SecurityOutboundEscapeRecord rec in source)
            {
                string key = $"{rec.ObservedAtUtc.UtcTicks}|{rec.Transport}|{rec.Address}|{rec.Source}";
                if (seen.Add(key))
                {
                    result.Add(rec);
                }
            }
        }

        if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.OutboundEscapedCalls, out object? rawProp)
            && rawProp is IEnumerable<SecurityOutboundEscapeRecord> propList)
        {
            AppendFrom(propList);
        }

        SandboxOutboundHttpSpy? spy = hostContext.Services?.GetService<SandboxOutboundHttpSpy>();
        if (spy is not null)
        {
            AppendFrom(spy.EscapedCalls);
        }

        return result;
    }

    private static bool IsObservationForTimedOutEndpoint(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        MiddlewareLifecycleObservation obs)
    {
        SecurityEndpointTimeoutRegistry? registry = SecurityEndpointTimeoutGuard.TryGetRegistry(hostContext);
        if (registry is null || registry.TimedOutEndpointIds.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(obs.Method) && !string.IsNullOrWhiteSpace(obs.Path))
        {
            string directId = $"{obs.Method.Trim().ToUpperInvariant()} {NormalizeRequestPath(obs.Path)}";
            if (registry.IsTimedOut(directId))
            {
                return true;
            }
        }

        MApiSecurityEndpointNode? matched = TryMatchEndpoint(graph, obs.Method, obs.Path);
        return matched is not null && registry.IsTimedOut(matched.EndpointId);
    }

    private void RecordPhaseFailure(
        ISecurityTestHostContext hostContext,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        string phaseName,
        Exception ex)
    {
        string entry = $"PhaseFailed: {phaseName}: {ex.Message}";
        _logger.LogError(ex, "[SecurityAuditOrchestrator] {Entry}", entry);

        List<string> merged = [];
        if (hostContext.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? existing))
        {
            if (existing is IEnumerable<string> existingGaps)
            {
                foreach (string item in existingGaps)
                {
                    if (!string.IsNullOrWhiteSpace(item)
                        && !merged.Contains(item, StringComparer.OrdinalIgnoreCase))
                    {
                        merged.Add(item);
                    }
                }
            }
            else if (existing is string singleGap && !string.IsNullOrWhiteSpace(singleGap))
            {
                merged.Add(singleGap);
            }
        }

        if (!merged.Contains(entry, StringComparer.OrdinalIgnoreCase))
        {
            merged.Add(entry);
        }

        hostContext.Properties[EnvironmentHealthGapsPropertyKey] = merged;

        oracleVerifications.Add(new SecurityOracleVerificationRecord(
            RuleId: "MSEC000",
            Persona: "Orchestrator",
            EndpointId: $"Phase:{phaseName}",
            Outcome: "NotEvaluated",
            StatusCode: 0,
            Reason: "PhaseFailed",
            Details: entry));
    }

    private void ReconcileMsec001WithRuntimeAuthorizationEvidence(
        List<MSecurityFinding> findings,
        IReadOnlyList<SecurityOracleVerificationRecord> oracleVerifications,
        IReadOnlyList<SecurityFlowTranscript> flowTranscripts,
        MApiSecurityGraph graph)
    {
        HashSet<string> endpointsWith401Or403 = new(StringComparer.OrdinalIgnoreCase);
        foreach (SecurityOracleVerificationRecord rec in oracleVerifications)
        {
            if (rec.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden
                && !string.IsNullOrWhiteSpace(rec.EndpointId))
            {
                endpointsWith401Or403.Add(rec.EndpointId);
            }
        }

        foreach (SecurityFlowTranscript transcript in flowTranscripts)
        {
            foreach (SecurityFlowStepRecord step in transcript.OriginalSteps)
            {
                if (step.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
                {
                    MApiSecurityEndpointNode? matched = TryMatchEndpoint(graph, step.Method, step.RequestUri);
                    if (matched is not null && !string.IsNullOrWhiteSpace(matched.EndpointId))
                    {
                        endpointsWith401Or403.Add(matched.EndpointId);
                    }
                }
            }
        }

        if (endpointsWith401Or403.Count == 0)
        {
            return;
        }

        HashSet<string> provenPrivateLeakEndpoints = new(
            findings
                .Where(static f =>
                    !f.IsSuppressedByBaseline
                    && f.Severity >= MSecuritySeverity.High
                    && (string.Equals(f.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(f.RuleId, MSecurityRuleIds.MSEC102, StringComparison.OrdinalIgnoreCase)))
                .Select(static f => f.EndpointId),
            StringComparer.OrdinalIgnoreCase);

        foreach (MSecurityFinding finding in findings)
        {
            if (!string.Equals(finding.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase)
                || finding.IsSuppressedByBaseline
                || finding.Severity < MSecuritySeverity.High
                || string.IsNullOrWhiteSpace(finding.EndpointId))
            {
                continue;
            }

            if (endpointsWith401Or403.Contains(finding.EndpointId)
                && !provenPrivateLeakEndpoints.Contains(finding.EndpointId))
            {
                finding.Severity = MSecuritySeverity.Info;
                finding.IsBehavioralVerified = true;
                finding.DevViewExclusionReason = "RuntimeRefused";
                finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                    ? "Reconciled=RuntimePerRowAuthorizationObserved(401/403)"
                    : $"{finding.Evidence}; Reconciled=RuntimePerRowAuthorizationObserved(401/403)";
                _logger.LogInformation(
                    "[SecurityAuditOrchestrator] Downgraded MSEC001 on {EndpointId} to Info because runtime probes observed HTTP 401/403 per-row authorization.",
                    finding.EndpointId);
            }
        }
    }
}

/// <summary>
/// Dependency injection registration extensions for <c>Muonroi.SecurityTesting</c>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public static class SecurityTestingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the OSS API security anatomy scanner, static policy auditor, baseline store,
    /// boundary coverage runner, SARIF v2.1.0 exporter, HTML executive report writer,
    /// finding reproducer writer, and <see cref="SecurityAuditOrchestrator"/>.
    /// </summary>
    /// <param name="services">Target service collection.</param>
    /// <param name="configure">Optional callback to configure <see cref="MuonroiSecurityTestOptions"/>.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    public static IServiceCollection AddMuonroiSecurityTesting(
        this IServiceCollection services,
        Action<MuonroiSecurityTestOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        MuonroiSecurityTestOptions options = new();
        configure?.Invoke(options);

        services.TryAddSingleton(options);
        services.TryAddSingleton<IApiAnatomyScanner, ApiAnatomyScanner>();
        services.TryAddSingleton<StaticPolicyAuditor>();
        services.TryAddSingleton<SecurityBaselineStore>();
        services.TryAddSingleton<FluentValidationBoundaryExtractor>();
        services.TryAddSingleton<ValidationCoverageRunner>();
        services.TryAddSingleton<SarifReportWriter>();
        services.TryAddSingleton<HtmlExecutiveReportWriter>();
        services.TryAddSingleton<SecurityFindingReproducerWriter>();
        services.TryAddSingleton<SecurityAuditOrchestrator>();

        return services;
    }
}
