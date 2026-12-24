using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave21GrpcAndMiddlewarePrecisionTests
{
    // =========================================================================
    // Task 1 (G1 / F1): MSEC305 Protobuf-Body Awareness & Anonymous Guard
    // =========================================================================

    [Fact]
    public async Task VirtualGrpcDownstreamHandler_CapturesRequestBodyBytes_AndContainsValueInProtobufPayload_HandlesWireFieldsAndCap()
    {
        VirtualGrpcDownstreamHandler handler = new("grpc.proto.local");

        // Build a valid Protobuf payload:
        // Field 1 (string, wireType=2): "order-123"
        // Field 2 (embedded message, wireType=2) containing Field 1 (string): "SITE_ALPHA"
        byte[] innerMsg = EncodeProtobufStringField(fieldNumber: 1, "SITE_ALPHA");
        byte[] outerMsg = [.. EncodeProtobufStringField(fieldNumber: 1, "order-123"), .. EncodeProtobufBytesField(fieldNumber: 2, innerMsg)];
        byte[] grpcFrame = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(outerMsg);

        VirtualGrpcDownstreamHandler.ContainsValueInProtobufPayload(grpcFrame, "site_alpha").Should().BeTrue();
        VirtualGrpcDownstreamHandler.ContainsValueInProtobufPayload(outerMsg, "SITE_ALPHA").Should().BeTrue();
        VirtualGrpcDownstreamHandler.ContainsValueInProtobufPayload(grpcFrame, "SITE_BETA").Should().BeFalse();
        VirtualGrpcDownstreamHandler.ContainsValueInProtobufPayload([0x00, 0x00, 0x00, 0x00, 0x00], "SITE_ALPHA").Should().BeFalse();
        VirtualGrpcDownstreamHandler.ContainsValueInProtobufPayload(null, "SITE_ALPHA").Should().BeFalse();

        // Verify SendAsync captures RequestBodyBytes (and caps oversized frames at 65,536 bytes)
        using HttpMessageInvoker invoker = new(handler);
        using HttpRequestMessage req = new(HttpMethod.Post, "http://grpc.proto.local/acme.v1.Tenant/Check")
        {
            Content = new ByteArrayContent(grpcFrame)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

        using HttpResponseMessage res = await invoker.SendAsync(req, CancellationToken.None);
        res.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

        handler.CapturedCalls.Should().ContainSingle();
        handler.CapturedCalls[0].RequestBodyBytes.Should().NotBeNull();
        handler.CapturedCalls[0].RequestBodyBytes.Should().Equal(grpcFrame);

        // Oversized body > 65,536 bytes is safely capped without throwing
        byte[] oversized = new byte[70000];
        oversized[0] = 0x00;
        using HttpRequestMessage bigReq = new(HttpMethod.Post, "http://grpc.proto.local/acme.v1.Tenant/Big")
        {
            Content = new ByteArrayContent(oversized)
        };
        bigReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

        using HttpResponseMessage bigRes = await invoker.SendAsync(bigReq, CancellationToken.None);
        bigRes.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        handler.CapturedCalls[1].RequestBodyBytes.Should().NotBeNull();
        handler.CapturedCalls[1].RequestBodyBytes!.Length.Should().Be(65536);
    }

    [Fact]
    public async Task VerifyConfusedDeputyMetadataAsync_RespectsProtobufBodyPropagation_AndAnonymousGuard_AndAnnotatesEvidenceWhenDropped()
    {
        VirtualGrpcDownstreamHandler virtualGrpc = new("grpc.wave21.local");

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpClient("Wave21Grpc", c => c.BaseAddress = new Uri("http://grpc.wave21.local"));
        builder.Services.AddVirtualGrpcDownstream(virtualGrpc);

        await using WebApplication app = builder.Build();

        // 1. Propagates tenant value inside the serialized Protobuf body (no metadata header)
        app.MapGet("/api/wave21/proto-propagated", async (HttpContext http, IHttpClientFactory factory) =>
        {
            string tenant = http.Request.Headers["X-Site-Code"].ToString();
            byte[] protoBody = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(
                EncodeProtobufStringField(fieldNumber: 1, tenant));

            HttpClient client = factory.CreateClient("Wave21Grpc");
            using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.v1.Orders/GetOrder")
            {
                Content = new ByteArrayContent(protoBody)
            };
            grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
            return Results.Ok(new { status = (int)grpcRes.StatusCode });
        });

        // 2. Anonymous pre-auth endpoint calling a tenant-verification lookup RPC (no auth principal)
        app.MapGet("/api/wave21/anon-tenant-verify", async (IHttpClientFactory factory) =>
        {
            HttpClient client = factory.CreateClient("Wave21Grpc");
            using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.v1.TenantDirectory/VerifyTenant")
            {
                Content = new ByteArrayContent([0, 0, 0, 0, 0])
            };
            grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
            return Results.Ok(new { status = (int)grpcRes.StatusCode });
        });

        // 3. Authenticated endpoint dropping tenant from BOTH metadata header and Protobuf body
        app.MapGet("/api/wave21/dropped-both", async (IHttpClientFactory factory) =>
        {
            HttpClient client = factory.CreateClient("Wave21Grpc");
            using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.v1.Billing/GetLedger")
            {
                Content = new ByteArrayContent([0, 0, 0, 0, 0])
            };
            grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
            return Results.Ok(new { status = (int)grpcRes.StatusCode });
        });

        await app.StartAsync();
        try
        {
            using HttpClient client = app.GetTestClient();
            VirtualGrpcDownstreamVerifier verifier = new();

            // A. Tenant propagated via Protobuf body -> ZERO MSEC305 findings
            IReadOnlyList<MSecurityFinding> protoFindings = await verifier.VerifyConfusedDeputyMetadataAsync(
                client,
                virtualGrpc,
                HttpMethod.Get,
                "/api/wave21/proto-propagated",
                "X-Site-Code",
                "SITE-ALPHA",
                req => req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "valid-jwt"));
            protoFindings.Should().BeEmpty();

            // B. Pre-auth anonymous tenant-verification RPC -> ZERO MSEC305 findings (even via 8-arg overload)
            IReadOnlyList<MSecurityFinding> lookupFindings = await verifier.VerifyConfusedDeputyMetadataAsync(
                client,
                virtualGrpc,
                HttpMethod.Get,
                "/api/wave21/anon-tenant-verify",
                "X-Site-Code",
                "SITE-ALPHA");
            lookupFindings.Should().BeEmpty();

            // C. Explicitly [AllowAnonymous] endpoint node calling tenant-verification lookup RPC with no auth principal -> ZERO MSEC305 findings
            MApiSecurityEndpointNode anonEndpoint = new()
            {
                EndpointId = "GET /api/wave21/anon-tenant-verify",
                EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
            };
            IReadOnlyList<MSecurityFinding> allowAnonFindings = await verifier.VerifyConfusedDeputyMetadataAsync(
                client,
                virtualGrpc,
                HttpMethod.Get,
                "/api/wave21/anon-tenant-verify",
                "X-Site-Code",
                "SITE-ALPHA",
                configureRequest: null,
                endpoint: anonEndpoint);
            allowAnonFindings.Should().BeEmpty();

            // D. Authenticated request dropping tenant from BOTH metadata and Protobuf body -> MSEC305 Critical with channel metadata
            IReadOnlyList<MSecurityFinding> droppedFindings = await verifier.VerifyConfusedDeputyMetadataAsync(
                client,
                virtualGrpc,
                HttpMethod.Get,
                "/api/wave21/dropped-both",
                "X-Site-Code",
                "SITE-ALPHA",
                req => req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "valid-jwt"));

            MSecurityFinding finding = droppedFindings.Should()
                .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC305 && f.Severity == MSecuritySeverity.Critical)
                .Subject;
            finding.Evidence.Should().Contain("DownstreamTargetKind=VirtualizedStub");
            finding.Evidence.Should().Contain("TenantPropagationChannel=Missing(MetadataAndProtobufBody)");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // =========================================================================
    // Task 2 (G6-b): MSEC306 Consolidated Per-Endpoint Grouping
    // =========================================================================

    [Fact]
    public async Task VerifyResilienceAsync_ConsolidatesChaosModesIntoOneFinding_MediumWithoutStackLeak_HighWithStackLeak()
    {
        VirtualGrpcDownstreamHandler virtualGrpc = new("grpc.chaos.local");

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpClient("ChaosGrpc", c => c.BaseAddress = new Uri("http://grpc.chaos.local"));
        builder.Services.AddVirtualGrpcDownstream(virtualGrpc);

        await using WebApplication app = builder.Build();

        // Returns clean HTTP 500 without leaking RpcException / stack trace
        app.MapGet("/api/wave21/chaos-clean-500", async (IHttpClientFactory factory) =>
        {
            HttpClient client = factory.CreateClient("ChaosGrpc");
            using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.v1.Billing/GetBalance")
            {
                Content = new ByteArrayContent([0, 0, 0, 0, 0])
            };
            grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

            using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
            string grpcStatus = ReadGrpcStatus(grpcRes);
            byte[] payload = await grpcRes.Content.ReadAsByteArrayAsync();
            if (grpcStatus != "0" || (payload.Length >= 5 && payload[4] == 0x7F))
            {
                return Results.Problem(title: "Internal server error", statusCode: 500);
            }

            return Results.Ok(new { ok = true });
        });

        // Returns HTTP 500 with raw RpcException stack trace leak
        app.MapGet("/api/wave21/chaos-leaky-500", async (IHttpClientFactory factory) =>
        {
            HttpClient client = factory.CreateClient("ChaosGrpc");
            using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.v1.Billing/GetBalance")
            {
                Content = new ByteArrayContent([0, 0, 0, 0, 0])
            };
            grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

            using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
            string grpcStatus = ReadGrpcStatus(grpcRes);
            byte[] payload = await grpcRes.Content.ReadAsByteArrayAsync();
            if (grpcStatus != "0" || (payload.Length >= 5 && payload[4] == 0x7F))
            {
                return Results.Problem(detail: "Grpc.Core.RpcException: fault   at BillingClient.Call()", statusCode: 500);
            }

            return Results.Ok(new { ok = true });
        });

        await app.StartAsync();
        try
        {
            using HttpClient client = app.GetTestClient();
            VirtualGrpcDownstreamVerifier verifier = new();

            IReadOnlyList<MSecurityFinding> clean500Findings = await verifier.VerifyResilienceAsync(
                client, virtualGrpc, HttpMethod.Get, "/api/wave21/chaos-clean-500");
            MSecurityFinding cleanFinding = clean500Findings.Should().ContainSingle().Subject;
            cleanFinding.RuleId.Should().Be(MSecurityRuleIds.MSEC306);
            cleanFinding.Severity.Should().Be(MSecuritySeverity.Medium);
            cleanFinding.Evidence.Should().Contain("FailedModes=[Unavailable, DeadlineExceeded, InternalError, CorruptedFrame] (4/4)");
            cleanFinding.Evidence.Should().Contain("ObservedStatus=500");
            cleanFinding.Evidence.Should().Contain("LeakedStackTrace=False");

            IReadOnlyList<MSecurityFinding> leaky500Findings = await verifier.VerifyResilienceAsync(
                client, virtualGrpc, HttpMethod.Get, "/api/wave21/chaos-leaky-500");
            MSecurityFinding leakyFinding = leaky500Findings.Should().ContainSingle().Subject;
            leakyFinding.RuleId.Should().Be(MSecurityRuleIds.MSEC306);
            leakyFinding.Severity.Should().Be(MSecuritySeverity.High);
            leakyFinding.Evidence.Should().Contain("FailedModes=[Unavailable, DeadlineExceeded, InternalError, CorruptedFrame] (4/4)");
            leakyFinding.Evidence.Should().Contain("ObservedStatus=500");
            leakyFinding.Evidence.Should().Contain("LeakedStackTrace=True");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // =========================================================================
    // Task 3 (G2 & G3 / F2 & F3): MSEC309 Separation & Posture + MSEC310 PhaseOutcomes & Context-Dependency
    // =========================================================================

    [Fact]
    public async Task GrpcServerSimulation_SeparatesOkFromInternal_PopulatesPhaseOutcomesAndExceptionSummary_AndCalibratesTriggerReachability()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false,
            AuthAdapter = new DelegateAuthAdapter("Wave21Owner", (req, _) =>
            {
                if (req.Persona == SecurityPersonaDescriptor.Anonymous)
                {
                    return Task.FromResult(SecurityAuthEnvelope.Anonymous());
                }

                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = req.Persona,
                    IsSupported = true,
                    BearerToken = "valid-owner-token",
                    TenantHeaderName = "TenantId",
                    TenantHeaderValue = "tenant-a",
                    SubjectUserId = "user-a",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["TenantId"] = "tenant-a",
                        ["UserIdentifier"] = "user-a",
                        ["Username"] = "alice"
                    }
                });
            })
        };

        using MuonroiSecurityWebAppFactory<Wave21GrpcServerStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();
        GrpcServerSecuritySimulationModule module = new(options);

        SecurityScenarioContext ctx = new()
        {
            HostContext = factory,
            Client = client,
            Graph = new MApiSecurityGraph(),
            AuthAdapter = options.AuthAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(ctx);

        // 1. Wave 22 H2: 1 consolidated Medium MSEC309 per service listing BOTH OK (0) and INTERNAL (13) unauthenticated RPCs,
        //    while excluding Unimplemented (12) and Protected (16).
        List<MSecurityFinding> msec309 = result.Findings.Where(static f => f.RuleId == MSecurityRuleIds.MSEC309).ToList();
        MSecurityFinding serviceFinding = msec309.Should().ContainSingle().Subject;
        serviceFinding.EndpointId.Should().Be("GRPC /acme.wave21.v1.PrecisionGrpc/*");
        serviceFinding.Severity.Should().Be(MSecuritySeverity.Medium);
        serviceFinding.Evidence.Should().Contain("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed");
        serviceFinding.Evidence.Should().Contain("ReachedWithoutAuthCount=3/5");
        serviceFinding.Evidence.Should().Contain("AnonymousOkCount=1");
        serviceFinding.Evidence.Should().Contain("AnonymousInternalCrashCount=2");
        serviceFinding.Evidence.Should().Contain("AnonymousOkRpcs=[AnonOkMethod]");
        serviceFinding.Evidence.Should().Contain("AnonymousInternalCrashRpcs=[EmptyContextOnlyCrash, DirectInputCrash]");
        serviceFinding.Evidence.Should().NotContain("UnimplementedMethod");
        serviceFinding.Evidence.Should().NotContain("ProtectedMethod");

        // 2. Wave 22 H4: MSEC310 for EmptyContextOnlyCrash -> Low with TriggerReachability=EmptyAmbientContextOnly
        MSecurityFinding ambientCrash = result.Findings.Should()
            .ContainSingle(f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave21.v1.PrecisionGrpc/EmptyContextOnlyCrash")
            .Subject;
        ambientCrash.Severity.Should().Be(MSecuritySeverity.Low);
        ambientCrash.Evidence.Should().Contain("TriggerReachability=EmptyAmbientContextOnly");
        ambientCrash.Evidence.Should().Contain("LeakedStackTrace=False");
        ambientCrash.Evidence.Should().Contain("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed");

        // 3. Wave 22 H4: MSEC310 for DirectInputCrash -> Medium (no stack trace leak) with TriggerReachability=DirectClientInput
        MSecurityFinding directCrash = result.Findings.Should()
            .ContainSingle(f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave21.v1.PrecisionGrpc/DirectInputCrash")
            .Subject;
        directCrash.Severity.Should().Be(MSecuritySeverity.Medium);
        directCrash.Evidence.Should().Contain("TriggerReachability=DirectClientInput");
        directCrash.Evidence.Should().Contain("LeakedStackTrace=False");
        directCrash.Evidence.Should().Contain("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed");

        // 4. AsyncSurfaceExecution records MUST populate PhaseOutcomes (all 4 required phases) and ExceptionSummary
        result.SurfaceRecords.Should().HaveCount(5);
        foreach (SecurityAsyncSurfaceRecord surface in result.SurfaceRecords)
        {
            surface.PhaseOutcomes.Should().NotBeNull();
            List<string> phaseNames = surface.PhaseOutcomes!.Select(static p => p.Phase).ToList();
            phaseNames.Should().Contain("AnonymousDefault");
            phaseNames.Should().Contain("AuthenticatedContext");
            phaseNames.Should().Contain("EmptyDefaultProtobuf");
            phaseNames.Should().Contain("TaintAndBoundaryProtobuf");
        }

        SecurityAsyncSurfaceRecord ambientSurface = result.SurfaceRecords.Single(static r => r.MemberName == "EmptyContextOnlyCrash");
        ambientSurface.Status.Should().Be("Crashed");
        ambientSurface.ExceptionSummary.Should().NotBeNullOrWhiteSpace();
        ambientSurface.PhaseOutcomes!.Single(static p => p.Phase == "AnonymousDefault").Outcome.Should().Be("Exception");
        ambientSurface.PhaseOutcomes!.Single(static p => p.Phase == "AuthenticatedContext").Outcome.Should().Be("Completed");

        SecurityAsyncSurfaceRecord directSurface = result.SurfaceRecords.Single(static r => r.MemberName == "DirectInputCrash");
        directSurface.Status.Should().Be("Crashed");
        directSurface.ExceptionSummary.Should().NotBeNullOrWhiteSpace();
    }

    // =========================================================================
    // Task 4 (G4 / F4): MSEC302 Structured Error-Envelope vs True Fail-Open
    // =========================================================================

    [Theory]
    [InlineData("{\"isSuccess\":false,\"errorCode\":\"ERR_INTERNAL\",\"statusCode\":500}", true, "isSuccess=false")]
    [InlineData("{\"success\":false,\"code\":\"E_TIMEOUT\"}", true, "success=false")]
    [InlineData("{\"succeeded\":false,\"status\":\"failed\"}", true, "succeeded=false")]
    [InlineData("{\"ok\":false,\"error\":{\"code\":\"DOMAIN_ERR\"}}", true, "ok=false")]
    [InlineData("{\"isSuccess\":false,\"errorCode\":\"TRUNC_500\",\"details\":\"truncated without closing brace", true, "isSuccess=false")]
    [InlineData("{\"isSuccess\":true,\"data\":{\"id\":1}}", false, null)]
    [InlineData("{\"ok\":true,\"swallowed\":true}", false, null)]
    [InlineData("plain text ok", false, null)]
    [InlineData("", false, null)]
    public void TryDetectStructuredErrorEnvelope_MatchesGenericConventionsAccurately(
        string responseBody,
        bool expectedDetected,
        string? expectedSummaryFragment)
    {
        bool detected = MiddlewareLifecycleProbe.TryDetectStructuredErrorEnvelope(responseBody, out string? summary);
        detected.Should().Be(expectedDetected);

        if (expectedDetected)
        {
            summary.Should().NotBeNullOrWhiteSpace();
            summary!.Should().Contain(expectedSummaryFragment!);
        }
        else
        {
            summary.Should().BeNull();
        }
    }

    [Fact]
    public async Task MiddlewareLifecycleProbe_EmitsLowForStructuredErrorEnvelopeHttp200_AndHighForTrueFailOpen()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<Wave21ErrorEnvelopeMiddlewareStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        MApiSecurityGraph graph = new()
        {
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/wave21/envelope-error",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/wave21/envelope-error"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/wave21/true-fail-open",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/wave21/true-fail-open"
                    }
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

        MiddlewareLifecycleProbe probe = new();
        SecurityDeepSimulationModuleResult result = await probe.ExecuteAsync(context);

        // 1. Structured error envelope with HTTP 200 -> Low, accurate wording, EnvelopeErrorStatus200=True
        MSecurityFinding envelopeFinding = result.Findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC302 && f.EndpointId == "GET /api/wave21/envelope-error")
            .Subject;
        envelopeFinding.Severity.Should().Be(MSecuritySeverity.Low);
        envelopeFinding.Message.Should().Contain("Middleware converted downstream exception");
        envelopeFinding.Message.Should().Contain("into a structured error envelope");
        envelopeFinding.Message.Should().Contain("with HTTP 200 OK instead of an error HTTP status code");
        envelopeFinding.Message.Should().NotContain("swallowed");
        envelopeFinding.Evidence.Should().Contain("EnvelopeErrorStatus200=True");
        envelopeFinding.Evidence.Should().Contain("EnvelopeSummary=isSuccess=false");
        envelopeFinding.Evidence.Should().Contain("ERR_DOMAIN_500");
        envelopeFinding.Evidence.Should().Contain("ResponseBodySnippet=");

        // 2. True fail-open ({"isSuccess":true}) with HTTP 200 -> High
        MSecurityFinding failOpenFinding = result.Findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC302 && f.EndpointId == "GET /api/wave21/true-fail-open")
            .Subject;
        failOpenFinding.Severity.Should().Be(MSecuritySeverity.High);
        failOpenFinding.Evidence.Should().Contain("EnvelopeErrorStatus200=False");
    }

    // =========================================================================
    // Helpers & Fixtures
    // =========================================================================

    private static byte[] EncodeProtobufStringField(int fieldNumber, string value)
        => EncodeProtobufBytesField(fieldNumber, Encoding.UTF8.GetBytes(value));

    private static byte[] EncodeProtobufBytesField(int fieldNumber, byte[] value)
    {
        List<byte> bytes = [];
        WriteVarint(bytes, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(bytes, (ulong)value.Length);
        bytes.AddRange(value);
        return [.. bytes];
    }

    private static void WriteVarint(List<byte> target, ulong value)
    {
        while (value >= 0x80)
        {
            target.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        target.Add((byte)value);
    }

    private static string ReadGrpcStatus(HttpResponseMessage response)
    {
        if (response.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? trailers))
        {
            return trailers.FirstOrDefault() ?? "0";
        }

        if (response.Headers.TryGetValues("grpc-status", out IEnumerable<string>? headers))
        {
            return headers.FirstOrDefault() ?? "0";
        }

        return "0";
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

    public sealed class Wave21GrpcReq
    {
        public string Code { get; set; } = string.Empty;
    }

    public sealed class Wave21GrpcRes;

    public sealed class PrecisionGrpcService
    {
        public Task AnonOkMethod() => Task.CompletedTask;
        public Task EmptyContextOnlyCrash() => Task.CompletedTask;
        public Task DirectInputCrash() => Task.CompletedTask;
        public Task UnimplementedMethod() => Task.CompletedTask;
        public Task ProtectedMethod() => Task.CompletedTask;
    }

    public sealed class Wave21GrpcServerStartup
    {
        public void ConfigureServices(IServiceCollection services) => services.AddRouting();

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                static Task Respond(HttpContext ctx, string grpcStatus, string? grpcMessage = null)
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = grpcStatus;
                    if (!string.IsNullOrEmpty(grpcMessage))
                    {
                        ctx.Response.Headers["grpc-message"] = Uri.EscapeDataString(grpcMessage);
                    }

                    return Task.CompletedTask;
                }

                // 1. Anonymous OK (0)
                endpoints.MapPost("/acme.wave21.v1.PrecisionGrpc/AnonOkMethod", ctx => Respond(ctx, "0"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(PrecisionGrpcService),
                        new FakeGrpcMethod<Wave21GrpcReq, Wave21GrpcRes>("acme.wave21.v1.PrecisionGrpc", "AnonOkMethod")));

                // 2. Crashes with INTERNAL (13) ONLY when ambient context headers are empty; succeeds (OK 0) when auth context is present
                endpoints.MapPost("/acme.wave21.v1.PrecisionGrpc/EmptyContextOnlyCrash", ctx =>
                {
                    bool hasContext = ctx.Request.Headers.ContainsKey("Authorization")
                        && ctx.Request.Headers.ContainsKey("TenantId")
                        && ctx.Request.Headers.ContainsKey("UserIdentifier");
                    return hasContext
                        ? Respond(ctx, "0")
                        : Respond(ctx, "13", "Exception was thrown by handler.");
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(PrecisionGrpcService),
                    new FakeGrpcMethod<Wave21GrpcReq, Wave21GrpcRes>("acme.wave21.v1.PrecisionGrpc", "EmptyContextOnlyCrash")));

                // 3. Crashes with INTERNAL (13) even when valid authenticated context metadata is supplied
                endpoints.MapPost("/acme.wave21.v1.PrecisionGrpc/DirectInputCrash", ctx =>
                    Respond(ctx, "13", "Unhandled domain crash on input"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(PrecisionGrpcService),
                        new FakeGrpcMethod<Wave21GrpcReq, Wave21GrpcRes>("acme.wave21.v1.PrecisionGrpc", "DirectInputCrash")));

                // 4. Unimplemented (12) — must NEVER trigger MSEC309
                endpoints.MapPost("/acme.wave21.v1.PrecisionGrpc/UnimplementedMethod", ctx =>
                    Respond(ctx, "12", "Method not implemented"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(PrecisionGrpcService),
                        new FakeGrpcMethod<Wave21GrpcReq, Wave21GrpcRes>("acme.wave21.v1.PrecisionGrpc", "UnimplementedMethod")));

                // 5. Protected returning UNAUTHENTICATED (16) anonymously, OK (0) with Authorization
                endpoints.MapPost("/acme.wave21.v1.PrecisionGrpc/ProtectedMethod", ctx =>
                {
                    bool hasValidBearer = string.Equals(
                        ctx.Request.Headers.Authorization.ToString(),
                        "Bearer valid-owner-token",
                        StringComparison.Ordinal);
                    return hasValidBearer ? Respond(ctx, "0") : Respond(ctx, "16", "Unauthenticated");
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(PrecisionGrpcService),
                    new FakeGrpcMethod<Wave21GrpcReq, Wave21GrpcRes>("acme.wave21.v1.PrecisionGrpc", "ProtectedMethod")));
            });
        }
    }

    [ApiController]
    [Route("api/wave21")]
    public sealed class Wave21ThrowingController : ControllerBase
    {
        [HttpGet("envelope-error")]
        [AllowAnonymous]
        public IActionResult EnvelopeError() => throw new InvalidOperationException("Domain validation failure");

        [HttpGet("true-fail-open")]
        [AllowAnonymous]
        public IActionResult TrueFailOpen() => throw new InvalidOperationException("Swallowed silently");
    }

    public sealed class Wave21ErrorEnvelopeMiddlewareStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddControllers().ConfigureApplicationPartManager(mgr =>
            {
                mgr.ApplicationParts.Clear();
                mgr.FeatureProviders.Clear();
                mgr.FeatureProviders.Add(new ExplicitControllerFeatureProvider(typeof(Wave21ThrowingController)));
                mgr.ApplicationParts.Add(new AssemblyPart(typeof(Wave21ThrowingController).Assembly));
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
                    if (context.Request.Path.StartsWithSegments("/api/wave21/envelope-error"))
                    {
                        await context.Response
                            .WriteAsync("{\"isSuccess\":false,\"errorCode\":\"ERR_DOMAIN_500\",\"statusCode\":500,\"errorMessages\":[{\"message\":\"Handled\"}]}")
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await context.Response
                            .WriteAsync("{\"isSuccess\":true,\"data\":{}}")
                            .ConfigureAwait(false);
                    }
                }
            });

            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }

        private sealed class ExplicitControllerFeatureProvider(params Type[] controllers) : ControllerFeatureProvider
        {
            private readonly HashSet<Type> _allowed = [.. controllers];
            protected override bool IsController(System.Reflection.TypeInfo typeInfo) => _allowed.Contains(typeInfo.AsType());
        }
    }
}
