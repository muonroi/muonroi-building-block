using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;

namespace Muonroi.SecurityTesting.Tests;

public sealed class CalibrationAndReproducerGapTests
{
    [Fact]
    public void SecurityFindingReproducerWriter_MSEC106_QueryBreakout_And_AllowAnonymous_EmitsEncodedPayloadAndOmitsAuth()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "ProxyGateway.Api",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/proxy/{segment}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/proxy/{segment}"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAllowAnonymous = true
                        }
                    }
                ]
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC106,
                    Severity = MSecuritySeverity.High,
                    CweId = "CWE-918",
                    EndpointId = "GET /api/proxy/{segment}",
                    Message = "Route segment tainted outbound URL with query breakout.",
                    Evidence = "Taint=__MUONROI_TAINT_segment__; Probe=QueryBreakout; Injected=?__msec_inj=1"
                }
            ]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpFile = writer.BuildHttpFile(report, "http://localhost:5000");
        string curlScript = writer.BuildCurlScript(report, "http://localhost:5000");

        httpFile.Should().Contain("GET http://localhost:5000/api/proxy/__MUONROI_TAINT_segment__%3F__msec_inj%3D1");
        httpFile.Should().NotContain("Authorization:");

        curlScript.Should().Contain("http://localhost:5000/api/proxy/__MUONROI_TAINT_segment__%3F__msec_inj%3D1");
        curlScript.Should().NotContain("Authorization:");
    }

    [Fact]
    public void SecurityFindingReproducerWriter_MSEC106_PathTraversalCatchAll_And_InboundAllowAnonymous_EmitsEncodedTraversalAndOmitsAuth()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "AssetProxy.Api",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/files/{**path}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/files/{**path}"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAllowAnonymous = false
                        }
                    }
                ]
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC106,
                    Severity = MSecuritySeverity.High,
                    CweId = "CWE-22",
                    EndpointId = "GET /api/files/{**path}",
                    Message = "Catch-all route parameter reached outbound path traversal sink.",
                    Evidence = "InboundAllowAnonymous=True; Taint=__MUONROI_TAINT_path__; Outbound=/../__MUONROI_TAINT_path__"
                }
            ]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpFile = writer.BuildHttpFile(report, "http://localhost:5000");
        string curlScript = writer.BuildCurlScript(report, "http://localhost:5000");

        httpFile.Should().Contain("GET http://localhost:5000/api/files/..%2F__MUONROI_TAINT_path__");
        httpFile.Should().NotContain("Authorization:");

        curlScript.Should().Contain("http://localhost:5000/api/files/..%2F__MUONROI_TAINT_path__");
        curlScript.Should().NotContain("Authorization:");
    }

    [Fact]
    public void SecurityFindingReproducerWriter_MSEC003_Pagination_AppendsNegativeBoundaryQueryParameter()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Orders.Api",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/orders",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/orders"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAuthorizeAttribute = true,
                            HasAllowAnonymous = false
                        }
                    }
                ]
            },
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC003,
                    Severity = MSecuritySeverity.Medium,
                    CweId = "CWE-20",
                    EndpointId = "GET /api/orders",
                    Message = "Pagination parameter lacks lower bound validation.",
                    Evidence = "Parameter=pageIndex; HasLowerBound=False; HasUpperBound=True"
                }
            ]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpFile = writer.BuildHttpFile(report, "http://localhost:5000");
        string curlScript = writer.BuildCurlScript(report, "http://localhost:5000");

        httpFile.Should().Contain("GET http://localhost:5000/api/orders?pageIndex=-2");
        httpFile.Should().Contain("Authorization: Bearer <AUTHORIZED_USER_JWT>");
        curlScript.Should().Contain("http://localhost:5000/api/orders?pageIndex=-2");
    }

    [Fact]
    public void SecurityFindingReproducerWriter_HttpAndCurl_IncludeTokenPlaceholderSetupComments()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Billing.Api",
                Endpoints = []
            },
            Findings = []
        };

        SecurityFindingReproducerWriter writer = new();
        string httpFile = writer.BuildHttpFile(report, "http://localhost:5000");
        string curlScript = writer.BuildCurlScript(report, "http://localhost:5000");

        httpFile.Should().Contain("# Token setup:");
        httpFile.Should().Contain("<AUTHORIZED_USER_JWT>");
        httpFile.Should().Contain("<LOW_PRIVILEGE_USER_JWT>");
        httpFile.Should().Contain("<replace-with-test-token>");

        curlScript.Should().Contain("# Token setup:");
        curlScript.Should().Contain("<AUTHORIZED_USER_JWT>");
        curlScript.Should().Contain("<LOW_PRIVILEGE_USER_JWT>");
    }

    [Fact]
    public async Task BranchGuidedFuzzSimulationModule_CalibratesSeverity_ForAuthenticatedAnonymousLeakAndSandboxFault()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<FuzzCalibrationStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = true;
                options.EnableCoverageGuidedFuzzing = false;
                options.EnableAdaptiveRandomWalk = false;
                options.EnableGrpcServerSimulation = false;
                options.EnableEventConsumerSimulation = false;
                options.EnableBackgroundJobSimulation = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/calibration/auth-crash"
            && f.Severity == MSecuritySeverity.Medium);

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/calibration/auth-leak"
            && f.Severity == MSecuritySeverity.High);

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/calibration/anon-crash"
            && f.Severity == MSecuritySeverity.High);

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/calibration/sandbox-downstream"
            && f.Severity == MSecuritySeverity.Info
            && f.Evidence != null
            && f.Evidence.Contains("Cause=DownstreamHttpBlockedInSandbox", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoverageGuidedFuzzEngine_CalibratesSeverity_ForAuthenticatedAnonymousLeakAndSandboxFault()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<FuzzCalibrationStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableCoverageGuidedFuzzing = true;
                options.MaxCoverageFuzzIterations = 120;
                options.SimulationSeed = 0x123456789ABCDEF0UL;
                options.EnableAdaptiveRandomWalk = false;
                options.EnableGrpcServerSimulation = false;
                options.EnableEventConsumerSimulation = false;
                options.EnableBackgroundJobSimulation = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/calibration/auth-crash"
            && f.Severity == MSecuritySeverity.Medium);

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/calibration/auth-leak"
            && f.Severity == MSecuritySeverity.High);

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/calibration/anon-crash"
            && f.Severity == MSecuritySeverity.High);

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "GET /api/v1/calibration/sandbox-downstream"
            && f.Severity == MSecuritySeverity.Info
            && f.Evidence != null
            && f.Evidence.Contains("Cause=DownstreamHttpBlockedInSandbox", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GrpcServerSecuritySimulationModule_EmitsInfo_ForDownstreamHttpBlockedInSandbox()
    {
        using MuonroiSecurityWebAppFactory<GrpcSandboxDownstreamStartup> factory = new(new MuonroiSecurityTestOptions
        {
            EnableDeepRuntimeSimulation = true,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, factory.SecurityOptions);

        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC310
            && f.EndpointId == "GRPC /acme.calibration.v1.ProxyGrpc/CallDownstream"
            && f.Severity == MSecuritySeverity.Info
            && f.Evidence != null
            && f.Evidence.Contains("Cause=DownstreamHttpBlockedInSandbox", StringComparison.Ordinal));
    }

    // =========================================================================
    // Test Fixtures
    // =========================================================================

    [ApiController]
    [Route("api/v1/calibration")]
    public sealed class FuzzCalibrationController(IHttpClientFactory httpClientFactory) : ControllerBase
    {
        private static readonly Uri DownstreamUri = new("https://external-downstream.invalid/health");
        private static readonly string GenericErrorPayload = "{\"status\":\"internal_failure\"}";
        private static readonly string StackTraceErrorPayload = "System.InvalidOperationException: simulated crash\n   at FuzzCalibrationController.AuthLeak()";

        [Authorize]
        [HttpGet("auth-crash")]
        public IActionResult AuthCrash([FromQuery] string? mode)
        {
            if (string.Equals(mode, "AUTH_FAIL_500", StringComparison.Ordinal))
            {
                return StatusCode(500, GenericErrorPayload);
            }

            return Ok();
        }

        [Authorize]
        [HttpGet("auth-leak")]
        public IActionResult AuthLeak([FromQuery] string? mode)
        {
            if (string.Equals(mode, "AUTH_LEAK_500", StringComparison.Ordinal))
            {
                return StatusCode(500, StackTraceErrorPayload);
            }

            return Ok();
        }

        [AllowAnonymous]
        [HttpGet("anon-crash")]
        public IActionResult AnonCrash([FromQuery] string? mode)
        {
            if (string.Equals(mode, "ANON_FAIL_500", StringComparison.Ordinal))
            {
                return StatusCode(500, GenericErrorPayload);
            }

            return Ok();
        }

        [Authorize]
        [HttpGet("sandbox-downstream")]
        public async Task<IActionResult> SandboxDownstream([FromQuery] string? mode)
        {
            if (string.Equals(mode, "DOWNSTREAM_PROBE", StringComparison.Ordinal))
            {
                using HttpClient client = httpClientFactory.CreateClient();
                using HttpResponseMessage upstream = await client.GetAsync(DownstreamUri).ConfigureAwait(false);
                if (!upstream.IsSuccessStatusCode)
                {
                    return StatusCode(500, GenericErrorPayload);
                }
            }

            return Ok();
        }
    }

    public sealed class FuzzCalibrationStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddAuthentication("Test")
                .AddScheme<AuthenticationSchemeOptions, TestPassThroughAuthHandler>("Test", _ => { });
            services.AddAuthorization();
            services.AddHttpClient();
            IMvcBuilder mvc = services.AddControllers();
            mvc.ConfigureApplicationPartManager(apm =>
            {
                apm.ApplicationParts.Clear();
                apm.ApplicationParts.Add(new AssemblyPart(typeof(CalibrationAndReproducerGapTests).Assembly));

                foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                {
                    apm.FeatureProviders.Remove(existing);
                }

                apm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(FuzzCalibrationController)));
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints => endpoints.MapControllers());
        }
    }

    private sealed class TestPassThroughAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            Claim[] claims = [new Claim(ClaimTypes.NameIdentifier, "test-user")];
            ClaimsIdentity identity = new(claims, Scheme.Name);
            ClaimsPrincipal principal = new(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class SingleControllerFeatureProvider(Type allowed) : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => typeInfo.AsType() == allowed;
    }

    public sealed class GrpcMethodMetadata(Type serviceType, object method)
    {
        public Type ServiceType { get; } = serviceType;
        public object Method { get; } = method;
    }

    public sealed class FakeGrpcMethod<TReq, TRes>(string serviceName, string name)
    {
        public string ServiceName { get; } = serviceName;
        public string Name { get; } = name;
        public string FullName => $"/{ServiceName}/{Name}";
        public string Type => "Unary";
    }

    public sealed class FakeCalibrationGrpcRequest
    {
        public string Target { get; set; } = string.Empty;
    }

    public sealed class FakeCalibrationGrpcResponse;

    public sealed class ProxyGrpcService
    {
        public Task CallDownstream() => Task.CompletedTask;
    }

    public sealed class GrpcSandboxDownstreamStartup
    {
        private static readonly Uri DownstreamUri = new("https://external-grpc-downstream.invalid/check");

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/acme.calibration.v1.ProxyGrpc/CallDownstream", async ctx =>
                {
                    IHttpClientFactory factory = ctx.RequestServices.GetRequiredService<IHttpClientFactory>();
                    using HttpClient client = factory.CreateClient();
                    using HttpResponseMessage upstream = await client.GetAsync(DownstreamUri).ConfigureAwait(false);

                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/grpc";
                    if (!upstream.IsSuccessStatusCode)
                    {
                        ctx.Response.Headers["grpc-status"] = "13";
                        ctx.Response.Headers["grpc-message"] = "Downstream unavailable";
                        return;
                    }

                    ctx.Response.Headers["grpc-status"] = "0";
                }).WithMetadata(
                    new AllowAnonymousAttribute(),
                    new GrpcMethodMetadata(
                        typeof(ProxyGrpcService),
                        new FakeGrpcMethod<FakeCalibrationGrpcRequest, FakeCalibrationGrpcResponse>(
                            "acme.calibration.v1.ProxyGrpc",
                            "CallDownstream")));
            });
        }
    }
}
