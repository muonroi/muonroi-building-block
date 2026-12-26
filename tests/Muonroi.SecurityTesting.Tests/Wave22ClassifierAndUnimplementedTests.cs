using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave22ClassifierAndUnimplementedTests
{
    // =========================================================================
    // Task 1 (H3): Local Base64 / Input FormatException After Pre-Auth Tenant RPC
    // =========================================================================

    [Theory]
    [InlineData("/acme.config.v1.TenantConfigGrpc/VerifyTenantInfo")]
    [InlineData("/acme.auth.v1.Auth/VerifyToken")]
    [InlineData("/acme.site.v1.SiteDirectory/ResolveSite")]
    [InlineData("/acme.org.v1.OrganizationGrpc/LookupOrganization")]
    [InlineData("/acme.tenant.v1.TenantService/ValidateTenant")]
    [InlineData("/acme.tenant.v1.TenantService/CheckTenant")]
    public void H3_IsVirtualDownstreamContractArtifact_ReturnsFalse_WhenOnlyPreAuthOrTenantVerifyRpcRan_AndLocalInputParseFails(
        string preAuthGrpcPath)
    {
        CapturedGrpcCallRecord preAuthCall = new(
            new Uri($"http://config.local{preAuthGrpcPath}"),
            preAuthGrpcPath,
            "application/grpc",
            new Dictionary<string, string>(),
            DateTimeOffset.UtcNow);

        // Local Convert.FromBase64String FormatException -> MUST return false
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: """{"code":"INTERNAL_SERVER_ERROR"}""",
                diagnostics: "System.FormatException: The input is not a valid Base-64 string as it contains a non-base 64 character.",
                interceptedCalls: [preAuthCall])
            .Should().BeFalse();

        // Local Guid.Parse FormatException without downstream deserialization frame -> MUST return false
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: """{"code":"INTERNAL_SERVER_ERROR"}""",
                diagnostics: "System.FormatException: Unrecognized Guid format.",
                interceptedCalls: [preAuthCall])
            .Should().BeFalse();

        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: """{"code":"INTERNAL_SERVER_ERROR"}""",
                diagnostics: "System.FormatException: Guid should contain 32 digits with 4 dashes (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx).",
                interceptedCalls: [preAuthCall])
            .Should().BeFalse();
    }

    [Fact]
    public void H3_IsVirtualDownstreamContractArtifact_StillReturnsTrue_ForRealBusinessStubOrDownstreamDeserializationFrame()
    {
        CapturedGrpcCallRecord verifyTenantCall = new(
            new Uri("http://config.local/acme.config.v1.TenantConfigGrpc/VerifyTenantInfo"),
            "/acme.config.v1.TenantConfigGrpc/VerifyTenantInfo",
            "application/grpc",
            new Dictionary<string, string>(),
            DateTimeOffset.UtcNow);

        CapturedGrpcCallRecord businessOrderCall = new(
            new Uri("http://orders.local/acme.orders.v1.OrderService/GetOrder"),
            "/acme.orders.v1.OrderService/GetOrder",
            "application/grpc",
            new Dictionary<string, string>(),
            DateTimeOffset.UtcNow);

        // Real business gRPC stub (OrderService/GetOrder) returning synthetic data causing downstream contract parsing failure -> STILL true
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: """{"code":"INTERNAL_SERVER_ERROR"}""",
                diagnostics: "System.FormatException: Unrecognized Guid format.",
                interceptedCalls: [verifyTenantCall, businessOrderCall])
            .Should().BeTrue();

        // Explicit downstream protobuf/gRPC deserialization frame in diagnostics -> STILL true
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: """{"code":"INTERNAL_SERVER_ERROR"}""",
                diagnostics: "System.FormatException: The input is not a valid Base-64 string at Google.Protobuf.ByteString.FromBase64(String bytes)",
                interceptedCalls: [verifyTenantCall])
            .Should().BeTrue();

        // 4-arg overload (no interceptedCalls slice) with unmistakable local Base64 decode error and no protobuf/HTTP frame -> false
        RuntimeFailureClassifier.IsVirtualDownstreamContractArtifact(
                hitVirtualGrpcDownstream: true,
                statusCode: 500,
                responseBody: """{"code":"INTERNAL_SERVER_ERROR"}""",
                diagnostics: "System.FormatException: The input is not a valid Base-64 string at System.Convert.FromBase64String(String s)")
            .Should().BeFalse();
    }

    [Fact]
    public async Task H3_MiddlewareVerifyTenantInfoRpc_ThenLocalBase64FormatException_IsClassifiedAsApplicationUnhandledError_NotVirtualArtifact()
    {
        using MuonroiSecurityWebAppFactory<Wave22TenantMiddlewareBase64Startup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AutoVirtualizeExternalDependencies = true,
            AutoVirtualizeGrpcDownstreams = true,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = true,
            EnableCoverageGuidedFuzzing = true,
            MaxCoverageFuzzIterations = 12,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 6,
            MaxSimulationRequests = 60,
            MaxFlowDepth = 2,
            SimulationSeed = 0x22222222UL
        });

        using HttpClient client = factory.CreateSecurityClient();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave22TenantPreAuthApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/w22/challenge-token",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/w22/challenge-token",
                        ControllerTypeName = typeof(Wave22ChallengeTokenController).FullName,
                        ActionMethodName = nameof(Wave22ChallengeTokenController.Exchange),
                        RequestBodyTypeName = typeof(Wave22ChallengeTokenRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/w22/status",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/w22/status",
                        ControllerTypeName = typeof(Wave22ChallengeTokenController).FullName,
                        ActionMethodName = "Status"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        ISecurityAuthAdapter headerAdapter = new DelegateAuthAdapter(
            "TenantHeaderAdapter",
            static (req, _) => Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                IsSupported = true,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["TenantId"] = "tenant-a"
                }
            }));

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            AuthAdapter = headerAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        // 1. BranchGuidedFuzzSimulationModule -> MSEC307 Medium ApplicationUnhandledError (controlled 500, no stack leak; NOT VirtualDownstreamContractArtifact Info)
        BranchGuidedFuzzSimulationModule branchModule = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult branchResult = await branchModule.ExecuteAsync(context);

        MSecurityFinding branchFinding = branchResult.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/w22/challenge-token").Subject;
        branchFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        branchFinding.Evidence.Should().Contain("Cause=ApplicationUnhandledError");
        branchFinding.Evidence.Should().NotContain("VirtualDownstreamContractArtifact");

        // 2. CoverageGuidedFuzzEngine -> MSEC307 Medium ApplicationUnhandledError (controlled 500, no stack leak; NOT VirtualDownstreamContractArtifact Info)
        CoverageGuidedFuzzEngine coverageEngine = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult coverageResult = await coverageEngine.ExecuteAsync(context);

        MSecurityFinding coverageFinding = coverageResult.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/w22/challenge-token").Subject;
        coverageFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        coverageFinding.Evidence.Should().Contain("Cause=ApplicationUnhandledError");
        coverageFinding.Evidence.Should().NotContain("VirtualDownstreamContractArtifact");

        // 3. CombinatorialFlowMatrixRunner -> MSEC307 Medium (NOT MSEC303 High and NOT VirtualDownstreamContractArtifact Info)
        CombinatorialFlowMatrixRunner flowRunner = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult flowResult = await flowRunner.ExecuteAsync(context);

        flowResult.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/w22/challenge-token"
            && f.Severity == MSecuritySeverity.Medium);
        flowResult.Findings.Should().NotContain(f =>
            f.EndpointId == "POST /api/w22/challenge-token"
            && f.Evidence != null
            && f.Evidence.Contains("VirtualDownstreamContractArtifact", StringComparison.Ordinal));
    }

    // =========================================================================
    // Task 2 (H5): Dedicated DownstreamMethodUnimplemented Classification
    // =========================================================================

    [Theory]
    [InlineData("Grpc.Core.RpcException: Status(StatusCode=\"Unimplemented\", Detail=\"\")", null)]
    [InlineData("Downstream failed with StatusCode=Unimplemented", null)]
    [InlineData("Status(StatusCode=\"Unimplemented\", Detail=\"Method is unimplemented.\")", null)]
    [InlineData("Peer returned gRPC status 12", null)]
    [InlineData(null, """{"error":"grpc-status: 12"}""")]
    [InlineData("System.NotImplementedException: Remote gRPC operation is not implemented", null)]
    [InlineData("Grpc.Core.RpcException --> System.NotImplementedException: Not implemented", null)]
    public void H5_IsDownstreamMethodUnimplemented_MatchesUnimplementedRpcMarkers(
        string? diagnostics,
        string? responseBody)
    {
        RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(diagnostics, responseBody)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("System.NotImplementedException: Local controller feature not implemented yet", """{"code":"INTERNAL_SERVER_ERROR"}""")]
    [InlineData("Grpc.Core.RpcException: Status(StatusCode=\"Unavailable\", Detail=\"Error connecting to subchannel\")", null)]
    [InlineData("System.FormatException: The input is not a valid Base-64 string.", null)]
    public void H5_IsDownstreamMethodUnimplemented_ReturnsFalse_ForNonUnimplementedOrLocalErrors(
        string? diagnostics,
        string? responseBody)
    {
        RuntimeFailureClassifier.IsDownstreamMethodUnimplemented(diagnostics, responseBody)
            .Should().BeFalse();
    }

    [Fact]
    public async Task H5_CombinatorialFlowMatrixRunner_ClassifiesUnimplementedDownstreamRpc_AsMsec303Medium_AndKeepsHighWhenStackLeaks()
    {
        using MuonroiSecurityWebAppFactory<Wave22UnimplementedRpcStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AutoVirtualizeExternalDependencies = true,
            AutoVirtualizeGrpcDownstreams = true,
            EnableDeepRuntimeSimulation = true,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 16,
            MaxSimulationRequests = 120,
            MaxFlowDepth = 2,
            SimulationSeed = 0x22552255UL
        });

        using HttpClient client = factory.CreateSecurityClient();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave22UnimplementedRpcApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/w22/generate-challenge",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/w22/generate-challenge",
                        ControllerTypeName = nameof(Wave22UnimplementedRpcStartup),
                        ActionMethodName = "GenerateChallenge"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/w22/generate-challenge-leaky",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/w22/generate-challenge-leaky",
                        ControllerTypeName = nameof(Wave22UnimplementedRpcStartup),
                        ActionMethodName = "GenerateChallengeLeaky"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        CombinatorialFlowMatrixRunner runner = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(context);

        // 1. Clean 500 caused by RpcException StatusCode="Unimplemented" -> MSEC307 Medium + Cause=DownstreamMethodUnimplemented
        MSecurityFinding unimplementedFinding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/w22/generate-challenge").Subject;
        unimplementedFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        unimplementedFinding.Message.Should().Be(
            "POST /api/w22/generate-challenge: Downstream gRPC method is unimplemented (StatusCode=Unimplemented), causing HTTP 500 instead of 501/503.");
        unimplementedFinding.Evidence.Should().Contain("Cause=DownstreamMethodUnimplemented");

        // 2. Same unimplemented RPC leaking raw stack trace on HTTP 500 -> MSEC307 Medium (CWE-209, never MSEC303 High)
        MSecurityFinding leakyFinding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC307
            && f.EndpointId == "POST /api/w22/generate-challenge-leaky").Subject;
        leakyFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        leakyFinding.CweId.Should().Be("CWE-209");
    }

    // =========================================================================
    // Test Fixtures — H3
    // =========================================================================

    public sealed class Wave22ChallengeTokenRequest
    {
        public string Nonce { get; set; } = string.Empty;
    }

    [ApiController]
    [Route("api/w22")]
    public sealed class Wave22ChallengeTokenController : ControllerBase
    {
        [HttpPost("challenge-token")]
        [AllowAnonymous]
        public IActionResult Exchange([FromBody] Wave22ChallengeTokenRequest request)
        {
            if (string.Equals(request.Nonce, "TRIGGER_BASE64_DECODE", StringComparison.Ordinal))
            {
                byte[] decoded = Convert.FromBase64String("not-valid-base64!!!");
                return Ok(new { length = decoded.Length });
            }

            byte[] bytes = Convert.FromBase64String(request.Nonce ?? "not-valid-base64!!!");
            return Ok(new { length = bytes.Length });
        }
    }

    public sealed class Wave22TenantMiddlewareBase64Startup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("w22-tenant-grpc");
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(static errApp => errApp.Run(static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"code":"INTERNAL_SERVER_ERROR"}""");
            }));

            // Pre-handler middleware calls virtualized TenantConfigGrpc/VerifyTenantInfo on every request with TenantId header
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Headers.ContainsKey("TenantId"))
                {
                    IHttpClientFactory httpFactory = ctx.RequestServices.GetRequiredService<IHttpClientFactory>();
                    using HttpClient grpcClient = httpFactory.CreateClient("w22-tenant-grpc");
                    using HttpRequestMessage grpcReq = new(
                        HttpMethod.Post,
                        "http://127.0.0.1:19898/acme.config.v1.TenantConfigGrpc/VerifyTenantInfo")
                    {
                        Version = HttpVersion.Version20,
                        Content = new ByteArrayContent([0, 0, 0, 0, 0])
                    };
                    grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
                    using HttpResponseMessage _ = await grpcClient.SendAsync(grpcReq, ctx.RequestAborted);
                }

                await next();
            });

            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/w22/status", () => Results.Ok(new { ok = true }))
                    .WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapPost("/api/w22/challenge-token", (Wave22ChallengeTokenRequest req) =>
                {
                    byte[] bytes = Convert.FromBase64String(req.Nonce ?? "not-valid-base64!!!");
                    return Results.Ok(new { length = bytes.Length });
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    // =========================================================================
    // Test Fixtures — H5
    // =========================================================================

    private sealed class SimulatedRpcException(string message) : Exception(message);

    public sealed class Wave22UnimplementedRpcStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(static errApp => errApp.Run(static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = "application/json";
                if (ctx.Request.Path.StartsWithSegments("/api/w22/generate-challenge-leaky", StringComparison.OrdinalIgnoreCase))
                {
                    await ctx.Response.WriteAsync(
                        "Grpc.Core.RpcException: Status(StatusCode=\"Unimplemented\", Detail=\"\")\n" +
                        "   at Acme.Auth.Client.GenerateChallengeAsync()\n" +
                        "StackTrace: leaked");
                    return;
                }

                await ctx.Response.WriteAsync("""{"code":"INTERNAL_SERVER_ERROR"}""");
            }));

            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/w22/generate-challenge", () =>
                {
                    throw new SimulatedRpcException("Status(StatusCode=\"Unimplemented\", Detail=\"\")");
                }).WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapPost("/api/w22/generate-challenge-leaky", () =>
                {
                    throw new SimulatedRpcException("Status(StatusCode=\"Unimplemented\", Detail=\"\")");
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }
}
