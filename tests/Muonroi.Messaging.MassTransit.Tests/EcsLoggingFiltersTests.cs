using System.Diagnostics;
using System.Diagnostics.Metrics;
using Muonroi.Governance.License;
using MessageBusRuntimeTelemetry = Muonroi.Messaging.MassTransit.Messaging.MessageBusRuntimeTelemetry;

namespace Muonroi.Messaging.MassTransit.Tests;

public class EcsLoggingFiltersTests
{
    public sealed record SampleMessage(string Text);

    private static LicenseState CreateLicensedState() => new()
    {
        IsValid = true,
        Tier = LicenseTier.Enterprise
    };

    private static ActivityListener CreateActivityListener(List<Activity> stoppedActivities)
    {
        ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == MessageBusRuntimeTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => stoppedActivities.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static Headers CreateHeaders(IReadOnlyDictionary<string, object?> values)
    {
        Headers headers = Substitute.For<Headers>();
        headers.TryGetHeader(Arg.Any<string>(), out Arg.Any<object?>())
            .Returns(callInfo =>
            {
                string key = (string)callInfo[0]!;
                if (values.TryGetValue(key, out object? value))
                {
                    callInfo[1] = value;
                    return true;
                }

                callInfo[1] = null;
                return false;
            });
        return headers;
    }

    private static SendHeaders CreateSendHeaders(
        IReadOnlyDictionary<string, object?>? initialValues,
        out Dictionary<string, object?> written)
    {
        Dictionary<string, object?> store = initialValues != null
            ? new Dictionary<string, object?>(initialValues, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        SendHeaders headers = Substitute.For<SendHeaders>();
        headers.TryGetHeader(Arg.Any<string>(), out Arg.Any<object?>())
            .Returns(callInfo =>
            {
                string key = (string)callInfo[0]!;
                if (store.TryGetValue(key, out object? value))
                {
                    callInfo[1] = value;
                    return true;
                }

                callInfo[1] = null;
                return false;
            });
        headers.When(x => x.Set(Arg.Any<string>(), Arg.Any<string>()))
            .Do(callInfo => store[(string)callInfo[0]!] = callInfo[1]);
        headers.When(x => x.Set(Arg.Any<string>(), Arg.Any<object>(), Arg.Any<bool>()))
            .Do(callInfo => store[(string)callInfo[0]!] = callInfo[1]);

        written = store;
        return headers;
    }

    #region MessageBusRuntimeTelemetry

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("rabbitmq://localhost/orders", "rabbitmq")]
    [InlineData("rabbit://localhost/orders", "rabbitmq")]
    [InlineData("kafka://localhost:9092/orders", "kafka")]
    [InlineData("loopback://localhost/orders", "loopback")]
    public void ResolveTransport_ReturnsExpectedTransport(string? uriString, string expected)
    {
        Uri? uri = uriString is null ? null : new Uri(uriString);

        string transport = MessageBusRuntimeTelemetry.ResolveTransport(uri);

        transport.Should().Be(expected);
    }

    [Fact]
    public void TrackOperation_RecordsMetricsForOkAndErrorStatuses()
    {
        long messageCount = 0;
        long errorCount = 0;
        double durationSum = 0;

        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == MessageBusRuntimeTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if (instrument.Name == "messagebus_messages_total")
            {
                Interlocked.Add(ref messageCount, measurement);
            }
            else if (instrument.Name == "messagebus_errors_total")
            {
                Interlocked.Add(ref errorCount, measurement);
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, measurement, _, _) =>
        {
            if (instrument.Name == "messagebus_operation_duration_ms")
            {
                durationSum += measurement;
            }
        });
        listener.Start();

        MessageBusRuntimeTelemetry.TrackOperation(
            "publish",
            nameof(SampleMessage),
            "rabbitmq://localhost/orders",
            "rabbitmq",
            "ok",
            "tenant-1",
            TimeSpan.FromMilliseconds(12.5));

        MessageBusRuntimeTelemetry.TrackOperation(
            "consume",
            nameof(SampleMessage),
            "kafka://localhost:9092/orders",
            "kafka",
            "error",
            null,
            TimeSpan.FromMilliseconds(5.0));

        messageCount.Should().BeGreaterOrEqualTo(2);
        errorCount.Should().BeGreaterOrEqualTo(1);
        durationSum.Should().BeGreaterOrEqualTo(17.5);
    }

