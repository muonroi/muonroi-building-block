using Grpc.Net.ClientFactory;
using Microsoft.AspNetCore.Builder;

namespace Muonroi.Tenancy.SiteProfile.Grpc.Tests;

public sealed class SiteGrpcExtensionsTests
{
    public class FakeBase { }
    public class FakeImpl : FakeBase { }

    public abstract class FakeClient : ClientBase
    {
        protected FakeClient() : base() { }
        protected FakeClient(CallInvoker callInvoker) : base(callInvoker) { }
    }

    public class ConcreteFakeClient : FakeClient
    {
        public ConcreteFakeClient() : base() { }
        public ConcreteFakeClient(CallInvoker callInvoker) : base(callInvoker) { }
    }

    [Fact]
    public void AddSiteGrpcServices_RegistersISiteCodeHolder()
    {
        var services = new ServiceCollection();
        services.AddSiteGrpcServices();
        var sp = services.BuildServiceProvider();

        var holder = sp.GetService<ISiteCodeHolder>();
        holder.Should().NotBeNull();
        holder.Should().BeOfType<SiteCodeHolder>();
    }

    [Fact]
    public void AddSiteGrpcServices_RegistersSiteCodeGrpcInterceptor()
    {
        var services = new ServiceCollection();
        services.AddSiteGrpcServices();
        var sp = services.BuildServiceProvider();

        var interceptor = sp.GetService<SiteCodeGrpcInterceptor>();
        interceptor.Should().NotBeNull();
    }

    [Fact]
    public void AddSiteGrpcServices_ConfiguresOptions()
    {
        var services = new ServiceCollection();
        services.AddSiteGrpcServices(o =>
        {
            o.MetadataKey = "x-site";
            o.Required = false;
        });
        var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptions<SiteGrpcOptions>>().Value;
        options.MetadataKey.Should().Be("x-site");
        options.Required.Should().BeFalse();
    }

    [Fact]
    public void AddSiteGrpcServices_DefaultOptions_MetadataKeyIsSiteCode()
    {
        var services = new ServiceCollection();
        services.AddSiteGrpcServices();
        var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptions<SiteGrpcOptions>>().Value;
        options.MetadataKey.Should().Be("SiteCode");
        options.Required.Should().BeTrue();
    }

    [Fact]
    public void AddSiteGrpcClient_RegistersDescriptor()
    {
        var services = new ServiceCollection();
        services.AddSiteGrpcClient<ConcreteFakeClient>("TCI", "test-svc");
        var sp = services.BuildServiceProvider();

        var descriptors = sp.GetServices<SiteGrpcClientDescriptor>();
        descriptors.Should().ContainSingle(d => 
            d.SiteId == "TCI" && 
            d.ServiceName == "test-svc" && 
            d.ClientType == typeof(ConcreteFakeClient));
    }

    [Fact]
    public void AddSiteGrpcHandler_RegistersKeyedService()
    {
        var services = new ServiceCollection();
        services.AddSiteGrpcHandler<FakeBase, FakeImpl>("TCI");
        var sp = services.BuildServiceProvider();

        var handler = sp.GetKeyedService<FakeBase>("TCI");
        handler.Should().NotBeNull();
        handler.Should().BeOfType<FakeImpl>();
    }

    [Fact]
    public void AddSiteGrpcClientFactory_RegistersRegistryAndFactory()
    {
        var services = new ServiceCollection();
        // SiteGrpcClientFactory needs ISiteProfileResolver
        services.AddSingleton(Substitute.For<ISiteProfileResolver>());
        services.AddSiteGrpcClientFactory();
        var sp = services.BuildServiceProvider();

        sp.GetService<SiteGrpcClientRegistry>().Should().NotBeNull();
        sp.GetService<ISiteGrpcClientFactory>().Should().NotBeNull();
        sp.GetService<GrpcClientFactoryAccessor>().Should().NotBeNull();
    }

    [Fact]
    public void AddSiteGrpcDispatcher_RegistersDispatchHelper()
    {
        var services = new ServiceCollection();
        // SiteGrpcDispatchHelper depends on IServiceProvider, ISiteCodeHolder, IMLog
        services.AddSingleton(Substitute.For<IMLog<SiteGrpcDispatchHelper<FakeBase>>>());
        services.AddSiteGrpcServices();
        services.AddSiteGrpcDispatcher<FakeBase>();
        var sp = services.BuildServiceProvider();

        sp.GetService<SiteGrpcDispatchHelper<FakeBase>>().Should().NotBeNull();
    }

    public interface IFakeFacade { }
    public class FakeFacadeImpl : IFakeFacade 
    {
        public ConcreteFakeClient Client { get; }
        public FakeFacadeImpl(ConcreteFakeClient client) => Client = client;
    }

    public sealed class NonClientDependency(string value)
    {
        public string Value { get; } = value;
    }

    public sealed class FakeFacadeWithNonClientCtor(NonClientDependency dep) : IFakeFacade
    {
        public NonClientDependency Dependency { get; } = dep;
    }

    private sealed class StubGrpcClientFactory(Func<Type, string, object> factory) : GrpcClientFactory
    {
        public override TClient CreateClient<TClient>(string name)
            where TClient : class
            => (TClient)factory(typeof(TClient), name);
    }

    [Fact]
    public void AddSiteGrpcFacadeClient_RegistersKeyedService_AndResolvesWithDependencies()
    {
        var services = new ServiceCollection();
        var client = new ConcreteFakeClient();
        
        // Use real accessor as it is sealed and cannot be mocked by NSubstitute
        services.AddSingleton<GrpcClientFactoryAccessor>();
        services.AddSingleton(client); // Resolve via SP fallback
        services.AddSiteGrpcFacadeClient<IFakeFacade, FakeFacadeImpl>("TCI", "test-svc");
        var sp = services.BuildServiceProvider();

        var facade = sp.GetKeyedService<IFakeFacade>("facade:test-svc:TCI") as FakeFacadeImpl;
        
        facade.Should().NotBeNull();
        facade!.Client.Should().BeSameAs(client);
    }

