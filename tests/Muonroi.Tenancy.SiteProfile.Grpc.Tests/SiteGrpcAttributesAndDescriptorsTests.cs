using System.Reflection;

namespace Muonroi.Tenancy.SiteProfile.Grpc.Tests;

public sealed class SiteGrpcAttributesAndDescriptorsTests
{
    private sealed class DummySharedClient { }
    private sealed class DummyExtendClientA { }
    private sealed class DummyExtendClientB { }
    private sealed class DummyGrpcService { }

    [GenerateSiteGrpcFacade(
        SharedClient = typeof(DummySharedClient),
        ExtendClients = [typeof(DummyExtendClientA), typeof(DummyExtendClientB)])]
    private interface IDummyFacade { }

    [SiteGrpcService("TCI", Reason = "Site-specific proto contract")]
    private sealed class DecoratedSiteGrpcService { }

    [Fact]
    public void GenerateSiteGrpcFacadeAttribute_DefaultsAndPropertyAssignment()
    {
        var attr = new GenerateSiteGrpcFacadeAttribute();
        attr.ExtendClients.Should().BeEmpty();

        attr.SharedClient = typeof(DummySharedClient);
        attr.ExtendClients = [typeof(DummyExtendClientA)];

        attr.SharedClient.Should().Be(typeof(DummySharedClient));
        attr.ExtendClients.Should().Equal(typeof(DummyExtendClientA));
    }

    [Fact]
    public void GenerateSiteGrpcFacadeAttribute_AppliedToInterface_RetainsMetadata()
    {
        var attr = typeof(IDummyFacade).GetCustomAttribute<GenerateSiteGrpcFacadeAttribute>();

        attr.Should().NotBeNull();
        attr!.SharedClient.Should().Be(typeof(DummySharedClient));
        attr.ExtendClients.Should().Equal(typeof(DummyExtendClientA), typeof(DummyExtendClientB));
    }

    [Fact]
    public void SiteGrpcServiceAttribute_ValidSiteId_SetsProperties()
    {
        var attr = new SiteGrpcServiceAttribute("TCI");
        attr.SiteId.Should().Be("TCI");
        attr.Reason.Should().BeNull();

        attr.Reason = "Custom proto";
        attr.Reason.Should().Be("Custom proto");
    }

    [Fact]
    public void SiteGrpcServiceAttribute_NullSiteId_ThrowsMArgumentException()
    {
        var act = () => new SiteGrpcServiceAttribute(null!);

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void SiteGrpcServiceAttribute_AppliedToClass_RetainsMetadata()
    {
        var attr = typeof(DecoratedSiteGrpcService).GetCustomAttribute<SiteGrpcServiceAttribute>();

        attr.Should().NotBeNull();
        attr!.SiteId.Should().Be("TCI");
        attr.Reason.Should().Be("Site-specific proto contract");
    }

    [Fact]
    public void SiteGrpcServiceDescriptor_DefaultAndExplicitReason_WorksCorrectly()
    {
        var defaultReason = new SiteGrpcServiceDescriptor("TCI", typeof(DummyGrpcService));
        defaultReason.SiteId.Should().Be("TCI");
        defaultReason.ServiceType.Should().Be(typeof(DummyGrpcService));
        defaultReason.Reason.Should().BeNull();

        var withReason = new SiteGrpcServiceDescriptor("TCI", typeof(DummyGrpcService), "Different proto");
        withReason.SiteId.Should().Be("TCI");
        withReason.ServiceType.Should().Be(typeof(DummyGrpcService));
        withReason.Reason.Should().Be("Different proto");

        var same = new SiteGrpcServiceDescriptor("TCI", typeof(DummyGrpcService), "Different proto");
        withReason.Should().Be(same);
        withReason.Should().NotBe(defaultReason);
    }
}
