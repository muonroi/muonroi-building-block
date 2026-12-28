using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 3 telemetry tests verifying <c>Coverage.OwnerReach</c> and <c>Coverage.OwnerReachMisses</c>
/// (genuine non-error-envelope, non-public-shell 2xx divided by non-public endpoints, with canonical miss sub-reasons).
/// </summary>
public sealed class Aspect3OwnerReachTelemetryTests
{
    [Fact]
    public async Task CoverageReport_EmitsOwnerReachAndOwnerReachMissesBySubReason_SeparatingAdminRoleGatedFromReachMisses()
    {
        ReachHeaderAuthAdapter adapter = new();
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            AuditProfile = SecurityAuditProfile.SingleTenant,
            TenantAId = "default",
            TenantBId = "default",
            UserAId = "owner-1",
            UserBId = "attacker-2",
            ExportComplianceEvidencePack = false
        };

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx, null, null);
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

        ServiceCollection services = new();
        await using ServiceProvider sp = services.BuildServiceProvider();

        const string spaShellHtml = "<!doctype html><html><head><title>App Shell</title></head><body><div id=\"root\"></div></body></html>";

        ReachHostContext host = new(sp, () => new HttpClient(new ReachDelegateHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "/";

            // Anonymous SPA shell fallback for root / unknown path so IsPublicHtmlShellMatchingAnonymousBaselineAsync matches verbatim.
            if (path == "/" || path.StartsWith("/__msec_nonexistent", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(spaShellHtml, Encoding.UTF8, "text/html")
                });
            }

            bool hasOwnerHeader = req.Headers.TryGetValues("X-Test-User", out IEnumerable<string>? vals)
                && string.Equals(vals.FirstOrDefault(), "owner-1", StringComparison.Ordinal);
            if (!hasOwnerHeader)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            HttpResponseMessage resp = path switch
            {
                "/api/reach/ok-1" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":1,"name":"Alpha"}""", Encoding.UTF8, "application/json")
                },
                "/api/reach/ok-2" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":2,"name":"Beta"}""", Encoding.UTF8, "application/json")
                },
                "/api/reach/public-shell" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(spaShellHtml, Encoding.UTF8, "text/html")
                },
                "/api/reach/error-envelope" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":false,"errorCode":"ERR_BUSINESS","errorMessages":[{"message":"Failed"}]}""", Encoding.UTF8, "application/json")
                },
                "/api/reach/not-found" => new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":"NotFound"}""", Encoding.UTF8, "application/json")
                },
                "/api/reach/validation" => new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"errors":{"Name":["Name is required"]}}""", Encoding.UTF8, "application/json")
                },
                "/api/reach/admin-only" => new HttpResponseMessage(HttpStatusCode.Forbidden),
                "/api/reach/auth-refused" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                "/api/reach/server-error" => new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"Unhandled"}""", Encoding.UTF8, "application/json")
                },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };

            return Task.FromResult(resp);
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Aspect3OwnerReachApp",
            Endpoints =
            [
                MakeGet("/api/reach/ok-1"),
                MakeGet("/api/reach/ok-2"),
                MakeGet("/api/reach/public-shell"),
                MakeGet("/api/reach/error-envelope"),
                MakeGet("/api/reach/not-found"),
                MakeGet("/api/reach/validation"),
                MakeGet("/api/reach/admin-only", roles: ["Admin"]),
                MakeGet("/api/reach/auth-refused"),
                MakeGet("/api/reach/server-error")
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

        coverage.AuthenticatedOwnerEndpointsTotal.Should().Be(9);
        coverage.AuthenticatedOwnerEndpointsReached.Should().Be(2);
        coverage.OwnerReach.Should().Be(Math.Round(2.0 / 9.0, 4));
        coverage.OwnerReach.Should().Be(coverage.AuthenticatedOwnerReachRatio);

        // Invariant: reached + sum(OwnerReachMisses) == total evaluated non-public endpoints.
        (coverage.AuthenticatedOwnerEndpointsReached + coverage.OwnerReachMisses.Values.Sum())
            .Should().Be(coverage.AuthenticatedOwnerEndpointsTotal);

        coverage.OwnerReachMisses.Should().ContainKey("PublicShell").WhoseValue.Should().Be(1);
        coverage.OwnerReachMisses.Should().ContainKey("StructuredErrorEnvelope").WhoseValue.Should().Be(1);
        coverage.OwnerReachMisses.Should().ContainKey("UnresolvedId").WhoseValue.Should().Be(1);
        coverage.OwnerReachMisses.Should().ContainKey("ValidationRejected").WhoseValue.Should().Be(1);
        coverage.OwnerReachMisses.Should().ContainKey("AdminOrRoleGated").WhoseValue.Should().Be(1);
        coverage.OwnerReachMisses.Should().ContainKey("OwnerAuthRefused").WhoseValue.Should().Be(1);
        coverage.OwnerReachMisses.Should().ContainKey("ServerError").WhoseValue.Should().Be(1);

        // Verify JSON serialization produces Coverage.OwnerReach and Coverage.OwnerReachMisses as expected by summary.json.
        string json = JsonSerializer.Serialize(coverage);
        json.Should().Contain("\"OwnerReach\":");
        json.Should().Contain("\"OwnerReachMisses\":");
    }

    private static MApiSecurityEndpointNode MakeGet(string route, IReadOnlyList<string>? roles = null) => new()
    {
        EndpointId = $"GET {route}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = "GET",
            RouteTemplate = route,
            ControllerTypeName = "ReachController",
            ActionMethodName = route.Replace("/", "_", StringComparison.Ordinal)
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            Roles = roles is null ? [] : [.. roles]
        }
    };

    private sealed class ReachHeaderAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "ReachTestHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner or SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(new SecurityAuthEnvelope { Persona = request.Persona, IsSupported = true });
            }

            if (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = "owner-1",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Test-User"] = "owner-1"
                    }
                });
            }

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Not needed"));
        }
    }

    private sealed class ReachDelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class ReachHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
