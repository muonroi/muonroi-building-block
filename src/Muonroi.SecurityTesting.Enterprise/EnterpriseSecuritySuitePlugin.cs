using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Iast.Probes;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;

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
    private readonly IMLog<EnterpriseSecuritySuitePlugin>? _logger;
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
        IMLog<EnterpriseSecuritySuitePlugin>? logger = null,
        ConcurrencyRaceConditionPack? raceConditionPack = null,
        PrivilegeEscalationAndImpersonationPack? privilegeEscalationPack = null,
        WorkflowStateMachineSkippingPack? workflowStateMachinePack = null,
        ExpressionAndTemplateInjectionProbe? expressionInjectionProbe = null,
        FileUploadPathTraversalProbe? fileUploadPathTraversalProbe = null,
        PdfAndHtmlRenderingSsrfProbe? pdfAndHtmlRenderingSsrfProbe = null)
    {
        _licenseGate = MGuard.NotNull(licenseGate);
        _attackRunner = MGuard.NotNull(attackRunner);
        _evidenceExporter = MGuard.NotNull(evidenceExporter);
        _dbInterceptor = MGuard.NotNull(dbInterceptor);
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
        MGuard.NotNull(hostContext);
        MGuard.NotNull(graph);

        IServiceScopeFactory? scopeFactory = hostContext.Services.GetService<IServiceScopeFactory>();
        if (scopeFactory is not null)
        {
            using IServiceScope licenseScope = scopeFactory.CreateScope();
            ILicenseGuard? hostLicenseGuard = licenseScope.ServiceProvider.GetService<ILicenseGuard>();
            _licenseGate.EnsureLicensed(hostLicenseGuard);
        }
        else
        {
            ILicenseGuard? hostLicenseGuard = hostContext.Services.GetService<ILicenseGuard>();
            _licenseGate.EnsureLicensed(hostLicenseGuard);
        }

        // Ensure the global EF Core DiagnosticListener bridge is active even if DbContexts were registered without explicit interceptor wiring.
        using EfDiagnosticTaintBridge diagnosticBridge = new(_dbInterceptor);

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

        EnterpriseSecurityAuditOptions cfg = _options.Value;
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
                }
            }
        }

        List<MSecurityFinding> deduplicatedFindings = DeduplicateFindings(allFindings);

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
    public async Task<(string? EvidencePackFilePath, string? EvidencePackSha256)> FinalizeEvidencePackAsync(
        MSecurityAuditReport report,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(report);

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
