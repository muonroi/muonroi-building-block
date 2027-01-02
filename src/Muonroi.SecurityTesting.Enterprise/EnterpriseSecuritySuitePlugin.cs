using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Iast.Probes;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise;

/// <summary>
/// Commercial <see cref="ISecuritySuiteEnterprisePlugin"/> implementation coordinating license verification,
/// stateful 7-persona BOLA/BFLA/Mass-Assignment runtime attacks, IAST sink verification (<c>MSEC101</c>–<c>MSEC110</c>),
/// stateful business-logic attack scenario packs (<c>MSEC201</c>, <c>MSEC202</c>, <c>MSEC204</c>),
/// and tamper-evident SHA-256 compliance evidence pack generation.
/// </summary>
public sealed class EnterpriseSecuritySuitePlugin : ISecuritySuiteEnterprisePlugin
{
    private readonly ISecurityEnterpriseLicenseGate _licenseGate;
    private readonly StatefulCrudAttackRunner _attackRunner;
    private readonly SecurityComplianceEvidenceExporter _evidenceExporter;
    private readonly DbCommandTaintInterceptor _dbInterceptor;
    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly ILogger<EnterpriseSecuritySuitePlugin>? _logger;
    private readonly IReadOnlyList<ISecurityAttackScenario> _businessLogicPacks;
    private readonly ExpressionAndTemplateInjectionProbe _expressionInjectionProbe;
    private readonly FileUploadPathTraversalProbe _fileUploadPathTraversalProbe;
    private readonly PdfAndHtmlRenderingSsrfProbe? _pdfRenderingSsrfProbe;

    /// <summary>
    /// Initializes a new instance of the <see cref="EnterpriseSecuritySuitePlugin"/> class.
    /// </summary>
    /// <param name="licenseGate">Commercial <c>security.runtime_audit</c> license feature gate.</param>
    /// <param name="attackRunner">Stateful CRUD, BOLA/BFLA, Mass Assignment, and IAST attack runner.</param>
    /// <param name="evidenceExporter">Tamper-evident SHA-256 compliance evidence pack exporter.</param>
    /// <param name="dbInterceptor">EF Core SQL command taint interceptor.</param>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    /// <param name="raceConditionPack">Optional <c>MSEC201</c> concurrency race-condition scenario pack.</param>
    /// <param name="privilegeEscalationPack">Optional <c>MSEC202</c> privilege-escalation and impersonation scenario pack.</param>
    /// <param name="workflowStateMachinePack">Optional <c>MSEC204</c> workflow state-machine skipping scenario pack.</param>
    /// <param name="expressionInjectionProbe">Optional <c>MSEC108</c> expression and template injection probe.</param>
    /// <param name="fileUploadPathTraversalProbe">Optional <c>MSEC109</c> file upload path traversal and dangerous file type probe.</param>
    /// <param name="pdfAndHtmlRenderingSsrfProbe">Optional <c>MSEC110</c> PDF and HTML rendering SSRF probe.</param>
    public EnterpriseSecuritySuitePlugin(
        ISecurityEnterpriseLicenseGate licenseGate,
        StatefulCrudAttackRunner attackRunner,
        SecurityComplianceEvidenceExporter evidenceExporter,
        DbCommandTaintInterceptor dbInterceptor,
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        ILogger<EnterpriseSecuritySuitePlugin>? logger = null,
        ConcurrencyRaceConditionPack? raceConditionPack = null,
        PrivilegeEscalationAndImpersonationPack? privilegeEscalationPack = null,
        WorkflowStateMachineSkippingPack? workflowStateMachinePack = null,
        ExpressionAndTemplateInjectionProbe? expressionInjectionProbe = null,
        FileUploadPathTraversalProbe? fileUploadPathTraversalProbe = null,
        PdfAndHtmlRenderingSsrfProbe? pdfAndHtmlRenderingSsrfProbe = null)
    {
        _licenseGate = SecurityGuard.NotNull(licenseGate);
        _attackRunner = SecurityGuard.NotNull(attackRunner);
        _evidenceExporter = SecurityGuard.NotNull(evidenceExporter);
        _dbInterceptor = SecurityGuard.NotNull(dbInterceptor);
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
        _businessLogicPacks =
        [
            raceConditionPack ?? new ConcurrencyRaceConditionPack(_options),
            privilegeEscalationPack ?? new PrivilegeEscalationAndImpersonationPack(_options),
            workflowStateMachinePack ?? new WorkflowStateMachineSkippingPack(_options)
        ];
        _expressionInjectionProbe = expressionInjectionProbe ?? new ExpressionAndTemplateInjectionProbe(_options);
        _fileUploadPathTraversalProbe = fileUploadPathTraversalProbe ?? new FileUploadPathTraversalProbe(_options);
        _pdfRenderingSsrfProbe = pdfAndHtmlRenderingSsrfProbe;
    }

