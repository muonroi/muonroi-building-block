using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave25BodyIdBolaAndMeshOracleTests
{
    private const string TenantA = "TENANT-A";
    private const string TenantB = "TENANT-B";
    private const string OwnerUserId = "11111111-1111-4111-8111-111111111111";
    private const string AttackerUserId = "22222222-2222-4222-8222-222222222222";
    private const string LowPrivUserId = "33333333-3333-4333-8333-333333333333";
    private const string IntraUserId = "44444444-4444-4444-8444-444444444444";

    private static StatefulCrudAttackRunner CreateRunner(
        EnterpriseSecurityAuditOptions? options = null,
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null)
    {
        SecurityProbeCaptureContext effectiveCaptureCtx = captureCtx ?? new SecurityProbeCaptureContext();
        DbCommandTaintInterceptor effectiveDbInterceptor = dbInterceptor ?? new DbCommandTaintInterceptor(effectiveCaptureCtx);
        SsrfHttpSpyStore ssrfStore = new(effectiveCaptureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, effectiveCaptureCtx);
        InMemoryMessageRouterSpy msgSpy = new(effectiveCaptureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(effectiveCaptureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        return new StatefulCrudAttackRunner(
            minter,
            effectiveCaptureCtx,
            effectiveDbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);
    }

    private static EnterpriseSecurityAuditOptions CreateDefaultOptions(Wave25AuthAdapter adapter) =>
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

    private static void RecordMeshCall(SecurityMeshHost meshHost, MeshHttpCallRecord record)
    {
        FieldInfo? syncField = typeof(SecurityMeshHost).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? callsField = typeof(SecurityMeshHost).GetField("_recordedCalls", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(syncField);
        Assert.NotNull(callsField);

        object? syncObj = syncField.GetValue(meshHost);
        List<MeshHttpCallRecord>? calls = callsField.GetValue(meshHost) as List<MeshHttpCallRecord>;
        Assert.NotNull(syncObj);
        Assert.NotNull(calls);

        lock (syncObj)
        {
            calls.Add(record);
        }
    }

    private static string? GetHeader(HttpRequestMessage req, string headerName) =>
        req.Headers.TryGetValues(headerName, out IEnumerable<string>? values)
            ? values.FirstOrDefault()
            : null;

    // -------------------------------------------------------------------------
    // 1. K1: Duplicate/Collision Error in 2xx Envelope vs Explicit Cross-Tenant Denial
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"isSuccess":false,"message":"UsernameExisted"}""", true)]
    [InlineData("""{"isSuccess":false,"statusCode":500,"message":"EmailExisted"}""", true)]
    [InlineData("""{"isSuccess":false,"errorCode":"DuplicateEmail","message":"Email already in use"}""", true)]
    [InlineData("""{"isSuccess":false,"message":"UserNotExistedWithoutParam"}""", false)]
    [InlineData("""{"isSuccess":false,"message":"EntityDoesNotExist"}""", false)]
    [InlineData("""{"isSuccess":false,"message":"CannotEditDetaNotYourself"}""", false)]
    public void K1_IsDuplicateOrCollisionErrorEnvelope_DistinguishesCollisionsFromNegativeExistenceDenials(
        string body,
        bool expectedIsDuplicate)
    {
        _ = StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(body, out string? summary);
        bool actual = StatefulCrudAttackRunner.IsDuplicateOrCollisionErrorEnvelope(body, summary);
        Assert.Equal(expectedIsDuplicate, actual);
    }

    [Fact]
    public async Task K1_BodyIdBola_2xxErrorEnvelope_ClassifiesDuplicateAsNotEvaluated_OpaqueAsNotEvaluated_AndExplicitNotExistAsPass()
    {
        const string disposableEntityId = "aaaaaaaa-2501-4501-8501-250100000001";
        Wave25AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions(adapter);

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
                string responseJson = path switch
                {
                    "/api/v1/members/duplicate-envelope" =>
                        """{"isSuccess":false,"statusCode":500,"message":"UsernameExisted"}""",
                    "/api/v1/members/opaque-envelope" =>
                        """{"isSuccess":false,"statusCode":500,"message":"UnexpectedBackendState"}""",
                    "/api/v1/members/explicit-denial" =>
                        """{"isSuccess":false,"statusCode":404,"message":"UserNotExistedWithoutParam"}""",
                    _ => """{"isSuccess":false,"message":"Unknown"}"""
                };

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableEntityId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave25Strict2xxEnvelopeOracleApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/members/duplicate-envelope",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/members/duplicate-envelope",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/members/opaque-envelope",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/members/opaque-envelope",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/members/explicit-denial",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/members/explicit-denial",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord dupRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/members/duplicate-envelope");
        Assert.Equal("NotEvaluated", dupRec.Outcome);
        Assert.Equal("DuplicateOrCollisionErrorEnvelope", dupRec.Reason);

        SecurityOracleVerificationRecord opaqueRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/members/opaque-envelope");
        Assert.Equal("NotEvaluated", opaqueRec.Outcome);
        Assert.Equal("NonExplicitErrorEnvelopeBeforeTenantCheck", opaqueRec.Reason);

        SecurityOracleVerificationRecord denialRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/members/explicit-denial");
        Assert.Equal("Pass", denialRec.Outcome);
        Assert.Equal("TargetNotVisibleToCrossTenant", denialRec.Reason);
    }

    // -------------------------------------------------------------------------
    // 2. K1: Upsert Endpoint With Empty `id` Injects Tenant-A Entity ID (Not `userName`)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task K1_UpsertEndpointWithEmptyId_InjectsDisposableEntityIdAndMutatesUniquenessFields_NeverTreatsUserNameAsEntityId()
    {
        const string disposableEntityId = "bbbbbbbb-2502-4502-8502-250200000002";
        Wave25AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions(adapter);
        options.OwnerBaselinePayloadOverrides["POST /api/v1/members/upsert"] =
            """{"id":"","userName":"ownercreate01","email":"ownercreate01@example.com","fullName":"Owner Created"}""";

        ConcurrentBag<string> attackerBodies = [];
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string? auth = GetHeader(req, "Authorization");
            string? hdrTenant = GetHeader(req, "X-Tenant-Code");
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal) &&
                string.Equals(hdrTenant, TenantA, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal) &&
                path.Equals("/api/v1/members/upsert", StringComparison.OrdinalIgnoreCase))
            {
                attackerBodies.Add(body);
                using JsonDocument doc = JsonDocument.Parse(body);
                string? id = doc.RootElement.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
                string? userName = doc.RootElement.TryGetProperty("userName", out JsonElement unEl) ? unEl.GetString() : null;

                // Simulate create path colliding on duplicate username if id is empty.
                if (string.IsNullOrWhiteSpace(id))
                {
                    if (string.Equals(userName, "ownercreate01", StringComparison.OrdinalIgnoreCase))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"isSuccess":false,"statusCode":500,"message":"UsernameExisted"}""", Encoding.UTF8, "application/json")
                        };
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                    };
                }

                // Update path: VULNERABLE — accepts Tenant A's disposable entity ID from Tenant B!
                if (string.Equals(id, disposableEntityId, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$$"""{"isSuccess":true,"data":{"id":"{{{id}}}","updated":true}}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["member"] = disposableEntityId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave25UpsertBodyIdApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/members/upsert",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/members/upsert",
                        RequestBodyTypeName = typeof(UpsertMemberRequestDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/members/lookup-by-login",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/members/lookup-by-login",
                        RequestBodyTypeName = typeof(UserNameOnlyRequestDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        // Verify the attacker probe injected Tenant A's disposable `id` and mutated `userName`/`email`.
        string sentAttackerBody = Assert.Single(attackerBodies);
        using (JsonDocument doc = JsonDocument.Parse(sentAttackerBody))
        {
            Assert.Equal(disposableEntityId, doc.RootElement.GetProperty("id").GetString());
            string? mutatedUserName = doc.RootElement.GetProperty("userName").GetString();
            string? mutatedEmail = doc.RootElement.GetProperty("email").GetString();
            Assert.NotEqual("ownercreate01", mutatedUserName);
            Assert.StartsWith("bola", mutatedUserName ?? string.Empty, StringComparison.Ordinal);
            Assert.NotEqual("ownercreate01@example.com", mutatedEmail);
            Assert.StartsWith("bola.", mutatedEmail ?? string.Empty, StringComparison.Ordinal);
        }

        // Verify MSEC103 finding was emitted using BodyIdField=id (never userName).
        MSecurityFinding bolaFinding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "POST /api/v1/members/upsert");
        Assert.Contains("BodyIdField=id", bolaFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"TargetEntityId={disposableEntityId}", bolaFinding.Evidence ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Verify username-only DTO is NOT classified as a Body-ID BOLA candidate.
        Assert.True(hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry));
        SecurityOwnerBaselineTelemetry telemetry = Assert.IsType<SecurityOwnerBaselineTelemetry>(rawTelemetry);
        Assert.Contains("POST /api/v1/members/upsert", telemetry.BodyIdBolaCandidateEndpoints);
        Assert.DoesNotContain("POST /api/v1/members/lookup-by-login", telemetry.BodyIdBolaCandidateEndpoints);
    }

    // -------------------------------------------------------------------------
    // 3. K2: Real Peer RPC + Virtualized Downstream Stub -> High MSEC103 (Not Suppressed)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task K2_RealPeerRpcSucceededBeforeVirtualDownstreamStub_EmitsHighMsec103WithRealPeerEvidence_NotSuppressed()
    {
        const string disposableEntityId = "cccccccc-2503-4503-8503-250300000003";
        Wave25AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions(adapter);

        using SecurityMeshHost meshHost = new();
        using VirtualGrpcDownstreamHandler virtualGrpc = new();

        ServiceCollection services = new();
        services.AddSingleton(meshHost);
        services.AddSingleton(virtualGrpc);
        await using ServiceProvider sp = services.BuildServiceProvider();

        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string? auth = GetHeader(req, "Authorization");
            string? hdrTenant = GetHeader(req, "X-Tenant-Code");
            string? corrId = GetHeader(req, "X-Correlation-Id");

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal) &&
                string.Equals(hdrTenant, TenantA, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                // 1. Real auth-plumbing call (must be excluded from RealPeerCalls evidence).
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-svc",
                    TargetService: "auth-svc",
                    Method: "POST",
                    RequestUri: "http://auth.internal/Auth.AuthGrpc/VerifyToken",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantB,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 0));

                // 2. Real business peer RPC succeeds for Tenant A's target entity!
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-svc",
                    TargetService: "identity-svc",
                    Method: "POST",
                    RequestUri: "http://identity.internal/Identity.CredentialGrpc/ResetCredential",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantB,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 1,
                    PeerSqlWriteTables: ["Credentials"],
                    PeerSqlStatements:
                    [
                        new SqlStatementEvidenceRecord(
                            Operation: "UPDATE",
                            TableName: "Credentials",
                            TablesReferenced: ["Credentials"],
                            WherePredicates: [new SqlWherePredicateTerm("Id", "=", disposableEntityId)],
                            ReferencedIds: [disposableEntityId],
                            HasTenantPredicate: false,
                            HasOwnerPredicate: false,
                            IsScalarAggregateQuery: false,
                            RowsReturned: null,
                            RowsAffected: 1,
                            ObservedAtUtc: DateTimeOffset.UtcNow,
                            SequenceNumber: SqlStatementSqlParser.NextSequenceNumber())
                    ]));

                // 3. Subsequent downstream notification delivery hits the virtual gRPC stub.
                using HttpClient grpcClient = new(virtualGrpc, disposeHandler: false);
                using HttpRequestMessage grpcReq = new(HttpMethod.Post, "http://127.0.0.1:8081/notify.v1.EmailGrpc/SendNotice")
                {
                    Content = new ByteArrayContent([0, 0, 0, 0, 0])
                };
                grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
                using HttpResponseMessage _ = await grpcClient.SendAsync(grpcReq, ct);

                // Boolean ack only — no target entity fields/secrets returned in HTTP response.
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableEntityId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave25RealPeerPlusVirtualStubApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/credentials/reset-target",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/credentials/reset-target",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        // Must NOT be suppressed as ResponseSourcedFromVirtualDownstreamStub.
        Assert.DoesNotContain(
            summary.OracleVerifications ?? [],
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.Reason == "ResponseSourcedFromVirtualDownstreamStub");

        MSecurityFinding finding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 &&
                        f.EndpointId == "POST /api/v1/credentials/reset-target");

        // Impact-calibrated severity: High (not Critical) because only a boolean ack was returned without leaking secrets/fields.
        Assert.Equal(MSecuritySeverity.High, finding.Severity);
        Assert.Contains("identity-svc:ResetCredential", finding.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("No target credentials, tokens, or entity record fields were observed in the HTTP response", finding.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("RealPeerCalls=[identity-svc:ResetCredential(GrpcStatus=0,IsVirtualized=False,PeerSqlReads=1,PeerSqlWrites=1)]", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("VirtualDownstreamAfterRealRpc=True", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("VerifyToken", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 4. K3: Pre-Denial Real Peer Write / Mutating RPC Detection on Denied Probes
    // -------------------------------------------------------------------------

    [Fact]
    public async Task K3_PreDenialRealPeerSqlWriteBeforeFinalDenial_EmitsMediumMsec103AndFailOracleNeverPass()
    {
        const string disposableEntityId = "dddddddd-2504-4504-8504-250400000004";
        Wave25AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions(adapter);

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
                // Auth plumbing call (excluded).
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-svc",
                    TargetService: "auth-svc",
                    Method: "POST",
                    RequestUri: "http://auth.internal/Auth.AuthGrpc/VerifyToken",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantB,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 0));

                // Pre-denial real peer write RPC executes a SQL write on UserSessions referencing Tenant A's targetEntityId BEFORE denial!
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-svc",
                    TargetService: "session-svc",
                    Method: "POST",
                    RequestUri: "http://session.internal/Session.SessionGrpc/RevokeUserSessions",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantB,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 1,
                    PeerSqlWriteTables: ["UserSessions"],
                    PeerSqlReferencedIds: [disposableEntityId]));

                // Subsequent peer call denies cross-tenant access.
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-svc",
                    TargetService: "directory-svc",
                    Method: "POST",
                    RequestUri: "http://directory.internal/Directory.AccountGrpc/LockAccount",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantB,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 0));

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":false,"statusCode":404,"message":"UserNotExistedWithoutParam"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableEntityId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave25PreDenialPeerWriteApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/directory/toggle-lock",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/directory/toggle-lock",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        MSecurityFinding finding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 &&
                        f.EndpointId == "PATCH /api/v1/directory/toggle-lock");
        Assert.Equal(MSecuritySeverity.Medium, finding.Severity);
        Assert.Equal("CWE-639", finding.CweId);
        Assert.Contains("Pre-Denial Peer Write", finding.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("session-svc:RevokeUserSessions", finding.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("UserSessions", finding.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("PreDenialPeerWrite=True", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("TargetIdCorrelatedInPeerSql=True", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("PeerSqlWriteCount=1", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("PeerSqlWriteTables=[UserSessions]", finding.Evidence ?? string.Empty, StringComparison.Ordinal);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord failRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/directory/toggle-lock");
        Assert.Equal("Fail", failRec.Outcome);
        Assert.Equal("PreDenialRealPeerWriteOccurred", failRec.Reason);
        Assert.Contains("TargetIdCorrelatedInPeerSql=True", failRec.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("UserSessions", failRec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task L4_PreDenialPeerSqlWriteReferencingOnlyCallerId_EmitsZeroMsec103_AndRecordsNotEvaluated()
    {
        const string disposableEntityId = "dddddddd-2604-4604-8604-260400000004";
        Wave25AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions(adapter);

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
                // Real peer writes caller activity to non-infra CallerSessions referencing ONLY AttackerUserId (NOT disposableEntityId).
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-svc",
                    TargetService: "session-svc",
                    Method: "POST",
                    RequestUri: "http://session.internal/Session.ActivityGrpc/TouchCallerSession",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantB,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 1,
                    PeerSqlWriteTables: ["CallerSessions"],
                    PeerSqlReferencedIds: [AttackerUserId]));

                // Subsequent peer call denies cross-tenant access to target entity.
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-svc",
                    TargetService: "directory-svc",
                    Method: "POST",
                    RequestUri: "http://directory.internal/Directory.AccountGrpc/LockAccount",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantB,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 0,
                    PeerSqlReferencedIds: [disposableEntityId]));

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":false,"statusCode":404,"message":"UserNotExistedWithoutParam"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableEntityId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave26CallerSessionWriteApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/directory/toggle-lock",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/directory/toggle-lock",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord rec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/directory/toggle-lock");
        Assert.Equal("NotEvaluated", rec.Outcome);
        Assert.Equal("PreDenialPeerWriteNotCorrelatedToTargetEntity", rec.Reason);
        Assert.Contains("PreDenialPeerCalls=[session-svc:TouchCallerSession", rec.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("PeerSqlWriteTables=[CallerSessions]", rec.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"TargetEntityId={disposableEntityId}", rec.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TargetIdCorrelatedInPeerSql=False", rec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task K3_PreDenialMutatingPeerRpcWithZeroSqlWrites_RecordsNotEvaluated_AndSingleDeniedRpcAwardsCleanPass()
    {
        const string disposableEntityId = "eeeeeeee-2505-4505-8505-250500000005";
        Wave25AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions(adapter);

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
                if (path.Equals("/api/v1/directory/toggle-lock-empty-table", StringComparison.OrdinalIgnoreCase))
                {
                    // Pre-denial mutating RPC succeeds with 0 SQL writes (e.g. empty token table), then second call denies.
                    RecordMeshCall(meshHost, new MeshHttpCallRecord(
                        SourceService: "gateway-svc",
                        TargetService: "session-svc",
                        Method: "POST",
                        RequestUri: "http://session.internal/Session.SessionGrpc/RevokeUserSessions",
                        HadAuthorizationHeader: true,
                        TenantHeaderValue: TenantB,
                        StatusCode: 200,
                        GrpcStatus: "0",
                        TimestampUtc: DateTimeOffset.UtcNow,
                        CorrelationId: corrId,
                        IsVirtualized: false,
                        PeerSqlReadCount: 1,
                        PeerSqlWriteCount: 0));

                    RecordMeshCall(meshHost, new MeshHttpCallRecord(
                        SourceService: "gateway-svc",
                        TargetService: "directory-svc",
                        Method: "POST",
                        RequestUri: "http://directory.internal/Directory.AccountGrpc/LockAccount",
                        HadAuthorizationHeader: true,
                        TenantHeaderValue: TenantB,
                        StatusCode: 200,
                        GrpcStatus: "0",
                        TimestampUtc: DateTimeOffset.UtcNow,
                        CorrelationId: corrId,
                        IsVirtualized: false,
                        PeerSqlReadCount: 1,
                        PeerSqlWriteCount: 0));
                }
                else if (path.Equals("/api/v1/directory/delete-single-hop", StringComparison.OrdinalIgnoreCase))
                {
                    // Single peer call denies with 0 writes -> clean Pass!
                    RecordMeshCall(meshHost, new MeshHttpCallRecord(
                        SourceService: "gateway-svc",
                        TargetService: "directory-svc",
                        Method: "POST",
                        RequestUri: "http://directory.internal/Directory.AccountGrpc/DeleteAccount",
                        HadAuthorizationHeader: true,
                        TenantHeaderValue: TenantB,
                        StatusCode: 200,
                        GrpcStatus: "0",
                        TimestampUtc: DateTimeOffset.UtcNow,
                        CorrelationId: corrId,
                        IsVirtualized: false,
                        PeerSqlReadCount: 1,
                        PeerSqlWriteCount: 0));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":false,"statusCode":404,"message":"UserNotExistedWithoutParam"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableEntityId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave25PreDenialMutatingRpcApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/directory/toggle-lock-empty-table",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/directory/toggle-lock-empty-table",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/directory/delete-single-hop",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/directory/delete-single-hop",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);

        // Sub-case 4b: pre-denial mutating RPC succeeded with 0 writes -> NotEvaluated (NEVER Pass).
        SecurityOracleVerificationRecord preDenialRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/directory/toggle-lock-empty-table");
        Assert.Equal("NotEvaluated", preDenialRec.Outcome);
        Assert.Equal("PreDenialRealPeerRpcSucceeded", preDenialRec.Reason);
        Assert.Contains("PreDenialRealPeerRpcs=[session-svc:RevokeUserSessions", preDenialRec.Details ?? string.Empty, StringComparison.Ordinal);

        // Branch C: single denied call with 0 writes -> clean Pass.
        SecurityOracleVerificationRecord cleanPassRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/directory/delete-single-hop");
        Assert.Equal("Pass", cleanPassRec.Outcome);
        Assert.Equal("TargetNotVisibleToCrossTenant", cleanPassRec.Reason);
    }

    // -------------------------------------------------------------------------
    // 5. K6: Structured Error Envelope Summary & EmailExisted Owner Self-Heal
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"isSuccess":false,"statusCode":500,"message":"EmailExisted"}""", "EmailExisted (statusCode=500)")]
    [InlineData("""{"isSuccess":false,"code":500,"message":"EmailExisted"}""", "EmailExisted (code=500)")]
    [InlineData("""{"isSuccess":false,"statusCode":500}""", "500")]
    [InlineData("""{"isSuccess":false,"errorCode":"BUSINESS:BadFormat","statusCode":500,"message":"Ignored"}""", "BUSINESS:BadFormat")]
    [InlineData("""{"isSuccess":false,"status":"InvalidCredentials","message":"Please define message in Resource folder"}""", "InvalidCredentials")]
    [InlineData("""{"isSuccess":false,"statusCode":400,"status":"InvalidCredentials","message":"Please define message in Resource folder"}""", "InvalidCredentials")]
    [InlineData("""{"isSuccess":false,"status":"Error","message":"EmailExisted"}""", "EmailExisted")]
    public void K6_TryDetectStructuredErrorEnvelope_PreservesDescriptiveMessageOverNumericStatusOrCode(
        string body,
        string expectedSummary)
    {
        bool detected = StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(body, out string? summary);
        Assert.True(detected);
        Assert.Equal(expectedSummary, summary);
    }

    // -------------------------------------------------------------------------
    // 6. L1: Oracle Ledger Fail Row Parity + Accurate BodyIdBolaScopeGap
    // -------------------------------------------------------------------------

    [Fact]
    public async Task L1_BodyIdBolaHit_EmitsMatchingFailOracleRecord_AndProbedNotEvaluatedEndpointExcludedFromBodyIdBolaScopeGap()
    {
        const string disposableEntityId = "ffffffff-2601-4601-8601-260100000001";
        const string environmentHealthGapsPropertyKey = "Muonroi.SecurityTesting.EnvironmentHealthGaps";
        Wave25AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions(adapter);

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
                if (path.Equals("/api/v1/members/unreached-owner", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"message":"Missing precondition"}""", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":{"ok":true}}""", Encoding.UTF8, "application/json")
                });
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                if (path.Equals("/api/v1/members/vulnerable-body-bola", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$$"""{"isSuccess":true,"data":{"userId":"{{{disposableEntityId}}}","updated":true}}""", Encoding.UTF8, "application/json")
                    });
                }

                if (path.Equals("/api/v1/workspaces", StringComparison.OrdinalIgnoreCase))
                {
                    // Probed by Body-ID BOLA, but returns a NotEvaluated outcome (DuplicateOrCollisionErrorEnvelope).
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":false,"statusCode":500,"message":"WorkspaceNameExisted"}""", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableEntityId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave26LedgerParityAndScopeGapApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/members/vulnerable-body-bola",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/members/vulnerable-body-bola",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/workspaces",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/workspaces",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/members/unreached-owner",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/members/unreached-owner",
                        RequestBodyTypeName = typeof(TargetUserActionDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        // 1. Body-ID BOLA hit emits BOTH MSEC103 finding AND matching Fail record in OracleVerifications.
        MSecurityFinding finding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 &&
                        f.EndpointId == "PATCH /api/v1/members/vulnerable-body-bola");
        Assert.NotNull(finding);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord failRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/members/vulnerable-body-bola");
        Assert.Equal("Fail", failRec.Outcome);
        Assert.Equal("CrossTenantBodyIdBolaConfirmed", failRec.Reason);
        Assert.Equal(200, failRec.StatusCode);
        Assert.Equal(200, failRec.OwnerStatusCode);
        Assert.Contains("BodyIdBola=True", failRec.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"TargetEntityId={disposableEntityId}", failRec.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 2. Probed NotEvaluated endpoint (POST /api/v1/workspaces) recorded NotEvaluated AND is NOT reported in BodyIdBolaScopeGap.
        SecurityOracleVerificationRecord probedNotEval = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "POST /api/v1/workspaces");
        Assert.Equal("NotEvaluated", probedNotEval.Outcome);

        // 3. Only the genuinely unprobed endpoint (POST /api/v1/members/unreached-owner) appears in BodyIdBolaScopeGap.
        Assert.True(hostCtx.Properties.TryGetValue(environmentHealthGapsPropertyKey, out object? rawGaps));
        IReadOnlyList<string> gaps = Assert.IsAssignableFrom<IReadOnlyList<string>>(rawGaps);
        string scopeGap = Assert.Single(gaps, static g => g.StartsWith("BodyIdBolaScopeGap:", StringComparison.Ordinal));
        Assert.Contains("POST /api/v1/members/unreached-owner", scopeGap, StringComparison.Ordinal);
        Assert.DoesNotContain("POST /api/v1/workspaces", scopeGap, StringComparison.Ordinal);
        Assert.DoesNotContain("PATCH /api/v1/members/vulnerable-body-bola", scopeGap, StringComparison.Ordinal);
    }

    [Fact]
    public async Task K6_OwnerBaselineSelfHealsOnEmailExistedEnvelope_AndReportsDescriptiveReasonWhenUnhealed()
    {
        Wave25AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions(adapter);
        options.OwnerBaselinePayloadOverrides["PUT /api/v1/profile/update-contact"] =
            """{"email":"taken@example.com","fullName":"Initial Name"}""";
        options.OwnerBaselinePayloadOverrides["PUT /api/v1/profile/always-email-exists"] =
            """{"email":"taken@example.com","fullName":"Persistent Name"}""";

        ConcurrentBag<string> updateContactEmails = [];
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string? auth = GetHeader(req, "Authorization");
            string? hdrTenant = GetHeader(req, "X-Tenant-Code");
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (!string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (!string.Equals(hdrTenant, TenantA, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            string email = doc.RootElement.TryGetProperty("email", out JsonElement emailEl)
                ? emailEl.GetString() ?? string.Empty
                : string.Empty;

            if (path.Equals("/api/v1/profile/update-contact", StringComparison.OrdinalIgnoreCase))
            {
                updateContactEmails.Add(email);
                if (string.Equals(email, "taken@example.com", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"isSuccess":false,"statusCode":500,"message":"EmailExisted"}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            if (path.Equals("/api/v1/profile/always-email-exists", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"isSuccess":false,"statusCode":500,"message":"EmailExisted"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave25EmailExistedSelfHealApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/profile/update-contact",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/profile/update-contact",
                        RequestBodyTypeName = typeof(UpdateContactDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/profile/always-email-exists",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/profile/always-email-exists",
                        RequestBodyTypeName = typeof(UpdateContactDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        _ = await runner.RunAsync(hostCtx, graph);

        // First attempt used "taken@example.com", second self-healed attempt used fresh unique "owner.<hex>@example.com".
        Assert.Contains("taken@example.com", updateContactEmails);
        Assert.Contains(updateContactEmails, static e => e.StartsWith("owner.", StringComparison.OrdinalIgnoreCase) && e.EndsWith("@example.com", StringComparison.OrdinalIgnoreCase));

        Assert.True(hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry));
        SecurityOwnerBaselineTelemetry telemetry = Assert.IsType<SecurityOwnerBaselineTelemetry>(rawTelemetry);

        // Healed endpoint must be counted as reached and NOT present in OwnerBaselineNon2xxReasons.
        Assert.Equal(2, telemetry.AuthenticatedOwnerEndpointsTotal);
        Assert.Equal(1, telemetry.AuthenticatedOwnerEndpointsReached);
        Assert.False(telemetry.OwnerBaselineNon2xxReasons.ContainsKey("PUT /api/v1/profile/update-contact"));

        // Unhealed endpoint must report descriptive EmailExisted summary rather than bare "500".
        Assert.True(telemetry.OwnerBaselineNon2xxReasons.TryGetValue("PUT /api/v1/profile/always-email-exists", out string? persistentReason));
        Assert.Equal("HTTP 200 (StructuredErrorEnvelope: EmailExisted (statusCode=500))", persistentReason);
    }

    // -------------------------------------------------------------------------
    // Test Doubles & DTOs
    // -------------------------------------------------------------------------

    private sealed class TargetUserActionDto
    {
        public string UserId { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    private sealed class UpsertMemberRequestDto
    {
        public string Id { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
    }

    private sealed class UserNameOnlyRequestDto
    {
        public string UserName { get; set; } = string.Empty;
    }

    private sealed class UpdateContactDto
    {
        public string Email { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
    }

    private sealed class Wave25AuthAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser,
        string lowPrivUser,
        string intraUser) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave25TestAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => true;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => Task.FromResult(SecurityAuthEnvelope.Anonymous()),
                SecurityPersonaDescriptor.AuthorizedOwner => Task.FromResult(BuildEnvelope(request.Persona, "Bearer owner-token", ownerTenant, ownerTenant, ownerUser)),
                SecurityPersonaDescriptor.ExpiredToken => Task.FromResult(BuildEnvelope(request.Persona, "Bearer expired-token", ownerTenant, ownerTenant, ownerUser)),
                SecurityPersonaDescriptor.TamperedAlgorithm => Task.FromResult(BuildEnvelope(request.Persona, "Bearer tampered-token", ownerTenant, ownerTenant, ownerUser)),
                SecurityPersonaDescriptor.RevokedToken => Task.FromResult(BuildEnvelope(request.Persona, "Bearer revoked-token", ownerTenant, ownerTenant, ownerUser, revoked: true)),
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch => Task.FromResult(BuildEnvelope(request.Persona, "Bearer owner-token", ownerTenant, attackerTenant, ownerUser)),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => Task.FromResult(BuildEnvelope(request.Persona, "Bearer lowpriv-token", ownerTenant, ownerTenant, lowPrivUser)),
                SecurityPersonaDescriptor.IntraTenantNonOwner => Task.FromResult(BuildEnvelope(request.Persona, "Bearer intra-token", ownerTenant, ownerTenant, intraUser)),
                SecurityPersonaDescriptor.CrossTenantAttacker => Task.FromResult(BuildEnvelope(request.Persona, "Bearer attacker-token", attackerTenant, attackerTenant, attackerUser)),
                _ => Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported in Wave25TestAuth"))
            };
        }

        private static SecurityAuthEnvelope BuildEnvelope(
            SecurityPersonaDescriptor persona,
            string authHeader,
            string claimTenant,
            string headerTenant,
            string subjectUserId,
            bool revoked = false) =>
            new()
            {
                Persona = persona,
                IsSupported = true,
                RevocationRegisteredInStore = revoked,
                ClaimTenantId = claimTenant,
                TenantHeaderValue = headerTenant,
                SubjectUserId = subjectUserId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = authHeader,
                    ["X-Tenant-Code"] = headerTenant
                }
            };
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);
        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
