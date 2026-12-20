namespace Muonroi.Messaging.MassTransit.Tests;

public class MuonroiContextPublishFilterTests
{
    public class TestMessage { }

    [Fact]
    public async Task Send_SetsHeaders_And_MasksToken_When_Configured()
    {
        // Arrange
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ITenantContextPolicy policy = Substitute.For<ITenantContextPolicy>();
        IOptions<MessageBusConfigs> options = Substitute.For<IOptions<MessageBusConfigs>>();

        options.Value.Returns(new MessageBusConfigs { MaskAccessTokenInHeaders = true });

        SystemExecutionContext rawContext = new(
            tenantId: "tenant-1",
            userId: "user-1",
            username: "admin",
            correlationId: "corr-1",
            accessToken: "secret-token",
            apiKey: null,
            isAuthenticated: true,
            permissions: [],
            sourceType: "test-source");

        accessor.Get().Returns(rawContext);
        policy.ResolveAndValidate(Arg.Any<ISystemExecutionContext>()).Returns(rawContext);

        MuonroiContextPublishFilter<TestMessage> filter = new(accessor, policy, options);

        PublishContext<TestMessage> context = Substitute.For<PublishContext<TestMessage>>();
        IPipe<PublishContext<TestMessage>> next = Substitute.For<IPipe<PublishContext<TestMessage>>>();
        
        Headers headers = Substitute.For<Headers>();
        context.Headers.Returns(Substitute.For<SendHeaders>());

        // Act
        await filter.Send(context, next);

        // Assert
        context.Headers.Received().Set(CustomHeader.TenantId, "tenant-1");
        context.Headers.Received().Set(ClaimConstants.UserIdentifier, "user-1");
        context.Headers.Received().Set(CustomHeader.CorrelationId, "corr-1");
        
        // Token must NOT be set directly
        context.Headers.DidNotReceive().Set(ClaimConstants.AccessToken, "secret-token");
        
        // Signature MUST be set
        context.Headers.Received().Set(Arg.Is<string>(s => s == "X-Muonroi-Identity-Sig"), Arg.Any<string>());

        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task Send_WhenMaskDisabled_SetsRawAccessToken()
    {
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ITenantContextPolicy policy = Substitute.For<ITenantContextPolicy>();
        IOptions<MessageBusConfigs> options = Microsoft.Extensions.Options.Options.Create(
            new MessageBusConfigs { MaskAccessTokenInHeaders = false });

        SystemExecutionContext rawContext = new(
            tenantId: "tenant-1",
            userId: "user-1",
            username: "admin",
            correlationId: "corr-1",
            accessToken: "plain-token",
            apiKey: null,
            isAuthenticated: true,
            permissions: [],
            sourceType: "test-source");

        accessor.Get().Returns(rawContext);
        policy.ResolveAndValidate(rawContext).Returns(rawContext);

        MuonroiContextPublishFilter<TestMessage> filter = new(accessor, policy, options);
        PublishContext<TestMessage> context = Substitute.For<PublishContext<TestMessage>>();
        SendHeaders sendHeaders = Substitute.For<SendHeaders>();
        context.Headers.Returns(sendHeaders);
        IPipe<PublishContext<TestMessage>> next = Substitute.For<IPipe<PublishContext<TestMessage>>>();

        await filter.Send(context, next);

        sendHeaders.Received(1).Set(ClaimConstants.AccessToken, "plain-token");
        sendHeaders.DidNotReceive().Set("X-Muonroi-Identity-Sig", Arg.Any<string>());
        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task Send_WhenCurrentIsNull_OrOptionalFieldsBlank_AndProbe()
    {
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ITenantContextPolicy policy = Substitute.For<ITenantContextPolicy>();
        IOptions<MessageBusConfigs> options = Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs());

        MuonroiContextPublishFilter<TestMessage> filter = new(accessor, policy, options);
        PublishContext<TestMessage> context = Substitute.For<PublishContext<TestMessage>>();
        SendHeaders sendHeaders = Substitute.For<SendHeaders>();
        context.Headers.Returns(sendHeaders);
        IPipe<PublishContext<TestMessage>> next = Substitute.For<IPipe<PublishContext<TestMessage>>>();

        // Null context
        accessor.Get().Returns((ISystemExecutionContext)null!);
        await filter.Send(context, next);
        sendHeaders.DidNotReceive().Set(Arg.Any<string>(), Arg.Any<string>());

        // Blank optional fields
        SystemExecutionContext minimal = new(
            tenantId: null,
            userId: "",
            username: " ",
            correlationId: "corr-min",
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "bg");
        accessor.Get().Returns(minimal);
        policy.ResolveAndValidate(minimal).Returns(minimal);

        await filter.Send(context, next);
        sendHeaders.Received(1).Set(CustomHeader.CorrelationId, "corr-min");
        sendHeaders.DidNotReceive().Set(ClaimConstants.UserIdentifier, Arg.Any<string>());
        sendHeaders.DidNotReceive().Set(ClaimConstants.Username, Arg.Any<string>());
        sendHeaders.DidNotReceive().Set(CustomHeader.TenantId, Arg.Any<string>());
        sendHeaders.DidNotReceive().Set(ClaimConstants.AccessToken, Arg.Any<string>());

        Record.Exception(() => filter.Probe(Substitute.For<ProbeContext>())).Should().BeNull();
    }
}
