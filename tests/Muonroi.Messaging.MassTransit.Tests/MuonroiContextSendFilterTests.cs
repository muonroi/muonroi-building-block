using System.Security.Cryptography;
using System.Text;

namespace Muonroi.Messaging.MassTransit.Tests;

public class MuonroiContextSendFilterTests
{
    public sealed class TestMessage { }

    [Fact]
    public async Task Send_WhenMaskEnabled_SetsSignatureInsteadOfAccessToken()
    {
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ITenantContextPolicy policy = Substitute.For<ITenantContextPolicy>();
        IOptions<MessageBusConfigs> options = Microsoft.Extensions.Options.Options.Create(
            new MessageBusConfigs { MaskAccessTokenInHeaders = true });

        SystemExecutionContext rawContext = new(
            tenantId: "tenant-1",
            userId: "user-1",
            username: "admin",
            correlationId: "corr-1",
            accessToken: "secret-token",
            apiKey: null,
            isAuthenticated: true,
            permissions: [],
            sourceType: "send-source");

        accessor.Get().Returns(rawContext);
        policy.ResolveAndValidate(rawContext).Returns(rawContext);

        MuonroiContextSendFilter<TestMessage> filter = new(accessor, policy, options);
        SendContext<TestMessage> context = Substitute.For<SendContext<TestMessage>>();
        SendHeaders sendHeaders = Substitute.For<SendHeaders>();
        context.Headers.Returns(sendHeaders);
        IPipe<SendContext<TestMessage>> next = Substitute.For<IPipe<SendContext<TestMessage>>>();

        await filter.Send(context, next);

        string expectedSig = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("user-1:tenant-1:corr-1")));
        sendHeaders.Received(1).Set(CustomHeader.CorrelationId, "corr-1");
        sendHeaders.Received(1).Set(CustomHeader.SourceType, "send-source");
        sendHeaders.Received(1).Set(ClaimConstants.UserIdentifier, "user-1");
        sendHeaders.Received(1).Set(ClaimConstants.Username, "admin");
        sendHeaders.Received(1).Set(CustomHeader.TenantId, "tenant-1");
        sendHeaders.Received(1).Set("X-Muonroi-Identity-Sig", expectedSig);
        sendHeaders.DidNotReceive().Set(ClaimConstants.AccessToken, Arg.Any<string>());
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
            tenantId: "tenant-2",
            userId: "user-2",
            username: "bob",
            correlationId: "corr-2",
            accessToken: "raw-token",
            apiKey: null,
            isAuthenticated: true,
            permissions: [],
            sourceType: "api");

        accessor.Get().Returns(rawContext);
        policy.ResolveAndValidate(rawContext).Returns(rawContext);

        MuonroiContextSendFilter<TestMessage> filter = new(accessor, policy, options);
        SendContext<TestMessage> context = Substitute.For<SendContext<TestMessage>>();
        SendHeaders sendHeaders = Substitute.For<SendHeaders>();
        context.Headers.Returns(sendHeaders);
        IPipe<SendContext<TestMessage>> next = Substitute.For<IPipe<SendContext<TestMessage>>>();

        await filter.Send(context, next);

        sendHeaders.Received(1).Set(ClaimConstants.AccessToken, "raw-token");
        sendHeaders.DidNotReceive().Set("X-Muonroi-Identity-Sig", Arg.Any<string>());
        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task Send_WhenOptionalFieldsBlank_OnlySetsMandatoryHeaders()
    {
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ITenantContextPolicy policy = Substitute.For<ITenantContextPolicy>();
        IOptions<MessageBusConfigs> options = Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs());

        SystemExecutionContext minimal = new(
            tenantId: null,
            userId: "",
            username: "  ",
            correlationId: "corr-min",
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "bg");

        accessor.Get().Returns(minimal);
        policy.ResolveAndValidate(minimal).Returns(minimal);

        MuonroiContextSendFilter<TestMessage> filter = new(accessor, policy, options);
        SendContext<TestMessage> context = Substitute.For<SendContext<TestMessage>>();
        SendHeaders sendHeaders = Substitute.For<SendHeaders>();
        context.Headers.Returns(sendHeaders);
        IPipe<SendContext<TestMessage>> next = Substitute.For<IPipe<SendContext<TestMessage>>>();

        await filter.Send(context, next);

        sendHeaders.Received(1).Set(CustomHeader.CorrelationId, "corr-min");
        sendHeaders.Received(1).Set(CustomHeader.SourceType, "bg");
        sendHeaders.DidNotReceive().Set(ClaimConstants.UserIdentifier, Arg.Any<string>());
        sendHeaders.DidNotReceive().Set(ClaimConstants.Username, Arg.Any<string>());
        sendHeaders.DidNotReceive().Set(CustomHeader.TenantId, Arg.Any<string>());
        sendHeaders.DidNotReceive().Set(ClaimConstants.AccessToken, Arg.Any<string>());
        sendHeaders.DidNotReceive().Set("X-Muonroi-Identity-Sig", Arg.Any<string>());
        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task Send_WhenCurrentContextIsNull_CallsNextWithoutSettingHeaders()
    {
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns((ISystemExecutionContext)null!);
        ITenantContextPolicy policy = Substitute.For<ITenantContextPolicy>();
        IOptions<MessageBusConfigs> options = Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs());

        MuonroiContextSendFilter<TestMessage> filter = new(accessor, policy, options);
        SendContext<TestMessage> context = Substitute.For<SendContext<TestMessage>>();
        SendHeaders sendHeaders = Substitute.For<SendHeaders>();
        context.Headers.Returns(sendHeaders);
        IPipe<SendContext<TestMessage>> next = Substitute.For<IPipe<SendContext<TestMessage>>>();

        await filter.Send(context, next);

        policy.DidNotReceive().ResolveAndValidate(Arg.Any<ISystemExecutionContext>());
        sendHeaders.DidNotReceive().Set(Arg.Any<string>(), Arg.Any<string>());
        await next.Received(1).Send(context);
    }

    [Fact]
    public void Probe_DoesNotThrow()
    {
        MuonroiContextSendFilter<TestMessage> filter = new(
            Substitute.For<ISystemExecutionContextAccessor>(),
            Substitute.For<ITenantContextPolicy>(),
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs()));

        Exception? ex = Record.Exception(() => filter.Probe(Substitute.For<ProbeContext>()));

        ex.Should().BeNull();
    }
}
