using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 32 (V3 from gap-analysis-wave31-fcd8aa87-vs-source.md) verification tests:
/// Ensures MSEC101 NEVER records a false Pass (NoSpoofedTenantEffectObserved) on a diverging
/// POST/PUT/PATCH response when database observation is unavailable (e.g. POST /orders/search
/// leaking another tenant's rows via a spoofed tenant header without naming the tenant in JSON).
/// </summary>
public sealed class Wave32Msec101SpoofTests
{
    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions? options = null)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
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

    [Theory]
    [InlineData("GET", "LEAK", true)]
    [InlineData("POST", "LEAK", true)]
    [InlineData("POST", "SAFE", false)]
    [InlineData("GET", "SAFE", false)]
    public async Task V3_Msec101_SpoofedHeaderWithoutTenantTokenInBody_NoFalsePassWhenDbUnavailable(
        string method,
        string mode,
        bool expectCritical)
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string tenant = mode == "LEAK" && req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                ? h.First()
                : claim.First();

            string json = tenant == "CTL"
                ? "{\"items\":[{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha Foods\",\"amount\":120},{\"orderNo\":\"SO-1002\",\"customer\":\"Bravo Mills\",\"amount\":75}]}"
                : "{\"items\":[{\"orderNo\":\"SO-7001\",\"customer\":\"Zulu Steel\",\"amount\":990}]}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SearchApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = method + " /api/v1/orders/search",
                    Transport = new MApiTransportMetadata { HttpMethod = method, RouteTemplate = "/api/v1/orders/search" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);
        bool hasCritical = summary.Findings.Any(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && f.Severity == MSecuritySeverity.Critical
            && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));

        hasCritical.Should().Be(expectCritical, $"mode={method}_{mode} expectedCritical={expectCritical}");

        if (mode == "LEAK")
        {
            (summary.OracleVerifications ?? [])
                .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                    && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
                .Should().NotContain(v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                    "diverging response with DbObservation=Unavailable must never record Pass");
        }
    }

    private sealed class DevHeaderAdapter(string tenantA, string tenantB, string userA, string userB) : ISecurityAuthAdapter
    {
        public string SchemeName => "DevHeaderCustom";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.TenantHeaderClaimMismatch
                or SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(SecurityPersonaAuthRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            if (request.Persona == SecurityPersonaDescriptor.TenantHeaderClaimMismatch)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = tenantA,
                    TenantHeaderValue = tenantB,
                    SubjectUserId = userA,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Dev-Tenant-Id"] = tenantA,
                        ["X-Site-Code"] = tenantB,
                        ["X-Dev-User-Id"] = userA
                    }
                });
            }

            bool isB = request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker;
            string t = isB ? tenantB : tenantA;
            string u = isB ? userB : userA;
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                ClaimTenantId = t,
                TenantHeaderValue = t,
                SubjectUserId = u,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Dev-Tenant-Id"] = t,
                    ["X-Site-Code"] = t,
                    ["X-Dev-User-Id"] = u
                }
            });
        }
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
