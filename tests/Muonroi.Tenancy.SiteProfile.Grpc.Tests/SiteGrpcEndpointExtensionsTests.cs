using Microsoft.AspNetCore.Builder;

namespace Muonroi.Tenancy.SiteProfile.Grpc.Tests;

[SiteGrpcService("TCI", Reason = "Test site service")]
internal sealed class TestMappedSiteGrpcService
{
}

[SiteGrpcService("ABSTRACT_SITE")]
internal abstract class TestAbstractSiteGrpcService
{
}

public sealed class SiteGrpcEndpointExtensionsTests
{
    private sealed record FakeGeneratedDescriptor(string SiteId, Type ServiceType);

    private static WebApplication CreateGrpcApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddGrpc();
        return builder.Build();
    }

    [Fact]
    public async Task MapSiteGrpcServices_ByAssemblies_DiscoversConcreteAttributedServicesOnly()
    {
        await using var app = CreateGrpcApp();

        var mapped = app.MapSiteGrpcServices(typeof(TestMappedSiteGrpcService).Assembly);

        mapped.Should().Contain(x => x.SiteId == "TCI" && x.ServiceType == typeof(TestMappedSiteGrpcService));
        mapped.Should().NotContain(x => x.ServiceType == typeof(TestAbstractSiteGrpcService));
    }

    [Fact]
    public async Task MapSiteGrpcServices_ByAssemblies_EmptyAssemblies_ReturnsEmpty()
    {
        await using var app = CreateGrpcApp();

        var mapped = app.MapSiteGrpcServices();

        mapped.Should().BeEmpty();
    }

    [Fact]
    public async Task MapSiteGrpcServices_ByAssemblies_AssemblyWithNoAttributedTypes_ReturnsEmpty()
    {
        await using var app = CreateGrpcApp();

        var mapped = app.MapSiteGrpcServices(typeof(SiteGrpcOptions).Assembly);

        mapped.Should().BeEmpty();
    }

    [Fact]
    public async Task MapSiteGrpcServices_ByDescriptorDelegate_MapsProvidedDescriptors()
    {
        await using var app = CreateGrpcApp();

        IReadOnlyList<SiteGrpcServiceDescriptor> Provider() =>
        [
            new SiteGrpcServiceDescriptor("TCI", typeof(TestMappedSiteGrpcService), "Custom proto")
        ];

        var mapped = app.MapSiteGrpcServices(Provider);

        mapped.Should().ContainSingle()
            .Which.Should().Be(("TCI", typeof(TestMappedSiteGrpcService)));
    }

    [Fact]
    public async Task MapSiteGrpcServices_ByDescriptorDelegate_EmptyList_ReturnsEmpty()
    {
        await using var app = CreateGrpcApp();

        var mapped = app.MapSiteGrpcServices(() => Array.Empty<SiteGrpcServiceDescriptor>());

        mapped.Should().BeEmpty();
    }

    [Fact]
    public async Task MapSiteGrpcServices_ByDescriptorDelegate_NullProvider_ThrowsMArgumentException()
    {
        await using var app = CreateGrpcApp();
        Func<IReadOnlyList<SiteGrpcServiceDescriptor>>? provider = null;

        var act = () => app.MapSiteGrpcServices(provider!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task MapSiteGrpcServices_GenericDuckTypedDescriptor_MapsProvidedDescriptors()
    {
        await using var app = CreateGrpcApp();

        IReadOnlyList<FakeGeneratedDescriptor> Provider() =>
        [
            new FakeGeneratedDescriptor("BRAVO", typeof(TestMappedSiteGrpcService))
        ];

        var mapped = app.MapSiteGrpcServices(Provider);

        mapped.Should().ContainSingle()
            .Which.Should().Be(("BRAVO", typeof(TestMappedSiteGrpcService)));
    }

    [Fact]
    public async Task MapSiteGrpcServices_GenericDuckTypedDescriptor_EmptyList_ReturnsEmpty()
    {
        await using var app = CreateGrpcApp();

        var mapped = app.MapSiteGrpcServices(() => Array.Empty<FakeGeneratedDescriptor>());

        mapped.Should().BeEmpty();
    }

    [Fact]
    public async Task MapSiteGrpcServices_GenericDuckTypedDescriptor_NullProvider_ThrowsMArgumentException()
    {
        await using var app = CreateGrpcApp();
        Func<IReadOnlyList<FakeGeneratedDescriptor>>? provider = null;

        var act = () => app.MapSiteGrpcServices(provider!);

        act.Should().Throw<MArgumentException>();
    }
}
