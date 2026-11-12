using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests.GoldenCorpus;

public sealed class GoldenCorpusVerificationTests
{
    private static readonly string[] AllElevenCanonicalRules =
    [
        MSecurityRuleIds.MSEC001,
        MSecurityRuleIds.MSEC002,
        MSecurityRuleIds.MSEC003,
        MSecurityRuleIds.MSEC004,
        MSecurityRuleIds.MSEC101,
        MSecurityRuleIds.MSEC102,
        MSecurityRuleIds.MSEC103,
        MSecurityRuleIds.MSEC104,
        MSecurityRuleIds.MSEC105,
        MSecurityRuleIds.MSEC106,
        MSecurityRuleIds.MSEC107
    ];

    [Fact]
    public async Task VulnerableGoldenCorpus_UnifiedPipeline_DetectsAll11Rules_MissedEqualsZero_AndExportsSarifAndVerifiedEvidencePack()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-golden-vuln-{Guid.NewGuid():N}");
        string sarifPath = Path.Combine(tempDir, "vulnerable-corpus.sarif.json");
        string evidenceDir = Path.Combine(tempDir, "evidence");

        try
        {
            await using VulnerableGoldenCorpusSuite suite = new(sarifPath, evidenceDir);

            MSecurityAuditReport report = await suite.ExecuteSecurityAuditAsync();

            report.HasBlockingFailures.Should().BeTrue();
            report.Coverage.TotalEndpoints.Should().BeGreaterThanOrEqualTo(11);
            report.Coverage.BoundaryMutationsExecuted.Should().BeGreaterThan(0);
            report.Coverage.UnhandledServerErrors.Should().BeGreaterThan(0);
            report.Coverage.PersonaProbesExecuted.Should().BeGreaterThan(0);
            report.Coverage.IastProbesExecuted.Should().BeGreaterThan(0);

            // 1. Assert MISSED == 0 across all 11 OSS + Enterprise rules (MSEC001-MSEC004 & MSEC101-MSEC107).
            HashSet<string> detectedRuleIds = report.Findings
                .Select(static f => f.RuleId)
                .ToHashSet(StringComparer.Ordinal);

            string[] missedRules = AllElevenCanonicalRules
                .Where(rule => !detectedRuleIds.Contains(rule))
                .ToArray();

            missedRules.Should().BeEmpty("every canonical rule MSEC001-MSEC004 and MSEC101-MSEC107 must be detected (MISSED == 0)");

            // Verify nuanced dual-mode archetypes within the corpus:
            // - MSEC002: both direct entity binding AND direct [MTraceSensitive] entity exposure
            report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC002 && f.Message.Contains("binds a domain MEntity", StringComparison.Ordinal));
            report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC002 && f.Message.Contains("directly returns domain entity", StringComparison.Ordinal));

            // - MSEC003: both static DTO/DB drift AND runtime HTTP 500 pagination crash
            report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC003 && !f.IsRuntimeFinding);
            report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.IsRuntimeFinding);

            // - MSEC102: both direct missing permission 200 OK AND side-effect message/job leak before 403
            report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == "POST /api/corpus/vuln/admin/override");
            report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == "POST /api/corpus/vuln/admin/payouts");

            // - MSEC103: both Cross-Tenant BOLA AND [MOwnerScoped] Intra-Tenant BOLA
            report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Message.Contains("Cross-Tenant BOLA", StringComparison.Ordinal));
            report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Message.Contains("Intra-Tenant Owner BOLA", StringComparison.Ordinal));

            // 2. Assert OSS sandbox spies on MuonroiSecurityWebAppFactory also mirrored Enterprise outbound HTTP, message, and job events.
            suite.ExposedFactory.OutboundHttpSpy.AttemptedUris.Should().NotBeEmpty();
            suite.ExposedFactory.MessageRouterSpy.RoutedMessages.Should().NotBeEmpty();
            suite.ExposedFactory.BackgroundJobSpy.ScheduledJobs.Should().NotBeEmpty();

            // 3. Assert SARIF v2.1.0 file contains all 11 rule IDs with OWASP API 2023 + OWASP Top 10:2025 + CWE tags.
            File.Exists(sarifPath).Should().BeTrue();
            using JsonDocument sarifDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sarifPath));
            JsonElement root = sarifDoc.RootElement;
            root.GetProperty("version").GetString().Should().Be("2.1.0");

            JsonElement run = root.GetProperty("runs")[0];
            JsonElement rulesArray = run.GetProperty("tool").GetProperty("driver").GetProperty("rules");
            JsonElement resultsArray = run.GetProperty("results");

            Dictionary<string, JsonElement> sarifRulesById = rulesArray
                .EnumerateArray()
                .ToDictionary(r => r.GetProperty("id").GetString()!, StringComparer.Ordinal);

            HashSet<string> sarifResultRuleIds = resultsArray
                .EnumerateArray()
                .Select(r => r.GetProperty("ruleId").GetString()!)
                .ToHashSet(StringComparer.Ordinal);

            foreach (string ruleId in AllElevenCanonicalRules)
            {
                sarifRulesById.Should().ContainKey(ruleId);
                JsonElement ruleProps = sarifRulesById[ruleId].GetProperty("properties");
                ruleProps.GetProperty("owaspApi2023").GetString().Should().NotBeNullOrWhiteSpace();
                ruleProps.GetProperty("owaspTop10_2025").GetString().Should().NotBeNullOrWhiteSpace();
                ruleProps.GetProperty("cwe").GetString().Should().StartWith("CWE-");

                sarifResultRuleIds.Should().Contain(ruleId);
            }

            foreach (JsonElement sarifResult in resultsArray.EnumerateArray())
            {
                JsonElement resultProps = sarifResult.GetProperty("properties");
                resultProps.GetProperty("owaspApi2023").GetString().Should().NotBeNullOrWhiteSpace();
                resultProps.GetProperty("owaspTop10_2025").GetString().Should().NotBeNullOrWhiteSpace();
                resultProps.GetProperty("cwe").GetString().Should().StartWith("CWE-");
            }

            // 4. Assert Tamper-Evident SHA-256 Compliance Evidence Pack exists and passes cryptographic chain verification.
            report.EvidencePackFilePath.Should().NotBeNullOrWhiteSpace();
            File.Exists(report.EvidencePackFilePath!).Should().BeTrue();
            report.EvidencePackSha256.Should().NotBeNullOrWhiteSpace();
            report.EvidencePackSha256!.Length.Should().Be(64);

            bool packValid = SecurityComplianceEvidenceExporter.VerifyEvidencePack(
                report.EvidencePackFilePath!,
                out string? verifyError);
            packValid.Should().BeTrue(verifyError ?? "evidence pack hash chain must verify cleanly");
            verifyError.Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CompliantGoldenCorpus_UnifiedPipeline_ProducesZeroFindings_ExtraEqualsZero_AndPassesComplianceVerification()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-golden-safe-{Guid.NewGuid():N}");
        string sarifPath = Path.Combine(tempDir, "compliant-corpus.sarif.json");
        string evidenceDir = Path.Combine(tempDir, "evidence");

        try
        {
            await using CompliantGoldenCorpusSuite suite = new(sarifPath, evidenceDir);

            MSecurityAuditReport report = await suite.ExecuteSecurityAuditAsync();

            // Assert EXTRA == 0 (zero false positives across Static + Boundary Validation + 7-Persona + IAST).
            string diagnosticDump = string.Join(
                Environment.NewLine,
                report.Findings.Select(static f => $"[{f.RuleId}] ({f.EndpointId}) {f.Message} | Evidence={f.Evidence}"));

            report.Findings.Should().BeEmpty($"hardened compliant corpus must produce EXTRA == 0 findings, but got:{Environment.NewLine}{diagnosticDump}");
            report.HasBlockingFailures.Should().BeFalse();
            suite.VerifyZeroBlockingFindings(report);

            // Prove every pipeline stage actively probed the compliant host rather than skipping execution.
            report.Coverage.TotalEndpoints.Should().Be(6);
            report.Coverage.StaticAuditedEndpoints.Should().Be(6);
            report.Coverage.BoundaryMutationsExecuted.Should().BeGreaterThan(0);
            report.Coverage.UnhandledServerErrors.Should().Be(0);
            report.Coverage.PersonaProbesExecuted.Should().BeGreaterThan(0);
            report.Coverage.IastProbesExecuted.Should().BeGreaterThan(0);

            File.Exists(sarifPath).Should().BeTrue();
            using JsonDocument sarifDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sarifPath));
            sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("results").GetArrayLength().Should().Be(0);

            report.EvidencePackFilePath.Should().NotBeNullOrWhiteSpace();
            File.Exists(report.EvidencePackFilePath!).Should().BeTrue();
            bool packValid = SecurityComplianceEvidenceExporter.VerifyEvidencePack(
                report.EvidencePackFilePath!,
                out string? verifyError);
            packValid.Should().BeTrue(verifyError ?? "clean compliant evidence pack must anchor to GENESIS and verify");
            verifyError.Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExplicitEarlyAddEnterpriseInStartup_ReconcilesSpiesWithWebAppFactory_AndStillDetectsAll11Rules()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-golden-early-{Guid.NewGuid():N}");
        string sarifPath = Path.Combine(tempDir, "early-enterprise.sarif.json");
        string evidenceDir = Path.Combine(tempDir, "evidence");

        try
        {
            await using EarlyRegisteredEnterpriseSuite suite = new(sarifPath, evidenceDir);

            MSecurityAuditReport report = await suite.ExecuteSecurityAuditAsync();

            HashSet<string> detectedRuleIds = report.Findings
                .Select(static f => f.RuleId)
                .ToHashSet(StringComparer.Ordinal);

            AllElevenCanonicalRules
                .Where(rule => !detectedRuleIds.Contains(rule))
                .Should()
                .BeEmpty("explicit Startup.ConfigureServices AddMuonroiSecurityTestingEnterprise() must reconcile cleanly with MuonroiSecurityWebAppFactory");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class VulnerableGoldenCorpusSuite(string sarifPath, string evidenceDir)
        : MuonroiSecuritySuiteBase<VulnerableGoldenCorpusStartup>
    {
        public MuonroiSecurityWebAppFactory<VulnerableGoldenCorpusStartup> ExposedFactory => Factory;

        protected override void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
        {
            options.EnvironmentName = Environments.Production;
            options.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
            options.EnableBoundaryValidationRunner = true;
            options.EnableEnterprisePluginIfRegistered = true;
            options.SarifOutputPath = sarifPath;
        }

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.Configure<EnterpriseSecurityAuditOptions>(opts =>
            {
                opts.ExportComplianceEvidencePack = true;
                opts.EvidenceOutputDirectory = evidenceDir;
            });
        }
    }

    private sealed class CompliantGoldenCorpusSuite(string sarifPath, string evidenceDir)
        : MuonroiSecuritySuiteBase<CompliantGoldenCorpusStartup>
    {
        public void VerifyZeroBlockingFindings(MSecurityAuditReport report) =>
            AssertZeroBlockingFindings(report);

        protected override void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
        {
            options.EnvironmentName = Environments.Production;
            options.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
            options.EnableBoundaryValidationRunner = true;
            options.EnableEnterprisePluginIfRegistered = true;
            options.SarifOutputPath = sarifPath;
        }

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.Configure<EnterpriseSecurityAuditOptions>(opts =>
            {
                opts.ExportComplianceEvidencePack = true;
                opts.EvidenceOutputDirectory = evidenceDir;
            });
        }
    }

    private sealed class EarlyRegisteredEnterpriseSuite(string sarifPath, string evidenceDir)
        : MuonroiSecuritySuiteBase<ExplicitEarlyRegistrationVulnerableStartup>
    {
        protected override void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
        {
            options.EnvironmentName = Environments.Production;
            options.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
            options.EnableBoundaryValidationRunner = true;
            options.EnableEnterprisePluginIfRegistered = true;
            options.SarifOutputPath = sarifPath;
        }

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.Configure<EnterpriseSecurityAuditOptions>(opts =>
            {
                opts.ExportComplianceEvidencePack = true;
                opts.EvidenceOutputDirectory = evidenceDir;
            });
        }
    }
}
