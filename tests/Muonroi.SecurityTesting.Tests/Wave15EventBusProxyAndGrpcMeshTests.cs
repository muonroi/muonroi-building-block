using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave15EventBusProxyAndGrpcMeshTests
{
    // =========================================================================
    // X3-A: ExternalDependencyAutoProxy — Static Success, ValueObject Ctor,
    //       Recursive Interface Proxy, Listener Loop Parking, SQL Preservation
    // =========================================================================

    [Fact]
    public async Task ExternalDependencyAutoProxy_HandlesBrokerTransportSuccess_ValueObjects_RecursiveInterfaces_AndParkedListeners()
    {
        ConcurrentQueue<ExternalProxyCallRecord> callLog = new();

        IFakeBrokerTransport transport = (IFakeBrokerTransport)ExternalDependencyAutoProxy.CreateForInterface(
            typeof(IFakeBrokerTransport),
            callLog);

        // 1. Static Success singleton (OperateResult.Success pattern)
        FakeOperateResult sendResult = await transport.SendAsync("order.created", "{}");
        Assert.NotNull(sendResult);
        Assert.True(sendResult.Succeeded);

        // 2. Value-object struct/class without parameterless ctor (BrokerAddress(string name, string endpoint) pattern)
        FakeBrokerAddress structAddress = transport.BrokerAddress;
        Assert.Equal("in-memory", structAddress.Name);
        Assert.Equal("in-memory", structAddress.Endpoint);

        FakeEndpointRecord classAddress = transport.DescribeEndpoint();
        Assert.NotNull(classAddress);
        Assert.Equal("in-memory", classAddress.Host);
        Assert.Equal(new Uri("http://in-memory.local"), classAddress.BaseUri);

        // 3. Recursive interface proxy (IConsumerClientFactory.CreateAsync -> IConsumerClient)
        IFakeConsumerClientFactory factory = (IFakeConsumerClientFactory)ExternalDependencyAutoProxy.CreateForInterface(
            typeof(IFakeConsumerClientFactory),
            callLog);
        IFakeConsumerClient consumer = await factory.CreateAsync("audit-group", CancellationToken.None);
        Assert.NotNull(consumer);
        Assert.Equal("in-memory", consumer.BrokerAddress.Name);

        // 4. Blocking listener loop parks cleanly at 0% CPU until CancellationToken is cancelled
        using CancellationTokenSource cts = new();
        Task listeningTask = consumer.ListeningAsync(TimeSpan.FromMilliseconds(50), cts.Token);
        await Task.Delay(40);
        Assert.False(listeningTask.IsCompleted);

        ValueTask pollValueTask = consumer.PollAsync(cts.Token);
        Assert.False(pollValueTask.IsCompleted);

        cts.Cancel();
        await listeningTask.WaitAsync(TimeSpan.FromSeconds(2));
        await pollValueTask.AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains(callLog, c => c.MethodName == nameof(IFakeBrokerTransport.SendAsync));
        Assert.Contains(callLog, c => c.MethodName == nameof(IFakeConsumerClientFactory.CreateAsync));
        Assert.Contains(callLog, c => c.MethodName == nameof(IFakeConsumerClient.ListeningAsync));
        Assert.Contains(callLog, c => c.MethodName == nameof(IFakeConsumerClient.PollAsync));
    }

    [Fact]
    public void ExternalDependencyAutoVirtualizer_ProxiesBrokerTransports_WhilePreservingSqlInboxOutboxAndBootstrappers()
    {
        ServiceCollection services = new();
        services.AddSingleton<IFakeBrokerTransport, FakeKafkaTransport>();
        services.AddSingleton<IFakeConsumerClientFactory, FakeKafkaConsumerClientFactory>();
        services.AddSingleton<IFakeKafkaInbox, FakeKafkaSqlInbox>();
        services.AddSingleton<IFakeRabbitOutboxPublisher, FakeRabbitSqlOutboxPublisher>();
        services.AddSingleton<IFakeDataStorage, FakeKafkaDataStorage>();
        services.AddSingleton<IFakeStorageInitializer, FakeServiceBusStorageInitializer>();
        services.AddSingleton<IHostedService, FakeKafkaConsumerHostedService>();
        services.AddSingleton<IHostedService, FakeServiceBusBootstrapper>();
        services.AddSingleton<IHostedService, FakeKafkaStorageInitializerHostedService>();

        Dictionary<string, object?> hostProperties = new(StringComparer.OrdinalIgnoreCase);
        int virtualizedCount = ExternalDependencyAutoVirtualizer.VirtualizeExternalDependencies(services, hostProperties);

        Assert.Equal(3, virtualizedCount);

        using ServiceProvider provider = services.BuildServiceProvider();

        // Broker transport & consumer client factory ARE virtualized via DispatchProxy
        IFakeBrokerTransport transport = provider.GetRequiredService<IFakeBrokerTransport>();
        Assert.IsAssignableFrom<ExternalDependencyAutoProxy>(transport);
        Assert.IsAssignableFrom<ExternalDependencyAutoProxy>(provider.GetRequiredService<IFakeConsumerClientFactory>());

        // SQL Inbox, Outbox, DataStorage, StorageInitializer are PRESERVED untouched
        Assert.IsType<FakeKafkaSqlInbox>(provider.GetRequiredService<IFakeKafkaInbox>());
        Assert.IsType<FakeRabbitSqlOutboxPublisher>(provider.GetRequiredService<IFakeRabbitOutboxPublisher>());
        Assert.IsType<FakeKafkaDataStorage>(provider.GetRequiredService<IFakeDataStorage>());
        Assert.IsType<FakeServiceBusStorageInitializer>(provider.GetRequiredService<IFakeStorageInitializer>());

        // Direct Kafka hosted service neutralized, while SQL bootstrapper & storage initializer hosted services preserved
        IHostedService[] hostedServices = provider.GetServices<IHostedService>().ToArray();
        Assert.DoesNotContain(hostedServices, static hs => hs is FakeKafkaConsumerHostedService);
        Assert.Contains(hostedServices, static hs => hs is FakeServiceBusBootstrapper);
        Assert.Contains(hostedServices, static hs => hs is FakeKafkaStorageInitializerHostedService);
    }

    // =========================================================================
    // X3-B: MuonroiSecurityWebAppFactory — Empty Relational ConnectionStrings:*
    // =========================================================================

    [Fact]
    public void BuildContainerConnectionStringOverridesWithDatabases_RedirectsEmptyRelationalBusDbKeys_AndSkipsNonRelationalKeys()
    {
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=prod-sql;Database=AppMainDb;",
                ["ConnectionStrings:MyBusDb"] = "",
                ["ConnectionStrings:OutboxDb"] = "   ",
                ["ConnectionStrings:Redis"] = "",
                ["ConnectionStrings:Kafka"] = "",
                ["ConnectionStrings:RabbitMq"] = "amqp://localhost",
                ["ConnectionStrings:ServiceBus"] = "",
                ["ConnectionStrings:BlobStorage"] = ""
            })
            .Build();

        const string containerConn = "Server=127.0.0.1,14333;User Id=sa;Password=TestPass123!;TrustServerCertificate=True;Database=master;";
        Dictionary<string, string?> overrides = MuonroiSecurityWebAppFactory<PeerGrpcStartup>
            .BuildContainerConnectionStringOverridesWithDatabases(
                config,
                containerConn,
                "SqlServer",
                out List<(string DatabaseName, string ConnectionString)> distinctDatabases);

        Assert.Empty(distinctDatabases);
        Assert.Equal(containerConn, overrides["ConnectionStrings:DefaultConnection"]);
        Assert.Equal(containerConn, overrides["ConnectionStrings:MyBusDb"]);
        Assert.Equal(containerConn, overrides["ConnectionStrings:OutboxDb"]);

        Assert.False(overrides.ContainsKey("ConnectionStrings:Redis"));
        Assert.False(overrides.ContainsKey("ConnectionStrings:Kafka"));
        Assert.False(overrides.ContainsKey("ConnectionStrings:RabbitMq"));
        Assert.False(overrides.ContainsKey("ConnectionStrings:ServiceBus"));
        Assert.False(overrides.ContainsKey("ConnectionStrings:BlobStorage"));
    }

    // =========================================================================
    // Y4: SecurityMeshHost — Real In-Process Multi-Service gRPC Mesh
    // =========================================================================

    [Fact]
    public async Task SecurityMeshHost_RoutesGrpcCallsWithSocketsHttpHandlerAndVirtualGrpcRegistered_DirectlyToRealPeerTestServer()
    {
        await using SecurityMeshHost mesh = new();
        mesh.AddService<PeerGrpcStartup>("peer")
            .RouteGrpc("bff", "http://127.0.0.1:5191", "peer");

        PeerGrpcCaptureState peerState = mesh.GetServiceProvider("peer").GetRequiredService<PeerGrpcCaptureState>();

        // Configure an IHttpClientFactory pipeline with SocketsHttpHandler (like Grpc.Net.ClientFactory)
        // AND VirtualGrpcDownstreamHandler registered alongside SecurityMeshHost routing.
        ServiceCollection services = new();
        services.AddHttpClient("peer-grpc")
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true
            });

        VirtualGrpcDownstreamHandler virtualGrpc = new();
        services.AddVirtualGrpcDownstream(virtualGrpc);
        mesh.CreateRoutingServicesConfigurator("bff")(services);

        using ServiceProvider provider = services.BuildServiceProvider();
        IHttpMessageHandlerFactory handlerFactory = provider.GetRequiredService<IHttpMessageHandlerFactory>();
        HttpMessageHandler pipeline = handlerFactory.CreateHandler("peer-grpc");

        // MeshPrimaryHandlerProxy must hide SocketsHttpHandler so GrpcChannel selects PassiveSubchannelTransport
        Assert.False(ContainsVisibleSocketsHttpHandler(pipeline));

        long virtualCountBefore = virtualGrpc.TotalInterceptedCalls;

        using HttpClient client = new(pipeline, disposeHandler: false);
        byte[] requestFrame = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(Encoding.UTF8.GetBytes("hello-peer"));

        using HttpRequestMessage routedGrpcReq = new(HttpMethod.Post, "http://127.0.0.1:5191/acme.peer.v1.Greeter/SayHello")
        {
            Version = HttpVersion.Version20,
            Content = new ByteArrayContent(requestFrame)
        };
        routedGrpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        routedGrpcReq.Headers.TryAddWithoutValidation("x-site-code", "SITE-ALPHA");
        routedGrpcReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "mesh-jwt-token");

        using HttpResponseMessage routedGrpcRes = await client.SendAsync(routedGrpcReq);

        Assert.Equal(HttpStatusCode.OK, routedGrpcRes.StatusCode);
        Assert.Equal(HttpVersion.Version20, routedGrpcRes.Version);
        Assert.True(routedGrpcRes.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? statuses));
        Assert.Equal("0", Assert.Single(statuses));

        byte[] responseBody = await routedGrpcRes.Content.ReadAsByteArrayAsync();
        Assert.Equal(
            VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(Encoding.UTF8.GetBytes("peer-ack:SITE-ALPHA")),
            responseBody);

        // Real peer TestServer received the exact headers
        Assert.Equal(1, peerState.CallCount);
        Assert.Equal("SITE-ALPHA", peerState.LastSiteCode);
        Assert.Equal("Bearer mesh-jwt-token", peerState.LastAuthorization);

        // Mesh-routed gRPC call MUST NOT increment VirtualGrpcDownstreamHandler.TotalInterceptedCalls
        Assert.Equal(0, virtualGrpc.TotalInterceptedCalls);
        Assert.Equal(virtualCountBefore, virtualGrpc.TotalInterceptedCalls);
        Assert.Empty(virtualGrpc.CapturedCalls);
        Assert.Single(mesh.RecordedCrossServiceCalls, static c =>
            c.SourceService == "bff"
            && c.TargetService == "peer"
            && c.HadAuthorizationHeader
            && c.StatusCode == StatusCodes.Status200OK);

        // Unrouted external gRPC call MUST still fall through to VirtualGrpcDownstreamHandler
        using HttpRequestMessage unroutedGrpcReq = new(HttpMethod.Post, "http://127.0.0.1:19998/acme.external.v1.Other/Ping")
        {
            Version = HttpVersion.Version20,
            Content = new ByteArrayContent([0, 0, 0, 0, 0])
        };
        unroutedGrpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

        using HttpResponseMessage unroutedRes = await client.SendAsync(unroutedGrpcReq);
        Assert.Equal(HttpStatusCode.OK, unroutedRes.StatusCode);
        Assert.Single(virtualGrpc.CapturedCalls);
        Assert.Equal("/acme.external.v1.Other/Ping", virtualGrpc.CapturedCalls[0].GrpcPath);
    }

    [Fact]
    public async Task SecurityMeshHost_RunDeepAuditAsync_RoutesMatchedGrpcToRealPeer_WhileAutoVirtualizeGrpcIsEnabled()
    {
        await using SecurityMeshHost mesh = new();
        mesh.AddService<PeerGrpcStartup>("peer")
            .AddService<BffGrpcCallerStartup>(
                "bff",
                options =>
                {
                    options.Profile = SecurityAuditProfile.StandardAspNetCore;
                    options.AutoVirtualizeGrpcDownstreams = true;
                    options.EnableBoundaryValidationRunner = false;
                    options.EnableBuiltInBusinessLogicPacks = false;
                    options.EnableBuiltInSinkProbes = false;
                    options.EnableIlBranchSeedFuzzing = false;
                    options.EnableCoverageGuidedFuzzing = false;
                    options.EnableAdaptiveRandomWalk = false;
                    options.EnableGrpcServerSimulation = false;
                    options.EnableEventConsumerSimulation = false;
                    options.EnableBackgroundJobSimulation = false;
                })
            .RouteGrpc("bff", "http://127.0.0.1:5192", "peer");

        PeerGrpcCaptureState peerState = mesh.GetServiceProvider("peer").GetRequiredService<PeerGrpcCaptureState>();
        VirtualGrpcDownstreamHandler bffVirtualGrpc = mesh.GetServiceProvider("bff").GetRequiredService<VirtualGrpcDownstreamHandler>();

        long virtualCountBefore = bffVirtualGrpc.TotalInterceptedCalls;
        using HttpClient bffClient = mesh.CreateClient("bff");
        using HttpRequestMessage req = new(HttpMethod.Get, "/api/bff/ping-peer");
        req.Headers.TryAddWithoutValidation("x-site-code", "SITE-BETA");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "bff-token");

        using HttpResponseMessage res = await bffClient.SendAsync(req);
        string body = await res.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("peer-ack:SITE-BETA", body, StringComparison.Ordinal);
        Assert.Equal(1, peerState.CallCount);
        Assert.Equal("SITE-BETA", peerState.LastSiteCode);
        Assert.Equal("Bearer bff-token", peerState.LastAuthorization);
        Assert.Equal(0, bffVirtualGrpc.TotalInterceptedCalls);
        Assert.Equal(virtualCountBefore, bffVirtualGrpc.TotalInterceptedCalls);

        MSecurityAuditReport report = await mesh.RunDeepAuditAsync("bff");
        Assert.NotNull(report);
        Assert.NotNull(report.Graph);
    }

    private static bool ContainsVisibleSocketsHttpHandler(HttpMessageHandler handler)
    {
        if (handler is SocketsHttpHandler)
        {
            return true;
        }

        HttpMessageHandler? current = handler;
        while (current is DelegatingHandler delegating)
        {
            current = delegating.InnerHandler;
            if (current is SocketsHttpHandler)
            {
                return true;
            }
        }

        return false;
    }

    // =========================================================================
    // Test Fixtures (100% generic, zero project-specific names)
    // =========================================================================

    public sealed class FakeOperateResult
    {
        private FakeOperateResult(bool succeeded) => Succeeded = succeeded;

        public bool Succeeded { get; }

        public static FakeOperateResult Success { get; } = new(true);
    }

    public readonly struct FakeBrokerAddress(string name, string endpoint)
    {
        public string Name { get; } = string.IsNullOrEmpty(name)
            ? throw new ArgumentNullException(nameof(name))
            : name;

        public string Endpoint { get; } = string.IsNullOrEmpty(endpoint)
            ? throw new ArgumentNullException(nameof(endpoint))
            : endpoint;
    }

    public sealed class FakeEndpointRecord(string host, Uri baseUri, TimeSpan timeout)
    {
        public string Host { get; } = host ?? throw new ArgumentNullException(nameof(host));
        public Uri BaseUri { get; } = baseUri ?? throw new ArgumentNullException(nameof(baseUri));
        public TimeSpan Timeout { get; } = timeout;
    }

    public interface IFakeBrokerTransport
    {
        FakeBrokerAddress BrokerAddress { get; }
        FakeEndpointRecord DescribeEndpoint();
        Task<FakeOperateResult> SendAsync(string topic, string payload);
    }

    public interface IFakeConsumerClient : IDisposable
    {
        FakeBrokerAddress BrokerAddress { get; }
        Task ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken);
        ValueTask PollAsync(CancellationToken cancellationToken);
    }

    public interface IFakeConsumerClientFactory
    {
        Task<IFakeConsumerClient> CreateAsync(string groupName, CancellationToken cancellationToken);
    }

    public interface IFakeKafkaInbox
    {
        Task RecordAsync(string messageId);
    }

    public interface IFakeRabbitOutboxPublisher
    {
        Task EnqueueAsync(string topic, string payload);
    }

    public interface IFakeDataStorage
    {
        Task StoreAsync(string id);
    }

    public interface IFakeStorageInitializer
    {
        Task InitializeAsync(CancellationToken cancellationToken);
    }

    private sealed class FakeKafkaTransport : IFakeBrokerTransport
    {
        private readonly System.Net.Sockets.TcpClient? _transportSocket = null;
        public FakeBrokerAddress BrokerAddress => new("kafka", "localhost:9092");
        public FakeEndpointRecord DescribeEndpoint() => new("localhost", new Uri("http://localhost:9092"), TimeSpan.FromSeconds(5));
        public Task<FakeOperateResult> SendAsync(string topic, string payload) =>
            _transportSocket is null
                ? throw new InvalidOperationException("Should be virtualized.")
                : throw new InvalidOperationException("Should be virtualized.");
    }

    private sealed class FakeKafkaConsumerClientFactory : IFakeConsumerClientFactory
    {
        private readonly System.Net.Sockets.TcpClient? _consumerSocket = null;
        public Task<IFakeConsumerClient> CreateAsync(string groupName, CancellationToken cancellationToken) =>
            _consumerSocket is null
                ? throw new InvalidOperationException("Should be virtualized.")
                : throw new InvalidOperationException("Should be virtualized.");
    }

    private sealed class FakeKafkaSqlInbox : IFakeKafkaInbox
    {
        public Task RecordAsync(string messageId) => Task.CompletedTask;
    }

    private sealed class FakeRabbitSqlOutboxPublisher : IFakeRabbitOutboxPublisher
    {
        public Task EnqueueAsync(string topic, string payload) => Task.CompletedTask;
    }

    private sealed class FakeKafkaDataStorage : IFakeDataStorage
    {
        public Task StoreAsync(string id) => Task.CompletedTask;
    }

    private sealed class FakeServiceBusStorageInitializer : IFakeStorageInitializer
    {
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeKafkaConsumerHostedService : IHostedService
    {
        private readonly System.Net.Sockets.TcpClient? _brokerSocket = null;
        public Task StartAsync(CancellationToken cancellationToken) => _brokerSocket is null ? Task.CompletedTask : Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeServiceBusBootstrapper : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeKafkaStorageInitializerHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class PeerGrpcCaptureState
    {
        public int CallCount { get; set; }
        public string? LastSiteCode { get; set; }
        public string? LastAuthorization { get; set; }
    }

    public sealed class PeerGrpcStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<PeerGrpcCaptureState>();
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/acme.peer.v1.Greeter/SayHello", async context =>
                {
                    PeerGrpcCaptureState state = context.RequestServices.GetRequiredService<PeerGrpcCaptureState>();
                    state.CallCount++;
                    state.LastSiteCode = context.Request.Headers["x-site-code"].ToString();
                    state.LastAuthorization = context.Request.Headers.Authorization.ToString();

                    byte[] payload = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(
                        Encoding.UTF8.GetBytes($"peer-ack:{state.LastSiteCode}"));

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/grpc";
                    context.Response.AppendTrailer("grpc-status", "0");
                    await context.Response.Body.WriteAsync(payload, context.RequestAborted);
                });
            });
        }
    }

    public sealed class BffGrpcCallerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("peer-grpc-client", static c => c.BaseAddress = new Uri("http://127.0.0.1:5192"))
                .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
                {
                    EnableMultipleHttp2Connections = true
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/bff/ping-peer", async context =>
                {
                    IHttpClientFactory factory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
                    HttpClient grpcClient = factory.CreateClient("peer-grpc-client");

                    byte[] frame = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(
                        Encoding.UTF8.GetBytes("ping"));
                    using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.peer.v1.Greeter/SayHello")
                    {
                        Version = HttpVersion.Version20,
                        Content = new ByteArrayContent(frame)
                    };
                    grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

                    if (context.Request.Headers.TryGetValue("x-site-code", out var siteCode))
                    {
                        grpcReq.Headers.TryAddWithoutValidation("x-site-code", siteCode.ToString());
                    }

                    if (context.Request.Headers.TryGetValue("Authorization", out var auth))
                    {
                        grpcReq.Headers.TryAddWithoutValidation("Authorization", auth.ToString());
                    }

                    using HttpResponseMessage grpcRes = await grpcClient.SendAsync(grpcReq, context.RequestAborted);
                    byte[] rawBytes = await grpcRes.Content.ReadAsByteArrayAsync(context.RequestAborted);
                    string payloadText = rawBytes.Length > 5
                        ? Encoding.UTF8.GetString(rawBytes, 5, rawBytes.Length - 5)
                        : string.Empty;

                    context.Response.StatusCode = (int)grpcRes.StatusCode;
                    await context.Response.WriteAsync(payloadText, context.RequestAborted);
                });
            });
        }
    }
}
