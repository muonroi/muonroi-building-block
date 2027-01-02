using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Scenarios;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave28OssPrecisionTests
{
    // =========================================================================
    // 1. Peer SQL Write-Kind, MutationReferencedIds, InsertReferencedIds & PeerServiceProviders
    // =========================================================================

    [Fact]
    public async Task Deliverable1_MeshHost_TracksInsertUpdateDeleteCounts_SeparatesMutationVsInsertIds_AndExposesPeerServiceProviders()
    {
        Guid existingId = Guid.Parse("aaaaaaaa-2801-4801-8801-280100000001");
        Guid insertedId = Guid.Parse("bbbbbbbb-2801-4801-8801-280100000002");
        Guid deleteTargetId = Guid.Parse("cccccccc-2801-4801-8801-280100000003");
        Guid secretPasswordGuid = Guid.Parse("dddddddd-2801-4801-8801-280100000004");

        using SqliteConnection sharedPeerConnection = new("DataSource=:memory:");
        await sharedPeerConnection.OpenAsync();

        await using SecurityMeshHost mesh = new();
        mesh.AddService<Wave28SqlGatewayStartup>(
                "gateway",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<Wave28SqlPeerStartup>(
                "catalog-peer",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                configureServices: services =>
                {
                    services.AddSingleton(sharedPeerConnection);
                    services.AddDbContext<Wave28CatalogDbContext>((sp, opts) =>
                        opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
                })
            .RouteHttp("gateway", "https://catalog.internal", "catalog-peer");

        // Before starting any service, PeerServiceProviders must be empty (does not eagerly boot unstarted hosts).
        mesh.PeerServiceProviders.Should().BeEmpty();

        await mesh.SeedServiceAsync("catalog-peer", async (sp, ct) =>
        {
            using IServiceScope scope = sp.CreateScope();
            Wave28CatalogDbContext db = scope.ServiceProvider.GetRequiredService<Wave28CatalogDbContext>();
            await db.Database.EnsureCreatedAsync(ct);
            db.Items.Add(new Wave28CatalogItem { Id = existingId, Name = "Existing" });
            db.Items.Add(new Wave28CatalogItem { Id = deleteTargetId, Name = "Disposable" });
            await db.SaveChangesAsync(ct);
        });

        using HttpClient gatewayClient = mesh.CreateClient("gateway");

        // Both started services are exposed via thread-safe PeerServiceProviders snapshot.
        IReadOnlyDictionary<string, IServiceProvider> providers = mesh.PeerServiceProviders;
        providers.Should().ContainKey("catalog-peer");
        providers.Should().ContainKey("gateway");
        using (IServiceScope inspectScope = providers["catalog-peer"].CreateScope())
        {
            Wave28CatalogDbContext peerDb = inspectScope.ServiceProvider.GetRequiredService<Wave28CatalogDbContext>();
            (await peerDb.Items.CountAsync()).Should().Be(2);
        }

        // Hop 1: SELECT existingId + INSERT insertedId (+ passive AuditLogs INSERT)
        const string corrInsert = "corr-w28-insert-01";
        using (HttpRequestMessage req = new(HttpMethod.Post, $"/api/gw/create/{insertedId:D}?readId={existingId:D}&pwd={secretPasswordGuid:D}"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrInsert);
            using HttpResponseMessage resp = await gatewayClient.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord insertHop = mesh.GetCallsByCorrelationId(corrInsert).Should().ContainSingle().Subject;
        insertHop.PeerSqlReadCount.Should().BeGreaterThanOrEqualTo(1);
        insertHop.PeerSqlWriteCount.Should().Be(1);
        insertHop.PeerSqlInsertCount.Should().Be(1);
        insertHop.PeerSqlUpdateCount.Should().Be(0);
        insertHop.PeerSqlDeleteCount.Should().Be(0);
        insertHop.PeerSqlInsertReferencedIds.Should().Contain(insertedId.ToString("D"));
        insertHop.PeerSqlInsertReferencedIds.Should().NotContain(secretPasswordGuid.ToString("D"));
        insertHop.PeerSqlMutationReferencedIds.Should().BeEmpty("SELECT and pure INSERT IDs must NOT appear in MutationReferencedIds");

        // Hop 2: SELECT + UPDATE existingId
        const string corrUpdate = "corr-w28-update-02";
        using (HttpRequestMessage req = new(HttpMethod.Post, $"/api/gw/update/{existingId:D}"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrUpdate);
            using HttpResponseMessage resp = await gatewayClient.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord updateHop = mesh.GetCallsByCorrelationId(corrUpdate).Should().ContainSingle().Subject;
        updateHop.PeerSqlWriteCount.Should().Be(1);
        updateHop.PeerSqlInsertCount.Should().Be(0);
        updateHop.PeerSqlUpdateCount.Should().Be(1);
        updateHop.PeerSqlDeleteCount.Should().Be(0);
        updateHop.PeerSqlMutationReferencedIds.Should().Contain(existingId.ToString("D"));
        updateHop.PeerSqlInsertReferencedIds.Should().BeEmpty();

        // Hop 3: DELETE deleteTargetId
        const string corrDelete = "corr-w28-delete-03";
        using (HttpRequestMessage req = new(HttpMethod.Post, $"/api/gw/delete/{deleteTargetId:D}"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrDelete);
            using HttpResponseMessage resp = await gatewayClient.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord deleteHop = mesh.GetCallsByCorrelationId(corrDelete).Should().ContainSingle().Subject;
        deleteHop.PeerSqlWriteCount.Should().Be(1);
        deleteHop.PeerSqlInsertCount.Should().Be(0);
        deleteHop.PeerSqlUpdateCount.Should().Be(0);
        deleteHop.PeerSqlDeleteCount.Should().Be(1);
        deleteHop.PeerSqlMutationReferencedIds.Should().Contain(deleteTargetId.ToString("D"));
        deleteHop.PeerSqlInsertReferencedIds.Should().BeEmpty();
    }

    [Fact]
    public void Deliverable1_SummarizeCommands_HandlesMergeAndExcludesPassiveWriteOnlySinkInserts()
    {
        List<ObservedSqlCommand> commands =
        [
            new("SELECT", "Orders", "SELECT * FROM Orders WHERE Id = @id", true, DateTimeOffset.UtcNow, ["11111111-1111-1111-1111-111111111111"]),
            new("INSERT", "Orders", "INSERT INTO Orders (Id) VALUES (@id)", true, DateTimeOffset.UtcNow, ["22222222-2222-2222-2222-222222222222"]),
            new("UPDATE", "Orders", "UPDATE Orders SET Status = 'Paid' WHERE Id = @id", true, DateTimeOffset.UtcNow, ["33333333-3333-3333-3333-333333333333"]),
            new("MERGE", "Orders", "MERGE INTO Orders USING ... WHERE Id = @id", true, DateTimeOffset.UtcNow, ["44444444-4444-4444-4444-444444444444"]),
            new("INSERT", "AuditLogs", "INSERT INTO AuditLogs (Id) VALUES (@id)", true, DateTimeOffset.UtcNow, ["55555555-5555-5555-5555-555555555555"]),
            new("DELETE", "AuditLogs", "DELETE FROM AuditLogs WHERE Id = @id", true, DateTimeOffset.UtcNow, ["66666666-6666-6666-6666-666666666666"])
        ];

        ScopedSqlCommandSummary summary = ScopedEfSqlAuditListener.SummarizeCommands(
            commands,
            cmd => string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                && string.Equals(cmd.TableName, "AuditLogs", StringComparison.OrdinalIgnoreCase)
                    ? WriteSinkPassiveReason.WriteOnlySink
                    : WriteSinkPassiveReason.None);

        summary.ReadCount.Should().Be(1);
        // Gate item 5 Rule 1: DELETE FROM AuditLogs counts as substantive; only pure INSERT to WriteOnlySink is passive.
        summary.WriteCount.Should().Be(4);
        summary.InsertCount.Should().Be(1);
        summary.UpdateCount.Should().Be(1);
        summary.DeleteCount.Should().Be(2);
        summary.PassiveWriteCount.Should().Be(1);
        summary.PassiveWriteReasons.Should().Equal([WriteSinkPassiveReason.WriteOnlySink]);
        summary.InsertReferencedIds.Should().Equal(["22222222-2222-2222-2222-222222222222"]);
        summary.MutationReferencedIds.Should().Equal([
            "33333333-3333-3333-3333-333333333333",
            "44444444-4444-4444-4444-444444444444",
            "66666666-6666-6666-6666-666666666666"
        ]);
        summary.MutationReferencedIds.Should().NotContain("11111111-1111-1111-1111-111111111111");
        summary.MutationReferencedIds.Should().NotContain("22222222-2222-2222-2222-222222222222");
        summary.MutationReferencedIds.Should().NotContain("55555555-5555-5555-5555-555555555555");
    }

    // =========================================================================
    // 2. N4 (P1): Runtime MSEC003 Always-Failing Baseline Consolidation -> Single MSEC307
    // =========================================================================

    [Fact]
    public async Task Deliverable2_N4_AlwaysFailingQueryEndpoint_ConsolidatesPerParameterMsec003IntoSingleMsec307_WhilePreservingRealBoundaryMsec003()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = Environments.Production,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableDeepRuntimeSimulation = true,
            EnablePairwiseMultiFieldMutations = true,
            MaxBoundaryMutationsPerEndpoint = 40
        };

        using MuonroiSecurityWebAppFactory<Wave28BaselineSqlErrorStartup> factory = new(options);

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28ArticlesApp",
            Posture = new MApiRuntimePostureMetadata { EnvironmentName = Environments.Production },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/articles/eport",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/articles/eport",
                        ControllerTypeName = typeof(Wave28ArticlesController).FullName,
                        ActionMethodName = nameof(Wave28ArticlesController.GetEportArticles),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageIndex", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "input", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true },
                            new MApiParameterDescriptor { Name = "tenantId", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true },
                            new MApiParameterDescriptor { Name = "fromDate", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true },
                            new MApiParameterDescriptor { Name = "toDate", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/articles/healthy-baseline",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/articles/healthy-baseline",
                        ControllerTypeName = typeof(Wave28ArticlesController).FullName,
                        ActionMethodName = nameof(Wave28ArticlesController.GetWithHealthyBaseline),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        ValidationCoverageRunner runner = new();
        ValidationCoverageRunResult result = await runner.RunAsync(factory, graph, options);

        // Always-failing endpoint: 0 MSEC003 findings, exactly 1 MSEC307 Medium with BaselineAlwaysFails=True + ServerException
        result.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.EndpointId == "GET /api/v1/articles/eport");

        MSecurityFinding baselineFinding = result.Findings.Should()
            .ContainSingle(f => f.EndpointId == "GET /api/v1/articles/eport")
            .Subject;
        baselineFinding.RuleId.Should().Be(MSecurityRuleIds.MSEC307);
        baselineFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        baselineFinding.Evidence.Should().Contain("BaselineAlwaysFails=True");
        baselineFinding.Evidence.Should().Contain("ServerException=InvalidOperationException");
        baselineFinding.Evidence.Should().Contain("Incorrect syntax near");
        baselineFinding.Evidence.Should().Contain("SuppressedBoundaryFieldCount=6");
        baselineFinding.Message.Should().Contain("valid baseline input");

        // Healthy baseline endpoint (returns 200 on pageSize=10, 500 on pageSize<=0): MUST still emit MSEC003!
        MSecurityFinding boundaryFinding = result.Findings.Should()
            .ContainSingle(f => f.EndpointId == "GET /api/v1/articles/healthy-baseline")
            .Subject;
        boundaryFinding.RuleId.Should().Be(MSecurityRuleIds.MSEC003);
        boundaryFinding.LocationMember.Should().Be("pageSize");
        boundaryFinding.Evidence.Should().NotContain("BaselineAlwaysFails=True");
    }

    [Fact]
    public async Task Deliverable2_N4_MeshBackedAlwaysFailingEndpoint_IncludesMeshGrpcErrorInConsolidatedMsec307()
    {
        await using SecurityMeshHost mesh = new();
        mesh.AddService<Wave28ArticlesMeshGatewayStartup>(
                "articles-gateway",
                configureOptions: static o =>
                {
                    o.EnvironmentName = Environments.Production;
                    o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                    o.EnableDeepRuntimeSimulation = true;
                })
            .AddService<Wave28ArticlesMeshPeerStartup>(
                "articles-peer",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .RouteGrpc("articles-gateway", "https://articles-peer.internal", "articles-peer");

        _ = mesh.GetServiceProvider("articles-peer");
        IServiceProvider gwServices = mesh.GetServiceProvider("articles-gateway");
        StubMeshHostContext hostContext = new(gwServices, () => mesh.CreateClient("articles-gateway"));

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28MeshArticlesApp",
            Posture = new MApiRuntimePostureMetadata { EnvironmentName = Environments.Production },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/articles",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/articles",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageIndex", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "input", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        ValidationCoverageRunner runner = new();
        ValidationCoverageRunResult result = await runner.RunAsync(hostContext, graph, new MuonroiSecurityTestOptions
        {
            EnvironmentName = Environments.Production,
            EnablePairwiseMultiFieldMutations = true,
            MaxBoundaryMutationsPerEndpoint = 24
        });

        result.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC003);
        MSecurityFinding consolidated = result.Findings.Should().ContainSingle().Subject;
        consolidated.RuleId.Should().Be(MSecurityRuleIds.MSEC307);
        consolidated.Severity.Should().Be(MSecuritySeverity.Medium);
        consolidated.Evidence.Should().Contain("BaselineAlwaysFails=True");
        consolidated.Evidence.Should().Contain("MeshGrpcError=articles-peer /acme.articles.v1.ArticleGrpc/GetArticles (GrpcStatus=2");
    }

    // =========================================================================
    // 3. N5 (P1): MSEC310 gRPC Unknown (Status 2) Unhandled Handler Crashes
    // =========================================================================

    [Fact]
    public async Task Deliverable3_N5_GrpcUnknownStatus2HandlerCrashes_DetectedInMsec309AndMsec310_DistinguishingCallerContextAndExplicitAppRpcException()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false
        };

        using MuonroiSecurityWebAppFactory<Wave28GrpcUnknownStatusStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();
        GrpcServerSecuritySimulationModule module = new(options);

        SecurityScenarioContext ctx = new()
        {
            HostContext = factory,
            Client = client,
            Graph = new MApiSecurityGraph(),
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(ctx);

        // 1. MSEC309 consolidated service finding counts status-2 unhandled crashes + status-13 crash in AnonymousInternalCrashRpcs,
        //    while keeping explicit app RpcException(Unknown, "custom detail") in AnonymousOtherHandlerStatusRpcs!
        MSecurityFinding msec309 = result.Findings
            .Should().ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC309)
            .Subject;

        msec309.Evidence.Should().Contain("AnonymousInternalCrashCount=3");
        msec309.Evidence.Should().Contain("AnonymousOtherHandlerStatusCount=1");
        msec309.Evidence.Should().Contain("BrokenSqlUnknownRpc");
        msec309.Evidence.Should().Contain("MissingWorkContextUnknownRpc");
        msec309.Evidence.Should().Contain("InternalStatus13Rpc");
        msec309.Evidence.Should().Contain("AnonymousOtherHandlerStatusRpcs=[ExplicitAppBusinessUnknownRpc]");

        // 2. BrokenSqlUnknownRpc (status 2 + unhandled InvalidOperationException): MSEC310 Medium + InputOrHandlerException + HandlerFrame
        MSecurityFinding sqlCrash = result.Findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave28.v1.AdminGrpc/BrokenSqlUnknownRpc")
            .Subject;
        sqlCrash.Severity.Should().Be(MSecuritySeverity.Medium);
        sqlCrash.Evidence.Should().Contain("GrpcStatus=2");
        sqlCrash.Evidence.Should().Contain("CrashCategory=InputOrHandlerException");
        sqlCrash.Evidence.Should().Contain("HandlerFrame=");
        sqlCrash.Evidence.Should().Contain("ExecuteBrokenSqlCore");

        // 3. MissingWorkContextUnknownRpc (status 2 + NullReferenceException in FakeWorkContext.GetRequiredUserId):
        //    MSEC310 Low + MissingAnonymousCallerContext + HandlerFrame
        MSecurityFinding contextCrash = result.Findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave28.v1.AdminGrpc/MissingWorkContextUnknownRpc")
            .Subject;
        contextCrash.Severity.Should().Be(MSecuritySeverity.Low);
        contextCrash.Evidence.Should().Contain("GrpcStatus=2");
        contextCrash.Evidence.Should().Contain("CrashCategory=MissingAnonymousCallerContext");
        contextCrash.Evidence.Should().Contain("TriggerReachability=EmptyAmbientContextOnly");
        contextCrash.Evidence.Should().Contain("HandlerFrame=");

        // 4. ExplicitAppBusinessUnknownRpc (status 2 with custom business message & no unhandled non-RpcException CLR exception):
        //    MUST NOT emit MSEC310!
        result.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC310
            && f.EndpointId == "GRPC /acme.wave28.v1.AdminGrpc/ExplicitAppBusinessUnknownRpc");

        // 5. InternalStatus13Rpc (status 13 + FormatException): MSEC310 Medium preserved
        MSecurityFinding internal13Crash = result.Findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave28.v1.AdminGrpc/InternalStatus13Rpc")
            .Subject;
        internal13Crash.Severity.Should().Be(MSecuritySeverity.Medium);
        internal13Crash.Evidence.Should().Contain("GrpcStatus=13");
        internal13Crash.Evidence.Should().Contain("CrashCategory=InputOrHandlerException");
        internal13Crash.Evidence.Should().Contain("HandlerFrame=");
    }

    // =========================================================================
    // 4. N9 (P2): MSEC205 Severity Calibration & Peer-Call Evidence
    // =========================================================================

    [Fact]
    public async Task Deliverable4_N9_BulkAmplification_CalibratesZeroSuccessAndErrorEnvelopeToMedium_AndRecordsPeerCallTelemetry()
    {
        await using SecurityMeshHost mesh = new();
        mesh.AddService<Wave28BulkGatewayStartup>(
                "bulk-gateway",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<Wave28BulkPeerStartup>(
                "config-peer",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .RouteHttp("bulk-gateway", "https://config.internal", "config-peer");

        _ = mesh.GetServiceProvider("config-peer");
        IServiceProvider gatewayServices = mesh.GetServiceProvider("bulk-gateway");
        using HttpClient gatewayClient = mesh.CreateClient("bulk-gateway");

        StubMeshHostContext hostContext = new(gatewayServices, () => mesh.CreateClient("bulk-gateway"));
        hostContext.Properties["OwnerBaselineStatusByEndpoint"] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["POST /api/v1/tenant-configs/mass"] = StatusCodes.Status400BadRequest
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28BulkApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/tenant-configs/import",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/tenant-configs/import"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/tenant-configs/batch",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/tenant-configs/batch"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/tenant-configs/bulk",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/tenant-configs/bulk"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/tenant-configs/mass",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/tenant-configs/mass"
                    }
                }
            ]
        };

        BulkAmplificationAndRateLimitScenario scenario = new(itemCount: 15);
        SecurityScenarioResult result = await scenario.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = hostContext,
            Graph = graph,
            Client = gatewayClient,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        // 1. successCount == 0 with failedCount == 15 and 15 peer gRPC calls -> Medium with full peer evidence
        MSecurityFinding zeroSuccess = result.Findings.Should()
            .ContainSingle(f => f.EndpointId == "POST /api/v1/tenant-configs/import")
            .Subject;
        zeroSuccess.RuleId.Should().Be(MSecurityRuleIds.MSEC205);
        zeroSuccess.Severity.Should().Be(MSecuritySeverity.Medium);
        zeroSuccess.Evidence.Should().Contain("PeerCallCount=15");
        zeroSuccess.Evidence.Should().Contain("TopPeerMethod=/acme.config.v1.ConfigGrpc/CreateOrUpdateTenantConfig");
        zeroSuccess.Evidence.Should().Contain("SuccessCount=0");
        zeroSuccess.Evidence.Should().Contain("FailedCount=15");

        // 2. successCount == 15 with 15 peer gRPC calls -> stays High with full peer evidence
        MSecurityFinding realSuccess = result.Findings.Should()
            .ContainSingle(f => f.EndpointId == "POST /api/v1/tenant-configs/batch")
            .Subject;
        realSuccess.Severity.Should().Be(MSecuritySeverity.High);
        realSuccess.Evidence.Should().Contain("PeerCallCount=15");
        realSuccess.Evidence.Should().Contain("TopPeerMethod=/acme.config.v1.ConfigGrpc/CreateOrUpdateTenantConfig");
        realSuccess.Evidence.Should().Contain("SuccessCount=15");

        // 3. Logical error envelope (isSuccess == false) -> Medium
        MSecurityFinding errorEnvelope = result.Findings.Should()
            .ContainSingle(f => f.EndpointId == "POST /api/v1/tenant-configs/bulk")
            .Subject;
        errorEnvelope.Severity.Should().Be(MSecuritySeverity.Medium);
        errorEnvelope.Evidence.Should().Contain("IsErrorEnvelope=True");

        // 4. Owner baseline failed with 400 + opaque 200 response -> Medium
        MSecurityFinding ownerBaselineFailed = result.Findings.Should()
            .ContainSingle(f => f.EndpointId == "POST /api/v1/tenant-configs/mass")
            .Subject;
        ownerBaselineFailed.Severity.Should().Be(MSecuritySeverity.Medium);
        ownerBaselineFailed.Evidence.Should().Contain("OwnerBaselineStatus=400");
    }

    // =========================================================================
    // 5. N10 (P2): Static MSEC003 HasLowerBound=True (HandlerNormalized) Accuracy & Source Proof
    // =========================================================================

    [Fact]
    public void Deliverable5_N10_StaticPolicyAuditor_DoesNotFalsePositiveHandlerNormalizedOnUnboundedAsyncPassthrough_AndCitesNormalizedAtWhenRealClampExists()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28StaticPaginationApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/articles",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/articles",
                        ControllerTypeName = typeof(Wave28StaticPaginationController).FullName,
                        ActionMethodName = nameof(Wave28StaticPaginationController.GetUnboundedAsync),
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
                    EndpointId = "GET /api/v1/articles/equality-only",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/articles/equality-only",
                        ControllerTypeName = typeof(Wave28StaticPaginationController).FullName,
                        ActionMethodName = nameof(Wave28StaticPaginationController.GetEqualityOnlyNoLowerBound),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/articles/lower-clamped",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/articles/lower-clamped",
                        ControllerTypeName = typeof(Wave28StaticPaginationController).FullName,
                        ActionMethodName = nameof(Wave28StaticPaginationController.GetLowerClampedPageSizeAsync),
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

        // 1. Unbounded async pass-through (new Query(pageIndex, pageSize, input) + unrelated count > 0 check):
        //    MUST report HasLowerBound=False; HasUpperBound=False (NEVER HandlerNormalized!) and no NormalizedAt=
        MSecurityFinding unboundedPageSize = findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC003
                && f.EndpointId == "GET /api/v1/articles"
                && f.LocationMember == "pageSize")
            .Subject;
        unboundedPageSize.Evidence.Should().Contain("HasLowerBound=False");
        unboundedPageSize.Evidence.Should().Contain("HasUpperBound=False");
        unboundedPageSize.Evidence.Should().NotContain("HandlerNormalized");
        unboundedPageSize.Evidence.Should().NotContain("NormalizedAt=");

        // 2. Equality check (`pageSize == 0`) does NOT guard negative numbers -> HasLowerBound=False
        MSecurityFinding eqOnly = findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC003
                && f.EndpointId == "GET /api/v1/articles/equality-only"
                && f.LocationMember == "pageSize")
            .Subject;
        eqOnly.Evidence.Should().Contain("HasLowerBound=False");
        eqOnly.Evidence.Should().NotContain("HandlerNormalized");

        // 3. Genuine lower-bound normalization (`Math.Max(1, pageSize)`) without upper cap:
        //    Reports HasLowerBound=True (HandlerNormalized); HasUpperBound=False AND cites exact NormalizedAt=<Type.Method> [Math.Max(1)]
        MSecurityFinding lowerClamped = findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC003
                && f.EndpointId == "GET /api/v1/articles/lower-clamped"
                && f.LocationMember == "pageSize")
            .Subject;
        lowerClamped.Evidence.Should().Contain("HasLowerBound=True (HandlerNormalized)");
        lowerClamped.Evidence.Should().Contain("HasUpperBound=False");
        lowerClamped.Evidence.Should().Contain("NormalizedAt=");
        lowerClamped.Evidence.Should().Contain("Wave28StaticPaginationController.GetLowerClampedPageSizeAsync");
        lowerClamped.Evidence.Should().Contain("Math.Max(1)");
    }

    // =========================================================================
    // Test Fixtures
    // =========================================================================

    public sealed class Wave28CatalogItem
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public sealed class Wave28AuditLog
    {
        public int Id { get; set; }
        public string Action { get; set; } = string.Empty;
    }

    public sealed class Wave28CatalogDbContext(DbContextOptions<Wave28CatalogDbContext> options) : DbContext(options)
    {
        public DbSet<Wave28CatalogItem> Items => Set<Wave28CatalogItem>();
        public DbSet<Wave28AuditLog> AuditLogs => Set<Wave28AuditLog>();
    }

    public sealed class Wave28SqlGatewayStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("catalog", static c => c.BaseAddress = new Uri("https://catalog.internal"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/gw/create/{id:guid}", async (HttpContext ctx, Guid id, IHttpClientFactory factory) =>
                {
                    using HttpClient client = factory.CreateClient("catalog");
                    string qs = ctx.Request.QueryString.Value ?? string.Empty;
                    using HttpResponseMessage resp = await client.PostAsync($"/peer/create/{id:D}{qs}", content: null);
                    ctx.Response.StatusCode = (int)resp.StatusCode;
                });

                endpoints.MapPost("/api/gw/update/{id:guid}", async (HttpContext ctx, Guid id, IHttpClientFactory factory) =>
                {
                    using HttpClient client = factory.CreateClient("catalog");
                    using HttpResponseMessage resp = await client.PostAsync($"/peer/update/{id:D}", content: null);
                    ctx.Response.StatusCode = (int)resp.StatusCode;
                });

                endpoints.MapPost("/api/gw/delete/{id:guid}", async (HttpContext ctx, Guid id, IHttpClientFactory factory) =>
                {
                    using HttpClient client = factory.CreateClient("catalog");
                    using HttpResponseMessage resp = await client.PostAsync($"/peer/delete/{id:D}", content: null);
                    ctx.Response.StatusCode = (int)resp.StatusCode;
                });
            });
        }
    }

    public sealed class Wave28SqlPeerStartup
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
                endpoints.MapPost("/peer/create/{id:guid}", async (HttpContext ctx, Guid id, Wave28CatalogDbContext db) =>
                {
                    if (Guid.TryParse(ctx.Request.Query["readId"].FirstOrDefault(), out Guid readId))
                    {
                        _ = await db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == readId);
                    }

                    // Also execute a parameterized query with a sensitive password parameter to verify redaction.
                    string pwd = ctx.Request.Query["pwd"].FirstOrDefault() ?? string.Empty;
                    await using (System.Data.Common.DbCommand cmd = db.Database.GetDbConnection().CreateCommand())
                    {
                        cmd.CommandText = "SELECT COUNT(*) FROM Items WHERE Name = @passwordHash";
                        System.Data.Common.DbParameter p = cmd.CreateParameter();
                        p.ParameterName = "@passwordHash";
                        p.Value = pwd;
                        cmd.Parameters.Add(p);
                        _ = await cmd.ExecuteScalarAsync();
                    }

                    db.Items.Add(new Wave28CatalogItem { Id = id, Name = "Created" });
                    db.AuditLogs.Add(new Wave28AuditLog { Action = "Create" });
                    await db.SaveChangesAsync();
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                });

                endpoints.MapPost("/peer/update/{id:guid}", async (HttpContext ctx, Guid id, Wave28CatalogDbContext db) =>
                {
                    Wave28CatalogItem? item = await db.Items.FirstOrDefaultAsync(i => i.Id == id);
                    if (item is not null)
                    {
                        item.Name = "Updated";
                        await db.SaveChangesAsync();
                    }

                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                });

                endpoints.MapPost("/peer/delete/{id:guid}", async (HttpContext ctx, Guid id, Wave28CatalogDbContext db) =>
                {
                    await db.Items.Where(i => i.Id == id).ExecuteDeleteAsync();
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                });
            });
        }
    }

    [ApiController]
    [Route("api/v1/articles")]
    public sealed class Wave28ArticlesController : ControllerBase
    {
        [HttpGet("eport")]
        [AllowAnonymous]
        public IActionResult GetEportArticles(
            [FromQuery] int pageIndex = 1,
            [FromQuery] int pageSize = 10,
            [FromQuery] string? input = null,
            [FromQuery] string? tenantId = null,
            [FromQuery] string? fromDate = null,
            [FromQuery] string? toDate = null)
        {
            _ = (pageIndex, pageSize, input, tenantId, fromDate, toDate);
            throw new InvalidOperationException("SqlException: Incorrect syntax near 'OFFSET'.");
        }

        [HttpGet("healthy-baseline")]
        [AllowAnonymous]
        public IActionResult GetWithHealthyBaseline([FromQuery] int pageSize = 10)
        {
            if (pageSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be positive");
            }

            return Ok(new { pageSize });
        }
    }

    public sealed class Wave28BaselineSqlErrorStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            IMvcBuilder mvc = services.AddControllers();
            mvc.ConfigureApplicationPartManager(apm =>
            {
                apm.ApplicationParts.Clear();
                apm.ApplicationParts.Add(new AssemblyPart(typeof(Wave28OssPrecisionTests).Assembly));
                foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                {
                    apm.FeatureProviders.Remove(existing);
                }

                apm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(Wave28ArticlesController)));
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(static errApp => errApp.Run(static async ctx =>
            {
                Exception? error = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(
                    $$"""{"errorCode":"ERR_SQL","message":"{{error?.Message ?? "Internal failure"}}"}""");
            }));

            app.UseRouting();
            app.UseEndpoints(static e => e.MapControllers());
        }
    }

    public sealed class GrpcMethodMetadata(Type serviceType, object method)
    {
        public Type ServiceType { get; } = serviceType;
        public object Method { get; } = method;
    }

    public sealed class Wave28GrpcMethod<TReq, TRes>(string serviceName, string name)
    {
        public string ServiceName { get; } = serviceName;
        public string Name { get; } = name;
        public string FullName => $"/{ServiceName}/{Name}";
        public string Type => "Unary";
    }

    public sealed class Wave28GrpcReq;
    public sealed class Wave28GrpcRes;

    public sealed class FakeWorkContext
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string GetRequiredUserId()
        {
            string? userId = null;
            return userId!.ToUpperInvariant();
        }
    }

    public sealed class Wave28AdminGrpcService
    {
        public Task BrokenSqlUnknownRpc() => Task.CompletedTask;
        public Task MissingWorkContextUnknownRpc() => Task.CompletedTask;
        public Task ExplicitAppBusinessUnknownRpc() => Task.CompletedTask;
        public Task InternalStatus13Rpc() => Task.CompletedTask;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ExecuteBrokenSqlCore()
        {
            throw new InvalidOperationException("SqlException: Incorrect syntax near 'WHERE'.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ExecuteMissingWorkContextCore()
        {
            _ = FakeWorkContext.GetRequiredUserId();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ExecuteInternal13Core()
        {
            throw new FormatException("Malformed GUID payload");
        }
    }

    public sealed class Wave28GrpcUnknownStatusStartup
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
                static Task WriteGrpcStatus(HttpContext ctx, int status, string message)
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = status.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    ctx.Response.Headers["grpc-message"] = Uri.EscapeDataString(message);
                    return Task.CompletedTask;
                }

                endpoints.MapPost("/acme.wave28.v1.AdminGrpc/BrokenSqlUnknownRpc", ctx =>
                {
                    try
                    {
                        Wave28AdminGrpcService.ExecuteBrokenSqlCore();
                    }
                    catch (Exception)
                    {
                        // ASP.NET Core gRPC default handler exception behavior: status 2 (Unknown) + default detail
                    }

                    return WriteGrpcStatus(ctx, 2, "Exception was thrown by handler.");
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(Wave28AdminGrpcService),
                    new Wave28GrpcMethod<Wave28GrpcReq, Wave28GrpcRes>("acme.wave28.v1.AdminGrpc", "BrokenSqlUnknownRpc")));

                endpoints.MapPost("/acme.wave28.v1.AdminGrpc/MissingWorkContextUnknownRpc", ctx =>
                {
                    try
                    {
                        Wave28AdminGrpcService.ExecuteMissingWorkContextCore();
                    }
                    catch (Exception)
                    {
                        // ASP.NET Core gRPC default handler exception behavior: status 2 (Unknown) + default detail
                    }

                    return WriteGrpcStatus(ctx, 2, "Exception was thrown by handler.");
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(Wave28AdminGrpcService),
                    new Wave28GrpcMethod<Wave28GrpcReq, Wave28GrpcRes>("acme.wave28.v1.AdminGrpc", "MissingWorkContextUnknownRpc")));

                endpoints.MapPost("/acme.wave28.v1.AdminGrpc/ExplicitAppBusinessUnknownRpc", ctx =>
                    WriteGrpcStatus(ctx, 2, "Duplicate tenant code already exists"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave28AdminGrpcService),
                        new Wave28GrpcMethod<Wave28GrpcReq, Wave28GrpcRes>("acme.wave28.v1.AdminGrpc", "ExplicitAppBusinessUnknownRpc")));

                endpoints.MapPost("/acme.wave28.v1.AdminGrpc/InternalStatus13Rpc", ctx =>
                {
                    try
                    {
                        Wave28AdminGrpcService.ExecuteInternal13Core();
                    }
                    catch (Exception)
                    {
                        // Interceptor maps to status 13 (Internal)
                    }

                    return WriteGrpcStatus(ctx, 13, "Service call failed");
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(Wave28AdminGrpcService),
                    new Wave28GrpcMethod<Wave28GrpcReq, Wave28GrpcRes>("acme.wave28.v1.AdminGrpc", "InternalStatus13Rpc")));
            });
        }
    }

    public sealed class Wave28BulkGatewayStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("config-peer", static c => c.BaseAddress = new Uri("https://config.internal"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/tenant-configs/import", async (HttpContext ctx, IHttpClientFactory factory) =>
                {
                    using HttpClient peer = factory.CreateClient("config-peer");
                    for (int i = 0; i < 15; i++)
                    {
                        using HttpResponseMessage _ = await peer.PostAsync("/acme.config.v1.ConfigGrpc/CreateOrUpdateTenantConfig", content: null);
                    }

                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"isSuccess":true,"data":{"totalRecords":15,"successCount":0,"failedCount":15}}""");
                });

                endpoints.MapPost("/api/v1/tenant-configs/batch", async (HttpContext ctx, IHttpClientFactory factory) =>
                {
                    using HttpClient peer = factory.CreateClient("config-peer");
                    for (int i = 0; i < 15; i++)
                    {
                        using HttpResponseMessage _ = await peer.PostAsync("/acme.config.v1.ConfigGrpc/CreateOrUpdateTenantConfig", content: null);
                    }

                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"isSuccess":true,"data":{"totalRecords":15,"successCount":15,"failedCount":0}}""");
                });

                endpoints.MapPost("/api/v1/tenant-configs/bulk", async ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"isSuccess":false,"error":"Invalid batch payload"}""");
                });

                endpoints.MapPost("/api/v1/tenant-configs/mass", async ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"status":"done"}""");
                });
            });
        }
    }

    public sealed class Wave28BulkPeerStartup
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
                endpoints.MapPost("/acme.config.v1.ConfigGrpc/CreateOrUpdateTenantConfig", ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "0";
                    return Task.CompletedTask;
                });
            });
        }
    }

    public sealed class Wave28ArticlesMeshGatewayStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("articles-peer", static c => c.BaseAddress = new Uri("https://articles-peer.internal"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/v1/articles", async (HttpContext ctx, IHttpClientFactory factory) =>
                {
                    using HttpClient peer = factory.CreateClient("articles-peer");
                    using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.articles.v1.ArticleGrpc/GetArticles")
                    {
                        Version = HttpVersion.Version20,
                        Content = new ByteArrayContent([0, 0, 0, 0, 0])
                    };
                    grpcReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
                    using HttpResponseMessage peerResp = await peer.SendAsync(grpcReq);
                    string grpcStatus = peerResp.Headers.TryGetValues("grpc-status", out IEnumerable<string>? vals)
                        ? string.Join(",", vals)
                        : "0";
                    if (!string.Equals(grpcStatus, "0", StringComparison.Ordinal))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync("""{"errorCode":"GRPC_UNKNOWN","message":"Exception was thrown by handler. SqlException: Incorrect syntax near OFFSET"}""");
                        return;
                    }

                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                });
            });
        }
    }

    public sealed class Wave28ArticlesMeshPeerStartup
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
                endpoints.MapPost("/acme.articles.v1.ArticleGrpc/GetArticles", ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "2";
                    ctx.Response.Headers["grpc-message"] = Uri.EscapeDataString("Exception was thrown by handler.");
                    return Task.CompletedTask;
                });
            });
        }
    }

    private sealed class StubMeshHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);
        public HttpClient CreateClient() => clientFactory();
    }

    public sealed record Wave28UnboundedArticlesQuery(int PageIndex, int PageSize, string? Input);

    [ApiController]
    [Route("api/v1/articles")]
    public sealed class Wave28StaticPaginationController : ControllerBase
    {
        [HttpGet]
        [Authorize]
        public async Task<IActionResult> GetUnboundedAsync(
            [FromQuery] int pageIndex = 1,
            [FromQuery] int pageSize = 10,
            [FromQuery] string? input = null)
        {
            await Task.Yield();
            Wave28UnboundedArticlesQuery query = new(pageIndex, pageSize, input);
            List<string> results = [query.PageIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)];
            if (results.Count > 0)
            {
                return Ok(new { query.PageIndex, query.PageSize, count = results.Count });
            }

            return Ok(Array.Empty<string>());
        }

        [HttpGet("equality-only")]
        [Authorize]
        public IActionResult GetEqualityOnlyNoLowerBound([FromQuery] int pageSize = 10)
        {
            if (pageSize == 0)
            {
                pageSize = 10;
            }

            return Ok(new { pageSize });
        }

        [HttpGet("lower-clamped")]
        [Authorize]
        public async Task<IActionResult> GetLowerClampedPageSizeAsync([FromQuery] int pageSize = 10)
        {
            await Task.Yield();
            int effectiveSize = Math.Max(1, pageSize);
            return Ok(new { effectiveSize });
        }
    }

    private sealed class SingleControllerFeatureProvider(Type allowed) : ControllerFeatureProvider
    {
        protected override bool IsController(System.Reflection.TypeInfo typeInfo) => typeInfo.AsType() == allowed;
    }
}
