using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave29EnvelopeAndPolicyPolishTests
{
    // =========================================================================
    // 1. ClassifyResponseDataState: Zero-Count Paged Objects With Scalar Echo
    // =========================================================================

    [Fact]
    public void ClassifyResponseDataState_ZeroTotalRecordsWithNestedEmptySessionsAndEchoedScalar_ReturnsEmptyOrNull()
    {
        const string emptyPagedWithEcho =
            """{"isSuccess":true,"data":{"totalRecords":0,"data":{"username":"disposable-a","sessions":[]}}}""";

        ResponseDataState state =
            StatefulCrudAttackRunner.ClassifyResponseDataState(emptyPagedWithEcho);

        Assert.Equal(ResponseDataState.EmptyOrNull, state);
    }

    [Fact]
    public void ClassifyResponseDataState_PagedWithNonEmptySessions_ReturnsNonEmptyData()
    {
        const string populatedPaged =
            """{"isSuccess":true,"data":{"totalRecords":1,"data":{"username":"disposable-a","sessions":[{"id":"sess-1"}]}}}""";
        const string zeroTotalButPopulatedArray =
            """{"isSuccess":true,"data":{"totalRecords":0,"data":{"username":"disposable-a","sessions":[{"id":"sess-1"}]}}}""";

        Assert.Equal(
            ResponseDataState.NonEmptyData,
            StatefulCrudAttackRunner.ClassifyResponseDataState(populatedPaged));
        Assert.Equal(
            ResponseDataState.NonEmptyData,
            StatefulCrudAttackRunner.ClassifyResponseDataState(zeroTotalButPopulatedArray));
    }

    // =========================================================================
    // 2. PrivilegeEscalationAndImpersonationPack: Self-Service Auth Lifecycle Exemption
    // =========================================================================

    [Fact]
    public void AnalyzeControllerPolicyGaps_ExemptsSelfServiceAuthLifecycleRoutes_WhileFlaggingAdminAndTargetPrincipalRoutes()
    {
        const string controllerName = "Acme.Admin.AdministratorController";

        MApiSecurityEndpointNode MakeEp(string method, string route, bool hasCustomAuth = false) => new()
        {
            EndpointId = $"{method} {route}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = method,
                RouteTemplate = route,
                ControllerTypeName = controllerName,
                ActionMethodName = route.Replace('/', '_')
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                HasRecognizedCustomAuthGate = hasCustomAuth,
                RecognizedCustomAuthGateName = hasCustomAuth ? "AuthAttribute" : null
            }
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29SelfServicePolicyGapApp",
            Endpoints =
            [
                // Sibling action with fine-grained admin gate
                MakeEp("GET", "/api/v1/administrator/users", hasCustomAuth: true),

                // Pure self-service session/auth lifecycle endpoints (MUST be exempt)
                MakeEp("POST", "/api/v1/administrator/refresh-token"),
                MakeEp("POST", "/api/v1/administrator/refreshtoken"),
                MakeEp("POST", "/api/v1/administrator/logout"),
                MakeEp("POST", "/api/v1/administrator/signout"),
                MakeEp("POST", "/api/v1/administrator/sign-out"),
                MakeEp("POST", "/api/v1/administrator/change-password"),
                MakeEp("POST", "/api/v1/administrator/changepassword"),
                MakeEp("POST", "/api/v1/administrator/two-factor/setup"),
                MakeEp("POST", "/api/v1/administrator/two-factor/confirm"),
                MakeEp("POST", "/api/v1/administrator/two-factor/disable"),
                MakeEp("POST", "/api/v1/administrator/2fa/setup"),
                MakeEp("POST", "/api/v1/administrator/2fa/confirm"),
                MakeEp("POST", "/api/v1/administrator/2fa/disable"),

                // Admin / target-principal endpoints (MUST still be flagged!)
                MakeEp("POST", "/api/v1/administrator/two-factor/reset/{userId}"),
                MakeEp("POST", "/api/v1/administrator/lock-user"),
                MakeEp("POST", "/api/v1/administrator/renew-password"),
                MakeEp("POST", "/api/v1/administrator/role/{roleId}/features"),
                MakeEp("POST", "/api/v1/administrator/admin-role")
            ]
        };

        Dictionary<string, PrivilegeEscalationAndImpersonationPack.PeerActionPolicyGapInfo> gaps =
            PrivilegeEscalationAndImpersonationPack.AnalyzeControllerPolicyGaps(graph, new MuonroiSecurityTestOptions());

        // Self-service routes are exempt
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/refresh-token"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/refreshtoken"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/logout"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/signout"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/sign-out"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/change-password"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/changepassword"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/two-factor/setup"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/two-factor/confirm"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/two-factor/disable"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/2fa/setup"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/2fa/confirm"));
        Assert.False(gaps.ContainsKey("POST /api/v1/administrator/2fa/disable"));

        // Admin & target-principal routes remain flagged
        Assert.True(gaps.ContainsKey("POST /api/v1/administrator/two-factor/reset/{userId}"));
        Assert.True(gaps.ContainsKey("POST /api/v1/administrator/lock-user"));
        Assert.True(gaps.ContainsKey("POST /api/v1/administrator/renew-password"));
        Assert.True(gaps.ContainsKey("POST /api/v1/administrator/role/{roleId}/features"));
        Assert.True(gaps.ContainsKey("POST /api/v1/administrator/admin-role"));
    }

    // =========================================================================
    // 3. EnterpriseSecuritySuitePlugin Publishes SeededResourceIds & Overrides
    // =========================================================================

    [Fact]
    public async Task EnterpriseSecuritySuitePlugin_PublishesSeededResourceIdsAndOverridesIntoHostContextProperties()
    {
        const string roleId = "a1111111-2905-4905-8905-000000000001";
        const string overrideEndpoint = "POST /api/v1/orders";
        const string overridePayload = """{"orderCode":"ORD-29"}""";

        EnterpriseSecurityAuditOptions options = new()
        {
            ExportComplianceEvidencePack = false,
            EnableBusinessLogicScenarioPacks = false,
            EnableExtendedIastSinkProbes = false
        };
        options.SeededResourceIds["admin-role"] = [roleId];
        options.OwnerBaselinePayloadOverrides[overrideEndpoint] = overridePayload;

        Microsoft.Extensions.Options.IOptions<EnterpriseSecurityAuditOptions> wrappedOptions =
            Microsoft.Extensions.Options.Options.Create(options);
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(wrappedOptions);

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            wrappedOptions);

        EnterpriseSecuritySuitePlugin plugin = new(
            new AlwaysAllowLicenseGate(),
            runner,
            new SecurityComplianceEvidenceExporter(wrappedOptions),
            dbInterceptor,
            wrappedOptions);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new StubHandler()) { BaseAddress = new Uri("http://localhost") };
        StubHostContext hostContext = new(sp, () => client);

        _ = await plugin.ExecuteEnterpriseAuditAsync(
            hostContext,
            new MApiSecurityGraph { ApplicationName = "Wave29PublishPropsApp", Endpoints = [] });

        Assert.True(hostContext.Properties.TryGetValue(SimulationPropertyKeys.SeededResourceIds, out object? rawSeeded));
        IReadOnlyDictionary<string, IReadOnlyList<string>> seededDict =
            Assert.IsAssignableFrom<IReadOnlyDictionary<string, IReadOnlyList<string>>>(rawSeeded);
        Assert.Contains(roleId, seededDict["admin-role"]);

        Assert.True(hostContext.Properties.TryGetValue(SimulationPropertyKeys.OwnerBaselinePayloadOverrides, out object? rawOverrides));
        IReadOnlyDictionary<string, string> overridesDict =
            Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(rawOverrides);
        Assert.Equal(overridePayload, overridesDict[overrideEndpoint]);
    }

    [Fact]
    public void EndpointPayloadSynthesizer_DelegatesEnvelopeInspectionToSharedResponseEnvelopeInspector()
    {
        const string envelopeWithoutData = """{"id":"aaaaaaaa-2906-4906-8906-000000000001","isSuccess":true,"utcTime":"2026-12-24T00:00:00Z"}""";
        const string paginatedEnvelope = """{"id":"aaaaaaaa-2906-4906-8906-000000000002","isSuccess":true,"data":{"items":[{"id":"bbbbbbbb-2906-4906-8906-000000000003"}]}}""";

        using (JsonDocument doc = JsonDocument.Parse(envelopeWithoutData))
        {
            Assert.True(EndpointPayloadSynthesizer.IsWrapperEnvelopeObject(doc.RootElement));
            Assert.Null(EndpointPayloadSynthesizer.ExtractIdFromJsonElement(doc.RootElement));
        }

        using HttpResponseMessage response = new(HttpStatusCode.OK);
        Assert.Equal(
            "bbbbbbbb-2906-4906-8906-000000000003",
            EndpointPayloadSynthesizer.TryHarvestEntityId(response, paginatedEnvelope));
    }

    private sealed class AlwaysAllowLicenseGate : ISecurityEnterpriseLicenseGate
    {
        public bool IsLicensed(ILicenseGuard? overrideGuard = null) => true;

        public void EnsureLicensed(ILicenseGuard? hostLicenseGuard = null)
        {
        }
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => clientFactory();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
