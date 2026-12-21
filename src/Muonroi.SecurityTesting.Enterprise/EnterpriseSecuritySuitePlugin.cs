using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;

namespace Muonroi.SecurityTesting.Enterprise;

/// <summary>
/// Commercial <see cref="ISecuritySuiteEnterprisePlugin"/> implementation coordinating license verification,
/// stateful 7-persona BOLA/BFLA/Mass-Assignment runtime attacks, IAST sink verification (<c>MSEC101</c>–<c>MSEC107</c>),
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
    public EnterpriseSecuritySuitePlugin(
        ISecurityEnterpriseLicenseGate licenseGate,
        StatefulCrudAttackRunner attackRunner,
        SecurityComplianceEvidenceExporter evidenceExporter,
        DbCommandTaintInterceptor dbInterceptor,
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        IMLog<EnterpriseSecuritySuitePlugin>? logger = null,
        ConcurrencyRaceConditionPack? raceConditionPack = null,
        PrivilegeEscalationAndImpersonationPack? privilegeEscalationPack = null,
        WorkflowStateMachineSkippingPack? workflowStateMachinePack = null)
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
    }

    /// <inheritdoc />
    public async Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(hostContext);
        MGuard.NotNull(graph);

        ILicenseGuard? hostLicenseGuard = hostContext.Services.GetService<ILicenseGuard>();
        _licenseGate.EnsureLicensed(hostLicenseGuard);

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
        int businessLogicProbesExecuted = 0;

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        if (cfg.EnableBusinessLogicScenarioPacks)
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

        string? evidencePackPath = null;
        string? evidencePackSha256 = null;

        if (cfg.ExportComplianceEvidencePack)
        {
            SecurityComplianceExportResult exportResult = await _evidenceExporter.ExportAsync(
                graph,
                allFindings,
                summary.PersonaProbesExecuted,
                summary.IastProbesExecuted,
                cancellationToken);

            evidencePackPath = exportResult.EvidencePackFilePath;
            evidencePackSha256 = exportResult.EvidencePackSha256;
        }

        hostContext.Properties["Muonroi.EnterpriseSecurity.PersonaProbesExecuted"] = summary.PersonaProbesExecuted;
        hostContext.Properties["Muonroi.EnterpriseSecurity.IastProbesExecuted"] = summary.IastProbesExecuted;
        hostContext.Properties["Muonroi.EnterpriseSecurity.BusinessLogicProbesExecuted"] = businessLogicProbesExecuted;
        hostContext.Properties["Muonroi.EnterpriseSecurity.FindingCount"] = allFindings.Count;
        hostContext.Properties["Muonroi.EnterpriseSecurity.EvidencePackFilePath"] = evidencePackPath;
        hostContext.Properties["Muonroi.EnterpriseSecurity.EvidencePackSha256"] = evidencePackSha256;

        _logger?.Info(
            "[EnterpriseSecuritySuitePlugin] Completed Enterprise audit for '{ApplicationName}': Endpoints={Endpoints}, PersonaProbes={PersonaProbes}, IastProbes={IastProbes}, BusinessLogicProbes={BusinessLogicProbes}, Findings={Findings}",
            graph.ApplicationName,
            graph.Endpoints.Count,
            summary.PersonaProbesExecuted,
            summary.IastProbesExecuted,
            businessLogicProbesExecuted,
            allFindings.Count);

        return new MSecurityEnterpriseRunResult
        {
            Findings = allFindings,
            PersonaProbesExecuted = summary.PersonaProbesExecuted,
            IastProbesExecuted = summary.IastProbesExecuted,
            BusinessLogicProbesExecuted = businessLogicProbesExecuted,
            EvidencePackFilePath = evidencePackPath,
            EvidencePackSha256 = evidencePackSha256
        };
    }
}
