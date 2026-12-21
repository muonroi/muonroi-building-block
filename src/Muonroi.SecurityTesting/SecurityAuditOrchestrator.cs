using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting;

/// <summary>
/// Orchestrates end-to-end OSS and optional Enterprise security auditing across five phases:
/// anatomy scanning, static policy evaluation, baseline suppression, 1-at-a-time boundary mutation probing,
/// optional <see cref="ISecuritySuiteEnterprisePlugin"/> execution, and SARIF v2.1.0 report export.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityAuditOrchestrator
{
    private readonly IApiAnatomyScanner _scanner;
    private readonly StaticPolicyAuditor _staticAuditor;
    private readonly SecurityBaselineStore _baselineStore;
    private readonly ValidationCoverageRunner _validationRunner;
    private readonly SarifReportWriter _sarifWriter;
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
    public SecurityAuditOrchestrator(
        IApiAnatomyScanner? scanner = null,
        StaticPolicyAuditor? staticAuditor = null,
        SecurityBaselineStore? baselineStore = null,
        ValidationCoverageRunner? validationRunner = null,
        SarifReportWriter? sarifWriter = null,
        ILogger<SecurityAuditOrchestrator>? logger = null)
    {
        _scanner = scanner ?? new ApiAnatomyScanner();
        _staticAuditor = staticAuditor ?? new StaticPolicyAuditor();
        _baselineStore = baselineStore ?? new SecurityBaselineStore();
        _validationRunner = validationRunner ?? new ValidationCoverageRunner();
        _sarifWriter = sarifWriter ?? new SarifReportWriter();
        _logger = logger ?? NullLogger<SecurityAuditOrchestrator>.Instance;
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

        // 1. Extract 5-layer security anatomy graph
        MApiSecurityGraph graph = _scanner.Scan(hostContext.Services);

        // 2. Run OSS static OWASP policy gate (MSEC001 - MSEC004)
        List<MSecurityFinding> allFindings = [.. _staticAuditor.Audit(graph)];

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
        string? evidencePackPath = null;
        string? evidencePackSha256 = null;

        if (effectiveOptions.EnableEnterprisePluginIfRegistered)
        {
            ISecuritySuiteEnterprisePlugin? enterprisePlugin = hostContext.Services.GetService<ISecuritySuiteEnterprisePlugin>();
            if (enterprisePlugin is not null)
            {
                _logger.LogInformation(
                    "[SecurityAuditOrchestrator] Executing Enterprise security plugin {PluginType}.",
                    enterprisePlugin.GetType().FullName);

                MSecurityEnterpriseRunResult enterpriseResult = await enterprisePlugin
                    .ExecuteEnterpriseAuditAsync(hostContext, graph, cancellationToken)
                    .ConfigureAwait(false);

                allFindings.AddRange(enterpriseResult.Findings);
                personaProbesExecuted = enterpriseResult.PersonaProbesExecuted;
                iastProbesExecuted = enterpriseResult.IastProbesExecuted;
                evidencePackPath = enterpriseResult.EvidencePackFilePath;
                evidencePackSha256 = enterpriseResult.EvidencePackSha256;
            }
        }

        MSecurityAuditReport report = new()
        {
            Graph = graph,
            Findings = allFindings,
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = graph.Endpoints.Count,
                StaticAuditedEndpoints = graph.Endpoints.Count,
                BoundaryMutationsExecuted = boundaryMutationsExecuted,
                UnhandledServerErrors = unhandledServerErrors,
                PersonaProbesExecuted = personaProbesExecuted,
                IastProbesExecuted = iastProbesExecuted
            },
            EvidencePackFilePath = evidencePackPath,
            EvidencePackSha256 = evidencePackSha256
        };

        // 6. Export SARIF v2.1.0 report if requested
        if (!string.IsNullOrWhiteSpace(effectiveOptions.SarifOutputPath))
        {
            await _sarifWriter
                .WriteToFileAsync(report, effectiveOptions.SarifOutputPath, cancellationToken)
                .ConfigureAwait(false);
        }

        _logger.LogInformation(
            "[SecurityAuditOrchestrator] Completed security audit for {ApplicationName}: {TotalFindings} findings (Blocking={HasBlockingFailures}).",
            graph.ApplicationName,
            report.Findings.Count,
            report.HasBlockingFailures);

        return report;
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
    /// boundary coverage runner, SARIF v2.1.0 exporter, and <see cref="SecurityAuditOrchestrator"/>.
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
        services.TryAddSingleton<SecurityAuditOrchestrator>();

        return services;
    }
}
