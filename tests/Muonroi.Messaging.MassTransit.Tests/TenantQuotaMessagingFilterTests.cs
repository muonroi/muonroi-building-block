namespace Muonroi.Messaging.MassTransit.Tests;

public class TenantQuotaMessagingFilterTests
{
    public class TestMessage { }

    [Fact]
    public async Task Send_Throws_When_Quota_Exceeded()
    {
        // Arrange
        var tracker = Substitute.For<ITenantQuotaTracker>();
        var accessor = Substitute.For<ISystemExecutionContextAccessor>();
        var options = Substitute.For<IOptions<MessageBusConfigs>>();

        options.Value.Returns(new MessageBusConfigs { EnableQuotaEnforcement = true });
        
        string tenantId = "tenant-over-limit";
        accessor.Get().TenantId.Returns(tenantId);

        // Mock quota exceeded for minute
        tracker.CheckQuotaAsync(tenantId, QuotaType.MessagesPerMinute, 1).Returns(false);

        var filter = new TenantQuotaMessagingFilter<TestMessage>(tracker, accessor, options);
        var context = Substitute.For<PublishContext<TestMessage>>();
        context.Headers.Returns(Substitute.For<SendHeaders>());
        var next = Substitute.For<IPipe<PublishContext<TestMessage>>>();

        // Act & Assert
        QuotaExceededException ex = await Assert.ThrowsAsync<QuotaExceededException>(() => filter.Send(context, next));
        Assert.Contains("rate limit exceeded", ex.Message);
        
        await next.DidNotReceive().Send(Arg.Any<PublishContext<TestMessage>>());
    }

