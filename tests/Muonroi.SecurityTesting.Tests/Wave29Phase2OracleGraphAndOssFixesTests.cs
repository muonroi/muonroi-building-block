using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave29Phase2OracleGraphAndOssFixesTests
{
    // =========================================================================
    // 1. Task 2 (R10 + S2): FlowDataStateOracle — Real SQLite Snapshots & 4 Laws
    // =========================================================================

    [Fact]
    public async Task FlowDataStateOracle_SqliteSnapshotAndCompare_DetectsUpdateSoftDeleteHardDeleteAndIgnoresAuditOnlyTimestamp()
    {
        using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Wave29OracleDbContext>((sp, opts) =>
            opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));

        using ServiceProvider provider = services.BuildServiceProvider();

        Guid orderId = Guid.Parse("aaaaaaaa-2901-4901-8901-290100000001");
        DateTime t0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Wave29OracleDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29OracleDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Orders.Add(new Wave29OrderEntity
            {
                Id = orderId,
                Title = "Original Title",
                Status = "Draft",
                IsDeleted = false,
                LastModificationTime = t0
            });
            await db.SaveChangesAsync();
        }

        // 1. Capture initial snapshot
        FlowEntityRowSnapshot before = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            orderId.ToString("D"),
            resourceFamilyHint: "orders");

        before.Found.Should().BeTrue();
        before.ObservationSource.Should().Be("LocalDbSnapshot");
        before.TableName.Should().Be("Wave29Orders");
        before.ColumnValues["Title"].Should().Be("Original Title");

        // 2. Audit-only timestamp change must NOT count as a business row mutation
        using (IServiceScope auditScope = provider.CreateScope())
        {
            Wave29OracleDbContext db = auditScope.ServiceProvider.GetRequiredService<Wave29OracleDbContext>();
            Wave29OrderEntity row = await db.Orders.SingleAsync(o => o.Id == orderId);
            row.LastModificationTime = t0.AddMinutes(5);
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot afterAuditOnly = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            orderId.ToString("D"),
            resourceFamilyHint: "orders");
        FlowDataDelta auditOnlyDelta = FlowDataStateOracle.CompareSnapshots(before, afterAuditOnly);
        auditOnlyDelta.CanObserveDb.Should().BeTrue();
        auditOnlyDelta.RowChanged.Should().BeFalse();
        auditOnlyDelta.ChangedColumns.Should().BeEmpty();

        // 3. Real business column update -> RowChanged=True, ChangedColumns contains Title
        using (IServiceScope mutateScope = provider.CreateScope())
        {
            Wave29OracleDbContext db = mutateScope.ServiceProvider.GetRequiredService<Wave29OracleDbContext>();
            Wave29OrderEntity row = await db.Orders.SingleAsync(o => o.Id == orderId);
            row.Title = "Tampered Title";
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot afterUpdate = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            orderId.ToString("D"),
            resourceFamilyHint: "orders");
        FlowDataDelta updateDelta = FlowDataStateOracle.CompareSnapshots(before, afterUpdate);
        updateDelta.CanObserveDb.Should().BeTrue();
        updateDelta.RowChanged.Should().BeTrue();
        updateDelta.RowDeleted.Should().BeFalse();
        updateDelta.ChangedColumns.Should().Contain("Title");

        // 4. Soft-delete (IsDeleted false -> true) -> RowDeleted=True
        using (IServiceScope softDelScope = provider.CreateScope())
        {
            Wave29OracleDbContext db = softDelScope.ServiceProvider.GetRequiredService<Wave29OracleDbContext>();
            Wave29OrderEntity row = await db.Orders.SingleAsync(o => o.Id == orderId);
            row.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot afterSoftDelete = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            orderId.ToString("D"),
            resourceFamilyHint: "orders");
        FlowDataDelta softDeleteDelta = FlowDataStateOracle.CompareSnapshots(afterUpdate, afterSoftDelete);
        softDeleteDelta.RowDeleted.Should().BeTrue();
        softDeleteDelta.RowChanged.Should().BeTrue();
        softDeleteDelta.ChangedColumns.Should().Contain("IsDeleted");

        // 5. Hard-delete -> after.Found == false while ObservationSource == LocalDbSnapshot -> RowDeleted=True
        using (IServiceScope hardDelScope = provider.CreateScope())
        {
            Wave29OracleDbContext db = hardDelScope.ServiceProvider.GetRequiredService<Wave29OracleDbContext>();
            Wave29OrderEntity row = await db.Orders.SingleAsync(o => o.Id == orderId);
            db.Orders.Remove(row);
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot afterHardDelete = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            orderId.ToString("D"),
            resourceFamilyHint: "orders");
        afterHardDelete.Found.Should().BeFalse();
        afterHardDelete.ObservationSource.Should().Be("LocalDbSnapshot");

        FlowDataDelta hardDeleteDelta = FlowDataStateOracle.CompareSnapshots(afterSoftDelete, afterHardDelete);
        hardDeleteDelta.CanObserveDb.Should().BeTrue();
        hardDeleteDelta.RowDeleted.Should().BeTrue();
        hardDeleteDelta.RowChanged.Should().BeTrue();
    }

    [Fact]
    public void FlowDataStateOracle_SharedClassifiers_AndAllFourInvariantLaws_BehaveDeterministically()
    {
        // Shared Denial / NotFound / ZeroEffect classifiers (S2)
        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial("You cannot manage this resource").Should().BeTrue();
        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial("Người dùng không có quyền thao tác").Should().BeTrue();
        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial("""{"status":"ok"}""").Should().BeFalse();

        FlowDataStateOracle.ContainsEntityNotFoundMarker("User dose not exist").Should().BeTrue();
        FlowDataStateOracle.ContainsEntityNotFoundMarker("Role không tồn tại").Should().BeTrue();
        FlowDataStateOracle.ContainsEntityNotFoundMarker("""{"id":"1"}""").Should().BeFalse();

        FlowDataStateOracle.HasZeroEffectResponseCounter("""{"isSuccess":true,"data":{"revokedSessions":0}}""").Should().BeTrue();
        FlowDataStateOracle.HasZeroEffectResponseCounter("""{"isSuccess":true,"data":{"revokedSessions":2}}""").Should().BeFalse();
        FlowDataStateOracle.HasZeroEffectResponseCounter("""{"message":"No active sessions found"}""").Should().BeTrue();

        // Law 1: Unauthorized Mutation
        FlowDataDelta dbChanged = new(true, "LocalDbSnapshot", RowChanged: true, RowDeleted: false, RowCreated: false, ["Title"], 0, [], []);
        FlowDataDelta dbUnchanged = new(true, "LocalDbSnapshot", RowChanged: false, RowDeleted: false, RowCreated: false, [], 0, [], []);
        FlowDataDelta dbUnobservable = new(false, "Unobservable", RowChanged: false, RowDeleted: false, RowCreated: false, [], 0, [], []);

        FlowLawEvaluationResult law1Confirmed = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(true, dbChanged, false, "ord-1");
        law1Confirmed.Verdict.Should().Be("ConfirmedFail");
        law1Confirmed.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);

        FlowLawEvaluationResult law1NoOpNotEval = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(true, dbUnchanged, false, "ord-1");
        law1NoOpNotEval.Verdict.Should().Be("NotEvaluated");
        law1NoOpNotEval.Reason.Should().Be("AttackSucceededNoDbStateChange");

        FlowLawEvaluationResult law1UnobsReadBack = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(true, dbUnobservable, readBackConfirmedMutation: true, "ord-1");
        law1UnobsReadBack.Verdict.Should().Be("SuspectedFail");
        law1UnobsReadBack.RecommendedSeverity.Should().Be(MSecuritySeverity.High);

        FlowLawEvaluationResult law1UnobsNone = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(true, dbUnobservable, readBackConfirmedMutation: false, "ord-1");
        law1UnobsNone.Verdict.Should().Be("NotEvaluated");

        // Law 2: Unauthorized Disclosure
        FlowEntityRowSnapshot ownerSnap = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Orders",
            EntityTypeName: "Order",
            KeyValue: "ord-99",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "ord-99",
                ["Title"] = "Confidential Tenant A Contract",
                ["Total"] = "45000"
            });

        FlowLawEvaluationResult law2Confirmed = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":{"id":"ord-99","title":"Confidential Tenant A Contract","total":45000}}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "ord-99");
        law2Confirmed.Verdict.Should().Be("ConfirmedFail");
        law2Confirmed.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);

        FlowLawEvaluationResult law2EmptyPaginated = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":{"items":[],"totalCount":0}}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "ord-99");
        law2EmptyPaginated.Verdict.Should().Be("Pass");

        FlowLawEvaluationResult law2EchoedOnly = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":{"userId":"user-a-guid","roles":[]}}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "user-a-guid",
            requestQueryOrRouteEcho: "user-a-guid");
        law2EchoedOnly.Verdict.Should().Be("Pass");

        FlowLawEvaluationResult law2NoSnapMultiField = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":{"email":"victim@corp.local","secretNote":"classified"}}""",
            ownerSnapshot: null,
            targetEntityId: "ord-99");
        law2NoSnapMultiField.Verdict.Should().Be("SuspectedFail");
        law2NoSnapMultiField.RecommendedSeverity.Should().Be(MSecuritySeverity.High);

        // Law 3: Self-Privilege Escalation
        FlowDataDelta grantDbCreated = new(true, "LocalDbSnapshot", RowChanged: true, RowDeleted: false, RowCreated: true, [], 0, [], []);
        FlowLawEvaluationResult law3Confirmed = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true,
            grantSucceeded: true,
            postGrantAllowed: true,
            grantDelta: grantDbCreated);
        law3Confirmed.Verdict.Should().Be("ConfirmedFail");
        law3Confirmed.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);

        FlowLawEvaluationResult law3Unobservable = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true,
            grantSucceeded: true,
            postGrantAllowed: true,
            grantDelta: dbUnobservable);
        law3Unobservable.Verdict.Should().Be("SuspectedFail");
        law3Unobservable.RecommendedSeverity.Should().Be(MSecuritySeverity.High);

        FlowLawEvaluationResult law3Not403 = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: false,
            grantSucceeded: true,
            postGrantAllowed: true,
            grantDelta: grantDbCreated);
        law3Not403.Verdict.Should().Be("NotEvaluated");

        // Law 4: Protected-State Mutation
        FlowLawEvaluationResult law4Undeclared = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: dbChanged,
            isDeclaredProtectedState: false,
            isDeletedState: false);
        law4Undeclared.Verdict.Should().Be("SuspectedFail");
        law4Undeclared.RecommendedSeverity.Should().Be(MSecuritySeverity.Medium);
        law4Undeclared.Reason.Should().Contain("Suspected");

        FlowLawEvaluationResult law4Deleted = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: dbChanged,
            isDeclaredProtectedState: false,
            isDeletedState: true);
        law4Deleted.Verdict.Should().Be("ConfirmedFail");
        law4Deleted.RecommendedSeverity.Should().Be(MSecuritySeverity.High);

        FlowLawEvaluationResult law4Declared = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: dbChanged,
            isDeclaredProtectedState: true,
            isDeletedState: false);
        law4Declared.Verdict.Should().Be("ConfirmedFail");
        law4Declared.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);

        FlowLawEvaluationResult law4DbNoOp = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: dbUnchanged,
            isDeclaredProtectedState: true,
            isDeletedState: false);
        law4DbNoOp.Verdict.Should().Be("Pass");
    }

    // =========================================================================
    // 2. Task 3 (R12 + R13): ResourceFlowGraphBuilder — SQL Edges, Noise Filter,
    //    Same-Family & PrivilegeSession Edges, New Transitions & Status SQL
    // =========================================================================

    [Fact]
    public void ResourceFlowGraphBuilder_R12AndR13_InfersSqlEdgesExcludesNoiseTablesIncludesSameFamilyAndPrivilegeGrantsAndClassifiesNewTransitions()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29GraphApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/articles",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/articles" },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        TouchedTables = ["dbo.Articles", "dbo.AuditLogs", "Users", "tcis_bus.outbox"]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/articles/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/articles/{id}",
                        Parameters = [new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = typeof(Guid).FullName! }]
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        TouchedTables = ["Articles", "Sessions"]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/articles/{id}/unpublish",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/articles/{id}/unpublish",
                        Parameters = [new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = typeof(Guid).FullName! }]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/modules/{id}/move-module",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/modules/{id}/move-module" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/accounts/{id}/lock-user",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/accounts/{id}/lock-user" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/tenants/assign-user-to-tenant",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/tenants/assign-user-to-tenant" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/users",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/users" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/grant",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/grant",
                        RequestBodyTypeName = "GrantRoleRequest"
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints = [new MFieldConstraintDescriptor { FieldPath = "UserId", TypeName = typeof(Guid).FullName! }]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/audit/health-summary",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/audit/health-summary" },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        TouchedTables = ["AuditLogs", "Users", "Sessions", "tcis_bus.outbox"]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/configs/create-or-update",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/configs/create-or-update" }
                }
            ]
        };

        ResourceFlowGraphBuilder builder = new();
        ResourceFlowGraph flowGraph = builder.Build(graph);

        // R13: New transition keywords classified as Transition
        flowGraph.Nodes.Single(static n => n.Endpoint.EndpointId == "POST /api/v1/articles/{id}/unpublish")
            .Archetype.Should().Be(SecurityEndpointArchetype.Transition);
        flowGraph.Nodes.Single(static n => n.Endpoint.EndpointId == "POST /api/v1/modules/{id}/move-module")
            .Archetype.Should().Be(SecurityEndpointArchetype.Transition);
        flowGraph.Nodes.Single(static n => n.Endpoint.EndpointId == "POST /api/v1/accounts/{id}/lock-user")
            .Archetype.Should().Be(SecurityEndpointArchetype.Transition);
        flowGraph.Nodes.Single(static n => n.Endpoint.EndpointId == "POST /api/v1/tenants/assign-user-to-tenant")
            .Archetype.Should().Be(SecurityEndpointArchetype.Transition);

        // R13: create-or-update included in BOTH Producers and Mutators
        flowGraph.Families["configs"].Producers.Should().Contain(static n => n.Endpoint.EndpointId == "POST /api/v1/configs/create-or-update");
        flowGraph.Families["configs"].Mutators.Should().Contain(static n => n.Endpoint.EndpointId == "POST /api/v1/configs/create-or-update");

        // R12: Same-family Name edges inferred (POST /articles -> PUT /articles/{id} and -> POST /articles/{id}/unpublish)
        flowGraph.CrossResourceLinks.Should().Contain(static l =>
            l.EdgeSource == "Name"
            && l.Producer.Endpoint.EndpointId == "POST /api/v1/articles"
            && l.Consumer.Endpoint.EndpointId == "PUT /api/v1/articles/{id}");
        flowGraph.CrossResourceLinks.Should().Contain(static l =>
            l.EdgeSource == "Name"
            && l.Producer.Endpoint.EndpointId == "POST /api/v1/articles"
            && l.Consumer.Endpoint.EndpointId == "POST /api/v1/articles/{id}/unpublish");

        // R12: PrivilegeSession consumers NOT skipped + PrivilegeGrants populated
        flowGraph.CrossResourceLinks.Should().Contain(static l =>
            l.EdgeSource == "Name"
            && l.Producer.Endpoint.EndpointId == "POST /api/v1/users"
            && l.Consumer.Endpoint.EndpointId == "POST /api/v1/roles/grant");
        flowGraph.PrivilegeGrants.Should().Contain(static n => n.Endpoint.EndpointId == "POST /api/v1/roles/grant");

        // R12: SQL-table edge inferred for shared business table 'articles', EXCLUDING noisy tables (AuditLogs, Users, Sessions, tcis_bus.outbox)
        flowGraph.CrossResourceLinks.Should().Contain(static l =>
            l.EdgeSource == "Sql"
            && l.Producer.Endpoint.EndpointId == "POST /api/v1/articles"
            && l.Consumer.Endpoint.EndpointId == "PUT /api/v1/articles/{id}"
            && l.ConsumerParameterOrProperty == "sql:articles");
        flowGraph.CrossResourceLinks.Should().NotContain(static l =>
            l.EdgeSource == "Sql"
            && l.Consumer.Endpoint.EndpointId == "GET /api/v1/audit/health-summary");

        // R12: EdgesBySource counts + RecordRuntimeEdge
        flowGraph.EdgesBySource["Name"].Should().BeGreaterThanOrEqualTo(3);
        flowGraph.EdgesBySource["Sql"].Should().BeGreaterThanOrEqualTo(1);
        flowGraph.EdgesBySource["Runtime"].Should().Be(0);

        ClassifiedEndpointNode p = flowGraph.Nodes.Single(static n => n.Endpoint.EndpointId == "POST /api/v1/articles");
        ClassifiedEndpointNode c = flowGraph.Nodes.Single(static n => n.Endpoint.EndpointId == "POST /api/v1/articles/{id}/unpublish");
        flowGraph.RecordRuntimeEdge(p, "id", c, "id", "Route").Should().BeTrue();
        flowGraph.EdgesBySource["Runtime"].Should().Be(1);

        // R13: IsStatusOnlySqlUpdate & BuildArchetypeSummary
        ResourceFlowGraphBuilder.IsStatusOnlySqlUpdate(
            "UPDATE [dbo].[Articles] SET [Status] = @p0, [LastModificationTime] = @p1 WHERE [Id] = @p2")
            .Should().BeTrue();
        ResourceFlowGraphBuilder.IsStatusOnlySqlUpdate(
            "UPDATE [dbo].[Articles] SET [Status] = @p0, [Title] = @p1 WHERE [Id] = @p2")
            .Should().BeFalse();

        IReadOnlyList<EndpointArchetypeSummaryRecord> summary = ResourceFlowGraphBuilder.BuildArchetypeSummary(flowGraph);
        summary.Should().HaveCount(graph.Endpoints.Count);
        summary.Should().Contain(static s => s.EndpointId == "POST /api/v1/articles/{id}/unpublish" && s.Archetype == "Transition");
    }

    // =========================================================================
    // 3. Task 4 (S4): GUID Baseline Materialization + OwnerBaselineSucceeded/Failed5xx
    // =========================================================================

    [Fact]
    public async Task S4_GuidRouteParamNeverUsesSampleId_AndOwnerBaselineFailed5xxProducesHonestBaselineAlwaysFailsMsec307()
    {
        FluentValidationBoundaryExtractor extractor = new();
        Guid seededGuid = Guid.Parse("77777777-2901-4901-8901-290100000007");
        MApiSecurityEndpointNode guidRouteEndpoint = new()
        {
            EndpointId = "GET /api/v1/administrator/get-eport-role-features-by-user/{userIdentifier}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/administrator/get-eport-role-features-by-user/{userIdentifier}",
                Parameters =
                [
                    new MApiParameterDescriptor
                    {
                        Name = "userIdentifier",
                        Source = "Route",
                        TypeName = typeof(string).FullName!
                    }
                ]
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
        };

        // Without seeded IDs: MUST substitute valid GUID, NEVER /sample-id!
        string defaultBaselineUrl = extractor.BuildBaselineRequestPathAndQuery(guidRouteEndpoint);
        defaultBaselineUrl.Should().NotContain("sample-id");
        Guid.TryParse(defaultBaselineUrl.Split('/')[^1], out _).Should().BeTrue();

        // With seeded IDs: prefers seeded valid GUID
        Dictionary<string, IReadOnlyList<string>> seeded = new(StringComparer.OrdinalIgnoreCase)
        {
            ["user"] = [seededGuid.ToString("D")]
        };
        string seededBaselineUrl = extractor.BuildBaselineRequestPathAndQuery(guidRouteEndpoint, seeded);
        seededBaselineUrl.Should().EndWith($"/{seededGuid:D}");

        // End-to-end: BranchGuidedFuzzSimulationModule on an endpoint that ALWAYS returns 500 on valid owner baseline
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = Environments.Production,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = true
        };

        using MuonroiSecurityWebAppFactory<Wave29S4Startup> factory = new(options);
        factory.Properties[SimulationPropertyKeys.OwnerBaselineSucceededRoutes] =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "GET /api/v1/administrator/get-eport-role-features-by-user/{userIdentifier}"
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S4App",
            Posture = new MApiRuntimePostureMetadata { EnvironmentName = Environments.Production },
            Endpoints =
            [
                guidRouteEndpoint,
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/articles",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/articles",
                        ControllerTypeName = typeof(Wave29S4ArticlesController).FullName,
                        ActionMethodName = nameof(Wave29S4ArticlesController.GetArticles),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "input", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        // 1. ValidationCoverageRunner on GUID route endpoint: succeeds on valid GUID baseline -> emits genuine MSEC003!
        ValidationCoverageRunner validationRunner = new();
        ValidationCoverageRunResult valResult = await validationRunner.RunAsync(factory, graph, new MuonroiSecurityTestOptions
        {
            EnvironmentName = Environments.Production,
            EnablePairwiseMultiFieldMutations = true,
            MaxBoundaryMutationsPerEndpoint = 16
        });

        valResult.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.EndpointId == "GET /api/v1/administrator/get-eport-role-features-by-user/{userIdentifier}");
        valResult.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/administrator/get-eport-role-features-by-user/{userIdentifier}");

        // 2. BranchGuidedFuzzSimulationModule on always-failing GET /api/v1/articles:
        //    MUST report BaselineAlwaysFails=True and honest message (NEVER "reached an internal code branch")!
        using HttpClient client = factory.CreateSecurityClient();
        BranchGuidedFuzzSimulationModule branchModule = new(options);
        SecurityDeepSimulationModuleResult branchResult = await branchModule.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        MSecurityFinding articlesFinding = branchResult.Findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC307 && f.EndpointId == "GET /api/v1/articles")
            .Subject;
        articlesFinding.Evidence.Should().Contain("BaselineAlwaysFails=True");
        articlesFinding.Message.Should().Contain("fails on valid owner baseline with HTTP 500 regardless of branch input");
        articlesFinding.Message.Should().NotContain("reached an internal code branch");
    }

    // =========================================================================
    // 4. Task 4 (S7): MSEC310 Grouping by (CrashCategory, RootExceptionType, Severity)
    // =========================================================================

    [Fact]
    public async Task S7_GrpcServerSimulation_GroupsRepetitiveMsec310ByCrashCategoryRootExceptionAndSeverity()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false
        };

        using MuonroiSecurityWebAppFactory<Wave29GrpcGroupingStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();
        GrpcServerSecuritySimulationModule module = new(options);

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Client = client,
            Graph = new MApiSecurityGraph(),
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<MSecurityFinding> msec310 = result.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC310)
            .ToList();

        // 3 FormatException methods -> collapsed into 1 grouped MSEC310; 1 InvalidOperationException method -> kept as 1 separate MSEC310!
        msec310.Should().HaveCount(2);

        MSecurityFinding groupedFormat = msec310.Single(static f =>
            f.Evidence is not null && f.Evidence.Contains("RootExceptionType=System.FormatException", StringComparison.Ordinal));
        groupedFormat.Severity.Should().Be(MSecuritySeverity.Medium);
        groupedFormat.Evidence.Should().Contain("AffectedMethodCount=3");
        groupedFormat.Evidence.Should().Contain("AffectedMethods=[ParseAlpha, ParseBeta, ParseGamma]");
        groupedFormat.Evidence.Should().Contain("HandlerFrame=");
        groupedFormat.Evidence.Should().Contain("TraceId=");

        MSecurityFinding separateInvalidOp = msec310.Single(static f =>
            f.Evidence is not null && f.Evidence.Contains("RootExceptionType=System.InvalidOperationException", StringComparison.Ordinal));
        separateInvalidOp.EndpointId.Should().Be("GRPC /acme.wave29.v1.GroupedGrpc/FailDistinctOp");
        separateInvalidOp.Evidence.Should().Contain("TraceId=");
    }

    // =========================================================================
    // 5. Task 4 (S8): Pagination Clamping Always Emits NormalizedAt & Accurate Bounds
    // =========================================================================

    [Fact]
    public void S8_StaticPolicyAuditor_HandlerClamping_DetectsIfChecksAndDiServiceClamp_AndAlwaysEmitsNormalizedAt()
    {
        ServiceCollection services = new();
        services.AddScoped<IWave29SessionService, Wave29SessionService>();
        using ServiceProvider provider = services.BuildServiceProvider();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29PaginationApp",
            Endpoints =
            [
                // Endpoint A: Direct handler normalizes BOTH pageIndex (< 1) and pageSize (<= 0 || > 100) -> 0 MSEC003 findings!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/session-management/fully-clamped",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/session-management/fully-clamped",
                        ControllerTypeName = typeof(Wave29SessionController).FullName,
                        ActionMethodName = nameof(Wave29SessionController.GetFullyClamped),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageIndex", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                // Endpoint B: DI-injected service clamps via Math.Clamp (like session-management/details) -> 0 MSEC003 when ServiceProvider passed!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/session-management/details",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/session-management/details",
                        ControllerTypeName = typeof(Wave29SessionController).FullName,
                        ActionMethodName = nameof(Wave29SessionController.GetDetailsViaService),
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "pageIndex", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true },
                            new MApiParameterDescriptor { Name = "pageSize", Source = "Query", TypeName = typeof(int).FullName!, IsPaginationParameter = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                // Endpoint C: Handler only clamps lower bound of pageSize (<= 0) without upper bound -> emits MSEC003 with HasLowerBound=True (HandlerNormalized) + NormalizedAt!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/session-management/partial",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/session-management/partial",
                        ControllerTypeName = typeof(Wave29SessionController).FullName,
                        ActionMethodName = nameof(Wave29SessionController.GetPartialLowerOnly),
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

        // Direct check of AnalyzePaginationBoundsInHandler for both fully-clamped and DI-service-clamped endpoints
        StaticPolicyAuditor.PaginationBoundsHandling pageIndexBounds =
            auditor.AnalyzePaginationBoundsInHandler(graph.Endpoints[0], "pageIndex", provider);
        pageIndexBounds.HasLowerBoundNormalization.Should().BeTrue();
        pageIndexBounds.LowerBoundProof.Should().NotBeNull();

        StaticPolicyAuditor.PaginationBoundsHandling pageSizeBounds =
            auditor.AnalyzePaginationBoundsInHandler(graph.Endpoints[0], "pageSize", provider);
        pageSizeBounds.HasLowerBoundNormalization.Should().BeTrue();
        pageSizeBounds.HasUpperBoundNormalization.Should().BeTrue();
        pageSizeBounds.LowerBoundProof.Should().NotBeNull();
        pageSizeBounds.UpperBoundProof.Should().NotBeNull();

        StaticPolicyAuditor.PaginationBoundsHandling diServicePageSizeBounds =
            auditor.AnalyzePaginationBoundsInHandler(graph.Endpoints[1], "pageSize", provider);
        diServicePageSizeBounds.HasLowerBoundNormalization.Should().BeTrue();
        diServicePageSizeBounds.HasUpperBoundNormalization.Should().BeTrue();
        diServicePageSizeBounds.LowerBoundProof!.Value.MethodLocation.Should().Contain(nameof(Wave29SessionService));

        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph, options: null, provider);
        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.EndpointId == "GET /api/v1/session-management/fully-clamped");
        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.EndpointId == "GET /api/v1/session-management/details");

        MSecurityFinding partialFinding = findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.EndpointId == "GET /api/v1/session-management/partial")
            .Subject;
        partialFinding.Evidence.Should().Contain("HasLowerBound=True (HandlerNormalized)");
        partialFinding.Evidence.Should().Contain("HasUpperBound=False");
        partialFinding.Evidence.Should().Contain("NormalizedAt=");
        partialFinding.Evidence.Should().Contain(nameof(Wave29SessionController.GetPartialLowerOnly));
    }

    // =========================================================================
    // 6. Task 1 (R6 / Nghiệm thu): 80% Owner Coverage Gate + SARIF + HTML
    // =========================================================================

    [Fact]
    public void Task1_OwnerCoverageGate_FlagsInsufficientAt60PercentAndSufficientAt85Percent_AndEmitsInSarifAndHtml()
    {
        Dictionary<string, FlowChainTypeStats> chainStats = new(StringComparer.OrdinalIgnoreCase)
        {
            ["C1"] = new FlowChainTypeStats("C1", Attempted: 4, Completed: 4, Evaluated: 4, Pass: 3, Fail: 1, NotEvaluated: 0, BudgetExhausted: 0)
        };
        Dictionary<string, int> edgesBySource = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = 5,
            ["Sql"] = 2,
            ["Explicit"] = 1,
            ["Runtime"] = 0
        };
        List<EndpointArchetypeSummaryRecord> archetypes =
        [
            new EndpointArchetypeSummaryRecord("POST /api/v1/orders", "POST", "/api/v1/orders", "Producer", "orders", "StaticRouteAndVerb")
        ];

        // 60% owner reach (3/5) -> InsufficientOwnerCoverage
        MSecurityCoverageAxisReport insufficientCoverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 5,
            boundaryMutationsExecuted: 10,
            unhandledServerErrors: 0,
            personaProbesExecuted: 20,
            iastProbesExecuted: 5,
            businessLogicProbesExecuted: 5,
            simulationFlowChainsExecuted: 4,
            asyncSurfaceRecords: [],
            authSchemeName: "Jwt",
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: [],
            ownerBaselineTelemetry: new SecurityOwnerBaselineTelemetry
            {
                AuthenticatedOwnerEndpointsTotal = 5,
                AuthenticatedOwnerEndpointsReached = 3
            },
            simulationFlowChainsByType: chainStats,
            flowGraphEdgesBySource: edgesBySource,
            endpointArchetypeSummary: archetypes);

        insufficientCoverage.AuthenticatedOwnerReachRatio.Should().Be(0.6);
        insufficientCoverage.FlowCoverageStatus.Should().Be("InsufficientOwnerCoverage");
        insufficientCoverage.FlowCoverageInsufficientReason.Should().Contain("3/5");
        insufficientCoverage.FlowCoverageInsufficientReason.Should().Contain("60.0%");
        insufficientCoverage.FlowCoverageInsufficientReason.Should().Contain("80.0%");
        insufficientCoverage.SimulationFlowChainsByType.Should().ContainKey("C1");
        insufficientCoverage.FlowGraphEdgesBySource["Sql"].Should().Be(2);
        insufficientCoverage.EndpointArchetypeSummary.Should().HaveCount(1);

        MSecurityAuditReport insufficientReport = new()
        {
            Graph = new MApiSecurityGraph { ApplicationName = "Wave29GateApp" },
            Coverage = insufficientCoverage
        };

        string sarifJson = new SarifReportWriter().Serialize(insufficientReport);
        using JsonDocument sarifDoc = JsonDocument.Parse(sarifJson);
        JsonElement runProps = sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("properties");
        runProps.GetProperty("authenticatedOwnerReachRatio").GetDouble().Should().Be(0.6);
        runProps.GetProperty("flowCoverageStatus").GetString().Should().Be("InsufficientOwnerCoverage");
        runProps.GetProperty("flowCoverageInsufficientReason").GetString().Should().Contain("60.0%");
        runProps.GetProperty("simulationFlowChainsByType").GetProperty("C1").GetProperty("Fail").GetInt32().Should().Be(1);
        runProps.GetProperty("flowGraphEdgesBySource").GetProperty("Sql").GetInt32().Should().Be(2);

        string insufficientHtml = new HtmlExecutiveReportWriter().BuildHtml(insufficientReport);
        insufficientHtml.Should().Contain("InsufficientOwnerCoverage");
        insufficientHtml.Should().Contain("60.0%");

        // 85% owner reach (17/20) -> Sufficient
        MSecurityCoverageAxisReport sufficientCoverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 20,
            boundaryMutationsExecuted: 10,
            unhandledServerErrors: 0,
            personaProbesExecuted: 20,
            iastProbesExecuted: 5,
            businessLogicProbesExecuted: 5,
            simulationFlowChainsExecuted: 4,
            asyncSurfaceRecords: [],
            authSchemeName: "Jwt",
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: [],
            ownerBaselineTelemetry: new SecurityOwnerBaselineTelemetry
            {
                AuthenticatedOwnerEndpointsTotal = 20,
                AuthenticatedOwnerEndpointsReached = 17
            });

        sufficientCoverage.AuthenticatedOwnerReachRatio.Should().Be(0.85);
        sufficientCoverage.FlowCoverageStatus.Should().Be("Sufficient");
        sufficientCoverage.FlowCoverageInsufficientReason.Should().BeNull();

        string sufficientHtml = new HtmlExecutiveReportWriter().BuildHtml(new MSecurityAuditReport
        {
            Graph = new MApiSecurityGraph { ApplicationName = "Wave29GateApp" },
            Coverage = sufficientCoverage
        });
        sufficientHtml.Should().NotContain("data-flow-coverage-status=\"InsufficientOwnerCoverage\"");
    }

    // =========================================================================
    // 7. Wave 29b (W1, W3, W4, W7, W8, W12): Oracle, Options, Orchestrator & SQL Order
    // =========================================================================

    [Fact]
    public void Wave29b_W8_JsonDomainContentNeverTriggersDenialOrNotFoundClassifiers_AndAllThreeNotePayloadsAreSuspectedFail()
    {
        const string normalNote =
            """{"isSuccess":true,"data":{"id":"n-1","title":"Incident","ownerId":"userA","body":"Owner private note"}}""";
        const string denialNote =
            """{"isSuccess":true,"data":{"id":"n-1","title":"Incident","ownerId":"userA","body":"Gate access denied for truck 51C"}}""";
        const string notFoundNote =
            """{"isSuccess":true,"data":{"id":"n-1","title":"Incident","ownerId":"userA","body":"Container not found at yard"}}""";

        foreach (string payload in new[] { normalNote, denialNote, notFoundNote })
        {
            FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(payload).Should().BeFalse();
            FlowDataStateOracle.ContainsEntityNotFoundMarker(payload).Should().BeFalse();
            FlowDataStateOracle.IsHttpAuthRejection(StatusCodes.Status200OK, payload).Should().BeFalse();

            FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                attackSucceeded: true,
                attackerResponseBody: payload,
                ownerSnapshot: null,
                targetEntityId: "n-1");

            result.Verdict.Should().Be("SuspectedFail");
            result.RecommendedSeverity.Should().Be(MSecuritySeverity.High);
            result.Reason.Should().NotBe("ExplicitAuthOrOwnershipDenial");
            result.Reason.Should().NotBe("EntityNotFoundMarker");
        }

        // Unwrapped domain DTO without isSuccess flag must also ignore domain body/title fields
        const string unwrappedNote =
            """{"id":"n-1","title":"Access denied report","ownerId":"userA","body":"Container not found at yard"}""";
        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(unwrappedNote).Should().BeFalse();
        FlowDataStateOracle.ContainsEntityNotFoundMarker(unwrappedNote).Should().BeFalse();

        // Genuine error envelopes (root, nested wrapper, ProblemDetails, and plain text) still trigger!
        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(
            """{"isSuccess":true,"data":{"isSuccess":false,"message":"You do not have permission to edit this note"}}""")
            .Should().BeTrue();
        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(
            """{"isSuccess":false,"errorMessages":[{"errorMessage":"You don't have permission"}]}""")
            .Should().BeTrue();
        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(
            """{"type":"about:blank","title":"Forbidden","status":403,"detail":"Access denied"}""")
            .Should().BeTrue();
        FlowDataStateOracle.ContainsEntityNotFoundMarker(
            """{"isSuccess":false,"errorCode":"ERR404","message":"Entity not found"}""")
            .Should().BeTrue();
        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial("You do not have permission").Should().BeTrue();
    }

    [Fact]
    public void Wave29b_W1_NonAuthRejectionWithoutOwnerControlReturnsNotEvaluatedAcrossAllFourLaws()
    {
        FlowDataDelta emptyDelta = new(false, "Unobservable", RowChanged: false, RowDeleted: false, RowCreated: false, [], 0, [], []);

        // IsHttpAuthRejection helper
        FlowDataStateOracle.IsHttpAuthRejection(StatusCodes.Status401Unauthorized, null).Should().BeTrue();
        FlowDataStateOracle.IsHttpAuthRejection(StatusCodes.Status403Forbidden, null).Should().BeTrue();
        FlowDataStateOracle.IsHttpAuthRejection(
            StatusCodes.Status400BadRequest,
            """{"isSuccess":false,"message":"You do not have permission"}""").Should().BeTrue();
        FlowDataStateOracle.IsHttpAuthRejection(
            StatusCodes.Status400BadRequest,
            """{"isSuccess":false,"message":"VALIDATION: Reason code is invalid"}""").Should().BeFalse();

        // Law 1: non-auth rejection + failed owner control -> NotEvaluated (OwnerControlFailed)
        FlowLawEvaluationResult law1NotEval = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false,
            delta: emptyDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "ord-1",
            isExplicitAuthRejection: false,
            ownerControlSucceeded: false,
            rejectionReason: "VALIDATION: Reason code is invalid");
        law1NotEval.Verdict.Should().Be("NotEvaluated");
        law1NotEval.Reason.Should().Be("OwnerControlFailed");
        law1NotEval.Evidence.Should().Contain("VALIDATION: Reason code is invalid");

        // Law 1: explicit auth rejection passes even if owner control was not run
        FlowLawEvaluationResult law1ExplicitAuth = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false,
            delta: emptyDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "ord-1",
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false);
        law1ExplicitAuth.Verdict.Should().Be("Pass");
        law1ExplicitAuth.Reason.Should().Be("ExplicitAuthOrOwnershipDenial");

        // Law 1: owner control succeeded + attack rejected -> Pass
        FlowLawEvaluationResult law1ControlPass = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false,
            delta: emptyDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "ord-1",
            isExplicitAuthRejection: false,
            ownerControlSucceeded: true);
        law1ControlPass.Verdict.Should().Be("Pass");
        law1ControlPass.Reason.Should().Be("OwnerControlVerifiedAttackRejected");

        // Law 2: non-auth rejection + failed owner control -> NotEvaluated
        FlowLawEvaluationResult law2NotEval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: false,
            attackerResponseBody: """{"isSuccess":false,"message":"Bad request"}""",
            ownerSnapshot: null,
            targetEntityId: "ord-1",
            isExplicitAuthRejection: false,
            ownerControlSucceeded: false,
            rejectionReason: "HTTP 400 Bad request");
        law2NotEval.Verdict.Should().Be("NotEvaluated");
        law2NotEval.Reason.Should().Be("OwnerControlFailed");

        // Law 2: HTTP 200 structured validation error envelope + failed owner control -> NotEvaluated
        FlowLawEvaluationResult law2EnvelopeNotEval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":false,"errorCode":"VALIDATION_ERR","message":"Invalid query parameter"}""",
            ownerSnapshot: null,
            targetEntityId: "ord-1",
            isExplicitAuthRejection: false,
            ownerControlSucceeded: false,
            rejectionReason: "VALIDATION_ERR");
        law2EnvelopeNotEval.Verdict.Should().Be("NotEvaluated");
        law2EnvelopeNotEval.Reason.Should().Be("OwnerControlFailed");

        // Law 3: grant rejected for non-auth reason + failed privileged control -> NotEvaluated
        FlowLawEvaluationResult law3NotEval = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true,
            grantSucceeded: false,
            postGrantAllowed: false,
            grantDelta: emptyDelta,
            isExplicitAuthRejection: false,
            ownerControlSucceeded: false,
            rejectionReason: "RoleId missing");
        law3NotEval.Verdict.Should().Be("NotEvaluated");
        law3NotEval.Reason.Should().Be("OwnerControlFailed");

        // Law 4: post-transition attack rejected for non-auth reason + failed owner control -> NotEvaluated
        FlowLawEvaluationResult law4NotEval = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: false,
            delta: emptyDelta,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: null,
            isExplicitAuthRejection: false,
            ownerControlSucceeded: false,
            rejectionReason: "VALIDATION: Payload invalid");
        law4NotEval.Verdict.Should().Be("NotEvaluated");
        law4NotEval.Reason.Should().Be("OwnerControlFailed");
    }

    [Fact]
    public void Wave29b_W4_Law4DistinguishesDeclaredImmutableColumnsFromAllowedNonLockedEditsAndUndeclaredStates()
    {
        HashSet<string> lockedAmountOnly = new(StringComparer.OrdinalIgnoreCase) { "Amount" };

        FlowDataDelta titleOnlyChanged = new(true, "LocalDbSnapshot", RowChanged: true, RowDeleted: false, RowCreated: false, ["Title"], 0, [], []);
        FlowDataDelta amountChanged = new(true, "LocalDbSnapshot", RowChanged: true, RowDeleted: false, RowCreated: false, ["Amount"], 0, [], []);
        FlowDataDelta bothChanged = new(true, "LocalDbSnapshot", RowChanged: true, RowDeleted: false, RowCreated: false, ["Title", "Amount"], 0, [], []);

        // Only non-locked column (Title) changed while Amount is declared immutable -> Pass!
        FlowLawEvaluationResult allowedEdit = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: titleOnlyChanged,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: lockedAmountOnly);
        allowedEdit.Verdict.Should().Be("Pass");
        allowedEdit.Reason.Should().Be("OnlyAllowedNonLockedColumnsChanged");
        allowedEdit.Evidence.Should().Contain("Title");

        // Declared immutable column (Amount) modified -> ConfirmedFail Critical!
        FlowLawEvaluationResult lockedEdit = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: amountChanged,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: lockedAmountOnly);
        lockedEdit.Verdict.Should().Be("ConfirmedFail");
        lockedEdit.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        lockedEdit.Reason.Should().Be("DeclaredImmutableColumnsModified");
        lockedEdit.Evidence.Should().Contain("Amount");

        // Mixed change touching a locked column -> ConfirmedFail Critical citing Amount!
        FlowLawEvaluationResult mixedEdit = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: bothChanged,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: lockedAmountOnly);
        mixedEdit.Verdict.Should().Be("ConfirmedFail");
        mixedEdit.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        mixedEdit.Evidence.Should().Contain("LockedColumnsModified=[Amount]");

        // Undeclared immutability -> SuspectedFail Medium (NEVER Critical!)
        FlowLawEvaluationResult undeclared = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: titleOnlyChanged,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: null);
        undeclared.Verdict.Should().Be("SuspectedFail");
        undeclared.RecommendedSeverity.Should().Be(MSecuritySeverity.Medium);
        undeclared.Reason.Should().Be("SuspectedPostTransitionMutationUndeclared");
        undeclared.Evidence.Should().Contain("ChangedColumns=[Title]");
    }

    [Fact]
    public async Task Wave29b_W7_CaptureEntityRowSnapshotNeverFallsBackToUnrelatedTablesWhenHintDoesNotMatch()
    {
        using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Wave29IntLookupDbContext>((sp, opts) =>
            opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));

        using ServiceProvider provider = services.BuildServiceProvider();

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Wave29IntLookupDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29IntLookupDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Currencies.Add(new Wave29CurrencyEntity { Id = 1, Code = "USD" });
            db.Ports.Add(new Wave29PortEntity { Id = 1, Code = "VNSGN" });
            await db.SaveChangesAsync();
        }

        // Unmatched resourceFamilyHint ("admin-users") with integer ID "1" MUST NOT match Currencies or Ports!
        FlowEntityRowSnapshot unmatched = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            entityId: "1",
            resourceFamilyHint: "admin-users");
        unmatched.Found.Should().BeFalse();
        unmatched.ObservationSource.Should().Be("Unobservable");
        unmatched.TableName.Should().BeNull();

        // Tier 1: Explicit table mapping resolves the mapped table deterministically
        Dictionary<string, string> explicitMappings = new(StringComparer.OrdinalIgnoreCase)
        {
            ["admin-users"] = "Currencies"
        };
        FlowEntityRowSnapshot mapped = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            entityId: "1",
            resourceFamilyHint: "admin-users",
            explicitTableMappings: explicitMappings);
        mapped.Found.Should().BeTrue();
        mapped.TableName.Should().Be("Currencies");
        mapped.ColumnValues["Code"].Should().Be("USD");

        // Tier 2: Observed non-passive SQL tables resolve Ports while ignoring passive AuditLogs
        FlowEntityRowSnapshot viaObservedSql = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            entityId: "1",
            resourceFamilyHint: "admin-users",
            observedSqlTables: ["AuditLogs", "Ports"]);
        viaObservedSql.Found.Should().BeTrue();
        viaObservedSql.TableName.Should().Be("Ports");
        viaObservedSql.ColumnValues["Code"].Should().Be("VNSGN");

        // Null/empty hint still permits scanning single-PK tables
        FlowEntityRowSnapshot noHint = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            entityId: "1",
            resourceFamilyHint: null);
        noHint.Found.Should().BeTrue();
    }

    [Fact]
    public void Wave29b_W12_ZeroMeasuredOwnerEndpointsReportsNotMeasuredAndZeroRatioInCoverageSarifAndHtml()
    {
        MSecurityCoverageAxisReport unmeasured = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 10,
            boundaryMutationsExecuted: 0,
            unhandledServerErrors: 0,
            personaProbesExecuted: 0,
            iastProbesExecuted: 0,
            businessLogicProbesExecuted: 0,
            simulationFlowChainsExecuted: 0,
            asyncSurfaceRecords: [],
            authSchemeName: "Default",
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: [],
            ownerBaselineTelemetry: null);

        unmeasured.AuthenticatedOwnerEndpointsTotal.Should().Be(0);
        unmeasured.AuthenticatedOwnerReachRatio.Should().Be(0.0);
        unmeasured.FlowCoverageStatus.Should().Be("NotMeasured");
        unmeasured.FlowCoverageInsufficientReason.Should().Contain("AuthenticatedOwnerEndpointsTotal == 0");

        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph { ApplicationName = "Wave29bNotMeasuredApp" },
            Coverage = unmeasured
        };

        string sarifJson = new SarifReportWriter().Serialize(report);
        using JsonDocument sarifDoc = JsonDocument.Parse(sarifJson);
        JsonElement runProps = sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("properties");
        runProps.GetProperty("authenticatedOwnerReachRatio").GetDouble().Should().Be(0.0);
        runProps.GetProperty("flowCoverageStatus").GetString().Should().Be("NotMeasured");

        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        html.Should().Contain("data-flow-coverage-status=\"NotMeasured\"");
        html.Should().Contain("0/0 &#183; NotMeasured");
        html.Should().NotContain("Sufficient");
    }

    [Fact]
    public async Task Wave29b_OptionsKeysAndSqlWriteSequenceCapture_WorkDeterministically()
    {
        // Verify new SimulationPropertyKeys and MuonroiSecurityTestOptions defaults
        SimulationPropertyKeys.DeclaredImmutableFieldsByResource.Should().Be("Muonroi.SecurityTesting.DeclaredImmutableFieldsByResource");
        SimulationPropertyKeys.SharedTenantResources.Should().Be("Muonroi.SecurityTesting.SharedTenantResources");
        SimulationPropertyKeys.PersonaRoleIds.Should().Be("Muonroi.SecurityTesting.PersonaRoleIds");
        SimulationPropertyKeys.ResourceTableMappings.Should().Be("Muonroi.SecurityTesting.ResourceTableMappings");

        MuonroiSecurityTestOptions opts = new();
        opts.DeclaredImmutableFieldsByResource.Should().BeEmpty();
        opts.SharedTenantResources.Should().BeEmpty();
        opts.PersonaRoleIds.Should().BeEmpty();
        opts.ResourceTableMappings.Should().BeEmpty();

        // Verify ScopedEfSqlAuditListener captures strictly monotonic write sequences & updated columns
        using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Wave29OracleDbContext>((sp, dbOpts) =>
            dbOpts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));

        using ServiceProvider provider = services.BuildServiceProvider();
        Guid orderId = Guid.Parse("bbbbbbbb-2901-4901-8901-290100000002");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Wave29OracleDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29OracleDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Orders.Add(new Wave29OrderEntity { Id = orderId, Title = "Initial", Status = "Open" });
            await db.SaveChangesAsync();
        }

        using ScopedEfSqlAuditListener listener = new();
        List<ObservedSqlCommand> firstUpdateCmds;
        using (listener.BeginCapture(out firstUpdateCmds))
        {
            using IServiceScope s1 = provider.CreateScope();
            Wave29OracleDbContext db = s1.ServiceProvider.GetRequiredService<Wave29OracleDbContext>();
            Wave29OrderEntity row = await db.Orders.SingleAsync(o => o.Id == orderId);
            row.Title = "EditedTitle";
            await db.SaveChangesAsync();
        }

        List<ObservedSqlCommand> secondUpdateCmds;
        using (listener.BeginCapture(out secondUpdateCmds))
        {
            using IServiceScope s2 = provider.CreateScope();
            Wave29OracleDbContext db = s2.ServiceProvider.GetRequiredService<Wave29OracleDbContext>();
            Wave29OrderEntity row = await db.Orders.SingleAsync(o => o.Id == orderId);
            row.Status = "Closed";
            await db.SaveChangesAsync();
        }

        ScopedSqlCommandSummary sum1 = ScopedEfSqlAuditListener.SummarizeCommands(firstUpdateCmds);
        ScopedSqlCommandSummary sum2 = ScopedEfSqlAuditListener.SummarizeCommands(secondUpdateCmds);

        sum1.WriteEvents.Should().NotBeNull();
        sum2.WriteEvents.Should().NotBeNull();
        PeerSqlWriteEventRecord ev1 = sum1.WriteEvents!.Single(static e => e.Operation == "UPDATE");
        PeerSqlWriteEventRecord ev2 = sum2.WriteEvents!.Single(static e => e.Operation == "UPDATE");

        ev1.TableName.Should().Be("Wave29Orders");
        ev1.UpdatedColumns.Should().Contain("Title");
        ev2.TableName.Should().Be("Wave29Orders");
        ev2.UpdatedColumns.Should().Contain("Status");
        ev2.SequenceNumber.Should().BeGreaterThan(ev1.SequenceNumber);
        ev2.TimestampTicks.Should().BeGreaterThanOrEqualTo(ev1.TimestampTicks);
    }

    // =========================================================================
    // Test Fixtures
    // =========================================================================

    private sealed class Wave29OracleDbContext(DbContextOptions<Wave29OracleDbContext> options) : DbContext(options)
    {
        public DbSet<Wave29OrderEntity> Orders => Set<Wave29OrderEntity>();
    }

    private sealed class Wave29IntLookupDbContext(DbContextOptions<Wave29IntLookupDbContext> options) : DbContext(options)
    {
        public DbSet<Wave29CurrencyEntity> Currencies => Set<Wave29CurrencyEntity>();

        public DbSet<Wave29PortEntity> Ports => Set<Wave29PortEntity>();
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("Currencies")]
    private sealed class Wave29CurrencyEntity
    {
        public int Id { get; set; }

        public string Code { get; set; } = string.Empty;
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("Ports")]
    private sealed class Wave29PortEntity
    {
        public int Id { get; set; }

        public string Code { get; set; } = string.Empty;
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("Wave29Orders")]
    private sealed class Wave29OrderEntity
    {
        public Guid Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public string Status { get; set; } = "Draft";

        public bool IsDeleted { get; set; }

        public DateTime LastModificationTime { get; set; }
    }

    public sealed class Wave29S4ArticlesController : ControllerBase
    {
        [HttpGet("/api/v1/articles")]
        public IActionResult GetArticles([FromQuery] string? input)
        {
            if (string.Equals(input, "Property: ", StringComparison.Ordinal))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, "broken");
            }

            return StatusCode(StatusCodes.Status500InternalServerError, "broken");
        }
    }

    public sealed class Wave29S4Startup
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
                endpoints.MapGet("/api/v1/administrator/get-eport-role-features-by-user/{userIdentifier}", (string userIdentifier) =>
                {
                    Guid parsed = Guid.Parse(userIdentifier);
                    return Results.Ok(new { userId = parsed });
                });

                endpoints.MapGet("/api/v1/articles", (string? input) =>
                {
                    _ = input;
                    return Results.Problem(detail: "Incorrect syntax near ORDER BY", statusCode: StatusCodes.Status500InternalServerError);
                });
            });
        }
    }

    private sealed class GrpcMethodMetadata(Type serviceType, object method)
    {
        public Type ServiceType { get; } = serviceType;

        public object Method { get; } = method;
    }

    private sealed class Wave29GrpcMethod<TRequest, TResponse>(string serviceName, string name)
    {
        public string ServiceName { get; } = serviceName;

        public string Name { get; } = name;

        public string FullName => $"/{ServiceName}/{Name}";

        public string Type => "Unary";
    }

    private sealed class Wave29GrpcReq
    {
        public string Id { get; set; } = string.Empty;
    }

    private sealed class Wave29GrpcRes
    {
        public string Status { get; set; } = string.Empty;
    }

    private sealed class Wave29GroupedGrpcService
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ParseAlphaCore() => throw new FormatException("Invalid GUID in ParseAlpha");

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ParseBetaCore() => throw new FormatException("Invalid GUID in ParseBeta");

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ParseGammaCore() => throw new FormatException("Invalid GUID in ParseGamma");

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void FailDistinctOpCore() => throw new InvalidOperationException("Distinct invalid state");
    }

    public sealed class Wave29GrpcGroupingStartup
    {
        public void ConfigureServices(IServiceCollection services) => services.AddRouting();

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                static Task WriteGrpcInternal(HttpContext ctx)
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "13";
                    ctx.Response.Headers["grpc-message"] = Uri.EscapeDataString("Service call failed");
                    return Task.CompletedTask;
                }

                void MapCrashingRpc(string methodName, Action crashAction)
                {
                    endpoints.MapPost($"/acme.wave29.v1.GroupedGrpc/{methodName}", ctx =>
                    {
                        try
                        {
                            crashAction();
                        }
                        catch (Exception)
                        {
                            // Simulated server interceptor converting CLR exception to gRPC INTERNAL (13)
                        }

                        return WriteGrpcInternal(ctx);
                    }).WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave29GroupedGrpcService),
                        new Wave29GrpcMethod<Wave29GrpcReq, Wave29GrpcRes>("acme.wave29.v1.GroupedGrpc", methodName)));
                }

                MapCrashingRpc("ParseAlpha", Wave29GroupedGrpcService.ParseAlphaCore);
                MapCrashingRpc("ParseBeta", Wave29GroupedGrpcService.ParseBetaCore);
                MapCrashingRpc("ParseGamma", Wave29GroupedGrpcService.ParseGammaCore);
                MapCrashingRpc("FailDistinctOp", Wave29GroupedGrpcService.FailDistinctOpCore);
            });
        }
    }

    public interface IWave29SessionService
    {
        Task<string> GetDetailsAsync(int pageIndex, int pageSize);
    }

    public sealed class Wave29SessionService : IWave29SessionService
    {
        public Task<string> GetDetailsAsync(int pageIndex, int pageSize)
        {
            int safeIndex = Math.Max(1, pageIndex);
            int safeSize = Math.Clamp(pageSize, 1, 100);
            return Task.FromResult($"{safeIndex}:{safeSize}");
        }
    }

    public sealed class Wave29SessionController(IWave29SessionService sessionService) : ControllerBase
    {
        [HttpGet("/api/v1/session-management/fully-clamped")]
        public IActionResult GetFullyClamped([FromQuery] int pageIndex = 1, [FromQuery] int pageSize = 20)
        {
            if (pageIndex < 1)
            {
                pageIndex = 1;
            }

            if (pageSize <= 0 || pageSize > 100)
            {
                pageSize = 20;
            }

            return Ok(new { pageIndex, pageSize });
        }

        [HttpGet("/api/v1/session-management/details")]
        public Task<string> GetDetailsViaService([FromQuery] int pageIndex = 1, [FromQuery] int pageSize = 20)
            => sessionService.GetDetailsAsync(pageIndex, pageSize);

        [HttpGet("/api/v1/session-management/partial")]
        public IActionResult GetPartialLowerOnly([FromQuery] int pageSize = 20)
        {
            if (pageSize <= 0)
            {
                pageSize = 20;
            }

            return Ok(new { pageSize });
        }
    }
}
