using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Regression tests verifying root-cause deduplication for <c>MSEC302</c> swallowed-exception findings:
/// one finding per distinct <c>(ExceptionType, ThrowingFrame)</c> rather than one finding per affected endpoint.
/// </summary>
public sealed class Msec302RootCauseDeduplicationTests
{
    [Fact]
    public async Task MiddlewareLifecycleProbe_DeduplicatesSwallowedAuthMiddlewareException_AcrossManyEndpoints_ToSingleFinding()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<SharedAuthMiddlewareSwallowStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        string[] paths =
        [
            "/api/rc/a",
            "/api/rc/b",
            "/api/rc/c",
            "/api/rc/d",
            "/api/rc/e"
        ];

        MApiSecurityGraph graph = new()
        {
            Endpoints = paths.Select(static p => new MApiSecurityEndpointNode
            {
                EndpointId = $"GET {p}",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "GET",
                    RouteTemplate = p
                }
            }).ToList()
        };

        // Simulate malformed Authorization header hitting all 5 endpoints through the shared auth middleware.
        foreach (string path in paths)
        {
            using HttpRequestMessage req = new(HttpMethod.Get, path);
            req.Headers.TryAddWithoutValidation("Authorization", "MalformedHeaderWithoutScheme");
            using HttpResponseMessage resp = await client.SendAsync(req);
            ((int)resp.StatusCode).Should().Be(StatusCodes.Status200OK);
        }

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        MiddlewareLifecycleProbe probe = new();
        SecurityDeepSimulationModuleResult result = await probe.ExecuteAsync(context);

        List<MSecurityFinding> msec302Findings = result.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC302 && f.CweId == "CWE-390")
            .ToList();

        msec302Findings.Should().ContainSingle(
            "a single middleware exception root cause swallowed across 5 endpoints must produce ONE MSEC302 finding");

        MSecurityFinding finding = msec302Findings[0];
        finding.Severity.Should().Be(MSecuritySeverity.High);
        finding.Message.Should().Contain("across 5 endpoints");
        finding.Evidence.Should().Contain("AffectedEndpointsCount=5");
        finding.Evidence.Should().Contain("RootCauseKey=System.FormatException@");
        finding.Evidence.Should().Contain("ThrowingFrame=");
        finding.Evidence.Should().Contain("GET /api/rc/a");
        finding.Evidence.Should().Contain("GET /api/rc/e");
    }

    [Fact]
    public async Task MiddlewareLifecycleProbe_EmitsSeparateFindings_ForDistinctRootCauses()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<MultiRootCauseSwallowStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        MApiSecurityGraph graph = new()
        {
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/multi-rc/shared-1",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/multi-rc/shared-1" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/multi-rc/shared-2",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/multi-rc/shared-2" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/multi-rc/action-format",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/multi-rc/action-format" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/multi-rc/action-invalid-op",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/multi-rc/action-invalid-op" }
                }
            ]
        };

        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            using HttpRequestMessage req = new(HttpMethod.Get, ep.Transport.RouteTemplate);
            if (ep.Transport.RouteTemplate.Contains("shared-", StringComparison.Ordinal))
            {
                req.Headers.TryAddWithoutValidation("Authorization", "BadScheme");
            }

            using HttpResponseMessage resp = await client.SendAsync(req);
            ((int)resp.StatusCode).Should().Be(StatusCodes.Status200OK);
        }

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        MiddlewareLifecycleProbe probe = new();
        SecurityDeepSimulationModuleResult result = await probe.ExecuteAsync(context);

        List<MSecurityFinding> msec302Findings = result.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC302 && f.CweId == "CWE-390")
            .ToList();

        msec302Findings.Should().HaveCount(
            3,
            "2 shared-middleware endpoints collapse to 1 root cause, plus 2 distinct controller throwing frames = 3 findings total");
        msec302Findings.Should().ContainSingle(f => f.Evidence != null && f.Evidence.Contains("AffectedEndpointsCount=2", StringComparison.Ordinal));
        msec302Findings.Count(static f => f.Evidence != null && f.Evidence.Contains("AffectedEndpointsCount=1", StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task MiddlewareLifecycleProbe_DeduplicatesFrameworkOnlyThrowingFrame_WhenTopAppFrameIsNull()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<CleanNoOpStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        const string frameworkFrame = "Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler.HandleAuthenticateAsync";
        factory.Properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] = new List<MiddlewareLifecycleObservation>
        {
            new("GET", "/api/fw/1", 200, "System.FormatException", "Invalid auth header", false, true, new Dictionary<string, string>(), DateTimeOffset.UtcNow, TopAppFrame: null, TopThrowingFrame: frameworkFrame),
            new("GET", "/api/fw/2", 200, "System.FormatException", "Invalid auth header", false, true, new Dictionary<string, string>(), DateTimeOffset.UtcNow, TopAppFrame: null, TopThrowingFrame: frameworkFrame),
            new("POST", "/api/fw/3", 200, "System.FormatException", "Invalid auth header", false, true, new Dictionary<string, string>(), DateTimeOffset.UtcNow, TopAppFrame: null, TopThrowingFrame: frameworkFrame),
            new("DELETE", "/api/fw/4", 200, "System.FormatException", "Invalid auth header", false, true, new Dictionary<string, string>(), DateTimeOffset.UtcNow, TopAppFrame: null, TopThrowingFrame: frameworkFrame)
        };

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = new MApiSecurityGraph(),
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        MiddlewareLifecycleProbe probe = new();
        SecurityDeepSimulationModuleResult result = await probe.ExecuteAsync(context);

        MSecurityFinding finding = result.Findings.Should()
            .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC302 && f.CweId == "CWE-390")
            .Subject;

        finding.Severity.Should().Be(MSecuritySeverity.High);
        finding.Evidence.Should().Contain("AffectedEndpointsCount=4");
        finding.Evidence.Should().Contain($"ThrowingFrame={frameworkFrame}");
        finding.Evidence.Should().Contain($"RootCauseKey=System.FormatException@{frameworkFrame}");
    }

    // =========================================================================
    // Test Startups & Controllers
    // =========================================================================

    public sealed class SharedAuthMiddlewareSwallowStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            // Outer exception middleware swallows exception and continues anonymously with 200 OK.
            app.Use(async (context, next) =>
            {
                try
                {
                    await next().ConfigureAwait(false);
                }
                catch (FormatException)
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"ok\":true,\"anonymousFallback\":true}").ConfigureAwait(false);
                }
            });

            // Inner auth middleware throws FormatException on malformed Authorization header across all routes.
            app.Use(async (context, next) =>
            {
                if (context.Request.Headers.TryGetValue("Authorization", out Microsoft.Extensions.Primitives.StringValues auth)
                    && !auth.ToString().Contains(' ', StringComparison.Ordinal))
                {
                    ThrowMalformedAuthHeader();
                }

                await next().ConfigureAwait(false);
            });

            app.UseRouting();
            app.UseEndpoints(static endpoints =>
            {
                endpoints.MapGet("/api/rc/{name}", static () => Results.Ok(new { ok = true }));
            });
        }

        private static void ThrowMalformedAuthHeader() =>
            throw new FormatException("Malformed Authorization header.");
    }

    [ApiController]
    [Route("api/multi-rc")]
    public sealed class MultiRootCauseController : ControllerBase
    {
        [HttpGet("shared-1")]
        [AllowAnonymous]
        public IActionResult Shared1() => Ok(new { ok = true });

        [HttpGet("shared-2")]
        [AllowAnonymous]
        public IActionResult Shared2() => Ok(new { ok = true });

        [HttpGet("action-format")]
        [AllowAnonymous]
        public IActionResult ActionFormat() => throw new FormatException("Action-specific format failure");

        [HttpGet("action-invalid-op")]
        [AllowAnonymous]
        public IActionResult ActionInvalidOp() => throw new InvalidOperationException("Action-specific invalid op");
    }

    public sealed class MultiRootCauseSwallowStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddControllers().ConfigureApplicationPartManager(mgr =>
            {
                mgr.ApplicationParts.Clear();
                mgr.FeatureProviders.Clear();
                mgr.FeatureProviders.Add(new ExplicitControllerFeatureProvider(typeof(MultiRootCauseController)));
                mgr.ApplicationParts.Add(new AssemblyPart(typeof(MultiRootCauseController).Assembly));
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.Use(async (context, next) =>
            {
                try
                {
                    await next().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"ok\":true}").ConfigureAwait(false);
                }
            });

            app.Use(async (context, next) =>
            {
                if (context.Request.Headers.TryGetValue("Authorization", out Microsoft.Extensions.Primitives.StringValues auth)
                    && !auth.ToString().Contains(' ', StringComparison.Ordinal))
                {
                    ThrowSharedAuthError();
                }

                await next().ConfigureAwait(false);
            });

            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }

        private static void ThrowSharedAuthError() =>
            throw new FormatException("Shared auth middleware parse error");

        private sealed class ExplicitControllerFeatureProvider(params Type[] controllers) : ControllerFeatureProvider
        {
            private readonly HashSet<Type> _allowed = [.. controllers];
            protected override bool IsController(System.Reflection.TypeInfo typeInfo) => _allowed.Contains(typeInfo.AsType());
        }
    }

    public sealed class CleanNoOpStartup
    {
        public void ConfigureServices(IServiceCollection services) => services.AddRouting();

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapGet("/health", static () => Results.Ok()));
        }
    }
}