    [Fact]
    public async Task Send_Increments_Usage_When_Within_Quota()
    {
        // Arrange
        var tracker = Substitute.For<ITenantQuotaTracker>();
        var accessor = Substitute.For<ISystemExecutionContextAccessor>();
        var options = Substitute.For<IOptions<MessageBusConfigs>>();

        options.Value.Returns(new MessageBusConfigs { EnableQuotaEnforcement = true });
        
        string tenantId = "tenant-ok";
        accessor.Get().TenantId.Returns(tenantId);

        tracker.CheckQuotaAsync(tenantId, Arg.Any<QuotaType>(), 1).Returns(true);

        var filter = new TenantQuotaMessagingFilter<TestMessage>(tracker, accessor, options);
        var context = Substitute.For<PublishContext<TestMessage>>();
        context.Headers.Returns(Substitute.For<SendHeaders>());
        var next = Substitute.For<IPipe<PublishContext<TestMessage>>>();

        // Act
        await filter.Send(context, next);

        // Assert
        await tracker.Received(1).IncrementUsageAsync(tenantId, QuotaType.MessagesPerMinute, 1);
        await tracker.Received(1).IncrementUsageAsync(tenantId, QuotaType.MessagesPerDay, 1);
        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task Publish_WhenQuotaEnforcementDisabled_CallsNextWithoutCheckingQuota()
    {
        var tracker = Substitute.For<ITenantQuotaTracker>();
        var accessor = Substitute.For<ISystemExecutionContextAccessor>();
        var options = Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs { EnableQuotaEnforcement = false });

        var filter = new TenantQuotaMessagingFilter<TestMessage>(tracker, accessor, options);
        var context = Substitute.For<PublishContext<TestMessage>>();
        var next = Substitute.For<IPipe<PublishContext<TestMessage>>>();

        await filter.Send(context, next);

        await tracker.DidNotReceive().CheckQuotaAsync(Arg.Any<string>(), Arg.Any<QuotaType>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task Publish_WhenDailyQuotaExceeded_ThrowsQuotaExceededException()
    {
        var tracker = Substitute.For<ITenantQuotaTracker>();
        var accessor = Substitute.For<ISystemExecutionContextAccessor>();
        var options = Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs { EnableQuotaEnforcement = true });

        SendHeaders headers = Substitute.For<SendHeaders>();
        headers.TryGetHeader(CustomHeader.TenantId, out Arg.Any<object?>())
            .Returns(callInfo =>
            {
                callInfo[1] = "header-tenant";
                return true;
            });

        tracker.CheckQuotaAsync("header-tenant", QuotaType.MessagesPerMinute, 1).Returns(true);
        tracker.CheckQuotaAsync("header-tenant", QuotaType.MessagesPerDay, 1).Returns(false);

        var filter = new TenantQuotaMessagingFilter<TestMessage>(tracker, accessor, options);
        var context = Substitute.For<PublishContext<TestMessage>>();
        context.Headers.Returns(headers);
        var next = Substitute.For<IPipe<PublishContext<TestMessage>>>();

        QuotaExceededException ex = await Assert.ThrowsAsync<QuotaExceededException>(() => filter.Send(context, next));

        ex.Message.Should().Contain("Daily message limit exceeded");
        await next.DidNotReceive().Send(Arg.Any<PublishContext<TestMessage>>());
    }

    [Fact]
    public async Task Publish_WhenTenantIdMissingEverywhere_SkipsQuotaCheck()
    {
        var tracker = Substitute.For<ITenantQuotaTracker>();
        var accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(SystemExecutionContext.Empty);
        var options = Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs { EnableQuotaEnforcement = true });

        SendHeaders headers = Substitute.For<SendHeaders>();
        headers.TryGetHeader(CustomHeader.TenantId, out Arg.Any<object?>())
            .Returns(callInfo =>
            {
                callInfo[1] = null;
                return true;
            });

        var filter = new TenantQuotaMessagingFilter<TestMessage>(tracker, accessor, options);
        var context = Substitute.For<PublishContext<TestMessage>>();
        context.Headers.Returns(headers);
        var next = Substitute.For<IPipe<PublishContext<TestMessage>>>();

        await filter.Send(context, next);

        await tracker.DidNotReceive().CheckQuotaAsync(Arg.Any<string>(), Arg.Any<QuotaType>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task SendContext_CoversDisabledAndEnabledQuotaPaths()
    {
        var tracker = Substitute.For<ITenantQuotaTracker>();
        var accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().TenantId.Returns("send-tenant");
        tracker.CheckQuotaAsync("send-tenant", Arg.Any<QuotaType>(), 1).Returns(true);

        var disabledFilter = new TenantQuotaMessagingFilter<TestMessage>(
            tracker,
            accessor,
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs { EnableQuotaEnforcement = false }));

        var sendContext = Substitute.For<SendContext<TestMessage>>();
        sendContext.Headers.Returns(Substitute.For<SendHeaders>());
        var next = Substitute.For<IPipe<SendContext<TestMessage>>>();

        await disabledFilter.Send(sendContext, next);
        await tracker.DidNotReceive().IncrementUsageAsync(Arg.Any<string>(), Arg.Any<QuotaType>(), Arg.Any<int>(), Arg.Any<CancellationToken>());

        var enabledFilter = new TenantQuotaMessagingFilter<TestMessage>(
            tracker,
            accessor,
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs { EnableQuotaEnforcement = true }));

        await enabledFilter.Send(sendContext, next);

        await tracker.Received(1).IncrementUsageAsync("send-tenant", QuotaType.MessagesPerMinute, 1);
        await tracker.Received(1).IncrementUsageAsync("send-tenant", QuotaType.MessagesPerDay, 1);
        await next.Received(2).Send(sendContext);
    }

    [Fact]
    public void Probe_DoesNotThrow()
    {
        var filter = new TenantQuotaMessagingFilter<TestMessage>(
            Substitute.For<ITenantQuotaTracker>(),
            Substitute.For<ISystemExecutionContextAccessor>(),
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs()));

        Record.Exception(() => filter.Probe(Substitute.For<ProbeContext>())).Should().BeNull();
    }
}
