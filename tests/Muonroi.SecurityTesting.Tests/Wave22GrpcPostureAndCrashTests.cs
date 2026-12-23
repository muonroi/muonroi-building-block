using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave22GrpcPostureAndCrashTests
{
    // =========================================================================
    // Task 1 (H2): MSEC309 Never Drop Unauthenticated RPCs that Crashed with
    // INTERNAL (13) + Service-Level Consolidation with Explicit Buckets
    // =========================================================================

    [Fact]
    public async Task GrpcServerSimulation_H2_ConsolidatesUnauthenticatedServiceIntoOneMediumMsec309_IncludingInternalCrashesAndExcludingUnauthenticatedOrUnimplemented()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false
        };

        using MuonroiSecurityWebAppFactory<Wave22H2IdentityGrpcStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();
        GrpcServerSecuritySimulationModule module = new(options);

        SecurityScenarioContext ctx = new()
        {
            HostContext = factory,
            Client = client,
            Graph = new MApiSecurityGraph(),
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(ctx);

        // Exactly 1 consolidated Medium MSEC309 finding for the entire service (no duplicate per-RPC spam)
        List<MSecurityFinding> msec309Findings = result.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC309)
            .ToList();

        MSecurityFinding finding = msec309Findings.Should().ContainSingle().Subject;
        finding.Severity.Should().Be(MSecuritySeverity.Medium);
        finding.EndpointId.Should().Be("GRPC /acme.wave22.v1.IdentityGrpc/*");
        finding.LocationMember.Should().Be("*");

        // Verify zero dropped RPCs across ALL 3 buckets + accurate counts
        finding.Evidence.Should().NotBeNull();
        finding.Evidence.Should().Contain("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed");
        finding.Evidence.Should().Contain("ReachedWithoutAuthCount=4/7");
        finding.Evidence.Should().Contain("AnonymousOkCount=1");
        finding.Evidence.Should().Contain("AnonymousInternalCrashCount=2");
        finding.Evidence.Should().Contain("AnonymousOtherHandlerStatusCount=1");
        finding.Evidence.Should().Contain("AnonymousOkRpcs=[GetProfile]");
        finding.Evidence.Should().Contain("AnonymousInternalCrashRpcs=[DeleteUser, CreateOrUpdateUser]");
        finding.Evidence.Should().Contain("AnonymousOtherHandlerStatusRpcs=[FindUserByCode]");

        // Verify UNAUTHENTICATED (16), UNIMPLEMENTED (12), [AllowAnonymous], and [Authorize]-protected INTERNAL (13) are excluded
        finding.Evidence.Should().NotContain("ProtectedUnauthenticated");
        finding.Evidence.Should().NotContain("LegacyUnimplemented");
        finding.Evidence.Should().NotContain("PublicHealthPing");
        finding.Evidence.Should().NotContain("ProtectedAuthorizeInternalCrash");
    }

    // =========================================================================
    // Task 2 (H4): MSEC310 Consistent Severity Calibration + Root Exception &
    // TopAppFrame Capture Behind RpcException Wrapper Interceptor
    // =========================================================================

    [Fact]
    public async Task GrpcServerSimulation_H4_CalibratesMsec310Severity_AndCapturesRootExceptionAndTopAppFrameBehindRpcExceptionInterceptor()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false,
            AuthAdapter = new DelegateAuthAdapter("Wave22Owner", static (req, _) =>
            {
                if (req.Persona == SecurityPersonaDescriptor.Anonymous)
                {
                    return Task.FromResult(SecurityAuthEnvelope.Anonymous());
                }

                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = req.Persona,
                    IsSupported = true,
                    BearerToken = "valid-wave22-token",
                    TenantHeaderName = "TenantId",
                    TenantHeaderValue = "tenant-wave22",
                    SubjectUserId = "user-wave22",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["TenantId"] = "tenant-wave22",
                        ["UserIdentifier"] = "user-wave22"
                    }
                });
            })
        };

        using MuonroiSecurityWebAppFactory<Wave22H4CrashGrpcStartup> factory = new(options);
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

        // 1. DirectClientInput without stack trace leak -> Medium + real FormatException & TopAppFrame captured behind RpcException wrapper + secrets scrubbed
        MSecurityFinding directCrash = result.Findings.Should()
            .ContainSingle(static f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave22.v1.CrashGrpc/AuthenticateDirectCrash")
            .Subject;

        directCrash.Severity.Should().Be(MSecuritySeverity.Medium);
        directCrash.Evidence.Should().Contain("TriggerReachability=DirectClientInput");
        directCrash.Evidence.Should().Contain("LeakedStackTrace=False");
        directCrash.Evidence.Should().Contain("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed");
        directCrash.Evidence.Should().Contain("GrpcMessage=Service call failed; use the trace ID to locate the error");
        directCrash.Evidence.Should().Contain("RootExceptionType=System.FormatException");
        directCrash.Evidence.Should().Contain("TopAppFrame=");
        directCrash.Evidence.Should().Contain("AuthenticateDirectCrashCore");
        directCrash.Evidence.Should().Contain("RootExceptionMessage=");
        directCrash.Evidence.Should().Contain("[REDACTED]");
        directCrash.Evidence.Should().Contain("[REDACTED_JWT]");
        directCrash.Evidence.Should().NotContain("SuperSecretToken999");
        directCrash.Evidence.Should().NotContain("MyPassword123!");
        directCrash.Evidence.Should().NotContain("eyJhbGciOiJIUzI1NiJ9");

        SecurityAsyncSurfaceRecord directSurface = result.SurfaceRecords
            .Single(static r => r.MemberName == "AuthenticateDirectCrash");
        directSurface.Status.Should().Be("Crashed");
        directSurface.ExceptionSummary.Should().NotBeNullOrWhiteSpace();
        directSurface.ExceptionSummary.Should().Contain("System.FormatException");
        directSurface.ExceptionSummary.Should().Contain("AuthenticateDirectCrashCore");
        directSurface.ExceptionSummary.Should().NotContain("SuperSecretToken999");
        directSurface.ExceptionSummary.Should().NotContain("MyPassword123!");

        // 2. EmptyAmbientContextOnly (crashes only when ambient context headers are missing; succeeds with AuthenticatedContext) -> Low
        MSecurityFinding ambientCrash = result.Findings.Should()
            .ContainSingle(static f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave22.v1.CrashGrpc/AmbientContextOnlyCrash")
            .Subject;

        ambientCrash.Severity.Should().Be(MSecuritySeverity.Low);
        ambientCrash.Evidence.Should().Contain("TriggerReachability=EmptyAmbientContextOnly");
        ambientCrash.Evidence.Should().Contain("LeakedStackTrace=False");
        ambientCrash.Evidence.Should().Contain("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed");
        ambientCrash.Evidence.Should().Contain("RootExceptionType=System.InvalidOperationException");
        ambientCrash.Evidence.Should().Contain("TopAppFrame=");
        ambientCrash.Evidence.Should().Contain("AmbientContextOnlyCrashCore");

        SecurityAsyncSurfaceRecord ambientSurface = result.SurfaceRecords
            .Single(static r => r.MemberName == "AmbientContextOnlyCrash");
        ambientSurface.Status.Should().Be("Crashed");
        ambientSurface.ExceptionSummary.Should().Contain("System.InvalidOperationException");
        ambientSurface.ExceptionSummary.Should().Contain("AmbientContextOnlyCrashCore");

        // 3. LeakedStackTrace=True -> High + real ArgumentException & TopAppFrame captured
        MSecurityFinding leakyCrash = result.Findings.Should()
            .ContainSingle(static f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave22.v1.CrashGrpc/LeakyCrash")
            .Subject;

        leakyCrash.Severity.Should().Be(MSecuritySeverity.High);
        leakyCrash.Evidence.Should().Contain("LeakedStackTrace=True");
        leakyCrash.Evidence.Should().Contain("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed");
        leakyCrash.Evidence.Should().Contain("RootExceptionType=System.ArgumentException");
        leakyCrash.Evidence.Should().Contain("TopAppFrame=");
        leakyCrash.Evidence.Should().Contain("LeakyCrashCore");
    }

    [Fact]
    public void ScrubSensitiveText_RedactsSecretsTokensPasswordsAndJwts_WhilePreservingDiagnostics()
    {
        string input = "Auth failed for user alice: password=P@ssw0rd! token=tok_live_abc123 api_key=\"k-999\" Bearer opaque_secret_xyz jwt=eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ1MSJ9.sig123456789";

        string scrubbed = GrpcServerSecuritySimulationModule.ScrubSensitiveText(input);

        scrubbed.Should().Contain("Auth failed for user alice:");
        scrubbed.Should().Contain("password=[REDACTED]");
        scrubbed.Should().Contain("token=[REDACTED]");
        scrubbed.Should().Contain("api_key=[REDACTED]");
        scrubbed.Should().Contain("Bearer [REDACTED]");
        scrubbed.Should().Contain("[REDACTED_JWT]");
        scrubbed.Should().NotContain("P@ssw0rd!");
        scrubbed.Should().NotContain("tok_live_abc123");
        scrubbed.Should().NotContain("k-999");
        scrubbed.Should().NotContain("opaque_secret_xyz");
        scrubbed.Should().NotContain("eyJhbGciOiJIUzI1NiJ9");
    }

    // =========================================================================
    // Fixtures
    // =========================================================================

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

    public sealed class Wave22Req
    {
        public string Input { get; set; } = string.Empty;
    }

    public sealed class Wave22Res;

    /// <summary>
    /// Simulates <c>Grpc.Core.RpcException</c> thrown by a server exception interceptor without referencing Grpc.Core.
    /// </summary>
    public sealed class RpcException(string message) : Exception(message);

    public sealed class Wave22IdentityGrpcService
    {
        public Task GetProfile() => Task.CompletedTask;
        public Task DeleteUser() => Task.CompletedTask;
        public Task CreateOrUpdateUser() => Task.CompletedTask;
        public Task FindUserByCode() => Task.CompletedTask;
        public Task ProtectedAuthorizeInternalCrash() => Task.CompletedTask;
        public Task ProtectedUnauthenticated() => Task.CompletedTask;
        public Task LegacyUnimplemented() => Task.CompletedTask;
        public Task PublicHealthPing() => Task.CompletedTask;
    }

    public sealed class Wave22H2IdentityGrpcStartup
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

                // 1. OK (0) without auth
                endpoints.MapPost("/acme.wave22.v1.IdentityGrpc/GetProfile", ctx => Respond(ctx, "0"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave22IdentityGrpcService),
                        new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.IdentityGrpc", "GetProfile")));

                // 2. INTERNAL (13) without auth (must NOT be dropped from MSEC309!)
                endpoints.MapPost("/acme.wave22.v1.IdentityGrpc/DeleteUser", ctx => Respond(ctx, "13", "Service call failed"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave22IdentityGrpcService),
                        new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.IdentityGrpc", "DeleteUser")));

                // 3. INTERNAL (13) without auth (must NOT be dropped from MSEC309!)
                endpoints.MapPost("/acme.wave22.v1.IdentityGrpc/CreateOrUpdateUser", ctx => Respond(ctx, "13", "Service call failed"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave22IdentityGrpcService),
                        new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.IdentityGrpc", "CreateOrUpdateUser")));

                // 4. INVALID_ARGUMENT (3) without auth -> AnonymousOtherHandlerStatusRpcs
                endpoints.MapPost("/acme.wave22.v1.IdentityGrpc/FindUserByCode", ctx => Respond(ctx, "3", "Code is required"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave22IdentityGrpcService),
                        new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.IdentityGrpc", "FindUserByCode")));

                // 5. [Authorize] metadata present + INTERNAL (13) -> must NOT be counted as missing auth
                endpoints.MapPost("/acme.wave22.v1.IdentityGrpc/ProtectedAuthorizeInternalCrash", ctx => Respond(ctx, "13", "Auth middleware error"))
                    .WithMetadata(
                        new AuthorizeAttribute(),
                        new GrpcMethodMetadata(
                            typeof(Wave22IdentityGrpcService),
                            new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.IdentityGrpc", "ProtectedAuthorizeInternalCrash")));

                // 6. UNAUTHENTICATED (16) -> excluded from MSEC309
                endpoints.MapPost("/acme.wave22.v1.IdentityGrpc/ProtectedUnauthenticated", ctx => Respond(ctx, "16", "Unauthenticated"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave22IdentityGrpcService),
                        new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.IdentityGrpc", "ProtectedUnauthenticated")));

                // 7. UNIMPLEMENTED (12) -> excluded from MSEC309
                endpoints.MapPost("/acme.wave22.v1.IdentityGrpc/LegacyUnimplemented", ctx => Respond(ctx, "12", "Not implemented"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave22IdentityGrpcService),
                        new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.IdentityGrpc", "LegacyUnimplemented")));

                // 8. [AllowAnonymous] -> public endpoint, excluded from MSEC309
                endpoints.MapPost("/acme.wave22.v1.IdentityGrpc/PublicHealthPing", ctx => Respond(ctx, "0"))
                    .WithMetadata(
                        new AllowAnonymousAttribute(),
                        new GrpcMethodMetadata(
                            typeof(Wave22IdentityGrpcService),
                            new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.IdentityGrpc", "PublicHealthPing")));
            });
        }
    }

    public sealed class Wave22CrashGrpcService
    {
        public Task AuthenticateDirectCrash() => Task.CompletedTask;
        public Task AmbientContextOnlyCrash() => Task.CompletedTask;
        public Task LeakyCrash() => Task.CompletedTask;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void AuthenticateDirectCrashCore()
        {
            throw new FormatException(
                "Invalid credential token=SuperSecretToken999 password=MyPassword123! Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NSJ9.signature123");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void AmbientContextOnlyCrashCore()
        {
            throw new InvalidOperationException("Ambient tenant context was empty in handler.");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void LeakyCrashCore()
        {
            throw new ArgumentException("Malformed request code");
        }
    }

    public sealed class Wave22H4CrashGrpcStartup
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

                // Simulates a gRPC server exception interceptor wrapping real handler exceptions into RpcException(Internal, "Service call failed; ...")
                static Task ExecuteWithRpcExceptionInterceptor(HttpContext ctx, Action handler, bool leakStackTrace = false)
                {
                    try
                    {
                        try
                        {
                            handler();
                        }
                        catch (Exception ex)
                        {
                            if (leakStackTrace)
                            {
                                return Respond(ctx, "13", $"{ex.GetType().FullName}: {ex.Message}   at Wave22CrashGrpcService.LeakyCrashCore():line 42");
                            }

                            throw new RpcException("Service call failed; use the trace ID to locate the error");
                        }
                    }
                    catch (RpcException rpcEx)
                    {
                        return Respond(ctx, "13", rpcEx.Message);
                    }

                    return Respond(ctx, "0");
                }

                // 1. DirectClientInput crash wrapped by RpcException interceptor (no stack trace leak) -> Medium
                endpoints.MapPost("/acme.wave22.v1.CrashGrpc/AuthenticateDirectCrash", ctx =>
                    ExecuteWithRpcExceptionInterceptor(ctx, Wave22CrashGrpcService.AuthenticateDirectCrashCore))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave22CrashGrpcService),
                        new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.CrashGrpc", "AuthenticateDirectCrash")));

                // 2. EmptyAmbientContextOnly crash wrapped by RpcException interceptor -> Low
                endpoints.MapPost("/acme.wave22.v1.CrashGrpc/AmbientContextOnlyCrash", ctx =>
                {
                    bool hasAmbientContext = ctx.Request.Headers.ContainsKey("Authorization")
                        && ctx.Request.Headers.ContainsKey("TenantId")
                        && ctx.Request.Headers.ContainsKey("UserIdentifier");
                    if (hasAmbientContext)
                    {
                        return Respond(ctx, "0");
                    }

                    return ExecuteWithRpcExceptionInterceptor(ctx, Wave22CrashGrpcService.AmbientContextOnlyCrashCore);
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(Wave22CrashGrpcService),
                    new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.CrashGrpc", "AmbientContextOnlyCrash")));

                // 3. Stack trace leak crash -> High
                endpoints.MapPost("/acme.wave22.v1.CrashGrpc/LeakyCrash", ctx =>
                    ExecuteWithRpcExceptionInterceptor(ctx, Wave22CrashGrpcService.LeakyCrashCore, leakStackTrace: true))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(Wave22CrashGrpcService),
                        new FakeGrpcMethod<Wave22Req, Wave22Res>("acme.wave22.v1.CrashGrpc", "LeakyCrash")));
            });
        }
    }

    [Fact]
    public async Task SecurityMeshHost_InProcessPeerHop_IsolatesExecutionContext_AndPreservesCallerHttpContextAccessor()
    {
        await using Muonroi.SecurityTesting.Mesh.SecurityMeshHost mesh = new();
        mesh.AddService<MeshPeerEchoStartup>(
                "peer",
                o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<MeshCallerHttpContextStartup>(
                "caller",
                o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .RouteGrpc("caller", "http://peer.wave22.local", "peer");

        using HttpClient client = mesh.CreateClient("caller");
        using HttpResponseMessage response = await client.GetAsync("/api/caller/ping-peer");
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, because: body);
        body.Should().Contain("\"httpContextPreserved\":true");
        body.Should().Contain("\"sameInstance\":true");
    }

    public sealed class MeshPeerEchoStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddHttpContextAccessor();
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/peer/echo", (IHttpContextAccessor accessor) =>
                    Results.Ok(new { peerHasContext = accessor.HttpContext is not null }));
            });
        }
    }

    public sealed class MeshCallerHttpContextStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddHttpContextAccessor();
            services.AddRouting();
            services.AddHttpClient("PeerClient", c => c.BaseAddress = new Uri("http://peer.wave22.local"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/caller/ping-peer", async (HttpContext ctx, IHttpContextAccessor accessor, IHttpClientFactory factory) =>
                {
                    HttpContext? before = accessor.HttpContext;
                    HttpClient peer = factory.CreateClient("PeerClient");
                    using HttpResponseMessage peerRes = await peer.GetAsync("/peer/echo");
                    peerRes.EnsureSuccessStatusCode();
                    HttpContext? after = accessor.HttpContext;
                    return Results.Ok(new
                    {
                        httpContextPreserved = after is not null,
                        sameInstance = ReferenceEquals(before, after) && ReferenceEquals(ctx, after)
                    });
                });
            });
        }
    }
}
