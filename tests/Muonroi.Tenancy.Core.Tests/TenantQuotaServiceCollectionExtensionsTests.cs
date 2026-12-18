using Microsoft.Extensions.DependencyInjection;

namespace Muonroi.Tenancy.Core.Tests;

public class TenantQuotaServiceCollectionExtensionsTests
{
    [Fact]
    public void AddTenantQuotaManagement_Registers_Store_And_Tracker()
    {
        ServiceCollection services = new();

        IServiceCollection returned = Shared.TenantQuotaServiceCollectionExtensions.AddTenantQuotaManagement(services);

        returned.Should().BeSameAs(services);

        ServiceDescriptor? storeDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(ITenantQuotaStore));
        storeDescriptor.Should().NotBeNull();
        storeDescriptor!.ImplementationType.Should().Be(typeof(Shared.InMemoryTenantQuotaStore));
        storeDescriptor.Lifetime.Should().Be(ServiceLifetime.Singleton);

        ServiceDescriptor? trackerDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(ITenantQuotaTracker));
        trackerDescriptor.Should().NotBeNull();
        trackerDescriptor!.ImplementationType.Should().Be(typeof(TenantQuotaTracker));
        trackerDescriptor.Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddTenantQuotaManagement_Uses_TryAdd_And_Does_Not_Duplicate_Registrations()
    {
        ServiceCollection services = new();
        ITenantQuotaStore customStore = Substitute.For<ITenantQuotaStore>();
        services.AddSingleton(customStore);

        Shared.TenantQuotaServiceCollectionExtensions.AddTenantQuotaManagement(services);
        Shared.TenantQuotaServiceCollectionExtensions.AddTenantQuotaManagement(services);

        services.Count(d => d.ServiceType == typeof(ITenantQuotaStore)).Should().Be(1);
        services.Count(d => d.ServiceType == typeof(ITenantQuotaTracker)).Should().Be(1);
        services.Single(d => d.ServiceType == typeof(ITenantQuotaStore)).ImplementationInstance.Should().BeSameAs(customStore);
    }
}
