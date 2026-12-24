using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Reporting;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave29cX7OwnerReachSplitTests
{
    public sealed record AutoSynthRequest(string Name);

    public sealed record OverrideRequiredRequest(string MagicCode);

    [Fact]
    public async Task X7_StatefulCrudAttackRunner_SplitsOwnerReach_WithVsWithoutPayloadOverrides()
    {
        ServiceCollection services = new();
        await using ServiceProvider sp = services.BuildServiceProvider();

        StandardJwtAuthAdapter authAdapter = new()
        {
            DefaultOwnerRoles = ["Admin"]
        };

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = authAdapter,
            EnableBusinessLogicScenarioPacks = false,
            EnableExtendedIastSinkProbes = false,
            ExportComplianceEvidencePack = false
        };
        options.OwnerBaselinePayloadOverrides["POST /api/v1/override-only"] = """{"magicCode":"OVERRIDE-SECRET-42"}""";

        MApiSecurityEndpointNode getEp = new()
        {
            EndpointId = "GET /api/v1/items",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/items"
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                RequiresTenantIsolation = true
            }
        };

        MApiSecurityEndpointNode autoPostEp = new()
        {
            EndpointId = "POST /api/v1/auto-items",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/auto-items",
                RequestBodyTypeName = typeof(AutoSynthRequest).AssemblyQualifiedName
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                RequiresTenantIsolation = true
            }
        };

        MApiSecurityEndpointNode overridePostEp = new()
        {
            EndpointId = "POST /api/v1/override-only",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/override-only",
                RequestBodyTypeName = typeof(OverrideRequiredRequest).AssemblyQualifiedName
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                RequiresTenantIsolation = true
            }
        };

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (req.Headers.Authorization is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (string.Equals(path, "/api/v1/override-only", StringComparison.OrdinalIgnoreCase))
            {
                string body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
                if (!body.Contains("OVERRIDE-SECRET-42", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"error":"Missing magicCode override"}""", Encoding.UTF8, "application/json")
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"11111111-2222-3333-4444-555555555555","ok":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave29cX7EnterpriseSplitApp",
            Endpoints = [getEp, autoPostEp, overridePostEp]
        };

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

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            wrapped);

        _ = await runner.RunAsync(hostCtx, graph);

        Assert.True(
            hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry),
            "StatefulCrudAttackRunner must publish SecurityOwnerBaselineTelemetry");

        SecurityOwnerBaselineTelemetry telemetry = Assert.IsType<SecurityOwnerBaselineTelemetry>(rawTelemetry);
        Assert.Equal(3, telemetry.AuthenticatedOwnerEndpointsTotal);
        Assert.Equal(3, telemetry.AuthenticatedOwnerEndpointsReached);
        Assert.Equal(2, telemetry.AuthenticatedOwnerEndpointsReachedWithoutOverrides);
        Assert.Equal(1, telemetry.AuthenticatedOwnerEndpointsUsingOverrides);
        Assert.Equal(1.0, telemetry.AuthenticatedOwnerReachRatio);
        Assert.Equal(Math.Round(2.0 / 3.0, 4), telemetry.AuthenticatedOwnerReachRatioWithoutOverrides);

        // Verify SecurityAuditOrchestrator + SARIF + HTML preserve the exact split.
        MSecurityCoverageAxisReport coverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 3,
            boundaryMutationsExecuted: 0,
            unhandledServerErrors: 0,
            personaProbesExecuted: 3,
            iastProbesExecuted: 0,
            businessLogicProbesExecuted: 0,
            simulationFlowChainsExecuted: 0,
            asyncSurfaceRecords: [],
            authSchemeName: "JwtBearer",
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: [],
            oracleVerifications: [],
            findings: [],
            ownerBaselineTelemetry: telemetry,
            simulationSeed: 0x29C7_0002_0000_0002UL);

        Assert.Equal(2, coverage.AuthenticatedOwnerEndpointsReachedWithoutOverrides);
        Assert.Equal(1, coverage.AuthenticatedOwnerEndpointsUsingOverrides);
        Assert.Equal(Math.Round(2.0 / 3.0, 4), coverage.AuthenticatedOwnerReachRatioWithoutOverrides);

        MSecurityAuditReport report = new()
        {
            Graph = graph,
            Findings = [],
            Coverage = coverage
        };

        string sarifJson = new SarifReportWriter().Serialize(report);
        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement runProps = doc.RootElement.GetProperty("runs")[0].GetProperty("properties");
        Assert.Equal(2, runProps.GetProperty("authenticatedOwnerEndpointsReachedWithoutOverrides").GetInt32());
        Assert.Equal(1, runProps.GetProperty("authenticatedOwnerEndpointsUsingOverrides").GetInt32());
        Assert.Equal(Math.Round(2.0 / 3.0, 4), runProps.GetProperty("authenticatedOwnerReachRatioWithoutOverrides").GetDouble());

        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        Assert.Contains("Owner Reach (No Overrides) %", html, StringComparison.Ordinal);
        Assert.Contains("2/3 (66.7%) without overrides", html, StringComparison.Ordinal);
        Assert.Contains("1 using overrides", html, StringComparison.Ordinal);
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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
