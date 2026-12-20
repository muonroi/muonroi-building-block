using Grpc.Net.ClientFactory;

namespace Muonroi.Tenancy.SiteProfile.Grpc.Tests;

public sealed class GrpcClientFactoryAccessorTests
{
    private sealed class TrackingCallInvoker(string tag) : CallInvoker
    {
        public string Tag { get; } = tag;

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request)
            => (TResponse)(object)$"{Tag}:{request}";

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request)
            => throw new NotSupportedException();

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request)
            => throw new NotSupportedException();

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options)
            => throw new NotSupportedException();

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options)
            => throw new NotSupportedException();
    }

    private static readonly Method<string, string> TestMethod = new(
        MethodType.Unary,
        "test.Service",
        "Ping",
        Marshallers.Create(s => System.Text.Encoding.UTF8.GetBytes(s), b => System.Text.Encoding.UTF8.GetString(b)),
        Marshallers.Create(s => System.Text.Encoding.UTF8.GetBytes(s), b => System.Text.Encoding.UTF8.GetString(b)));

    private class StandardClient : ClientBase
    {
        public StandardClient() : base() { }
        public StandardClient(CallInvoker callInvoker) : base(callInvoker) { }
        public string Ping(string input) => CallInvoker.BlockingUnaryCall(TestMethod, null, new CallOptions(), input);
    }

    private class AnotherClient : ClientBase
    {
        public AnotherClient() : base() { }
        public AnotherClient(CallInvoker callInvoker) : base(callInvoker) { }
        public CallInvoker? ExposedInvoker => CallInvoker;
    }

    private class NoInvokerCtorClient : ClientBase
    {
        public NoInvokerCtorClient(CallInvoker callInvoker, int marker) : base(callInvoker)
        {
            _ = marker;
        }
    }

    private sealed class StubGrpcClientFactory(Func<Type, string, object> resolver) : GrpcClientFactory
    {
        public List<(Type ClientType, string Name)> RequestedCalls { get; } = [];

        public override TClient CreateClient<TClient>(string name)
            where TClient : class
        {
            RequestedCalls.Add((typeof(TClient), name));
            return (TClient)resolver(typeof(TClient), name);
        }
    }

    [Fact]
    public void IsInitialized_FalseBeforeInitialize_TrueAfter()
    {
        var accessor = new GrpcClientFactoryAccessor();
        accessor.IsInitialized.Should().BeFalse();

        var factory = new StubGrpcClientFactory((_, _) => throw new InvalidOperationException());
        var registry = new SiteGrpcClientRegistry();

        accessor.Initialize(factory, registry);

        accessor.IsInitialized.Should().BeTrue();
        factory.RequestedCalls.Should().BeEmpty();
    }

    [Fact]
    public void Initialize_NullFactory_ThrowsMArgumentException()
    {
        var accessor = new GrpcClientFactoryAccessor();
        var registry = new SiteGrpcClientRegistry();

        var act = () => accessor.Initialize(null!, registry);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void Initialize_NullRegistry_ThrowsMArgumentException()
    {
        var accessor = new GrpcClientFactoryAccessor();
        var factory = new StubGrpcClientFactory((_, _) => new StandardClient());

        var act = () => accessor.Initialize(factory, null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void Initialize_CachesInvokerByServiceName_AndSkipsDuplicateKey()
    {
        var invoker = new TrackingCallInvoker("primary");
        var factory = new StubGrpcClientFactory((type, name) =>
        {
            if (name == "fcd")
            {
                return new StandardClient(invoker);
            }
            throw new InvalidOperationException($"Not found: {name}");
        });

        var registry = new SiteGrpcClientRegistry();
        registry.Add(new SiteGrpcClientDescriptor("TCI", "fcd", typeof(StandardClient)));
        // Duplicate (ClientType.FullName, ServiceName) for another site should be skipped
        registry.Add(new SiteGrpcClientDescriptor("DEFAULT", "fcd", typeof(StandardClient)));

        var accessor = new GrpcClientFactoryAccessor();
        accessor.Initialize(factory, registry);

        accessor.IsInitialized.Should().BeTrue();
        factory.RequestedCalls.Should().ContainSingle();

        var created = accessor.CreateClient(typeof(StandardClient), "fcd") as StandardClient;
        created.Should().NotBeNull();
        created!.Ping("hello").Should().Be("primary:hello");
    }

    [Fact]
    public void Initialize_FallsBackAcrossCandidateNames_WhenEarlierNamesThrow()
    {
        var invoker = new TrackingCallInvoker("fallback-name");
        var factory = new StubGrpcClientFactory((type, name) =>
        {
            if (name == typeof(StandardClient).Name)
            {
                return new StandardClient(invoker);
            }
            throw new InvalidOperationException($"Not registered under {name}");
        });

        var registry = new SiteGrpcClientRegistry();
        registry.Add(new SiteGrpcClientDescriptor("TCI", "fcd", typeof(StandardClient)));

        var accessor = new GrpcClientFactoryAccessor();
        accessor.Initialize(factory, registry);

        // Tried ServiceName, FullName, then Name
        factory.RequestedCalls.Should().HaveCount(3);
        factory.RequestedCalls.Select(c => c.Name)
            .Should().Equal("fcd", typeof(StandardClient).FullName, typeof(StandardClient).Name);

        var created = accessor.CreateClient(typeof(StandardClient), "fcd") as StandardClient;
        created.Should().NotBeNull();
        created!.Ping("hi").Should().Be("fallback-name:hi");
    }

    [Fact]
    public void Initialize_WhenAllNamesThrow_DoesNotCacheInvoker()
    {
        var factory = new StubGrpcClientFactory((_, _) => throw new InvalidOperationException("missing"));
        var registry = new SiteGrpcClientRegistry();
        registry.Add(new SiteGrpcClientDescriptor("TCI", "fcd", typeof(StandardClient)));

        var accessor = new GrpcClientFactoryAccessor();
        accessor.Initialize(factory, registry);

        accessor.IsInitialized.Should().BeTrue();
        factory.RequestedCalls.Should().HaveCount(3);
        accessor.CreateClient(typeof(StandardClient), "fcd").Should().BeNull();
    }

    [Fact]
    public void CreateClient_FallsBackToMatchingTypeAcrossDifferentServiceName()
    {
        var invoker = new TrackingCallInvoker("cross-svc");
        var factory = new StubGrpcClientFactory((_, _) => new StandardClient(invoker));
        var registry = new SiteGrpcClientRegistry();
        registry.Add(new SiteGrpcClientDescriptor("TCI", "primary-svc", typeof(StandardClient)));

        var accessor = new GrpcClientFactoryAccessor();
        accessor.Initialize(factory, registry);

        // Request with a different serviceName triggers fallback lookup by FullName
        var created = accessor.CreateClient(typeof(StandardClient), "other-svc") as StandardClient;
        created.Should().NotBeNull();
        created!.Ping("yo").Should().Be("cross-svc:yo");
    }

    [Fact]
    public void CreateClient_NoMatchingType_ReturnsNull()
    {
        var invoker = Substitute.For<CallInvoker>();
        var factory = new StubGrpcClientFactory((_, _) => new StandardClient(invoker));
        var registry = new SiteGrpcClientRegistry();
        registry.Add(new SiteGrpcClientDescriptor("TCI", "fcd", typeof(StandardClient)));

        var accessor = new GrpcClientFactoryAccessor();
        accessor.Initialize(factory, registry);

        accessor.CreateClient(typeof(AnotherClient), "fcd").Should().BeNull();
    }

    [Fact]
    public void CreateClient_ClientWithoutCallInvokerConstructor_ReturnsNullForExactAndFallbackLookup()
    {
        var invoker = Substitute.For<CallInvoker>();
        var factory = new StubGrpcClientFactory((_, _) => new NoInvokerCtorClient(invoker, 1));
        var registry = new SiteGrpcClientRegistry();
        registry.Add(new SiteGrpcClientDescriptor("TCI", "fcd", typeof(NoInvokerCtorClient)));

        var accessor = new GrpcClientFactoryAccessor();
        accessor.Initialize(factory, registry);

        // Exact match returns null because no single-parameter CallInvoker ctor exists
        accessor.CreateClient(typeof(NoInvokerCtorClient), "fcd").Should().BeNull();
        // Fallback match also returns null because no single-parameter CallInvoker ctor exists
        accessor.CreateClient(typeof(NoInvokerCtorClient), "other-svc").Should().BeNull();
    }
}
