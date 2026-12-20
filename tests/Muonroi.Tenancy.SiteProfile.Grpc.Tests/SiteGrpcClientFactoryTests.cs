using Grpc.Net.ClientFactory;

namespace Muonroi.Tenancy.SiteProfile.Grpc.Tests;

public sealed class SiteGrpcClientFactoryTests
{
    private interface IFakeFacade { }
    private class FakeFacadeImpl : IFakeFacade { }

    private abstract class FakeClient : ClientBase
    {
        protected FakeClient() : base() { }
        protected FakeClient(CallInvoker callInvoker) : base(callInvoker) { }
    }

    private class ConcreteFakeClient : FakeClient
    {
        public ConcreteFakeClient() : base() { }
        public ConcreteFakeClient(CallInvoker callInvoker) : base(callInvoker) { }
    }

    private class UnrelatedFakeClient : ClientBase
    {
        public UnrelatedFakeClient() : base() { }
        public UnrelatedFakeClient(CallInvoker callInvoker) : base(callInvoker) { }
    }

    private sealed class StubGrpcClientFactory(Func<Type, string, object> factory) : GrpcClientFactory
    {
        public override TClient CreateClient<TClient>(string name)
            where TClient : class
            => (TClient)factory(typeof(TClient), name);
    }

    private readonly ISiteProfileResolver _resolver;
    private readonly SiteGrpcClientRegistry _registry;
    private readonly GrpcClientFactoryAccessor _accessor;
    private readonly IServiceCollection _services;
    private SiteGrpcClientFactory _factory = null!;

    public SiteGrpcClientFactoryTests()
    {
        _resolver = Substitute.For<ISiteProfileResolver>();
        _registry = new SiteGrpcClientRegistry();
        _accessor = new GrpcClientFactoryAccessor();
        _services = new ServiceCollection();
    }

    private void BuildFactory()
    {
        _factory = new SiteGrpcClientFactory(_resolver, _registry, _accessor, _services.BuildServiceProvider());
    }

    [Fact]
    public void CreateForCurrentSite_ResolvesCorrectDescriptor_ButCreateClientReturnsNull_ThrowsInvalidOperationException()
    {
        _resolver.Current.SiteId.Returns("TCI");
        var descriptor = new SiteGrpcClientDescriptor("TCI", "test-svc", typeof(ConcreteFakeClient));
        _registry.Add(descriptor);
        BuildFactory();

        var act = () => _factory.CreateForCurrentSite<ConcreteFakeClient>("test-svc");

        act.Should().Throw<MInternalException>()
            .WithMessage("*No gRPC client cached*");
    }

    [Fact]
    public void CreateForCurrentSite_FallsBackToDefault_ButCreateClientReturnsNull_ThrowsInvalidOperationException()
    {
        _resolver.Current.SiteId.Returns("UNKNOWN");
        var descriptor = new SiteGrpcClientDescriptor("default", "test-svc", typeof(ConcreteFakeClient));
        _registry.Add(descriptor);
        BuildFactory();

        var act = () => _factory.CreateForCurrentSite<ConcreteFakeClient>("test-svc");

        act.Should().Throw<MInternalException>()
            .WithMessage("*No gRPC client cached*");
    }

    [Fact]
    public void CreateForCurrentSite_UnknownSite_NoDefault_ThrowsInvalidOperationException()
    {
        _resolver.Current.SiteId.Returns("TCI");
        BuildFactory();

        var act = () => _factory.CreateForCurrentSite<ConcreteFakeClient>("test-svc");

        act.Should().Throw<MInternalException>()
            .WithMessage("*No gRPC client registered for site 'TCI'*");
    }

