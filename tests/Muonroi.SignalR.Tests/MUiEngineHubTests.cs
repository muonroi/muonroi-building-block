using ServicesHub = Muonroi.SignalR.Services.MUiEngineHub;
using SignalRHub = Muonroi.SignalR.SignalR.MUiEngineHub;

namespace Muonroi.SignalR.Tests;

public class MUiEngineHubTests
{
    [Fact]
    public void MSchemaWatcherGroup_Should_Have_Expected_Name()
    {
        SignalRHub.MSchemaWatcherGroup.Should().Be("mui-engine-schema-watchers");
    }

    [Fact]
    public async Task SubscribeToSchemaChanges_Should_AddConnectionToSchemaWatcherGroup()
    {
        IGroupManager groups = Substitute.For<IGroupManager>();
        HubCallerContext context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("conn-signalr-1");

        using SignalRHub hub = new()
        {
            Groups = groups,
            Context = context
        };

        await hub.SubscribeToSchemaChanges();

        await groups.Received(1).AddToGroupAsync("conn-signalr-1", SignalRHub.MSchemaWatcherGroup, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnsubscribeFromSchemaChanges_Should_RemoveConnectionFromSchemaWatcherGroup()
    {
        IGroupManager groups = Substitute.For<IGroupManager>();
        HubCallerContext context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("conn-signalr-2");

        using SignalRHub hub = new()
        {
            Groups = groups,
            Context = context
        };

        await hub.UnsubscribeFromSchemaChanges();

        await groups.Received(1).RemoveFromGroupAsync("conn-signalr-2", SignalRHub.MSchemaWatcherGroup, Arg.Any<CancellationToken>());
    }
}

public class ServicesMUiEngineHubTests
{
    [Fact]
    public void MSchemaWatcherGroup_Should_Have_Expected_Name()
    {
        ServicesHub.MSchemaWatcherGroup.Should().Be("mui-engine-schema-watchers");
    }

    [Fact]
    public async Task SubscribeToSchemaChanges_Should_AddConnectionToSchemaWatcherGroup()
    {
        IGroupManager groups = Substitute.For<IGroupManager>();
        HubCallerContext context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("conn-services-1");

        using ServicesHub hub = new()
        {
            Groups = groups,
            Context = context
        };

        await hub.SubscribeToSchemaChanges();

        await groups.Received(1).AddToGroupAsync("conn-services-1", ServicesHub.MSchemaWatcherGroup, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnsubscribeFromSchemaChanges_Should_RemoveConnectionFromSchemaWatcherGroup()
    {
        IGroupManager groups = Substitute.For<IGroupManager>();
        HubCallerContext context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("conn-services-2");

        using ServicesHub hub = new()
        {
            Groups = groups,
            Context = context
        };

        await hub.UnsubscribeFromSchemaChanges();

        await groups.Received(1).RemoveFromGroupAsync("conn-services-2", ServicesHub.MSchemaWatcherGroup, Arg.Any<CancellationToken>());
    }
}

public class SignalRServiceCollectionExtensionsTests
{
    [Fact]
    public void AddSignalRWithTenant_Without_MultiTenant_Should_Not_Register_TenantHubFilter()
    {
        ServiceCollection services = new();
        Dictionary<string, string?> configDict = new()
        {
            ["MultiTenantConfigs:Enabled"] = "false"
        };
        IConfiguration config =
            new ConfigurationBuilder()
                .AddInMemoryCollection(configDict)
                .Build();

        IServiceCollection returned = services.AddSignalRWithTenant(config);

        returned.Should().BeSameAs(services);
        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IHubFilter));
        descriptor.Should().BeNull();
    }

    [Fact]
    public void AddSignalRWithTenant_With_MultiTenantEnabled_Should_Register_Scoped_TenantHubFilter()
    {
        ServiceCollection services = new();
        Dictionary<string, string?> configDict = new()
        {
            ["MultiTenantConfigs:Enabled"] = "true"
        };
        IConfiguration config =
            new ConfigurationBuilder()
                .AddInMemoryCollection(configDict)
                .Build();

        IServiceCollection returned = services.AddSignalRWithTenant(config);

        returned.Should().BeSameAs(services);
        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IHubFilter));
        descriptor.Should().NotBeNull();
        descriptor!.Lifetime.Should().Be(ServiceLifetime.Scoped);
        descriptor.ImplementationType.Should().Be(typeof(TenantHubFilter));
    }

    [Fact]
    public void AddSignalRWithTenant_With_DefaultConfig_Should_Register_Scoped_TenantHubFilter()
    {
        ServiceCollection services = new();
        IConfiguration config = new ConfigurationBuilder().Build();

        services.AddSignalRWithTenant(config);

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IHubFilter));
        descriptor.Should().NotBeNull();
        descriptor!.Lifetime.Should().Be(ServiceLifetime.Scoped);
        descriptor.ImplementationType.Should().Be(typeof(TenantHubFilter));
    }
}
