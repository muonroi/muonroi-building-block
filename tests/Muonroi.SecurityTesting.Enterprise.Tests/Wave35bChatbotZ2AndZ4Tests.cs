using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 35b (Z2 Half B & Z4 from ChatbotGatewayEval gap-analysis-alpha34-bf011f3c-vs-source.md):
/// - Z2: Benign calls to configured downstream HTTP authorities receive a virtualized 200 OK response
///   with JSON synthesized to match the caller's expected return type (instead of 403 blockedBy), while
///   SSRF/path-escape/unconfigured calls still block with 403 and emit MSEC106.
/// - Z4: AuthorizedOwner probes encountering HTTP 429 TooManyRequests retry with a rotated synthetic
///   X-Forwarded-For IP and bounded Retry-After backoff so rate limiting does not break owner coverage.
/// </summary>
public sealed class Wave35bChatbotZ2AndZ4Tests
{
    [Fact]
    public async Task Z2_SsrfHttpSpyHandler_ConfiguredDownstreamSafeCall_ReturnsVirtualized200WithCallerTypedJson()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LlmService:BaseUrl"] = "http://127.0.0.1:18000"
            })
            .Build();

        SandboxOutboundHttpSpy ossSpy = new();
        SecurityProbeCaptureContext captureCtx = new();
        SsrfHttpSpyStore store = new(captureCtx, ossSpy, config);
        using SsrfHttpSpyHandler handler = new(store);
        using HttpClient client = new(handler);

        MApiSecurityEndpointNode endpoint = new() { EndpointId = "POST /api/v1/llm/review" };
        using SecurityProbeCaptureScope scope = captureCtx.BeginScope(endpoint, SecurityPersonaKind.AuthorizedOwner);

        SampleDownstreamClient typedClient = new(client);
        SampleDownstreamResponse? body = await typedClient.UpdateSupervisedReviewAsync();

        body.Should().NotBeNull("Z2: non-vulnerable call to configured downstream must be virtualized as 200 OK with typed JSON");
        body!.Success.Should().BeTrue();
        body.Status.Should().Be("ok");
        body.Items.Should().NotBeNull();
        typedClient.LastStatusCode.Should().Be(HttpStatusCode.OK);
        typedClient.LastResponseWasVirtualized.Should().BeTrue();

        store.Findings.Should().BeEmpty();
        ossSpy.AttemptedRequests.Should().ContainSingle(r => r.WasBlocked == false);
    }

    [Fact]
    public async Task Z2_SsrfHttpSpyHandler_ConfiguredDownstreamListReturnType_ReturnsJsonArray()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LlmService:BaseUrl"] = "http://127.0.0.1:18000"
            })
            .Build();

        SandboxOutboundHttpSpy ossSpy = new();
        SsrfHttpSpyStore store = new(captureContext: null, ossHttpSpy: ossSpy, configuration: config);
        using SsrfHttpSpyHandler handler = new(store);
        using HttpClient client = new(handler);

        SampleDownstreamClient typedClient = new(client);
        List<SampleTermItem>? terms = await typedClient.GetDictionaryTermsAsync();

        terms.Should().NotBeNull("Z2: caller expecting List<T> must receive a valid JSON array []");
        terms.Should().BeEmpty();
        store.Findings.Should().BeEmpty();
        ossSpy.AttemptedRequests.Should().ContainSingle(r => r.WasBlocked == false);
    }

    [Fact]
    public async Task Z2_SsrfHttpSpyHandler_ConfiguredDownstreamTaintedPathEscape_StillBlocks403AndEmitsMsec106()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LlmService:BaseUrl"] = "http://127.0.0.1:18000"
            })
            .Build();

        SandboxOutboundHttpSpy ossSpy = new();
        SecurityProbeCaptureContext captureCtx = new();
        SsrfHttpSpyStore store = new(captureCtx, ossSpy, config);
        using SsrfHttpSpyHandler handler = new(store);
        using HttpClient client = new(handler);

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "GET /api/v1/llm/media/{mediaId}",
            EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
        };
        using SecurityProbeCaptureScope scope = captureCtx.BeginScope(endpoint, SecurityPersonaKind.AuthorizedOwner);

        using HttpRequestMessage req = new(
            HttpMethod.Get,
            $"http://127.0.0.1:18000/media/{SsrfHttpSpyHandler.CreatePathEscapeProbeValue("mediaId")}");
        req.Headers.TryAddWithoutValidation("X-Admin-Key", "internal-secret");

        using HttpResponseMessage response = await client.SendAsync(req);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "SSRF/query-injection probes must still block with 403");
        string responseText = await response.Content.ReadAsStringAsync();
        responseText.Should().Contain("blockedBy");
        store.Findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC106);
        ossSpy.AttemptedRequests.Should().ContainSingle(r => r.WasBlocked);
    }

    [Fact]
    public async Task Z2_SsrfHttpSpyHandler_UnconfiguredHost_StillBlocks403()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LlmService:BaseUrl"] = "http://127.0.0.1:18000"
            })
            .Build();

        SandboxOutboundHttpSpy ossSpy = new();
        SsrfHttpSpyStore store = new(captureContext: null, ossHttpSpy: ossSpy, configuration: config);
        using SsrfHttpSpyHandler handler = new(store);
        using HttpClient client = new(handler);

        using HttpResponseMessage response = await client.GetAsync("https://unconfigured.example.invalid/webhook");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        ossSpy.AttemptedRequests.Should().ContainSingle(r => r.WasBlocked);
    }

    [Fact]
    public async Task Z4_StatefulCrudAttackRunner_OwnerHits429PerIpRateLimit_RetriesWithFreshForwardedIpAndSucceeds()
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderOwnerAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            ExportComplianceEvidencePack = false
        };

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(options));

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            Microsoft.Extensions.Options.Options.Create(options));

        // Simulate a per-IP rate limiter where the default TestServer IP (no X-Forwarded-For) has already
        // exhausted its 60 req/min quota and returns 429, while a fresh X-Forwarded-For IP succeeds with 200 OK.
        int defaultIp429Count = 0;
        int retriedWithForwardedIp200Count = 0;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (!req.Headers.TryGetValues("X-Forwarded-For", out IEnumerable<string>? fwd) || string.IsNullOrWhiteSpace(fwd.FirstOrDefault()))
            {
                Interlocked.Increment(ref defaultIp429Count);
                HttpResponseMessage rateLimited = new(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"message\":\"Rate limit exceeded\"}", Encoding.UTF8, "application/json")
                };
                rateLimited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
                return Task.FromResult(rateLimited);
            }

            Interlocked.Increment(ref retriedWithForwardedIp200Count);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"queued\",\"ticketId\":\"TK-1\"}", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "RateLimitedOwnerZ4App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/llm/contact-support",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/llm/contact-support" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        defaultIp429Count.Should().BeGreaterThan(0);
        retriedWithForwardedIp200Count.Should().BeGreaterThan(0, "Z4: AuthorizedOwner must retry 429 with rotated X-Forwarded-For IP");
        host.Properties.TryGetValue(SimulationPropertyKeys.OwnerBaselineSucceededRoutes, out object? rawRoutes).Should().BeTrue();
        (rawRoutes as IEnumerable<string>).Should().Contain(
            "POST /api/v1/llm/contact-support",
            "Z4: after 429 retry, owner baseline must succeed and be recorded as 200 OK");
    }

    private sealed class SampleDownstreamClient(HttpClient httpClient)
    {
        public HttpStatusCode LastStatusCode { get; private set; }
        public bool LastResponseWasVirtualized { get; private set; }

        public async Task<SampleDownstreamResponse?> UpdateSupervisedReviewAsync()
        {
            HttpResponseMessage resp = await httpClient.PostAsync(
                "http://127.0.0.1:18000/api/review",
                new StringContent("{}", Encoding.UTF8, "application/json"));
            LastStatusCode = resp.StatusCode;
            LastResponseWasVirtualized = resp.Headers.Contains("X-Muonroi-Downstream-Virtualized");
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadFromJsonAsync<SampleDownstreamResponse>();
        }

        public async Task<List<SampleTermItem>?> GetDictionaryTermsAsync()
        {
            HttpResponseMessage resp = await httpClient.GetAsync("http://127.0.0.1:18000/api/terms");
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadFromJsonAsync<List<SampleTermItem>>();
        }
    }

    private sealed class SampleDownstreamResponse
    {
        public bool Success { get; set; }
        public string Status { get; set; } = string.Empty;
        public List<SampleTermItem> Items { get; set; } = [];
    }

    private sealed class SampleTermItem
    {
        public string Term { get; set; } = string.Empty;
    }

    private sealed class DevHeaderOwnerAdapter(string tenantA, string tenantB, string userA, string userB) : ISecurityAuthAdapter
    {
        public string SchemeName => "DevHeaderOwner";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(SecurityPersonaAuthRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            bool isB = request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker;
            string t = isB ? tenantB : tenantA;
            string u = isB ? userB : userA;
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                ClaimTenantId = t,
                SubjectUserId = u,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Dev-Tenant-Id"] = t,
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

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
