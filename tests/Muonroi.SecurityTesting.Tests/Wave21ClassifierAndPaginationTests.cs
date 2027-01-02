using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave21ClassifierAndPaginationTests
{
    // =========================================================================
    // Task 1 (G6-c): MSEC307 Local-Decode Misattribution Fix
    // =========================================================================

    [Theory]
    [InlineData("System.FormatException: The input is not a valid Base-64 string as it contains a non-base 64 character.")]
    [InlineData("System.FormatException: Unrecognized Guid format.")]
    [InlineData("System.ArgumentException: Invalid input")]
    [InlineData("System.NullReferenceException: Object reference not set")]
    public void G6c_IsVirtualDownstreamContractArtifact_AlwaysReturnsFalse_WhenNoVirtualGrpcCallOccurred(string diagnostic)
    {
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: false,
                statusCode: 500,
                responseBody: diagnostic,
                diagnostics: diagnostic)
            .Should().BeFalse();

        // Also returns false if an explicitly empty per-request call slice is provided.
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: diagnostic,
                diagnostics: diagnostic,
                interceptedCalls: [])
            .Should().BeFalse();
    }

    [Fact]
    public void G6c_IsVirtualDownstreamContractArtifact_DistinguishesLocalBase64DecodeAfterAuthMiddleware_FromRealBusinessStubArtifact()
    {
        CapturedGrpcCallRecord authVerifyCall = new(
            new Uri("http://auth.local/acme.auth.v1.Auth/VerifyToken"),
            "/acme.auth.v1.Auth/VerifyToken",
            "application/grpc",
            new Dictionary<string, string>(),
            DateTimeOffset.UtcNow);

        CapturedGrpcCallRecord businessGrpcCall = new(
            new Uri("http://orders.local/acme.orders.v1.OrderService/GetOrder"),
            "/acme.orders.v1.OrderService/GetOrder",
            "application/grpc",
            new Dictionary<string, string>(),
            DateTimeOffset.UtcNow);

        // Local Convert.FromBase64String FormatException when ONLY auth middleware VerifyToken ran -> NOT a stub artifact
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: """{"code":"INTERNAL_SERVER_ERROR"}""",
                diagnostics: "System.FormatException: The input is not a valid Base-64 string as it contains a non-base 64 character.",
                interceptedCalls: [authVerifyCall])
            .Should().BeFalse();

        // Genuine business gRPC stub returning empty reply causing Guid.Parse("") FormatException -> STILL a stub artifact
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: """{"code":"INTERNAL_SERVER_ERROR"}""",
                diagnostics: "System.FormatException: Unrecognized Guid format.",
                interceptedCalls: [authVerifyCall, businessGrpcCall])
            .Should().BeTrue();
    }

    [Fact]
    public async Task G6c_BranchFuzz_CoverageFuzz_And_FlowMatrix_ClassifyLocalFromBase64Crash_AsApplicationUnhandledError_EvenWhenAuthSetupHitsVirtualGrpc()
    {
        using MuonroiSecurityWebAppFactory<Wave21LocalBase64DecodeStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AutoVirtualizeExternalDependencies = true,
            AutoVirtualizeGrpcDownstreams = true,
            EnableDeepRuntimeSimulation = true,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 6,
            MaxSimulationRequests = 60,
            MaxFlowDepth = 2,
            SimulationSeed = 0x21212121UL
        });

        using HttpClient client = factory.CreateSecurityClient();

        // Auth adapter deliberately triggers a virtualized gRPC call DURING AuthenticateAsync (request setup)
        // so any module that snapshots virtualGrpcBefore prior to BuildRequestAsync would falsely see hitVirtualGrpc == true!
        ISecurityAuthAdapter grpcCallingAuthAdapter = new DelegateAuthAdapter(
            "VirtualGrpcAuthSetup",
            async (req, ct) =>
            {
                IHttpClientFactory httpFactory = req.HostServices.GetRequiredService<IHttpClientFactory>();
                using HttpClient grpcClient = httpFactory.CreateClient("w21-auth-grpc");
                using HttpRequestMessage grpcReq = new(
                    HttpMethod.Post,
                    "http://127.0.0.1:19899/acme.auth.v1.Auth/VerifyToken")
                {
                    Version = HttpVersion.Version20,
                    Content = new ByteArrayContent([0, 0, 0, 0, 0])
                };
                grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
                using HttpResponseMessage _ = await grpcClient.SendAsync(grpcReq, ct);

                return new SecurityAuthEnvelope
                {
                    Persona = req.Persona,
                    IsSupported = true,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Test-User"] = "user-w21"
                    }
                };
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave21LocalDecodeApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/w21/decode",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/w21/decode",
                        ControllerTypeName = typeof(Wave21LocalBase64Controller).FullName,
                        ActionMethodName = nameof(Wave21LocalBase64Controller.Decode),
                        RequestBodyTypeName = typeof(Wave21DecodeRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/w21/ping",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/w21/ping",
                        ControllerTypeName = typeof(Wave21LocalBase64Controller).FullName,
                        ActionMethodName = "Ping"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            AuthAdapter = grpcCallingAuthAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        // 1. BranchGuidedFuzzSimulationModule -> MSEC307 ApplicationUnhandledError (NEVER VirtualDownstreamContractArtifact)
        BranchGuidedFuzzSimulationModule branchModule = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult branchResult = await branchModule.ExecuteAsync(context);

        MSecurityFinding branchFinding = branchResult.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/w21/decode").Subject;
        branchFinding.Evidence.Should().Contain("Cause=ApplicationUnhandledError");
        branchFinding.Evidence.Should().NotContain("VirtualDownstreamContractArtifact");
        branchFinding.Severity.Should().BeOneOf(MSecuritySeverity.Medium, MSecuritySeverity.High);

        // 2. CoverageGuidedFuzzEngine -> MSEC307 ApplicationUnhandledError (NEVER VirtualDownstreamContractArtifact)
        CoverageGuidedFuzzEngine coverageEngine = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult coverageResult = await coverageEngine.ExecuteAsync(context);

        MSecurityFinding coverageFinding = coverageResult.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/w21/decode").Subject;
        coverageFinding.Evidence.Should().Contain("Cause=ApplicationUnhandledError");
        coverageFinding.Evidence.Should().NotContain("VirtualDownstreamContractArtifact");
        coverageFinding.Severity.Should().BeOneOf(MSecuritySeverity.Medium, MSecuritySeverity.High);

        // 3. CombinatorialFlowMatrixRunner -> MSEC307 Medium (never MSEC303 High and never VirtualDownstreamContractArtifact Info)
        CombinatorialFlowMatrixRunner flowRunner = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult flowResult = await flowRunner.ExecuteAsync(context);

        flowResult.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/w21/decode"
            && f.Severity == MSecuritySeverity.Medium);
        flowResult.Findings.Should().NotContain(f =>
            f.EndpointId == "POST /api/w21/decode"
            && f.Evidence != null
            && f.Evidence.Contains("VirtualDownstreamContractArtifact", StringComparison.Ordinal));
    }

    // =========================================================================
    // Task 2 (G6-a): MSEC003 Pagination Normalization FP Fix
    // =========================================================================

    [Fact]
    public void G6a_StaticPolicyAuditor_SuppressesMsec003_WhenAsyncMediatorHandlerNormalizesPageIndexLowerBound()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave21PaginationMediatorApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/w21/items",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/w21/items",
                        ControllerTypeName = typeof(Wave21PaginationController).FullName,
                        ActionMethodName = nameof(Wave21PaginationController.GetViaMediator),
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "pageIndex",
                                Source = "Query",
                                TypeName = typeof(int).FullName!,
                                IsPaginationParameter = true
                            }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    Mediator = new MMediatorAuthMetadata
                    {
                        RequestTypeName = typeof(Wave21NormalizedPageQuery).FullName!
                    }
                }
            ]
        };

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC003);
    }

    [Fact]
    public void G6a_StaticPolicyAuditor_SuppressesMsec003_WhenControllerNormalizesPageIndexAndPageSizeInIl()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave21PaginationControllerApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/w21/normalized-if",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/w21/normalized-if",
                        ControllerTypeName = typeof(Wave21PaginationController).FullName,
                        ActionMethodName = nameof(Wave21PaginationController.GetWithIfClampAsync),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageIndex", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/w21/normalized-math",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/w21/normalized-math",
                        ControllerTypeName = typeof(Wave21PaginationController).FullName,
                        ActionMethodName = nameof(Wave21PaginationController.GetWithMathMaxAndClamp),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageNumber", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC003);
    }

    [Fact]
    public void G6a_StaticPolicyAuditor_StillEmitsMsec003Medium_WhenNoRangeAndNoClamping_OrWhenPageSizeLacksUpperCap()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave21UnboundedPaginationApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/w21/unbounded",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/w21/unbounded",
                        ControllerTypeName = typeof(Wave21PaginationController).FullName,
                        ActionMethodName = nameof(Wave21PaginationController.GetUnbounded),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageIndex", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/w21/lower-only-pagesize",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/w21/lower-only-pagesize",
                        ControllerTypeName = typeof(Wave21PaginationController).FullName,
                        ActionMethodName = nameof(Wave21PaginationController.GetPageSizeLowerBoundOnly),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        // Unbounded endpoint MUST still emit MSEC003 Medium for both pageIndex and pageSize
        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.Severity == MSecuritySeverity.Medium
            && f.EndpointId == "GET /api/w21/unbounded"
            && f.LocationMember == "pageIndex");
        findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.Severity == MSecuritySeverity.Medium
            && f.EndpointId == "GET /api/w21/unbounded"
            && f.LocationMember == "pageSize");

        // PageSize with lower-bound normalization ONLY (no upper cap) MUST still emit MSEC003 Medium
        // with transparent Evidence annotating HasLowerBound=True (HandlerNormalized); HasUpperBound=False
        MSecurityFinding lowerOnlyFinding = findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.Severity == MSecuritySeverity.Medium
            && f.EndpointId == "GET /api/w21/lower-only-pagesize"
            && f.LocationMember == "pageSize").Subject;
        lowerOnlyFinding.Evidence.Should().Contain("HasLowerBound=True (HandlerNormalized)");
        lowerOnlyFinding.Evidence.Should().Contain("HasUpperBound=False");
    }

    // =========================================================================
    // Task 3 (G6-d): MSEC003 Pairwise Single-Field Attribution Clarity
    // =========================================================================

    [Fact]
    public async Task G6d_ValidationCoverageRunner_SuppressesShadowedPairwiseCrash_AndAttributesPrimaryTriggerField()
    {
        using MuonroiSecurityWebAppFactory<Wave21PairwiseAttributionStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnablePairwiseMultiFieldMutations = true,
            MaxBoundaryMutationsPerEndpoint = 40
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave21PairwiseAttributionApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/w21/shadowed",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/w21/shadowed",
                        ControllerTypeName = nameof(Wave21PairwiseAttributionStartup),
                        ActionMethodName = "Shadowed",
                        RequestBodyTypeName = typeof(Wave21CodeAndQuantityRequest).FullName
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "Code", TypeName = typeof(string).FullName! },
                            new MFieldConstraintDescriptor { FieldPath = "Quantity", TypeName = typeof(int).FullName! }
                        ]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/w21/genuine-pairwise",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/w21/genuine-pairwise",
                        ControllerTypeName = nameof(Wave21PairwiseAttributionStartup),
                        ActionMethodName = "GenuinePairwise",
                        RequestBodyTypeName = typeof(Wave21MinMaxRangeRequest).FullName
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "MinAmount", TypeName = typeof(decimal).FullName! },
                            new MFieldConstraintDescriptor { FieldPath = "MaxAmount", TypeName = typeof(decimal).FullName! }
                        ]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/w21/distinct-pairwise",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/w21/distinct-pairwise",
                        ControllerTypeName = nameof(Wave21PairwiseAttributionStartup),
                        ActionMethodName = "DistinctPairwise",
                        RequestBodyTypeName = typeof(Wave21CodeAndQuantityRequest).FullName
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "Code", TypeName = typeof(string).FullName! },
                            new MFieldConstraintDescriptor { FieldPath = "Quantity", TypeName = typeof(int).FullName! }
                        ]
                    }
                }
            ]
        };

        ValidationCoverageRunner runner = new();
        ValidationCoverageRunResult result = await runner.RunAsync(factory, graph, factory.SecurityOptions);

        // 1. Shadowed pairwise (Code crashes alone with ERR_NUL_BYTE; Quantity never crashes alone):
        //    Only ONE MSEC003 Medium finding (controlled 500, no stack leak) on Code, with transparent primary-trigger attribution — NO duplicate Code+Quantity finding!
        MSecurityFinding shadowedFinding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.EndpointId == "POST /api/w21/shadowed").Subject;
        shadowedFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        shadowedFinding.LocationMember.Should().Be("Code");
        shadowedFinding.Evidence.Should().Contain("PrimaryTriggerField=Code");
        shadowedFinding.Evidence.Should().Contain("IndependentSecondFieldFailure=False");
        shadowedFinding.Evidence.Should().Contain("ShadowedPairwise=Code+Quantity");

        // 2. Genuine cross-field pairwise bug (MinAmount > MaxAmount only crashes together):
        //    Pairwise MSEC003 Medium finding (controlled 500, no stack leak) MUST still be emitted!
        MSecurityFinding genuinePairwise = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.EndpointId == "POST /api/w21/genuine-pairwise").Subject;
        genuinePairwise.Severity.Should().Be(MSecuritySeverity.Medium);
        genuinePairwise.LocationMember.Should().Be("MinAmount+MaxAmount");
        genuinePairwise.Evidence.Should().Contain("PairwiseInvertedNumericRange");

        // 3. Distinct failure signature on pairwise combo (ERR_COMBO_OVERFLOW != ERR_CODE_ONLY):
        //    BOTH Code AND Code+Quantity findings MUST be emitted!
        result.Findings.Should().ContainSingle(f =>
            f.EndpointId == "POST /api/w21/distinct-pairwise" && f.LocationMember == "Code");
        result.Findings.Should().ContainSingle(f =>
            f.EndpointId == "POST /api/w21/distinct-pairwise" && f.LocationMember == "Code+Quantity");
    }

    // =========================================================================
    // Task 4 (eBerth P2): EventConsumer Idempotency Scope Transparency
    // =========================================================================

    [Fact]
    public async Task P2_EventConsumer_TagsIdempotencyScope_BusinessWritesVsInfraBusOnly_InPhaseDetailsAndNotes()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        const string tenantACode = "TENANT-W21-A";
        const string tenantBCode = "TENANT-W21-B";

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = tenantAGuid.ToString("D"),
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = tenantACode,
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Id"] = "22222222-2222-4222-8222-222222222222",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Identifier"] = tenantBCode
            }
        };

        using MuonroiSecurityWebAppFactory<Wave21IdempotencyScopeStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave21IdempotencyScopeApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        // Consumer 1: Real business write (dbo.Shipments) + idempotency check -> IdempotencyScope=BusinessWrites
        SecurityAsyncSurfaceRecord businessSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave21BusinessIdempotentConsumer)).Subject;
        businessSurface.Notes.Should().Contain("Idempotency=Verified");
        businessSurface.Notes.Should().Contain("IdempotencyScope=BusinessWrites");
        businessSurface.Notes.Should().NotContain("IdempotencyScope=InfraBusOnly");

        SecurityAsyncPhaseOutcome businessDup = businessSurface.PhaseOutcomes!
            .Should().ContainSingle(p => p.Phase == "DuplicateRedelivery").Subject;
        businessDup.Outcome.Should().Be("IdempotencyVerified");
        businessDup.Details.Should().NotBeNullOrWhiteSpace();
        businessDup.Details.Should().Contain("IdempotencyScope=BusinessWrites");
        businessDup.Details.Should().NotContain("IdempotencyScope=InfraBusOnly");

        // Consumer 2: Infra bus writes ONLY (tcis_bus.Inbox + tcis_bus.Published, both NotInModel under Gate item 5)
        // -> NotEvaluated tagged IdempotencyScope=InfraBusOnly + PassiveReason=NotInModel (never misclassified as BusinessWrites)
        SecurityAsyncSurfaceRecord busOnlySurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave21InfraBusPublishedIdempotentConsumer)).Subject;
        busOnlySurface.Notes.Should().Contain("BusinessEffect=InfraBusWritesOnly");
        busOnlySurface.Notes.Should().Contain("PassiveReason=NotInModel");
        busOnlySurface.Notes.Should().Contain("IdempotencyScope=InfraBusOnly");
        busOnlySurface.Notes.Should().NotContain("IdempotencyScope=BusinessWrites");

        SecurityAsyncPhaseOutcome busOnlyDup = busOnlySurface.PhaseOutcomes!
            .Should().ContainSingle(p => p.Phase == "DuplicateRedelivery").Subject;
        busOnlyDup.Outcome.Should().Be("NotEvaluated");
        busOnlyDup.Details.Should().NotBeNullOrWhiteSpace();
        busOnlyDup.Details.Should().Contain("IdempotencyScope=InfraBusOnly");
        busOnlyDup.Details.Should().NotContain("IdempotencyScope=BusinessWrites");

        // Consumer 3: Infra inbox+outbox only (no substantive inserts on Run 1) -> NotEvaluated tagged IdempotencyScope=InfraBusOnly
        SecurityAsyncSurfaceRecord inboxOutboxSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave21InfraInboxOutboxOnlyConsumer)).Subject;
        inboxOutboxSurface.Notes.Should().Contain("IdempotencyScope=InfraBusOnly");

        SecurityAsyncPhaseOutcome inboxOutboxDup = inboxOutboxSurface.PhaseOutcomes!
            .Should().ContainSingle(p => p.Phase == "DuplicateRedelivery").Subject;
        inboxOutboxDup.Outcome.Should().Be("NotEvaluated");
        inboxOutboxDup.Details.Should().Contain("IdempotencyScope=InfraBusOnly");
    }

    // =========================================================================
    // Test Fixtures — Task 1 (G6-c)
    // =========================================================================

    public sealed class Wave21DecodeRequest
    {
        public string Payload { get; set; } = string.Empty;
    }

    [ApiController]
    [Route("api/w21")]
    public sealed class Wave21LocalBase64Controller : ControllerBase
    {
        [HttpPost("decode")]
        [AllowAnonymous]
        public IActionResult Decode([FromBody] Wave21DecodeRequest request)
        {
            if (string.Equals(request.Payload, "TRIGGER_LOCAL_DECODE", StringComparison.Ordinal))
            {
                // Local Base64 decode on user input BEFORE any virtual gRPC call ever runs!
                byte[] decoded = Convert.FromBase64String("not-valid-base64!!!");
                return Ok(new { length = decoded.Length });
            }

            // Also fail on any non-base64 fuzzed input
            byte[] bytes = Convert.FromBase64String(request.Payload ?? "not-valid-base64!!!");
            return Ok(new { length = bytes.Length });
        }
    }

    public sealed class Wave21LocalBase64DecodeStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("w21-auth-grpc");
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(static errApp => errApp.Run(static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"code":"INTERNAL_SERVER_ERROR"}""");
            }));
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/w21/ping", () => Results.Ok(new { ok = true }))
                    .WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapPost("/api/w21/decode", (Wave21DecodeRequest req) =>
                {
                    // Local Base64 decode on user input BEFORE any virtual gRPC call ever runs!
                    byte[] bytes = Convert.FromBase64String(req.Payload ?? "not-valid-base64!!!");
                    return Results.Ok(new { length = bytes.Length });
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    // =========================================================================
    // Test Fixtures — Task 2 (G6-a)
    // =========================================================================

    public interface IRequestHandler<in TRequest, TResponse>
    {
        Task<TResponse> Handle(TRequest request, CancellationToken cancellationToken);
    }

    public sealed class Wave21NormalizedPageQuery
    {
        public int PageIndex { get; set; }
    }

    public sealed class Wave21NormalizedPageQueryHandler : IRequestHandler<Wave21NormalizedPageQuery, string>
    {
        public async Task<string> Handle(Wave21NormalizedPageQuery request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            int pageIndex = request.PageIndex;
            if (pageIndex < 1)
            {
                pageIndex = 1;
            }

            return $"page={pageIndex}";
        }
    }

    [ApiController]
    [Route("api/w21")]
    public sealed class Wave21PaginationController : ControllerBase
    {
        [HttpGet("items")]
        [Authorize]
        public Task<IActionResult> GetViaMediator([FromQuery] int pageIndex = 1)
            => Task.FromResult<IActionResult>(Ok(pageIndex));

        [HttpGet("normalized-if")]
        [Authorize]
        public async Task<IActionResult> GetWithIfClampAsync([FromQuery] int pageIndex = 1, [FromQuery] int pageSize = 20)
        {
            await Task.Yield();
            if (pageIndex <= 0)
            {
                pageIndex = 1;
            }

            if (pageSize <= 0)
            {
                pageSize = 20;
            }

            if (pageSize > 100)
            {
                pageSize = 100;
            }

            return Ok(new { pageIndex, pageSize });
        }

        [HttpGet("normalized-math")]
        [Authorize]
        public IActionResult GetWithMathMaxAndClamp([FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 20)
        {
            int effectivePage = Math.Max(1, pageNumber);
            int effectiveSize = Math.Clamp(pageSize, 1, 100);
            return Ok(new { effectivePage, effectiveSize });
        }

        [HttpGet("unbounded")]
        [Authorize]
        public IActionResult GetUnbounded([FromQuery] int pageIndex = 1, [FromQuery] int pageSize = 20)
        {
            List<string> items = ["a", "b"];
            int offset = (pageIndex - 1) * pageSize;
            if (items.Count > 0)
            {
                return Ok(new { offset, count = items.Count });
            }

            return Ok(Array.Empty<string>());
        }

        [HttpGet("lower-only-pagesize")]
        [Authorize]
        public IActionResult GetPageSizeLowerBoundOnly([FromQuery] int pageSize = 20)
        {
            if (pageSize <= 0)
            {
                pageSize = 20;
            }

            return Ok(new { pageSize });
        }
    }

    // =========================================================================
    // Test Fixtures — Task 3 (G6-d)
    // =========================================================================

    public sealed class Wave21CodeAndQuantityRequest
    {
        public string? Code { get; set; }
        public int Quantity { get; set; }
    }

    public sealed class Wave21MinMaxRangeRequest
    {
        public decimal MinAmount { get; set; }
        public decimal MaxAmount { get; set; }
    }

    public sealed class Wave21PairwiseAttributionStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                // Crashes ONLY because Code contains '\0' (same error code on single-field & pairwise; Quantity never crashes alone)
                endpoints.MapPost("/api/w21/shadowed", (Wave21CodeAndQuantityRequest req) =>
                {
                    if (req.Code is not null && req.Code.Contains('\0', StringComparison.Ordinal))
                    {
                        return Results.Json(
                            new { code = "ERR_NUL_BYTE", traceId = Guid.NewGuid().ToString("D") },
                            statusCode: StatusCodes.Status500InternalServerError);
                    }

                    return Results.Ok(new { ok = true });
                }).WithMetadata(new AllowAnonymousAttribute());

                // Crashes ONLY on genuine cross-field interaction MinAmount > MaxAmount (single-field extremes rejected with 400)
                endpoints.MapPost("/api/w21/genuine-pairwise", (Wave21MinMaxRangeRequest req) =>
                {
                    if (req.MinAmount <= 0m || req.MinAmount > 1_000_000m || req.MaxAmount <= 0m || req.MaxAmount > 1_000_000m)
                    {
                        return Results.BadRequest(new { code = "ERR_OUT_OF_BOUNDS" });
                    }

                    if (req.MinAmount > req.MaxAmount)
                    {
                        return Results.Json(
                            new { code = "ERR_INVERTED_RANGE", traceId = Guid.NewGuid().ToString("D") },
                            statusCode: StatusCodes.Status500InternalServerError);
                    }

                    return Results.Ok(new { ok = true });
                }).WithMetadata(new AllowAnonymousAttribute());

                // Crashes with DIFFERENT error code when Code has '\0' AND Quantity == int.MaxValue
                endpoints.MapPost("/api/w21/distinct-pairwise", (Wave21CodeAndQuantityRequest req) =>
                {
                    if (req.Code is not null && req.Code.Contains('\0', StringComparison.Ordinal))
                    {
                        if (req.Quantity == int.MaxValue)
                        {
                            return Results.Json(
                                new { code = "ERR_COMBO_OVERFLOW", traceId = Guid.NewGuid().ToString("D") },
                                statusCode: StatusCodes.Status500InternalServerError);
                        }

                        return Results.Json(
                            new { code = "ERR_CODE_ONLY", traceId = Guid.NewGuid().ToString("D") },
                            statusCode: StatusCodes.Status500InternalServerError);
                    }

                    return Results.Ok(new { ok = true });
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    // =========================================================================
    // Test Fixtures — Task 4 (eBerth P2)
    // =========================================================================

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class Wave21BusinessShipmentEvent
    {
        public Guid EventId { get; set; }
        public Guid TenantId { get; set; }
        public string ReferenceNo { get; set; } = string.Empty;
    }

    public sealed class Wave21InfraPublishedEvent
    {
        public Guid EventId { get; set; }
        public Guid TenantId { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    public sealed class Wave21InfraInboxOnlyEvent
    {
        public Guid EventId { get; set; }
        public Guid TenantId { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    public sealed class Wave21IdempotencyDbContext(DbContextOptions<Wave21IdempotencyDbContext> options) : DbContext(options)
    {
        public DbSet<Wave21ShipmentRow> Shipments => Set<Wave21ShipmentRow>();
    }

    public sealed class Wave21ShipmentRow
    {
        public int Id { get; set; }
        public string ReferenceNo { get; set; } = string.Empty;
    }

    public sealed class Wave21BusinessIdempotentConsumer(Wave21IdempotencyDbContext db)
        : INotificationHandler<Wave21BusinessShipmentEvent>
    {
        private static readonly HashSet<Guid> ProcessedIds = [];

        public async Task Handle(Wave21BusinessShipmentEvent evt, CancellationToken ct)
        {
            if (evt.EventId == Guid.Empty)
            {
                return;
            }

            if (!ProcessedIds.Add(evt.EventId))
            {
                return;
            }

            try
            {
                await db.Database.ExecuteSqlRawAsync("ATTACH DATABASE ':memory:' AS dbo;", ct);
            }
            catch (SqliteException ex)
            {
                System.Diagnostics.Trace.WriteLine($"[Wave21BusinessIdempotentConsumer] ATTACH dbo skipped: {ex.Message}");
            }

            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS dbo.Shipments (Id INTEGER PRIMARY KEY AUTOINCREMENT, ReferenceNo TEXT);",
                ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [dbo].[Shipments] (ReferenceNo) VALUES ({0});",
                [evt.ReferenceNo],
                ct);
        }
    }

    public sealed class Wave21InfraBusPublishedIdempotentConsumer(Wave21IdempotencyDbContext db)
        : INotificationHandler<Wave21InfraPublishedEvent>
    {
        private static readonly HashSet<Guid> ProcessedIds = [];

        public async Task Handle(Wave21InfraPublishedEvent evt, CancellationToken ct)
        {
            if (evt.EventId == Guid.Empty)
            {
                return;
            }

            if (!ProcessedIds.Add(evt.EventId))
            {
                return;
            }

            try
            {
                await db.Database.ExecuteSqlRawAsync("ATTACH DATABASE ':memory:' AS tcis_bus;", ct);
            }
            catch (SqliteException ex)
            {
                System.Diagnostics.Trace.WriteLine($"[Wave21InfraBusPublishedIdempotentConsumer] ATTACH tcis_bus skipped: {ex.Message}");
            }

            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS tcis_bus.Inbox (Id INTEGER PRIMARY KEY AUTOINCREMENT, EventId TEXT);",
                ct);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS tcis_bus.Published (Id INTEGER PRIMARY KEY AUTOINCREMENT, EventId TEXT);",
                ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [tcis_bus].[Inbox] (EventId) VALUES ({0});",
                [evt.EventId.ToString("D")],
                ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [tcis_bus].[Published] (EventId) VALUES ({0});",
                [evt.EventId.ToString("D")],
                ct);
        }
    }

    public sealed class Wave21InfraInboxOutboxOnlyConsumer(Wave21IdempotencyDbContext db)
        : INotificationHandler<Wave21InfraInboxOnlyEvent>
    {
        public async Task Handle(Wave21InfraInboxOnlyEvent evt, CancellationToken ct)
        {
            if (evt.EventId == Guid.Empty)
            {
                return;
            }

            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS tcis_bus_inbox (Id INTEGER PRIMARY KEY AUTOINCREMENT, EventId TEXT);",
                ct);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS OutboxMessages (Id INTEGER PRIMARY KEY AUTOINCREMENT, EventId TEXT);",
                ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO tcis_bus_inbox (EventId) VALUES ({0});",
                [evt.EventId.ToString("D")],
                ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO OutboxMessages (EventId) VALUES ({0});",
                [evt.EventId.ToString("D")],
                ct);
        }
    }

    public sealed class Wave21IdempotencyScopeStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave21IdempotencyDbContext>(opt => opt.UseSqlite("DataSource=:memory:"));
            services.AddScoped<INotificationHandler<Wave21BusinessShipmentEvent>, Wave21BusinessIdempotentConsumer>();
            services.AddScoped<INotificationHandler<Wave21InfraPublishedEvent>, Wave21InfraBusPublishedIdempotentConsumer>();
            services.AddScoped<INotificationHandler<Wave21InfraInboxOnlyEvent>, Wave21InfraInboxOutboxOnlyConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }
}
