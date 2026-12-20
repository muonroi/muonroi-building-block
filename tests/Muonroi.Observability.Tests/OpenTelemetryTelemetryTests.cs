namespace Muonroi.Observability.Tests;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Muonroi.Observability.OpenTelemetry;
using Muonroi.Observability.OpenTelemetry.Compat;
using RootOpenTelemetryConfigs = Muonroi.Observability.OpenTelemetryConfigs;
using NestedOpenTelemetryConfigs = Muonroi.Observability.OpenTelemetry.OpenTelemetryConfigs;

public class OpenTelemetryTelemetryTests
{
    [Fact]
    public void RootOpenTelemetryConfigs_Properties_ShouldRoundTrip()
    {
        RootOpenTelemetryConfigs.SectionName.Should().Be("OpenTelemetry");

        var configs = new RootOpenTelemetryConfigs
        {
            ServiceName = "billing-api",
            OtlpEndpoint = "http://127.0.0.1:4317"
        };

        configs.ServiceName.Should().Be("billing-api");
        configs.OtlpEndpoint.Should().Be("http://127.0.0.1:4317");
    }

    [Fact]
    public void NestedOpenTelemetryConfigs_Properties_ShouldRoundTrip()
    {
        NestedOpenTelemetryConfigs.SectionName.Should().Be("OpenTelemetry");

        var configs = new NestedOpenTelemetryConfigs
        {
            ServiceName = "orders-api",
            OtlpEndpoint = "http://127.0.0.1:4318"
        };

        configs.ServiceName.Should().Be("orders-api");
        configs.OtlpEndpoint.Should().Be("http://127.0.0.1:4318");
    }

