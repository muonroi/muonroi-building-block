using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise;

/// <summary>
/// Commercial <see cref="ISecuritySuiteEnterprisePlugin"/> implementation coordinating license verification,
/// stateful 7-persona BOLA/BFLA/Mass-Assignment runtime attacks, IAST sink verification (<c>MSEC101</c>–<c>MSEC107</c>),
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

    /// <summary>
    /// Initializes a new instance of the <see cref="EnterpriseSecuritySuitePlugin"/> class.
    /// </summary>
    /// <param name="licenseGate">Commercial <c>security.runtime_audit</c> license feature gate.</param>
    /// <param name="attackRunner">Stateful CRUD, BOLA/BFLA, Mass Assignment, and IAST attack runner.</param>
    /// <param name="evidenceExporter">Tamper-evident SHA-256 compliance evidence pack exporter.</param>
    /// <param name="dbInterceptor">EF Core SQL command taint interceptor.</param>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public EnterpriseSecuritySuitePlugin(
        ISecurityEnterpriseLicenseGate licenseGate,
        StatefulCrudAttackRunner attackRunner,
        SecurityComplianceEvidenceExporter evidenceExporter,
        DbCommandTaintInterceptor dbInterceptor,
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        IMLog<EnterpriseSecuritySuitePlugin>? logger = null)
    {
        _licenseGate = MGuard.NotNull(licenseGate);
        _attackRunner = MGuard.NotNull(attackRunner);
        _evidenceExporter = MGuard.NotNull(evidenceExporter);
        _dbInterceptor = MGuard.NotNull(dbInterceptor);
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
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

        string? evidencePackPath = null;
        string? evidencePackSha256 = null;

        if (_options.Value.ExportComplianceEvidencePack)
        {
            SecurityComplianceExportResult exportResult = await _evidenceExporter.ExportAsync(
                graph,
                summary.Findings,
                summary.PersonaProbesExecuted,
                summary.IastProbesExecuted,
                cancellationToken);

            evidencePackPath = exportResult.EvidencePackFilePath;
            evidencePackSha256 = exportResult.EvidencePackSha256;
        }

        hostContext.Properties["Muonroi.EnterpriseSecurity.PersonaProbesExecuted"] = summary.PersonaProbesExecuted;
        hostContext.Properties["Muonroi.EnterpriseSecurity.IastProbesExecuted"] = summary.IastProbesExecuted;
        hostContext.Properties["Muonroi.EnterpriseSecurity.FindingCount"] = summary.Findings.Count;
        hostContext.Properties["Muonroi.EnterpriseSecurity.EvidencePackFilePath"] = evidencePackPath;
        hostContext.Properties["Muonroi.EnterpriseSecurity.EvidencePackSha256"] = evidencePackSha256;

        _logger?.Info(
            "[EnterpriseSecuritySuitePlugin] Completed Enterprise audit for '{ApplicationName}': Endpoints={Endpoints}, PersonaProbes={PersonaProbes}, IastProbes={IastProbes}, Findings={Findings}",
            graph.ApplicationName,
            graph.Endpoints.Count,
            summary.PersonaProbesExecuted,
            summary.IastProbesExecuted,
            summary.Findings.Count);

        return new MSecurityEnterpriseRunResult
        {
            Findings = summary.Findings,
            PersonaProbesExecuted = summary.PersonaProbesExecuted,
            IastProbesExecuted = summary.IastProbesExecuted,
            EvidencePackFilePath = evidencePackPath,
            EvidencePackSha256 = evidencePackSha256
        };
    }
}
