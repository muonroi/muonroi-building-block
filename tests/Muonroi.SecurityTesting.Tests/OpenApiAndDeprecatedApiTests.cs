using System.Text.Json;
using FluentAssertions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.OpenApi;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

public sealed class OpenApiAndDeprecatedApiTests
{
    private const string OwaspCrApiSpec = """
    {
      "openapi": "3.0.3",
      "info": { "title": "OWASP crAPI Benchmark", "version": "1.0.0" },
      "components": {
        "securitySchemes": {
          "BearerAuth": { "type": "http", "scheme": "bearer" }
        },
        "schemas": {
          "MechanicReportRequest": {
            "type": "object",
            "properties": {
              "mechanic_api": { "type": "string", "format": "uri" },
              "callback_url": { "type": "string", "format": "uri" }
            }
          }
        }
      },
      "paths": {
        "/api/v1/health": {
          "get": { "summary": "Health check", "security": [], "responses": { "200": { "description": "OK" } } }
        },
        "/api/v2/vehicle/{vehicleId}/location": {
          "get": {
            "summary": "Vehicle GPS location",
            "security": [{ "BearerAuth": [] }],
            "parameters": [{ "name": "vehicleId", "in": "path", "required": true, "schema": { "type": "string" } }],
            "responses": { "200": { "description": "OK" } }
          }
        },
        "/api/shop/products": {
          "get": {
            "summary": "List shop products",
            "security": [{ "BearerAuth": [] }],
            "parameters": [{ "name": "limit", "in": "query", "schema": { "type": "integer" } }],
            "responses": { "200": { "description": "OK" } }
          }
        },
        "/api/v2/admin/videos/{videoId}": {
          "delete": {
            "summary": "Admin delete video",
            "security": [{ "BearerAuth": [] }],
            "parameters": [{ "name": "videoId", "in": "path", "required": true, "schema": { "type": "string" } }],
            "responses": { "200": { "description": "OK" } }
          }
        },
        "/api/shop/orders/return_order": {
          "post": {
            "summary": "Return order for refund",
            "security": [{ "BearerAuth": [] }],
            "requestBody": {
              "content": { "application/json": { "schema": { "type": "object", "properties": { "order_id": { "type": "integer" }, "quantity": { "type": "integer" } } } } }
            },
            "responses": { "200": { "description": "OK" } }
          }
        },
        "/api/mechanic/receive_report": {
          "post": {
            "summary": "Contact mechanic callback via $ref schema",
            "security": [{ "BearerAuth": [] }],
            "requestBody": {
              "content": { "application/json": { "schema": { "$ref": "#/components/schemas/MechanicReportRequest" } } }
            },
            "responses": { "200": { "description": "OK" } }
          }
        },
        "/api/v2/user/videos/{videoId}": {
          "put": {
            "summary": "Update user video metadata",
            "security": [{ "BearerAuth": [] }],
            "parameters": [{ "name": "videoId", "in": "path", "required": true, "schema": { "type": "string" } }],
            "requestBody": {
              "content": {
                "application/json": {
                  "schema": {
                    "type": "object",
                    "properties": {
                      "videoName": { "type": "string" },
                      "role": { "type": "string" },
                      "isAdmin": { "type": "boolean" }
                    }
                  }
                }
              }
            },
            "responses": { "200": { "description": "OK" } }
          }
        },
        "/api/shop/apply_coupon": {
          "post": {
            "summary": "Apply discount coupon",
            "security": [{ "BearerAuth": [] }],
            "requestBody": {
              "content": {
                "application/json": {
                  "schema": {
                    "type": "object",
                    "properties": {
                      "coupon_code": { "type": "string" },
                      "amount": { "type": "number" }
                    }
                  }
                }
              }
            },
            "responses": { "200": { "description": "OK" } }
          }
        },
        "/api/auth/v2.7/user/login": {
          "post": {
            "summary": "Legacy login endpoint",
            "deprecated": true,
            "requestBody": {
              "content": {
                "application/json": {
                  "schema": {
                    "type": "object",
                    "properties": {
                      "email": { "type": "string", "maxLength": 120 },
                      "password": { "type": "string", "maxLength": 128 }
                    }
                  }
                }
              }
            },
            "responses": { "200": { "description": "OK" } }
          }
        },
        "/api/auth/v2/check-otp": {
          "post": {
            "summary": "Verify 4-digit OTP",
            "requestBody": {
              "content": {
                "application/json": {
                  "schema": {
                    "type": "object",
                    "properties": {
                      "email": { "type": "string", "maxLength": 120 },
                      "otp": { "type": "string", "maxLength": 4 }
                    }
                  }
                }
              }
            },
            "responses": { "200": { "description": "OK" } }
          }
        }
      }
    }
    """;

