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
/// Wave 34 (X1 from gap-analysis-wave33-40f48dac-vs-source.md) verification tests:
/// Ensures MSEC101 compares dynamic JSON arrays by row-set (never by positional index and never
/// masking entire arrays) and NEVER emits Pass when no unmasked domain data remains to compare
/// without DB observation.
/// </summary>
public sealed class Wave34X1Msec101RowSetTests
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
    [InlineData("GET", "GROW_LEAK", true)]
    [InlineData("POST", "GROW_LEAK", true)]
    [InlineData("GET", "PAGE_LEAK", true)]
    [InlineData("GET", "STAMP_LEAK", true)]
    [InlineData("GET", "GROW_SAFE", false)]
    [InlineData("GET", "PAGE_SAFE", false)]
    [InlineData("GET", "STAMP_SAFE", false)]
    [InlineData("POST", "UPSERT_SAFE", false)]
    public async Task X1_Msec101_DynamicListsAndVolatileResponses_RowSetOracleVerdicts(
        string method,
        string mode,
        bool expectCritical)
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        int counter = 1000;
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string tenant = mode.EndsWith("LEAK", StringComparison.Ordinal)
                && req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                ? h.First()
                : claim.First();

            string json = tenant == "CTL"
                ? "{\"items\":[{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha Foods\",\"amount\":120},{\"orderNo\":\"SO-1002\",\"customer\":\"Bravo Mills\",\"amount\":75}]}"
                : "{\"items\":[{\"orderNo\":\"SO-7001\",\"customer\":\"Zulu Steel\",\"amount\":990}]}";

            int n = Interlocked.Increment(ref counter);
            if (mode.StartsWith("GROW", StringComparison.Ordinal))
            {
                json = "{\"items\":[" + string.Join(",", Enumerable.Range(1001, n - 1000).Select(k =>
                    tenant == "CTL"
                        ? $"{{\"orderNo\":\"SO-{k}\",\"customer\":\"Alpha Foods\"}}"
                        : $"{{\"orderNo\":\"ZX-{k}\",\"customer\":\"Zulu Steel\"}}")) + "]}";
            }
            else if (mode.StartsWith("PAGE", StringComparison.Ordinal))
            {
                json = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 3).Select(k =>
                    $"{{\"orderNo\":\"{(tenant == "CTL" ? "SO" : "ZX")}-{n - k}\",\"customer\":\"{(tenant == "CTL" ? "Alpha" : "Zulu")} {n - k}\"}}")) + "]}";
            }
            else if (mode.StartsWith("STAMP", StringComparison.Ordinal))
            {
                json = json[..^1] + $",\"serverTicks\":{n}}}";
            }
            else if (mode == "UPSERT_SAFE")
            {
                json = $"{{\"result\":\"{(n == 1001 ? "created" : "updated")}\"}}";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "RowSetDynamicListApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = $"{method} /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = method, RouteTemplate = "/api/v1/orders" },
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

        List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .ToList();

        if (expectCritical)
        {
            rows.Should().NotContain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"leaky {method}_{mode} must NEVER record Pass");
        }
        else if (mode == "UPSERT_SAFE")
        {
            rows.Should().NotContain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                "unobservable mutating UPSERT_SAFE must not record unverified Pass");
        }
    }

    [Fact]
    public async Task X1_GetResponseWithOnlyMetadataRemainingAfterMasking_DbUnobservable_NeverEmitsPass()
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        int counter = 1000;
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            int n = Interlocked.Increment(ref counter);
            string json = $"{{\"isSuccess\":true,\"serverTicks\":{n}}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "AllVolatileMetadataOnlyApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/heartbeat",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/heartbeat" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));

        List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .ToList();

        rows.Should().NotContain(
            v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            "when only envelope metadata remains unmasked and DB is unobservable, GET must not emit Pass");
        rows.Should().Contain(
            v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "VolatileOwnerControlFieldsOnlyDbUnobservable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task X1_GetDisjointVolatileArraySnapshots_DbUnobservable_EmitsNotEvaluatedNotPassNotCritical()
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options);
        int counter = 1000;
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            int n = Interlocked.Increment(ref counter);
            // Every read yields completely fresh rows (O1 ∩ O2 = ∅), so neither match nor foreign leak is provable.
            string json = $"{{\"items\":[{{\"eventId\":\"EV-{n}\",\"label\":\"Batch {n}\"}}]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "DisjointVolatileListApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/events/stream",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/events/stream" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));

        List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .ToList();

        rows.Should().NotContain(v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));
        rows.Should().Contain(
            v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "VolatileArrayRowsUnverifiable", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class DevHeaderCustomAdapter(string tenantA, string tenantB, string userA, string userB) : ISecurityAuthAdapter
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
                    TenantHeaderName = "X-Site-Code",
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
                TenantHeaderName = "X-Site-Code",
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
