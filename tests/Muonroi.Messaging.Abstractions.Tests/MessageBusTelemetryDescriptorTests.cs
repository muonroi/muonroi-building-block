using Muonroi.Core.Abstractions.Interfaces;

namespace Muonroi.Messaging.Abstractions.Tests;

public class MessageBusTelemetryDescriptorTests
{
    [Fact]
    public void ActivitySourceNames_Should_Contain_MessageBus_ActivitySourceName()
    {
        MessageBusTelemetryDescriptor descriptor = new();

        descriptor.Should().BeAssignableTo<ITelemetryDescriptor>();
        descriptor.ActivitySourceNames.Should().ContainSingle().Which.Should().Be(MessageBusRuntimeTelemetry.ActivitySourceName);
    }

    [Fact]
    public void MeterNames_Should_Contain_MessageBus_MeterName()
    {
        MessageBusTelemetryDescriptor descriptor = new();

        descriptor.MeterNames.Should().ContainSingle().Which.Should().Be(MessageBusRuntimeTelemetry.MeterName);
    }
}