    [Fact]
    public void DistributedCacheRuntimeTelemetry_TrackOperation_ShouldRecordCounterAndHistogram()
    {
        DistributedCacheRuntimeTelemetry.ActivitySourceName.Should().Be("Muonroi.BuildingBlock.DistributedCache");
        DistributedCacheRuntimeTelemetry.MeterName.Should().Be("Muonroi.BuildingBlock.DistributedCache");
        DistributedCacheRuntimeTelemetry.ActivitySource.Name.Should().Be(DistributedCacheRuntimeTelemetry.ActivitySourceName);

        var longMeasurements = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        var doubleMeasurements = new ConcurrentBag<(string Name, double Value, Dictionary<string, object?> Tags)>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == DistributedCacheRuntimeTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            longMeasurements.Add((instrument.Name, measurement, ToDictionary(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            doubleMeasurements.Add((instrument.Name, measurement, ToDictionary(tags))));
        listener.Start();

        DistributedCacheRuntimeTelemetry.TrackOperation("get", "l2", "ok", "tenant-1", hit: true, TimeSpan.FromMilliseconds(12.5));
        DistributedCacheRuntimeTelemetry.TrackOperation("set", "l1", "error", tenantId: null, hit: false, TimeSpan.FromMilliseconds(3.25));

        longMeasurements.Should().Contain(m =>
            m.Name == "distributed_cache_operations_total" &&
            m.Value == 1 &&
            Equals(m.Tags["cache.operation"], "get") &&
            Equals(m.Tags["cache.layer"], "l2") &&
            Equals(m.Tags["cache.status"], "ok") &&
            Equals(m.Tags["tenant.id"], "tenant-1") &&
            Equals(m.Tags["cache.hit"], "True"));

        longMeasurements.Should().Contain(m =>
            m.Name == "distributed_cache_operations_total" &&
            m.Value == 1 &&
            Equals(m.Tags["cache.operation"], "set") &&
            Equals(m.Tags["tenant.id"], string.Empty) &&
            Equals(m.Tags["cache.hit"], "False"));

        doubleMeasurements.Should().Contain(m =>
            m.Name == "distributed_cache_operation_duration_ms" &&
            Math.Abs(m.Value - 12.5) < 0.001 &&
            Equals(m.Tags["tenant.id"], "tenant-1"));

        doubleMeasurements.Should().Contain(m =>
            m.Name == "distributed_cache_operation_duration_ms" &&
            Math.Abs(m.Value - 3.25) < 0.001 &&
            Equals(m.Tags["tenant.id"], string.Empty));
    }

    [Fact]
    public void GrpcRuntimeTelemetry_TrackRequest_ShouldRecordMetricsAndErrorOnlyOnNonOk()
    {
        GrpcRuntimeTelemetry.ActivitySourceName.Should().Be("Muonroi.BuildingBlock.Grpc");
        GrpcRuntimeTelemetry.MeterName.Should().Be("Muonroi.BuildingBlock.Grpc");
        GrpcRuntimeTelemetry.ActivitySource.Name.Should().Be(GrpcRuntimeTelemetry.ActivitySourceName);

        var longMeasurements = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        var doubleMeasurements = new ConcurrentBag<(string Name, double Value, Dictionary<string, object?> Tags)>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == GrpcRuntimeTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            longMeasurements.Add((instrument.Name, measurement, ToDictionary(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            doubleMeasurements.Add((instrument.Name, measurement, ToDictionary(tags))));
        listener.Start();

        GrpcRuntimeTelemetry.TrackRequest("/orders.Get", "unary", "OK", "tenant-grpc", TimeSpan.FromMilliseconds(25));
        GrpcRuntimeTelemetry.TrackRequest("/orders.Create", "unary", "Internal", tenantId: null, TimeSpan.FromMilliseconds(40));

        longMeasurements.Should().Contain(m =>
            m.Name == "grpc_requests_total" &&
            Equals(m.Tags["grpc.method"], "/orders.Get") &&
            Equals(m.Tags["grpc.call_type"], "unary") &&
            Equals(m.Tags["grpc.status_code"], "OK") &&
            Equals(m.Tags["tenant.id"], "tenant-grpc"));

        longMeasurements.Should().NotContain(m =>
            m.Name == "grpc_errors_total" &&
            Equals(m.Tags["grpc.method"], "/orders.Get"));

        longMeasurements.Should().Contain(m =>
            m.Name == "grpc_requests_total" &&
            Equals(m.Tags["grpc.method"], "/orders.Create") &&
            Equals(m.Tags["tenant.id"], string.Empty));

        longMeasurements.Should().Contain(m =>
            m.Name == "grpc_errors_total" &&
            m.Value == 1 &&
            Equals(m.Tags["grpc.method"], "/orders.Create") &&
            Equals(m.Tags["grpc.status_code"], "Internal") &&
            Equals(m.Tags["tenant.id"], string.Empty));

        doubleMeasurements.Should().Contain(m =>
            m.Name == "grpc_request_duration_ms" &&
            Math.Abs(m.Value - 25) < 0.001 &&
            Equals(m.Tags["grpc.method"], "/orders.Get"));
    }

    [Fact]
    public void MessageBusRuntimeTelemetry_TrackOperation_ShouldRecordCounterAndHistogram()
    {
        MessageBusRuntimeTelemetry.ActivitySourceName.Should().Be("Muonroi.BuildingBlock.MessageBus");
        MessageBusRuntimeTelemetry.MeterName.Should().Be("Muonroi.BuildingBlock.MessageBus");
        MessageBusRuntimeTelemetry.ActivitySource.Name.Should().Be(MessageBusRuntimeTelemetry.ActivitySourceName);

        var longMeasurements = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        var doubleMeasurements = new ConcurrentBag<(string Name, double Value, Dictionary<string, object?> Tags)>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == MessageBusRuntimeTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            longMeasurements.Add((instrument.Name, measurement, ToDictionary(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            doubleMeasurements.Add((instrument.Name, measurement, ToDictionary(tags))));
        listener.Start();

        MessageBusRuntimeTelemetry.TrackOperation("publish", "OrderCreated", "orders.events", "rabbitmq", "ok", "tenant-mb", TimeSpan.FromMilliseconds(8.5));
        MessageBusRuntimeTelemetry.TrackOperation("consume", "OrderFailed", "orders.dlq", "kafka", "error", tenantId: null, TimeSpan.FromMilliseconds(15.0));

        longMeasurements.Should().Contain(m =>
            m.Name == "message_bus_operations_total" &&
            m.Value == 1 &&
            Equals(m.Tags["messaging.operation"], "publish") &&
            Equals(m.Tags["messaging.message_type"], "OrderCreated") &&
            Equals(m.Tags["messaging.destination"], "orders.events") &&
            Equals(m.Tags["messaging.transport"], "rabbitmq") &&
            Equals(m.Tags["messaging.status"], "ok") &&
            Equals(m.Tags["tenant.id"], "tenant-mb"));

        longMeasurements.Should().Contain(m =>
            m.Name == "message_bus_operations_total" &&
            Equals(m.Tags["messaging.operation"], "consume") &&
            Equals(m.Tags["tenant.id"], string.Empty));

        doubleMeasurements.Should().Contain(m =>
            m.Name == "message_bus_operation_duration_ms" &&
            Math.Abs(m.Value - 8.5) < 0.001 &&
            Equals(m.Tags["tenant.id"], "tenant-mb"));
    }

    [Fact]
    public void MuonroiTraceProcessor_OnEnd_And_TagException_ShouldHandleAllCases()
    {
        using var processor = new MuonroiTraceProcessor();
        using var activity = new Activity("test-op");

        processor.OnEnd(activity);

        // Null activity should be safely ignored
        Action tagNull = () => MuonroiTraceProcessor.TagException(null, new InvalidOperationException("boom"));
        tagNull.Should().NotThrow();

        // Non-MException should not set Muonroi exception tags
        MuonroiTraceProcessor.TagException(activity, new InvalidOperationException("plain"));
        activity.GetTagItem("exception.category").Should().BeNull();
        activity.GetTagItem("exception.error_code").Should().BeNull();

        // MException should set category and error_code tags
        var mEx = new MArgumentException("orderId", "Order id is required");
        MuonroiTraceProcessor.TagException(activity, mEx);
        activity.GetTagItem("exception.category").Should().Be(MExceptionCategory.Validation.ToString());
        activity.GetTagItem("exception.error_code").Should().Be("ARGUMENT_ERROR");
    }

    private static Dictionary<string, object?> ToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            dict[tag.Key] = tag.Value;
        }

        return dict;
    }
}
