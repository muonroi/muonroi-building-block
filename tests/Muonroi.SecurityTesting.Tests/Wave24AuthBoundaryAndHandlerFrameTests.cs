using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave24AuthBoundaryAndHandlerFrameTests
{
    // =========================================================================
    // 1. J2 (P1): Authenticated ValidationCoverageRunner (MSEC003)
    // =========================================================================

    [Fact]
    public async Task J2_AuthenticatedBoundaryRunner_AuthenticatesOwner_SkipsLogout_AndDetectsMsec003OnLockUser()
    {
        Wave24SessionState sessionState = new();
        Wave24OwnerAuthAdapter authAdapter = new(sessionState);

        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = Environments.Production,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AuthAdapter = authAdapter,
            EnablePairwiseMultiFieldMutations = false,
            MaxBoundaryMutationsPerEndpoint = 24
        };

        using MuonroiSecurityWebAppFactory<Wave24AuthBoundaryStartup> factory = new(options, services =>
        {
            services.AddSingleton(sessionState);
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave24AuthBoundaryApp",
            Posture = new MApiRuntimePostureMetadata { EnvironmentName = Environments.Production },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/account/profile",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/account/profile",
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "pageSize",
                                Source = "Query",
                                TypeName = typeof(int).FullName!,
                                IsPaginationParameter = true
                            }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/auth/logout",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/auth/logout",
                        RequestBodyTypeName = typeof(Wave24LogoutRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "RefreshToken", TypeName = typeof(string).FullName! }
                        ]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/account/lock-user",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/account/lock-user",
                        RequestBodyTypeName = typeof(Wave24LockUserRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "UserId", TypeName = typeof(string).FullName! },
                            new MFieldConstraintDescriptor { FieldPath = "Reason", TypeName = typeof(string).FullName!, IsNotEmpty = true }
                        ]
                    }
                }
            ]
        };

        ValidationCoverageRunner runner = new();
        ValidationCoverageRunResult result = await runner.RunAsync(factory, graph, options);

        // Logout MUST be skipped so owner session is never killed mid-run.
        sessionState.LogoutCalls.Should().Be(0);
        sessionState.LockUserAnonymousRejects.Should().Be(0);

        // Authenticated mutations must pass auth, hit validation (400), and reach the handler (2xx/5xx).
        result.BoundaryMutationsExecuted.Should().BeGreaterThan(0);
        result.BoundaryMutationsPassedAuth.Should().BeGreaterThan(0);
        result.BoundaryMutationsReachedValidation.Should().BeGreaterThan(0);
        result.BoundaryMutationsReachedHandler.Should().BeGreaterThan(0);
        result.UnhandledServerErrors.Should().BeGreaterThan(0);

        // Empty UserId ("") reaches Guid.Parse("") and emits MSEC003 on PATCH /api/v1/account/lock-user.
        MSecurityFinding finding = result.Findings.Should()
            .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.EndpointId == "PATCH /api/v1/account/lock-user")
            .Subject;
        finding.LocationMember.Should().Be("UserId");
        finding.Evidence.Should().Contain("Field=UserId");

        // End-of-run handoff recovers owner session because a mutating authenticated endpoint was probed.
        sessionState.RecoveryCalls.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task J2_MidRunSessionInvalidation_RecoversOwnerSessionAndRetries401()
    {
        Wave24SessionState sessionState = new();
        Wave24OwnerAuthAdapter authAdapter = new(sessionState);

        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = Environments.Production,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AuthAdapter = authAdapter,
            EnablePairwiseMultiFieldMutations = false,
            MaxBoundaryMutationsPerEndpoint = 12
        };

        using MuonroiSecurityWebAppFactory<Wave24AuthBoundaryStartup> factory = new(options, services =>
        {
            services.AddSingleton(sessionState);
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave24RecoveryApp",
            Posture = new MApiRuntimePostureMetadata { EnvironmentName = Environments.Production },
            Endpoints =
            [
                // Non-logout mutating endpoint that unexpectedly revokes the active session token.
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/account/rotate-secret",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/account/rotate-secret",
                        RequestBodyTypeName = typeof(Wave24LogoutRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "RefreshToken", TypeName = typeof(string).FullName! }
                        ]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/account/lock-user",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/account/lock-user",
                        RequestBodyTypeName = typeof(Wave24LockUserRequest).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor { FieldPath = "UserId", TypeName = typeof(string).FullName! },
                            new MFieldConstraintDescriptor { FieldPath = "Reason", TypeName = typeof(string).FullName!, IsNotEmpty = true }
                        ]
                    }
                }
            ]
        };

        ValidationCoverageRunner runner = new();
        ValidationCoverageRunResult result = await runner.RunAsync(factory, graph, options);

        // Session was invalidated by rotate-secret, then recovered via TryRecoverOwnerSessionAsync
        // before/during lock-user so lock-user STILL passed auth and emitted MSEC003!
        sessionState.RecoveryCalls.Should().BeGreaterThanOrEqualTo(1);
        result.BoundaryMutationsPassedAuth.Should().BeGreaterThan(0);
        result.BoundaryMutationsReachedHandler.Should().BeGreaterThan(0);
        result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.EndpointId == "PATCH /api/v1/account/lock-user"
            && f.LocationMember == "UserId");
    }

    // =========================================================================
    // 2. J6 (P2): HandlerFrame Alongside TopAppFrame in GrpcServerSecuritySimulationModule
    // =========================================================================

    [Fact]
    public void J6_CaptureFromException_SeparatesExternalHelperTopAppFrameFromServiceHandlerFrame()
    {
        Exception? caught = null;
        try
        {
            Wave24ExternalHelperGrpcService.UpdateUserInfoCore();
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        caught.Should().NotBeNull();
        GrpcServerSecuritySimulationModule.CapturedRootException? captured =
            GrpcServerSecuritySimulationModule.CaptureFromException(
                caught!,
                typeof(Wave24ExternalHelperGrpcService).Assembly,
                typeof(Wave24ExternalHelperGrpcService).FullName);

        captured.Should().NotBeNull();
        captured!.RootExceptionType.Should().Be("System.InvalidOperationException");
        captured.TopAppFrame.Should().Contain("HelperLib.ThrowHelper.BuildKeyOrThrow");
        captured.HandlerFrame.Should().NotBeNullOrWhiteSpace();
        captured.HandlerFrame.Should().Contain("Wave24ExternalHelperGrpcService.UpdateUserInfoCore");
        captured.HandlerFrame.Should().NotBe(captured.TopAppFrame);
    }

    [Fact]
    public async Task J6_GrpcServerSimulation_EmitsBothTopAppFrameAndHandlerFrame_InMsec310Evidence()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false
        };

        using MuonroiSecurityWebAppFactory<Wave24GrpcHandlerFrameStartup> factory = new(options);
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

        // 1. Handler throws via external helper assembly (HelperLib.ThrowHelper):
        //    TopAppFrame = HelperLib.ThrowHelper.BuildKeyOrThrow, HandlerFrame = Wave24ExternalHelperGrpcService.UpdateUserInfoCore
        MSecurityFinding helperFinding = result.Findings.Should()
            .ContainSingle(f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave24.v1.UserGrpc/UpdateUserInfo")
            .Subject;

        helperFinding.Evidence.Should().Contain("RootExceptionType=System.InvalidOperationException");
        helperFinding.Evidence.Should().Contain("TopAppFrame=HelperLib.ThrowHelper.BuildKeyOrThrow");
        helperFinding.Evidence.Should().Contain("; HandlerFrame=");
        helperFinding.Evidence.Should().Contain("Wave24ExternalHelperGrpcService.UpdateUserInfoCore");

        int topIdx = helperFinding.Evidence.IndexOf("TopAppFrame=", StringComparison.Ordinal);
        int handlerIdx = helperFinding.Evidence.IndexOf("; HandlerFrame=", StringComparison.Ordinal);
        topIdx.Should().BeGreaterThanOrEqualTo(0);
        handlerIdx.Should().BeGreaterThan(topIdx);

        // 2. Handler throws directly inside target service assembly:
        //    Both TopAppFrame and HandlerFrame point to Wave24ExternalHelperGrpcService.DeleteUserDirectCore
        MSecurityFinding directFinding = result.Findings.Should()
            .ContainSingle(f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave24.v1.UserGrpc/DeleteUserDirect")
            .Subject;

        directFinding.Evidence.Should().Contain("RootExceptionType=System.ArgumentException");
        directFinding.Evidence.Should().Contain("TopAppFrame=");
        directFinding.Evidence.Should().Contain("; HandlerFrame=");
        directFinding.Evidence.Should().Contain("Wave24ExternalHelperGrpcService.DeleteUserDirectCore");
    }

    // =========================================================================
    // Test Doubles for J2
    // =========================================================================

    public sealed class Wave24SessionState
    {
        private int _tokenVersion = 1;
        public string ActiveToken { get; private set; } = "wave24-owner-token-1";
        public bool IsSessionActive { get; private set; } = true;
        public int LogoutCalls { get; set; }
        public int RecoveryCalls { get; private set; }
        public int LockUserAnonymousRejects { get; set; }

        public void InvalidateSession()
        {
            IsSessionActive = false;
        }

        public void RecoverSession()
        {
            RecoveryCalls++;
            _tokenVersion++;
            ActiveToken = $"wave24-owner-token-{_tokenVersion}";
            IsSessionActive = true;
        }

        public bool IsAuthorizedRequest(HttpRequest request)
        {
            if (!IsSessionActive)
            {
                return false;
            }

            string? authHeader = request.Headers.Authorization.FirstOrDefault();
            return string.Equals(authHeader, $"Bearer {ActiveToken}", StringComparison.Ordinal);
        }
    }

    public sealed class Wave24OwnerAuthAdapter(Wave24SessionState sessionState) : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave24Bearer";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona == SecurityPersonaDescriptor.AuthorizedOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = sessionState.ActiveToken,
                SubjectUserId = request.UserId,
                ClaimTenantId = request.TenantId
            });
        }

        public Task<bool> TryRecoverOwnerSessionAsync(
            IServiceProvider hostServices,
            CancellationToken cancellationToken = default)
        {
            sessionState.RecoverSession();
            return Task.FromResult(true);
        }
    }

    public sealed class Wave24LogoutRequest
    {
        public string? RefreshToken { get; set; }
    }

    public sealed class Wave24LockUserRequest
    {
        public string? UserId { get; set; }
        public string? Reason { get; set; }
    }

    public sealed class Wave24AuthBoundaryStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/v1/account/profile", async ctx =>
                {
                    Wave24SessionState state = ctx.RequestServices.GetRequiredService<Wave24SessionState>();
                    if (!state.IsAuthorizedRequest(ctx.Request))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return;
                    }

                    if (int.TryParse(ctx.Request.Query["pageSize"].FirstOrDefault(), out int pageSize) && pageSize <= 0)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await ctx.Response.WriteAsync("{\"error\":\"invalid pageSize\"}");
                        return;
                    }

                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    await ctx.Response.WriteAsync("{\"userId\":\"user-a\"}");
                });

                endpoints.MapPost("/api/v1/auth/logout", ctx =>
                {
                    Wave24SessionState state = ctx.RequestServices.GetRequiredService<Wave24SessionState>();
                    state.LogoutCalls++;
                    state.InvalidateSession();
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                });

                endpoints.MapPost("/api/v1/account/rotate-secret", ctx =>
                {
                    Wave24SessionState state = ctx.RequestServices.GetRequiredService<Wave24SessionState>();
                    if (!state.IsAuthorizedRequest(ctx.Request))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }

                    state.InvalidateSession();
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                });

                endpoints.MapMethods("/api/v1/account/lock-user", ["PATCH"], async ctx =>
                {
                    Wave24SessionState state = ctx.RequestServices.GetRequiredService<Wave24SessionState>();
                    if (!state.IsAuthorizedRequest(ctx.Request))
                    {
                        state.LockUserAnonymousRejects++;
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return;
                    }

                    Wave24LockUserRequest? body = await JsonSerializer.DeserializeAsync<Wave24LockUserRequest>(
                        ctx.Request.Body,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    if (body is null || string.IsNullOrWhiteSpace(body.Reason))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await ctx.Response.WriteAsync("{\"error\":\"Reason is required\"}");
                        return;
                    }

                    if (body.UserId is null)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await ctx.Response.WriteAsync("{\"error\":\"UserId is required\"}");
                        return;
                    }

                    // Mirrors real-world validator bug: empty string "" passes null-check and crashes Guid.Parse("") with HTTP 500!
                    try
                    {
                        _ = Guid.Parse(body.UserId);
                    }
                    catch (FormatException ex)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await ctx.Response.WriteAsync($"{{\"errorCode\":\"ERR_500\",\"title\":\"{ex.GetType().Name}\"}}");
                        return;
                    }

                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    await ctx.Response.WriteAsync("{\"locked\":true}");
                });
            });
        }
    }

    // =========================================================================
    // Test Doubles for J6 (Real Separate Dynamic Assembly HelperLib.ThrowHelper)
    // =========================================================================

    private static readonly Action<string> ExternalThrowHelperAction = BuildExternalHelperThrowAction();

    private static Action<string> BuildExternalHelperThrowAction()
    {
        AssemblyName asmName = new("Wave24ExternalHelperLib");
        AssemblyBuilder asmBuilder = AssemblyBuilder.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
        ModuleBuilder modBuilder = asmBuilder.DefineDynamicModule("Wave24ExternalHelperLib.dll");
        TypeBuilder typeBuilder = modBuilder.DefineType(
            "HelperLib.ThrowHelper",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);

        MethodBuilder methodBuilder = typeBuilder.DefineMethod(
            "BuildKeyOrThrow",
            MethodAttributes.Public | MethodAttributes.Static,
            typeof(void),
            [typeof(string)]);
        methodBuilder.SetImplementationFlags(MethodImplAttributes.IL | MethodImplAttributes.NoInlining);

        ILGenerator il = methodBuilder.GetILGenerator();
        ConstructorInfo exCtor = typeof(InvalidOperationException).GetConstructor([typeof(string)])!;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newobj, exCtor);
        il.Emit(OpCodes.Throw);

        Type createdType = typeBuilder.CreateType()!;
        MethodInfo createdMethod = createdType.GetMethod("BuildKeyOrThrow", BindingFlags.Public | BindingFlags.Static)!;
        return createdMethod.CreateDelegate<Action<string>>();
    }

    public sealed class Wave24GrpcReq;
    public sealed class Wave24GrpcRes;

    public sealed class Wave24ExternalHelperGrpcService
    {
        public Task UpdateUserInfo() => Task.CompletedTask;
        public Task DeleteUserDirect() => Task.CompletedTask;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void UpdateUserInfoCore()
        {
            ExternalThrowHelperAction("Cache key cannot be empty for user update");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void DeleteUserDirectCore()
        {
            throw new ArgumentException("Target userId cannot be empty", "userId");
        }
    }

    public sealed class GrpcMethodMetadata(Type serviceType, object method)
    {
        public Type ServiceType { get; } = serviceType;
        public object Method { get; } = method;
    }

    public sealed class Wave24GrpcMethod<TReq, TRes>(string serviceName, string name)
    {
        public string ServiceName { get; } = serviceName;
        public string Name { get; } = name;
        public string FullName => $"/{ServiceName}/{Name}";
        public string Type => "Unary";
    }

    public sealed class Wave24GrpcHandlerFrameStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                static Task RespondInternal(HttpContext ctx)
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "13";
                    ctx.Response.Headers["grpc-message"] = Uri.EscapeDataString("Service call failed");
                    return Task.CompletedTask;
                }

                endpoints.MapPost("/acme.wave24.v1.UserGrpc/UpdateUserInfo", ctx =>
                {
                    try
                    {
                        Wave24ExternalHelperGrpcService.UpdateUserInfoCore();
                    }
                    catch (Exception)
                    {
                        // Outer gRPC wrapper translates exception to grpc-status 13
                    }

                    return RespondInternal(ctx);
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(Wave24ExternalHelperGrpcService),
                    new Wave24GrpcMethod<Wave24GrpcReq, Wave24GrpcRes>("acme.wave24.v1.UserGrpc", "UpdateUserInfo")));

                endpoints.MapPost("/acme.wave24.v1.UserGrpc/DeleteUserDirect", ctx =>
                {
                    try
                    {
                        Wave24ExternalHelperGrpcService.DeleteUserDirectCore();
                    }
                    catch (Exception)
                    {
                        // Outer gRPC wrapper translates exception to grpc-status 13
                    }

                    return RespondInternal(ctx);
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(Wave24ExternalHelperGrpcService),
                    new Wave24GrpcMethod<Wave24GrpcReq, Wave24GrpcRes>("acme.wave24.v1.UserGrpc", "DeleteUserDirect")));
            });
        }
    }
}
