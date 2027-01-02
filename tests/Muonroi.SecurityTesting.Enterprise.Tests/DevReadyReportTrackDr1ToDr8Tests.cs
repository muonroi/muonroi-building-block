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
using Muonroi.SecurityTesting.Options;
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

        List<MSecurityFinding> devView = findings.Where(static f => f.IsDevViewIncluded).ToList();
        MSecurityFinding remaining = Assert.Single(devView);
        Assert.Equal("PUT /api/web/bff/admin/untested", remaining.EndpointId);
        Assert.Null(remaining.DevViewExclusionReason);

        MSecurityFinding excludedPost = Assert.Single(findings, f => f.EndpointId == "POST /api/web/bff/admin/users");
        Assert.False(excludedPost.IsDevViewIncluded);
        Assert.Equal("RuntimeRefused", excludedPost.DevViewExclusionReason);
        Assert.Equal(MSecuritySeverity.Info, excludedPost.Severity);

        MSecurityFinding excludedDelete = Assert.Single(findings, f => f.EndpointId == "DELETE /api/web/bff/admin/users/{id}");
        Assert.False(excludedDelete.IsDevViewIncluded);
        Assert.Equal("RuntimeRefused", excludedDelete.DevViewExclusionReason);
        Assert.Equal(MSecuritySeverity.Info, excludedDelete.Severity);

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

    [Fact]
    public void DR9_CweFamilyCategorization_KeepsSecretsAndStackTraceDisclosureInSecurityDevView()
    {
        MSecurityFinding committedSecret = new()
        {
            RuleId = MSecurityRuleIds.MSEC004,
            Severity = MSecuritySeverity.Critical,
            CweId = "CWE-798",
            EndpointId = "HOST",
            Message = "Hardcoded secret material detected in appsetting-prod.json."
        };
        MSecurityFinding defaultSigningKey = new()
        {
            RuleId = MSecurityRuleIds.MSEC004,
            Severity = MSecuritySeverity.High,
            CweId = "CWE-798",
            EndpointId = "HOST",
            Message = "Default or placeholder signing key committed in appsettings.json.",
            Evidence = "ConfigFile=appsettings.json; KeyKind=DefaultSigningKey"
        };
        MSecurityFinding stackTraceLeak = new()
        {
            RuleId = MSecurityRuleIds.MSEC304,
            Severity = MSecuritySeverity.High,
            CweId = "CWE-209",
            EndpointId = "GET /api/books/1",
            Message = "Endpoint returned HTTP 500 leaking a raw CLR stack trace in Production.",
            IsRuntimeFinding = true
        };
        MSecurityFinding cwe200 = new() { RuleId = "CUSTOM", Severity = MSecuritySeverity.Medium, CweId = "CWE-200", EndpointId = "GET /api/a" };
        MSecurityFinding cwe312 = new() { RuleId = "CUSTOM", Severity = MSecuritySeverity.Medium, CweId = "CWE-312", EndpointId = "GET /api/b" };
        MSecurityFinding cwe321 = new() { RuleId = "CUSTOM", Severity = MSecuritySeverity.High, CweId = "CWE-321", EndpointId = "GET /api/c" };
        MSecurityFinding cwe522 = new() { RuleId = "CUSTOM", Severity = MSecuritySeverity.High, CweId = "CWE-522", EndpointId = "GET /api/d" };

        MSecurityFinding unhandled500NoDisclosure = new()
        {
            RuleId = MSecurityRuleIds.MSEC307,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-755",
            EndpointId = "POST /api/orders",
            Message = "Unhandled HTTP 500 without stack trace disclosure.",
            IsRuntimeFinding = true
        };
        MSecurityFinding swaggerPosture = new()
        {
            RuleId = MSecurityRuleIds.MSEC004,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-16",
            EndpointId = "HOST",
            Message = "Swagger UI exposed publicly in Production."
        };

        foreach (MSecurityFinding sec in new[] { committedSecret, defaultSigningKey, stackTraceLeak, cwe200, cwe312, cwe321, cwe522 })
        {
            Assert.Equal(MSecurityFindingCategory.Security, sec.Category);
            Assert.True(sec.IsDevViewIncluded);
            Assert.Null(sec.DevViewExclusionReason);
        }

        Assert.Equal(MSecurityFindingCategory.Resilience, unhandled500NoDisclosure.Category);
        Assert.False(unhandled500NoDisclosure.IsDevViewIncluded);
        Assert.Equal("Category:Resilience", unhandled500NoDisclosure.DevViewExclusionReason);

        Assert.Equal(MSecurityFindingCategory.Hygiene, swaggerPosture.Category);
        Assert.False(swaggerPosture.IsDevViewIncluded);
        Assert.Equal("Category:Hygiene", swaggerPosture.DevViewExclusionReason);
    }

    [Fact]
    public void DR10_RuntimeProvenMsec202High_NeverExcludedBesideStaticContradictedMsec202Medium()
    {
        // Generated variant requested by Reviewer (DR-10):
        // Runtime-proven MSEC202 High beside a static MSEC202 Medium contradicted by runtime 403.
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ChatbotAuthzVariant",
            Endpoints =
            [
                new MApiSecurityEndpointNode { EndpointId = "GET /api/v1/auth/roles" },
                new MApiSecurityEndpointNode { EndpointId = "DELETE /api/v1/auth/roles/{id}" }
            ]
        };

        MSecurityFinding runtimeHigh = new()
        {
            RuleId = MSecurityRuleIds.MSEC202,
            Severity = MSecuritySeverity.High,
            CweId = "CWE-863",
            EndpointId = "GET /api/v1/auth/roles",
            Message = "GET /api/v1/auth/roles returned sensitive identity/RBAC data to unprivileged persona 'InsufficientPermissionOrRole' (RbacDirectoryRead([MRoles],Items=11)).",
            Evidence = "BehavioralVerification=RuntimeProvenPrivilegeRead; Proof=RbacDirectoryRead([MRoles],Items=11)",
            IsRuntimeFinding = true,
            // Even if a caller mistakenly sets IsBehavioralVerified=true, the DR-10 invariant protects runtime Security Medium+.
            IsBehavioralVerified = true
        };

        MSecurityFinding staticMedium = new()
        {
            RuleId = MSecurityRuleIds.MSEC202,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-862",
            EndpointId = "DELETE /api/v1/auth/roles/{id}",
            Message = "DELETE /api/v1/auth/roles/{id} is guarded only by bare [Authorize].",
            IsRuntimeFinding = false
        };

        List<MSecurityFinding> findings = [runtimeHigh, staticMedium];
        List<SecurityOracleVerificationRecord> verifications =
        [
            new SecurityOracleVerificationRecord(
                MSecurityRuleIds.MSEC202,
                "InsufficientPermissionOrRole",
                "DELETE /api/v1/auth/roles/{id}",
                "Pass",
                403,
                "EnforcedAuthAtRuntime")
        ];

        DevReadyReportReconciler.Reconcile(findings, verifications, graph);

        Assert.True(runtimeHigh.IsDevViewIncluded);
        Assert.Null(runtimeHigh.DevViewExclusionReason);

        Assert.False(staticMedium.IsDevViewIncluded);
        Assert.Equal("RuntimeRefused", staticMedium.DevViewExclusionReason);

        // Verify SARIF and HTML both reflect DR-10 auditable exclusion reasons.
        MSecurityAuditReport report = new()
        {
            Graph = graph,
            Findings = findings,
            OracleVerifications = verifications
        };
        DevReadyReportReconciler.PopulateDisclosureAndCategoryCounts(report.Coverage, graph, findings);

        string sarifJson = new SarifReportWriter().Serialize(report);
        using JsonDocument sarifDoc = JsonDocument.Parse(sarifJson);
        JsonElement results = sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());

        JsonElement highProps = results[0].GetProperty("properties");
        Assert.True(highProps.GetProperty("devViewIncluded").GetBoolean());
        Assert.False(highProps.TryGetProperty("devViewExclusionReason", out _));

        JsonElement staticProps = results[1].GetProperty("properties");
        Assert.False(staticProps.GetProperty("devViewIncluded").GetBoolean());
        Assert.Equal("RuntimeRefused", staticProps.GetProperty("devViewExclusionReason").GetString());

        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        Assert.Contains("data-dev-view-exclusion-reason=\"RuntimeRefused\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DR11_PublicByDesignEndpoints_ExcludedWhenNoTenantOrUserData_KeptWhenLeakingDataOrPrivateJwk()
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
                        endpoints.MapGet("/", async ctx =>
                        {
                            ctx.Response.ContentType = "text/html";
                            await ctx.Response.WriteAsync("<!DOCTYPE html><html><body><h1>Chatbot Gateway</h1><p>Welcome</p></body></html>");
                        });
                        endpoints.MapGet("/.well-known/jsonWebKeySet.json", async ctx =>
                        {
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync("{\"keys\":[{\"kty\":\"RSA\",\"kid\":\"k1\",\"use\":\"sig\",\"n\":\"abc\",\"e\":\"AQAB\"}]}");
                        });
                        endpoints.MapGet("/grpc/live", async ctx =>
                        {
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync("{\"status\":\"Healthy\"}");
                        });
                        endpoints.MapGet("/grpc/ready", async ctx =>
                        {
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync("{\"status\":\"Ready\",\"checks\":[{\"name\":\"db\",\"status\":\"Healthy\"}]}");
                        });
                        // Negative control 1: JWKS leaking private RSA parameter "d"
                        endpoints.MapGet("/.well-known/leaked-jwks.json", async ctx =>
                        {
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync("{\"keys\":[{\"kty\":\"RSA\",\"kid\":\"k1\",\"n\":\"abc\",\"e\":\"AQAB\",\"d\":\"PRIVATE_EXPONENT\"}]}");
                        });
                        // Negative control 2: health endpoint leaking user/tenant data
                        endpoints.MapGet("/api/leaked/ready", async ctx =>
                        {
                            ctx.Response.ContentType = "application/json";
                            await ctx.Response.WriteAsync("{\"status\":\"Healthy\",\"users\":[{\"email\":\"admin@corp.test\",\"tenantId\":\"t1\"}]}");
                        });
                    });
                });
            })
            .StartAsync();

        TestServer server = host.GetTestServer();
        SimpleHostContext hostContext = new(host.Services, () => server.CreateClient());

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ChatbotPublicByDesignApp",
            Endpoints =
            [
                MakeGetNode("/", allowAnonymous: true),
                MakeGetNode("/.well-known/jsonWebKeySet.json", allowAnonymous: true),
                MakeGetNode("/grpc/live", allowAnonymous: true),
                MakeGetNode("/grpc/ready", allowAnonymous: false),
                MakeGetNode("/.well-known/leaked-jwks.json", allowAnonymous: false),
                MakeGetNode("/api/leaked/ready", allowAnonymous: false)
            ]
        };

        string tempDir = Path.Combine(Path.GetTempPath(), $"msec-dr11-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string sarifPath = Path.Combine(tempDir, "audit.sarif.json");
        try
        {
            StaticGraphStubScanner stubScanner = new(graph);
            SecurityAuditOrchestrator orchestrator = new(scanner: stubScanner);
            MuonroiSecurityTestOptions options = new()
            {
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                EnableBoundaryValidationRunner = false,
                EnableBuiltInBusinessLogicPacks = false,
                EnableBuiltInSinkProbes = false,
                EnableDeepRuntimeSimulation = false,
                EnableBehavioralAuthVerification = true,
                EnableEnterprisePluginIfRegistered = false,
                SarifOutputPath = sarifPath
            };

            MSecurityAuditReport report = await orchestrator.RunAuditAsync(hostContext, options);

            // All 4 public-by-design endpoints must be excluded with DevViewExclusionReason="PublicByDesign".
            foreach (string publicEp in new[] { "GET /", "GET /.well-known/jsonWebKeySet.json", "GET /grpc/live", "GET /grpc/ready" })
            {
                MSecurityFinding f = Assert.Single(report.Findings, x => x.RuleId == MSecurityRuleIds.MSEC001 && x.EndpointId == publicEp);
                Assert.False(f.IsDevViewIncluded);
                Assert.Equal("PublicByDesign", f.DevViewExclusionReason);
                Assert.Equal(MSecuritySeverity.Info, f.Severity);
            }

            // Both negative controls (private JWK 'd' and leaked users on /ready) MUST remain in dev view!
            foreach (string leakedEp in new[] { "GET /.well-known/leaked-jwks.json", "GET /api/leaked/ready" })
            {
                MSecurityFinding f = Assert.Single(report.Findings, x => x.RuleId == MSecurityRuleIds.MSEC001 && x.EndpointId == leakedEp);
                Assert.True(f.IsDevViewIncluded);
                Assert.Null(f.DevViewExclusionReason);
                Assert.Equal(MSecuritySeverity.High, f.Severity);
            }

            // Item 6: Canonical summary JSON automatically written beside SARIF with full canonical fields.
            Assert.False(string.IsNullOrWhiteSpace(report.CanonicalSummaryOutputPath));
            Assert.True(File.Exists(report.CanonicalSummaryOutputPath));
            string summaryText = await File.ReadAllTextAsync(report.CanonicalSummaryOutputPath!);
            using JsonDocument summaryDoc = JsonDocument.Parse(summaryText);
            JsonElement root = summaryDoc.RootElement;
            Assert.Equal("1.0", root.GetProperty("schemaVersion").GetString());
            Assert.Equal(2, root.GetProperty("devViewFindingsCount").GetInt32());
            Assert.Equal(2, root.GetProperty("devViewFindings").GetArrayLength());
            Assert.True(root.GetProperty("coverage").TryGetProperty("disclosure", out JsonElement disc));
            Assert.Contains("absence of findings there is not evidence of safety.", disc.GetProperty("plainSummary").GetString() ?? string.Empty, StringComparison.Ordinal);

            JsonElement firstFinding = root.GetProperty("findings")[0];
            Assert.True(firstFinding.TryGetProperty("category", out _));
            Assert.True(firstFinding.TryGetProperty("isDevViewIncluded", out _));
            Assert.True(firstFinding.TryGetProperty("affectedEndpoints", out _));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static MApiSecurityEndpointNode MakeGetNode(string route, bool allowAnonymous) => new()
    {
        EndpointId = $"GET {route}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = "GET",
            RouteTemplate = route,
            ControllerTypeName = "PublicProbeController",
            ActionMethodName = "Get"
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAllowAnonymous = allowAnonymous
        }
    };

    private sealed class StaticGraphStubScanner(MApiSecurityGraph graph) : IApiAnatomyScanner
    {
        public MApiSecurityGraph Scan(IServiceProvider serviceProvider) => graph;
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
