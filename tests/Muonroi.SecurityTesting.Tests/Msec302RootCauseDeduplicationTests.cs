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
/// Regression tests verifying swallow-site root-cause deduplication for <c>MSEC302</c> (GAP 110-1):
/// one finding per distinct middleware swallow site (the component where the exception stops propagating
/// and turns into HTTP 200 OK), not one per endpoint or per throwing action.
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
            "one swallow middleware catching exceptions across 5 endpoints must produce ONE MSEC302 finding");

        MSecurityFinding finding = msec302Findings[0];
        finding.Severity.Should().Be(MSecuritySeverity.High);
        finding.Message.Should().Contain("across 5 endpoints");
        finding.Evidence.Should().Contain("AffectedEndpointsCount=5");
        finding.Evidence.Should().Contain("SwallowSite=");
        finding.Evidence.Should().Contain("ThrowingFrame=");
        finding.Evidence.Should().Contain("GET /api/rc/a");
        finding.Evidence.Should().Contain("GET /api/rc/e");
    }

    [Fact]
    public async Task MiddlewareLifecycleProbe_OneCatchAllMiddlewareSwallowingNDifferentThrowingActions_ProducesSingleFinding()
    {
        // GAP 110-1 generated variant: ONE global exception middleware returning 200,
        // N = 6 completely different throwing actions (distinct frames AND distinct exception types).
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<SingleCatchAllMiddlewareNDistinctThrowsStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        string[] paths =
        [
            "/api/variant/throw-1",
            "/api/variant/throw-2",
            "/api/variant/throw-3",
            "/api/variant/throw-4",
            "/api/variant/throw-5",
            "/api/variant/throw-6"
        ];

        MApiSecurityGraph graph = new()
        {
            Endpoints = paths.Select(static p => new MApiSecurityEndpointNode
            {
                EndpointId = $"GET {p}",
                Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = p }
            }).ToList()
        };

        foreach (string path in paths)
        {
            using HttpResponseMessage resp = await client.GetAsync(path);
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
            "one global catch-all middleware swallowing N=6 distinct throwing actions is ONE swallowing defect");

        MSecurityFinding finding = msec302Findings[0];
        finding.Severity.Should().Be(MSecuritySeverity.High);
        finding.Message.Should().Contain("across 6 endpoints");
        finding.Evidence.Should().Contain("AffectedEndpointsCount=6");
        finding.Evidence.Should().Contain("SwallowSite=");
        finding.Evidence.Should().Contain("GlobalCatchAllSwallowMiddleware");
        foreach (string path in paths)
        {
            finding.Evidence.Should().Contain($"GET {path}");
        }
    }

    [Fact]
    public async Task MiddlewareLifecycleProbe_TwoSeparateSwallowSites_ProducesTwoFindings()
    {
        // GAP 110-1 control: TWO distinct swallow-site middlewares in the pipeline
        // (SwallowSiteAMiddleware for /api/site-a/* and SwallowSiteBMiddleware for /api/site-b/*)
        // must produce TWO distinct MSEC302 High findings.
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<TwoDistinctSwallowSitesStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        string[] paths =
        [
            "/api/site-a/one",
            "/api/site-a/two",
            "/api/site-b/one",
            "/api/site-b/two",
            "/api/site-b/three"
        ];

        MApiSecurityGraph graph = new()
        {
            Endpoints = paths.Select(static p => new MApiSecurityEndpointNode
            {
                EndpointId = $"GET {p}",
                Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = p }
            }).ToList()
        };

        foreach (string path in paths)
        {
            using HttpResponseMessage resp = await client.GetAsync(path);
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

        msec302Findings.Should().HaveCount(2, "two separate swallow-site middlewares must produce two distinct MSEC302 findings");
        msec302Findings.Should().ContainSingle(f =>
            f.Evidence != null
            && f.Evidence.Contains("SwallowSiteAMiddleware", StringComparison.Ordinal)
            && f.Evidence.Contains("AffectedEndpointsCount=2", StringComparison.Ordinal));
        msec302Findings.Should().ContainSingle(f =>
            f.Evidence != null
            && f.Evidence.Contains("SwallowSiteBMiddleware", StringComparison.Ordinal)
            && f.Evidence.Contains("AffectedEndpointsCount=3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MiddlewareLifecycleProbe_DeduplicatesFrameworkOnlyThrowingFrame_WhenSwallowSiteAndTopAppFrameAreNull()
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
    // Test Startups, Middlewares & Controllers
    // =========================================================================

    public sealed class SharedAuthMiddlewareSwallowStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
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

    public sealed class GlobalCatchAllSwallowMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext context)
        {
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Swallows every downstream exception and leaves StatusCode at 200 OK.
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"handled\":true}").ConfigureAwait(false);
            }
        }
    }

    [ApiController]
    [Route("api/variant")]
    public sealed class DistinctThrowingActionsController : ControllerBase
    {
        [HttpGet("throw-1")]
        [AllowAnonymous]
        public IActionResult Throw1() => throw new InvalidOperationException("Action 1 failure");

        [HttpGet("throw-2")]
        [AllowAnonymous]
        public IActionResult Throw2() => throw new ArgumentException("Action 2 failure");

        [HttpGet("throw-3")]
        [AllowAnonymous]
        public IActionResult Throw3() => throw new FormatException("Action 3 failure");

        [HttpGet("throw-4")]
        [AllowAnonymous]
        public IActionResult Throw4() => throw new KeyNotFoundException("Action 4 failure");

        [HttpGet("throw-5")]
        [AllowAnonymous]
        public IActionResult Throw5() => throw new NullReferenceException("Action 5 failure");

        [HttpGet("throw-6")]
        [AllowAnonymous]
        public IActionResult Throw6() => throw new NotSupportedException("Action 6 failure");
    }

    public sealed class SingleCatchAllMiddlewareNDistinctThrowsStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddControllers().ConfigureApplicationPartManager(mgr =>
            {
                mgr.ApplicationParts.Clear();
                mgr.FeatureProviders.Clear();
                mgr.FeatureProviders.Add(new ExplicitControllerFeatureProvider(typeof(DistinctThrowingActionsController)));
                mgr.ApplicationParts.Add(new AssemblyPart(typeof(DistinctThrowingActionsController).Assembly));
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseMiddleware<GlobalCatchAllSwallowMiddleware>();
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class SwallowSiteAMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext context)
        {
            if (!context.Request.Path.StartsWithSegments("/api/site-a", StringComparison.OrdinalIgnoreCase))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (Exception)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsync("{\"swallowedBy\":\"A\"}").ConfigureAwait(false);
            }
        }
    }

    public sealed class SwallowSiteBMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext context)
        {
            if (!context.Request.Path.StartsWithSegments("/api/site-b", StringComparison.OrdinalIgnoreCase))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (Exception)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsync("{\"swallowedBy\":\"B\"}").ConfigureAwait(false);
            }
        }
    }

    public sealed class TwoDistinctSwallowSitesStartup
    {
        public void ConfigureServices(IServiceCollection services) => services.AddRouting();

        public void Configure(IApplicationBuilder app)
        {
            app.UseMiddleware<SwallowSiteAMiddleware>();
            app.UseMiddleware<SwallowSiteBMiddleware>();
            app.UseRouting();
            app.UseEndpoints(static endpoints =>
            {
                endpoints.MapGet("/api/site-a/one", static () => { throw new InvalidOperationException("A1"); });
                endpoints.MapGet("/api/site-a/two", static () => { throw new FormatException("A2"); });
                endpoints.MapGet("/api/site-b/one", static () => { throw new InvalidOperationException("B1"); });
                endpoints.MapGet("/api/site-b/two", static () => { throw new ArgumentException("B2"); });
                endpoints.MapGet("/api/site-b/three", static () => { throw new KeyNotFoundException("B3"); });
            });
        }
    }

    private sealed class ExplicitControllerFeatureProvider(params Type[] controllers) : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. controllers];
        protected override bool IsController(System.Reflection.TypeInfo typeInfo) => _allowed.Contains(typeInfo.AsType());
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
