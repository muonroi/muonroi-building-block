using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.StaticAudit;
using Muonroi.SecurityTesting.Tests.Fixtures;

namespace Muonroi.SecurityTesting.Tests;

public sealed class StaticPolicyAndBaselineTests
{
    [Fact]
    public void StaticPolicyAuditor_Emits_MSEC001_MSEC002_MSEC003_And_Avoids_FalsePositives_On_MuonroiPermissions()
    {
        using MuonroiSecurityWebAppFactory<TestSecurityAppStartup> factory = new();
        IApiAnatomyScanner scanner = factory.Services.GetRequiredService<IApiAnatomyScanner>();
        StaticPolicyAuditor auditor = factory.Services.GetRequiredService<StaticPolicyAuditor>();

        MApiSecurityGraph graph = scanner.Scan(factory.Services);
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        // MSEC001 triggered on unprotected controller AND [AllowAnonymous] without [MPublicEndpoint]
        // (Precision Class 1: static absence of [Authorize] is capped at Medium without runtime proof).
        findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC001
            && f.EndpointId == "GET /api/invoices"
            && f.Severity == MSecuritySeverity.Medium
            && f.OwaspApiCategory == "API5:2023"
            && f.OwaspTop10Category == "A01:2025"
            && f.CweId == "CWE-306");

        findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC001
            && f.EndpointId == "GET /api/anon-leak");

        // NO MSEC001 on [MPublicEndpoint], [Permission<TestPermission>], [AuthorizePermission], or Mediator [MAuthorize]
        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC001 && f.EndpointId == "GET /api/health");
        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC001 && f.EndpointId == "POST /api/protected-orders/bitmask");
        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC001 && f.EndpointId == "POST /api/protected-orders/string-perm");
        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC001 && f.EndpointId == "POST /api/audit/export");

        // MSEC002 triggered on direct MEntity binding and unredacted sensitive entity response
        findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC002
            && f.EndpointId == "POST /api/direct-orders"
            && f.Severity == MSecuritySeverity.High
            && f.OwaspApiCategory == "API3:2023"
            && f.OwaspTop10Category == "A01:2025"
            && f.CweId == "CWE-915");

        findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC002
            && f.EndpointId == "GET /api/direct-orders/{id:guid}");

        // Static MSEC003 triggered on DTO MaxLength(500) vs EF MaxLength(50) AND unvalidated pagination params
        findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && !f.IsRuntimeFinding
            && f.Severity == MSecuritySeverity.Medium
            && f.EndpointId == "POST /api/orders"
            && f.LocationMember == nameof(CreateOrderDto.CustomerCode)
            && f.OwaspApiCategory == "API4:2023"
            && f.OwaspTop10Category == "A10:2025"
            && f.CweId == "CWE-20");

        findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && !f.IsRuntimeFinding
            && f.EndpointId == "GET /api/orders"
            && f.LocationMember == "pageSize");
    }

    [Fact]
    public async Task SecurityBaselineStore_Suppresses_MSEC002_But_Rejects_MSEC001_Runtime_MSEC003_And_Enterprise_Rules()
    {
        SecurityBaselineStore store = new();
        string tempDir = Path.Combine(Path.GetTempPath(), "muonroi-sec-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string validBaselinePath = Path.Combine(tempDir, "security-baseline.json");

            MSecurityFinding msec002Finding = new()
            {
                RuleId = MSecurityRuleIds.MSEC002,
                Severity = MSecuritySeverity.High,
                EndpointId = "POST /api/direct-orders",
                LocationMember = "CreateDirect",
                Message = "Direct entity binding",
                IsRuntimeFinding = false
            };

            MSecurityFinding runtimeMsec003Finding = new()
            {
                RuleId = MSecurityRuleIds.MSEC003,
                Severity = MSecuritySeverity.High,
                EndpointId = "POST /api/direct-orders",
                LocationMember = "CreateDirect",
                Message = "Live 500 crash",
                IsRuntimeFinding = true
            };

            // 1. Saving & loading MSEC002 succeeds and suppresses ONLY eligible static finding
            await store.SaveAsync(validBaselinePath, [msec002Finding], "Tracked under SEC-402 migration");
            SecurityBaselineDocument loaded = await store.LoadAsync(validBaselinePath);

            // Even if a static MSEC003 entry exists for the same endpoint/member, a runtime MSEC003 is NEVER suppressed
            loaded.Entries.Add(new SecurityBaselineEntry
            {
                RuleId = MSecurityRuleIds.MSEC003,
                EndpointId = "POST /api/direct-orders",
                LocationMember = "CreateDirect",
                Justification = "Static drift only"
            });

            List<MSecurityFinding> evaluated = [msec002Finding, runtimeMsec003Finding];
            store.ApplyBaseline(evaluated, loaded);

            msec002Finding.IsSuppressedByBaseline.Should().BeTrue();
            runtimeMsec003Finding.IsSuppressedByBaseline.Should().BeFalse();

            // 2. Attempting to baseline MSEC001 throws InvalidOperationException via MGuard
            MSecurityFinding msec001Finding = new()
            {
                RuleId = MSecurityRuleIds.MSEC001,
                Severity = MSecuritySeverity.Critical,
                EndpointId = "GET /api/invoices",
                LocationMember = "GetOpenInvoices"
            };

            Func<Task> saveMsec001 = () => store.SaveAsync(validBaselinePath, [msec001Finding], "Attempted bypass");
            await saveMsec001.Should().ThrowAsync<InvalidOperationException>();

            // 3. Attempting to baseline runtime MSEC003 throws InvalidOperationException
            Func<Task> saveRuntimeMsec003 = () => store.SaveAsync(validBaselinePath, [runtimeMsec003Finding], "Attempted crash suppression");
            await saveRuntimeMsec003.Should().ThrowAsync<InvalidOperationException>();

            // 4. Maliciously hand-edited JSON containing MSEC001 or MSEC103 is rejected on Load/Parse
            const string forgedMsec001Json = """
                {
                  "version": "1.0",
                  "entries": [
                    {
                      "ruleId": "MSEC001",
                      "endpointId": "GET /api/invoices",
                      "locationMember": "GetOpenInvoices",
                      "justification": "Forged suppression"
                    }
                  ]
                }
                """;
            Action parseMsec001 = () => store.ParseAndValidate(forgedMsec001Json);
            parseMsec001.Should().Throw<InvalidOperationException>();

            const string forgedEnterpriseBolaJson = """
                {
                  "version": "1.0",
                  "entries": [
                    {
                      "ruleId": "MSEC103",
                      "endpointId": "GET /api/orders/{id}",
                      "justification": "Forged BOLA suppression"
                    }
                  ]
                }
                """;
            Action parseMsec103 = () => store.ParseAndValidate(forgedEnterpriseBolaJson);
            parseMsec103.Should().Throw<InvalidOperationException>();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