    [Fact]
    public void OpenApiAnalyzer_OwaspCrApi_MatchesAllTenGroundTruthCases_WithZeroFalsePositives()
    {
        OpenApiAttackSurfaceReport report = OpenApiAttackSurfaceAnalyzer.Analyze(
            OwaspCrApiSpec,
            new OpenApiAnalysisOptions { ProjectName = "CrApi.Host", EntryPointType = "Program" });

        report.TotalEndpoints.Should().Be(10);
        report.BolaCandidates.Should().Be(3);
        report.BflaCandidates.Should().Be(1);
        report.ToctouCandidates.Should().Be(2);
        report.SsrfCandidates.Should().Be(1);
        report.MassAssignmentCandidates.Should().Be(1);
        report.AuthBruteForceCandidates.Should().Be(2);
        report.DeprecatedEndpoints.Should().Be(1);
        report.GeneratedTestCs.Should().Contain("SecurityAuditTests").And.Contain("CrApiHost.SecurityTests");

        string[] RulesOf(string id) =>
            report.Endpoints.Single(e => e.EndpointId == id).Risks.Select(r => r.RuleId).ToArray();

        // 1. Clean control
        RulesOf("GET /api/v1/health").Should().BeEmpty();

        // 2. API1 BOLA/IDOR
        RulesOf("GET /api/v2/vehicle/{vehicleId}/location").Should().Contain(MSecurityRuleIds.MSEC103);

        // 3. API4 Unbounded pagination
        RulesOf("GET /api/shop/products").Should().Contain(MSecurityRuleIds.MSEC003);

        // 4. API5 BFLA + BOLA
        RulesOf("DELETE /api/v2/admin/videos/{videoId}").Should().Contain([MSecurityRuleIds.MSEC102, MSecurityRuleIds.MSEC103]);

        // 5. API6 TOCTOU return_order
        RulesOf("POST /api/shop/orders/return_order").Should().Contain(MSecurityRuleIds.MSEC201);

        // 6. API7 SSRF resolved via $ref
        RulesOf("POST /api/mechanic/receive_report").Should().Contain(MSecurityRuleIds.MSEC106);

        // 7. API3 Mass Assignment + BOLA — zero BFLA FP on /user/
        string[] userVideoRules = RulesOf("PUT /api/v2/user/videos/{videoId}");
        userVideoRules.Should().Contain([MSecurityRuleIds.MSEC104, MSecurityRuleIds.MSEC103]);
        userVideoRules.Should().NotContain(MSecurityRuleIds.MSEC102);

        // 8. API6 TOCTOU apply_coupon
        RulesOf("POST /api/shop/apply_coupon").Should().Contain(MSecurityRuleIds.MSEC201);

        // 9. API9 Deprecated + API2 Auth Brute-Force — zero BFLA or MSEC001 FP
        string[] legacyLoginRules = RulesOf("POST /api/auth/v2.7/user/login");
        legacyLoginRules.Should().Contain([MSecurityRuleIds.MSEC005, MSecurityRuleIds.MSEC206]);
        legacyLoginRules.Should().NotContain([MSecurityRuleIds.MSEC102, MSecurityRuleIds.MSEC001]);

        // 10. API2 OTP Brute-Force — zero MSEC001 FP
        string[] otpRules = RulesOf("POST /api/auth/v2/check-otp");
        otpRules.Should().Contain(MSecurityRuleIds.MSEC206);
        otpRules.Should().NotContain(MSecurityRuleIds.MSEC001);
    }

    [Fact]
    public void StaticPolicyAuditor_And_SarifWriter_Emit_MSEC005_ForDeprecatedEndpoints_AndRegisterMSEC206()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "LegacyAuth.Api",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/auth/v2.7/user/login",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/auth/v2.7/user/login",
                        ControllerTypeName = "LegacyAuth.Api.Controllers.LegacyAuthController",
                        ActionMethodName = "LoginV27",
                        IsDeprecated = true,
                        DeprecationMessage = "Replaced by /api/auth/v3/login"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasPublicEndpointAttribute = true,
                        PublicEndpointReason = "Legacy login"
                    }
                }
            ]
        };

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC005);
        MSecurityFinding deprecatedFinding = findings.Single(f => f.RuleId == MSecurityRuleIds.MSEC005);
        deprecatedFinding.OwaspApiCategory.Should().Be("API9:2023");
        deprecatedFinding.CweId.Should().Be("CWE-1059");
        MSecurityRuleIds.CanBeBaselined(MSecurityRuleIds.MSEC005).Should().BeTrue();

        string sarifJson = new SarifReportWriter().Serialize(new MSecurityAuditReport
        {
            Graph = graph,
            Findings = findings
        });
        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        List<string> ruleIds = doc.RootElement
            .GetProperty("runs")[0]
            .GetProperty("tool")
            .GetProperty("driver")
            .GetProperty("rules")
            .EnumerateArray()
            .Select(r => r.GetProperty("id").GetString() ?? string.Empty)
            .ToList();

        ruleIds.Should().Contain([MSecurityRuleIds.MSEC005, MSecurityRuleIds.MSEC206]);
    }
}
