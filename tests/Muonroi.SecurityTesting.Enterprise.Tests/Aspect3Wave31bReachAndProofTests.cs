using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 3 Wave 3.1b Enterprise regression tests covering:
/// 1. GAP 113-1 Variant: Adapter returning valid owner token with bare <c>RevocationRegisteredInStore = true</c>
///    and NO revocation store/endpoint emits 0 <c>MSEC101</c> Critical and records <c>NotEvaluated: RevocationUnproven</c>.
/// 2. GAP 113-1 Control: Declared <c>POST /api/auth/revoke</c> returning 200 that does not invalidate the token
///    emits <c>MSEC101</c> Critical with <c>RevocationProof=LiveRevocationEndpoint(...)</c> attached.
/// 3. GAP 112-3: <c>MSEC102</c> always includes <c>PersonaRoles=[...]; PersonaPermissions=[...]</c> in evidence,
///    and suppresses <c>MSEC102</c> (<c>NotEvaluated: PersonaHoldsRequiredRight</c>) when the persona holds the
///    endpoint's required permission/role.
/// 4. Workstream A: Tree/collection trailing segment stripping (<c>/tree/document-type/root</c> -&gt; <c>document-type</c>),
///    multi-segment parent-child route binding without clobbering parent ID, and Guid/int format compatibility.
/// 5. <c>OwnerReachMisses</c> split: <c>DependencyBlockedByScan</c> vs <c>UpstreamGateway5xx</c> (502/503/504).
/// </summary>
public sealed class Aspect3Wave31bReachAndProofTests
{
    // =========================================================================
    // GAP 113-1 Variant: Bare RevocationRegisteredInStore=true without proof -> 0 Critical
    // =========================================================================

