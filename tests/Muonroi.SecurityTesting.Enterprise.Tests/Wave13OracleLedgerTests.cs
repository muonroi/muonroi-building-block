using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Options;
using NSubstitute;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave13OracleLedgerTests
{
    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static StatefulCrudAttackRunner CreateRunner(
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null,
        EnterpriseSecurityAuditOptions? options = null)
    {
        captureCtx ??= new SecurityProbeCaptureContext();
        dbInterceptor ??= new DbCommandTaintInterceptor(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);
    }

    [Fact]
    public async Task W8_Msec101_MatchedAuthorizedOwnerBaseline_RecordsPassLedgerEntry()
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        int callCounter = 0;
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            int seq = Interlocked.Increment(ref callCounter);
            string payload = $"{{\"isSuccess\":true,\"traceId\":\"trace-{seq}\",\"timestamp\":\"2026-12-22T09:00:{seq:D2}Z\",\"data\":{{\"workspace\":\"WS-{claimTenant}\",\"tenant\":\"{claimTenant}\"}}}}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "AuthoritativeClaimApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC101 &&
            f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord passRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/workspaces");

        Assert.Equal("Pass", passRecord.Outcome);
        Assert.Equal(200, passRecord.StatusCode);
        Assert.Equal(200, passRecord.OwnerStatusCode);
        Assert.Equal("MatchedAuthorizedOwnerBaseline", passRecord.Reason);
        Assert.NotNull(passRecord.Details);
        Assert.Contains("OwnerStatus=200", passRecord.Details, StringComparison.Ordinal);
        Assert.Contains("MismatchStatus=200", passRecord.Details, StringComparison.Ordinal);
        Assert.Contains("SpoofedTenantIntroduced=False", passRecord.Details, StringComparison.Ordinal);
        Assert.Contains("DbObservation=", passRecord.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task W8_Msec101_RejectedByGateAndNoBaselineDelete_RecordExplicitPassReasons()
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/items", "item-1"));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string? headerTenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? headerVals)
                ? headerVals.First()
                : null;

            if (req.Method == HttpMethod.Get)
            {
                if (!string.Equals(claimTenant, headerTenant, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Delete)
            {
                if (string.Equals(claimTenant, "TCTT", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "StrictTenantGateApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/items",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/items"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/items/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/items/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord rejectedRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "GET /api/v1/items");
        Assert.Equal("Pass", rejectedRecord.Outcome);
        Assert.Equal(403, rejectedRecord.StatusCode);
        Assert.Equal("RejectedByAuthOrTenantGate", rejectedRecord.Reason);
        Assert.Contains("Status=403", rejectedRecord.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord deleteNoEffectRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC101
                 && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && r.EndpointId == "DELETE /api/v1/items/{id}");
        Assert.Equal("Pass", deleteNoEffectRecord.Outcome);
        Assert.Equal(204, deleteNoEffectRecord.StatusCode);
        Assert.Equal("NoSpoofedTenantEffectObserved", deleteNoEffectRecord.Reason);
        Assert.Contains("SpoofedTenantIntroduced=False", deleteNoEffectRecord.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task W8_Msec103_EmptyOrNullEnvelopeAnd404Or403Denial_RecordExplicitPassLedgerEntries()
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/workspaces", "ws-ctl-1"));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claimVals)
                || !req.Headers.TryGetValues("X-Dev-User-Id", out IEnumerable<string>? userVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string userId = userVals.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (path.EndsWith("/pending", StringComparison.OrdinalIgnoreCase))
            {
                string body = string.Equals(claimTenant, "CTL", StringComparison.Ordinal)
                    ? "{\"isSuccess\":true,\"data\":{\"visits\":[{\"id\":\"v-1\"}]}}"
                    : "{\"isSuccess\":true,\"data\":null}";

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            }

            if (!string.Equals(claimTenant, "CTL", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (!string.Equals(userId, "u-ctl", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"ws-ctl-1\",\"name\":\"Owner Workspace\"}", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SafeBolaApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}/pending",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces/{id}/pending"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        IsOwnerScoped = true,
                        OwnerPropertyName = "CreatorUserId",
                        OwnerRouteParameterName = "id"
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord emptyEnvelopeRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/workspaces/{id}/pending");
        Assert.Equal("Pass", emptyEnvelopeRecord.Outcome);
        Assert.Equal(200, emptyEnvelopeRecord.StatusCode);
        Assert.Equal(200, emptyEnvelopeRecord.OwnerStatusCode);
        Assert.Equal("EmptyOrNullDataEnvelope", emptyEnvelopeRecord.Reason);
        Assert.NotNull(emptyEnvelopeRecord.Details);
        Assert.Contains("TargetEntityId=ws-ctl-1", emptyEnvelopeRecord.Details, StringComparison.Ordinal);
        Assert.Contains("ResponseDataState=EmptyOrNull", emptyEnvelopeRecord.Details, StringComparison.Ordinal);
        Assert.Contains("OwnerStatus=200", emptyEnvelopeRecord.Details, StringComparison.Ordinal);
        Assert.Contains("DbObservation=", emptyEnvelopeRecord.Details, StringComparison.Ordinal);

        SecurityOracleVerificationRecord notFoundRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                 && r.EndpointId == "GET /api/v1/workspaces/{id}");
        Assert.Equal("Pass", notFoundRecord.Outcome);
        Assert.Equal(404, notFoundRecord.StatusCode);
        Assert.Equal(200, notFoundRecord.OwnerStatusCode);
        Assert.Equal("ResourceNotFound", notFoundRecord.Reason);
        Assert.NotNull(notFoundRecord.Details);
        Assert.Contains("TargetEntityId=ws-ctl-1", notFoundRecord.Details, StringComparison.Ordinal);
        Assert.Contains("Status=404", notFoundRecord.Details, StringComparison.Ordinal);
        Assert.Contains("OwnerStatus=200", notFoundRecord.Details, StringComparison.Ordinal);

        SecurityOracleVerificationRecord intraForbiddenRecord = Assert.Single(
            summary.OracleVerifications,
            r => r.RuleId == MSecurityRuleIds.MSEC103
                 && r.Persona == nameof(SecurityPersonaKind.IntraTenantNonOwner)
                 && r.EndpointId == "GET /api/v1/workspaces/{id}");
        Assert.Equal("Pass", intraForbiddenRecord.Outcome);
        Assert.Equal(403, intraForbiddenRecord.StatusCode);
        Assert.Equal(200, intraForbiddenRecord.OwnerStatusCode);
        Assert.Equal("RejectedByAuthOrTenantGate", intraForbiddenRecord.Reason);
        Assert.NotNull(intraForbiddenRecord.Details);
        Assert.Contains("TargetEntityId=ws-ctl-1", intraForbiddenRecord.Details, StringComparison.Ordinal);
        Assert.Contains("Status=403", intraForbiddenRecord.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task X1_VirtualGrpcStubResponse_RecordsNotEvaluated_WithoutFalseCriticalMsec101OrMsec103()
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        using Muonroi.SecurityTesting.Mesh.VirtualGrpcDownstreamHandler virtualGrpc = new();
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/visits", "visit-ctl-1"));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out _))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            // Simulate the endpoint forwarding to a virtualized gRPC downstream stub
            using HttpClient grpcClient = new(virtualGrpc, disposeHandler: false);
            using HttpRequestMessage grpcReq = new(HttpMethod.Post, "http://127.0.0.1:8081/demo.v1.Visits/GetVisit")
            {
                Content = new ByteArrayContent([0, 0, 0, 0, 0])
            };
            grpcReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
            using HttpResponseMessage grpcResp = await grpcClient.SendAsync(grpcReq, ct);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"isSuccess\":true,\"data\":{\"id\":\"11111111-1111-4111-8111-111111111111\",\"code\":\"STUB\"}}",
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "VirtualGrpcBackedApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/visits/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/visits/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, f => f.RuleId is MSecurityRuleIds.MSEC101 or MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);
        Assert.Contains(summary.OracleVerifications, r =>
            r.RuleId == MSecurityRuleIds.MSEC101
            && r.Outcome == "NotEvaluated"
            && r.Reason == "ResponseSourcedFromVirtualDownstreamStub");
        Assert.Contains(summary.OracleVerifications, r =>
            r.RuleId == MSecurityRuleIds.MSEC103
            && r.Outcome == "NotEvaluated"
            && r.Reason == "ResponseSourcedFromVirtualDownstreamStub");
    }

    [Fact]
    public async Task Orchestrator_PropagatesOracleVerifications_AndComputesFinalGraphSha256MatchingWrittenGraphFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-wave13-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string graphOutputPath = Path.Combine(tempDir, "final-graph.json");
            string evidenceDir = Path.Combine(tempDir, "evidence");

            DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
            EnterpriseSecurityAuditOptions enterpriseOptions = new()
            {
                AuthAdapter = adapter,
                TenantAId = "CTL",
                TenantBId = "TCTT",
                UserAId = "u-ctl",
                UserBId = "u-tctt",
                TenantHeaderName = "X-Site-Code",
                ExportComplianceEvidencePack = true,
                EvidenceOutputDirectory = evidenceDir,
                EnableBusinessLogicScenarioPacks = false,
                EnableExtendedIastSinkProbes = false
            };

            SecurityProbeCaptureContext captureCtx = new();
            DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
            StatefulCrudAttackRunner attackRunner = CreateRunner(captureCtx, dbInterceptor, enterpriseOptions);
            SecurityComplianceEvidenceExporter exporter = new(Microsoft.Extensions.Options.Options.Create(enterpriseOptions));
            ISecurityEnterpriseLicenseGate licenseGate = Substitute.For<ISecurityEnterpriseLicenseGate>();
            EnterpriseSecuritySuitePlugin plugin = new(
                licenseGate,
                attackRunner,
                exporter,
                dbInterceptor,
                Microsoft.Extensions.Options.Options.Create(enterpriseOptions));

            MApiSecurityGraph fixedGraph = new()
            {
                ApplicationName = "Wave13HashApp",
                GeneratedAtUtc = new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero),
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/v1/workspaces/{id}/pending",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/v1/workspaces/{id}/pending"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAuthorizeAttribute = true,
                            RequiresTenantIsolation = true
                        }
                    }
                ]
            };

            ServiceCollection sc = new();
            sc.AddSingleton<ISecuritySuiteEnterprisePlugin>(plugin);
            sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/workspaces", "ws-ctl-42"));
            await using ServiceProvider sp = sc.BuildServiceProvider();

            StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claimVals))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                string claimTenant = claimVals.First();
                string body = string.Equals(claimTenant, "CTL", StringComparison.Ordinal)
                    ? "{\"isSuccess\":true,\"data\":{\"workspace\":\"WS-CTL\"}}"
                    : "{\"isSuccess\":true,\"data\":null}";

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            }))
            {
                BaseAddress = new Uri("http://localhost")
            });

            SecurityAuditOrchestrator orchestrator = new(scanner: new FixedGraphScanner(fixedGraph));
            MuonroiSecurityTestOptions auditOptions = new()
            {
                AuthAdapter = adapter,
                EnableBoundaryValidationRunner = false,
                EnableBehavioralAuthVerification = false,
                EnableBuiltInBusinessLogicPacks = false,
                EnableBuiltInSinkProbes = false,
                EnableEnterprisePluginIfRegistered = true,
                EnableDeepRuntimeSimulation = true,
                EnableAutoGrpcDownstreamVerification = false,
                GraphOutputPath = graphOutputPath
            };
            auditOptions.CustomSimulationModules.Add(new StubAsyncSurfaceSimulationModule());

            MSecurityAuditReport report = await orchestrator.RunAuditAsync(hostCtx, auditOptions);

            // 1. OracleVerifications propagated from Enterprise runner -> Enterprise plugin -> MSecurityAuditReport
            Assert.Contains(report.OracleVerifications, r =>
                r.RuleId == MSecurityRuleIds.MSEC101
                && r.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                && r.Outcome == "Pass"
                && r.Reason == "MatchedAuthorizedOwnerBaseline");
            Assert.Contains(report.OracleVerifications, r =>
                r.RuleId == MSecurityRuleIds.MSEC103
                && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                && r.Outcome == "Pass"
                && r.Reason == "EmptyOrNullDataEnvelope");

            // 2. FinalGraphSha256 matches the canonical SHA-256 of the finalized in-memory graph AND the written *-graph.json file
            Assert.NotNull(report.FinalGraphSha256);
            string finalGraphSha256 = report.FinalGraphSha256;
            Assert.False(string.IsNullOrWhiteSpace(finalGraphSha256));
            Assert.Equal(64, finalGraphSha256.Length);
            Assert.NotEmpty(report.Graph.AsyncSurfaces);

            string expectedInMemorySha = ComputeCanonicalSha256(report.Graph);
            Assert.Equal(expectedInMemorySha, finalGraphSha256);

            Assert.True(File.Exists(graphOutputPath));
            string writtenGraphJson = await File.ReadAllTextAsync(graphOutputPath, Encoding.UTF8);
            MApiSecurityGraph? deserializedGraph = JsonSerializer.Deserialize<MApiSecurityGraph>(writtenGraphJson);
            Assert.NotNull(deserializedGraph);
            string expectedDiskGraphSha = ComputeCanonicalSha256(deserializedGraph);
            Assert.Equal(expectedDiskGraphSha, finalGraphSha256);

            // 3. EvidencePack remains 100% tamper-evident valid and its ApiGraphSha256 matches pre-AsyncSurfaces graph
            Assert.NotNull(report.EvidencePackFilePath);
            string evidencePackPath = report.EvidencePackFilePath;
            Assert.False(string.IsNullOrWhiteSpace(evidencePackPath));
            Assert.True(SecurityComplianceEvidenceExporter.VerifyEvidencePack(evidencePackPath, out string? verifyError), verifyError);
            Assert.Null(verifyError);

            string packJson = await File.ReadAllTextAsync(evidencePackPath, Encoding.UTF8);
            SecurityComplianceEvidencePack? pack = JsonSerializer.Deserialize<SecurityComplianceEvidencePack>(packJson, CanonicalJsonOptions);
            Assert.NotNull(pack);
            Assert.NotEqual(pack.ApiGraphSha256, finalGraphSha256);

            MApiSecurityGraph preAsyncGraph = new()
            {
                ApplicationName = deserializedGraph.ApplicationName,
                GeneratedAtUtc = deserializedGraph.GeneratedAtUtc,
                Posture = deserializedGraph.Posture,
                Endpoints = deserializedGraph.Endpoints,
                AsyncSurfaces = []
            };
            Assert.Equal(ComputeCanonicalSha256(preAsyncGraph), pack.ApiGraphSha256);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static string ComputeCanonicalSha256(MApiSecurityGraph graph)
    {
        string canonicalJson = JsonSerializer.Serialize(graph, CanonicalJsonOptions);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
    }

    private sealed class FixedGraphScanner(MApiSecurityGraph graph) : IApiAnatomyScanner
    {
        public MApiSecurityGraph Scan(IServiceProvider serviceProvider) => graph;
    }

    private sealed class StubAsyncSurfaceSimulationModule : ISecurityDeepSimulationModule
    {
        public string Name => "Wave13StubAsyncSurface";

        public Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
            SecurityScenarioContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SecurityDeepSimulationModuleResult
            {
                ProbesExecuted = 1,
                SurfaceRecords =
                [
                    new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "GrpcMethod",
                        ServiceName = "PortCallQueries",
                        MemberName = "GetPortCall",
                        Target = "GRPC /eberth.eliner.v1.PortCallQueries/GetPortCall",
                        Status = "ReachedHandler",
                        ProbesRun = 1
                    }
                ]
            });
        }
    }

    private sealed class DevHeaderCustomAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser) : ISecurityAuthAdapter
    {
        public string SchemeName => "DevHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is not (SecurityPersonaDescriptor.ExpiredToken
                or SecurityPersonaDescriptor.RevokedToken
                or SecurityPersonaDescriptor.TamperedAlgorithm);

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!SupportsPersona(request.Persona))
            {
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                    request.Persona,
                    $"DevHeader scheme does not support {request.Persona}."));
            }

            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string claimTenant, string headerTenant, string user) = request.Persona switch
            {
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch => (ownerTenant, attackerTenant, ownerUser),
                SecurityPersonaDescriptor.CrossTenantAttacker => (attackerTenant, attackerTenant, attackerUser),
                SecurityPersonaDescriptor.IntraTenantNonOwner => (ownerTenant, ownerTenant, attackerUser),
                _ => (ownerTenant, ownerTenant, ownerUser)
            };

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                TenantHeaderName = "X-Site-Code",
                TenantHeaderValue = headerTenant,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Dev-Tenant-Id"] = claimTenant,
                    ["X-Dev-User-Id"] = user
                },
                ClaimTenantId = claimTenant,
                SubjectUserId = user
            });
        }
    }

    private sealed class StaticEntitySeeder(string key, string entityId) : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider serviceProvider,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<string, string> seeded = new Dictionary<string, string> { [key] = entityId };
            return Task.FromResult(seeded);
        }
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public HttpClient CreateClient() => clientFactory();
    }
}