    #endregion

    #region EcsConsumeLoggingFilter

    [Fact]
    public async Task ConsumeFilter_WithLicenseGuard_AndActiveActivity_TracksAndPushesLogProperties()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.Current.Returns(CreateLicensedState());

        IMLogContext logContext = Substitute.For<IMLogContext>();
        IMLogContextScope scope = Substitute.For<IMLogContextScope>();
        logContext.PushProperty(Arg.Any<string>(), Arg.Any<object?>()).Returns(scope);

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "runtime-tenant",
            userId: "u1",
            username: "alice",
            correlationId: "ctx-corr",
            accessToken: null,
            apiKey: null,
            isAuthenticated: true,
            permissions: [],
            sourceType: "test"));

        EcsConsumeLoggingFilter<SampleMessage> filter = new(guard, null, logContext, accessor);

        Headers consumeHeaders = CreateHeaders(new Dictionary<string, object?>
        {
            [CustomHeader.TenantId] = "  header-tenant  "
        });
        ConsumeContext<SampleMessage> context = Substitute.For<ConsumeContext<SampleMessage>>();
        context.DestinationAddress.Returns(new Uri("rabbitmq://localhost/orders"));
        context.Headers.Returns(consumeHeaders);
        context.MessageId.Returns(Guid.NewGuid());
        context.CorrelationId.Returns(Guid.NewGuid());
        context.ConversationId.Returns(Guid.NewGuid());

        IPipe<ConsumeContext<SampleMessage>> next = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();
        next.Send(context).Returns(Task.CompletedTask);

        await filter.Send(context, next);

        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.MessageBus);
        await next.Received(1).Send(context);
        logContext.Received(1).PushProperty("event.action", "consume");
        stopped.Should().Contain(a => a.DisplayName == "messagebus.consume" && (string?)a.GetTagItem("tenant.id") == "header-tenant");
    }

    [Fact]
    public async Task ConsumeFilter_FallsBackToReceiveContextInputAddress_AndRuntimeTenant()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "  runtime-tenant  ",
            userId: null,
            username: null,
            correlationId: null!,
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "test"));

        EcsConsumeLoggingFilter<SampleMessage> filter = new(null, CreateLicensedState(), null, accessor);

        ReceiveContext receiveContext = Substitute.For<ReceiveContext>();
        receiveContext.InputAddress.Returns(new Uri("kafka://localhost/topic"));

        Headers blankTenantHeaders = CreateHeaders(new Dictionary<string, object?>
        {
            [CustomHeader.TenantId] = "   "
        });
        ConsumeContext<SampleMessage> context = Substitute.For<ConsumeContext<SampleMessage>>();
        context.DestinationAddress.Returns((Uri?)null);
        context.ReceiveContext.Returns(receiveContext);
        context.Headers.Returns(blankTenantHeaders);
        Guid corrId = Guid.NewGuid();
        context.CorrelationId.Returns(corrId);

        IPipe<ConsumeContext<SampleMessage>> next = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();
        next.Send(context).Returns(Task.CompletedTask);

        await filter.Send(context, next);

        stopped.Should().Contain(a =>
            a.DisplayName == "messagebus.consume" &&
            (string?)a.GetTagItem("tenant.id") == "runtime-tenant" &&
            (string?)a.GetTagItem("messaging.system") == "kafka");
    }

    [Fact]
    public async Task ConsumeFilter_WithNullAddressesHeadersAndAccessor_UsesFallbacksAndHandlesError()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        EcsConsumeLoggingFilter<SampleMessage> filter = new(CreateLicensedState());

        ConsumeContext<SampleMessage> context = Substitute.For<ConsumeContext<SampleMessage>>();
        context.DestinationAddress.Returns((Uri?)null);
        context.ReceiveContext.Returns((ReceiveContext)null!);
        context.Headers.Returns((Headers)null!);
        context.CorrelationId.Returns((Guid?)null);

        IPipe<ConsumeContext<SampleMessage>> next = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();
        next.Send(context).Returns(_ => Task.FromException(new InvalidOperationException("consume failed")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => filter.Send(context, next));

        stopped.Should().Contain(a =>
            a.DisplayName == "messagebus.consume" &&
            a.Status == ActivityStatusCode.Error &&
            a.StatusDescription == "consume failed");
    }

    [Fact]
    public async Task ConsumeFilter_WithoutActivityListener_ExecutesNullActivityBranches_AndProbeDoesNotThrow()
    {
        EcsConsumeLoggingFilter<SampleMessage> filter = new(CreateLicensedState());

        Headers emptyHeaders = CreateHeaders(new Dictionary<string, object?>());
        ConsumeContext<SampleMessage> context = Substitute.For<ConsumeContext<SampleMessage>>();
        context.Headers.Returns(emptyHeaders);
        IPipe<ConsumeContext<SampleMessage>> nextOk = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();
        nextOk.Send(context).Returns(Task.CompletedTask);

        await filter.Send(context, nextOk);

        IPipe<ConsumeContext<SampleMessage>> nextFail = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();
        nextFail.Send(context).Returns(_ => Task.FromException(new InvalidOperationException("boom")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => filter.Send(context, nextFail));

        Exception? probeEx = Record.Exception(() => filter.Probe(Substitute.For<ProbeContext>()));
        probeEx.Should().BeNull();
    }

    [Fact]
    public async Task ConsumeFilter_WithFreeLicense_ThrowsMInternalException()
    {
        EcsConsumeLoggingFilter<SampleMessage> filter = new();
        ConsumeContext<SampleMessage> context = Substitute.For<ConsumeContext<SampleMessage>>();
        IPipe<ConsumeContext<SampleMessage>> next = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();

        MInternalException ex = await Assert.ThrowsAsync<MInternalException>(() => filter.Send(context, next));

        ex.Message.Should().Contain("message-bus");
    }

    #endregion

    #region EcsPublishLoggingFilter

    [Fact]
    public async Task PublishFilter_WithLicenseGuard_AndHeaderTenant_TracksAndPushesLogProperties()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.Current.Returns(CreateLicensedState());

        IMLogContext logContext = Substitute.For<IMLogContext>();
        logContext.PushProperty(Arg.Any<string>(), Arg.Any<object?>()).Returns(Substitute.For<IMLogContextScope>());

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "runtime-tenant",
            userId: null,
            username: null,
            correlationId: "pub-corr",
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "test"));

        EcsPublishLoggingFilter<SampleMessage> filter = new(guard, null, logContext, accessor);

        SendHeaders pubHeaders = CreateSendHeaders(new Dictionary<string, object?>
        {
            [CustomHeader.TenantId] = "  pub-header-tenant "
        }, out _);
        PublishContext<SampleMessage> context = Substitute.For<PublishContext<SampleMessage>>();
        context.DestinationAddress.Returns(new Uri("rabbitmq://localhost/pub"));
        context.Headers.Returns(pubHeaders);
        context.MessageId.Returns(Guid.NewGuid());
        context.CorrelationId.Returns(Guid.NewGuid());
        context.ConversationId.Returns(Guid.NewGuid());

        IPipe<PublishContext<SampleMessage>> next = Substitute.For<IPipe<PublishContext<SampleMessage>>>();
        next.Send(context).Returns(Task.CompletedTask);

        await filter.Send(context, next);

        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.MessageBus);
        logContext.Received(1).PushProperty("event.action", "publish");
        stopped.Should().Contain(a =>
            a.DisplayName == "messagebus.publish" &&
            (string?)a.GetTagItem("tenant.id") == "pub-header-tenant");
    }

    [Fact]
    public async Task PublishFilter_FallsBackToSourceAddress_AndBackfillsTenantHeaderFromRuntime()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "  runtime-tenant ",
            userId: null,
            username: null,
            correlationId: null!,
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "test"));

        EcsPublishLoggingFilter<SampleMessage> filter = new(null, CreateLicensedState(), null, accessor);

        SendHeaders headers = CreateSendHeaders(new Dictionary<string, object?>
        {
            [CustomHeader.TenantId] = "  "
        }, out Dictionary<string, object?> written);

        PublishContext<SampleMessage> context = Substitute.For<PublishContext<SampleMessage>>();
        context.DestinationAddress.Returns((Uri?)null);
        context.SourceAddress.Returns(new Uri("kafka://localhost/source"));
        context.Headers.Returns(headers);
        context.CorrelationId.Returns(Guid.NewGuid());

        IPipe<PublishContext<SampleMessage>> next = Substitute.For<IPipe<PublishContext<SampleMessage>>>();
        next.Send(context).Returns(Task.CompletedTask);

        await filter.Send(context, next);

        written[CustomHeader.TenantId].Should().Be("runtime-tenant");
        stopped.Should().Contain(a => a.DisplayName == "messagebus.publish" && (string?)a.GetTagItem("tenant.id") == "runtime-tenant");
    }

    [Fact]
    public async Task PublishFilter_WithNullHeadersAndRuntimeTenant_AndOnError_SetsErrorStatus()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "runtime-only",
            userId: null,
            username: null,
            correlationId: "c1",
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "test"));

        EcsPublishLoggingFilter<SampleMessage> filter = new(null, CreateLicensedState(), null, accessor);

        PublishContext<SampleMessage> context = Substitute.For<PublishContext<SampleMessage>>();
        context.DestinationAddress.Returns((Uri?)null);
        context.SourceAddress.Returns((Uri?)null);
        context.Headers.Returns((SendHeaders)null!);

        IPipe<PublishContext<SampleMessage>> next = Substitute.For<IPipe<PublishContext<SampleMessage>>>();
        next.Send(context).Returns(_ => Task.FromException(new InvalidOperationException("publish failed")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => filter.Send(context, next));

        stopped.Should().Contain(a =>
            a.DisplayName == "messagebus.publish" &&
            a.Status == ActivityStatusCode.Error &&
            a.StatusDescription == "publish failed");
    }

    [Fact]
    public async Task PublishFilter_WithNullAccessor_NullHeaders_NoListener_AndFreeLicense()
    {
        EcsPublishLoggingFilter<SampleMessage> licensed = new(CreateLicensedState());
        PublishContext<SampleMessage> context = Substitute.For<PublishContext<SampleMessage>>();
        context.Headers.Returns((SendHeaders)null!);
        context.CorrelationId.Returns((Guid?)null);

        IPipe<PublishContext<SampleMessage>> nextOk = Substitute.For<IPipe<PublishContext<SampleMessage>>>();
        nextOk.Send(context).Returns(Task.CompletedTask);
        await licensed.Send(context, nextOk);

        IPipe<PublishContext<SampleMessage>> nextFail = Substitute.For<IPipe<PublishContext<SampleMessage>>>();
        nextFail.Send(context).Returns(_ => Task.FromException(new InvalidOperationException("boom")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => licensed.Send(context, nextFail));

        Record.Exception(() => licensed.Probe(Substitute.For<ProbeContext>())).Should().BeNull();

        EcsPublishLoggingFilter<SampleMessage> free = new();
        await Assert.ThrowsAsync<MInternalException>(() => free.Send(context, nextOk));
    }

    #endregion

    #region EcsSendLoggingFilter

    [Fact]
    public async Task SendFilter_WithLicenseGuard_AndHeaderTenant_TracksAndPushesLogProperties()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.Current.Returns(CreateLicensedState());

        IMLogContext logContext = Substitute.For<IMLogContext>();
        logContext.PushProperty(Arg.Any<string>(), Arg.Any<object?>()).Returns(Substitute.For<IMLogContextScope>());

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "runtime-tenant",
            userId: null,
            username: null,
            correlationId: "send-corr",
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "test"));

        EcsSendLoggingFilter<SampleMessage> filter = new(guard, null, logContext, accessor);

        SendHeaders sendHeaders = CreateSendHeaders(new Dictionary<string, object?>
        {
            [CustomHeader.TenantId] = "  send-header-tenant "
        }, out _);
        SendContext<SampleMessage> context = Substitute.For<SendContext<SampleMessage>>();
        context.DestinationAddress.Returns(new Uri("rabbitmq://localhost/send"));
        context.Headers.Returns(sendHeaders);
        context.MessageId.Returns(Guid.NewGuid());
        context.CorrelationId.Returns(Guid.NewGuid());
        context.ConversationId.Returns(Guid.NewGuid());

        IPipe<SendContext<SampleMessage>> next = Substitute.For<IPipe<SendContext<SampleMessage>>>();
        next.Send(context).Returns(Task.CompletedTask);

        await filter.Send(context, next);

        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.MessageBus);
        logContext.Received(1).PushProperty("event.action", "send");
        stopped.Should().Contain(a =>
            a.DisplayName == "messagebus.send" &&
            (string?)a.GetTagItem("tenant.id") == "send-header-tenant");
    }

    [Fact]
    public async Task SendFilter_FallsBackToSourceAddress_AndBackfillsTenantHeaderFromRuntime()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "  runtime-tenant ",
            userId: null,
            username: null,
            correlationId: null!,
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "test"));

        EcsSendLoggingFilter<SampleMessage> filter = new(null, CreateLicensedState(), null, accessor);

        SendHeaders headers = CreateSendHeaders(new Dictionary<string, object?>
        {
            [CustomHeader.TenantId] = "  "
        }, out Dictionary<string, object?> written);

        SendContext<SampleMessage> context = Substitute.For<SendContext<SampleMessage>>();
        context.DestinationAddress.Returns((Uri?)null);
        context.SourceAddress.Returns(new Uri("kafka://localhost/source"));
        context.Headers.Returns(headers);
        context.CorrelationId.Returns(Guid.NewGuid());

        IPipe<SendContext<SampleMessage>> next = Substitute.For<IPipe<SendContext<SampleMessage>>>();
        next.Send(context).Returns(Task.CompletedTask);

        await filter.Send(context, next);

        written[CustomHeader.TenantId].Should().Be("runtime-tenant");
        stopped.Should().Contain(a => a.DisplayName == "messagebus.send" && (string?)a.GetTagItem("tenant.id") == "runtime-tenant");
    }

    [Fact]
    public async Task SendFilter_WithNullHeadersAndRuntimeTenant_AndOnError_SetsErrorStatus()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = CreateActivityListener(stopped);

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "runtime-only",
            userId: null,
            username: null,
            correlationId: "c1",
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "test"));

        EcsSendLoggingFilter<SampleMessage> filter = new(null, CreateLicensedState(), null, accessor);

        SendContext<SampleMessage> context = Substitute.For<SendContext<SampleMessage>>();
        context.DestinationAddress.Returns((Uri?)null);
        context.SourceAddress.Returns((Uri?)null);
        context.Headers.Returns((SendHeaders)null!);

        IPipe<SendContext<SampleMessage>> next = Substitute.For<IPipe<SendContext<SampleMessage>>>();
        next.Send(context).Returns(_ => Task.FromException(new InvalidOperationException("send failed")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => filter.Send(context, next));

        stopped.Should().Contain(a =>
            a.DisplayName == "messagebus.send" &&
            a.Status == ActivityStatusCode.Error &&
            a.StatusDescription == "send failed");
    }

    [Fact]
    public async Task SendFilter_WithNullAccessor_NullHeaders_NoListener_AndFreeLicense()
    {
        EcsSendLoggingFilter<SampleMessage> licensed = new(CreateLicensedState());
        SendContext<SampleMessage> context = Substitute.For<SendContext<SampleMessage>>();
        context.Headers.Returns((SendHeaders)null!);
        context.CorrelationId.Returns((Guid?)null);

        IPipe<SendContext<SampleMessage>> nextOk = Substitute.For<IPipe<SendContext<SampleMessage>>>();
        nextOk.Send(context).Returns(Task.CompletedTask);
        await licensed.Send(context, nextOk);

        IPipe<SendContext<SampleMessage>> nextFail = Substitute.For<IPipe<SendContext<SampleMessage>>>();
        nextFail.Send(context).Returns(_ => Task.FromException(new InvalidOperationException("boom")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => licensed.Send(context, nextFail));

        Record.Exception(() => licensed.Probe(Substitute.For<ProbeContext>())).Should().BeNull();

        EcsSendLoggingFilter<SampleMessage> free = new();
        await Assert.ThrowsAsync<MInternalException>(() => free.Send(context, nextOk));
    }

    #endregion
}