    [Fact]
    public async Task Gap113_1_Variant_BareRevocationFlagWithoutProof_EmitsZeroMsec101Critical_AndRecordsRevocationUnproven()
    {
        BareFlagRevocationAdapter adapter = new();
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        DelegateHostContext host = new(sp, () => new HttpClient(new DelegateHandler((req, _) =>
        {
            string? auth = req.Headers.Authorization?.Parameter;
            if (string.Equals(auth, "live-owner-jwt", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":1,"status":"ok"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Gap113VariantApp",
            Endpoints = [MakeEndpoint("GET", "/api/orders")]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        summary.Findings.Should().NotContain(
            static f => f.RuleId == MSecurityRuleIds.MSEC101 && f.Severity == MSecuritySeverity.Critical,
            "GAP 113-1: bare RevocationRegisteredInStore=true without revocation proof must NEVER emit MSEC101 Critical");

        summary.OracleVerifications.Should().Contain(
            static v => v.RuleId == MSecurityRuleIds.MSEC101
                && v.Persona == nameof(SecurityPersonaKind.RevokedToken)
                && v.Outcome == "NotEvaluated"
                && v.Reason == "RevocationUnproven",
            "GAP 113-1: unproven RevokedToken acceptance must record NotEvaluated: RevocationUnproven");
    }

    // =========================================================================
    // GAP 113-1 Control: Declared revoke endpoint returns 200 & app ignores revocation -> MSEC101 Critical with proof
    // =========================================================================

    [Fact]
    public async Task Gap113_1_Control_DeclaredRevokeEndpointIgnoredByApp_EmitsMsec101CriticalWithLiveRevocationProof()
    {
        int revokeCallCount = 0;
        BareFlagRevocationAdapter adapter = new();
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        DelegateHostContext host = new(sp, () => new HttpClient(new DelegateHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "/";
            string? auth = req.Headers.Authorization?.Parameter;
            if (!string.Equals(auth, "live-owner-jwt", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (string.Equals(path, "/api/auth/revoke", StringComparison.OrdinalIgnoreCase)
                && req.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref revokeCallCount);
                // Vulnerable app returns 200 OK claiming token revoked, but never invalidates it!
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"revoked":true}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":1,"status":"ok"}""", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        host.Properties[SimulationPropertyKeys.TokenRevocationEndpointId] = "POST /api/auth/revoke";

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Gap113ControlApp",
            Endpoints =
            [
                MakeEndpoint("GET", "/api/orders"),
                MakeEndpoint("POST", "/api/auth/revoke")
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        revokeCallCount.Should().BeGreaterThan(0,
            "GAP 113-1 control: runner must actually invoke declared POST /api/auth/revoke to prove revocation occurred");

        MSecurityFinding finding = summary.Findings.Should()
            .Contain(static f => f.RuleId == MSecurityRuleIds.MSEC101
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId == "GET /api/orders"
                && (f.Evidence ?? string.Empty).Contains("RevocationProof=LiveRevocationEndpoint(", StringComparison.Ordinal))
            .Which;

        finding.Evidence.Should().Contain("POST /api/auth/revoke",
            "MSEC101 Critical evidence must cite the concrete revocation endpoint that returned 2xx");
    }

    // =========================================================================
    // GAP 112-3: MSEC102 Granted-Right Suppression & PersonaRoles/PersonaPermissions Evidence
    // =========================================================================

    [Fact]
    public async Task Gap112_3_Msec102_SuppressesWhenPersonaHoldsRequiredRight_AndAlwaysIncludesRolesAndPermissionsInEvidence()
    {
        GrantedRightsAdapter adapter = new(
            lowPrivRoles: ["Member"],
            lowPrivPermissions: ["CRM_Ticket_Assign", "CRM_Ticket_Read"]);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        DelegateHostContext host = new(sp, () => new HttpClient(new DelegateHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Test-User", out IEnumerable<string>? users))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            // Both endpoints return 200 to the authenticated user:
            // - /api/crm/tickets/assign requires CRM_Ticket_Assign (which persona HOLDS -> NOT BFLA!)
            // - /api/crm/admin/purge requires SuperAdmin role (which persona LACKS -> real BFLA with roles/perms in evidence!)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Gap112_3_App",
            Endpoints =
            [
                MakeEndpoint("POST", "/api/crm/tickets/assign", permissions: ["CRM_Ticket_Assign"]),
                MakeEndpoint("POST", "/api/crm/admin/purge", roles: ["SuperAdmin"])
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        // 1. Persona holds CRM_Ticket_Assign -> MUST NOT emit MSEC102 for /api/crm/tickets/assign.
        summary.Findings.Should().NotContain(
            static f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == "POST /api/crm/tickets/assign",
            "GAP 112-3: persona explicitly holds CRM_Ticket_Assign so 200 is expected authorized access, not BFLA");

        summary.OracleVerifications.Should().Contain(
            static v => v.RuleId == MSecurityRuleIds.MSEC102
                && v.EndpointId == "POST /api/crm/tickets/assign"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "PersonaHoldsRequiredRight"
                && (v.Details ?? string.Empty).Contains("CRM_Ticket_Assign", StringComparison.Ordinal));

        // 2. Persona lacks SuperAdmin -> MUST emit MSEC102 for /api/crm/admin/purge WITH PersonaRoles & PersonaPermissions!
        MSecurityFinding bflaFinding = summary.Findings.Should()
            .Contain(static f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == "POST /api/crm/admin/purge")
            .Which;

        bflaFinding.Evidence.Should().Contain("PersonaRoles=[Member]",
            "GAP 112-3: every MSEC102 finding must report PersonaRoles=[...]");
        bflaFinding.Evidence.Should().Contain("PersonaPermissions=[CRM_Ticket_Assign,CRM_Ticket_Read]",
            "GAP 112-3: every MSEC102 finding must report PersonaPermissions=[...]");
    }

    // =========================================================================
    // Workstream A: Tree/Collection Trailing Segment Stripping + Multi-Segment Route Binding + Format Compatibility
    // =========================================================================

    [Theory]
    [InlineData("/umbraco/management/api/v1/tree/document-type/root", "document-type")]
    [InlineData("/api/v1/orders/list", "orders")]
    [InlineData("/api/v1/catalog/products/search", "products")]
    public void WorkstreamA_ExtractPrimaryResourceSegment_StepsBackOverCollectionAndTreeTrailingActionSegments(
        string routeTemplate,
        string expectedResourceSegment)
    {
        string? actual = StatefulCrudAttackRunner.ExtractPrimaryResourceSegment(routeTemplate);
        actual.Should().Be(expectedResourceSegment);
    }

    [Fact]
    public void WorkstreamA_BuildRequestUri_BindsParentAndChildRouteParamsIndependently_AndEnforcesFormatCompatibility()
    {
        EnterpriseSecurityAuditOptions options = new();

        MApiSecurityEndpointNode nestedEndpoint = new()
        {
            EndpointId = "GET /api/v1/sites/{siteId}/orders/{orderId}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/sites/{siteId}/orders/{orderId}",
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "siteId", Source = "Route", TypeName = "System.Int32" },
                    new MApiParameterDescriptor { Name = "orderId", Source = "Route", TypeName = "System.Guid" }
                ]
            }
        };

        string orderGuid = "33333333-4444-5555-6666-777777777777";
        Dictionary<string, IReadOnlyList<string>> discovered = new(StringComparer.OrdinalIgnoreCase)
        {
            ["sites"] = ["42"],
            ["orders"] = [orderGuid]
        };

        string uri = EndpointPayloadSynthesizer.BuildRequestUri(
            nestedEndpoint,
            options,
            targetEntityId: orderGuid,
            discoveredResourceIds: discovered);

        uri.Should().Be($"/api/v1/sites/42/orders/{orderGuid}",
            "Workstream A: parent {siteId} must resolve from sites=42 (never clobbered by child targetEntityId orderGuid!)");

        // Format compatibility: integer route param must reject a Guid targetEntityId instead of producing /api/v1/pages/{guid}.
        MApiSecurityEndpointNode intIdEndpoint = new()
        {
            EndpointId = "GET /api/v1/pages/{id}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/pages/{id}",
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.Int32" }
                ]
            }
        };

        string intUri = EndpointPayloadSynthesizer.BuildRequestUri(
            intIdEndpoint,
            options,
            targetEntityId: orderGuid,
            discoveredResourceIds: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["pages"] = ["107"]
            });

        intUri.Should().Be("/api/v1/pages/107",
            "Workstream A: integer {id} route parameter must reject incompatible Guid targetEntityId and pick format-compatible discovered integer ID");
    }

    // =========================================================================
    // OwnerReachMisses Split: DependencyBlockedByScan vs UpstreamGateway5xx
    // =========================================================================

    [Fact]
    public async Task OwnerReachMisses_SplitsDependencyBlockedByScan_AndUpstreamGateway5xx()
    {
        GrantedRightsAdapter adapter = new(["Owner"], []);
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        DelegateHostContext host = new(sp, () => new HttpClient(new DelegateHandler((req, ct) =>
        {
            _ = ct;
            if (!req.Headers.TryGetValues("X-Test-User", out _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string path = req.RequestUri?.AbsolutePath ?? "/";
            return path switch
            {
                "/api/v1/ok" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":1}""", Encoding.UTF8, "application/json")
                }),
                "/api/v1/upstream-502" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
                {
                    Content = new StringContent("""{"error":"BadGateway"}""", Encoding.UTF8, "application/json")
                }),
                "/api/v1/blocked-dep" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"Outbound HTTP blocked by scanner: BlockedByOutboundGuard"}""", Encoding.UTF8, "application/json")
                }),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "DependencySplitApp",
            Endpoints =
            [
                MakeEndpoint("GET", "/api/v1/ok"),
                MakeEndpoint("GET", "/api/v1/upstream-502"),
                MakeEndpoint("GET", "/api/v1/blocked-dep")
            ]
        };

        _ = await runner.RunAsync(host, graph, CancellationToken.None);

        host.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry).Should().BeTrue();
        SecurityOwnerBaselineTelemetry telemetry = rawTelemetry.Should().BeOfType<SecurityOwnerBaselineTelemetry>().Subject;

        MSecurityCoverageAxisReport coverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: graph.Endpoints.Count,
            boundaryMutationsExecuted: 0,
            unhandledServerErrors: 0,
            personaProbesExecuted: 0,
            iastProbesExecuted: 0,
            businessLogicProbesExecuted: 0,
            simulationFlowChainsExecuted: 0,
            asyncSurfaceRecords: [],
            authSchemeName: adapter.SchemeName,
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: [],
            oracleVerifications: [],
            findings: [],
            ownerBaselineTelemetry: telemetry);

        coverage.OwnerReachMisses.Should().ContainKey("UpstreamGateway5xx").WhoseValue.Should().Be(1);
        coverage.OwnerReachMisses.Should().ContainKey("DependencyBlockedByScan").WhoseValue.Should().Be(1);
        coverage.OwnerReachMisses.Should().NotContainKey("DependencyFailed",
            "DependencyFailed must be cleanly split into DependencyBlockedByScan and UpstreamGateway5xx");
        (coverage.AuthenticatedOwnerEndpointsReached + coverage.OwnerReachMisses.Values.Sum())
            .Should().Be(coverage.AuthenticatedOwnerEndpointsTotal);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static EnterpriseSecurityAuditOptions CreateOptions(ISecurityAuthAdapter adapter) => new()
    {
        AuthAdapter = adapter,
        AuditProfile = SecurityAuditProfile.SingleTenant,
        TenantAId = "default",
        TenantBId = "default",
        UserAId = "owner-1",
        UserBId = "peer-2",
        ExportComplianceEvidencePack = false
    };

    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions options)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx, null, null);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(options));

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            Microsoft.Extensions.Options.Options.Create(options));
    }

    private static MApiSecurityEndpointNode MakeEndpoint(
        string method,
        string route,
        IReadOnlyList<string>? roles = null,
        IReadOnlyList<string>? permissions = null) => new()
    {
        EndpointId = $"{method} {route}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = method,
            RouteTemplate = route,
            ControllerTypeName = "TestController",
            ActionMethodName = "Handle"
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            Roles = roles ?? [],
            Permissions = permissions?.Select(static p => new MPermissionRequirementDescriptor
            {
                PermissionName = p
            }).ToList() ?? []
        }
    };

    private sealed class BareFlagRevocationAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "Bearer";
        public string TenantHeaderName => "X-Tenant-Id";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.RevokedToken;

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
                    BearerToken = "live-owner-jwt",
                    TokenIdentifier = "jti-owner-1",
                    SubjectUserId = "owner-1",
                    ClaimTenantId = "default"
                }),
                SecurityPersonaDescriptor.RevokedToken => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    BearerToken = "live-owner-jwt",
                    TokenIdentifier = "jti-owner-1",
                    SubjectUserId = "owner-1",
                    ClaimTenantId = "default",
                    // Bare flag WITHOUT RevocationProof!
                    RevocationRegisteredInStore = true,
                    RevocationProof = null
                }),
                _ => Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "NotUsedInTest"))
            };
        }
    }

    private sealed class GrantedRightsAdapter(
        IReadOnlyList<string> lowPrivRoles,
        IReadOnlyList<string> lowPrivPermissions) : ISecurityAuthAdapter
    {
        public string SchemeName => "TestHeader";
        public string TenantHeaderName => "X-Tenant-Id";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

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
                    SubjectUserId = "owner-1",
                    ClaimTenantId = "default",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Test-User"] = "owner-1"
                    },
                    GrantedRoles = ["SuperAdmin"],
                    GrantedPermissions = ["CRM_Ticket_Assign", "CRM_Ticket_Read"]
                }),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    SubjectUserId = "peer-2",
                    ClaimTenantId = "default",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Test-User"] = "peer-2"
                    },
                    GrantedRoles = lowPrivRoles,
                    GrantedPermissions = lowPrivPermissions
                }),
                _ => Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "NotUsedInTest"))
            };
        }
    }

    private sealed class DelegateHostContext(IServiceProvider services, Func<HttpClient> clientFactory)
        : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
