using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave27ScopeEnvelopeAndPackTests
{
    private const string TenantA = "TENANT-A";
    private const string TenantB = "TENANT-B";
    private const string OwnerUserId = "11111111-1111-4111-8111-111111111111";
    private const string AttackerUserId = "22222222-2222-4222-8222-222222222222";
    private const string LowPrivUserId = "33333333-3333-4333-8333-333333333333";
    private const string IntraUserId = "44444444-4444-4444-8444-444444444444";

    // -------------------------------------------------------------------------
    // M1: Root-Provider Scoped ILicenseGuard Resolution with ValidateScopes=true
    // -------------------------------------------------------------------------

    [Fact]
    public async Task M1_ScopedILicenseGuard_WithValidateScopesTrue_ResolvesLicenseGateAndPluginCleanly()
    {
        ServiceCollection services = new();
        services.AddScoped<ILicenseGuard>(_ => new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
            LicenseTier.Enterprise,
            features: [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit],
            state: new LicenseState { Tier = LicenseTier.Enterprise, IsValid = true }));
        services.AddMuonroiSecurityTestingEnterprise(o =>
        {
            o.ExportComplianceEvidencePack = false;
            o.EnableBusinessLogicScenarioPacks = false;
            o.EnableExtendedIastSinkProbes = false;
        });

        await using ServiceProvider sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        ISecurityEnterpriseLicenseGate gate = sp.GetRequiredService<ISecurityEnterpriseLicenseGate>();
        Assert.True(gate.IsLicensed());
        Assert.Null(Record.Exception(() => gate.EnsureLicensed()));

        ISecuritySuiteEnterprisePlugin plugin = sp.GetRequiredService<ISecuritySuiteEnterprisePlugin>();
        StubHostContext hostContext = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new() { ApplicationName = "Wave27ValidateScopesApp" };
        MSecurityEnterpriseRunResult result = await plugin.ExecuteEnterpriseAuditAsync(hostContext, graph);

        Assert.NotNull(result);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task M1_ScopedFreeILicenseGuard_WithValidateScopesTrue_ThrowsLicenseExceptionNotScopeViolation()
    {
        ServiceCollection services = new();
        services.AddScoped<ILicenseGuard>(_ => new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
            LicenseTier.Free,
            features: []));
        services.AddMuonroiSecurityTestingEnterprise(o => o.ExportComplianceEvidencePack = false);

        await using ServiceProvider sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        ISecuritySuiteEnterprisePlugin plugin = sp.GetRequiredService<ISecuritySuiteEnterprisePlugin>();
        StubHostContext hostContext = new(sp, () => new HttpClient());
        MApiSecurityGraph graph = new() { ApplicationName = "Wave27UnlicensedScopedApp" };

        // Must throw SecurityTestingLicenseException (not InvalidOperationException from root-provider scoped resolution).
        await Assert.ThrowsAsync<SecurityTestingLicenseException>(
            () => plugin.ExecuteEnterpriseAuditAsync(hostContext, graph));
    }

    [Fact]
    public async Task M1_MinimalServiceProviderWithoutScopeFactory_FallsBackToDirectLicenseGuardResolution()
    {
        ServiceCollection pluginServices = new();
        pluginServices.AddMuonroiSecurityTestingEnterprise(o =>
        {
            o.ExportComplianceEvidencePack = false;
            o.EnableBusinessLogicScenarioPacks = false;
            o.EnableExtendedIastSinkProbes = false;
        });
        await using ServiceProvider pluginSp = pluginServices.BuildServiceProvider();
        ISecuritySuiteEnterprisePlugin plugin = pluginSp.GetRequiredService<ISecuritySuiteEnterprisePlugin>();

        // Minimal IServiceProvider without IServiceScopeFactory: fallback resolves ILicenseGuard directly.
        ILicenseGuard freeGuard = new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
            LicenseTier.Free,
            features: []);
        MinimalLicenseOnlyServiceProvider minimalSp = new(freeGuard);
        StubHostContext hostContext = new(minimalSp, () => new HttpClient());
        MApiSecurityGraph graph = new() { ApplicationName = "Wave27MinimalContainerApp" };

        SecurityTestingLicenseException ex = await Assert.ThrowsAsync<SecurityTestingLicenseException>(
            () => plugin.ExecuteEnterpriseAuditAsync(hostContext, graph));
        Assert.Contains("Free", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // M2a: Generalized Auth-Plumbing Peer RPC Filter
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("VerifyAdminFeature", true)]
    [InlineData("http://auth.internal/Auth.AuthGrpc/VerifyAdminFeature", true)]
    [InlineData("CheckUserPermission", true)]
    [InlineData("ValidateAccessToken", true)]
    [InlineData("VerifyTenantAccess", true)]
    [InlineData("AuthorizeRole", true)]
    [InlineData("CheckSessionClaim", true)]
    [InlineData("verify-admin-feature", true)]
    [InlineData("VerifyToken", true)]
    [InlineData("CreateRole", false)]
    [InlineData("AssignRole", false)]
    [InlineData("ResetCredential", false)]
    [InlineData("AuthorizePayment", false)]
    [InlineData("ValidateOrder", false)]
    [InlineData("CheckInventory", false)]
    public void M2a_IsAuthPlumbingPeerCall_FiltersGenericAuthPlumbingWithoutExcludingBusinessRpcs(
        string rpcNameOrUri,
        bool expectedIsAuthPlumbing)
    {
        bool actual = StatefulCrudAttackRunner.IsAuthPlumbingPeerCall(rpcNameOrUri);
        Assert.Equal(expectedIsAuthPlumbing, actual);
    }

    // -------------------------------------------------------------------------
    // M2b: Wrapper-Envelope Empty-Array Classification & Nested Error Envelopes
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"id":"bf37db32-1111-4111-8111-111111111111","utcTime":"2026-12-23T00:00:00Z","source":0,"status":"","errorCode":"","message":"OK","isSuccess":true,"data":[],"options":""}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"id":"bf37db32-1111-4111-8111-111111111111","utcTime":"2026-12-23T00:00:00Z","source":0,"isSuccess":true,"data":null,"options":""}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"id":"bf37db32-1111-4111-8111-111111111111","utcTime":"2026-12-23T00:00:00Z","isSuccess":true,"data":{}}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"id":"bf37db32-1111-4111-8111-111111111111","isSuccess":true,"data":""}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"id":"corr-1","traceId":"t-1","result":[]}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"id":"corr-1","timestamp":"2026-12-23T00:00:00Z","items":[]}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"id":"corr-1","value":null}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"id":"corr-1","payload":{}}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"isSuccess":true,"data":{"isSuccess":false,"message":"RoleNotFound"}}""", ResponseDataState.EmptyOrNull)]
    [InlineData("""{"id":"bf37db32-1111-4111-8111-111111111111","utcTime":"2026-12-23T00:00:00Z","source":0,"isSuccess":true,"data":[{"id":"ent-1","name":"Alpha"}],"options":""}""", ResponseDataState.NonEmptyData)]
    [InlineData("""{"id":"ent-1","name":"Alpha"}""", ResponseDataState.NonEmptyData)]
    internal void M2b_ClassifyResponseDataState_ClassifiesRootWrapperEnvelopesSolelyByWrapperValue(
        string responseBody,
        ResponseDataState expected)
    {
        ResponseDataState actual = StatefulCrudAttackRunner.ClassifyResponseDataState(responseBody);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("""{"isSuccess":true,"data":{"isSuccess":false,"message":"RoleNotFound"}}""", "RoleNotFound")]
    [InlineData("""{"isSuccess":true,"result":{"succeeded":false,"errorCode":"ERR_FORBIDDEN","message":"Denied"}}""", "ERR_FORBIDDEN")]
    [InlineData("""{"isSuccess":false,"message":"AccessDenied"}""", "AccessDenied")]
    public void M2b_TryDetectStructuredErrorEnvelope_DetectsRootAndNestedFalseSuccessEnvelopes(
        string responseBody,
        string expectedSummary)
    {
        bool detected = StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(responseBody, out string? summary);
        Assert.True(detected);
        Assert.Equal(expectedSummary, summary);
    }

    // -------------------------------------------------------------------------
    // M3: Prevent Cross-Type Entity-ID Contamination in TryResolveUpsertTargetEntityId
    // -------------------------------------------------------------------------

    [Fact]
    public void M3_TryResolveUpsertTargetEntityId_DoesNotInjectUserIdIntoRoleId_AndResolvesMatchingRoleId()
    {
        const string seededUserId = "eeeeeeee-1111-4111-8111-111111111111";
        const string seededRoleId = "rrrrrrrr-2222-4222-8222-222222222222";

        MApiSecurityEndpointNode roleUpsertEndpoint = new()
        {
            EndpointId = "POST /api/v1/admin-roles/create-or-update-admin-role",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/admin-roles/create-or-update-admin-role"
            }
        };

        HashSet<string> protectedIds = new(StringComparer.OrdinalIgnoreCase)
        {
            OwnerUserId,
            AttackerUserId
        };

        // 1. Only userId is seeded (+ sibling override with userId on same prefix) -> MUST NOT resolve!
        Dictionary<string, string> onlyUserSeeded = new(StringComparer.OrdinalIgnoreCase)
        {
            ["userId"] = seededUserId
        };
        Dictionary<string, string> siblingWithUserId = new(StringComparer.OrdinalIgnoreCase)
        {
            ["POST /api/v1/admin-roles/assign-user"] = $$$"""{"userId":"{{{seededUserId}}}"}"""
        };

        bool resolvedWrongType = StatefulCrudAttackRunner.TryResolveUpsertTargetEntityId(
            roleUpsertEndpoint,
            idFieldName: "roleId",
            ownerBaselineResponseBody: """{"isSuccess":true,"data":true}""",
            disposableTargetEntityIds: onlyUserSeeded,
            seededIds: onlyUserSeeded,
            protectedPersonaIds: protectedIds,
            ownerBaselinePayloadOverrides: siblingWithUserId,
            successfulOwnerBodiesByEndpoint: siblingWithUserId,
            logger: null,
            out string wrongCandidate);

        Assert.False(resolvedWrongType);
        Assert.Equal(string.Empty, wrongCandidate);

        // 2. When roleId IS seeded alongside userId -> MUST return roleId (never userId)!
        Dictionary<string, string> userAndRoleSeeded = new(StringComparer.OrdinalIgnoreCase)
        {
            ["userId"] = seededUserId,
            ["roleId"] = seededRoleId
        };

        bool resolvedRightType = StatefulCrudAttackRunner.TryResolveUpsertTargetEntityId(
            roleUpsertEndpoint,
            idFieldName: "roleId",
            ownerBaselineResponseBody: """{"isSuccess":true,"data":true}""",
            disposableTargetEntityIds: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            seededIds: userAndRoleSeeded,
            protectedPersonaIds: protectedIds,
            ownerBaselinePayloadOverrides: siblingWithUserId,
            successfulOwnerBodiesByEndpoint: null,
            logger: null,
            out string rightCandidate);

        Assert.True(resolvedRightType);
        Assert.Equal(seededRoleId, rightCandidate);
    }

    [Fact]
    public void M3_TryResolveUpsertTargetEntityId_GenericIdField_RejectsUnrelatedSiblingRoleIdOnUsersPrefix()
    {
        const string roleId = "aaaaaaaa-3333-4333-8333-333333333333";
        const string userId = "bbbbbbbb-4444-4444-8444-444444444444";

        MApiSecurityEndpointNode userUpsertEndpoint = new()
        {
            EndpointId = "POST /api/v1/users/upsert",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/users/upsert"
            }
        };

        Dictionary<string, string> siblingWithRoleId = new(StringComparer.OrdinalIgnoreCase)
        {
            ["POST /api/v1/users/assign-role"] = $$$"""{"roleId":"{{{roleId}}}"}"""
        };

        bool resolvedRoleIntoUser = StatefulCrudAttackRunner.TryResolveUpsertTargetEntityId(
            userUpsertEndpoint,
            idFieldName: "id",
            ownerBaselineResponseBody: """{"isSuccess":true,"data":true}""",
            disposableTargetEntityIds: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            seededIds: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["roleId"] = roleId },
            protectedPersonaIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ownerBaselinePayloadOverrides: siblingWithRoleId,
            successfulOwnerBodiesByEndpoint: null,
            logger: null,
            out _);

        Assert.False(resolvedRoleIntoUser);

        Dictionary<string, string> siblingWithUserId = new(StringComparer.OrdinalIgnoreCase)
        {
            ["POST /api/v1/users/lock"] = $$$"""{"userId":"{{{userId}}}"}"""
        };

        bool resolvedUserIntoUser = StatefulCrudAttackRunner.TryResolveUpsertTargetEntityId(
            userUpsertEndpoint,
            idFieldName: "id",
            ownerBaselineResponseBody: """{"isSuccess":true,"data":true}""",
            disposableTargetEntityIds: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            seededIds: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            protectedPersonaIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ownerBaselinePayloadOverrides: siblingWithUserId,
            successfulOwnerBodiesByEndpoint: null,
            logger: null,
            out string matchedUserId);

        Assert.True(resolvedUserIntoUser);
        Assert.Equal(userId, matchedUserId);
    }

    // -------------------------------------------------------------------------
    // M4: Structured Error-Envelope Awareness in MSEC204 & MSEC202 Packs
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"isSuccess":false,"message":"VersionNotFound"}""")]
    [InlineData("""{"succeeded":false,"errorCode":"INVALID_STATE"}""")]
    [InlineData("""{"success":false,"message":"AlreadyPublished"}""")]
    [InlineData("""{"isSuccess":true,"data":{"isSuccess":false,"message":"VersionNotFound"}}""")]
    public async Task M4_WorkflowStateMachineSkippingPack_SuppressesFalsePositiveOnStructuredErrorEnvelopes_AndUsesGuidForIdRouteParam(
        string errorEnvelopeJson)
    {
        ConcurrentBag<string> observedUris = [];
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((req, _) =>
        {
            observedUris.Add(req.RequestUri?.AbsolutePath ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(errorEnvelopeJson, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave27WorkflowEnvelopeApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/articles/versions/{versionId}/publish",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/articles/versions/{versionId}/publish",
                        ControllerTypeName = "ArticlesController",
                        ActionMethodName = "PublishVersion"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        Wave27TestAuthAdapter adapter = new();
        SecurityScenarioContext context = new()
        {
            HostContext = new StubHostContext(sp, () => client),
            Graph = graph,
            Client = client,
            AuthAdapter = adapter,
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = OwnerUserId,
            UserBId = AttackerUserId
        };

        WorkflowStateMachineSkippingPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        Assert.Empty(result.Findings);
        Assert.Equal(1, result.ProbesExecuted);

        string sentPath = Assert.Single(observedUris);
        Assert.DoesNotContain("WORKFLOW-PROBE-", sentPath, StringComparison.OrdinalIgnoreCase);
        string[] segments = sentPath.Trim('/').Split('/');
        Assert.True(Guid.TryParse(segments[^2], out _), $"Expected synthesized GUID segment in '{sentPath}'.");
    }

    [Fact]
    public async Task M4_WorkflowStateMachineSkippingPack_PrefersSeededEntityId_AndDetectsTrueDuplicateSuccess()
    {
        const string seededVersionId = "99999999-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        ConcurrentBag<string> observedUris = [];
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((req, _) =>
        {
            observedUris.Add(req.RequestUri?.AbsolutePath ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":{"status":"Published"}}""", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave27WorkflowSeededApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/articles/versions/{versionId}/publish",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/articles/versions/{versionId}/publish",
                        ControllerTypeName = "ArticlesController",
                        ActionMethodName = "PublishVersion"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        SecurityScenarioContext context = new()
        {
            HostContext = new StubHostContext(sp, () => client),
            Graph = graph,
            Client = client,
            AuthAdapter = new Wave27TestAuthAdapter(),
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = OwnerUserId,
            UserBId = AttackerUserId,
            SeededEntityIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["versionId"] = seededVersionId
            }
        };

        WorkflowStateMachineSkippingPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        MSecurityFinding finding = Assert.Single(result.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC204);
        Assert.Equal(MSecuritySeverity.High, finding.Severity);
        Assert.Equal(2, result.ProbesExecuted);
        Assert.All(observedUris, uri => Assert.Contains(seededVersionId, uri, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task M4_PrivilegeEscalationPack_DoesNotEmitCriticalHttp2xxSuccess_OnRootOrNestedStructuredErrorEnvelopes()
    {
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            string responseBody = path switch
            {
                "/api/v1/roles/update-not-found" =>
                    """{"isSuccess":false,"message":"RoleNotFound"}""",
                "/api/v1/roles/update-nested-validation" =>
                    """{"isSuccess":true,"data":{"isSuccess":false,"message":"ValidationError"}}""",
                "/api/v1/roles/update-access-denied" =>
                    """{"isSuccess":false,"statusCode":403,"message":"AccessDenied"}""",
                "/api/v1/roles/update-nested-access-denied" =>
                    """{"isSuccess":true,"data":{"isSuccess":false,"message":"AccessDenied"}}""",
                _ => """{"isSuccess":false,"message":"Unexpected"}"""
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave27PrivilegeEnvelopeApp",
            Endpoints =
            [
                BuildPrivilegeEndpoint("POST /api/v1/roles/update-not-found", "/api/v1/roles/update-not-found"),
                BuildPrivilegeEndpoint("POST /api/v1/roles/update-nested-validation", "/api/v1/roles/update-nested-validation"),
                BuildPrivilegeEndpoint("POST /api/v1/roles/update-access-denied", "/api/v1/roles/update-access-denied"),
                BuildPrivilegeEndpoint("POST /api/v1/roles/update-nested-access-denied", "/api/v1/roles/update-nested-access-denied")
            ]
        };

        SecurityScenarioContext context = new()
        {
            HostContext = new StubHostContext(sp, () => client),
            Graph = graph,
            Client = client,
            AuthAdapter = new Wave27TestAuthAdapter(),
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = OwnerUserId,
            UserBId = AttackerUserId
        };

        PrivilegeEscalationAndImpersonationPack pack = new();
        SecurityScenarioResult result = await pack.ExecuteAsync(context);

        // Zero Critical / Http2xxSuccess false positives on ANY structured error envelope!
        Assert.DoesNotContain(result.Findings, static f => f.Severity == MSecuritySeverity.Critical);
        Assert.DoesNotContain(result.Findings, static f =>
            (f.Evidence ?? string.Empty).Contains("Verification=Http2xxSuccess", StringComparison.Ordinal));

        // Explicit authorization denial envelopes (root or nested) emit ZERO MSEC202 findings!
        Assert.DoesNotContain(result.Findings, static f => f.EndpointId == "POST /api/v1/roles/update-access-denied");
        Assert.DoesNotContain(result.Findings, static f => f.EndpointId == "POST /api/v1/roles/update-nested-access-denied");
    }

    private static MApiSecurityEndpointNode BuildPrivilegeEndpoint(string endpointId, string routeTemplate) =>
        new()
        {
            EndpointId = endpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = routeTemplate,
                ControllerTypeName = "RolesController",
                ActionMethodName = "UpdateRole"
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                RequiresTenantIsolation = true
            }
        };

    private sealed class MinimalLicenseOnlyServiceProvider(ILicenseGuard licenseGuard) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(ILicenseGuard) ? licenseGuard : null;
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class Wave27TestAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave27TestAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default) =>
            request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => Task.FromResult(SecurityAuthEnvelope.Anonymous()),
                SecurityPersonaDescriptor.AuthorizedOwner => Task.FromResult(BuildEnvelope(request.Persona, "Bearer owner-token", TenantA, OwnerUserId)),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => Task.FromResult(BuildEnvelope(request.Persona, "Bearer lowpriv-token", TenantA, LowPrivUserId)),
                SecurityPersonaDescriptor.IntraTenantNonOwner => Task.FromResult(BuildEnvelope(request.Persona, "Bearer intra-token", TenantA, IntraUserId)),
                SecurityPersonaDescriptor.CrossTenantAttacker => Task.FromResult(BuildEnvelope(request.Persona, "Bearer attacker-token", TenantB, AttackerUserId)),
                _ => Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported in Wave27TestAuth"))
            };

        private static SecurityAuthEnvelope BuildEnvelope(
            SecurityPersonaDescriptor persona,
            string authHeader,
            string tenantId,
            string userId) =>
            new()
            {
                Persona = persona,
                IsSupported = true,
                ClaimTenantId = tenantId,
                TenantHeaderValue = tenantId,
                SubjectUserId = userId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = authHeader,
                    ["X-Tenant-Code"] = tenantId
                }
            };
    }
}