    [Fact]
    public void AddSiteGrpcFacadeClient_ResolvesClientFromInitializedAccessor()
    {
        var invoker = Substitute.For<CallInvoker>();
        var registry = new SiteGrpcClientRegistry();
        registry.Add(new SiteGrpcClientDescriptor("TCI", "test-svc", typeof(ConcreteFakeClient)));

        var accessor = new GrpcClientFactoryAccessor();
        accessor.Initialize(new StubGrpcClientFactory((_, _) => new ConcreteFakeClient(invoker)), registry);

        var services = new ServiceCollection();
        services.AddSingleton(accessor);
        services.AddSiteGrpcFacadeClient<IFakeFacade, FakeFacadeImpl>("TCI", "test-svc");
        var sp = services.BuildServiceProvider();

        var facade = sp.GetKeyedService<IFakeFacade>("facade:test-svc:TCI") as FakeFacadeImpl;

        facade.Should().NotBeNull();
        facade!.Client.Should().NotBeNull();
    }

    [Fact]
    public void AddSiteGrpcFacadeClient_FallsBackToFirstConstructor_WhenNoClientBaseOnlyCtor()
    {
        var dep = new NonClientDependency("cfg");
        var services = new ServiceCollection();
        services.AddSingleton<GrpcClientFactoryAccessor>();
        services.AddSingleton(dep);
        services.AddSiteGrpcFacadeClient<IFakeFacade, FakeFacadeWithNonClientCtor>("TCI", "test-svc");
        var sp = services.BuildServiceProvider();

        var facade = sp.GetKeyedService<IFakeFacade>("facade:test-svc:TCI") as FakeFacadeWithNonClientCtor;

        facade.Should().NotBeNull();
        facade!.Dependency.Should().BeSameAs(dep);
    }

    [Fact]
    public void AddSiteGrpcFacadeClient_UnresolvableDependency_ThrowsMInternalException()
    {
        var services = new ServiceCollection();
        services.AddSingleton<GrpcClientFactoryAccessor>();
        services.AddSiteGrpcFacadeClient<IFakeFacade, FakeFacadeImpl>("TCI", "test-svc");
        var sp = services.BuildServiceProvider();

        var act = () => sp.GetKeyedService<IFakeFacade>("facade:test-svc:TCI");

        act.Should().Throw<MInternalException>()
            .WithMessage("*Cannot resolve gRPC client 'ConcreteFakeClient'*");
    }

    [Fact]
    public void AddSiteGrpcClientFactory_PopulatesRegistryWithRegisteredDescriptors()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<ISiteProfileResolver>());
        services.AddSiteGrpcClient<ConcreteFakeClient>("TCI", "fcd");
        services.AddSiteGrpcClient<ConcreteFakeClient>("default", "fcd");
        services.AddSiteGrpcClientFactory();
        var sp = services.BuildServiceProvider();

        var registry = sp.GetRequiredService<SiteGrpcClientRegistry>();

        registry.Descriptors.Should().HaveCount(2);
        registry.Descriptors.Select(d => d.SiteId).Should().Equal("TCI", "default");
    }

    [Fact]
    public async Task InitializeSiteGrpcClients_WithoutAccessorRegistered_IsNoOp()
    {
        var builder = WebApplication.CreateBuilder();
        await using var app = builder.Build();

        var returned = app.InitializeSiteGrpcClients();

        returned.Should().BeSameAs(app);
    }

    [Fact]
    public async Task InitializeSiteGrpcClients_WithoutGrpcClientFactory_LeavesAccessorUninitialized()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Substitute.For<ISiteProfileResolver>());
        builder.Services.AddSiteGrpcClientFactory();
        await using var app = builder.Build();

        var returned = app.InitializeSiteGrpcClients();

        returned.Should().BeSameAs(app);
        app.Services.GetRequiredService<GrpcClientFactoryAccessor>().IsInitialized.Should().BeFalse();
    }

    [Fact]
    public async Task InitializeSiteGrpcClients_WithoutRegistry_LeavesAccessorUninitialized()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<GrpcClientFactoryAccessor>();
        builder.Services.AddGrpcClient<ConcreteFakeClient>(o => o.Address = new Uri("http://127.0.0.1:5000"));
        await using var app = builder.Build();

        var returned = app.InitializeSiteGrpcClients();

        returned.Should().BeSameAs(app);
        app.Services.GetRequiredService<GrpcClientFactoryAccessor>().IsInitialized.Should().BeFalse();
    }

    [Fact]
    public async Task InitializeSiteGrpcClients_WithFactoryAndRegistry_InitializesAccessor()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Substitute.For<ISiteProfileResolver>());
        builder.Services.AddGrpcClient<ConcreteFakeClient>(o => o.Address = new Uri("http://127.0.0.1:5000"));
        builder.Services.AddSiteGrpcClient<ConcreteFakeClient>("TCI", "fcd");
        builder.Services.AddSiteGrpcClientFactory();
        await using var app = builder.Build();

        var returned = app.InitializeSiteGrpcClients();

        returned.Should().BeSameAs(app);
        var accessor = app.Services.GetRequiredService<GrpcClientFactoryAccessor>();
        accessor.IsInitialized.Should().BeTrue();
        accessor.CreateClient(typeof(ConcreteFakeClient), "fcd").Should().BeOfType<ConcreteFakeClient>();
    }
}
