using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Muonroi.Messaging.Abstractions.Tests;

public class MessageBusRuntimeTelemetryTests
{
    [Theory]
    [InlineData("rabbitmq://localhost/queue", "rabbitmq")]
    [InlineData("RABBITMQ://localhost/queue", "rabbitmq")]
    [InlineData("kafka://broker/topic", "kafka")]
    [InlineData("KAFKA://broker/topic", "kafka")]
    [InlineData("https://example.test", "https")]
    public void ResolveTransport_Returns_Expected_Value(string uri, string expected)
    {
        string transport = MessageBusRuntimeTelemetry.ResolveTransport(new Uri(uri));

        transport.Should().Be(expected);
    }

    [Fact]
    public void ResolveTransport_Null_Returns_Unknown()
    {
        string transport = MessageBusRuntimeTelemetry.ResolveTransport(null);

        transport.Should().Be("unknown");
    }

    [Fact]
    public void Constants_Use_Stable_Names()
    {
        MessageBusRuntimeTelemetry.ActivitySourceName.Should().Be("Muonroi.BuildingBlock.MessageBus");
        MessageBusRuntimeTelemetry.MeterName.Should().Be("Muonroi.BuildingBlock.MessageBus");
        MessageBusRuntimeTelemetry.ActivitySource.Name.Should().Be(MessageBusRuntimeTelemetry.ActivitySourceName);
    }

    [Fact]
    public void TrackOperation_OkStatus_RecordsMessageAndDurationWithoutError()
    {
        string uniqueDestination = $"dest-ok-{Guid.NewGuid():N}";
        ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)> longMeasurements = [];
        ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)> doubleMeasurements = [];

        using MeterListener listener = CreateListener(longMeasurements, doubleMeasurements);

        MessageBusRuntimeTelemetry.TrackOperation(
            operation: "publish",
            messageType: "OrderCreated",
            destination: uniqueDestination,
            transport: "rabbitmq",
            status: "ok",
            tenantId: "tenant-1",
            elapsed: TimeSpan.FromMilliseconds(42.5));

        List<(string Instrument, long Value, Dictionary<string, object?> Tags)> matchedLongs =
            longMeasurements.Where(m => Equals(m.Tags.GetValueOrDefault("messaging.destination"), uniqueDestination)).ToList();
        List<(string Instrument, double Value, Dictionary<string, object?> Tags)> matchedDoubles =
            doubleMeasurements.Where(m => Equals(m.Tags.GetValueOrDefault("messaging.destination"), uniqueDestination)).ToList();

        matchedLongs.Should().ContainSingle(m => m.Instrument == "messagebus_messages_total" && m.Value == 1);
        matchedLongs.Should().NotContain(m => m.Instrument == "messagebus_errors_total");
        matchedDoubles.Should().ContainSingle(m => m.Instrument == "messagebus_operation_duration_ms" && Math.Abs(m.Value - 42.5) < 0.001);

        Dictionary<string, object?> tags = matchedLongs[0].Tags;
        tags["messaging.operation"].Should().Be("publish");
        tags["messaging.message_type"].Should().Be("OrderCreated");
        tags["messaging.destination"].Should().Be(uniqueDestination);
        tags["messaging.system"].Should().Be("rabbitmq");
        tags["messaging.status"].Should().Be("ok");
        tags["tenant.id"].Should().Be("tenant-1");
    }

    [Fact]
    public void TrackOperation_UppercaseOkStatus_DoesNotRecordError()
    {
        string uniqueDestination = $"dest-upper-ok-{Guid.NewGuid():N}";
        ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)> longMeasurements = [];
        ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)> doubleMeasurements = [];

        using MeterListener listener = CreateListener(longMeasurements, doubleMeasurements);

        MessageBusRuntimeTelemetry.TrackOperation(
            operation: "consume",
            messageType: "OrderCreated",
            destination: uniqueDestination,
            transport: "kafka",
            status: "OK",
            tenantId: "tenant-2",
            elapsed: TimeSpan.FromMilliseconds(10));

        List<(string Instrument, long Value, Dictionary<string, object?> Tags)> matchedLongs =
            longMeasurements.Where(m => Equals(m.Tags.GetValueOrDefault("messaging.destination"), uniqueDestination)).ToList();

        matchedLongs.Should().ContainSingle(m => m.Instrument == "messagebus_messages_total" && m.Value == 1);
        matchedLongs.Should().NotContain(m => m.Instrument == "messagebus_errors_total");
    }

    [Fact]
    public void TrackOperation_NonOkStatusAndNullTenant_RecordsErrorAndEmptyTenantTag()
    {
        string uniqueDestination = $"dest-err-{Guid.NewGuid():N}";
        ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)> longMeasurements = [];
        ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)> doubleMeasurements = [];

        using MeterListener listener = CreateListener(longMeasurements, doubleMeasurements);

        MessageBusRuntimeTelemetry.TrackOperation(
            operation: "consume",
            messageType: "OrderFailed",
            destination: uniqueDestination,
            transport: "rabbitmq",
            status: "error",
            tenantId: null,
            elapsed: TimeSpan.FromMilliseconds(125));

        List<(string Instrument, long Value, Dictionary<string, object?> Tags)> matchedLongs =
            longMeasurements.Where(m => Equals(m.Tags.GetValueOrDefault("messaging.destination"), uniqueDestination)).ToList();
        List<(string Instrument, double Value, Dictionary<string, object?> Tags)> matchedDoubles =
            doubleMeasurements.Where(m => Equals(m.Tags.GetValueOrDefault("messaging.destination"), uniqueDestination)).ToList();

        matchedLongs.Should().ContainSingle(m => m.Instrument == "messagebus_messages_total" && m.Value == 1);
        matchedLongs.Should().ContainSingle(m => m.Instrument == "messagebus_errors_total" && m.Value == 1);
        matchedDoubles.Should().ContainSingle(m => m.Instrument == "messagebus_operation_duration_ms" && Math.Abs(m.Value - 125) < 0.001);

        Dictionary<string, object?> errorTags = matchedLongs.Single(m => m.Instrument == "messagebus_errors_total").Tags;
        errorTags["messaging.status"].Should().Be("error");
        errorTags["tenant.id"].Should().Be(string.Empty);
    }

    private static MeterListener CreateListener(
        ConcurrentBag<(string Instrument, long Value, Dictionary<string, object?> Tags)> longMeasurements,
        ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)> doubleMeasurements)
    {
        MeterListener listener = new()
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == MessageBusRuntimeTelemetry.MeterName)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            Dictionary<string, object?> tagMap = [];
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                tagMap[tag.Key] = tag.Value;
            }

            longMeasurements.Add((instrument.Name, measurement, tagMap));
        });

        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
        {
            Dictionary<string, object?> tagMap = [];
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                tagMap[tag.Key] = tag.Value;
            }

            doubleMeasurements.Add((instrument.Name, measurement, tagMap));
        });

        listener.Start();
        return listener;
    }
}
