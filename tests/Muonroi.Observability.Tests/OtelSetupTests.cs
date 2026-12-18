namespace Muonroi.Observability.Tests;

using System.Diagnostics;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Observability;
using global::OpenTelemetry.Metrics;
using global::OpenTelemetry.Trace;

public sealed class DiscoveredTestTelemetryDescriptor : ITelemetryDescriptor
{
    public const string SourceName = "Muonroi.Observability.Tests.DiscoveredSource";
    public const string MeterName = "Muonroi.Observability.Tests.DiscoveredMeter";

    public IEnumerable<string> ActivitySourceNames => [SourceName];

    public IEnumerable<string> MeterNames => [MeterName];
}

public class OtelSetupTests
{
    private static ServiceCollection CreateBaseServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new LicenseState { IsValid = true, Tier = LicenseTier.Enterprise });
        services.AddSingleton(new Mock<ILicenseGuard>().Object);
        return services;
    }

    [Fact]
    public void AddObservability_DefaultConfig_DiscoversDescriptor_AndHandlesMissingAccessor()
    {
        ServiceCollection services = CreateBaseServices();
        IConfiguration config = new ConfigurationBuilder().Build();

        services.AddObservability(config);

        using ServiceProvider provider = services.BuildServiceProvider();
        TracerProvider tracerProvider = provider.GetRequiredService<TracerProvider>();
        MeterProvider meterProvider = provider.GetRequiredService<MeterProvider>();

        tracerProvider.Should().NotBeNull();
        meterProvider.Should().NotBeNull();

        using var source = new ActivitySource(DiscoveredTestTelemetryDescriptor.SourceName);
        using Activity? activity = source.StartActivity("discovered-op");

        activity.Should().NotBeNull();
        activity!.GetTagItem("tenant.id").Should().BeNull();
    }

    [Fact]
    public void AddObservability_WithCustomServiceNameAndOtlpEndpoint_ConfiguresExporters()
    {
        ServiceCollection services = CreateBaseServices();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:ServiceName"] = "custom-observability-svc",
                ["OpenTelemetry:OtlpEndpoint"] = "http://127.0.0.1:4317"
            })
            .Build();

        services.AddObservability(config);

        using ServiceProvider provider = services.BuildServiceProvider();
        TracerProvider tracerProvider = provider.GetRequiredService<TracerProvider>();
        MeterProvider meterProvider = provider.GetRequiredService<MeterProvider>();

        tracerProvider.Should().NotBeNull();
        meterProvider.Should().NotBeNull();
    }

    [Fact]
    public void AddObservability_TenantActivityEnricher_TagsTenantId_WhenContextHasTenant()
    {
        var contextMock = new Mock<ISystemExecutionContext>();
        contextMock.SetupGet(c => c.TenantId).Returns("tenant-42");

        var accessorMock = new Mock<ISystemExecutionContextAccessor>();
        accessorMock.Setup(a => a.Get()).Returns(contextMock.Object);

        ServiceCollection services = CreateBaseServices();
        services.AddSingleton(accessorMock.Object);

        IConfiguration config = new ConfigurationBuilder().Build();
        services.AddObservability(config);

        using ServiceProvider provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<TracerProvider>();

        using var source = new ActivitySource(DiscoveredTestTelemetryDescriptor.SourceName);
        using Activity? activity = source.StartActivity("tenant-tagged-op");

        activity.Should().NotBeNull();
        activity!.GetTagItem("tenant.id").Should().Be("tenant-42");
    }

    [Fact]
    public void AddObservability_TenantActivityEnricher_SkipsTag_WhenContextOrTenantIsNullOrWhitespace()
    {
        ISystemExecutionContext? currentContext = null;
        var accessorMock = new Mock<ISystemExecutionContextAccessor>();
        accessorMock.Setup(a => a.Get()).Returns(() => currentContext!);

        ServiceCollection services = CreateBaseServices();
        services.AddSingleton(accessorMock.Object);

        IConfiguration config = new ConfigurationBuilder().Build();
        services.AddObservability(config);

        using ServiceProvider provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<TracerProvider>();

        using var source = new ActivitySource(DiscoveredTestTelemetryDescriptor.SourceName);

        // Branch 1: accessor.Get() returns null
        using (Activity? activityWithNullContext = source.StartActivity("null-context-op"))
        {
            activityWithNullContext.Should().NotBeNull();
            activityWithNullContext!.GetTagItem("tenant.id").Should().BeNull();
        }

        // Branch 2: accessor.Get() returns context with whitespace TenantId
        var emptyTenantContext = new Mock<ISystemExecutionContext>();
        emptyTenantContext.SetupGet(c => c.TenantId).Returns("   ");
        currentContext = emptyTenantContext.Object;

        using (Activity? activityWithEmptyTenant = source.StartActivity("empty-tenant-op"))
        {
            activityWithEmptyTenant.Should().NotBeNull();
            activityWithEmptyTenant!.GetTagItem("tenant.id").Should().BeNull();
        }
    }
}
