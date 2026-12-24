using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Tests.Fixtures;

namespace Muonroi.SecurityTesting.Tests;

public sealed class RuntimeBoundaryAndSandboxTests
{
    [Fact]
    public async Task Orchestrator_Detects_Both_Static_Drift_And_Runtime_500_Crash_MSEC003_Including_Sqlite_MaxLength_Crash()
    {
        string tempSarif = Path.Combine(Path.GetTempPath(), $"muonroi-audit-{Guid.NewGuid():N}.sarif.json");

        try
        {
            MuonroiSecurityTestOptions options = new()
            {
                DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
                SarifOutputPath = tempSarif,
                MaxBoundaryMutationsPerEndpoint = 40
            };

            await using MuonroiSecurityWebAppFactory<TestSecurityAppStartup> factory = new(options);
            SecurityAuditOrchestrator orchestrator = factory.Services.GetRequiredService<SecurityAuditOrchestrator>();

            MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

            report.HasBlockingFailures.Should().BeTrue();
            report.Coverage.TotalEndpoints.Should().BeGreaterThanOrEqualTo(8);
            report.Coverage.BoundaryMutationsExecuted.Should().BeGreaterThan(0);
            report.Coverage.UnhandledServerErrors.Should().BeGreaterThan(0);

            // Runtime MSEC003 triggered by ?pageSize=-5 returning HTTP 500 on GET /api/orders
            MSecurityFinding paginationCrash = report.Findings.Single(f =>
                f.RuleId == MSecurityRuleIds.MSEC003
                && f.IsRuntimeFinding
                && f.EndpointId == "GET /api/orders"
                && f.LocationMember == "pageSize");

            paginationCrash.Severity.Should().Be(MSecuritySeverity.Medium);
            paginationCrash.IsSuppressedByBaseline.Should().BeFalse();
            paginationCrash.Evidence.Should().Contain("pageSize=-5");
            MSecurityRuleIds.CanBeBaselined(paginationCrash.RuleId, paginationCrash.IsRuntimeFinding).Should().BeFalse();

            // Static MSEC003 also present for CustomerCode MaxLength(500) vs DB MaxLength(50)
            report.Findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC003
                && !f.IsRuntimeFinding
                && f.EndpointId == "POST /api/orders"
                && f.LocationMember == nameof(CreateOrderDto.CustomerCode));

            File.Exists(tempSarif).Should().BeTrue();
        }
        finally
        {
            if (File.Exists(tempSarif))
            {
                File.Delete(tempSarif);
            }
        }
    }

    [Fact]
    public async Task SandboxSpies_Intercept_Outbound_Http_MessageRouter_BackgroundJobs_And_DistributedCache()
    {
        await using MuonroiSecurityWebAppFactory<TestSecurityAppStartup> factory = new();
        using HttpClient client = factory.CreateSecurityClient();

        using HttpResponseMessage response = await client.PostAsync("/api/sandbox/trigger", content: null);
        response.IsSuccessStatusCode.Should().BeTrue();

        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("outboundStatusCode").GetInt32().Should().Be(502);
        body.GetProperty("jobId").GetString().Should().Be("sandbox-job-1");
        body.GetProperty("cachedJob").GetString().Should().Be("sandbox-job-1");

        // Outbound HTTP URI recorded in both spy & ISecurityTestHostContext.Properties
        factory.OutboundHttpSpy.AttemptedUris
            .Should().ContainSingle(u => u.Host == "external-ssrf-probe.example.invalid");

        IReadOnlyList<Uri>? urisFromProps = factory.Properties[SandboxPropertyKeys.OutboundHttpUris] as IReadOnlyList<Uri>;
        urisFromProps.Should().NotBeNull();
        urisFromProps!.Should().ContainSingle(u => u.AbsoluteUri == "https://external-ssrf-probe.example.invalid/metadata");

        // Message router spy recorded OrderCreatedTestMessage
        factory.MessageRouterSpy.RoutedMessages.Should().ContainSingle(m =>
            m.TenantId == "tenant-alpha"
            && m.CorrelationId == "corr-security-test-001");

        // Background job spy recorded Enqueue<ITestNotificationJob>
        factory.BackgroundJobSpy.ScheduledJobs.Should().ContainSingle(j =>
            j.JobId == "sandbox-job-1"
            && j.Operation == "Enqueue");
    }

    [Fact]
    public async Task MuonroiSecuritySuiteBase_Merges_Optional_Enterprise_Plugin_Findings_And_EvidencePack()
    {
        await using CustomSuiteWithStubEnterprisePlugin suite = new();

        MSecurityAuditReport report = await suite.ExecuteSecurityAuditAsync();

        report.Coverage.PersonaProbesExecuted.Should().Be(14);
        report.Coverage.IastProbesExecuted.Should().Be(6);
        report.EvidencePackFilePath.Should().Be("artifacts/compliance-pack.zip");
        report.EvidencePackSha256.Should().Be("abc123sha256");
        report.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC103 && f.IsRuntimeFinding);
    }

    private sealed class CustomSuiteWithStubEnterprisePlugin : MuonroiSecuritySuiteBase<TestSecurityAppStartup>
    {
        protected override void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
        {
            options.EnableBoundaryValidationRunner = false;
            options.EnableBuiltInSinkProbes = false;
            options.EnableEnterprisePluginIfRegistered = true;
        }

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddSingleton<ISecuritySuiteEnterprisePlugin, StubEnterprisePlugin>();
        }
    }

    private sealed class StubEnterprisePlugin : ISecuritySuiteEnterprisePlugin
    {
        public Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
            ISecurityTestHostContext hostContext,
            MApiSecurityGraph graph,
            CancellationToken cancellationToken = default)
        {
            MSecurityEnterpriseRunResult result = new()
            {
                PersonaProbesExecuted = 14,
                IastProbesExecuted = 6,
                EvidencePackFilePath = "artifacts/compliance-pack.zip",
                EvidencePackSha256 = "abc123sha256",
                Findings =
                [
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC103,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-639",
                        EndpointId = "GET /api/protected-orders/{orderId:guid}",
                        LocationType = typeof(ProtectedPermissionsController).FullName,
                        LocationMember = nameof(ProtectedPermissionsController.GetOwnedOrder),
                        Message = "Simulated cross-tenant BOLA finding from Enterprise plugin",
                        IsRuntimeFinding = true
                    }
                ]
            };

            return Task.FromResult(result);
        }
    }
}
