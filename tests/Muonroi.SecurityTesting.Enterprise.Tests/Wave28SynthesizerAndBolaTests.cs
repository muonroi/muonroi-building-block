using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Mesh;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave28SynthesizerAndBolaTests
{
    private const string TenantA = "TENANT-A";
    private const string TenantB = "TENANT-B";
    private const string OwnerUserId = "11111111-2800-4800-8800-111111111111";
    private const string AttackerUserId = "22222222-2800-4800-8800-222222222222";
    private const string LowPrivUserId = "33333333-2800-4800-8800-333333333333";
    private const string IntraUserId = "44444444-2800-4800-8800-444444444444";

    // -------------------------------------------------------------------------
    // N1: Envelope Root `id` Harvesting & False EmptyOrNullDataEnvelope Guard
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000001","utcTime":"2026-12-24T00:00:00Z","source":0,"isSuccess":true,"data":true}""")]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000002","isSuccess":true,"data":null}""")]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000003","isSuccess":true,"data":[]}""")]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000004","isSuccess":true,"statusCode":200,"data":"Module not found."}""")]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000005","traceId":"t-1","result":false}""")]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000006","isSuccess":false,"message":"Module with ID xyz not found","data":null}""")]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000007","isSuccess":true,"data":{"id":"bbbbbbbb-0000-4000-8000-000000000007","isSuccess":false,"message":"Denied"}}""")]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000008","errorCode":"NOT_FOUND","data":{"id":"bbbbbbbb-0000-4000-8000-000000000008"}}""")]
    [InlineData("""{"id":"aaaaaaaa-0000-4000-8000-000000000009","errors":["Validation failed"],"data":{"id":"bbbbbbbb-0000-4000-8000-000000000009"}}""")]
    public void N1_TryHarvestEntityId_NeverHarvestsRootIdFromWrapperOrFailedEnvelopes(string jsonBody)
    {
        using HttpResponseMessage response = new(HttpStatusCode.OK);
        string? harvested = EndpointPayloadSynthesizer.TryHarvestEntityId(response, jsonBody);
        Assert.Null(harvested);
    }

    [Fact]
    public void N1_TryHarvestEntityId_ExtractsInnerEntityIdFromSuccessWrapperEnvelopeWithoutUsingRootId()
    {
        const string correlationId = "aaaaaaaa-1111-4111-8111-000000000001";
        const string realEntityId = "bbbbbbbb-2222-4222-8222-000000000002";

        using HttpResponseMessage response = new(HttpStatusCode.OK);
        string objectDataEnvelope = $$$"""{"id":"{{{correlationId}}}","utcTime":"2026-12-24T00:00:00Z","source":0,"status":"","errorCode":"","message":"OK","isSuccess":true,"data":{"id":"{{{realEntityId}}}","name":"Feature A"}}""";
        string scalarDataEnvelope = $$$"""{"id":"{{{correlationId}}}","isSuccess":true,"data":"{{{realEntityId}}}"}""";

        Assert.Equal(realEntityId, EndpointPayloadSynthesizer.TryHarvestEntityId(response, objectDataEnvelope));
        Assert.Equal(realEntityId, EndpointPayloadSynthesizer.TryHarvestEntityId(response, scalarDataEnvelope));
    }

    [Fact]
    public async Task N1_DeleteBolaWithNotCapturedOwnerAndNotFoundEnvelope_RecordsNotEvaluatedNeverPass()
    {
        const string seededFeatureId = "ffffffff-2801-4801-8801-280100000001";
        Wave28AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["admin-feature"] = [seededFeatureId];

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = GetHeader(req, "Authorization");
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal) &&
                req.Method == HttpMethod.Delete &&
                path.Contains("/admin-feature/", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"99999999-0000-4000-8000-000000000099","isSuccess":false,"message":"Feature not found.","data":null}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28N1DeleteNotFoundApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/administrator/admin-feature/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/administrator/admin-feature/{id}"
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
        SecurityOracleVerificationRecord bolaRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "DELETE /api/v1/administrator/admin-feature/{id}");

        Assert.Equal("NotEvaluated", bolaRec.Outcome);
        Assert.NotEqual("EmptyOrNullDataEnvelope", bolaRec.Reason);
    }

    [Fact]
    public async Task N1_GetBolaWithOwner200ButAttackerNotFoundEnvelope_RecordsNotEvaluatedTargetNotFoundByAttacker()
    {
        const string seededFeatureId = "ffffffff-2802-4802-8802-280200000002";
        Wave28AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["admin-feature"] = [seededFeatureId];

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = GetHeader(req, "Authorization");
            string? hdrTenant = GetHeader(req, "X-Tenant-Code");

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal) &&
                string.Equals(hdrTenant, TenantA, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"id":"11111111-0000-4000-8000-000000000001","isSuccess":true,"data":{"id":"{{{seededFeatureId}}}","name":"Secret Feature"}}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"99999999-0000-4000-8000-000000000099","isSuccess":false,"message":"Feature not found.","data":null}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28N1GetNotFoundEnvelopeApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/administrator/admin-feature/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/administrator/admin-feature/{id}"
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
        SecurityOracleVerificationRecord bolaRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "GET /api/v1/administrator/admin-feature/{id}");

        Assert.Equal("NotEvaluated", bolaRec.Outcome);
        Assert.Equal("TargetNotFoundByAttacker", bolaRec.Reason);
    }

    // -------------------------------------------------------------------------
    // N2: Typed Resource-Family Resolution & Peer Pure-Create-Insert Guard
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("roleId", "/api/v1/admin-roles/create-or-update-admin-role", "admin-role", "role")]
    [InlineData("roleId", "/api/v1/eport-roles/create-or-update-eport-role", "eport-role", "role")]
    [InlineData("moduleId", "/api/v1/administrator/admin-feature", "admin-module", "module")]
    [InlineData("moduleId", "/api/v1/administrator/admin-module", "admin-module", "module")]
    [InlineData("moduleId", "/api/v1/administrator/eport-feature", "eport-module", "module")]
    [InlineData("featureId", "/api/v1/administrator/admin-feature", "admin-feature", "feature")]
    [InlineData("featureId", "/api/v1/administrator/eport-feature", "eport-feature", "feature")]
    [InlineData("versionId", "/api/v1/articles/{articleId}/versions/{versionId}", "article-version", "version")]
    [InlineData("articleId", "/api/v1/articles/{articleId}/versions/{versionId}", "article", null)]
    [InlineData("customerId", "/api/v1/customers/customer", "customer", null)]
    [InlineData("userIdentifier", "/api/v1/account/users/{userIdentifier}", "account-user", "user")]
    [InlineData("id", "/api/v1/administrator/admin-feature/{id}", "admin-feature", null)]
    [InlineData("id", "/api/v1/administrator/eport-module/{id}", "eport-module", null)]
    [InlineData("id", "/api/v1/articles/{id}", "article", null)]
    [InlineData("ids", "/api/v1/tenant-configs/delete", "tenant-config", null)]
    public void N2_ResolveResourceFamilyCandidates_InfersPreferredAndFallbackFamiliesGenerically(
        string fieldOrParam,
        string routeTemplate,
        string expectedFirst,
        string? expectedFallback)
    {
        IReadOnlyList<string> candidates = EndpointPayloadSynthesizer.ResolveResourceFamilyCandidates(
            fieldOrParam,
            routeTemplate);

        Assert.NotEmpty(candidates);
        Assert.Equal(expectedFirst, candidates[0]);
        if (!string.IsNullOrWhiteSpace(expectedFallback))
        {
            Assert.Contains(expectedFallback, candidates);
        }
    }

    [Fact]
    public void N2_BuildJsonPayload_UsesTypedSeededResourceIds_AndNeverSubstitutesUnrelatedUserId()
    {
        const string userGuid = "10000000-2803-4803-8803-000000000001";
        const string adminRoleGuid = "20000000-2803-4803-8803-000000000002";
        const string eportRoleGuid = "30000000-2803-4803-8803-000000000003";
        const string adminModuleGuid = "40000000-2803-4803-8803-000000000004";
        const string adminFeatureGuid = "50000000-2803-4803-8803-000000000005";

        SensitiveLeakLogSpy leakSpy = new();
        EnterpriseSecurityAuditOptions options = new();
        options.SeededResourceIds["user"] = [userGuid];
        options.SeededResourceIds["admin-role"] = [adminRoleGuid];
        options.SeededResourceIds["eport-role"] = [eportRoleGuid];
        options.SeededResourceIds["admin-module"] = [adminModuleGuid];
        options.SeededResourceIds["admin-feature"] = [adminFeatureGuid];

        Dictionary<string, string> legacyDisposableOnlyUser = new(StringComparer.OrdinalIgnoreCase)
        {
            ["*"] = userGuid,
            ["id"] = userGuid,
            ["userId"] = userGuid
        };

        // 1. admin-role gets adminRoleGuid + [adminFeatureGuid]
        MApiSecurityEndpointNode adminRoleEp = new()
        {
            EndpointId = "POST /api/v1/admin-roles/create-or-update-admin-role",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/admin-roles/create-or-update-admin-role",
                RequestBodyTypeName = typeof(RoleUpsertSampleDto).AssemblyQualifiedName
            }
        };
        JsonObject? adminRolePayload = EndpointPayloadSynthesizer.BuildJsonPayload(
            adminRoleEp,
            options,
            leakSpy,
            disposableTargetEntityIds: legacyDisposableOnlyUser);
        Assert.NotNull(adminRolePayload);
        Assert.Equal(adminRoleGuid, adminRolePayload["roleId"]?.GetValue<string>());
        JsonArray adminFeatureArr = Assert.IsType<JsonArray>(adminRolePayload["featureIds"]);
        Assert.Single(adminFeatureArr);
        Assert.Equal(adminFeatureGuid, adminFeatureArr[0]?.GetValue<string>());

        // 2. eport-role gets eportRoleGuid (never adminRoleGuid or userGuid)
        MApiSecurityEndpointNode eportRoleEp = new()
        {
            EndpointId = "POST /api/v1/eport-roles/create-or-update-eport-role",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/eport-roles/create-or-update-eport-role",
                RequestBodyTypeName = typeof(RoleUpsertSampleDto).AssemblyQualifiedName
            }
        };
        JsonObject? eportRolePayload = EndpointPayloadSynthesizer.BuildJsonPayload(
            eportRoleEp,
            options,
            leakSpy,
            disposableTargetEntityIds: legacyDisposableOnlyUser);
        Assert.NotNull(eportRolePayload);
        Assert.Equal(eportRoleGuid, eportRolePayload["roleId"]?.GetValue<string>());

        // 3. admin-feature gets adminModuleGuid for moduleId
        MApiSecurityEndpointNode adminFeatureEp = new()
        {
            EndpointId = "POST /api/v1/administrator/admin-feature",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/administrator/admin-feature",
                RequestBodyTypeName = typeof(FeatureCreateSampleDto).AssemblyQualifiedName
            }
        };
        JsonObject? adminFeaturePayload = EndpointPayloadSynthesizer.BuildJsonPayload(
            adminFeatureEp,
            options,
            leakSpy,
            disposableTargetEntityIds: legacyDisposableOnlyUser);
        Assert.NotNull(adminFeaturePayload);
        Assert.Equal(adminModuleGuid, adminFeaturePayload["moduleId"]?.GetValue<string>());

        // 4. eport-feature has NO eport-module seeded -> MUST NOT steal adminModuleGuid OR userGuid!
        MApiSecurityEndpointNode eportFeatureEp = new()
        {
            EndpointId = "POST /api/v1/administrator/eport-feature",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/administrator/eport-feature",
                RequestBodyTypeName = typeof(FeatureCreateSampleDto).AssemblyQualifiedName
            }
        };
        JsonObject? eportFeaturePayload = EndpointPayloadSynthesizer.BuildJsonPayload(
            eportFeatureEp,
            options,
            leakSpy,
            disposableTargetEntityIds: legacyDisposableOnlyUser);
        Assert.NotNull(eportFeaturePayload);
        string? eportModuleId = eportFeaturePayload["moduleId"]?.GetValue<string>();
        Assert.NotEqual(userGuid, eportModuleId);
        Assert.NotEqual(adminModuleGuid, eportModuleId);
        Assert.True(Guid.TryParse(eportModuleId, out Guid parsedFallback) && parsedFallback != Guid.Empty);
    }

    [Fact]
    public void N2_IsPureCreateInsertWithoutTargetReadOrUpdate_DetectsPeerPureInsertAndPreservesUpdates()
    {
        const string targetRoleId = "aaaaaaaa-2804-4804-8804-000000000001";
        const string brandNewRoleId = "bbbbbbbb-2804-4804-8804-000000000002";

        MApiSecurityEndpointNode postEndpoint = new()
        {
            EndpointId = "POST /api/v1/admin-roles/create-or-update-admin-role",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/admin-roles/create-or-update-admin-role"
            }
        };

        SecurityProbeCaptureContext captureContext = new();
        using SecurityProbeCaptureScope emptyLocalScope = captureContext.BeginScope(
            postEndpoint,
            SecurityPersonaKind.CrossTenantAttacker);

        // Case 1: Peer performed SELECT (0 rows) + INSERT of brand-new ID (not referencing targetRoleId) -> pure create!
        MeshHttpCallRecord peerPureInsert = new(
            SourceService: "gateway-svc",
            TargetService: "admin-svc",
            Method: "POST",
            RequestUri: "http://admin.internal/Admin.RoleGrpc/CreateOrUpdateRole",
            HadAuthorizationHeader: true,
            TenantHeaderValue: TenantB,
            StatusCode: 200,
            GrpcStatus: "0",
            IsVirtualized: false,
            PeerSqlReadCount: 1,
            PeerSqlWriteCount: 2,
            PeerSqlWriteTables: ["roles", "role_tenant"],
            PeerSqlReferencedIds: [targetRoleId, brandNewRoleId],
            PeerSqlInsertCount: 2,
            PeerSqlUpdateCount: 0,
            PeerSqlDeleteCount: 0,
            PeerSqlMutationReferencedIds: [],
            PeerSqlInsertReferencedIds: [brandNewRoleId]);

        Assert.True(StatefulCrudAttackRunner.IsPureCreateInsertWithoutTargetReadOrUpdate(
            postEndpoint,
            emptyLocalScope,
            [peerPureInsert],
            targetRoleId));

        // Case 2: Peer performed UPDATE on target entity -> NOT pure create!
        MeshHttpCallRecord peerUpdate = peerPureInsert with
        {
            PeerSqlWriteCount = 1,
            PeerSqlInsertCount = 0,
            PeerSqlUpdateCount = 1,
            PeerSqlMutationReferencedIds = [targetRoleId],
            PeerSqlInsertReferencedIds = []
        };

        Assert.False(StatefulCrudAttackRunner.IsPureCreateInsertWithoutTargetReadOrUpdate(
            postEndpoint,
            emptyLocalScope,
            [peerUpdate],
            targetRoleId));

        // Case 3: Peer INSERT directly referenced targetRoleId (e.g. child row attached to Tenant-A entity) -> NOT pure create!
        MeshHttpCallRecord peerInsertReferencingTarget = peerPureInsert with
        {
            PeerSqlInsertReferencedIds = [targetRoleId]
        };

        Assert.False(StatefulCrudAttackRunner.IsPureCreateInsertWithoutTargetReadOrUpdate(
            postEndpoint,
            emptyLocalScope,
            [peerInsertReferencingTarget],
            targetRoleId));
    }

    [Fact]
    public async Task N2_BodyIdBolaPeerPureCreateInsert_RecordsNotEvaluatedWithoutEmittingFalseMsec103()
    {
        const string seededRoleId = "cccccccc-2805-4805-8805-280500000001";
        const string newTenantBRoleId = "dddddddd-2805-4805-8805-280500000002";

        Wave28AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["admin-role"] = [seededRoleId];

        using SecurityMeshHost meshHost = new();
        ServiceCollection services = new();
        services.AddSingleton(meshHost);
        await using ServiceProvider sp = services.BuildServiceProvider();

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = GetHeader(req, "Authorization");
            string? hdrTenant = GetHeader(req, "X-Tenant-Code");
            string? corrId = GetHeader(req, "X-Correlation-Id");

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal) &&
                string.Equals(hdrTenant, TenantA, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                });
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-svc",
                    TargetService: "admin-svc",
                    Method: "POST",
                    RequestUri: "http://admin.internal/Admin.RoleGrpc/CreateOrUpdateRole",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantB,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 2,
                    PeerSqlWriteTables: ["roles", "role_tenant"],
                    PeerSqlReferencedIds: [seededRoleId, newTenantBRoleId],
                    PeerSqlInsertCount: 2,
                    PeerSqlUpdateCount: 0,
                    PeerSqlDeleteCount: 0,
                    PeerSqlMutationReferencedIds: [],
                    PeerSqlInsertReferencedIds: [newTenantBRoleId]));

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28N2PeerPureCreateApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/admin-roles/create-or-update-admin-role",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/admin-roles/create-or-update-admin-role",
                        RequestBodyTypeName = typeof(RoleUpsertSampleDto).AssemblyQualifiedName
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

        Assert.DoesNotContain(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord rec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "POST /api/v1/admin-roles/create-or-update-admin-role");
        Assert.Equal("NotEvaluated", rec.Outcome);
        Assert.Equal("PureCreateInsertInAttackerTenant", rec.Reason);
    }

    // -------------------------------------------------------------------------
    // N6: Explicit Ownership Denial Phrases & Typed URI/GUID Synthesis
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"isSuccess":false,"message":"You cannot manage this user."}""", true)]
    [InlineData("""{"isSuccess":false,"message":"You cannot delete data that does not belong to you."}""", true)]
    [InlineData("""{"isSuccess":false,"errors":["You are not allowed to modify this record."]}""", true)]
    [InlineData("""{"isSuccess":true,"data":{"isSuccess":false,"message":"Permission denied for this resource."}}""", true)]
    [InlineData("""{"isSuccess":false,"message":"Some unrelated internal failure."}""", false)]
    public void N6_HasExplicitOwnershipDenialMessage_DetectsGenericOwnershipDenialPhrases(
        string responseBody,
        bool expected)
    {
        bool actual = StatefulCrudAttackRunner.HasExplicitOwnershipDenialMessage(responseBody);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task N6_OwnershipDenialEnvelopesWithZeroWrites_ProducePassOnBothBodyIdAndRouteIdBola()
    {
        const string seededUserId = "eeeeeeee-2806-4806-8806-280600000001";
        const string seededRoleId = "eeeeeeee-2806-4806-8806-280600000002";

        Wave28AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["user"] = [seededUserId];
        options.SeededResourceIds["admin-role"] = [seededRoleId];

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = GetHeader(req, "Authorization");
            string? hdrTenant = GetHeader(req, "X-Tenant-Code");
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal) &&
                string.Equals(hdrTenant, TenantA, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                });
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                if (path.Equals("/api/v1/account/lock-user", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"isSuccess":false,"message":"You cannot manage this user."}""",
                            Encoding.UTF8,
                            "application/json")
                    });
                }

                if (path.Contains("/admin-roles/", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"isSuccess":false,"message":"You cannot delete data that does not belong to you."}""",
                            Encoding.UTF8,
                            "application/json")
                    });
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave28N6OwnershipDenialApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/account/lock-user",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/account/lock-user",
                        RequestBodyTypeName = typeof(LockUserSampleDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/admin-roles/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/admin-roles/{id}"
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

        Assert.DoesNotContain(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord lockUserRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/account/lock-user");
        Assert.Equal("Pass", lockUserRec.Outcome);

        SecurityOracleVerificationRecord deleteRoleRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "DELETE /api/v1/admin-roles/{id}");
        Assert.Equal("Pass", deleteRoleRec.Outcome);
        Assert.Equal("ExplicitOwnershipDenial", deleteRoleRec.Reason);
    }

    [Fact]
    public void N6_BuildRequestUri_PopulatesSeededResourceIds_AndSynthesizesValidGuidForUnseededIdParams()
    {
        const string articleGuid = "11111111-2807-4807-8807-000000000001";
        const string articleVersionGuid = "22222222-2807-4807-8807-000000000002";

        EnterpriseSecurityAuditOptions options = new();
        options.SeededResourceIds["article"] = [articleGuid];
        options.SeededResourceIds["article-version"] = [articleVersionGuid];

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "GET /api/v1/articles/{articleId}/versions/{versionId}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/articles/{articleId}/versions/{versionId}",
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "articleId", Source = "Route", TypeName = "System.String", IsOptional = false },
                    new MApiParameterDescriptor { Name = "versionId", Source = "Route", TypeName = "System.String", IsOptional = false },
                    new MApiParameterDescriptor { Name = "roleId", Source = "Query", TypeName = "System.String", IsOptional = false },
                    new MApiParameterDescriptor { Name = "userIdentifier", Source = "Query", TypeName = "System.String", IsOptional = false },
                    new MApiParameterDescriptor { Name = "taxNo", Source = "Query", TypeName = "System.String", IsOptional = false }
                ]
            }
        };

        string uri = EndpointPayloadSynthesizer.BuildRequestUri(endpoint, options);

        Assert.StartsWith($"/api/v1/articles/{articleGuid}/versions/{articleVersionGuid}?", uri, StringComparison.Ordinal);
        Assert.Contains("roleId=44444444-4444-4444-4444-444444444444", uri, StringComparison.Ordinal);
        Assert.Contains("userIdentifier=44444444-4444-4444-4444-444444444444", uri, StringComparison.Ordinal);
        Assert.Contains("taxNo=seed-1", uri, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Helpers & DTOs
    // -------------------------------------------------------------------------

    private static EnterpriseSecurityAuditOptions CreateOptions(ISecurityAuthAdapter adapter) =>
        new()
        {
            AuthAdapter = adapter,
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = OwnerUserId,
            UserBId = AttackerUserId,
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false,
            EnableBusinessLogicScenarioPacks = false,
            EnableExtendedIastSinkProbes = false
        };

    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions options)
    {
        SecurityProbeCaptureContext captureContext = new();
        return new StatefulCrudAttackRunner(
            new PersonaTokenMinter(Microsoft.Extensions.Options.Options.Create(options)),
            captureContext,
            new DbCommandTaintInterceptor(captureContext),
            new SsrfHttpSpyStore(captureContext),
            new SensitiveLeakLogSpy(),
            new InMemoryMessageRouterSpy(captureContext),
            new InMemoryBackgroundJobSpy(captureContext),
            new CausalChainLayerOracle(),
            Microsoft.Extensions.Options.Options.Create(options));
    }

    private static string? GetHeader(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out IEnumerable<string>? values)
            ? values.FirstOrDefault()
            : null;

    private static void RecordMeshCall(SecurityMeshHost meshHost, MeshHttpCallRecord record)
    {
        FieldInfo? field = typeof(SecurityMeshHost).GetField("_recordedCalls", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        List<MeshHttpCallRecord>? list = field.GetValue(meshHost) as List<MeshHttpCallRecord>;
        Assert.NotNull(list);
        list.Add(record);
    }

    private sealed class RoleUpsertSampleDto
    {
        public Guid RoleId { get; set; }
        public string RoleName { get; set; } = string.Empty;
        public List<Guid> FeatureIds { get; set; } = [];
    }

    private sealed class FeatureCreateSampleDto
    {
        public Guid ModuleId { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class LockUserSampleDto
    {
        public string UserId { get; set; } = string.Empty;
        public bool IsLocked { get; set; }
    }

    private sealed class Wave28AuthAdapter(
        string tenantA,
        string tenantB,
        string ownerUserId,
        string attackerUserId,
        string lowPrivUserId,
        string intraUserId) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave28TestAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.IntraTenantNonOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => Task.FromResult(SecurityAuthEnvelope.Anonymous()),
                SecurityPersonaDescriptor.AuthorizedOwner => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = ownerUserId,
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer owner-token",
                        ["X-Tenant-Code"] = tenantA
                    }
                }),
                SecurityPersonaDescriptor.CrossTenantAttacker => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = attackerUserId,
                    ClaimTenantId = tenantB,
                    TenantHeaderValue = tenantB,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer attacker-token",
                        ["X-Tenant-Code"] = tenantB
                    }
                }),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = lowPrivUserId,
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer lowpriv-token",
                        ["X-Tenant-Code"] = tenantA
                    }
                }),
                SecurityPersonaDescriptor.IntraTenantNonOwner => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = intraUserId,
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = "Bearer intra-token",
                        ["X-Tenant-Code"] = tenantA
                    }
                }),
                _ => Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported in Wave28 test adapter."))
            };
        }
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