    /// <inheritdoc />
    public async Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        CancellationToken cancellationToken = default)
    {
        SecurityGuard.NotNull(hostContext);
        SecurityGuard.NotNull(graph);

        IServiceScopeFactory? scopeFactory = hostContext.Services.GetService<IServiceScopeFactory>();
        if (scopeFactory is not null)
        {
            using IServiceScope licenseScope = scopeFactory.CreateScope();
            object? hostLicenseGuard = SecurityEnterpriseLicenseGate.ResolveAnyGuardFromProvider(licenseScope.ServiceProvider);
            if (_licenseGate is SecurityEnterpriseLicenseGate concreteGate)
            {
                concreteGate.EnsureLicensed(hostLicenseGuard, licenseScope.ServiceProvider);
            }
            else
            {
                _licenseGate.EnsureLicensed(hostLicenseGuard);
            }
        }
        else
        {
            object? hostLicenseGuard = SecurityEnterpriseLicenseGate.ResolveAnyGuardFromProvider(hostContext.Services);
            if (_licenseGate is SecurityEnterpriseLicenseGate concreteGate)
            {
                concreteGate.EnsureLicensed(hostLicenseGuard, hostContext.Services);
            }
            else
            {
                _licenseGate.EnsureLicensed(hostLicenseGuard);
            }
        }

        // Ensure the global EF Core DiagnosticListener bridge is active even if DbContexts were registered without explicit interceptor wiring.
        using EfDiagnosticTaintBridge diagnosticBridge = new(_dbInterceptor);
        using IDisposable outboundHttpGuard = ProcessOutboundHttpGuard.Acquire(hostContext);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        if (cfg.PerRequestTimeout.HasValue)
        {
            hostContext.Properties[SimulationPropertyKeys.PerRequestTimeout] = cfg.PerRequestTimeout.Value;
        }

        _ = SecurityEndpointTimeoutGuard.GetOrCreateRegistry(hostContext);
        hostContext.Properties["Muonroi.SecurityTesting.AuthAdapter"] = _attackRunner.ResolveActiveAuthAdapter(hostContext);
        PublishSimulationConfigurationProperties(hostContext, cfg);

        StatefulCrudAttackRunSummary summary = await _attackRunner.RunAsync(
            hostContext,
            graph,
            cancellationToken);

        IReadOnlyDictionary<string, string> seededEntityIds =
            summary.SeededEntityIds ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        hostContext.Properties["Muonroi.EnterpriseSecurity.SeededEntityIds"] = seededEntityIds;

        List<MSecurityFinding> allFindings = [.. summary.Findings];
        int iastProbesExecuted = summary.IastProbesExecuted;
        int businessLogicProbesExecuted = 0;

        int ssrfOracleCountAfterAttackRunner = hostContext.Services.GetService<SsrfHttpSpyStore>()?.OracleVerifications.Count ?? 0;

        List<SecurityOracleVerificationRecord> iastProbeOracleVerifications = [];
        if (cfg.EnableBusinessLogicScenarioPacks || cfg.EnableExtendedIastSinkProbes)
        {
            ISecurityAuthAdapter activeAuthAdapter = _attackRunner.ResolveActiveAuthAdapter(hostContext);
            SecurityAuditProfile effectiveProfile = _attackRunner.ResolveEffectiveAuditProfile(hostContext);

            using HttpClient scenarioClient = hostContext.CreateClient();
            SecurityScenarioContext scenarioContext = new()
            {
                HostContext = hostContext,
                Graph = graph,
                Client = scenarioClient,
                AuthAdapter = activeAuthAdapter,
                Profile = effectiveProfile,
                TenantAId = cfg.TenantAId,
                TenantBId = cfg.TenantBId,
                UserAId = cfg.UserAId,
                UserBId = cfg.UserBId,
                SeededEntityIds = seededEntityIds
            };

            if (cfg.EnableBusinessLogicScenarioPacks)
            {
                foreach (ISecurityAttackScenario pack in _businessLogicPacks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SecurityScenarioResult packResult = await pack.ExecuteAsync(scenarioContext, cancellationToken);
                    businessLogicProbesExecuted += packResult.ProbesExecuted;
                    if (packResult.Findings.Count > 0)
                    {
                        allFindings.AddRange(packResult.Findings);
                    }
                }

                if (cfg.EnableAuthBruteForcePack)
                {
                    AuthBruteForceRateLimitPack bruteForcePack = new(_options);
                    SecurityScenarioResult bruteResult = await bruteForcePack.ExecuteAsync(scenarioContext, cancellationToken);
                    businessLogicProbesExecuted += bruteResult.ProbesExecuted;
                    if (bruteResult.Findings.Count > 0)
                    {
                        allFindings.AddRange(bruteResult.Findings);
                    }
                }
            }

            if (cfg.EnableExtendedIastSinkProbes)
            {
                PdfAndHtmlRenderingSsrfProbe pdfProbe = _pdfRenderingSsrfProbe
                    ?? new PdfAndHtmlRenderingSsrfProbe(
                        hostContext.Services.GetService<SsrfHttpSpyStore>() ?? new SsrfHttpSpyStore(),
                        hostContext.Services.GetService<SecurityProbeCaptureContext>() ?? new SecurityProbeCaptureContext(),
                        _options);

                ISecurityIastProbe[] extendedSinkProbes =
                [
                    _expressionInjectionProbe,
                    _fileUploadPathTraversalProbe,
                    pdfProbe
                ];

                foreach (ISecurityIastProbe probe in extendedSinkProbes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SecurityIastProbeResult probeResult = await probe.ProbeAsync(scenarioContext, cancellationToken);
                    iastProbesExecuted += probeResult.ProbesExecuted;
                    if (probeResult.Findings.Count > 0)
                    {
                        allFindings.AddRange(probeResult.Findings);
                    }

                    if (probeResult.OracleVerifications.Count > 0)
                    {
                        iastProbeOracleVerifications.AddRange(probeResult.OracleVerifications);
                    }
                }
            }
        }

        // Aspect 4 (A4-3): Keep outbound/SQL spies active after probes and drain any delayed/background
        // hits (e.g. rule pipelines, webhooks, restore jobs) that completed asynchronously after Phase 5.
        SecurityTaintMarkerRegistry? markerRegistry = hostContext.Services.GetService<SecurityTaintMarkerRegistry>();
        SsrfHttpSpyStore? liveSsrfStore = hostContext.Services.GetService<SsrfHttpSpyStore>();
        if (markerRegistry is { Count: > 0 })
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }

        if (_dbInterceptor.Findings.Count > 0)
        {
            allFindings.AddRange(_dbInterceptor.Findings);
        }

        if (liveSsrfStore is not null)
        {
            if (liveSsrfStore.Findings.Count > 0)
            {
                allFindings.AddRange(liveSsrfStore.Findings);
            }

            if (liveSsrfStore.OracleVerifications.Count > ssrfOracleCountAfterAttackRunner)
            {
                iastProbeOracleVerifications.AddRange(liveSsrfStore.OracleVerifications.Skip(ssrfOracleCountAfterAttackRunner));
            }
        }

        List<MSecurityFinding> consolidatedFindings = ConsolidateSharedCatalogFindings(
            allFindings,
            graph,
            hostContext.Services,
            _logger);
        List<MSecurityFinding> deduplicatedFindings = DeduplicateFindings(consolidatedFindings);

        string? evidencePackPath = null;
        string? evidencePackSha256 = null;

        if (cfg.ExportComplianceEvidencePack)
        {
            string? outputDirectoryOverride = null;
            if (string.IsNullOrWhiteSpace(cfg.EvidenceOutputDirectory))
            {
                outputDirectoryOverride =
                    hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.AuditOutputDirectory", out object? auditDirObj) &&
                    auditDirObj is string auditDir &&
                    !string.IsNullOrWhiteSpace(auditDir)
                        ? auditDir.Trim()
                        : SecurityComplianceEvidenceExporter.DefaultTempEvidenceDirectory;
            }

            SecurityComplianceExportResult exportResult = await _evidenceExporter.ExportAsync(
                graph,
                deduplicatedFindings,
                summary.PersonaProbesExecuted,
                iastProbesExecuted,
                businessLogicProbesExecuted,
                boundaryMutationsExecuted: 0,
                graphSha256Override: null,
                targetFilePath: null,
                outputDirectoryOverride: outputDirectoryOverride,
                cancellationToken: cancellationToken);

            evidencePackPath = exportResult.EvidencePackFilePath;
            evidencePackSha256 = exportResult.EvidencePackSha256;
        }

        IReadOnlyList<string> unsupportedPersonas = summary.UnsupportedPersonas ?? [];
        IReadOnlyList<string> skippedRoleGatedEndpoints = summary.SkippedRoleGatedEndpoints ?? [];
        List<SecurityOracleVerificationRecord> mergedOracleVerifications = [.. (summary.OracleVerifications ?? [])];
        if (hostContext.Properties.TryGetValue(
                PrivilegeEscalationAndImpersonationPack.ScenarioOracleVerificationsPropertyKey,
                out object? scenarioOraclesObj) &&
            scenarioOraclesObj is IEnumerable<SecurityOracleVerificationRecord> scenarioOracles)
        {
            mergedOracleVerifications.AddRange(scenarioOracles);
        }

        if (hostContext.Properties.TryGetValue(
                WorkflowStateMachineSkippingPack.ScenarioOracleVerificationsPropertyKey,
                out object? workflowOraclesObj) &&
            workflowOraclesObj is IEnumerable<SecurityOracleVerificationRecord> workflowOracles)
        {
            mergedOracleVerifications.AddRange(workflowOracles);
        }

        if (iastProbeOracleVerifications.Count > 0)
        {
            mergedOracleVerifications.AddRange(iastProbeOracleVerifications);
        }

        SecurityEndpointTimeoutRegistry? timeoutRegistry = SecurityEndpointTimeoutGuard.TryGetRegistry(hostContext);
        if (timeoutRegistry is not null)
        {
            HashSet<string> existingSkipKeys = new(
                mergedOracleVerifications
                    .Where(static r =>
                        string.Equals(r.Reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(r.Reason, SecurityEndpointTimeoutGuard.OutboundEscapedReason, StringComparison.OrdinalIgnoreCase))
                    .Select(static r => $"{r.EndpointId}|{r.Reason}"),
                StringComparer.OrdinalIgnoreCase);

            foreach (SecurityOracleVerificationRecord skipRecord in timeoutRegistry.OracleVerifications)
            {
                if (existingSkipKeys.Add($"{skipRecord.EndpointId}|{skipRecord.Reason}"))
                {
                    mergedOracleVerifications.Add(skipRecord);
                }
            }
        }

        IReadOnlyList<SecurityOracleVerificationRecord> oracleVerifications = mergedOracleVerifications;

        hostContext.Properties["Muonroi.EnterpriseSecurity.PersonaProbesExecuted"] = summary.PersonaProbesExecuted;
        hostContext.Properties["Muonroi.EnterpriseSecurity.IastProbesExecuted"] = iastProbesExecuted;
        hostContext.Properties["Muonroi.EnterpriseSecurity.BusinessLogicProbesExecuted"] = businessLogicProbesExecuted;
        hostContext.Properties["Muonroi.EnterpriseSecurity.FindingCount"] = deduplicatedFindings.Count;
        hostContext.Properties["Muonroi.EnterpriseSecurity.EvidencePackFilePath"] = evidencePackPath;
        hostContext.Properties["Muonroi.EnterpriseSecurity.EvidencePackSha256"] = evidencePackSha256;
        hostContext.Properties["Muonroi.EnterpriseSecurity.UnsupportedPersonas"] = unsupportedPersonas;
        hostContext.Properties["Muonroi.EnterpriseSecurity.SkippedRoleGatedEndpoints"] = skippedRoleGatedEndpoints;
        hostContext.Properties["Muonroi.EnterpriseSecurity.OracleVerifications"] = oracleVerifications;

        _logger?.Info(
            "[EnterpriseSecuritySuitePlugin] Completed Enterprise audit for '{ApplicationName}': Endpoints={Endpoints}, PersonaProbes={PersonaProbes}, IastProbes={IastProbes}, BusinessLogicProbes={BusinessLogicProbes}, Findings={Findings}",
            graph.ApplicationName,
            graph.Endpoints.Count,
            summary.PersonaProbesExecuted,
            iastProbesExecuted,
            businessLogicProbesExecuted,
            deduplicatedFindings.Count);

        return new MSecurityEnterpriseRunResult
        {
            Findings = deduplicatedFindings,
            PersonaProbesExecuted = summary.PersonaProbesExecuted,
            IastProbesExecuted = iastProbesExecuted,
            BusinessLogicProbesExecuted = businessLogicProbesExecuted,
            EvidencePackFilePath = evidencePackPath,
            EvidencePackSha256 = evidencePackSha256,
            UnsupportedPersonas = unsupportedPersonas,
            SkippedRoleGatedEndpoints = skippedRoleGatedEndpoints,
            OracleVerifications = oracleVerifications
        };
    }

    /// <inheritdoc />
    public async Task<MSecurityEnterpriseRunResult?> ExecutePostSimulationRoleMatrixAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        IReadOnlyList<MSecurityFinding> priorFindings,
        CancellationToken cancellationToken = default)
    {
        SecurityGuard.NotNull(hostContext);
        SecurityGuard.NotNull(graph);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        if (!cfg.EnableRuntimeRoleMatrix)
        {
            return null;
        }

        using EfDiagnosticTaintBridge diagnosticBridge = new(_dbInterceptor);
        using IDisposable outboundHttpGuard = ProcessOutboundHttpGuard.Acquire(hostContext);

        StatefulCrudAttackRunSummary? matrixSummary = await _attackRunner
            .ExecuteDeferredRuntimeRoleMatrixAsync(hostContext, graph, priorFindings, cancellationToken)
            .ConfigureAwait(false);
        if (matrixSummary is null)
        {
            return null;
        }

        List<MSecurityFinding> deduplicated = DeduplicateFindings(matrixSummary.Findings);
        return new MSecurityEnterpriseRunResult
        {
            Findings = deduplicated,
            PersonaProbesExecuted = matrixSummary.PersonaProbesExecuted,
            OracleVerifications = matrixSummary.OracleVerifications ?? []
        };
    }

    /// <inheritdoc />
    public async Task<(string? EvidencePackFilePath, string? EvidencePackSha256)> FinalizeEvidencePackAsync(
        MSecurityAuditReport report,
        CancellationToken cancellationToken = default)
    {
        SecurityGuard.NotNull(report);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        if (!cfg.ExportComplianceEvidencePack && string.IsNullOrWhiteSpace(report.EvidencePackFilePath))
        {
            return (report.EvidencePackFilePath, report.EvidencePackSha256);
        }

        List<MSecurityFinding> consolidatedFindings = DeduplicateFindings(
            report.Findings.Where(static f => !f.IsSuppressedByBaseline));

        SecurityComplianceExportResult exportResult = await _evidenceExporter.ExportAsync(
            report.Graph,
            consolidatedFindings,
            report.Coverage.PersonaProbesExecuted,
            report.Coverage.IastProbesExecuted,
            report.Coverage.BusinessLogicProbesExecuted,
            report.Coverage.BoundaryMutationsExecuted,
            graphSha256Override: report.FinalGraphSha256,
            targetFilePath: report.EvidencePackFilePath,
            cancellationToken: cancellationToken);

        _logger?.Info(
            "[EnterpriseSecuritySuitePlugin] Finalized consolidated compliance evidence pack for '{ApplicationName}': Records={Records}, PersonaProbes={PersonaProbes}, IastProbes={IastProbes}, BusinessLogicProbes={BusinessLogicProbes}, BoundaryMutations={BoundaryMutations}, Sha256={Sha256}",
            report.Graph.ApplicationName,
            consolidatedFindings.Count,
            report.Coverage.PersonaProbesExecuted,
            report.Coverage.IastProbesExecuted,
            report.Coverage.BusinessLogicProbesExecuted,
            report.Coverage.BoundaryMutationsExecuted,
            exportResult.EvidencePackSha256);

        return (exportResult.EvidencePackFilePath, exportResult.EvidencePackSha256);
    }

    private static void PublishSimulationConfigurationProperties(
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg)
    {
        if (cfg.SeededResourceIds.Count > 0)
        {
            Dictionary<string, IReadOnlyList<string>> mergedSeeded = new(StringComparer.OrdinalIgnoreCase);

            if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.SeededResourceIds, out object? existingSeeded)
                && existingSeeded is IReadOnlyDictionary<string, IReadOnlyList<string>> existingSeededDict)
            {
                foreach (KeyValuePair<string, IReadOnlyList<string>> entry in existingSeededDict)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Key) && entry.Value is { Count: > 0 })
                    {
                        mergedSeeded[entry.Key.Trim()] = [.. entry.Value];
                    }
                }
            }

            foreach (KeyValuePair<string, IReadOnlyList<string>> entry in cfg.SeededResourceIds)
            {
                if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value is null || entry.Value.Count == 0)
                {
                    continue;
                }

                string key = entry.Key.Trim();
                List<string> combined = mergedSeeded.TryGetValue(key, out IReadOnlyList<string>? prev)
                    ? [.. prev]
                    : [];

                foreach (string id in entry.Value)
                {
                    if (!string.IsNullOrWhiteSpace(id) && !combined.Contains(id.Trim(), StringComparer.OrdinalIgnoreCase))
                    {
                        combined.Add(id.Trim());
                    }
                }

                if (combined.Count > 0)
                {
                    mergedSeeded[key] = combined.AsReadOnly();
                }
            }

            if (mergedSeeded.Count > 0)
            {
                hostContext.Properties[SimulationPropertyKeys.SeededResourceIds] = mergedSeeded;
            }
        }

        if (cfg.OwnerBaselinePayloadOverrides.Count > 0)
        {
            Dictionary<string, string> mergedOverrides = new(StringComparer.OrdinalIgnoreCase);

            if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.OwnerBaselinePayloadOverrides, out object? existingOverrides)
                && existingOverrides is IReadOnlyDictionary<string, string> existingOverridesDict)
            {
                foreach (KeyValuePair<string, string> entry in existingOverridesDict)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                    {
                        mergedOverrides[entry.Key.Trim()] = entry.Value;
                    }
                }
            }

            foreach (KeyValuePair<string, string> entry in cfg.OwnerBaselinePayloadOverrides)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                {
                    mergedOverrides[entry.Key.Trim()] = entry.Value;
                }
            }

            if (mergedOverrides.Count > 0)
            {
                hostContext.Properties[SimulationPropertyKeys.OwnerBaselinePayloadOverrides] = mergedOverrides;
            }
        }
    }

    /// <summary>
    /// Inspects host and active mesh peer EF Core models to determine whether the entity type matching
    /// <paramref name="routeTemplate"/> exists in the EF model and defines no direct or required non-audit
    /// structural tenant path via <see cref="CrossTenantOwnershipResolver.EntityHasDirectOrRequiredStructuralTenantPath"/>,
    /// indicating a shared global catalog entity.
    /// </summary>
    internal static bool IsSharedCatalogEntityWithoutTenantId(
        IServiceProvider hostServices,
        string? routeTemplate,
        string? targetEntityId,
        ILogger? logger = null)
    {
        if (hostServices is null || string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        _ = targetEntityId;
        List<string> candidateTokens = ExtractSharedCatalogRouteTokens(routeTemplate);
        if (candidateTokens.Count == 0)
        {
            return false;
        }

        List<IServiceProvider> providers = [hostServices];
        try
        {
            SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
            if (meshHost is not null)
            {
                foreach (IServiceProvider peerProvider in meshHost.PeerServiceProviders.Values)
                {
                    if (!providers.Any(existing => ReferenceEquals(existing, peerProvider)))
                    {
                        providers.Add(peerProvider);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[EnterpriseSecuritySuitePlugin] Unable to inspect SecurityMeshHost peer service providers for shared-catalog entity check: {Message}",
                ex.Message);
        }

        int bestScore = 0;
        bool bestHasTenantColumn = false;

        foreach (IServiceProvider provider in providers)
        {
            IServiceScope? scope = null;
            try
            {
                IServiceScopeFactory? scopeFactory = provider.GetService<IServiceScopeFactory>();
                scope = scopeFactory?.CreateScope();
                IServiceProvider scopedServices = scope?.ServiceProvider ?? provider;

                IReadOnlyList<DbContext> contexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scopedServices);
                foreach (DbContext db in contexts)
                {
                    IEnumerable<IEntityType> entityTypes;
                    try
                    {
                        entityTypes = db.Model.GetEntityTypes();
                    }
                    catch (Exception ex)
                    {
                        logger?.Debug(
                            "[EnterpriseSecuritySuitePlugin] Unable to inspect EF Core model on '{DbContextType}': {Message}",
                            db.GetType().FullName,
                            ex.Message);
                        continue;
                    }

                    bool isRelational = db.Database.IsRelational();
                    foreach (IEntityType entityType in entityTypes)
                    {
                        int score = ScoreEntityTypeForSharedCatalogRoute(entityType, candidateTokens);
                        if (score <= 0)
                        {
                            continue;
                        }

                        bool hasTenantProp = CrossTenantOwnershipResolver.EntityHasDirectOrRequiredStructuralTenantPath(
                            entityType,
                            isRelational)
                            || EntityHasCandidateIncomingTenantLinkTable(db.Model, entityType, isRelational);
                        if (score > bestScore || (score == bestScore && hasTenantProp))
                        {
                            bestScore = score;
                            bestHasTenantColumn = hasTenantProp;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Debug(
                    "[EnterpriseSecuritySuitePlugin] Error inspecting DbContext models during shared-catalog entity check for route '{Route}': {Message}",
                    routeTemplate,
                    ex.Message);
            }
            finally
            {
                scope?.Dispose();
            }
        }

        return bestScore > 0 && !bestHasTenantColumn;
    }

    private static readonly HashSet<string> SharedCatalogLinkMetadataPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "createdat",
        "createddate",
        "createdon",
        "creationtime",
        "creationtimets",
        "updatedat",
        "updateddate",
        "updatedon",
        "lastmodificationtime",
        "lastmodificationtimets",
        "lastmodifiedat",
        "lastmodifieddate",
        "modifiedat",
        "modifieddate",
        "modifiedon",
        "rowversion",
        "concurrencystamp",
        "isactive",
        "active",
        "status",
        "isdeleted",
        "deleted",
        "isarchived",
        "deletedat",
        "deleteddate",
        "deletedon",
        "deletedutc",
        "deletiontime",
        "deletiontimets"
    };

    private static bool EntityHasCandidateIncomingTenantLinkTable(IModel model, IEntityType targetEntityType, bool isRelational)
    {
        IKey? targetPk = targetEntityType.FindPrimaryKey();
        if (targetPk is null || targetPk.Properties.Count != 1)
        {
            return false;
        }

        IProperty targetPkProp = targetPk.Properties[0];
        Type targetPkUnwrapped = Nullable.GetUnderlyingType(targetPkProp.ClrType) ?? targetPkProp.ClrType;
        string? targetTable = isRelational ? targetEntityType.GetTableName() : null;

        foreach (IEntityType candidate in model.GetEntityTypes())
        {
            if (candidate == targetEntityType)
            {
                continue;
            }

            string? candidateTable = isRelational ? candidate.GetTableName() : null;
            if (!string.IsNullOrWhiteSpace(targetTable)
                && !string.IsNullOrWhiteSpace(candidateTable)
                && string.Equals(targetTable, candidateTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IKey? candidatePk = candidate.FindPrimaryKey();
            HashSet<IProperty> singleSurrogatePk = [];
            if (candidatePk is not null && candidatePk.Properties.Count == 1)
            {
                singleSurrogatePk.Add(candidatePk.Properties[0]);
            }

            List<IProperty> domainProps = [];
            foreach (IProperty prop in candidate.GetProperties())
            {
                if (singleSurrogatePk.Contains(prop)
                    || prop.IsConcurrencyToken
                    || CrossTenantOwnershipResolver.IsAuditActorColumnName(prop.Name))
                {
                    continue;
                }

                string normalized = CrossTenantOwnershipResolver.NormalizeColumnIdentifier(prop.Name);
                if (SharedCatalogLinkMetadataPropertyNames.Contains(normalized))
                {
                    continue;
                }

                domainProps.Add(prop);
            }

            if (domainProps.Count < 2 || domainProps.Count > 4)
            {
                continue;
            }

            HashSet<IProperty> explicitFkPropsToTarget = [];
            foreach (IForeignKey fk in candidate.GetForeignKeys())
            {
                if (fk.PrincipalEntityType == targetEntityType && fk.Properties.Count == 1)
                {
                    explicitFkPropsToTarget.Add(fk.Properties[0]);
                }
            }

            foreach (IProperty refProp in domainProps)
            {
                Type refUnwrapped = Nullable.GetUnderlyingType(refProp.ClrType) ?? refProp.ClrType;
                if (refUnwrapped != targetPkUnwrapped)
                {
                    continue;
                }

                bool matchesTargetEntity = explicitFkPropsToTarget.Contains(refProp)
                    || DoesLinkReferencePropertyMatchTargetEntity(refProp.Name, targetEntityType, targetTable);
                if (!matchesTargetEntity)
                {
                    continue;
                }

                foreach (IProperty tenantProp in domainProps)
                {
                    if (ReferenceEquals(refProp, tenantProp))
                    {
                        continue;
                    }

                    Type tenantUnwrapped = Nullable.GetUnderlyingType(tenantProp.ClrType) ?? tenantProp.ClrType;
                    bool isEligibleTenantType = tenantUnwrapped == typeof(string)
                        || tenantUnwrapped == typeof(Guid)
                        || tenantUnwrapped == typeof(int)
                        || tenantUnwrapped == typeof(long);
                    if (!isEligibleTenantType)
                    {
                        continue;
                    }

                    if (CrossTenantOwnershipResolver.IsTenantColumnNameHint(tenantProp.Name)
                        || explicitFkPropsToTarget.Contains(refProp))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool DoesLinkReferencePropertyMatchTargetEntity(
        string refPropertyName,
        IEntityType targetEntityType,
        string? targetTable)
    {
        string normalizedRef = CrossTenantOwnershipResolver.NormalizeColumnIdentifier(refPropertyName);
        if (string.IsNullOrWhiteSpace(normalizedRef))
        {
            return false;
        }

        string refStem = normalizedRef;
        if (refStem.EndsWith("id", StringComparison.OrdinalIgnoreCase) && refStem.Length > 2)
        {
            refStem = refStem[..^2];
        }
        else if (refStem.EndsWith("key", StringComparison.OrdinalIgnoreCase) && refStem.Length > 3)
        {
            refStem = refStem[..^3];
        }

        if (refStem.Length < 2)
        {
            return false;
        }

        string singularRefStem = SingularizeLinkToken(refStem);
        HashSet<string> targetTokens = CollectTargetEntityNameTokens(targetEntityType.ClrType.Name, targetTable);
        return targetTokens.Contains(refStem) || targetTokens.Contains(singularRefStem);
    }

    private static HashSet<string> CollectTargetEntityNameTokens(string clrTypeName, string? tableName)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);

        void AddIdentifier(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            string normalized = CrossTenantOwnershipResolver.NormalizeColumnIdentifier(raw);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                tokens.Add(normalized);
                tokens.Add(SingularizeLinkToken(normalized));
            }

            foreach (string part in SplitCamelOrDelimitedTokens(raw))
            {
                if (part.Length >= 2)
                {
                    tokens.Add(part);
                    tokens.Add(SingularizeLinkToken(part));
                }
            }
        }

        AddIdentifier(clrTypeName);
        AddIdentifier(tableName);
        return tokens;
    }

    private static List<string> SplitCamelOrDelimitedTokens(string raw)
    {
        List<string> parts = [];
        StringBuilder current = new();
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (!char.IsLetterOrDigit(ch))
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            if (current.Length > 0 && char.IsUpper(ch) && char.IsLower(raw[i - 1]))
            {
                parts.Add(current.ToString());
                current.Clear();
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }

    private static string SingularizeLinkToken(string token)
    {
        if (token.Length <= 3)
        {
            return token;
        }

        if (token.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && token.Length > 4)
        {
            return token[..^3] + "y";
        }

        if (token.EndsWith("s", StringComparison.OrdinalIgnoreCase)
            && !token.EndsWith("ss", StringComparison.OrdinalIgnoreCase)
            && !token.EndsWith("us", StringComparison.OrdinalIgnoreCase))
        {
            return token[..^1];
        }

        return token;
    }

    internal static List<MSecurityFinding> ConsolidateSharedCatalogFindings(
        IReadOnlyList<MSecurityFinding> findings,
        MApiSecurityGraph graph,
        IServiceProvider hostServices,
        ILogger? logger = null)
    {
        if (findings.Count <= 1)
        {
            return [.. findings];
        }

        Dictionary<string, MApiSecurityEndpointNode> endpointsById = new(StringComparer.OrdinalIgnoreCase);
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            if (!string.IsNullOrWhiteSpace(ep.EndpointId))
            {
                endpointsById[ep.EndpointId] = ep;
            }
        }

        HashSet<string> endpointsToConsolidate = new(StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, MSecurityFinding> group in findings
            .Where(static f => !string.IsNullOrWhiteSpace(f.EndpointId))
            .GroupBy(static f => f.EndpointId ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            bool hasMsec103 = group.Any(static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase));
            bool hasMsec202 = group.Any(static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase));
            if (!hasMsec103 || !hasMsec202)
            {
                continue;
            }

            string endpointId = group.Key;
            string? routeTemplate = endpointsById.TryGetValue(endpointId, out MApiSecurityEndpointNode? epNode)
                ? epNode.Transport.RouteTemplate
                : ExtractRouteFromEndpointId(endpointId);
            string? targetEntityId = group
                .Select(static f => ExtractTargetEntityIdFromEvidence(f.Evidence))
                .FirstOrDefault(static id => !string.IsNullOrWhiteSpace(id));

            if (IsSharedCatalogEntityWithoutTenantId(hostServices, routeTemplate, targetEntityId, logger))
            {
                endpointsToConsolidate.Add(endpointId);
            }
        }

        if (endpointsToConsolidate.Count == 0)
        {
            return [.. findings];
        }

        List<MSecurityFinding> result = [];
        HashSet<string> emittedConsolidatedEndpoints = new(StringComparer.OrdinalIgnoreCase);

        foreach (MSecurityFinding finding in findings)
        {
            string endpointId = finding.EndpointId ?? string.Empty;
            bool isTargetRule = string.Equals(finding.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase)
                || string.Equals(finding.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase);

            if (!isTargetRule || !endpointsToConsolidate.Contains(endpointId))
            {
                result.Add(finding);
                continue;
            }

            if (!emittedConsolidatedEndpoints.Add(endpointId))
            {
                continue;
            }

            List<MSecurityFinding> endpointMsec103 =
            [
                .. findings.Where(f =>
                    string.Equals(f.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(f.RuleId, MSecurityRuleIds.MSEC103, StringComparison.OrdinalIgnoreCase))
            ];
            List<MSecurityFinding> endpointMsec202 =
            [
                .. findings.Where(f =>
                    string.Equals(f.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(f.RuleId, MSecurityRuleIds.MSEC202, StringComparison.OrdinalIgnoreCase))
            ];

            MSecurityFinding primary202 = endpointMsec202
                .OrderByDescending(static f => f.Severity)
                .First();
            MSecuritySeverity consolidatedSeverity = endpointMsec202
                .Max(static f => f.Severity);

            string crossTenantSummary = string.Join(
                " | ",
                endpointMsec103.Select(static f => string.IsNullOrWhiteSpace(f.Evidence) ? f.Message : f.Evidence));
            string consolidatedEvidence = string.IsNullOrWhiteSpace(primary202.Evidence)
                ? $"ConsolidatedFrom=MSEC103+MSEC202; SharedCatalogEntityWithoutTenantId=True; CrossTenantEvidence=[{crossTenantSummary}]"
                : $"{primary202.Evidence}; ConsolidatedFrom=MSEC103+MSEC202; SharedCatalogEntityWithoutTenantId=True; CrossTenantEvidence=[{crossTenantSummary}]";

            result.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = consolidatedSeverity,
                OwaspApiCategory = primary202.OwaspApiCategory,
                OwaspTop10Category = primary202.OwaspTop10Category,
                CweId = primary202.CweId,
                EndpointId = primary202.EndpointId,
                LocationType = primary202.LocationType,
                LocationMember = primary202.LocationMember,
                Message = $"Missing authorization policy on shared global catalog entity (entity model has no TenantId column) on '{endpointId}': consolidated low-privilege and cross-tenant write findings ({primary202.Message}).",
                Evidence = consolidatedEvidence,
                IsRuntimeFinding = primary202.IsRuntimeFinding || endpointMsec103.Any(static f => f.IsRuntimeFinding)
            });
        }

        return result;
    }

    private static List<string> ExtractSharedCatalogRouteTokens(string routeTemplate)
    {
        List<string> tokens = [];
        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                continue;
            }

            string lower = seg.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(lower) ||
                lower is "api" or "v1" or "v2" or "v3" or "v4" or "administrator" or "admin")
            {
                continue;
            }

            string compact = NormalizeCatalogToken(lower);
            AddUniqueCatalogToken(tokens, compact);
            AddUniqueCatalogToken(tokens, SingularizeCatalogToken(compact));

            if (lower.Contains('-', StringComparison.Ordinal) || lower.Contains('_', StringComparison.Ordinal))
            {
                string[] parts = lower.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    string tail = NormalizeCatalogToken(parts[^1]);
                    AddUniqueCatalogToken(tokens, tail);
                    AddUniqueCatalogToken(tokens, SingularizeCatalogToken(tail));
                }
            }
        }

        return tokens;
    }

    private static int ScoreEntityTypeForSharedCatalogRoute(IEntityType entityType, IReadOnlyList<string> routeTokens)
    {
        string clrRaw = entityType.ClrType.Name;
        string clrNormalized = NormalizeCatalogToken(StripCommonEntitySuffix(clrRaw));
        string clrWithoutLeadingM = clrRaw.Length > 2 && clrRaw[0] == 'M' && char.IsUpper(clrRaw[1])
            ? NormalizeCatalogToken(StripCommonEntitySuffix(clrRaw[1..]))
            : string.Empty;
        string tableNormalized = NormalizeCatalogToken(entityType.GetTableName() ?? string.Empty);

        string[] entityForms =
        [
            clrNormalized,
            SingularizeCatalogToken(clrNormalized),
            clrWithoutLeadingM,
            SingularizeCatalogToken(clrWithoutLeadingM),
            tableNormalized,
            SingularizeCatalogToken(tableNormalized)
        ];

        int best = 0;
        for (int i = 0; i < routeTokens.Count; i++)
        {
            string token = routeTokens[i];
            if (token.Length < 3)
            {
                continue;
            }

            foreach (string form in entityForms)
            {
                if (string.IsNullOrWhiteSpace(form) || form.Length < 3)
                {
                    continue;
                }

                if (string.Equals(form, token, StringComparison.OrdinalIgnoreCase))
                {
                    best = Math.Max(best, 100);
                }
                else if (form.EndsWith(token, StringComparison.OrdinalIgnoreCase) ||
                         token.EndsWith(form, StringComparison.OrdinalIgnoreCase))
                {
                    best = Math.Max(best, 70);
                }
            }
        }

        return best;
    }

    private static string StripCommonEntitySuffix(string clrName)
    {
        foreach (string suffix in new[] { "Entity", "Model", "Record", "Table" })
        {
            if (clrName.Length > suffix.Length + 2 &&
                clrName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return clrName[..^suffix.Length];
            }
        }

        return clrName;
    }

    private static string NormalizeCatalogToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        StringBuilder sb = new(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static string SingularizeCatalogToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length <= 3)
        {
            return token;
        }

        if (token.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && token.Length > 4)
        {
            return token[..^3] + "y";
        }

        if (token.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
            !token.EndsWith("ss", StringComparison.OrdinalIgnoreCase) &&
            !token.EndsWith("us", StringComparison.OrdinalIgnoreCase))
        {
            return token[..^1];
        }

        return token;
    }

    private static void AddUniqueCatalogToken(List<string> list, string token)
    {
        if (!string.IsNullOrWhiteSpace(token) && !list.Contains(token, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(token);
        }
    }

    private static string? ExtractRouteFromEndpointId(string endpointId)
    {
        int space = endpointId.IndexOf(' ');
        return space > 0 && space + 1 < endpointId.Length
            ? endpointId[(space + 1)..].Trim()
            : endpointId;
    }

    private static string? ExtractTargetEntityIdFromEvidence(string? evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return null;
        }

        const string marker = "TargetEntityId=";
        int idx = evidence.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        int start = idx + marker.Length;
        int end = evidence.IndexOfAny([';', ','], start);
        string raw = end >= 0 ? evidence[start..end].Trim() : evidence[start..].Trim();
        return string.IsNullOrWhiteSpace(raw) || string.Equals(raw, "None", StringComparison.OrdinalIgnoreCase)
            ? null
            : raw;
    }

    private static List<MSecurityFinding> DeduplicateFindings(IEnumerable<MSecurityFinding> rawFindings)
    {
        List<MSecurityFinding> result = [];
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (MSecurityFinding finding in rawFindings)
        {
            string dedupKey = $"{finding.RuleId}|{finding.EndpointId}|{finding.LocationMember}|{finding.Message}";
            if (seenKeys.Add(dedupKey))
            {
                result.Add(finding);
            }
        }

        return result;
    }
}
