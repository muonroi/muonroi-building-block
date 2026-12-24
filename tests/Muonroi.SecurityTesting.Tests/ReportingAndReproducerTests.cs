using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;

namespace Muonroi.SecurityTesting.Tests;

public sealed class ReportingAndReproducerTests
{
    [Fact]
    public void HtmlExecutiveReportWriter_BuildHtml_Escapes_Xss_And_Renders_Kpis_Sha256_FailBadge_And_Matrix()
    {
        const string xssPayload = "<script>alert(1)</script>";
        const string appXssPayload = "Acme<script>alert('app')</script>.Api";
        const string expectedSha256 = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = appXssPayload,
                GeneratedAtUtc = new DateTimeOffset(2026, 12, 21, 14, 30, 0, TimeSpan.Zero),
                Posture = new MApiRuntimePostureMetadata
                {
                    EnvironmentName = "Production"
                },
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/health",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/health"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasPublicEndpointAttribute = true,
                            PublicEndpointReason = "Health probe"
                        }
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/invoices",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/invoices"
                        },
                        EndpointAuth = new MEndpointAuthMetadata()
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/orders",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/orders"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAuthorizeAttribute = true
                        }
                    }
                ]
            },
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = 3,
                StaticAuditedEndpoints = 3,
                BoundaryMutationsExecuted = 42,
                PersonaProbesExecuted = 17,
                IastProbesExecuted = 9,
                BusinessLogicProbesExecuted = 11,
                UnhandledServerErrors = 2
            },
            EvidencePackFilePath = "/artifacts/evidence-pack.json",
            EvidencePackSha256 = expectedSha256,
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
                    LocationType = "Acme.Api.InvoicesController",
                    LocationMember = "GetAll",
                    Message = $"Unprotected endpoint message with {xssPayload}",
                    Evidence = $"ResponseBody={xssPayload}",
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
                    EndpointId = "POST /api/orders",
                    LocationType = "Acme.Api.OrdersController",
                    LocationMember = "Create",
                    Message = "Baselined direct entity binding.",
                    Evidence = "BindsEntityDirectly=true",
                    IsSuppressedByBaseline = true
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC003,
                    Severity = MSecuritySeverity.Medium,
                    OwaspApiCategory = "API4:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-20",
                    EndpointId = "POST /api/orders",
                    Message = "DTO MaxLength exceeds EF Core column length.",
                    IsSuppressedByBaseline = false
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC004,
                    Severity = MSecuritySeverity.Low,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A02:2025",
                    CweId = "CWE-16",
                    EndpointId = "HOST /posture",
                    Message = "Swagger exposed in non-Development.",
                    IsSuppressedByBaseline = false
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC001,
                    Severity = MSecuritySeverity.Info,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-306",
                    EndpointId = "GET /api/middleware-guarded",
                    Message = "Behavioral verification confirmed HTTP 401.",
                    IsBehavioralVerified = true
                }
            ]
        };

        HtmlExecutiveReportWriter writer = new();
        string html = writer.BuildHtml(report);

        html.Should().StartWith("<!DOCTYPE html>");

        // XSS neutralization: raw script tags must NEVER appear unencoded
        html.Should().NotContain(xssPayload);
        html.Should().NotContain(appXssPayload);
        html.Should().Contain("&lt;script&gt;alert(1)&lt;/script&gt;");
        html.Should().Contain("Acme&lt;script&gt;alert(&#39;app&#39;)&lt;/script&gt;.Api");

        // Header, UTC timestamp, FAIL gate badge, and SHA-256 tamper-evident evidence pack badge
        html.Should().Contain("2026-12-21 14:30:00 UTC");
        html.Should().Contain("data-gate=\"FAIL\"");
        html.Should().NotContain("data-gate=\"PASS\"");
        html.Should().Contain("SHA-256 Tamper-Evident Evidence Pack");
        html.Should().Contain(expectedSha256);

        // 6-axis KPI cards
        html.Should().Contain("Total Endpoints");
        html.Should().Contain("Boundary Mutations");
        html.Should().Contain("Persona Probes");
        html.Should().Contain("IAST Probes");
        html.Should().Contain("Business-Logic Probes");
        html.Should().Contain("Unhandled 5xx");
        html.Should().Contain(">42<");
        html.Should().Contain(">17<");
        html.Should().Contain(">9<");
        html.Should().Contain(">11<");
        html.Should().Contain(">2<");

        // Severity distribution summary
        html.Should().Contain("Critical");
        html.Should().Contain("High");
        html.Should().Contain("Medium");
        html.Should().Contain("Low");
        html.Should().Contain("Info");
        html.Should().Contain("Baseline-Suppressed");
        html.Should().Contain("Behavioral-Verified");

        // Endpoint x Finding Matrix & Detailed Findings
        html.Should().Contain("/api/health");
        html.Should().Contain("Public (Health probe)");
        html.Should().Contain(">PASS<");
        html.Should().Contain("/api/invoices");
        html.Should().Contain("MSEC001");
        html.Should().Contain("API5:2023 / A01:2025 / CWE-306");
        html.Should().Contain("Acme.Api.InvoicesController.GetAll");
        html.Should().Contain(">Blocking<");
        html.Should().Contain(">Suppressed<");
        html.Should().Contain(">Behavioral-Verified<");
    }

    [Fact]
    public void HtmlExecutiveReportWriter_BuildHtml_Renders_Pass_Gate_Badge_When_No_Blocking_Failures()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "CleanService.Api",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/status",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/status"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasPublicEndpointAttribute = true,
                            PublicEndpointReason = "Liveness"
                        }
                    }
                ]
            },
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = 1,
                StaticAuditedEndpoints = 1
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC002,
                    Severity = MSecuritySeverity.High,
                    EndpointId = "POST /api/legacy",
                    Message = "Baselined legacy endpoint.",
                    IsSuppressedByBaseline = true
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC001,
                    Severity = MSecuritySeverity.Info,
                    EndpointId = "GET /api/custom-auth",
                    Message = "Behavioral verification confirmed HTTP 401.",
                    IsBehavioralVerified = true
                }
            ]
        };

        HtmlExecutiveReportWriter writer = new();
        string html = writer.BuildHtml(report);

        html.Should().Contain("data-gate=\"PASS\"");
        html.Should().NotContain("data-gate=\"FAIL\"");
        html.Should().NotContain("data-evidence-pack=\"sha256\"");
        html.Should().Contain(">PASS<");
    }

    [Fact]
    public void SecurityFindingReproducerWriter_Generates_Http_Curl_And_Xunit_Excluding_Suppressed_And_Verified()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Payments.Api",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/invoices",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/invoices"
                        }
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/orders/{id:guid}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/orders/{id:guid}",
                            Parameters =
                            [
                                new MApiParameterDescriptor
                                {
                                    Name = "id",
                                    Source = "Route",
                                    TypeName = "System.Guid"
                                }
                            ]
                        }
                    }
                ]
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC001,
                    Severity = MSecuritySeverity.Critical,
                    CweId = "CWE-306",
                    EndpointId = "GET /api/invoices",
                    Message = "Unauthenticated endpoint accepts anonymous calls."
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC104,
                    Severity = MSecuritySeverity.High,
                    CweId = "CWE-915",
                    EndpointId = "POST /api/orders/{id:guid}",
                    Message = "Over-posting mutated TenantId on victim's order."
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC002,
                    Severity = MSecuritySeverity.High,
                    CweId = "CWE-915",
                    EndpointId = "POST /api/suppressed-orders",
                    Message = "Suppressed via baseline.",
                    IsSuppressedByBaseline = true
                },
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC001,
                    Severity = MSecuritySeverity.Info,
                    CweId = "CWE-306",
                    EndpointId = "GET /api/verified-middleware",
                    Message = "Downgraded after behavioral verification.",
                    IsBehavioralVerified = true
                }
            ]
        };

        SecurityFindingReproducerWriter writer = new();

        // 1. VS Code / JetBrains .http file
        string httpFile = writer.BuildHttpFile(report, "https://api.example.test/");
        httpFile.Should().Contain("### [MSEC001] Critical | CWE-306 | GET /api/invoices");
        httpFile.Should().Contain("GET https://api.example.test/api/invoices");
        httpFile.Should().Contain("### [MSEC104] High | CWE-915 | POST /api/orders/{id:guid}");
        httpFile.Should().Contain("POST https://api.example.test/api/orders/00000000-0000-0000-0000-000000000001");
        httpFile.Should().Contain("Content-Type: application/json");
        httpFile.Should().Contain("\"tenantId\":\"tenant-attacker\"");
        httpFile.Should().NotContain("/api/suppressed-orders");
        httpFile.Should().NotContain("/api/verified-middleware");
        httpFile.Should().NotContain("MSEC002");

        // 2. POSIX bash curl script (including single-quote escaping verification)
        string curlScript = writer.BuildCurlScript(report, "https://api.example.test/v1'quote");
        curlScript.Should().StartWith("#!/usr/bin/env bash\n");
        curlScript.Should().Contain("curl -i -X GET 'https://api.example.test/v1'\"'\"'quote/api/invoices'");
        curlScript.Should().Contain("curl -i -X POST 'https://api.example.test/v1'\"'\"'quote/api/orders/00000000-0000-0000-0000-000000000001'");
        curlScript.Should().Contain("-H 'Content-Type: application/json'");
        curlScript.Should().Contain("-d '{\"tenantId\":\"tenant-attacker\",\"isDeleted\":true,\"creatorUserId\":\"attacker-user\"}'");
        curlScript.Should().NotContain("/api/suppressed-orders");
        curlScript.Should().NotContain("/api/verified-middleware");
        curlScript.Should().NotContain("MSEC002");

        // 3. Compilable C# xUnit regression class
        string xunitClass = writer.BuildXunitRegressionClass(report, "PaymentsEntryPoint", "Payments.SecurityRegression");
        xunitClass.Should().Contain("namespace Payments.SecurityRegression;");
        xunitClass.Should().Contain("public sealed class SecurityRegressionReproducerTests");
        xunitClass.Should().Contain("[Fact]");
        xunitClass.Should().Contain("AspNetSecurityAudit.RunAndAssertAsync<PaymentsEntryPoint>()");
        xunitClass.Should().Contain("AspNetSecurityAudit.RunAsync<PaymentsEntryPoint>()");
        xunitClass.Should().Contain("\"MSEC001\"");
        xunitClass.Should().Contain("\"GET /api/invoices\"");
        xunitClass.Should().Contain("\"MSEC104\"");
        xunitClass.Should().Contain("\"POST /api/orders/{id:guid}\"");
        xunitClass.Should().NotContain("suppressed-orders");
        xunitClass.Should().NotContain("verified-middleware");
        xunitClass.Should().NotContain("MSEC002");
    }

    [Fact]
    public async Task SecurityAuditOrchestrator_Writes_Sarif_Html_And_Reproducer_Bundle_EndToEnd()
    {
        ServiceCollection diServices = new();
        diServices.AddMuonroiSecurityTesting();
        using ServiceProvider serviceProvider = diServices.BuildServiceProvider();
        serviceProvider.GetService<HtmlExecutiveReportWriter>().Should().NotBeNull();
        serviceProvider.GetService<SecurityFindingReproducerWriter>().Should().NotBeNull();
        SecurityAuditOrchestrator orchestrator = serviceProvider.GetRequiredService<SecurityAuditOrchestrator>();

        string tempRoot = Path.Combine(Path.GetTempPath(), $"muonroi-sec-wave4-{Guid.NewGuid():N}");
        string sarifPath = Path.Combine(tempRoot, "reports", "audit.sarif.json");
        string htmlPath = Path.Combine(tempRoot, "reports", "executive-report.html");
        string reproducerDir = Path.Combine(tempRoot, "reproducers");

        try
        {
            MuonroiSecurityTestOptions options = new()
            {
                SarifOutputPath = sarifPath,
                HtmlReportOutputPath = htmlPath,
                ReproducerOutputDirectory = reproducerDir,
                ReproducerBaseUrl = "http://localhost:5155"
            };

            await using MuonroiSecurityWebAppFactory<VanillaTestStartup> factory = new(options);
            MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

            report.HasBlockingFailures.Should().BeTrue();

            // 1. SARIF file exists and is valid v2.1.0 JSON
            File.Exists(sarifPath).Should().BeTrue();
            string sarifJson = await File.ReadAllTextAsync(sarifPath);
            using (JsonDocument sarifDoc = JsonDocument.Parse(sarifJson))
            {
                sarifDoc.RootElement.GetProperty("version").GetString().Should().Be("2.1.0");
            }

            // 2. HTML executive report exists and contains expected gate, KPIs, and finding
            File.Exists(htmlPath).Should().BeTrue();
            string html = await File.ReadAllTextAsync(htmlPath);
            html.Should().Contain("<!DOCTYPE html>");
            html.Should().Contain("data-gate=\"FAIL\"");
            html.Should().Contain(MSecurityRuleIds.MSEC001);
            html.Should().Contain("/api/vanilla/unprotected");

            // 3. Reproducer bundle (.http, .sh, xUnit .cs) exists and references configured base URL
            string httpPath = Path.Combine(reproducerDir, "reproduce.http");
            string curlPath = Path.Combine(reproducerDir, "reproduce.sh");
            string xunitPath = Path.Combine(reproducerDir, "SecurityRegressionReproducerTests.cs");

            File.Exists(httpPath).Should().BeTrue();
            File.Exists(curlPath).Should().BeTrue();
            File.Exists(xunitPath).Should().BeTrue();

            string httpContent = await File.ReadAllTextAsync(httpPath);
            httpContent.Should().Contain("### [MSEC001]");
            httpContent.Should().Contain("GET http://localhost:5155/api/vanilla/unprotected");

            string curlContent = await File.ReadAllTextAsync(curlPath);
            curlContent.Should().StartWith("#!/usr/bin/env bash\n");
            curlContent.Should().Contain("curl -i -X GET 'http://localhost:5155/api/vanilla/unprotected'");

            string xunitContent = await File.ReadAllTextAsync(xunitPath);
            xunitContent.Should().Contain("AspNetSecurityAudit.RunAndAssertAsync<Program>()");
            xunitContent.Should().Contain("GET /api/vanilla/unprotected");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
                catch (IOException ex)
                {
                    Console.Error.WriteLine($"[ReportingAndReproducerTests] Temp directory cleanup failed for '{tempRoot}': {ex.Message}");
                }
            }
        }
    }
}
