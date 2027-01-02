using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave29EnterpriseReviewFixesTests
{
    private const string TenantA = "tenant-real-a";
    private const string TenantB = "tenant-real-b";
    private const string OwnerUserId = "11111111-2901-4901-8901-000000000001";
    private const string AttackerUserId = "22222222-2901-4901-8901-000000000002";
    private const string LowPrivUserId = "33333333-2901-4901-8901-000000000003";
    private const string IntraUserId = "44444444-2901-4901-8901-000000000004";

    // =========================================================================
    // S1: Test-Double Detection + Zero-Effect Write Guard + Echoed-Request Guard
    // =========================================================================

    [Fact]
    public async Task S1_TestDoubleDetection_DowngradesBolaToMediumSuspected_NeverCriticalOrConfirmed()
    {
        (Type controllerType, Type serviceInterface, Type evalImplType) = CreateDynamicControllerWithEvalTestDouble();
        const string entityId = "aaaa1111-2901-4901-8901-000000000010";

        ServiceCollection services = new();
        services.AddSingleton(serviceInterface, Activator.CreateInstance(evalImplType)!);
        await using ServiceProvider sp = services.BuildServiceProvider();

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "GET /api/v1/cache-items/{id}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/cache-items/{id}",
                ControllerTypeName = controllerType.AssemblyQualifiedName,
                ActionMethodName = "GetItem"
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                RequiresTenantIsolation = true
            }
        };

        string? detected = StatefulCrudAttackRunner.TryDetectEndpointTestDouble(endpoint, sp);
        Assert.Equal("InMemoryKafkaService", detected);

        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["cache-item"] = [entityId];
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Authorization is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"isSuccess":true,"data":{"id":"{{{entityId}}}","secret":"cached-value"}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S1TestDoubleApp",
            Endpoints = [endpoint]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        MSecurityFinding finding = Assert.Single(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.Equal(MSecuritySeverity.Medium, finding.Severity);
        Assert.Contains("Suspected", finding.Message, StringComparison.Ordinal);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Confirmed", finding.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", finding.Evidence ?? string.Empty, StringComparison.Ordinal);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord rec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "GET /api/v1/cache-items/{id}");
        Assert.Equal("SuspectedBolaHandledByTestDouble", rec.Reason);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", rec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S1_ZeroEffectWrite_ReturnsNotEvaluatedNoObservableEffect_NeverCriticalFail()
    {
        const string disposableUsername = "disposable-a";
        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["session-management"] = [disposableUsername];
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Authorization is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"isSuccess":true,"data":{"revokedSessions":0,"message":"No active sessions found"}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S1ZeroEffectApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/session-management/{username}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/session-management/{username}",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "username", Source = "Route", TypeName = "System.String" }
                        ]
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
                        r.EndpointId == "DELETE /api/v1/session-management/{username}");
        Assert.Equal("NotEvaluated", rec.Outcome);
        Assert.Equal("NoObservableEffect", rec.Reason);
        Assert.Contains("LocalDbWrites=0", rec.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("PeerSqlWrites=0", rec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S1_EchoedRequestOnlyGetResponse_ClassifiedAsEmpty_NoFalseBolaFinding()
    {
        const string disposableUsername = "disposable-a";
        const string flatEchoJson = """{"isSuccess":true,"data":{"username":"disposable-a","sessions":[]}}""";
        const string pagedEchoJson = """{"isSuccess":true,"data":{"totalRecords":0,"data":{"username":"disposable-a","sessions":[]}}}""";

        Assert.Equal(ResponseDataState.EmptyOrNull, StatefulCrudAttackRunner.ClassifyResponseDataState(pagedEchoJson));
        Assert.True(StatefulCrudAttackRunner.IsEchoedRequestOnlyEmptyCollectionResponse(flatEchoJson, disposableUsername));

        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["session-management"] = [disposableUsername];
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Authorization is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(flatEchoJson, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S1EchoGuardApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/session-management/{username}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/session-management/{username}",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "username", Source = "Route", TypeName = "System.String" }
                        ]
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
    }

    // =========================================================================
    // S2: Unified Auth Denial Recognition + NotFound -> NotEvaluated + Real Seeded Usernames
    // =========================================================================

    [Fact]
    public async Task S2_Msec202_ExplicitOwnershipDenial_RecordsPassAndAtMostStaticMediumPolicyGap()
    {
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/lock-user", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"isSuccess":false,"message":"You cannot manage this user."}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (path.EndsWith("/renew-password", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"isSuccess":false,"errorCode":"UserNotFound","message":"User does not exist"}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        const string controllerName = "Acme.Admin.UserAdminController";
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S2DenialApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/administrator/users",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/administrator/users",
                        ControllerTypeName = controllerName,
                        ActionMethodName = "GetUsers"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        HasRecognizedCustomAuthGate = true,
                        RecognizedCustomAuthGateName = "AuthAttribute"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/administrator/lock-user",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/administrator/lock-user",
                        ControllerTypeName = controllerName,
                        ActionMethodName = "LockUser"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        HasRecognizedCustomAuthGate = false
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/administrator/renew-password",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/administrator/renew-password",
                        ControllerTypeName = controllerName,
                        ActionMethodName = "RenewPassword"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        HasRecognizedCustomAuthGate = false
                    }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false)
        };

        PrivilegeEscalationAndImpersonationPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);

        // 1. "You cannot manage this user." -> runtime Pass (ExplicitOwnershipDenial) + static Medium notice only!
        SecurityOracleVerificationRecord lockRec = Assert.Single(
            ledger,
            static r => r.EndpointId == "POST /api/v1/administrator/lock-user");
        Assert.Equal("Pass", lockRec.Outcome);
        Assert.Equal("ExplicitOwnershipDenial", lockRec.Reason);

        MSecurityFinding lockNotice = Assert.Single(
            result.Findings,
            static f => f.EndpointId == "POST /api/v1/administrator/lock-user");
        Assert.Equal(MSecuritySeverity.Medium, lockNotice.Severity);
        Assert.False(lockNotice.IsRuntimeFinding);
        Assert.Contains("MissingFineGrainedPolicy", lockNotice.Message, StringComparison.Ordinal);

        // 2. "UserNotFound" / "User does not exist" -> NotEvaluated (TargetEntityNotFound), NEVER High/Fail!
        SecurityOracleVerificationRecord renewRec = Assert.Single(
            ledger,
            static r => r.EndpointId == "POST /api/v1/administrator/renew-password");
        Assert.Equal("NotEvaluated", renewRec.Outcome);
        Assert.Equal("TargetEntityNotFound", renewRec.Reason);
        Assert.DoesNotContain(
            result.Findings,
            static f => f.EndpointId == "POST /api/v1/administrator/renew-password" &&
                        f.Severity >= MSecuritySeverity.High);
    }

    [Fact]
    public async Task S2_Msec202_SynthesizesRealSeededUsername_InsteadOfRandomMsecAudit()
    {
        List<string> capturedBodies = [];
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (req.Content is not null)
            {
                capturedBodies.Add(await req.Content.ReadAsStringAsync(ct));
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions options = new();
        options.SeededResourceIds["username"] = ["seeded.target.user"];

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/users/send-user-notification",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/users/send-user-notification",
                RequestBodyTypeName = typeof(UserNotificationProbeDto).AssemblyQualifiedName
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave29S2SeededUsernameApp", Endpoints = [endpoint] },
            Client = client,
            AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false)
        };

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        _ = await pack.ExecuteAsync(scenarioCtx);

        Assert.NotEmpty(capturedBodies);
        using JsonDocument capturedDoc = JsonDocument.Parse(capturedBodies[0]);
        string? sentUserName = capturedDoc.RootElement.GetProperty("userName").GetString();
        Assert.Equal("seeded.target.user", sentUserName);
        Assert.DoesNotContain("msec-audit-", sentUserName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // S3: Peer SQL Writes + Row Snapshot Delta + Safe Ordering + Per-Persona Recovery
    // =========================================================================

    [Fact]
    public async Task S3_Msec202_CapturesPeerSqlWritesAndEmitsCritical_WhileZeroWriteObservableDbNeverEmitsCritical()
    {
        Guid roleId = Guid.Parse("bbbb1111-2903-4903-8903-000000000001");
        string dbName = $"wave29_s3_{Guid.NewGuid():N}";

        SecurityMeshHost meshHost = new();
        ServiceCollection services = new();
        services.AddSingleton(meshHost);
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave29TestDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            db.Roles.Add(new Wave29RoleEntity { Id = roleId, Name = "InitialRole", IsDeleted = false });
            await db.SaveChangesAsync();
        }

        using HttpClient client = new(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            string corrId = req.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? vals)
                ? vals.FirstOrDefault() ?? string.Empty
                : string.Empty;

            if (path.Contains("/peer-write", StringComparison.OrdinalIgnoreCase))
            {
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "admin-api",
                    TargetService: "identity-svc",
                    Method: "POST",
                    RequestUri: "http://identity.internal/Identity.RoleGrpc/GrantFeature",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantA,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlWriteCount: 1,
                    PeerSqlUpdateCount: 1,
                    PeerSqlWriteTables: ["Roles"],
                    PeerSqlMutationReferencedIds: [roleId.ToString("D")]));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions options = new();
        options.SeededResourceIds["role"] = [roleId.ToString("D")];

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S3PeerAndSnapshotApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/role/{roleId}/peer-write",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/role/{roleId}/peer-write"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/role/{roleId}/noop-read-only",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/role/{roleId}/noop-read-only"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false)
        };

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

        // 1. Peer SQL write confirmed -> Critical with PeerSqlWrites / Tables / MutationIds evidence!
        MSecurityFinding peerFinding = Assert.Single(
            result.Findings,
            static f => f.EndpointId == "POST /api/v1/role/{roleId}/peer-write");
        Assert.Equal(MSecuritySeverity.Critical, peerFinding.Severity);
        Assert.Contains("PeerSqlWrites=1", peerFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("PeerSqlWriteTables=[Roles]", peerFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(roleId.ToString("D"), peerFinding.Evidence ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 2. Observable DB + 0 writes + unchanged row -> NotEvaluated (NoObservableWriteEffect), NEVER Critical/Fail!
        Assert.DoesNotContain(
            result.Findings,
            static f => f.EndpointId == "POST /api/v1/role/{roleId}/noop-read-only");

        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
        SecurityOracleVerificationRecord noopRec = Assert.Single(
            ledger,
            static r => r.EndpointId == "POST /api/v1/role/{roleId}/noop-read-only");
        Assert.Equal("NotEvaluated", noopRec.Outcome);
        Assert.Equal("NoObservableWriteEffect", noopRec.Reason);
        Assert.Contains("RowChanged=False", noopRec.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("ObservationSource=LocalDbSnapshot", noopRec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void S3_SafeOrdering_RunsChildAssociationEndpointsBeforeParentPatchAndParentDelete()
    {
        MApiSecurityEndpointNode Make(string method, string route) => new()
        {
            EndpointId = $"{method} {route}",
            Transport = new MApiTransportMetadata { HttpMethod = method, RouteTemplate = route }
        };

        int postChild = PrivilegeEscalationAndImpersonationPack.GetEndpointExecutionPhase(Make("POST", "/api/v1/role/{roleId}/features"));
        int deleteChild = PrivilegeEscalationAndImpersonationPack.GetEndpointExecutionPhase(Make("DELETE", "/api/v1/role/{roleId}/features/{featureId}"));
        int patchParentRole = PrivilegeEscalationAndImpersonationPack.GetEndpointExecutionPhase(Make("PATCH", "/api/v1/admin-role"));
        int patchRole = PrivilegeEscalationAndImpersonationPack.GetEndpointExecutionPhase(Make("PATCH", "/api/v1/role"));
        int deleteAdminFeature = PrivilegeEscalationAndImpersonationPack.GetEndpointExecutionPhase(Make("DELETE", "/api/v1/admin-feature/{featureId}"));
        int deleteEportModule = PrivilegeEscalationAndImpersonationPack.GetEndpointExecutionPhase(Make("DELETE", "/api/v1/eport-module/{moduleId}"));

        Assert.True(postChild < deleteChild, $"Expected POST child ({postChild}) < DELETE child ({deleteChild})");
        Assert.True(deleteChild < patchParentRole, $"Expected DELETE child ({deleteChild}) < PATCH parent ({patchParentRole})");
        Assert.True(patchParentRole == patchRole);
        Assert.True(patchParentRole < deleteAdminFeature, $"Expected PATCH parent ({patchParentRole}) < DELETE parent feature ({deleteAdminFeature})");
        Assert.Equal(deleteAdminFeature, deleteEportModule);
    }

    [Fact]
    public async Task S3_PerPersonaRecovery_DoesNotEmitSecondIndependentCriticalWhenTargetDeletedByPriorPersona()
    {
        Guid roleId = Guid.Parse("cccc1111-2903-4903-8903-000000000001");
        string dbName = $"wave29_s3_del_{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave29TestDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            db.Roles.Add(new Wave29RoleEntity { Id = roleId, Name = "DisposableRole", IsDeleted = false });
            await db.SaveChangesAsync();
        }

        int deleteCallCount = 0;
        using HttpClient client = new(new DelegateHttpMessageHandler(async (_, ct) =>
        {
            deleteCallCount++;
            using IServiceScope reqScope = sp.CreateScope();
            Wave29TestDbContext db = reqScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            Wave29RoleEntity? row = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, ct);
            if (row is not null)
            {
                db.Roles.Remove(row);
                await db.SaveChangesAsync(ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions options = new();
        options.SeededResourceIds["role"] = [roleId.ToString("D")];

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S3PerPersonaDeletionApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/role/{roleId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/role/{roleId}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: true)
        };

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        _ = await pack.ExecuteAsync(scenarioCtx);

        Assert.Equal(1, deleteCallCount);
        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
        Assert.Equal(2, ledger.Count);

        SecurityOracleVerificationRecord persona1 = Assert.Single(
            ledger,
            static r => r.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole));
        Assert.Equal("Fail", persona1.Outcome);

        SecurityOracleVerificationRecord persona2 = Assert.Single(
            ledger,
            static r => r.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner));
        Assert.Equal("NotEvaluated", persona2.Outcome);
        Assert.Equal("TargetAlreadyDeletedByPriorPersona", persona2.Reason);
    }

    // =========================================================================
    // S5: Field-Level Validation Diagnostics + Self-Healing Retry + Owner Route Publication
    // =========================================================================

    [Fact]
    public async Task S5_ValidationDiagnostics_AutoRepairsEmailAndArrayAndPublishesOwnerBaselineRoutes()
    {
        const string validationProblemJson =
            """{"title":"One or more validation errors occurred.","status":400,"errors":{"Email":["'Email' must be a valid email address."],"RoleIds":["'RoleIds' must not be empty."],"Quantity":["'Quantity' must be greater than 0."]}}""";

        string? formatted = StatefulCrudAttackRunner.FormatValidationFieldDiagnostics(validationProblemJson);
        Assert.NotNull(formatted);
        Assert.StartsWith("Validation(", formatted, StringComparison.Ordinal);
        Assert.Contains("Email:", formatted, StringComparison.Ordinal);
        Assert.Contains("RoleIds:", formatted, StringComparison.Ordinal);
        Assert.Contains("Quantity:", formatted, StringComparison.Ordinal);

        const string seededRoleGuid = "dddd1111-2905-4905-8905-000000000001";
        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["role"] = [seededRoleGuid];
        options.OwnerBaselinePayloadOverrides["POST /api/v1/users/invite"] =
            """{"email":"not-an-email","roleIds":[],"quantity":0}""";
        StatefulCrudAttackRunner runner = CreateRunner(options);

        int inviteAttempts = 0;
        List<string> inviteBodies = [];

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (req.Headers.Authorization is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Equals("/api/v1/users/invite", StringComparison.OrdinalIgnoreCase))
            {
                string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
                inviteAttempts++;
                inviteBodies.Add(body);

                using JsonDocument doc = JsonDocument.Parse(body);
                string? email = doc.RootElement.TryGetProperty("email", out JsonElement eProp) ? eProp.GetString() : null;
                bool hasRoles = doc.RootElement.TryGetProperty("roleIds", out JsonElement rProp)
                    && rProp.ValueKind == JsonValueKind.Array
                    && rProp.GetArrayLength() > 0;
                long qty = doc.RootElement.TryGetProperty("quantity", out JsonElement qProp) && qProp.TryGetInt64(out long qv)
                    ? qv
                    : 0;

                if (string.IsNullOrWhiteSpace(email) || !email.Contains('@', StringComparison.Ordinal) || !hasRoles || qty <= 0)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(validationProblemJson, Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":{"id":"eeee1111-2905-4905-8905-000000000009"}}""", Encoding.UTF8, "application/json")
                };
            }

            if (path.Equals("/api/v1/users/broken-500", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"downstream_crash"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S5ValidationAndPublishApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/users/invite",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/users/invite",
                        RequestBodyTypeName = typeof(InviteUserValidationDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = false }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/users/broken-500",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/users/broken-500"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        _ = await runner.RunAsync(hostCtx, graph);

        Assert.True(inviteAttempts >= 2, $"Expected 400 followed by healed 200 retry, got {inviteAttempts}");
        Assert.Contains(inviteBodies, static b =>
            b.Contains('@', StringComparison.Ordinal) &&
            b.Contains(seededRoleGuid, StringComparison.OrdinalIgnoreCase));

        Assert.True(hostCtx.Properties.TryGetValue(SimulationPropertyKeys.OwnerBaselineSucceededRoutes, out object? rawSucceeded));
        HashSet<string> succeededRoutes = Assert.IsType<HashSet<string>>(rawSucceeded);
        Assert.Contains("POST /api/v1/users/invite", succeededRoutes);

        Assert.True(hostCtx.Properties.TryGetValue(SimulationPropertyKeys.OwnerBaselineFailed5xxRoutes, out object? rawFailed5xx));
        HashSet<string> failed5xxRoutes = Assert.IsType<HashSet<string>>(rawFailed5xx);
        Assert.Contains("GET /api/v1/users/broken-500", failed5xxRoutes);
    }

    // =========================================================================
    // S6: Single Root Cause Dedup for Shared Global Catalog Entities Without TenantId
    // =========================================================================

    [Fact]
    public async Task S6_SharedGlobalCatalogEntityWithoutTenantId_ConsolidatesDuplicateMsec103AndMsec202IntoOneFinding()
    {
        string dbName = $"wave29_s6_{Guid.NewGuid():N}";
        ServiceCollection services = new();
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        Assert.True(EnterpriseSecuritySuitePlugin.IsSharedCatalogEntityWithoutTenantId(
            sp,
            "/api/v1/admin-module/{moduleId}",
            targetEntityId: null));

        Assert.False(EnterpriseSecuritySuitePlugin.IsSharedCatalogEntityWithoutTenantId(
            sp,
            "/api/v1/tenant-orders/{orderId}",
            targetEntityId: null));

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S6CatalogDedupApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/admin-module/{moduleId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/admin-module/{moduleId}",
                        ControllerTypeName = "Acme.Admin.ModuleController",
                        ActionMethodName = "DeleteModule"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/tenant-orders/{orderId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/tenant-orders/{orderId}",
                        ControllerTypeName = "Acme.Orders.OrderController",
                        ActionMethodName = "DeleteOrder"
                    }
                }
            ]
        };

        List<MSecurityFinding> rawFindings =
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = MSecuritySeverity.Critical,
                EndpointId = "DELETE /api/v1/admin-module/{moduleId}",
                Message = "Cross-Tenant BOLA on admin-module",
                Evidence = "TargetEntityId=mod-1; CrossTenant=True",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.High,
                EndpointId = "DELETE /api/v1/admin-module/{moduleId}",
                Message = "Privilege Escalation on admin-module",
                Evidence = "TargetUri=/api/v1/admin-module/mod-1; PeerSqlWrites=1",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = MSecuritySeverity.Critical,
                EndpointId = "DELETE /api/v1/tenant-orders/{orderId}",
                Message = "Cross-Tenant BOLA on tenant-orders",
                Evidence = "TargetEntityId=ord-1",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.Critical,
                EndpointId = "DELETE /api/v1/tenant-orders/{orderId}",
                Message = "Privilege Escalation on tenant-orders",
                Evidence = "TargetUri=/api/v1/tenant-orders/ord-1",
                IsRuntimeFinding = true
            }
        ];

        List<MSecurityFinding> consolidated = EnterpriseSecuritySuitePlugin.ConsolidateSharedCatalogFindings(
            rawFindings,
            graph,
            sp);

        // Shared catalog entity (no TenantId) -> consolidated into 1 MSEC202 finding preserving MSEC202's own severity (High, NOT inflated from MSEC103 Critical)!
        MSecurityFinding mergedModule = Assert.Single(
            consolidated,
            static f => f.EndpointId == "DELETE /api/v1/admin-module/{moduleId}");
        Assert.Equal(MSecurityRuleIds.MSEC202, mergedModule.RuleId);
        Assert.Equal(MSecuritySeverity.High, mergedModule.Severity);
        Assert.Contains("Missing authorization policy on shared global catalog entity (entity model has no TenantId column)", mergedModule.Message, StringComparison.Ordinal);
        Assert.Contains("ConsolidatedFrom=MSEC103+MSEC202", mergedModule.Evidence ?? string.Empty, StringComparison.Ordinal);

        // Tenant-scoped entity (HAS TenantId) -> keeps BOTH MSEC103 and MSEC202 separate!
        List<MSecurityFinding> orderFindings =
        [
            .. consolidated.Where(static f => f.EndpointId == "DELETE /api/v1/tenant-orders/{orderId}")
        ];
        Assert.Equal(2, orderFindings.Count);
        Assert.Contains(orderFindings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.Contains(orderFindings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
    }

    // =========================================================================
    // S9: Honest Labels (ExplicitOwnershipDenial + Real Owner Identity From JWT Claims)
    // =========================================================================

    [Fact]
    public async Task S9_BodyIdExplicitDenial_EmitsExplicitOwnershipDenial_AndOwnerLabelUsesRealJwtClaims()
    {
        const string realOwnerTenant = "real-tenant-42";
        const string realOwnerUser = "real-owner-99";
        const string realAttackerTenant = "real-tenant-77";
        const string realAttackerUser = "real-attacker-88";
        const string disposableTargetId = "ffff1111-2909-4909-8909-000000000001";

        string ownerJwt = CreateUnsignedJwt(realOwnerTenant, realOwnerUser);
        string attackerJwt = CreateUnsignedJwt(realAttackerTenant, realAttackerUser);

        // Direct unit check on ResolveOwnerIdentityLabel when ClaimTenantId/SubjectUserId are omitted (JWT-only envelope).
        SecurityAuthEnvelope jwtOnlyOwnerEnvelope = new()
        {
            Persona = SecurityPersonaDescriptor.AuthorizedOwner,
            BearerToken = ownerJwt
        };
        EnterpriseSecurityAuditOptions defaultOptions = new(); // defaults are "tenant-a" / "user-a"
        (string resolvedTenant, string resolvedUser) = StatefulCrudAttackRunner.ResolveOwnerIdentityLabel(
            ownerEnvelope: null,
            fallbackOwnerEnvelope: jwtOnlyOwnerEnvelope,
            defaultOptions);
        Assert.Equal(realOwnerTenant, resolvedTenant);
        Assert.Equal(realOwnerUser, resolvedUser);

        // Full runtime check:
        // (a) PATCH /api/v1/members/lock-user returns explicit ownership denial -> Reason == "ExplicitOwnershipDenial"
        // (b) PUT /api/v1/documents/{id} vulnerable BOLA -> finding message cites "real-tenant-42/real-owner-99", never "tenant-a/user-a"
        JwtOnlyClaimsAuthAdapter jwtAdapter = new(ownerJwt, attackerJwt);
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = jwtAdapter,
            EnableBusinessLogicScenarioPacks = false,
            EnableExtendedIastSinkProbes = false,
            ExportComplianceEvidencePack = false
        };
        options.SeededResourceIds["document"] = [disposableTargetId];
        options.OwnerBaselinePayloadOverrides["PATCH /api/v1/members/lock-user"] =
            $$"""{"userId":"{{disposableTargetId}}"}""";

        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? bearer = req.Headers.Authorization?.Parameter;
            if (string.IsNullOrWhiteSpace(bearer))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            bool isAttacker = string.Equals(bearer, attackerJwt, StringComparison.Ordinal);

            if (path.Equals("/api/v1/members/lock-user", StringComparison.OrdinalIgnoreCase))
            {
                string body = isAttacker
                    ? """{"isSuccess":false,"message":"You cannot manage this user."}"""
                    : """{"isSuccess":true,"data":true}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"isSuccess":true,"data":{"id":"{{{disposableTargetId}}}","title":"Confidential"}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29S9HonestLabelsApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/members/lock-user",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/members/lock-user",
                        RequestBodyTypeName = typeof(TargetUserLockDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/documents/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/documents/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord bodyDenialRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.EndpointId == "PATCH /api/v1/members/lock-user");
        Assert.Equal("Pass", bodyDenialRec.Outcome);
        Assert.Equal("ExplicitOwnershipDenial", bodyDenialRec.Reason);

        MSecurityFinding docBola = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 &&
                        f.EndpointId == "GET /api/v1/documents/{id}");
        Assert.Contains($"{realOwnerTenant}/{realOwnerUser}", docBola.Message, StringComparison.Ordinal);
        Assert.Contains($"{realAttackerTenant}/{realAttackerUser}", docBola.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-a/user-a", docBola.Message, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // Wave 29o: H5 (DB-Verified Mutation Overrides Test-Double Downgrade) + H2 (SuccessfulOwnerBaselines)
    // =========================================================================

    [Fact]
    public async Task H5_Msec202_TestDoubleWithDbVerifiedMutation_StaysCriticalDbVerified_NotDowngradedToMedium()
    {
        (Type controllerType, Type serviceInterface, Type evalImplType) = CreateDynamicControllerWithEvalTestDouble();
        Guid roleId = Guid.Parse("cccc1111-2905-4905-8905-000000000001");
        string dbName = $"wave29o_h5_dbverified_{Guid.NewGuid():N}";

        SecurityMeshHost meshHost = new();
        ServiceCollection services = new();
        services.AddSingleton(serviceInterface, Activator.CreateInstance(evalImplType)!);
        services.AddSingleton(meshHost);
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave29TestDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            db.Roles.Add(new Wave29RoleEntity { Id = roleId, Name = "InitialRole", IsDeleted = false });
            await db.SaveChangesAsync();
        }

        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string corrId = req.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? vals)
                ? vals.FirstOrDefault() ?? string.Empty
                : string.Empty;

            if (req.Method == HttpMethod.Patch)
            {
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "admin-api",
                    TargetService: "identity-svc",
                    Method: "PATCH",
                    RequestUri: "http://identity.internal/Identity.RoleGrpc/UpdateRole",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantA,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlWriteCount: 1,
                    PeerSqlUpdateCount: 1,
                    PeerSqlWriteTables: ["Roles"],
                    PeerSqlMutationReferencedIds: [roleId.ToString("D")]));

                using IServiceScope mutateScope = sp.CreateScope();
                Wave29TestDbContext db = mutateScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
                Wave29RoleEntity? role = await db.Roles.FindAsync([roleId], ct);
                if (role is not null)
                {
                    role.Name = "EscalatedRole";
                    await db.SaveChangesAsync(ct);
                }
            }
            else if (req.Method == HttpMethod.Delete)
            {
                using IServiceScope deleteScope = sp.CreateScope();
                Wave29TestDbContext db = deleteScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
                Wave29RoleEntity? role = await db.Roles.FindAsync([roleId], ct);
                if (role is not null)
                {
                    db.Roles.Remove(role);
                    await db.SaveChangesAsync(ct);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions options = new();
        options.SeededResourceIds["role"] = [roleId.ToString("D")];

        MApiSecurityEndpointNode patchEndpoint = new()
        {
            EndpointId = "PATCH /api/v1/role/{roleId}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PATCH",
                RouteTemplate = "/api/v1/role/{roleId}",
                ControllerTypeName = controllerType.AssemblyQualifiedName,
                ActionMethodName = "PatchRole"
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        MApiSecurityEndpointNode deleteEndpoint = new()
        {
            EndpointId = "DELETE /api/v1/role/{roleId}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "DELETE",
                RouteTemplate = "/api/v1/role/{roleId}",
                ControllerTypeName = controllerType.AssemblyQualifiedName,
                ActionMethodName = "DeleteRole"
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        Assert.Equal("InMemoryKafkaService", StatefulCrudAttackRunner.TryDetectEndpointTestDouble(patchEndpoint, sp));
        Assert.Equal("InMemoryKafkaService", StatefulCrudAttackRunner.TryDetectEndpointTestDouble(deleteEndpoint, sp));

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Wave29oH5DbVerifiedApp",
                Endpoints = [patchEndpoint, deleteEndpoint]
            },
            Client = client,
            AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false)
        };

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);
        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);

        // 1. PeerSqlWrites=1 + RowChanged=True despite test double -> Critical DB-VERIFIED (NOT Medium Suspected)
        MSecurityFinding patchFinding = Assert.Single(
            result.Findings,
            static f => f.EndpointId == "PATCH /api/v1/role/{roleId}");
        Assert.Equal(MSecuritySeverity.Critical, patchFinding.Severity);
        Assert.Contains("DB-VERIFIED", patchFinding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Suspected", patchFinding.Message, StringComparison.Ordinal);
        Assert.Contains("Verification=DbWriteConfirmed", patchFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", patchFinding.Evidence ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord patchRec = Assert.Single(
            ledger,
            static r => r.EndpointId == "PATCH /api/v1/role/{roleId}");
        Assert.Equal("Fail", patchRec.Outcome);
        Assert.Equal("PeerSqlWriteConfirmedPrivilegeEscalation", patchRec.Reason);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", patchRec.Details ?? string.Empty, StringComparison.Ordinal);

        // 2. RowDeleted=True / RowChanged=True despite test double -> Critical DB-VERIFIED (NOT Medium Suspected)
        MSecurityFinding deleteFinding = Assert.Single(
            result.Findings,
            static f => f.EndpointId == "DELETE /api/v1/role/{roleId}");
        Assert.Equal(MSecuritySeverity.Critical, deleteFinding.Severity);
        Assert.Contains("DB-VERIFIED", deleteFinding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Suspected", deleteFinding.Message, StringComparison.Ordinal);
        Assert.Contains("Verification=DbWriteConfirmed", deleteFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", deleteFinding.Evidence ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord deleteRec = Assert.Single(
            ledger,
            static r => r.EndpointId == "DELETE /api/v1/role/{roleId}");
        Assert.Equal("Fail", deleteRec.Outcome);
        Assert.Equal("RowSnapshotConfirmedPrivilegeEscalation", deleteRec.Reason);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", deleteRec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task H5_Msec202_TestDoubleWithoutVerifiedMutation_StaysCappedAtMediumSuspected()
    {
        (Type controllerType, Type serviceInterface, Type evalImplType) = CreateDynamicControllerWithEvalTestDouble();

        ServiceCollection services = new();
        services.AddSingleton(serviceInterface, Activator.CreateInstance(evalImplType)!);
        await using ServiceProvider sp = services.BuildServiceProvider();

        using HttpClient client = new(new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            })))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/administrator/grant-role",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/administrator/grant-role",
                ControllerTypeName = controllerType.AssemblyQualifiedName,
                ActionMethodName = "GrantRole"
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        Assert.Equal("InMemoryKafkaService", StatefulCrudAttackRunner.TryDetectEndpointTestDouble(endpoint, sp));

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Wave29oH5UnobservableApp",
                Endpoints = [endpoint]
            },
            Client = client,
            AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false)
        };

        PrivilegeEscalationAndImpersonationPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);
        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);

        MSecurityFinding finding = Assert.Single(result.Findings);
        Assert.Equal(MSecuritySeverity.Medium, finding.Severity);
        Assert.Contains("Suspected Privilege Escalation (HandledByTestDouble=InMemoryKafkaService)", finding.Message, StringComparison.Ordinal);
        Assert.Contains("Verification=SuspectedHandledByTestDouble(InMemoryKafkaService)", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", finding.Evidence ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord rec = Assert.Single(ledger);
        Assert.Equal("Fail", rec.Outcome);
        Assert.Equal("SuspectedPrivilegeEscalationHandledByTestDouble", rec.Reason);
    }

    [Fact]
    public async Task H5_Bola_TestDoubleWithRealPeerSqlWrite_StaysCritical_WithInformationalTestDoubleEvidence()
    {
        (Type controllerType, Type serviceInterface, Type evalImplType) = CreateDynamicControllerWithEvalTestDouble();
        const string roleId = "dddd1111-2905-4905-8905-000000000010";

        SecurityMeshHost meshHost = new();
        ServiceCollection services = new();
        services.AddSingleton(serviceInterface, Activator.CreateInstance(evalImplType)!);
        services.AddSingleton(meshHost);
        await using ServiceProvider sp = services.BuildServiceProvider();

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "PATCH /api/v1/roles/{id}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PATCH",
                RouteTemplate = "/api/v1/roles/{id}",
                ControllerTypeName = controllerType.AssemblyQualifiedName,
                ActionMethodName = "PatchRole"
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                RequiresTenantIsolation = true
            }
        };

        Assert.Equal("InMemoryKafkaService", StatefulCrudAttackRunner.TryDetectEndpointTestDouble(endpoint, sp));

        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["role"] = [roleId];
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Authorization is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (req.Method == HttpMethod.Get &&
                string.Equals(req.RequestUri?.AbsolutePath, "/api/v1/roles", StringComparison.OrdinalIgnoreCase))
            {
                bool isOwner = string.Equals(req.Headers.Authorization.Parameter, "owner-token", StringComparison.Ordinal);
                string listJson = isOwner
                    ? $$$"""{"isSuccess":true,"data":[{"id":"{{{roleId}}}","name":"TenantARole"}]}"""
                    : """{"isSuccess":true,"data":[]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(listJson, Encoding.UTF8, "application/json")
                });
            }

            string corrId = req.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? vals)
                ? vals.FirstOrDefault() ?? string.Empty
                : string.Empty;

            RecordMeshCall(meshHost, new MeshHttpCallRecord(
                SourceService: "admin-api",
                TargetService: "identity-svc",
                Method: "PATCH",
                RequestUri: "http://identity.internal/Identity.RoleGrpc/UpdateRole",
                HadAuthorizationHeader: true,
                TenantHeaderValue: TenantA,
                StatusCode: 200,
                GrpcStatus: "0",
                TimestampUtc: DateTimeOffset.UtcNow,
                CorrelationId: corrId,
                IsVirtualized: false,
                PeerSqlWriteCount: 1,
                PeerSqlUpdateCount: 1,
                PeerSqlWriteTables: ["Roles"],
                PeerSqlMutationReferencedIds: [roleId]));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"isSuccess":true,"data":{"id":"{{{roleId}}}","name":"MutatedRole"}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29oH5BolaPeerWriteApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/roles",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/roles"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                endpoint
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        MSecurityFinding finding = Assert.Single(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
        Assert.DoesNotContain("Suspected", finding.Message, StringComparison.Ordinal);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", finding.Evidence ?? string.Empty, StringComparison.Ordinal);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord rec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "PATCH /api/v1/roles/{id}");
        Assert.Equal("CrossTenantBolaConfirmedViaRealPeer", rec.Reason);
        Assert.Contains("HandledByTestDouble=InMemoryKafkaService", rec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task H2_OwnerBaselineTelemetry_RecordsSuccessfulOwnerBaselines_ForClean2xxAndExcludesErrorEnvelopes()
    {
        const string orderId = "eeee1111-2905-4905-8905-000000000020";
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["order"] = [orderId];
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Authorization is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (string.Equals(req.Headers.Authorization.Parameter, "attacker-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/broken", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":false,"errors":["ValidationFailed"]}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"isSuccess":true,"data":{"id":"{{{orderId}}}","status":"Active"}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29oH2OwnerBaselinesApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/orders/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders/create",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/orders/create",
                        RequestBodyTypeName = typeof(TargetUserLockDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders/broken",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/orders/broken",
                        RequestBodyTypeName = typeof(TargetUserLockDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        _ = await runner.RunAsync(hostCtx, graph);

        Assert.True(hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry));
        SecurityOwnerBaselineTelemetry telemetry = Assert.IsType<SecurityOwnerBaselineTelemetry>(rawTelemetry);

        Assert.True(telemetry.SuccessfulOwnerBaselines.TryGetValue("GET /api/v1/orders/{id}", out SecuritySuccessfulOwnerBaselineSample? getSample));
        Assert.NotNull(getSample);
        Assert.Equal("GET /api/v1/orders/{id}", getSample.EndpointId);
        Assert.Contains(orderId, getSample.ResolvedUri, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(orderId, getSample.EntityId);
        Assert.Equal(200, getSample.StatusCode);

        Assert.True(telemetry.SuccessfulOwnerBaselines.TryGetValue("POST /api/v1/orders/create", out SecuritySuccessfulOwnerBaselineSample? postSample));
        Assert.NotNull(postSample);
        Assert.Equal("POST /api/v1/orders/create", postSample.EndpointId);
        Assert.Equal("/api/v1/orders/create", postSample.ResolvedUri);
        Assert.False(string.IsNullOrWhiteSpace(postSample.RequestBodyJson));
        Assert.Equal(200, postSample.StatusCode);

        Assert.False(telemetry.SuccessfulOwnerBaselines.ContainsKey("POST /api/v1/orders/broken"));
    }

    // =========================================================================
    // Wave 29p: J0 (Enterprise CrossTenantVerdictGate) + J4 (Severity & Unique POST Create)
    // =========================================================================

    [Fact]
    public async Task J4_ConsolidateSharedCatalogFindings_NeverInflatesMsec202SeverityFromMsec103_AndDelegatesToCrossTenantOwnershipResolver()
    {
        // Guard against reintroducing duplicate tenant column list in EnterpriseSecuritySuitePlugin.
        Assert.Null(typeof(EnterpriseSecuritySuitePlugin).GetField(
            "TenantScopePropertyNames",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));

        string dbName = $"wave29p_j4_consolidate_{Guid.NewGuid():N}";
        ServiceCollection services = new();
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        // Tenantless catalog entity -> shared catalog.
        Assert.True(EnterpriseSecuritySuitePlugin.IsSharedCatalogEntityWithoutTenantId(
            sp,
            "/api/v1/modules/{moduleId}",
            targetEntityId: null));

        // Child entity with required structural FK to TenantOrder -> NOT shared catalog (delegated to CrossTenantOwnershipResolver).
        Assert.False(EnterpriseSecuritySuitePlugin.IsSharedCatalogEntityWithoutTenantId(
            sp,
            "/api/v1/tenant-order-items/{itemId}",
            targetEntityId: null));

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29pJ4ConsolidationApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/modules",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/modules",
                        ControllerTypeName = "Acme.Catalog.ModuleController",
                        ActionMethodName = "CreateModule"
                    }
                }
            ]
        };

        List<MSecurityFinding> rawFindings =
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = MSecuritySeverity.Critical,
                EndpointId = "POST /api/v1/modules",
                Message = "Cross-Tenant BOLA on modules",
                Evidence = "TargetEntityId=mod-100; CrossTenant=True",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.Medium,
                EndpointId = "POST /api/v1/modules",
                Message = "Static missing fine-grained policy on modules",
                Evidence = "TargetUri=/api/v1/modules; DbWrites=0; PeerSqlWrites=0; RowChanged=False",
                IsRuntimeFinding = false
            }
        ];

        List<MSecurityFinding> consolidated = EnterpriseSecuritySuitePlugin.ConsolidateSharedCatalogFindings(
            rawFindings,
            graph,
            sp);

        MSecurityFinding merged = Assert.Single(consolidated);
        Assert.Equal(MSecurityRuleIds.MSEC202, merged.RuleId);
        Assert.Equal(MSecuritySeverity.Medium, merged.Severity);
        Assert.Contains("DbWrites=0; PeerSqlWrites=0; RowChanged=False", merged.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("ConsolidatedFrom=MSEC103+MSEC202", merged.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task J4_Msec202_PostCreateOverride_MutatesUniqueFieldsToAvoidCollision_AndZeroWritesNeverEmitsCritical()
    {
        const string existingCode = "MOD_BASELINE";
        const string existingName = "Baseline Module";
        string dbName = $"wave29p_j4_post_{Guid.NewGuid():N}";

        SecurityMeshHost meshHost = new();
        ServiceCollection services = new();
        services.AddSingleton(meshHost);
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave29TestDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            db.Modules.Add(new Wave29ModuleEntity { Id = Guid.NewGuid(), Code = existingCode, Name = existingName });
            await db.SaveChangesAsync();
        }

        List<string> sentPayloads = [];
        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            string corrId = req.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? vals)
                ? vals.FirstOrDefault() ?? string.Empty
                : string.Empty;
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
            sentPayloads.Add(body);

            if (path.Equals("/api/v1/roles/create-vulnerable", StringComparison.OrdinalIgnoreCase))
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                string sentCode = doc.RootElement.GetProperty("code").GetString() ?? string.Empty;
                if (string.Equals(sentCode, existingCode, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent("""{"isSuccess":false,"errorCode":"DUPLICATE_CODE"}""", Encoding.UTF8, "application/json")
                    };
                }

                Guid createdId = Guid.NewGuid();
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "gateway-api",
                    TargetService: "catalog-svc",
                    Method: "POST",
                    RequestUri: "http://catalog.internal/Catalog.ModuleGrpc/CreateModule",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: TenantA,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: corrId,
                    IsVirtualized: false,
                    PeerSqlWriteCount: 1,
                    PeerSqlInsertCount: 1,
                    PeerSqlWriteTables: ["Modules"],
                    PeerSqlMutationReferencedIds: [createdId.ToString("D")]));

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$$"""{"isSuccess":true,"data":{"id":"{{{createdId:D}}}","code":"{{{sentCode}}}"}}""", Encoding.UTF8, "application/json")
                };
            }

            // Second endpoint returns 200 with 0 DB writes and 0 peer writes -> MUST NOT emit Critical!
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions options = new();
        options.OwnerBaselinePayloadOverrides["POST /api/v1/roles/create-vulnerable"] =
            $$"""{"code":"{{existingCode}}","name":"{{existingName}}","parentId":"11111111-1111-1111-1111-111111111111"}""";
        options.OwnerBaselinePayloadOverrides["POST /api/v1/roles/create-noop"] =
            $$"""{"code":"{{existingCode}}","name":"{{existingName}}"}""";

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29pJ4PostCreateApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/create-vulnerable",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/create-vulnerable"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/create-noop",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/create-noop"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false)
        };

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(options));
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

        Assert.True(sentPayloads.Count >= 2);
        using (JsonDocument firstSent = JsonDocument.Parse(sentPayloads[0]))
        {
            string? mutatedCode = firstSent.RootElement.GetProperty("code").GetString();
            string? mutatedName = firstSent.RootElement.GetProperty("name").GetString();
            string? preservedFk = firstSent.RootElement.GetProperty("parentId").GetString();
            Assert.NotEqual(existingCode, mutatedCode);
            Assert.StartsWith("MOD_BASELINE_", mutatedCode ?? string.Empty, StringComparison.Ordinal);
            Assert.NotEqual(existingName, mutatedName);
            Assert.Equal("11111111-1111-1111-1111-111111111111", preservedFk);
        }

        // Vulnerable create endpoint inserted a real row -> genuine DB-verified Critical!
        MSecurityFinding vulnFinding = Assert.Single(
            result.Findings,
            static f => f.EndpointId == "POST /api/v1/roles/create-vulnerable");
        Assert.Equal(MSecuritySeverity.Critical, vulnFinding.Severity);

        // No-op endpoint had 0 writes -> NEVER Critical!
        Assert.DoesNotContain(
            result.Findings,
            static f => f.EndpointId == "POST /api/v1/roles/create-noop" && f.Severity == MSecuritySeverity.Critical);
    }

    [Fact]
    public async Task J0_EnterpriseRouteIdBolaGate_TenantlessEntityBlocksCriticalAndPass_WhileTenantScopedStillEmitsCritical()
    {
        Guid sharedModuleId = Guid.Parse("a1111111-2900-4900-8900-000000000001");
        Guid tenantOrderId = Guid.Parse("b2222222-2900-4900-8900-000000000002");
        string dbName = $"wave29p_j0_route_{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave29TestDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            db.Modules.Add(new Wave29ModuleEntity { Id = sharedModuleId, Code = "GLOBAL_MOD", Name = "Global Catalog Module" });
            db.TenantOrders.Add(new Wave29TenantOrderEntity { Id = tenantOrderId, TenantId = TenantA, Title = "Tenant A Secret Order" });
            await db.SaveChangesAsync();
        }

        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["module"] = [sharedModuleId.ToString("D")];
        options.SeededResourceIds["tenant-order"] = [tenantOrderId.ToString("D")];
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (req.Headers.Authorization is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("/modules/", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Method == HttpMethod.Delete)
                {
                    // Even when a tenantless catalog returns 403, J0 must emit NotEvaluated (NEVER false Pass)!
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"isSuccess":true,"data":{"id":"{{{sharedModuleId:D}}}","code":"GLOBAL_MOD","name":"Global Catalog Module"}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path.Contains("/tenant-orders/", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Method == HttpMethod.Delete)
                {
                    using IServiceScope delScope = sp.CreateScope();
                    Wave29TestDbContext db = delScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
                    Wave29TenantOrderEntity? order = await db.TenantOrders.FindAsync([tenantOrderId], ct);
                    if (order is not null)
                    {
                        db.TenantOrders.Remove(order);
                        await db.SaveChangesAsync(ct);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"isSuccess":true,"data":{"id":"{{{tenantOrderId:D}}}","tenantId":"{{{TenantA}}}","title":"Tenant A Secret Order"}}""",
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
            ApplicationName = "Wave29pJ0RouteBolaApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/modules/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/modules/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/modules/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/modules/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/tenant-orders/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/tenant-orders/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/tenant-orders/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/tenant-orders/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);
        Assert.NotNull(summary.OracleVerifications);

        // 1. Tenantless shared catalog GET & DELETE -> ZERO MSEC103 findings AND ZERO Pass!
        Assert.DoesNotContain(summary.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC103 &&
            f.EndpointId is "GET /api/v1/modules/{id}" or "DELETE /api/v1/modules/{id}");

        SecurityOracleVerificationRecord modGetRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "GET /api/v1/modules/{id}");
        Assert.Equal("NotEvaluated", modGetRec.Outcome);
        Assert.Equal("NoTenantDiscriminator", modGetRec.Reason);
        Assert.Contains("CrossTenantGate=Blocked", modGetRec.Details ?? string.Empty, StringComparison.Ordinal);

        SecurityOracleVerificationRecord modDelRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "DELETE /api/v1/modules/{id}");
        Assert.Equal("NotEvaluated", modDelRec.Outcome);
        Assert.Equal("NoTenantDiscriminator", modDelRec.Reason);
        Assert.Contains("CrossTenantGate=Blocked", modDelRec.Details ?? string.Empty, StringComparison.Ordinal);

        // 2. Tenant-scoped entity GET & DELETE -> STILL emits MSEC103 Critical with CrossTenantGate=Approved!
        MSecurityFinding orderGetFinding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/v1/tenant-orders/{id}");
        Assert.Equal(MSecuritySeverity.Critical, orderGetFinding.Severity);
        Assert.Contains("CrossTenantGate=Approved", orderGetFinding.Evidence ?? string.Empty, StringComparison.Ordinal);

        MSecurityFinding orderDelFinding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "DELETE /api/v1/tenant-orders/{id}");
        Assert.Equal(MSecuritySeverity.Critical, orderDelFinding.Severity);
        Assert.Contains("CrossTenantGate=Approved", orderDelFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task J0_EnterpriseBodyIdBolaGate_TenantlessEntityBlocksCriticalAndPass_WhileTenantScopedMutationStillEmitsCritical()
    {
        Guid sharedModuleId = Guid.Parse("c3333333-2900-4900-8900-000000000003");
        Guid tenantOrderId = Guid.Parse("d4444444-2900-4900-8900-000000000004");
        string dbName = $"wave29p_j0_body_{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave29TestDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            db.Modules.Add(new Wave29ModuleEntity { Id = sharedModuleId, Code = "GLOBAL_BODY", Name = "Global Body Module" });
            db.TenantOrders.Add(new Wave29TenantOrderEntity { Id = tenantOrderId, TenantId = TenantA, Title = "Initial Tenant A Title" });
            await db.SaveChangesAsync();
        }

        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.OwnerBaselinePayloadOverrides["PATCH /api/v1/modules/update"] =
            $$"""{"id":"{{sharedModuleId:D}}","name":"Updated Module"}""";
        options.OwnerBaselinePayloadOverrides["PATCH /api/v1/tenant-orders/update"] =
            $$"""{"id":"{{tenantOrderId:D}}","title":"Updated Order"}""";
        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (req.Headers.Authorization is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            bool isAttacker = string.Equals(req.Headers.Authorization.Parameter, "attacker-token", StringComparison.Ordinal);

            if (path.Equals("/api/v1/tenant-orders/update", StringComparison.OrdinalIgnoreCase) && isAttacker)
            {
                using IServiceScope mutScope = sp.CreateScope();
                Wave29TestDbContext db = mutScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
                Wave29TenantOrderEntity? order = await db.TenantOrders.FindAsync([tenantOrderId], ct);
                if (order is not null)
                {
                    order.Title = "Cross-Tenant Mutated Title";
                    await db.SaveChangesAsync(ct);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29pJ0BodyBolaApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/modules/update",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/modules/update",
                        RequestBodyTypeName = typeof(TargetIdUpdateDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/tenant-orders/update",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/tenant-orders/update",
                        RequestBodyTypeName = typeof(TargetIdUpdateDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);
        Assert.NotNull(summary.OracleVerifications);

        // Tenantless Body-ID BOLA -> ZERO MSEC103 findings, NotEvaluated (NoTenantDiscriminator).
        Assert.DoesNotContain(summary.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "PATCH /api/v1/modules/update");

        SecurityOracleVerificationRecord modBodyRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "PATCH /api/v1/modules/update");
        Assert.Equal("NotEvaluated", modBodyRec.Outcome);
        Assert.Equal("NoTenantDiscriminator", modBodyRec.Reason);
        Assert.Contains("CrossTenantGate=Blocked", modBodyRec.Details ?? string.Empty, StringComparison.Ordinal);

        // Tenant-scoped Body-ID BOLA with DB mutation -> MSEC103 Critical with CrossTenantGate=Approved!
        MSecurityFinding orderBodyFinding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "PATCH /api/v1/tenant-orders/update");
        Assert.Equal(MSecuritySeverity.Critical, orderBodyFinding.Severity);
        Assert.Contains("CrossTenantGate=Approved", orderBodyFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    // =========================================================================
    // Wave 29q: K1 (Parent-FK High Cap & Label) + K2 (Conflict & Victim Match) + K3 (Verified Incoming Link Table)
    // =========================================================================

    [Fact]
    public async Task K3_EnterpriseStatefulRunner_IncomingLinkTableSqlite_CatchesActiveLinkedAccount_AndBlocksSharedUnlinkedModulesAndSoftDeleted()
    {
        Guid activeAccountAId = Guid.Parse("10000001-2930-4930-8930-000000000001");
        Guid activeAccountBId = Guid.Parse("10000002-2930-4930-8930-000000000002");
        Guid softDeletedAccountId = Guid.Parse("10000003-2930-4930-8930-000000000003");
        Guid sharedFeatureId = Guid.Parse("20000001-2930-4930-8930-000000000001");
        Guid unlinkedFeatureId = Guid.Parse("20000002-2930-4930-8930-000000000002");
        Guid globalModuleId = Guid.Parse("30000001-2930-4930-8930-000000000001");

        await using SqliteConnection sqliteConn = new("Data Source=:memory:");
        await sqliteConn.OpenAsync();

        ServiceCollection services = new();
        services.AddDbContext<K3EnterpriseSqliteDbContext>(o => o.UseSqlite(sqliteConn));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope initScope = sp.CreateScope())
        {
            K3EnterpriseSqliteDbContext db = initScope.ServiceProvider.GetRequiredService<K3EnterpriseSqliteDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.Accounts.AddRange(
                new K3AccountRecord { Id = activeAccountAId, DisplayName = "Tenant A Active Account", IsLocked = false },
                new K3AccountRecord { Id = activeAccountBId, DisplayName = "Tenant B Active Account", IsLocked = false },
                new K3AccountRecord { Id = softDeletedAccountId, DisplayName = "Soft-Deleted Unassigned Account", IsLocked = false });

            db.AccountTenantMemberships.AddRange(
                new K3AccountTenantMembership { Id = Guid.NewGuid(), AccountId = activeAccountAId, TenantId = TenantA, IsDeleted = false },
                new K3AccountTenantMembership { Id = Guid.NewGuid(), AccountId = activeAccountBId, TenantId = TenantB, IsDeleted = false },
                new K3AccountTenantMembership { Id = Guid.NewGuid(), AccountId = softDeletedAccountId, TenantId = TenantA, IsDeleted = true });

            db.CatalogFeatures.AddRange(
                new K3CatalogFeature { Id = sharedFeatureId, Code = "FEAT_SHARED", Title = "Shared Across Tenants" },
                new K3CatalogFeature { Id = unlinkedFeatureId, Code = "FEAT_UNLINKED", Title = "Unlinked Feature" });

            db.TenantFeatureLinks.AddRange(
                new K3TenantFeatureLink { Id = Guid.NewGuid(), FeatureId = sharedFeatureId, TenantId = TenantA, IsDeleted = false },
                new K3TenantFeatureLink { Id = Guid.NewGuid(), FeatureId = sharedFeatureId, TenantId = TenantB, IsDeleted = false });

            db.GlobalModules.Add(new K3GlobalModule { Id = globalModuleId, Code = "MOD_GLOBAL", Name = "Global Module" });
            await db.SaveChangesAsync();
        }

        // Enterprise shared-catalog helper recognizes GlobalModule as tenantless catalog,
        // while NOT prematurely declaring AccountRecord (which has an incoming tenant link table) as shared catalog.
        Assert.True(EnterpriseSecuritySuitePlugin.IsSharedCatalogEntityWithoutTenantId(sp, "/api/modules/{id}", null));
        Assert.False(EnterpriseSecuritySuitePlugin.IsSharedCatalogEntityWithoutTenantId(sp, "/api/accounts/{id}", null));

        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["accounts"] = [activeAccountAId.ToString("D")];
        options.SeededResourceIds["accounts-deleted"] = [softDeletedAccountId.ToString("D")];
        options.SeededResourceIds["features"] = [sharedFeatureId.ToString("D")];
        options.SeededResourceIds["features-unlinked"] = [unlinkedFeatureId.ToString("D")];
        options.SeededResourceIds["modules"] = [globalModuleId.ToString("D")];
        options.OwnerBaselinePayloadOverrides["POST /api/accounts/upsert"] =
            $$"""{"id":"{{activeAccountAId:D}}","name":"Tenant A Updated Account"}""";

        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (req.Headers.Authorization is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            bool isAttacker = string.Equals(req.Headers.Authorization.Parameter, "attacker-token", StringComparison.Ordinal);

            if (path.Equals("/api/accounts/upsert", StringComparison.OrdinalIgnoreCase))
            {
                if (isAttacker)
                {
                    using IServiceScope mutScope = sp.CreateScope();
                    K3EnterpriseSqliteDbContext db = mutScope.ServiceProvider.GetRequiredService<K3EnterpriseSqliteDbContext>();
                    K3AccountRecord? acc = await db.Accounts.FindAsync([activeAccountAId], ct);
                    if (acc is not null)
                    {
                        acc.DisplayName = "Mutated By Cross-Tenant Attacker";
                        await db.SaveChangesAsync(ct);
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            if (path.EndsWith("/lock", StringComparison.OrdinalIgnoreCase))
            {
                if (isAttacker)
                {
                    Guid targetId = path.Contains(softDeletedAccountId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                        ? softDeletedAccountId
                        : activeAccountAId;
                    using IServiceScope lockScope = sp.CreateScope();
                    K3EnterpriseSqliteDbContext db = lockScope.ServiceProvider.GetRequiredService<K3EnterpriseSqliteDbContext>();
                    K3AccountRecord? acc = await db.Accounts.FindAsync([targetId], ct);
                    if (acc is not null)
                    {
                        acc.IsLocked = true;
                        await db.SaveChangesAsync(ct);
                    }

                    // Vulnerable pre-denial DB write: mutates DB BEFORE returning 403 Forbidden!
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("""{"isSuccess":false,"message":"Access denied"}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29qK3IncomingLinkSqliteApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/accounts/upsert",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/accounts/upsert",
                        RequestBodyTypeName = typeof(TargetIdUpdateDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/accounts/{id}/lock",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/accounts/{id}/lock"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/features/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/features/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/features-unlinked/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/features-unlinked/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/modules/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/modules/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/accounts-deleted/{id}/lock",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/accounts-deleted/{id}/lock"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);
        Assert.NotNull(summary.OracleVerifications);

        // 1. Leaky POST /api/accounts/upsert on Tenant A's active linked account -> Critical via VerifiedLinkTable!
        MSecurityFinding upsertFinding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "POST /api/accounts/upsert");
        Assert.Equal(MSecuritySeverity.Critical, upsertFinding.Severity);
        Assert.Contains("CrossTenantGate=Approved", upsertFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("ProofSource=VerifiedLinkTable", upsertFinding.Evidence ?? string.Empty, StringComparison.Ordinal);

        // 2. Leaky PATCH /api/accounts/{id}/lock (writes DB before returning 403) -> Medium (NOT dropped, NOT Pass)!
        MSecurityFinding lockFinding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "PATCH /api/accounts/{id}/lock");
        Assert.Equal(MSecuritySeverity.Medium, lockFinding.Severity);
        Assert.Contains("PreDenialDbWrite=True", lockFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("ProofSource=VerifiedLinkTable", lockFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        SecurityOracleVerificationRecord lockRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "PATCH /api/accounts/{id}/lock");
        Assert.Equal("Fail", lockRec.Outcome);
        Assert.Equal("PreDenialDbWriteOccurred", lockRec.Reason);

        // 3. Shared feature (linked to BOTH Tenant A & Tenant B) -> NotEvaluated, 0 findings, 0 Pass!
        Assert.DoesNotContain(summary.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "PUT /api/features/{id}");
        SecurityOracleVerificationRecord sharedFeatRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "PUT /api/features/{id}");
        Assert.Equal("NotEvaluated", sharedFeatRec.Outcome);
        Assert.Equal("SharedAcrossMultipleTenants", sharedFeatRec.Reason);

        // 4. Unlinked feature (0 link rows) -> NotEvaluated, 0 findings, 0 Pass!
        Assert.DoesNotContain(summary.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "PUT /api/features-unlinked/{id}");
        SecurityOracleVerificationRecord unlinkedFeatRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "PUT /api/features-unlinked/{id}");
        Assert.Equal("NotEvaluated", unlinkedFeatRec.Outcome);
        Assert.Equal("NoTenantDiscriminator", unlinkedFeatRec.Reason);

        // 5. Global module (no link table) -> NotEvaluated, 0 findings, 0 Pass!
        Assert.DoesNotContain(summary.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "PUT /api/modules/{id}");
        SecurityOracleVerificationRecord modRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "PUT /api/modules/{id}");
        Assert.Equal("NotEvaluated", modRec.Outcome);
        Assert.Equal("NoTenantDiscriminator", modRec.Reason);

        // 6. Soft-deleted unassigned account -> NotEvaluated, 0 findings, 0 Pass!
        Assert.DoesNotContain(summary.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "PATCH /api/accounts-deleted/{id}/lock");
        SecurityOracleVerificationRecord deletedAccRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "PATCH /api/accounts-deleted/{id}/lock");
        Assert.Equal("NotEvaluated", deletedAccRec.Outcome);
        Assert.Equal("NoTenantDiscriminator", deletedAccRec.Reason);
    }

    [Fact]
    public async Task K1_EnterpriseStatefulRunner_UnconfirmedParentFk_CapsFindingAtHighWithLabel_AndDeclaredPathPromotesToCritical()
    {
        Guid parentWorkspaceAId = Guid.Parse("40000001-2931-4931-8931-000000000001");
        Guid childItemAId = Guid.Parse("40000002-2931-4931-8931-000000000002");

        await using SqliteConnection sqliteConn = new("Data Source=:memory:");
        await sqliteConn.OpenAsync();

        async Task<StatefulCrudAttackRunSummary> ExecuteScenarioAsync(bool declareParentPath)
        {
            ServiceCollection services = new();
            services.AddDbContext<K1K2EnterpriseSqliteDbContext>(o => o.UseSqlite(sqliteConn));
            if (declareParentPath)
            {
                MuonroiSecurityTestOptions secOpts = new();
                secOpts.DeclaredParentTenantOwnershipPaths.Add("ChildWorkspaceItems.WorkspaceId->ParentWorkspaces");
                services.AddSingleton(secOpts);
            }

            await using ServiceProvider sp = services.BuildServiceProvider();

            using (IServiceScope seedScope = sp.CreateScope())
            {
                K1K2EnterpriseSqliteDbContext db = seedScope.ServiceProvider.GetRequiredService<K1K2EnterpriseSqliteDbContext>();
                await db.Database.EnsureCreatedAsync();
                if (await db.ParentWorkspaces.FindAsync([parentWorkspaceAId]) is null)
                {
                    db.ParentWorkspaces.Add(new K1ParentWorkspace { Id = parentWorkspaceAId, TenantId = TenantA, Name = "Workspace A" });
                    db.ChildWorkspaceItems.Add(new K1ChildWorkspaceItem { Id = childItemAId, WorkspaceId = parentWorkspaceAId, Title = "Sensitive Child Item A" });
                    await db.SaveChangesAsync();
                }
            }

            Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false);
            EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
            options.SeededResourceIds["child-workspace-items"] = [childItemAId.ToString("D")];
            options.OwnerBaselinePayloadOverrides["PATCH /api/child-workspace-items/update"] =
                $$"""{"id":"{{childItemAId:D}}","title":"Owner Updated Title"}""";
            StatefulCrudAttackRunner runner = CreateRunner(options);

            StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (req.Headers.Authorization is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string path = req.RequestUri?.AbsolutePath ?? string.Empty;
                bool isAttacker = string.Equals(req.Headers.Authorization.Parameter, "attacker-token", StringComparison.Ordinal);

                if (path.Equals("/api/child-workspace-items/update", StringComparison.OrdinalIgnoreCase))
                {
                    if (isAttacker)
                    {
                        using IServiceScope mutScope = sp.CreateScope();
                        K1K2EnterpriseSqliteDbContext db = mutScope.ServiceProvider.GetRequiredService<K1K2EnterpriseSqliteDbContext>();
                        K1ChildWorkspaceItem? item = await db.ChildWorkspaceItems.FindAsync([childItemAId], ct);
                        if (item is not null)
                        {
                            item.Title = $"Mutated-{Guid.NewGuid():N}";
                            await db.SaveChangesAsync(ct);
                        }
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"isSuccess":true,"data":{"id":"{{{childItemAId:D}}}","title":"Sensitive Child Item A"}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }))
            {
                BaseAddress = new Uri("http://localhost")
            });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Wave29qK1ParentFkApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/child-workspace-items/{id}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/child-workspace-items/{id}"
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "PATCH /api/child-workspace-items/update",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "PATCH",
                            RouteTemplate = "/api/child-workspace-items/update",
                            RequestBodyTypeName = typeof(TargetIdUpdateDto).AssemblyQualifiedName
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                    }
                ]
            };

            return await runner.RunAsync(hostCtx, graph);
        }

        // Part A: Unconfirmed required parent FK -> capped at High + confirmation label, ZERO Critical!
        StatefulCrudAttackRunSummary unconfirmedSummary = await ExecuteScenarioAsync(declareParentPath: false);
        Assert.DoesNotContain(unconfirmedSummary.Findings, static f =>
            f.RuleId == MSecurityRuleIds.MSEC103 && f.Severity == MSecuritySeverity.Critical);

        MSecurityFinding routeHigh = Assert.Single(
            unconfirmedSummary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/child-workspace-items/{id}");
        Assert.Equal(MSecuritySeverity.High, routeHigh.Severity);
        Assert.Contains("ParentFkOwnershipUnconfirmed", routeHigh.Message, StringComparison.Ordinal);
        Assert.Contains("cần xác nhận quan hệ sở hữu", routeHigh.Message, StringComparison.Ordinal);
        Assert.Contains("CrossTenantGate=ApprovedHighUnconfirmedParentFk", routeHigh.Evidence ?? string.Empty, StringComparison.Ordinal);

        MSecurityFinding bodyHigh = Assert.Single(
            unconfirmedSummary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "PATCH /api/child-workspace-items/update");
        Assert.Equal(MSecuritySeverity.High, bodyHigh.Severity);
        Assert.Contains("ParentFkOwnershipUnconfirmed", bodyHigh.Message, StringComparison.Ordinal);
        Assert.Contains("cần xác nhận quan hệ sở hữu", bodyHigh.Message, StringComparison.Ordinal);
        Assert.Contains("ProofSource=ParentFkUnconfirmed", bodyHigh.Evidence ?? string.Empty, StringComparison.Ordinal);

        // Part B: Explicitly declared parent-tenant ownership path -> promoted to Critical without unconfirmed label!
        StatefulCrudAttackRunSummary confirmedSummary = await ExecuteScenarioAsync(declareParentPath: true);
        MSecurityFinding routeCritical = Assert.Single(
            confirmedSummary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 && f.EndpointId == "GET /api/child-workspace-items/{id}");
        Assert.Equal(MSecuritySeverity.Critical, routeCritical.Severity);
        Assert.DoesNotContain("ParentFkOwnershipUnconfirmed", routeCritical.Message, StringComparison.Ordinal);
        Assert.Contains("ProofSource=ParentFkConfirmedByAppOrUser", routeCritical.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task K2_EnterpriseStatefulRunner_DualParentFkConflict_AndThirdPartyTenantRow_NeverApproveCrossTenantGate()
    {
        const string thirdPartyTenantC = "tenant-third-party-c";
        Guid primaryWorkspaceAId = Guid.Parse("50000001-2932-4932-8932-000000000001");
        Guid secondaryWorkspaceCId = Guid.Parse("50000002-2932-4932-8932-000000000002");
        Guid dualParentRecordId = Guid.Parse("50000003-2932-4932-8932-000000000003");
        Guid thirdPartyOrderId = Guid.Parse("50000004-2932-4932-8932-000000000004");

        await using SqliteConnection sqliteConn = new("Data Source=:memory:");
        await sqliteConn.OpenAsync();

        ServiceCollection services = new();
        services.AddDbContext<K1K2EnterpriseSqliteDbContext>(o => o.UseSqlite(sqliteConn));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            K1K2EnterpriseSqliteDbContext db = seedScope.ServiceProvider.GetRequiredService<K1K2EnterpriseSqliteDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.ParentWorkspaces.Add(new K1ParentWorkspace { Id = primaryWorkspaceAId, TenantId = TenantA, Name = "Workspace A" });
            db.SecondaryWorkspaces.Add(new K2SecondaryWorkspace { Id = secondaryWorkspaceCId, TenantId = thirdPartyTenantC, Name = "Workspace C" });
            db.DualParentRecords.Add(new K2DualParentRecord
            {
                Id = dualParentRecordId,
                PrimaryWorkspaceId = primaryWorkspaceAId,
                SecondaryWorkspaceId = secondaryWorkspaceCId,
                Notes = "Dual-parent conflicting tenant row"
            });
            db.ThirdPartyOrders.Add(new K2ThirdPartyOrder
            {
                Id = thirdPartyOrderId,
                TenantId = thirdPartyTenantC,
                Title = "Belongs To Third-Party Tenant C"
            });
            await db.SaveChangesAsync();
        }

        Wave29AuthAdapter adapter = new(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: false);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        options.SeededResourceIds["dual-parent-records"] = [dualParentRecordId.ToString("D")];
        options.SeededResourceIds["third-party-orders"] = [thirdPartyOrderId.ToString("D")];
        options.OwnerBaselinePayloadOverrides["PATCH /api/dual-parent-records/update"] =
            $$"""{"id":"{{dualParentRecordId:D}}","title":"Updated Dual Parent"}""";

        StatefulCrudAttackRunner runner = CreateRunner(options);

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Authorization is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("/third-party-orders/", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"isSuccess":true,"data":{"id":"{{{thirdPartyOrderId:D}}}","title":"Belongs To Third-Party Tenant C"}}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"isSuccess":true,"data":{"id":"{{{dualParentRecordId:D}}}","notes":"Dual-parent conflicting tenant row"}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29qK2DualParentConflictApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/dual-parent-records/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/dual-parent-records/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/dual-parent-records/update",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/dual-parent-records/update",
                        RequestBodyTypeName = typeof(TargetIdUpdateDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/third-party-orders/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/third-party-orders/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);
        Assert.NotNull(summary.OracleVerifications);

        // ZERO MSEC103 findings and ZERO CrossTenantGate=Approved across conflicting dual-parent & non-victim tenant rows!
        Assert.DoesNotContain(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.DoesNotContain(summary.OracleVerifications, static r =>
            (r.Details ?? string.Empty).Contains("CrossTenantGate=Approved", StringComparison.Ordinal));

        SecurityOracleVerificationRecord dualRouteRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "GET /api/dual-parent-records/{id}");
        Assert.Equal("NotEvaluated", dualRouteRec.Outcome);
        Assert.Equal("ConflictingTenantPaths", dualRouteRec.Reason);

        SecurityOracleVerificationRecord dualBodyRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "PATCH /api/dual-parent-records/update");
        Assert.Equal("NotEvaluated", dualBodyRec.Outcome);
        Assert.Equal("ConflictingTenantPaths", dualBodyRec.Reason);

        SecurityOracleVerificationRecord thirdPartyRec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 && r.EndpointId == "GET /api/third-party-orders/{id}");
        Assert.Equal("NotEvaluated", thirdPartyRec.Outcome);
        Assert.Equal("VictimRowNotTenantOwned", thirdPartyRec.Reason);
    }

    // =========================================================================
    // M1 (Wave 29z P0): MSEC202 Caller Privilege Proof Gate (Bidirectional)
    // =========================================================================

    [Fact]
    public async Task M1_Msec202_SafeApp_LowPriv403_PeerAdminIntraTenant200_ProducesZeroMsec202AndCallerPrivilegeUnproven()
    {
        Guid roleId = Guid.Parse("eeee1111-2910-4910-8910-000000000001");
        string dbName = $"wave29z_m1_safe_{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave29TestDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            db.Roles.Add(new Wave29RoleEntity { Id = roleId, Name = "InitialRole", IsDeleted = false });
            await db.SaveChangesAsync();
        }

        // Safe app handler: low-privilege caller receives 403 with 0 DB writes;
        // peer admin (IntraTenantNonOwner) in the same tenant legitimately receives 200 and updates DB.
        int intraHttpHits = 0;
        HttpMessageHandler BuildSafeHandler() => new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string auth = req.Headers.Authorization?.Parameter ?? string.Empty;
            if (string.Equals(auth, "lowpriv-token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (string.Equals(auth, "intra-token", StringComparison.Ordinal))
            {
                intraHttpHits++;
                using IServiceScope reqScope = sp.CreateScope();
                Wave29TestDbContext db = reqScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
                Wave29RoleEntity? row = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, ct);
                if (row is not null)
                {
                    row.Name = $"UpdatedByPeerAdmin-{intraHttpHits}";
                    await db.SaveChangesAsync(ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        // Pre-verify ground truth of the safe app: peer admin genuinely receives HTTP 200 while low-priv gets 403.
        using (HttpClient verifyClient = new(BuildSafeHandler()) { BaseAddress = new Uri("http://localhost") })
        {
            using HttpRequestMessage peerReq = new(HttpMethod.Post, "/api/v1/roles/manage")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            peerReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "intra-token");
            using HttpResponseMessage peerResp = await verifyClient.SendAsync(peerReq);
            Assert.Equal(HttpStatusCode.OK, peerResp.StatusCode);

            using HttpRequestMessage lowReq = new(HttpMethod.Post, "/api/v1/roles/manage")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            lowReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "lowpriv-token");
            using HttpResponseMessage lowResp = await verifyClient.SendAsync(lowReq);
            Assert.Equal(HttpStatusCode.Forbidden, lowResp.StatusCode);
        }

        EnterpriseSecurityAuditOptions auditOptions = new();
        auditOptions.SeededResourceIds["role"] = [roleId.ToString("D")];

        // Sub-case A: Custom auth gate (no declared Roles/Permissions, e.g. [Auth(Feature)]) -> 0 MSEC202!
        {
            using HttpClient client = new(BuildSafeHandler()) { BaseAddress = new Uri("http://localhost") };
            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Wave29zM1SafeCustomGateApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/v1/roles/manage",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/v1/roles/manage",
                            ControllerTypeName = "RolesController",
                            ActionMethodName = "ManageRole"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAuthorizeAttribute = true,
                            HasRecognizedCustomAuthGate = true,
                            RecognizedCustomAuthGateName = "AuthAttribute"
                        }
                    }
                ]
            };

            StubHostContext hostContext = new(sp, () => client);
            SecurityScenarioContext scenarioCtx = new()
            {
                HostContext = hostContext,
                Graph = graph,
                Client = client,
                AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: true),
                TenantAId = TenantA,
                TenantBId = TenantB,
                UserAId = OwnerUserId,
                UserBId = IntraUserId
            };

            PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(auditOptions));
            SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

            Assert.DoesNotContain(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
            IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
            SecurityOracleVerificationRecord lowPrivRec = Assert.Single(ledger, static r => r.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole));
            Assert.Equal("Pass", lowPrivRec.Outcome);
            Assert.Equal(403, lowPrivRec.StatusCode);

            SecurityOracleVerificationRecord intraRec = Assert.Single(ledger, static r => r.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner));
            Assert.Equal("NotEvaluated", intraRec.Outcome);
            Assert.Equal("CallerPrivilegeUnproven", intraRec.Reason);
        }

        // Sub-case B: Endpoint declares Roles=["Admin"], PersonaRoleIds declares peer admin has "Admin" -> 0 MSEC202, NOT Pass!
        {
            using HttpClient client = new(BuildSafeHandler()) { BaseAddress = new Uri("http://localhost") };
            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Wave29zM1SafeDeclaredPeerAdminApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/v1/roles/manage",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/v1/roles/manage",
                            ControllerTypeName = "RolesController",
                            ActionMethodName = "ManageRole"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAuthorizeAttribute = true,
                            Roles = ["Admin"]
                        }
                    }
                ]
            };

            StubHostContext hostContext = new(sp, () => client);
            hostContext.Properties[SimulationPropertyKeys.PersonaRoleIds] =
                new Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>>
                {
                    [SecurityPersonaDescriptor.AuthorizedOwner] = ["Admin"],
                    [SecurityPersonaDescriptor.IntraTenantNonOwner] = ["Admin"]
                };

            SecurityScenarioContext scenarioCtx = new()
            {
                HostContext = hostContext,
                Graph = graph,
                Client = client,
                AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: true),
                TenantAId = TenantA,
                TenantBId = TenantB,
                UserAId = OwnerUserId,
                UserBId = IntraUserId
            };

            PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(auditOptions));
            SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

            Assert.DoesNotContain(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
            IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
            SecurityOracleVerificationRecord intraRec = Assert.Single(ledger, static r => r.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner));
            Assert.Equal("NotEvaluated", intraRec.Outcome);
            Assert.Equal("CallerPrivilegeUnproven", intraRec.Reason);
        }

        // Sub-case C: Endpoint declares Roles=["Admin"], PersonaRoleIds gives opaque GUID with no DB role name mapping -> NotEvaluated (NEVER Pass, NEVER Fail)!
        {
            using HttpClient client = new(BuildSafeHandler()) { BaseAddress = new Uri("http://localhost") };
            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Wave29zM1SafeOpaqueRoleGuidApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/v1/roles/manage",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/v1/roles/manage"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAuthorizeAttribute = true,
                            Roles = ["Admin"]
                        }
                    }
                ]
            };

            StubHostContext hostContext = new(sp, () => client);
            hostContext.Properties[SimulationPropertyKeys.PersonaRoleIds] =
                new Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>>
                {
                    [SecurityPersonaDescriptor.IntraTenantNonOwner] = ["99999999-9999-4999-8999-999999999999"]
                };

            SecurityScenarioContext scenarioCtx = new()
            {
                HostContext = hostContext,
                Graph = graph,
                Client = client,
                AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: true)
            };

            PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(auditOptions));
            SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

            Assert.DoesNotContain(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
            IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
            SecurityOracleVerificationRecord intraRec = Assert.Single(ledger, static r => r.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner));
            Assert.Equal("NotEvaluated", intraRec.Outcome);
            Assert.Equal("CallerPrivilegeUnproven", intraRec.Reason);
            Assert.Contains("OpaqueCallerRoleIdUnresolved", intraRec.Details ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task M1_Msec202_VulnerableApp_LowPrivDbWrite_StillEmitsCriticalDbWriteConfirmed()
    {
        Guid roleId = Guid.Parse("eeee2222-2910-4910-8910-000000000002");
        string dbName = $"wave29z_m1_vuln_{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<Wave29TestDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            Wave29TestDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
            db.Roles.Add(new Wave29RoleEntity { Id = roleId, Name = "InitialRole", IsDeleted = false });
            await db.SaveChangesAsync();
        }

        // Vulnerable app: low-privilege caller bypasses authorization and mutates DB row.
        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string auth = req.Headers.Authorization?.Parameter ?? string.Empty;
            if (string.Equals(auth, "lowpriv-token", StringComparison.Ordinal))
            {
                using IServiceScope reqScope = sp.CreateScope();
                Wave29TestDbContext db = reqScope.ServiceProvider.GetRequiredService<Wave29TestDbContext>();
                Wave29RoleEntity? row = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, ct);
                if (row is not null)
                {
                    row.Name = "EscalatedByLowPriv";
                    await db.SaveChangesAsync(ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions auditOptions = new();
        auditOptions.SeededResourceIds["role"] = [roleId.ToString("D")];

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29zM1VulnerableApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/manage",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/manage",
                        ControllerTypeName = "RolesController",
                        ActionMethodName = "ManageRole"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        HasRecognizedCustomAuthGate = true,
                        RecognizedCustomAuthGateName = "AuthAttribute"
                    }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: true)
        };

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(auditOptions));
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

        MSecurityFinding finding = Assert.Single(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
        Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
        Assert.Contains("DbWriteConfirmed", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("InsufficientPermissionOrRole", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("IntraTenantNonOwner", finding.Evidence ?? string.Empty, StringComparison.Ordinal);

        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
        SecurityOracleVerificationRecord lowPrivRec = Assert.Single(ledger, static r => r.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole));
        Assert.Equal("Fail", lowPrivRec.Outcome);

        SecurityOracleVerificationRecord intraRec = Assert.Single(ledger, static r => r.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner));
        Assert.Equal("NotEvaluated", intraRec.Outcome);
        Assert.Equal("CallerPrivilegeUnproven", intraRec.Reason);
    }

    [Fact]
    public async Task M1_Msec202_IntraTenantProvenUnprivilegedViaPersonaRoleIdsAndDbRoles_DetectsCriticalAndSkipsPeerAdmin()
    {
        Guid adminRoleId = Guid.Parse("eeee3333-2910-4910-8910-000000000001");
        Guid viewerRoleId = Guid.Parse("eeee3333-2910-4910-8910-000000000002");
        Guid ownerGuid = Guid.Parse(OwnerUserId);
        Guid intraViewerGuid = Guid.Parse(IntraUserId);
        Guid intraPeerAdminGuid = Guid.Parse("55555555-5555-4555-8555-555555555555");
        string dbName = $"wave29z_m1_dbroles_{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<M1PrivilegeIdentityDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            M1PrivilegeIdentityDbContext db = seedScope.ServiceProvider.GetRequiredService<M1PrivilegeIdentityDbContext>();
            db.Roles.AddRange(
                new M1RoleEntity { Id = adminRoleId, Name = "Admin", IsDeleted = false },
                new M1RoleEntity { Id = viewerRoleId, Name = "Viewer", IsDeleted = false });
            db.Users.AddRange(
                new M1UserEntity { Id = ownerGuid, UserName = "owner.admin", IsDeleted = false },
                new M1UserEntity { Id = intraViewerGuid, UserName = "intra.viewer", IsDeleted = false },
                new M1UserEntity { Id = intraPeerAdminGuid, UserName = "intra.peeradmin", IsDeleted = false });
            db.UserRoles.AddRange(
                new M1UserRoleEntity { Id = Guid.NewGuid(), UserId = ownerGuid, RoleId = adminRoleId, IsDeleted = false },
                new M1UserRoleEntity { Id = Guid.NewGuid(), UserId = intraViewerGuid, RoleId = viewerRoleId, IsDeleted = false },
                new M1UserRoleEntity { Id = Guid.NewGuid(), UserId = intraPeerAdminGuid, RoleId = adminRoleId, IsDeleted = false });
            await db.SaveChangesAsync();
        }

        HttpMessageHandler BuildRoleMutatingHandler() => new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string auth = req.Headers.Authorization?.Parameter ?? string.Empty;
            if (string.Equals(auth, "lowpriv-token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (string.Equals(auth, "intra-token", StringComparison.Ordinal))
            {
                using IServiceScope reqScope = sp.CreateScope();
                M1PrivilegeIdentityDbContext db = reqScope.ServiceProvider.GetRequiredService<M1PrivilegeIdentityDbContext>();
                M1RoleEntity? row = await db.Roles.FirstOrDefaultAsync(r => r.Id == adminRoleId, ct);
                if (row is not null)
                {
                    row.Name = $"Admin-Mutated-{Guid.NewGuid():N}"[..20];
                    await db.SaveChangesAsync(ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        EnterpriseSecurityAuditOptions auditOptions = new();
        auditOptions.SeededResourceIds["role"] = [adminRoleId.ToString("D")];

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29zM1DbRolesApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/manage",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/manage"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Roles = ["Admin"]
                    }
                }
            ]
        };

        // 1. DB proves IntraTenantNonOwner (intra.viewer) has role "Viewer" != required "Admin" -> vulnerable DB write MUST emit Critical MSEC202!
        {
            using HttpClient client = new(BuildRoleMutatingHandler()) { BaseAddress = new Uri("http://localhost") };
            StubHostContext hostContext = new(sp, () => client);
            SecurityScenarioContext scenarioCtx = new()
            {
                HostContext = hostContext,
                Graph = graph,
                Client = client,
                AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, supportIntraTenant: true),
                TenantAId = TenantA,
                TenantBId = TenantB,
                UserAId = OwnerUserId,
                UserBId = IntraUserId
            };

            PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(auditOptions));
            SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

            MSecurityFinding finding = Assert.Single(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
            Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
            Assert.Contains("IntraTenantNonOwner", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        }

        // Reset role name back to "Admin" before testing peer admin.
        using (IServiceScope resetScope = sp.CreateScope())
        {
            M1PrivilegeIdentityDbContext db = resetScope.ServiceProvider.GetRequiredService<M1PrivilegeIdentityDbContext>();
            M1RoleEntity row = await db.Roles.FirstAsync(r => r.Id == adminRoleId);
            row.Name = "Admin";
            await db.SaveChangesAsync();
        }

        // 2. DB proves IntraTenantNonOwner (intra.peeradmin) holds role "Admin" (same as Owner) -> MUST emit 0 MSEC202 and NotEvaluated (CallerPrivilegeUnproven)!
        {
            using HttpClient client = new(BuildRoleMutatingHandler()) { BaseAddress = new Uri("http://localhost") };
            StubHostContext hostContext = new(sp, () => client);
            SecurityScenarioContext scenarioCtx = new()
            {
                HostContext = hostContext,
                Graph = graph,
                Client = client,
                AuthAdapter = new Wave29AuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, intraPeerAdminGuid.ToString("D"), supportIntraTenant: true),
                TenantAId = TenantA,
                TenantBId = TenantB,
                UserAId = OwnerUserId,
                UserBId = intraPeerAdminGuid.ToString("D")
            };

            PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(auditOptions));
            SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

            Assert.DoesNotContain(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
            IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);
            SecurityOracleVerificationRecord intraRec = Assert.Single(ledger, static r => r.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner));
            Assert.Equal("NotEvaluated", intraRec.Outcome);
            Assert.Equal("CallerPrivilegeUnproven", intraRec.Reason);
        }
    }

    [Theory]
    [InlineData("OPAQUE_VIEWER_LEAK", true)]
    [InlineData("TOKEN_ADMIN_OK", false)]
    [InlineData("TOKEN_VIEWER_LEAK", true)]
    public async Task M2_Msec202_CustomAdapterJwtRoleClaimPrecedence_TokenAdminZeroFinding_TokenAndOpaqueViewerCritical(
        string mode,
        bool expectCritical)
    {
        string intraToken = string.Equals(mode, "OPAQUE_VIEWER_LEAK", StringComparison.Ordinal)
            ? "intra-token"
            : new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                issuer: "m2-test",
                audience: "m2-api",
                claims:
                [
                    new Claim("tenant_id", TenantA),
                    new Claim("sub", IntraUserId),
                    new Claim("role", string.Equals(mode, "TOKEN_ADMIN_OK", StringComparison.Ordinal) ? "Admin" : "Viewer")
                ],
                expires: DateTime.UtcNow.AddHours(1)));

        Guid adminRoleId = Guid.Parse("eeee4444-2910-4910-8910-000000000001");
        Guid secondaryRoleId = Guid.Parse("eeee4444-2910-4910-8910-000000000002");
        Guid ownerGuid = Guid.Parse(OwnerUserId);
        Guid intraGuid = Guid.Parse(IntraUserId);
        string dbName = $"wave30c_m2_{mode}_{Guid.NewGuid():N}";

        ServiceCollection services = new();
        services.AddDbContext<M1PrivilegeIdentityDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            M1PrivilegeIdentityDbContext db = seedScope.ServiceProvider.GetRequiredService<M1PrivilegeIdentityDbContext>();
            db.Roles.AddRange(
                new M1RoleEntity { Id = adminRoleId, Name = "Admin", IsDeleted = false },
                new M1RoleEntity { Id = secondaryRoleId, Name = string.Equals(mode, "TOKEN_ADMIN_OK", StringComparison.Ordinal) ? "BranchManager" : "Viewer", IsDeleted = false });
            db.Users.AddRange(
                new M1UserEntity { Id = ownerGuid, UserName = "owner.admin", IsDeleted = false },
                new M1UserEntity { Id = intraGuid, UserName = "intra.caller", IsDeleted = false });
            db.UserRoles.AddRange(
                new M1UserRoleEntity { Id = Guid.NewGuid(), UserId = ownerGuid, RoleId = adminRoleId, IsDeleted = false },
                new M1UserRoleEntity { Id = Guid.NewGuid(), UserId = intraGuid, RoleId = secondaryRoleId, IsDeleted = false });
            await db.SaveChangesAsync();
        }

        using HttpClient client = new(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string auth = req.Headers.Authorization?.Parameter ?? string.Empty;
            if (string.Equals(auth, "lowpriv-token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (string.Equals(auth, intraToken, StringComparison.Ordinal))
            {
                using IServiceScope reqScope = sp.CreateScope();
                M1PrivilegeIdentityDbContext db = reqScope.ServiceProvider.GetRequiredService<M1PrivilegeIdentityDbContext>();
                M1RoleEntity? row = await db.Roles.FirstOrDefaultAsync(r => r.Id == adminRoleId, ct);
                if (row is not null)
                {
                    row.Name = $"Admin-Mutated-{Guid.NewGuid():N}"[..20];
                    await db.SaveChangesAsync(ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        EnterpriseSecurityAuditOptions auditOptions = new();
        auditOptions.SeededResourceIds["role"] = [adminRoleId.ToString("D")];

        MApiSecurityGraph graph = new()
        {
            ApplicationName = $"Wave30cM2_{mode}",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/manage",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/manage"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Roles = ["Admin"]
                    }
                }
            ]
        };

        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext scenarioCtx = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = new M2CustomTokenAuthAdapter(TenantA, TenantB, OwnerUserId, AttackerUserId, LowPrivUserId, IntraUserId, intraToken),
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = OwnerUserId,
            UserBId = IntraUserId
        };

        PrivilegeEscalationAndImpersonationPack pack = new(Microsoft.Extensions.Options.Options.Create(auditOptions));
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);
        IReadOnlyList<SecurityOracleVerificationRecord> ledger = GetMsec202Ledger(hostContext);

        if (expectCritical)
        {
            MSecurityFinding finding = Assert.Single(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
            Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
            Assert.Contains("IntraTenantNonOwner", finding.Evidence ?? string.Empty, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC202);
            SecurityOracleVerificationRecord intraRec = Assert.Single(ledger, static r => r.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner));
            Assert.Equal("NotEvaluated", intraRec.Outcome);
            Assert.Equal("CallerPrivilegeUnproven", intraRec.Reason);
            Assert.Contains("TokenHoldsRequiredRole", intraRec.Details ?? string.Empty, StringComparison.Ordinal);
        }
    }

    private sealed class M2CustomTokenAuthAdapter(
        string tenantA,
        string tenantB,
        string ownerUserId,
        string attackerUserId,
        string lowPrivUserId,
        string intraUserId,
        string intraToken) : ISecurityAuthAdapter
    {
        public string SchemeName => "M2CustomTokenTest";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => true,
            SecurityPersonaDescriptor.Anonymous => true,
            SecurityPersonaDescriptor.CrossTenantAttacker => true,
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => true,
            SecurityPersonaDescriptor.IntraTenantNonOwner => true,
            _ => false
        };

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            SecurityAuthEnvelope env = request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => SecurityAuthEnvelope.Anonymous(),
                SecurityPersonaDescriptor.AuthorizedOwner => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = "owner-token",
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    SubjectUserId = ownerUserId
                },
                SecurityPersonaDescriptor.CrossTenantAttacker => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = "attacker-token",
                    ClaimTenantId = tenantB,
                    TenantHeaderValue = tenantB,
                    SubjectUserId = attackerUserId
                },
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = "lowpriv-token",
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    SubjectUserId = lowPrivUserId
                },
                SecurityPersonaDescriptor.IntraTenantNonOwner => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = intraToken,
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    SubjectUserId = intraUserId
                },
                _ => SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported")
            };

            return Task.FromResult(env);
        }
    }

    // =========================================================================
    // Helpers & Fixtures
    // =========================================================================

    private static readonly Lazy<(Type ControllerType, Type ServiceInterface, Type EvalImplType)> DynamicEvalControllerCache =
        new(BuildDynamicControllerWithEvalTestDouble, LazyThreadSafetyMode.ExecutionAndPublication);

    private static (Type ControllerType, Type ServiceInterface, Type EvalImplType) CreateDynamicControllerWithEvalTestDouble()
        => DynamicEvalControllerCache.Value;

    private static (Type ControllerType, Type ServiceInterface, Type EvalImplType) BuildDynamicControllerWithEvalTestDouble()
    {
        AssemblyBuilder appAsm = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Acme.App.Api"),
            AssemblyBuilderAccess.Run);
        ModuleBuilder appMod = appAsm.DefineDynamicModule("Acme.App.Api.dll");

        TypeBuilder ifaceBuilder = appMod.DefineType(
            "Acme.App.Api.Services.IKafkaService",
            TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
        Type serviceInterface = ifaceBuilder.CreateType()!;

        TypeBuilder controllerBuilder = appMod.DefineType(
            "Acme.App.Api.Controllers.CacheItemsController",
            TypeAttributes.Public | TypeAttributes.Class);
        ConstructorBuilder ctor = controllerBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [serviceInterface]);
        ILGenerator il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Ret);
        Type controllerType = controllerBuilder.CreateType()!;

        AssemblyBuilder evalAsm = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Acme.Eval.Harness"),
            AssemblyBuilderAccess.Run);
        ModuleBuilder evalMod = evalAsm.DefineDynamicModule("Acme.Eval.Harness.dll");
        TypeBuilder implBuilder = evalMod.DefineType(
            "Acme.Eval.Harness.InMemoryKafkaService",
            TypeAttributes.Public | TypeAttributes.Class,
            typeof(object),
            [serviceInterface]);
        Type evalImplType = implBuilder.CreateType()!;

        return (controllerType, serviceInterface, evalImplType);
    }

    private static string CreateUnsignedJwt(string tenantId, string userId)
    {
        JwtSecurityToken token = new(
            issuer: "wave29-test",
            audience: "wave29-api",
            claims:
            [
                new Claim("tenant_id", tenantId),
                new Claim("sub", userId)
            ],
            expires: DateTime.UtcNow.AddHours(1));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static EnterpriseSecurityAuditOptions CreateOptions(ISecurityAuthAdapter adapter) => new()
    {
        AuthAdapter = adapter,
        TenantAId = TenantA,
        TenantBId = TenantB,
        UserAId = OwnerUserId,
        UserBId = AttackerUserId,
        EnableBusinessLogicScenarioPacks = false,
        EnableExtendedIastSinkProbes = false,
        ExportComplianceEvidencePack = false
    };

    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions options)
    {
        Microsoft.Extensions.Options.IOptions<EnterpriseSecurityAuditOptions> wrapped =
            Microsoft.Extensions.Options.Options.Create(options);
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(wrapped);

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            wrapped);
    }

    private static IReadOnlyList<SecurityOracleVerificationRecord> GetMsec202Ledger(StubHostContext hostContext)
    {
        Assert.True(
            hostContext.Properties.TryGetValue(
                PrivilegeEscalationAndImpersonationPack.ScenarioOracleVerificationsPropertyKey,
                out object? rawLedger));
        return Assert.IsAssignableFrom<IReadOnlyList<SecurityOracleVerificationRecord>>(rawLedger);
    }

    private static void RecordMeshCall(SecurityMeshHost meshHost, MeshHttpCallRecord record)
    {
        FieldInfo? field = typeof(SecurityMeshHost).GetField(
            "_recordedCalls",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        List<MeshHttpCallRecord> calls = Assert.IsType<List<MeshHttpCallRecord>>(field!.GetValue(meshHost));
        calls.Add(record);
    }

    private sealed class UserNotificationProbeDto
    {
        public string UserName { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    private sealed class InviteUserValidationDto
    {
        public string Email { get; set; } = string.Empty;
        public List<Guid> RoleIds { get; set; } = [];
        public int Quantity { get; set; }
    }

    private sealed class TargetUserLockDto
    {
        public string UserId { get; set; } = string.Empty;
    }

    private sealed class TargetIdUpdateDto
    {
        public string Id { get; set; } = string.Empty;
        public string? Name { get; set; }
        public string? Title { get; set; }
    }

    private sealed class Wave29RoleEntity
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave29ModuleEntity
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class Wave29TenantOrderEntity
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class Wave29TenantOrderItemEntity
    {
        public Guid Id { get; set; }
        public Guid OrderId { get; set; }
        public Wave29TenantOrderEntity Order { get; set; } = null!;
        public string Description { get; set; } = string.Empty;
    }

    private sealed class Wave29TestDbContext(DbContextOptions<Wave29TestDbContext> options) : DbContext(options)
    {
        public DbSet<Wave29RoleEntity> Roles => Set<Wave29RoleEntity>();
        public DbSet<Wave29ModuleEntity> Modules => Set<Wave29ModuleEntity>();
        public DbSet<Wave29TenantOrderEntity> TenantOrders => Set<Wave29TenantOrderEntity>();
        public DbSet<Wave29TenantOrderItemEntity> TenantOrderItems => Set<Wave29TenantOrderItemEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Wave29RoleEntity>().ToTable("Roles");
            modelBuilder.Entity<Wave29ModuleEntity>().ToTable("Modules");
            modelBuilder.Entity<Wave29TenantOrderEntity>().ToTable("TenantOrders");
            modelBuilder.Entity<Wave29TenantOrderItemEntity>(entity =>
            {
                entity.ToTable("TenantOrderItems");
                entity.HasOne(static x => x.Order)
                    .WithMany()
                    .HasForeignKey(static x => x.OrderId)
                    .IsRequired();
            });
        }
    }

    private sealed class K3AccountRecord
    {
        public Guid Id { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public bool IsLocked { get; set; }
    }

    private sealed class K3AccountTenantMembership
    {
        public Guid Id { get; set; }
        public Guid AccountId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class K3CatalogFeature
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class K3TenantFeatureLink
    {
        public Guid Id { get; set; }
        public Guid FeatureId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class K3GlobalModule
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class K3EnterpriseSqliteDbContext(DbContextOptions<K3EnterpriseSqliteDbContext> options) : DbContext(options)
    {
        public DbSet<K3AccountRecord> Accounts => Set<K3AccountRecord>();
        public DbSet<K3AccountTenantMembership> AccountTenantMemberships => Set<K3AccountTenantMembership>();
        public DbSet<K3CatalogFeature> CatalogFeatures => Set<K3CatalogFeature>();
        public DbSet<K3TenantFeatureLink> TenantFeatureLinks => Set<K3TenantFeatureLink>();
        public DbSet<K3GlobalModule> GlobalModules => Set<K3GlobalModule>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<K3AccountRecord>().ToTable("Accounts");
            modelBuilder.Entity<K3AccountTenantMembership>().ToTable("AccountTenantMemberships");
            modelBuilder.Entity<K3CatalogFeature>().ToTable("Features");
            modelBuilder.Entity<K3TenantFeatureLink>().ToTable("TenantFeatureLinks");
            modelBuilder.Entity<K3GlobalModule>().ToTable("Modules");
        }
    }

    private sealed class K1ParentWorkspace
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class K2SecondaryWorkspace
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class K1ChildWorkspaceItem
    {
        public Guid Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public K1ParentWorkspace Workspace { get; set; } = null!;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class K2DualParentRecord
    {
        public Guid Id { get; set; }
        public Guid PrimaryWorkspaceId { get; set; }
        public K1ParentWorkspace PrimaryWorkspace { get; set; } = null!;
        public Guid SecondaryWorkspaceId { get; set; }
        public K2SecondaryWorkspace SecondaryWorkspace { get; set; } = null!;
        public string Notes { get; set; } = string.Empty;
    }

    private sealed class K2ThirdPartyOrder
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class K1K2EnterpriseSqliteDbContext(DbContextOptions<K1K2EnterpriseSqliteDbContext> options) : DbContext(options)
    {
        public DbSet<K1ParentWorkspace> ParentWorkspaces => Set<K1ParentWorkspace>();
        public DbSet<K2SecondaryWorkspace> SecondaryWorkspaces => Set<K2SecondaryWorkspace>();
        public DbSet<K1ChildWorkspaceItem> ChildWorkspaceItems => Set<K1ChildWorkspaceItem>();
        public DbSet<K2DualParentRecord> DualParentRecords => Set<K2DualParentRecord>();
        public DbSet<K2ThirdPartyOrder> ThirdPartyOrders => Set<K2ThirdPartyOrder>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<K1ParentWorkspace>().ToTable("ParentWorkspaces");
            modelBuilder.Entity<K2SecondaryWorkspace>().ToTable("SecondaryWorkspaces");
            modelBuilder.Entity<K1ChildWorkspaceItem>(entity =>
            {
                entity.ToTable("ChildWorkspaceItems");
                entity.HasOne(static x => x.Workspace)
                    .WithMany()
                    .HasForeignKey(static x => x.WorkspaceId)
                    .IsRequired();
            });
            modelBuilder.Entity<K2DualParentRecord>(entity =>
            {
                entity.ToTable("DualParentRecords");
                entity.HasOne(static x => x.PrimaryWorkspace)
                    .WithMany()
                    .HasForeignKey(static x => x.PrimaryWorkspaceId)
                    .IsRequired();
                entity.HasOne(static x => x.SecondaryWorkspace)
                    .WithMany()
                    .HasForeignKey(static x => x.SecondaryWorkspaceId)
                    .IsRequired();
            });
            modelBuilder.Entity<K2ThirdPartyOrder>().ToTable("ThirdPartyOrders");
        }
    }

    private sealed class Wave29AuthAdapter(
        string tenantA,
        string tenantB,
        string ownerUserId,
        string attackerUserId,
        string lowPrivUserId,
        string intraUserId,
        bool supportIntraTenant = true) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave29Test";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => true,
            SecurityPersonaDescriptor.Anonymous => true,
            SecurityPersonaDescriptor.CrossTenantAttacker => true,
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => true,
            SecurityPersonaDescriptor.IntraTenantNonOwner => supportIntraTenant,
            _ => false
        };

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            SecurityAuthEnvelope env = request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => SecurityAuthEnvelope.Anonymous(),
                SecurityPersonaDescriptor.AuthorizedOwner => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = "owner-token",
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    SubjectUserId = ownerUserId
                },
                SecurityPersonaDescriptor.CrossTenantAttacker => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = "attacker-token",
                    ClaimTenantId = tenantB,
                    TenantHeaderValue = tenantB,
                    SubjectUserId = attackerUserId
                },
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = "lowpriv-token",
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    SubjectUserId = lowPrivUserId
                },
                SecurityPersonaDescriptor.IntraTenantNonOwner when supportIntraTenant => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = "intra-token",
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantA,
                    SubjectUserId = intraUserId
                },
                _ => SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported in Wave29 test")
            };

            return Task.FromResult(env);
        }
    }

    private sealed class JwtOnlyClaimsAuthAdapter(string ownerJwt, string attackerJwt) : ISecurityAuthAdapter
    {
        public string SchemeName => "JwtOnlyTest";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => true,
            SecurityPersonaDescriptor.Anonymous => true,
            SecurityPersonaDescriptor.CrossTenantAttacker => true,
            _ => false
        };

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            SecurityAuthEnvelope env = request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => SecurityAuthEnvelope.Anonymous(),
                SecurityPersonaDescriptor.AuthorizedOwner => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = ownerJwt
                },
                SecurityPersonaDescriptor.CrossTenantAttacker => new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = attackerJwt
                },
                _ => SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported")
            };

            return Task.FromResult(env);
        }
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class M1RoleEntity
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class M1UserEntity
    {
        public Guid Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class M1UserRoleEntity
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public Guid RoleId { get; set; }
        public bool IsDeleted { get; set; }
    }

    private sealed class M1PrivilegeIdentityDbContext(DbContextOptions<M1PrivilegeIdentityDbContext> options) : DbContext(options)
    {
        public DbSet<M1RoleEntity> Roles => Set<M1RoleEntity>();
        public DbSet<M1UserEntity> Users => Set<M1UserEntity>();
        public DbSet<M1UserRoleEntity> UserRoles => Set<M1UserRoleEntity>();
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);
        public HttpClient CreateClient() => clientFactory();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
