using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.BackgroundJobs.Abstractions;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Compliance;
using Muonroi.Logging.Abstractions;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.SecurityTesting.Enterprise;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using NSubstitute;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class SecurityComplianceAndAutoWireTests
{
    [Fact]
    public async Task ExportAsync_GeneratesHashChainedEvidencePack_AndDetectsTampering()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-sec-evidence-{Guid.NewGuid():N}");
        try
        {
            IMComplianceExportService auxiliaryExport = Substitute.For<IMComplianceExportService>();
            auxiliaryExport.IsEnabled.Returns(true);
            auxiliaryExport.ExportAsync(Arg.Any<CancellationToken>()).Returns(new MComplianceExportRunResult
            {
                IsEnabled = true
            });

            SecurityComplianceEvidenceExporter exporter = new(
                Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
                {
                    EvidenceOutputDirectory = tempDir
                }),
                licenseConfigs: null,
                complianceExportService: auxiliaryExport);

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "PaymentsApi",
                Endpoints =
                [
                    new MApiSecurityEndpointNode { EndpointId = "GET /api/v1/payments/{id}" },
                    new MApiSecurityEndpointNode { EndpointId = "POST /api/v1/payments" }
                ]
            };

            List<MSecurityFinding> findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC103,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-639",
                    EndpointId = "GET /api/v1/payments/{id}",
                    Message = "Cross-tenant BOLA detected.",
                    Evidence = "TenantB accessed TenantA entity.",
                    IsRuntimeFinding = true
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC105,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A05:2025",
                    CweId = "CWE-89",
                    EndpointId = "GET /api/v1/payments/{id}",
                    Message = "SQL taint sink hit.",
                    Evidence = "SELECT * FROM Payments WHERE Note = '__MUONROI_TAINT_q__'",
                    IsRuntimeFinding = true
                }
            ];

            SecurityComplianceExportResult result = await exporter.ExportAsync(
                graph,
                findings,
                personaProbesExecuted: 14,
                iastProbesExecuted: 6);

            Assert.Equal(1, auxiliaryExport.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IMComplianceExportService.ExportAsync)));
            Assert.True(File.Exists(result.EvidencePackFilePath));
            Assert.StartsWith("evidence-pack-security-", Path.GetFileName(result.EvidencePackFilePath), StringComparison.Ordinal);
            Assert.Equal(64, result.EvidencePackSha256.Length);
            Assert.Equal(2, result.Pack.Records.Count);
            Assert.Equal(SecurityComplianceEvidenceExporter.GenesisHash, result.Pack.Records[0].PreviousHash);
            Assert.Equal(result.Pack.Records[0].RecordHash, result.Pack.Records[1].PreviousHash);
            Assert.Equal(result.Pack.Records[1].RecordHash, result.Pack.ChainHeadHash);

            bool validBeforeTamper = SecurityComplianceEvidenceExporter.VerifyEvidencePack(
                result.EvidencePackFilePath,
                out string? errorBefore);
            Assert.True(validBeforeTamper, errorBefore);
            Assert.Null(errorBefore);

            // Tamper with a finding message on disk and prove SHA-256 chain verification catches it.
            string rawJson = await File.ReadAllTextAsync(result.EvidencePackFilePath, Encoding.UTF8);
            string tamperedJson = rawJson.Replace("Cross-tenant BOLA detected.", "Altered message!", StringComparison.Ordinal);
            await File.WriteAllTextAsync(result.EvidencePackFilePath, tamperedJson, Encoding.UTF8);

            bool validAfterTamper = SecurityComplianceEvidenceExporter.VerifyEvidencePack(
                result.EvidencePackFilePath,
                out string? errorAfter);
            Assert.False(validAfterTamper);
            Assert.NotNull(errorAfter);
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
    public async Task ExportAsync_WithZeroFindings_AnchorsChainHeadToGenesisAndVerifies()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-sec-clean-{Guid.NewGuid():N}");
        try
        {
            SecurityComplianceEvidenceExporter exporter = new(
                Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions { EvidenceOutputDirectory = tempDir }));

            MApiSecurityGraph graph = new() { ApplicationName = "CleanApp" };
            SecurityComplianceExportResult result = await exporter.ExportAsync(graph, findings: [], 5, 3);

            Assert.Empty(result.Pack.Records);
            Assert.Equal(SecurityComplianceEvidenceExporter.GenesisHash, result.Pack.ChainHeadHash);
            Assert.True(SecurityComplianceEvidenceExporter.VerifyEvidencePack(result.EvidencePackFilePath, out _));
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
    public void EnterpriseSecurityAutoWire_TryConfigureServices_IsIdempotentAndRegistersAllSpies()
    {
        ServiceCollection services = new();
        EnterpriseSecurityAutoWire.TryConfigureServices(services);
        int countAfterFirst = services.Count;

        EnterpriseSecurityAutoWire.TryConfigureServices(services);
        int countAfterSecond = services.Count;

        Assert.Equal(countAfterFirst, countAfterSecond);

        using ServiceProvider sp = services.BuildServiceProvider();
        Assert.IsType<EnterpriseSecuritySuitePlugin>(sp.GetRequiredService<ISecuritySuiteEnterprisePlugin>());
        Assert.True(EnterpriseDynamicSpyBridge.IsInterceptedLogWriterProxy(sp.GetRequiredService<IInterceptedLogWriter>()));
        Assert.NotNull(sp.GetRequiredService<SensitiveLeakLogSpy>());
        Assert.True(EnterpriseDynamicSpyBridge.IsTraceSessionStoreProxy(sp.GetRequiredService<ITraceSessionStore>()));
        Assert.NotNull(sp.GetRequiredService<SensitiveLeakTraceStoreSpy>());
        Assert.True(EnterpriseDynamicSpyBridge.IsBackgroundJobProxy(sp.GetRequiredService<IBackgroundJobScheduler>()));
        Assert.NotNull(sp.GetRequiredService<InMemoryBackgroundJobSpy>());
        Assert.NotNull(sp.GetRequiredService<DbCommandTaintInterceptor>());
        Assert.NotNull(sp.GetRequiredService<SsrfHttpSpyStore>());
        Assert.NotNull(sp.GetRequiredService<InMemoryMessageRouterSpy>());
        Assert.NotEmpty(sp.GetServices<IMessageRouter<SampleAuditMessage>>());
    }

    private sealed record SampleAuditMessage(string Id);
}
