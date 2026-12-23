using System.Security.Cryptography;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Probes;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Runtime;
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

    private readonly IApiAnatomyScanner _scanner;
    private readonly StaticPolicyAuditor _staticAuditor;
    private readonly SecurityBaselineStore _baselineStore;
    private readonly ValidationCoverageRunner _validationRunner;
    private readonly SarifReportWriter _sarifWriter;
    private readonly HtmlExecutiveReportWriter _htmlWriter;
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

        MuonroiSecurityTestOptions effectiveOptions = options
            ?? hostContext.Services.GetService<MuonroiSecurityTestOptions>()
            ?? new MuonroiSecurityTestOptions();

        hostContext.Properties[AuditProfilePropertyKey] = effectiveOptions.Profile;
        if (effectiveOptions.AuthAdapter is not null)
        {
            hostContext.Properties[AuthAdapterPropertyKey] = effectiveOptions.AuthAdapter;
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
        List<MSecurityFinding> allFindings = [.. _staticAuditor.Audit(graph, effectiveOptions)];

        // 2a. Verify handler-level Math.Clamp/Math.Max pagination clamping in IL to eliminate static MSEC003 FPs
        VerifyStaticPaginationClamping(hostContext.Services, graph, allFindings);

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

        // 4. Run 1-at-a-time boundary mutation validation coverage runner
        int boundaryMutationsExecuted = 0;
        int unhandledServerErrors = 0;

        if (effectiveOptions.EnableBoundaryValidationRunner)
        {
            ValidationCoverageRunResult boundaryResult = await _validationRunner
                .RunAsync(hostContext, graph, effectiveOptions, cancellationToken)
                .ConfigureAwait(false);

            boundaryMutationsExecuted = boundaryResult.BoundaryMutationsExecuted;
            unhandledServerErrors = boundaryResult.UnhandledServerErrors;
            allFindings.AddRange(boundaryResult.Findings);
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
        List<SecurityOracleVerificationRecord> oracleVerifications = [];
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
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                enterpriseActive = true;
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
            }
        }

        // 6. Business-Logic Attack Scenarios (custom DSL scenarios, DI-registered scenarios, and built-in OSS packs)
        int ossScenarioProbes = await ExecuteBusinessLogicScenariosAsync(
                hostContext,
                graph,
                effectiveOptions,
                allFindings,
                cancellationToken)
            .ConfigureAwait(false);

        int businessLogicProbesExecuted = enterpriseBusinessLogicProbes + preEnterpriseConsumerProbes + ossScenarioProbes;

        // 7. Pluggable IAST Sink Probes (custom probes, DI-registered probes, and built-in OSS sink probes MSEC111-MSEC113)
        int ossIastProbes = await ExecuteIastProbesAsync(
                hostContext,
                graph,
                effectiveOptions,
                allFindings,
                cancellationToken)
            .ConfigureAwait(false);

        iastProbesExecuted += ossIastProbes;

        // 8. Deep Runtime Simulation (DI integrity, middleware lifecycle, combinatorial flows, inside-out oracle, custom modules)
        int simulationFlowChainsExecuted = 0;
        IReadOnlyList<SecurityFlowTranscript> flowTranscripts = [];
        if (effectiveOptions.EnableDeepRuntimeSimulation)
        {
            (
                int flowChains,
                int simulationProbes,
                IReadOnlyList<SecurityFlowTranscript> capturedTranscripts,
                IReadOnlyList<SecurityAsyncSurfaceRecord> simulationSurfaces
            ) = await ExecuteDeepSimulationAsync(
                    hostContext,
                    graph,
                    effectiveOptions,
                    allFindings,
                    skipEventConsumerSimulation: eventConsumerSimulationExecuted,
                    cancellationToken)
                .ConfigureAwait(false);

            simulationFlowChainsExecuted = flowChains;
            businessLogicProbesExecuted += simulationProbes;
            flowTranscripts = capturedTranscripts;
            if (simulationSurfaces.Count > 0)
            {
                asyncSurfaceRecords.AddRange(simulationSurfaces);
            }
        }

        // Merge SignalR surface records emitted by IAST probes (e.g. SignalRHubAuthorizationProbe)
        if (hostContext.Properties.TryGetValue(SignalRSurfaceRecordsPropertyKey, out object? rawSignalR)
            && rawSignalR is IEnumerable<SecurityAsyncSurfaceRecord> signalRSurfaces)
        {
            asyncSurfaceRecords.AddRange(signalRSurfaces);
        }

        graph.AsyncSurfaces = asyncSurfaceRecords;
        string finalGraphSha256 = ComputeCanonicalGraphSha256(graph);

        // Deduplicate static+runtime MSEC202/MSEC111, deduplicate SchemaProvisioningGap across MSEC303+MSEC307,
        // and collapse repeated sandbox-blocked / DownstreamUnavailable Info findings.
        ConsolidateFindings(allFindings);

        // Count unhandled application 5xx crashes observed across deep simulation modules as well as boundary probes
        // so Coverage.UnhandledServerErrors stays consistent with reported runtime crash findings.
        int simulationUnhandled5xx = CountSimulationUnhandledServerErrors(allFindings);
        unhandledServerErrors += simulationUnhandled5xx;

        ISecurityAuthAdapter? resolvedAuthAdapter = effectiveOptions.AuthAdapter
            ?? hostContext.Services.GetService<ISecurityAuthAdapter>();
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
            ownerBaselineTelemetry);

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
            EnvironmentHealthGaps = environmentHealthGaps,
            StartupReadinessStatus = startupReadinessStatus
        };

        // 8b. Finalize Enterprise compliance evidence pack post-consolidation so it seals final findings,
        // FinalGraphSha256, and consolidated probe totals (including OSS IAST probes) before writing reports.
        if (enterprisePlugin is not null)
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

        ISecurityAuthAdapter? activeAuthAdapter = effectiveOptions.AuthAdapter
            ?? hostContext.Services.GetService<ISecurityAuthAdapter>();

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

        ISecurityAuthAdapter? activeAuthAdapter = effectiveOptions.AuthAdapter
            ?? hostContext.Services.GetService<ISecurityAuthAdapter>();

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
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> seededEntityIds =
            hostContext.Properties.TryGetValue(SeededEntityIdsPropertyKey, out object? rawSeeded)
            && rawSeeded is IReadOnlyDictionary<string, string> typedSeeded
                ? typedSeeded
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ISecurityAuthAdapter? activeAuthAdapter = effectiveOptions.AuthAdapter
            ?? hostContext.Services.GetService<ISecurityAuthAdapter>();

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
        int ProbesExecuted,
        IReadOnlyList<SecurityFlowTranscript> Transcripts,
        IReadOnlyList<SecurityAsyncSurfaceRecord> SurfaceRecords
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

        ISecurityAuthAdapter? activeAuthAdapter = effectiveOptions.AuthAdapter
            ?? hostContext.Services.GetService<ISecurityAuthAdapter>();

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
        int totalProbesExecuted = 0;
        List<SecurityFlowTranscript> capturedTranscripts = [];
        List<SecurityAsyncSurfaceRecord> capturedSurfaceRecords = [];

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
                    totalFlowChainsExecuted += result.FlowChainsExecuted;
                    totalProbesExecuted += result.ProbesExecuted;
                    if (result.Transcripts.Count > 0)
                    {
                        capturedTranscripts.AddRange(result.Transcripts);
                    }

                    if (result.SurfaceRecords.Count > 0)
                    {
                        capturedSurfaceRecords.AddRange(result.SurfaceRecords);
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
        return (totalFlowChainsExecuted, totalProbesExecuted, readOnlyTranscripts, capturedSurfaceRecords.AsReadOnly());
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
                    IReadOnlyList<MSecurityFinding> resilienceFindings = await verifier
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

                    allFindings.AddRange(resilienceFindings);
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

        string json = JsonSerializer.Serialize(graph, GraphJsonOptions);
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
        List<MSecurityFinding> findings)
    {
        Dictionary<string, MApiSecurityEndpointNode> endpointsById = graph.Endpoints
            .GroupBy(static e => e.EndpointId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        IlBranchSeedExtractor extractor = new();
        Dictionary<string, bool> clampCache = new(StringComparer.OrdinalIgnoreCase);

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

            if (!clampCache.TryGetValue(endpoint.EndpointId, out bool isClamped))
            {
                isClamped = extractor.HasNumericClampingInHandler(endpoint, serviceProvider);
                clampCache[endpoint.EndpointId] = isClamped;
            }

            if (isClamped)
            {
                finding.Severity = MSecuritySeverity.Info;
                finding.IsBehavioralVerified = true;
                finding.Message = $"{finding.Message} (Verified clamped in handler/service IL via Math.Clamp/Math.Max/Math.Min.)";
                finding.Evidence = string.IsNullOrWhiteSpace(finding.Evidence)
                    ? "HandlerClampingDetected=True"
                    : $"{finding.Evidence}; HandlerClampingDetected=True";
            }
        }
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

        List<(MSecurityFinding Finding, MApiSecurityEndpointNode Endpoint)> candidates = [];
        foreach (MSecurityFinding finding in findings)
        {
            if (!string.Equals(finding.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase)
                || finding.IsSuppressedByBaseline
                || finding.IsBehavioralVerified)
            {
                continue;
            }

            if (!endpointsById.TryGetValue(finding.EndpointId, out MApiSecurityEndpointNode? endpoint)
                || endpoint.EndpointAuth.HasAllowAnonymous)
            {
                continue;
            }

            candidates.Add((finding, endpoint));
        }

        if (candidates.Count == 0)
        {
            return;
        }

        using HttpClient client = hostContext.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        _ = client.DefaultRequestHeaders.Remove("Cookie");

        foreach ((MSecurityFinding finding, MApiSecurityEndpointNode endpoint) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string probeUrl = BuildAnonymousProbeUrl(endpoint);
            using HttpRequestMessage request = BuildAnonymousProbeRequest(endpoint.Transport.HttpMethod, probeUrl);

            try
            {
                using HttpResponseMessage response = await client
                    .SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    int statusCode = (int)response.StatusCode;
                    finding.Severity = MSecuritySeverity.Info;
                    finding.IsBehavioralVerified = true;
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
        SecurityOwnerBaselineTelemetry? ownerBaselineTelemetry = null)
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

        return new MSecurityCoverageAxisReport
        {
            TotalEndpoints = totalEndpoints,
            StaticAuditedEndpoints = totalEndpoints,
            BoundaryMutationsExecuted = boundaryMutationsExecuted,
            UnhandledServerErrors = unhandledServerErrors,
            PersonaProbesExecuted = personaProbesExecuted,
            IastProbesExecuted = iastProbesExecuted,
            BusinessLogicProbesExecuted = businessLogicProbesExecuted,
            SimulationFlowChainsExecuted = simulationFlowChainsExecuted,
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
            AuthenticatedOwnerEndpointsTotal = ownerBaselineTelemetry?.AuthenticatedOwnerEndpointsTotal ?? 0,
            AuthenticatedOwnerEndpointsReached = ownerBaselineTelemetry?.AuthenticatedOwnerEndpointsReached ?? 0,
            OwnerBaselineStatusDistribution = ownerBaselineTelemetry is not null
                ? new Dictionary<string, int>(ownerBaselineTelemetry.OwnerBaselineStatusDistribution, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            OwnerBaselineNon2xxReasons = ownerBaselineTelemetry is not null
                ? new Dictionary<string, string>(ownerBaselineTelemetry.OwnerBaselineNon2xxReasons, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            BodyIdBolaCandidateEndpoints = ownerBaselineTelemetry is not null
                ? [.. ownerBaselineTelemetry.BodyIdBolaCandidateEndpoints]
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
                    return tables.Any(static t => !EventConsumerSecuritySimulationModule.IsInfrastructureBusTable(t));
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

        // Two MSEC003 findings from ValidationCoverageRunner on distinct target fields without a proven shared
        // ExceptionType / TopAppFrame / ErrorCode should not be collapsed together.
        if (string.Equals(a.Finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.Finding.RuleId, MSecurityRuleIds.MSEC003, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(a.Finding.LocationMember, b.Finding.LocationMember, StringComparison.OrdinalIgnoreCase)
            && !sharesExOrFrame
            && (string.IsNullOrWhiteSpace(a.ErrorCode)
                || !string.Equals(a.ErrorCode, b.ErrorCode, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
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
