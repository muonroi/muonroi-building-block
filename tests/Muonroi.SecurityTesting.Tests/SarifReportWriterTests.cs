using System.Text.Json;
using FluentAssertions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Reporting;

namespace Muonroi.SecurityTesting.Tests;

public sealed class SarifReportWriterTests
{
    [Fact]
    public void Serialize_Produces_Valid_Sarif_V2_1_0_With_Rules_LogicalLocations_And_Suppressions()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "SampleCommerce.Api"
            },
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = 4,
                StaticAuditedEndpoints = 4,
                BoundaryMutationsExecuted = 22
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC001,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-306",
                    EndpointId = "GET /api/invoices",
                    LocationType = "SampleCommerce.Api.Controllers.InvoicesController",
                    LocationMember = "GetAll",
                    Message = "Missing authentication metadata without [MPublicEndpoint].",
                    Evidence = "HasAuthorize=false",
                    IsRuntimeFinding = false,
                    IsSuppressedByBaseline = false
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC002,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API3:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-915",
                    EndpointId = "POST /api/direct-orders",
                    LocationType = "SampleCommerce.Api.Controllers.DirectOrdersController",
                    LocationMember = "Create",
                    Message = "Direct MEntity binding on HTTP boundary.",
                    IsRuntimeFinding = false,
                    IsSuppressedByBaseline = true
                }
            ]
        };

        SarifReportWriter writer = new();
        string sarifJson = writer.Serialize(report);

        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement root = doc.RootElement;

        root.GetProperty("$schema").GetString().Should().Be("https://json.schemastore.org/sarif-2.1.0.json");
        root.GetProperty("version").GetString().Should().Be("2.1.0");

        JsonElement run = root.GetProperty("runs")[0];
        JsonElement driver = run.GetProperty("tool").GetProperty("driver");
        driver.GetProperty("name").GetString().Should().Be("Muonroi.SecurityTesting");

        // Verify all 11 rule descriptors MSEC001..MSEC004 + MSEC101..MSEC107 are registered
        JsonElement rules = driver.GetProperty("rules");
        List<string> ruleIds = rules.EnumerateArray()
            .Select(r => r.GetProperty("id").GetString() ?? string.Empty)
            .ToList();

        ruleIds.Should().Contain(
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
        ]);

        JsonElement msec001Rule = rules.EnumerateArray().Single(r => r.GetProperty("id").GetString() == MSecurityRuleIds.MSEC001);
        msec001Rule.GetProperty("helpUri").GetString().Should().Contain("MSEC001");
        msec001Rule.GetProperty("properties").GetProperty("owaspApi2023").GetString().Should().Be("API5:2023");
        msec001Rule.GetProperty("properties").GetProperty("owaspTop10_2025").GetString().Should().Be("A01:2025");
        msec001Rule.GetProperty("properties").GetProperty("cwe").GetString().Should().Be("CWE-306");

        // Verify results, logicalLocations, and baseline suppressions
        JsonElement results = run.GetProperty("results");
        results.GetArrayLength().Should().Be(2);

        JsonElement unsuppressedResult = results[0];
        unsuppressedResult.GetProperty("ruleId").GetString().Should().Be(MSecurityRuleIds.MSEC001);
        unsuppressedResult.GetProperty("level").GetString().Should().Be("error");
        unsuppressedResult.TryGetProperty("suppressions", out _).Should().BeFalse();

        JsonElement logicalLocations = unsuppressedResult.GetProperty("locations")[0].GetProperty("logicalLocations");
        logicalLocations.EnumerateArray().Should().Contain(loc =>
            loc.GetProperty("fullyQualifiedName").GetString() == "SampleCommerce.Api.Controllers.InvoicesController.GetAll"
            && loc.GetProperty("kind").GetString() == "member");

        JsonElement suppressedResult = results[1];
        suppressedResult.GetProperty("ruleId").GetString().Should().Be(MSecurityRuleIds.MSEC002);
        suppressedResult.GetProperty("suppressions")[0].GetProperty("kind").GetString().Should().Be("external");
    }
}