    [Fact]
    public void CreateForCurrentSite_NullServiceName_ThrowsArgumentException()
    {
        BuildFactory();
        var act = () => _factory.CreateForCurrentSite<ConcreteFakeClient>("");

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void CreateFacadeForCurrentSite_ResolvesKeyedFacade()
    {
        _resolver.Current.SiteId.Returns("TCI");
        var expectedFacade = new FakeFacadeImpl();
        _services.AddKeyedSingleton<IFakeFacade>("facade:test-svc:TCI", expectedFacade);
        BuildFactory();

        var result = _factory.CreateFacadeForCurrentSite<IFakeFacade>("test-svc");

        result.Should().BeSameAs(expectedFacade);
    }

    [Fact]
    public void CreateFacadeForCurrentSite_FallsBackToDefault()
    {
        _resolver.Current.SiteId.Returns("UNKNOWN");
        var expectedFacade = new FakeFacadeImpl();
        _services.AddKeyedSingleton<IFakeFacade>("facade:test-svc:default", expectedFacade);
        BuildFactory();

        var result = _factory.CreateFacadeForCurrentSite<IFakeFacade>("test-svc");

        result.Should().BeSameAs(expectedFacade);
    }

    [Fact]
    public void CreateFacadeForCurrentSite_NoFacade_ThrowsInvalidOperationException()
    {
        _resolver.Current.SiteId.Returns("TCI");
        BuildFactory();

        var act = () => _factory.CreateFacadeForCurrentSite<IFakeFacade>("test-svc");

        act.Should().Throw<MInternalException>()
            .WithMessage("*No gRPC facade registered for site 'TCI'*");
    }

    [Fact]
    public void CreateFacadeForCurrentSite_EmptyServiceName_ThrowsMArgumentException()
    {
        BuildFactory();

        var act = () => _factory.CreateFacadeForCurrentSite<IFakeFacade>("");

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void CreateForCurrentSite_WhenClientCached_ReturnsTypedClient()
    {
        _resolver.Current.SiteId.Returns("TCI");
        _registry.Add(new SiteGrpcClientDescriptor("TCI", "test-svc", typeof(ConcreteFakeClient)));

        var invoker = Substitute.For<CallInvoker>();
        _accessor.Initialize(
            new StubGrpcClientFactory((_, _) => new ConcreteFakeClient(invoker)),
            _registry);
        BuildFactory();

        var result = _factory.CreateForCurrentSite<FakeClient>("test-svc");

        result.Should().BeOfType<ConcreteFakeClient>();
    }

    [Fact]
    public void CreateForCurrentSite_FallsBackToDefault_WhenCached_ReturnsTypedClient()
    {
        _resolver.Current.SiteId.Returns("UNKNOWN");
        _registry.Add(new SiteGrpcClientDescriptor("default", "other-svc", typeof(ConcreteFakeClient)));
        _registry.Add(new SiteGrpcClientDescriptor("default", "test-svc", typeof(ConcreteFakeClient)));

        var invoker = Substitute.For<CallInvoker>();
        _accessor.Initialize(
            new StubGrpcClientFactory((_, _) => new ConcreteFakeClient(invoker)),
            _registry);
        BuildFactory();

        var result = _factory.CreateForCurrentSite<ConcreteFakeClient>("test-svc");

        result.Should().BeOfType<ConcreteFakeClient>();
    }

    [Fact]
    public void CreateForCurrentSite_DefaultRegisteredForDifferentServiceName_ThrowsMInternalException()
    {
        _resolver.Current.SiteId.Returns("UNKNOWN");
        _registry.Add(new SiteGrpcClientDescriptor("default", "other-svc", typeof(ConcreteFakeClient)));
        BuildFactory();

        var act = () => _factory.CreateForCurrentSite<ConcreteFakeClient>("test-svc");

        act.Should().Throw<MInternalException>()
            .WithMessage("*No gRPC client registered for site 'UNKNOWN'*");
    }

    [Fact]
    public void CreateForCurrentSite_WhenCachedClientDoesNotDeriveFromTBase_ThrowsInvalidCastException()
    {
        _resolver.Current.SiteId.Returns("TCI");
        _registry.Add(new SiteGrpcClientDescriptor("TCI", "test-svc", typeof(UnrelatedFakeClient)));

        var invoker = Substitute.For<CallInvoker>();
        _accessor.Initialize(
            new StubGrpcClientFactory((_, _) => new UnrelatedFakeClient(invoker)),
            _registry);
        BuildFactory();

        var act = () => _factory.CreateForCurrentSite<ConcreteFakeClient>("test-svc");

        act.Should().Throw<InvalidCastException>()
            .WithMessage("*cannot be cast to 'ConcreteFakeClient'*");
    }
}
