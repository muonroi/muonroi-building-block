using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Iast.Probes;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Regression suite for the Dev-Ready Report track (DR-1 through DR-8).
/// </summary>
public sealed class DevReadyReportTrackDr1ToDr8Tests
{
    [Fact]
    public void DR1_StaticMsec202BareAuthorize_DroppedWhenRuntimeRefusesLowPrivilegeWith403()
    {
        MApiSecurityGraph graph = new() { ApplicationName = "IGateWebBff" };
        List<MSecurityFinding> findings =
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.Medium,
                EndpointId = "POST /api/web/bff/admin/users",
                Message = "POST /api/web/bff/admin/users is guarded only by bare [Authorize].",
                IsRuntimeFinding = false
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.Medium,
                EndpointId = "DELETE /api/web/bff/admin/users/{id}",
                Message = "DELETE /api/web/bff/admin/users/{id} is guarded only by bare [Authorize].",
                IsRuntimeFinding = false
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.Medium,
                EndpointId = "PUT /api/web/bff/admin/untested",
                Message = "PUT /api/web/bff/admin/untested is guarded only by bare [Authorize].",
                IsRuntimeFinding = false
            }
        ];

        List<SecurityOracleVerificationRecord> verifications =
        [
            new SecurityOracleVerificationRecord(
                MSecurityRuleIds.MSEC102,
                "InsufficientPermissionOrRole",
                "POST /api/web/bff/admin/users",
                "Pass",
                403,
                "ForbiddenByMiddleware"),
            new SecurityOracleVerificationRecord(
                MSecurityRuleIds.MSEC202,
                "InsufficientPermissionOrRole",
                "DELETE /api/web/bff/admin/users/{id}",
                "NotEvaluated",
                403,
                "RefusedByPep")
        ];

        DevReadyReportReconciler.Reconcile(findings, verifications, graph);

        MSecurityFinding remaining = Assert.Single(findings);
        Assert.Equal("PUT /api/web/bff/admin/untested", remaining.EndpointId);

        Assert.Contains(verifications, v =>
            v.EndpointId == "POST /api/web/bff/admin/users" && v.Reason == "RuntimeRefused");
        Assert.Contains(verifications, v =>
            v.EndpointId == "DELETE /api/web/bff/admin/users/{id}" && v.Reason == "RuntimeRefused");
    }

    [Fact]
    public void DR2_ScanEnvironmentMsec307_SuppressedAndSystemicHost500CollapsedToSingleEnvWarning()
    {
        List<MApiSecurityEndpointNode> endpoints = Enumerable.Range(1, 10)
            .Select(i => new MApiSecurityEndpointNode
            {
                EndpointId = i == 1 ? "GET /health" : $"GET /api/v1/oeeh/metric-{i}"
            })
            .ToList();
        MApiSecurityGraph graph = new() { ApplicationName = "IGateOeeh", Endpoints = endpoints };

        List<MSecurityFinding> findings =
        [
            // 502 from virtualized/absent downstream -> NotEvaluated: DependencyUnavailableInScan
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Medium,
                EndpointId = "GET /api/v1/oeeh/metric-10",
                Message = "Upstream returned HTTP 502 Bad Gateway",
                Evidence = "Status=HTTP 502",
                IsRuntimeFinding = true
            }
        ];

        // 7 of 10 endpoints (including GET /health) fail with "500 at step 1" -> systemic host warning
        for (int i = 0; i < 7; i++)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Medium,
                EndpointId = endpoints[i].EndpointId,
                Message = $"{endpoints[i].EndpointId}: HTTP 500 at step 1.",
                Evidence = "Status=HTTP 500; BaselineAlwaysFails=True",
                IsRuntimeFinding = true
            });
        }

        List<SecurityOracleVerificationRecord> verifications = [];
        DevReadyReportReconciler.Reconcile(findings, verifications, graph);

        MSecurityFinding warning = Assert.Single(findings);
        Assert.Equal(MSecurityRuleIds.MSEC307, warning.RuleId);
        Assert.Equal(MSecuritySeverity.Info, warning.Severity);
        Assert.Equal(MSecurityFindingCategory.Resilience, warning.Category);
        Assert.False(warning.IsDevViewIncluded);
        Assert.Contains("EnvironmentWarning=SystemicHostFailure", warning.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(7, warning.AffectedEndpoints.Count);

        Assert.Contains(verifications, v =>
            v.EndpointId == "GET /api/v1/oeeh/metric-10"
            && v.Outcome == "NotEvaluated"
            && v.Reason == "DependencyUnavailableInScan");
    }

    [Fact]
    public void DR3_RootCauseGrouping_ConsolidatesMsec101Msec306AndMsec307_PreservingEndpointsAndPersonas()
    {
        MApiSecurityGraph graph = new() { ApplicationName = "GroupedApp" };
        List<MSecurityFinding> findings =
        [
            // 4 MSEC101 Critical (2 endpoints x ExpiredToken + TamperedAlgorithm)
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC101, Severity = MSecuritySeverity.Critical, EndpointId = "GET /api/a", Message = "Broken Auth: accepted persona 'ExpiredToken' with HTTP 200", IsRuntimeFinding = true },
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC101, Severity = MSecuritySeverity.Critical, EndpointId = "GET /api/a", Message = "Broken Auth: accepted persona 'TamperedAlgorithm' with HTTP 200", IsRuntimeFinding = true },
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC101, Severity = MSecuritySeverity.Critical, EndpointId = "GET /api/b", Message = "Broken Auth: accepted persona 'ExpiredToken' with HTTP 200", IsRuntimeFinding = true },
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC101, Severity = MSecuritySeverity.Critical, EndpointId = "GET /api/b", Message = "Broken Auth: accepted persona 'TamperedAlgorithm' with HTTP 200", IsRuntimeFinding = true },

            // 6 MSEC306 Medium (same gRPC downstream chaos)
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC306, Severity = MSecuritySeverity.Medium, EndpointId = "POST /api/auth/1", Message = "gRPC downstream chaos caused 500", IsRuntimeFinding = true },
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC306, Severity = MSecuritySeverity.Medium, EndpointId = "POST /api/auth/2", Message = "gRPC downstream chaos caused 500", IsRuntimeFinding = true },
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC306, Severity = MSecuritySeverity.Medium, EndpointId = "POST /api/auth/3", Message = "gRPC downstream chaos caused 500", IsRuntimeFinding = true },

            // 2 MSEC307 Medium (same exception site, < 50% of host so grouped by exception site)
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC307, Severity = MSecuritySeverity.Medium, EndpointId = "GET /api/c", Message = "Crash", Evidence = "ServerException=System.FormatException", IsRuntimeFinding = true },
            new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC307, Severity = MSecuritySeverity.Medium, EndpointId = "GET /api/d", Message = "Crash", Evidence = "ServerException=System.FormatException", IsRuntimeFinding = true }
        ];

        for (int i = 0; i < 12; i++)
        {
            graph.Endpoints = [.. graph.Endpoints, new MApiSecurityEndpointNode { EndpointId = $"GET /api/ep-{i}" }];
        }

        List<SecurityOracleVerificationRecord> verifications = [];
        DevReadyReportReconciler.Reconcile(findings, verifications, graph);

        MSecurityFinding grouped101 = Assert.Single(findings, f => f.RuleId == MSecurityRuleIds.MSEC101);
        Assert.Equal(MSecuritySeverity.Critical, grouped101.Severity);
        Assert.Contains("ExpiredToken", grouped101.Message, StringComparison.Ordinal);
        Assert.Contains("TamperedAlgorithm", grouped101.Message, StringComparison.Ordinal);
        Assert.Equal(2, grouped101.AffectedEndpoints.Count);
        Assert.Equal(2, grouped101.AffectedPersonas.Count);

        MSecurityFinding grouped306 = Assert.Single(findings, f => f.RuleId == MSecurityRuleIds.MSEC306);
        Assert.Equal(3, grouped306.AffectedEndpoints.Count);

        MSecurityFinding grouped307 = Assert.Single(findings, f => f.RuleId == MSecurityRuleIds.MSEC307);
        Assert.Equal(2, grouped307.AffectedEndpoints.Count);
    }

    [Fact]
    public void DR4_And_DR5_CoverageDisclosureAndDevView_SeparateSecurityFromResilienceAndHygiene()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "TepAuthCluster",
            Endpoints =
            [
                new MApiSecurityEndpointNode { EndpointId = "POST /api/v1/account/renew-password" },
                new MApiSecurityEndpointNode { EndpointId = "GET /api/v1/profile" },
                new MApiSecurityEndpointNode { EndpointId = "POST /api/v1/settings" },
                new MApiSecurityEndpointNode { EndpointId = "DELETE /api/v1/sessions/{id}" }
            ]
        };

        MSecurityAuditReport report = new()
        {
            Graph = graph,
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = 4,
                AuthenticatedOwnerEndpointsTotal = 4,
                AuthenticatedOwnerEndpointsReached = 3,
                AuthenticatedGraphEndpointsTotal = 4,
                PhaseProbedOwnerEndpointsTotal = 4,
                OwnerReach = 0.75,
                AuthenticatedGraphOwnerReach = 0.75,
                PhaseProbedOwnerReach = 0.75,
                OwnerReachMisses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["ValidationRejected"] = 1
                },
                UnsupportedPersonas = ["RevokedToken"],
                FidelityViolations = []
            },
            Findings =
            [
                new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC103, Severity = MSecuritySeverity.High, EndpointId = "POST /api/v1/account/renew-password", Message = "BOLA", IsRuntimeFinding = true },
                new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC306, Severity = MSecuritySeverity.Medium, EndpointId = "GET /api/v1/profile", Message = "gRPC chaos", IsRuntimeFinding = true },
                new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC302, Severity = MSecuritySeverity.Low, EndpointId = "POST /api/v1/settings", Message = "Swallowed envelope", IsRuntimeFinding = true },
                new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC304, Severity = MSecuritySeverity.Info, EndpointId = "GET /api/v1/profile", Message = "REST info", IsRuntimeFinding = true },
                new MSecurityFinding { RuleId = MSecurityRuleIds.MSEC113, Severity = MSecuritySeverity.Low, EndpointId = "GET /api/v1/profile", Message = "Missing X-Frame-Options header", IsRuntimeFinding = true }
            ]
        };

        DevReadyReportReconciler.PopulateDisclosureAndCategoryCounts(report.Coverage, graph, report.Findings);

        Assert.Equal(1, report.Coverage.DevViewFindingsCount);
        Assert.Equal(3, report.Coverage.ResilienceFindingsCount);
        Assert.Equal(1, report.Coverage.HygieneFindingsCount);
        Assert.NotNull(report.Coverage.Disclosure);
        Assert.Equal(
            "1 of 4 endpoints were not exercised by an authenticated owner; absence of findings there is not evidence of safety.",
            report.Coverage.Disclosure!.PlainSummary);

        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        Assert.Contains("id=\"sec-coverage-disclosure\"", html, StringComparison.Ordinal);
        Assert.Contains("1 of 4 endpoints were not exercised by an authenticated owner; absence of findings there is not evidence of safety.", html, StringComparison.Ordinal);
        Assert.Contains("data-dev-view=\"security\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"sec-resilience-hygiene\"", html, StringComparison.Ordinal);

        string sarif = new SarifReportWriter().Serialize(report);
        Assert.Contains("\"coverageDisclosure\"", sarif, StringComparison.Ordinal);
        Assert.Contains("\"devViewFindingsCount\": 1", sarif, StringComparison.Ordinal);
        Assert.Contains("\"category\": \"Security\"", sarif, StringComparison.Ordinal);
        Assert.Contains("\"category\": \"Resilience\"", sarif, StringComparison.Ordinal);
        Assert.Contains("\"category\": \"Hygiene\"", sarif, StringComparison.Ordinal);
        Assert.Contains("\"devViewIncluded\": true", sarif, StringComparison.Ordinal);
        Assert.Contains("\"devViewIncluded\": false", sarif, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DR6_PrivacyRedaction_ScrubsMarkerUserNameMachineNameAndProfilePathFromAllArtifacts()
    {
        const string MarkerUser = "marker_dev_user_991";
        const string MarkerHost = "MARKER-WIN-HOST-772";
        const string MarkerProfile = @"C:\Users\marker_dev_user_991";

        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = $"AuditOn-{MarkerHost}",
                Endpoints = [new MApiSecurityEndpointNode { EndpointId = "GET /api/v1/items" }]
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC103,
                    Severity = MSecuritySeverity.High,
                    EndpointId = "GET /api/v1/items",
                    Message = $"Leak observed on host {MarkerHost} by user {MarkerUser}",
                    Evidence = $@"SourcePath={MarkerProfile}\source\Controller.cs; Host={MarkerHost}; User={MarkerUser}",
                    IsRuntimeFinding = true
                }
            ]
        };

        string html = new HtmlExecutiveReportWriter().BuildHtml(report, MarkerUser, MarkerHost, MarkerProfile);
        Assert.DoesNotContain(MarkerUser, html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(MarkerHost, html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<USER_HOME>", html, StringComparison.Ordinal);

        string sarif = new SarifReportWriter().Serialize(report, MarkerUser, MarkerHost, MarkerProfile);
        Assert.DoesNotContain(MarkerUser, sarif, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(MarkerHost, sarif, StringComparison.OrdinalIgnoreCase);

        // Also verify evidence pack redacts real host Environment.UserName / MachineName BEFORE SHA-256 hashing and stays valid!
        string tempDir = Path.Combine(Path.GetTempPath(), $"msec_dr6_{Guid.NewGuid():N}");
        try
        {
            string envUser = Environment.UserName;
            string envMachine = Environment.MachineName;
            MSecurityAuditReport envReport = new()
            {
                Graph = new MApiSecurityGraph
                {
                    ApplicationName = "PrivacyPackTestApp",
                    Endpoints = [new MApiSecurityEndpointNode { EndpointId = "GET /api/v1/items" }]
                },
                Findings =
                [
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC103,
                        Severity = MSecuritySeverity.High,
                        EndpointId = "GET /api/v1/items",
                        Message = $"Run by {envUser} on {envMachine}",
                        Evidence = $@"Path=C:\Users\{envUser}\app.cs; Host={envMachine}",
                        IsRuntimeFinding = true
                    }
                ]
            };

            SecurityComplianceEvidenceExporter exporter = new();
            SecurityComplianceExportResult exported = await exporter.ExportAsync(
                envReport.Graph,
                envReport.Findings,
                personaProbesExecuted: 1,
                iastProbesExecuted: 0,
                businessLogicProbesExecuted: 0,
                boundaryMutationsExecuted: 0,
                outputDirectoryOverride: tempDir);

            string packJson = await File.ReadAllTextAsync(exported.EvidencePackFilePath);
            // ArtifactPrivacyRedactor deliberately leaves generic, non-identifying account names
            // (root/user/admin/system/runner - e.g. the GitHub Actions user) untouched so common
            // words in findings are not mangled; only assert scrubbing for identifying user names.
            string[] genericUserNames = ["root", "user", "admin", "system", "runner"];
            if (!string.IsNullOrWhiteSpace(envUser) && envUser.Length >= 3
                && !genericUserNames.Contains(envUser, StringComparer.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain(envUser, packJson, StringComparison.OrdinalIgnoreCase);
            }

            if (!string.IsNullOrWhiteSpace(envMachine) && envMachine.Length >= 3
                && !string.Equals(envMachine, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain(envMachine, packJson, StringComparison.OrdinalIgnoreCase);
            }

            bool isValid = SecurityComplianceEvidenceExporter.VerifyEvidencePack(
                exported.EvidencePackFilePath,
                out string? verifyError);
            Assert.True(isValid, verifyError);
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
    public async Task DR7_FileUploadProbe_RefusedInHttp200ErrorEnvelope_EmitsZeroMsec109AndRecordsPass()
    {
        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services => services.AddRouting());
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapPost("/api/v1/articles/{versionId}", async ctx =>
                        {
                            ctx.Response.StatusCode = StatusCodes.Status200OK;
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync(
                                "{\"status\":\"ThumbnailParseException\",\"message\":\"ContentType của Thumbnail không đúng định dạng\",\"isSuccess\":false}");
                        });
                    });
                });
            })
            .StartAsync();

        TestServer server = host.GetTestServer();
        SimpleHostContext hostContext = new(host.Services, () => server.CreateClient());

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "TepAdminUploadApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/articles/{versionId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/articles/{versionId}",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "versionId", Source = "Route", TypeName = "System.String" },
                            new MApiParameterDescriptor { Name = "Thumbnail", Source = "Form", TypeName = "Microsoft.AspNetCore.Http.IFormFile" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        using HttpClient client = hostContext.CreateClient();
        SecurityScenarioContext ctx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new SimpleAnonymousAuthAdapter(),
            Profile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b",
            UserAId = "user-a",
            UserBId = "user-b"
        };

        FileUploadPathTraversalProbe probe = new();
        SecurityIastProbeResult result = await probe.ProbeAsync(ctx);

        Assert.DoesNotContain(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC109);
        Assert.Contains(result.OracleVerifications, v =>
            v.RuleId == MSecurityRuleIds.MSEC109
            && v.Outcome == "Pass"
            && v.Reason == "RejectedByStructuredErrorEnvelope");
    }

    [Fact]
    public async Task DR8_WorkflowStateMachinePack_VirtualizedDownstreamProxy_EmitsZeroMsec204AndRecordsNotEvaluated()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LlmApiConfigs:BaseUrl"] = "http://llm-backend.internal:8000"
            })
            .Build();

        SecurityProbeCaptureContext captureContext = new();
        SsrfHttpSpyStore ssrfStore = new(captureContext, configuration: config);
        DbCommandTaintInterceptor dbInterceptor = new(captureContext);

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder.UseTestServer();
                webBuilder.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton(captureContext);
                    services.AddSingleton(ssrfStore);
                    services.AddSingleton(dbInterceptor);
                    services.AddSingleton<IHttpMessageHandlerBuilderFilter, SsrfHttpMessageHandlerBuilderFilter>();
                    services.AddHttpClient("LlmApi", c => c.BaseAddress = new Uri("http://llm-backend.internal:8000"));
                });
                webBuilder.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapPost("/api/v1/llm/learning/faqs/{id}/approve", async ctx =>
                        {
                            IHttpClientFactory httpFactory = ctx.RequestServices.GetRequiredService<IHttpClientFactory>();
                            using HttpClient llmClient = httpFactory.CreateClient("LlmApi");
                            using HttpResponseMessage upstream = await llmClient.PostAsync(
                                $"/internal/faqs/{ctx.Request.RouteValues["id"]}/approve",
                                new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
                            ctx.Response.StatusCode = (int)upstream.StatusCode;
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync("{\"isSuccess\":true}");
                        });
                    });
                });
            })
            .StartAsync();

        TestServer server = host.GetTestServer();
        SimpleHostContext hostContext = new(host.Services, () => server.CreateClient());

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ChatbotGatewayProxyApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/llm/learning/faqs/{id}/approve",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/llm/learning/faqs/{id}/approve",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.String" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        using HttpClient client = hostContext.CreateClient();
        SecurityScenarioContext ctx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new SimpleAnonymousAuthAdapter(),
            Profile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b",
            UserAId = "user-a",
            UserBId = "user-b"
        };

        WorkflowStateMachineSkippingPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(ctx);

        Assert.DoesNotContain(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC204);
        Assert.True(hostContext.Properties.TryGetValue(
            WorkflowStateMachineSkippingPack.ScenarioOracleVerificationsPropertyKey,
            out object? rawOracles));
        IReadOnlyList<SecurityOracleVerificationRecord> oracles = Assert.IsAssignableFrom<IReadOnlyList<SecurityOracleVerificationRecord>>(rawOracles);
        Assert.Contains(oracles, v =>
            v.RuleId == MSecurityRuleIds.MSEC204
            && v.EndpointId == "POST /api/v1/llm/learning/faqs/{id}/approve"
            && v.Outcome == "NotEvaluated"
            && v.Reason == "StateHeldByVirtualizedDependency");
    }

    private sealed class SimpleAnonymousAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "AnonymousTest";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona == SecurityPersonaDescriptor.Anonymous;
        public Task<SecurityAuthEnvelope> AuthenticateAsync(SecurityPersonaAuthRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(SecurityAuthEnvelope.Anonymous());
    }

    private sealed class SimpleHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }
}
