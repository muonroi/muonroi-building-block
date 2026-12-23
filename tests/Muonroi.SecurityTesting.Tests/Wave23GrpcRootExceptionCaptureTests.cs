using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave23GrpcRootExceptionCaptureTests
{
    // =========================================================================
    // 1. Dynamic Reflection.Emit Innermost Interceptor & IPostConfigureOptions
    // =========================================================================

    [Fact]
    public async Task GrpcRootExceptionCaptureInterceptorFactory_EmitsInnermostInterceptor_CapturesAsyncAndSyncHandlerExceptionsBeforeOuterLoggingFinally()
    {
        ServiceCollection services = new();
        services.AddOptions();
        services.Configure<FakeGrpcServiceOptions>(static opts =>
        {
            opts.Interceptors.Add<FakeOuterLoggingGrpcServerInterceptor>();
        });
        services.AddSingleton<FakeOuterLoggingGrpcServerInterceptor>();

        // Also register per-service options: one with a per-service interceptor, one empty
        services.Configure<FakeGrpcServiceOptions<FakeAuthGrpcService>>(static opts =>
        {
            opts.Interceptors.Add<FakePerServiceGrpcInterceptor>();
        });
        services.Configure<FakeGrpcServiceOptions<FakeEmptyGrpcService>>(static _ => { });

        bool registered = GrpcRootExceptionCaptureInterceptorFactory.TryRegisterInnermostInterceptor(
            services,
            typeof(FakeGrpcServiceOptions),
            typeof(FakeGrpcInterceptor),
            [typeof(FakeGrpcServiceOptions<FakeAuthGrpcService>), typeof(FakeGrpcServiceOptions<FakeEmptyGrpcService>)]);

        registered.Should().BeTrue();

        using ServiceProvider provider = services.BuildServiceProvider();
        FakeGrpcServiceOptions globalOptions = provider.GetRequiredService<IOptions<FakeGrpcServiceOptions>>().Value;
        globalOptions.Interceptors.Should().HaveCount(2);
        globalOptions.Interceptors[0].Type.Should().Be(typeof(FakeOuterLoggingGrpcServerInterceptor));

        Type emittedType = globalOptions.Interceptors[1].Type;
        emittedType.IsSubclassOf(typeof(FakeGrpcInterceptor)).Should().BeTrue();
        provider.GetService(emittedType).Should().NotBeNull();

        // Per-service options with its own interceptor ALSO gets the emitted interceptor appended last;
        // empty per-service options is left untouched to avoid duplicating the global interceptor.
        FakeGrpcServiceOptions<FakeAuthGrpcService> authServiceOptions =
            provider.GetRequiredService<IOptions<FakeGrpcServiceOptions<FakeAuthGrpcService>>>().Value;
        authServiceOptions.Interceptors.Should().HaveCount(2);
        authServiceOptions.Interceptors[^1].Type.Should().Be(emittedType);

        FakeGrpcServiceOptions<FakeEmptyGrpcService> emptyServiceOptions =
            provider.GetRequiredService<IOptions<FakeGrpcServiceOptions<FakeEmptyGrpcService>>>().Value;
        emptyServiceOptions.Interceptors.Should().BeEmpty();

        // Execute Unary pipeline (outer FakeOuterLoggingGrpcServerInterceptor -> inner EmittedInterceptor -> handler)
        // Handler throws async InvalidOperationException; outer interceptor's finally throws & catches JsonReaderException,
        // then wraps in RpcException.
        string probeId = "probe-wave23-unary-async";
        FakeServerCallContext callContext = new("/acme.wave23.v1.AuthGrpc/Authenticate", probeId);
        FakeUnaryServerMethod<FakeReq, FakeRes> pipeline = BuildUnaryPipeline<FakeReq, FakeRes>(
            provider,
            globalOptions.Interceptors,
            static async (_, _) =>
            {
                await Task.Yield();
                FakeAuthGrpcService.AuthenticateAsyncCore();
                return new FakeRes();
            });

        using (GrpcRootExceptionCaptureStore.CaptureScope scope =
            GrpcRootExceptionCaptureStore.BeginScope(probeId, "/acme.wave23.v1.AuthGrpc/Authenticate"))
        {
            Func<Task> act = async () => _ = await pipeline(new FakeReq(), callContext);
            await act.Should().ThrowAsync<RpcException>();

            Exception? captured = scope.TryGetCapturedException();
            captured.Should().NotBeNull();
            captured.Should().BeOfType<InvalidOperationException>();

            GrpcServerSecuritySimulationModule.CapturedRootException? formatted =
                GrpcServerSecuritySimulationModule.CaptureFromException(captured!);
            formatted.Should().NotBeNull();
            formatted!.RootExceptionType.Should().Be("System.InvalidOperationException");
            formatted.RootExceptionMessage.Should().Contain("Tenant resolution failed");
            formatted.TopAppFrame.Should().Contain("AuthenticateAsyncCore");
            formatted.TopAppFrame.Should().NotContain("Interceptor");
            formatted.TopAppFrame.Should().NotContain("LogWriter");
        }

        // Synchronous throw before returning Task -> captured via RecordDirectException
        string syncProbeId = "probe-wave23-unary-sync";
        FakeServerCallContext syncContext = new("/acme.wave23.v1.AuthGrpc/SyncCheck", syncProbeId);
        FakeUnaryServerMethod<FakeReq, FakeRes> syncPipeline = BuildUnaryPipeline<FakeReq, FakeRes>(
            provider,
            globalOptions.Interceptors,
            static (_, _) =>
            {
                FakeAuthGrpcService.SyncCheckCore();
                return Task.FromResult(new FakeRes());
            });

        using (GrpcRootExceptionCaptureStore.CaptureScope syncScope =
            GrpcRootExceptionCaptureStore.BeginScope(syncProbeId, "/acme.wave23.v1.AuthGrpc/SyncCheck"))
        {
            Func<Task> act = async () => _ = await syncPipeline(new FakeReq(), syncContext);
            await act.Should().ThrowAsync<RpcException>();

            Exception? captured = syncScope.TryGetCapturedException();
            captured.Should().BeOfType<FormatException>();
            GrpcServerSecuritySimulationModule.CapturedRootException? formatted =
                GrpcServerSecuritySimulationModule.CaptureFromException(captured!);
            formatted!.RootExceptionType.Should().Be("System.FormatException");
            formatted.TopAppFrame.Should().Contain("SyncCheckCore");
        }
    }

    [Fact]
    public async Task GrpcRootExceptionCaptureInterceptorFactory_EmittedStreamingHandlers_AndHeaderCorrelationAcrossSuppressedExecutionContext()
    {
        Type? emittedType = GrpcRootExceptionCaptureInterceptorFactory.GetOrEmitInterceptorType(typeof(FakeGrpcInterceptor));
        emittedType.Should().NotBeNull();
        FakeGrpcInterceptor interceptor = (FakeGrpcInterceptor)Activator.CreateInstance(emittedType!)!;

        // 1. ClientStreamingServerHandler (header correlation even with ExecutionContext suppressed!)
        string csProbeId = "probe-wave23-client-stream";
        using (GrpcRootExceptionCaptureStore.CaptureScope scope =
            GrpcRootExceptionCaptureStore.BeginScope(csProbeId, "/acme.wave23.v1.StreamGrpc/Upload"))
        {
            FakeServerCallContext ctx = new("/acme.wave23.v1.StreamGrpc/Upload", csProbeId);
            Task runIsolated;
            using (ExecutionContext.SuppressFlow())
            {
                runIsolated = Task.Run(async () =>
                {
                    try
                    {
                        _ = await interceptor.ClientStreamingServerHandler<FakeReq, FakeRes>(
                            new FakeAsyncStreamReader<FakeReq>(),
                            ctx,
                            static async (_, _) =>
                            {
                                await Task.Yield();
                                throw new ArgumentOutOfRangeException("chunk", "Chunk size negative");
                            });
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        // Expected
                    }
                });
            }

            await runIsolated;
            scope.TryGetCapturedException().Should().BeOfType<ArgumentOutOfRangeException>();
        }

        // 2. ServerStreamingServerHandler
        string ssProbeId = "probe-wave23-server-stream";
        using (GrpcRootExceptionCaptureStore.CaptureScope scope =
            GrpcRootExceptionCaptureStore.BeginScope(ssProbeId, "/acme.wave23.v1.StreamGrpc/Watch"))
        {
            FakeServerCallContext ctx = new("/acme.wave23.v1.StreamGrpc/Watch", ssProbeId);
            Func<Task> act = () => interceptor.ServerStreamingServerHandler<FakeReq, FakeRes>(
                new FakeReq(),
                new FakeServerStreamWriter<FakeRes>(),
                ctx,
                static async (_, _, _) =>
                {
                    await Task.Yield();
                    throw new KeyNotFoundException("Stream subscription missing");
                });

            await act.Should().ThrowAsync<KeyNotFoundException>();
            scope.TryGetCapturedException().Should().BeOfType<KeyNotFoundException>();
        }

        // 3. DuplexStreamingServerHandler
        string dsProbeId = "probe-wave23-duplex-stream";
        using (GrpcRootExceptionCaptureStore.CaptureScope scope =
            GrpcRootExceptionCaptureStore.BeginScope(dsProbeId, "/acme.wave23.v1.StreamGrpc/Chat"))
        {
            FakeServerCallContext ctx = new("/acme.wave23.v1.StreamGrpc/Chat", dsProbeId);
            Func<Task> act = () => interceptor.DuplexStreamingServerHandler<FakeReq, FakeRes>(
                new FakeAsyncStreamReader<FakeReq>(),
                new FakeServerStreamWriter<FakeRes>(),
                ctx,
                static async (_, _, _) =>
                {
                    await Task.Yield();
                    throw new NotSupportedException("Duplex frame version unsupported");
                });

            await act.Should().ThrowAsync<NotSupportedException>();
            scope.TryGetCapturedException().Should().BeOfType<NotSupportedException>();
        }
    }

    // =========================================================================
    // 2. Hardened FirstChance Fallback: Ignore Logging JsonReaderException Noise
    // =========================================================================

    [Fact]
    public void GrpcProbeFirstChanceScope_IgnoresLaterLoggingMaskJwtJsonReaderException_AndPreservesEarlierHandlerException()
    {
        using GrpcServerSecuritySimulationModule.GrpcProbeFirstChanceScope scope = new("probe-wave23-fc-preserve");

        try
        {
            FakeAuthGrpcService.AuthenticateAsyncCore();
        }
        catch (InvalidOperationException ex)
        {
            // Outer interceptor finally calls logger which internally throws & catches JsonReaderException
            FakeLogWriter.LogException(ex);
        }

        GrpcServerSecuritySimulationModule.CapturedRootException? root = scope.TryGetBestRootException();
        root.Should().NotBeNull();
        root!.RootExceptionType.Should().Be("System.InvalidOperationException");
        root.TopAppFrame.Should().Contain("AuthenticateAsyncCore");
    }

    [Fact]
    public void GrpcProbeFirstChanceScope_ReturnsNull_WhenOnlyLoggingMaskJwtJsonReaderExceptionOccurred()
    {
        using GrpcServerSecuritySimulationModule.GrpcProbeFirstChanceScope scope = new("probe-wave23-fc-only-noise");

        FakeLogArgumentResolver.MaskJwtCandidate("not-json-at-all");

        GrpcServerSecuritySimulationModule.CapturedRootException? root = scope.TryGetBestRootException();
        root.Should().BeNull();
    }

    [Fact]
    public void GrpcProbeFirstChanceScope_PreservesGenuineHandlerJsonException_WhenNotInsideLoggingInfrastructure()
    {
        using GrpcServerSecuritySimulationModule.GrpcProbeFirstChanceScope scope = new("probe-wave23-fc-real-json");

        try
        {
            FakeAuthGrpcService.ParseClientJsonPayloadCore();
        }
        catch (JsonException)
        {
            // Caught by outer gRPC wrapper
        }

        GrpcServerSecuritySimulationModule.CapturedRootException? root = scope.TryGetBestRootException();
        root.Should().NotBeNull();
        root!.RootExceptionType.Should().StartWith("System.Text.Json.Json");
        root.TopAppFrame.Should().Contain("ParseClientJsonPayloadCore");
    }

    // =========================================================================
    // 3. End-to-End GrpcServerSecuritySimulationModule MSEC310 Evidence Tests
    // =========================================================================

    [Fact]
    public async Task GrpcServerSimulation_Wave23_ReportsRealHandlerExceptionBehindOuterLoggingInterceptor_AndReportsUnknownWhenOnlyLoggingNoiseOccurs()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false
        };

        using MuonroiSecurityWebAppFactory<Wave23LoggingNoiseGrpcStartup> factory = new(options);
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

        // 1. Primary capture via emitted innermost interceptor: real InvalidOperationException captured despite outer finally JsonReaderException
        MSecurityFinding primaryFinding = result.Findings.Should()
            .ContainSingle(static f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave23.v1.AuthGrpc/AuthenticateViaInterceptorPipeline")
            .Subject;

        primaryFinding.Evidence.Should().Contain("RootExceptionType=System.InvalidOperationException");
        primaryFinding.Evidence.Should().NotContain("JsonReaderException");
        primaryFinding.Evidence.Should().NotContain("System.Text.Json.JsonException");
        primaryFinding.Evidence.Should().Contain("TopAppFrame=");
        primaryFinding.Evidence.Should().Contain("AuthenticateAsyncCore");
        primaryFinding.Evidence.Should().NotContain("FakeOuterLoggingGrpcServerInterceptor");
        primaryFinding.Evidence.Should().NotContain("FakeLogWriter");

        // 2. Hardened FirstChance fallback (no innermost interceptor on this endpoint): still ignores later logging JsonReaderException!
        MSecurityFinding fallbackFinding = result.Findings.Should()
            .ContainSingle(static f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave23.v1.AuthGrpc/AuthenticateFallbackFirstChance")
            .Subject;

        fallbackFinding.Evidence.Should().Contain("RootExceptionType=System.FormatException");
        fallbackFinding.Evidence.Should().NotContain("JsonReaderException");
        fallbackFinding.Evidence.Should().Contain("SyncCheckCore");

        // 3. Only logging/masking JsonReaderException occurred (no real handler exception): MUST report Unknown / none, NEVER JsonReaderException!
        MSecurityFinding noiseOnlyFinding = result.Findings.Should()
            .ContainSingle(static f =>
                f.RuleId == MSecurityRuleIds.MSEC310
                && f.EndpointId == "GRPC /acme.wave23.v1.AuthGrpc/NoiseOnlyInternalStatus")
            .Subject;

        noiseOnlyFinding.Evidence.Should().Contain("RootExceptionType=Unknown");
        noiseOnlyFinding.Evidence.Should().Contain("TopAppFrame=none");
        noiseOnlyFinding.Evidence.Should().NotContain("JsonReaderException");
    }

    // =========================================================================
    // Test Doubles matching Grpc.Core.Interceptors.Interceptor & GrpcServiceOptions
    // =========================================================================

    public sealed class FakeReq;
    public sealed class FakeRes;
    public sealed class FakeAsyncStreamReader<T>;
    public sealed class FakeServerStreamWriter<T>;

    public sealed class FakeMetadataEntry(string key, string value, bool isBinary = false)
    {
        public string Key { get; } = key;
        public string Value { get; } = value;
        public bool IsBinary { get; } = isBinary;
    }

    public sealed class FakeServerCallContext(string method, string? probeId = null)
    {
        public string Method { get; } = method;
        public IReadOnlyList<FakeMetadataEntry> RequestHeaders { get; } = string.IsNullOrWhiteSpace(probeId)
            ? []
            : [new FakeMetadataEntry("x-muonroi-probe-id", probeId)];
    }

    public delegate Task<TResponse> FakeUnaryServerMethod<TRequest, TResponse>(
        TRequest request,
        FakeServerCallContext context)
        where TRequest : class
        where TResponse : class;

    public delegate Task<TResponse> FakeClientStreamingServerMethod<TRequest, TResponse>(
        FakeAsyncStreamReader<TRequest> requestStream,
        FakeServerCallContext context)
        where TRequest : class
        where TResponse : class;

    public delegate Task FakeServerStreamingServerMethod<TRequest, TResponse>(
        TRequest request,
        FakeServerStreamWriter<TResponse> responseStream,
        FakeServerCallContext context)
        where TRequest : class
        where TResponse : class;

    public delegate Task FakeDuplexStreamingServerMethod<TRequest, TResponse>(
        FakeAsyncStreamReader<TRequest> requestStream,
        FakeServerStreamWriter<TResponse> responseStream,
        FakeServerCallContext context)
        where TRequest : class
        where TResponse : class;

    public abstract class FakeGrpcInterceptor
    {
        protected FakeGrpcInterceptor()
        {
        }

        public virtual Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
            TRequest request,
            FakeServerCallContext context,
            FakeUnaryServerMethod<TRequest, TResponse> continuation)
            where TRequest : class
            where TResponse : class
            => continuation(request, context);

        public virtual Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
            FakeAsyncStreamReader<TRequest> requestStream,
            FakeServerCallContext context,
            FakeClientStreamingServerMethod<TRequest, TResponse> continuation)
            where TRequest : class
            where TResponse : class
            => continuation(requestStream, context);

        public virtual Task ServerStreamingServerHandler<TRequest, TResponse>(
            TRequest request,
            FakeServerStreamWriter<TResponse> responseStream,
            FakeServerCallContext context,
            FakeServerStreamingServerMethod<TRequest, TResponse> continuation)
            where TRequest : class
            where TResponse : class
            => continuation(request, responseStream, context);

        public virtual Task DuplexStreamingServerHandler<TRequest, TResponse>(
            FakeAsyncStreamReader<TRequest> requestStream,
            FakeServerStreamWriter<TResponse> responseStream,
            FakeServerCallContext context,
            FakeDuplexStreamingServerMethod<TRequest, TResponse> continuation)
            where TRequest : class
            where TResponse : class
            => continuation(requestStream, responseStream, context);
    }

    public sealed class FakeInterceptorRegistration(Type type, object[] args)
    {
        public Type Type { get; } = type;
        public object[] Arguments { get; } = args;
    }

    public sealed class FakeInterceptorCollection : Collection<FakeInterceptorRegistration>
    {
        public void Add<TInterceptor>(params object[] args)
            where TInterceptor : FakeGrpcInterceptor
            => Add(typeof(TInterceptor), args);

        public void Add(Type interceptorType, params object[] args)
        {
            if (!interceptorType.IsSubclassOf(typeof(FakeGrpcInterceptor)))
            {
                throw new ArgumentException($"Type must inherit from {typeof(FakeGrpcInterceptor).FullName}.", nameof(interceptorType));
            }

            Add(new FakeInterceptorRegistration(interceptorType, args));
        }
    }

    public class FakeGrpcServiceOptions
    {
        public FakeInterceptorCollection Interceptors { get; } = new();
    }

    public sealed class FakeGrpcServiceOptions<TService> : FakeGrpcServiceOptions
        where TService : class;

    public sealed class FakeEmptyGrpcService;

    /// <summary>
    /// Simulates Newtonsoft.Json.JsonReaderException without taking a third-party NuGet dependency.
    /// </summary>
    public sealed class JsonReaderException(string message) : Exception(message);

    public sealed class RpcException(string message) : Exception(message);

    public static class FakeLogArgumentResolver
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void MaskJwtCandidate(string candidate)
        {
            try
            {
                throw new JsonReaderException($"Unexpected character encountered while parsing value: {candidate}");
            }
            catch (JsonReaderException)
            {
                // Logging library swallows non-JSON candidate parse errors
            }

            try
            {
                using JsonDocument _ = JsonDocument.Parse("{not-valid-json");
            }
            catch (JsonException)
            {
                // Logging library also swallows System.Text.Json parse errors
            }
        }
    }

    public static class FakeLogWriter
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void LogException(Exception ex)
        {
            FakeLogArgumentResolver.MaskJwtCandidate(ex.Message);
        }
    }

    public sealed class FakeOuterLoggingGrpcServerInterceptor : FakeGrpcInterceptor
    {
        public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
            TRequest request,
            FakeServerCallContext context,
            FakeUnaryServerMethod<TRequest, TResponse> continuation)
        {
            Exception? capturedException = null;
            try
            {
                return await continuation(request, context);
            }
            catch (Exception ex)
            {
                capturedException = ex;
                throw new RpcException("Service call failed; use the trace ID to locate the error");
            }
            finally
            {
                if (capturedException is not null)
                {
                    FakeLogWriter.LogException(capturedException);
                }
            }
        }
    }

    public sealed class FakePerServiceGrpcInterceptor : FakeGrpcInterceptor;

    public sealed class FakeAuthGrpcService
    {
        public Task AuthenticateViaInterceptorPipeline() => Task.CompletedTask;
        public Task AuthenticateFallbackFirstChance() => Task.CompletedTask;
        public Task NoiseOnlyInternalStatus() => Task.CompletedTask;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void AuthenticateAsyncCore()
        {
            throw new InvalidOperationException("Tenant resolution failed for gRPC request");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SyncCheckCore()
        {
            throw new FormatException("Malformed correlation GUID in payload");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ParseClientJsonPayloadCore()
        {
            using JsonDocument _ = JsonDocument.Parse("<<<invalid-client-json>>>");
        }
    }

    private static FakeUnaryServerMethod<TRequest, TResponse> BuildUnaryPipeline<TRequest, TResponse>(
        IServiceProvider serviceProvider,
        IReadOnlyList<FakeInterceptorRegistration> interceptors,
        FakeUnaryServerMethod<TRequest, TResponse> innerInvoker)
        where TRequest : class
        where TResponse : class
    {
        // Matches Grpc.Shared.Server.InterceptorPipelineBuilder<TRequest, TResponse>:
        // index 0 is outermost, index Count-1 is innermost.
        FakeUnaryServerMethod<TRequest, TResponse> current = innerInvoker;
        for (int i = interceptors.Count - 1; i >= 0; i--)
        {
            FakeInterceptorRegistration registration = interceptors[i];
            FakeUnaryServerMethod<TRequest, TResponse> next = current;
            current = (request, context) =>
            {
                FakeGrpcInterceptor instance = (FakeGrpcInterceptor)(
                    serviceProvider.GetService(registration.Type)
                    ?? ActivatorUtilities.CreateInstance(serviceProvider, registration.Type, registration.Arguments));
                return instance.UnaryServerHandler(request, context, next);
            };
        }

        return current;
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

    public sealed class Wave23LoggingNoiseGrpcStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddOptions();
            services.AddSingleton<FakeOuterLoggingGrpcServerInterceptor>();
            services.Configure<FakeGrpcServiceOptions>(static opts =>
            {
                opts.Interceptors.Add<FakeOuterLoggingGrpcServerInterceptor>();
            });

            // Register our dynamically emitted innermost interceptor on FakeGrpcServiceOptions
            _ = GrpcRootExceptionCaptureInterceptorFactory.TryRegisterInnermostInterceptor(
                services,
                typeof(FakeGrpcServiceOptions),
                typeof(FakeGrpcInterceptor));
        }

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

                // 1. Primary path: full interceptor pipeline (Outer Logging Interceptor -> Emitted Innermost Capture Interceptor -> Handler)
                endpoints.MapPost("/acme.wave23.v1.AuthGrpc/AuthenticateViaInterceptorPipeline", async ctx =>
                {
                    FakeGrpcServiceOptions grpcOpts = ctx.RequestServices.GetRequiredService<IOptions<FakeGrpcServiceOptions>>().Value;
                    string? probeId = ctx.Request.Headers[MiddlewareLifecycleProbe.ProbeIdHeaderName].FirstOrDefault();
                    FakeServerCallContext callContext = new("/acme.wave23.v1.AuthGrpc/AuthenticateViaInterceptorPipeline", probeId);

                    FakeUnaryServerMethod<FakeReq, FakeRes> pipeline = BuildUnaryPipeline<FakeReq, FakeRes>(
                        ctx.RequestServices,
                        grpcOpts.Interceptors,
                        static async (_, _) =>
                        {
                            await Task.Yield();
                            FakeAuthGrpcService.AuthenticateAsyncCore();
                            return new FakeRes();
                        });

                    try
                    {
                        _ = await pipeline(new FakeReq(), callContext);
                        await Respond(ctx, "0");
                    }
                    catch (RpcException rpcEx)
                    {
                        await Respond(ctx, "13", rpcEx.Message);
                    }
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(FakeAuthGrpcService),
                    new FakeGrpcMethod<FakeReq, FakeRes>("acme.wave23.v1.AuthGrpc", "AuthenticateViaInterceptorPipeline")));

                // 2. Fallback path: NO innermost interceptor, handler throws FormatException then outer finally logs & throws/catches JsonReaderException
                endpoints.MapPost("/acme.wave23.v1.AuthGrpc/AuthenticateFallbackFirstChance", ctx =>
                {
                    Exception? captured = null;
                    try
                    {
                        FakeAuthGrpcService.SyncCheckCore();
                        return Respond(ctx, "0");
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                        return Respond(ctx, "13", "Service call failed; use the trace ID to locate the error");
                    }
                    finally
                    {
                        if (captured is not null)
                        {
                            FakeLogWriter.LogException(captured);
                        }
                    }
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(FakeAuthGrpcService),
                    new FakeGrpcMethod<FakeReq, FakeRes>("acme.wave23.v1.AuthGrpc", "AuthenticateFallbackFirstChance")));

                // 3. Noise-only path: no real handler exception, ONLY logging MaskJwtCandidate JsonReaderException + grpc-status 13
                endpoints.MapPost("/acme.wave23.v1.AuthGrpc/NoiseOnlyInternalStatus", ctx =>
                {
                    FakeLogArgumentResolver.MaskJwtCandidate("opaque-non-json-value");
                    return Respond(ctx, "13", "Service call failed");
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(FakeAuthGrpcService),
                    new FakeGrpcMethod<FakeReq, FakeRes>("acme.wave23.v1.AuthGrpc", "NoiseOnlyInternalStatus")));
            });
        }
    }
}
