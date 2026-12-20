using Muonroi.Messaging.Abstractions.Attributes;

namespace Muonroi.Messaging.MassTransit.Tests;

public class MuonroiInboxFilterTests
{
    public sealed record TestMessage(string Name);

    public sealed class NonIdempotentConsumer : IConsumer<TestMessage>
    {
        public Task Consume(ConsumeContext<TestMessage> context) => Task.CompletedTask;
    }

    [Idempotent]
    public sealed class IdempotentConsumer : IConsumer<TestMessage>
    {
        public Task Consume(ConsumeContext<TestMessage> context) => Task.CompletedTask;
    }

    [Fact]
    public async Task Send_WhenConsumerNotIdempotent_CallsNextDirectly()
    {
        IMLog<MuonroiInboxFilter<NonIdempotentConsumer, TestMessage>> logger =
            Substitute.For<IMLog<MuonroiInboxFilter<NonIdempotentConsumer, TestMessage>>>();
        MuonroiInboxFilter<NonIdempotentConsumer, TestMessage> filter = new(logger);

        ConsumerConsumeContext<NonIdempotentConsumer, TestMessage> context =
            Substitute.For<ConsumerConsumeContext<NonIdempotentConsumer, TestMessage>>();
        IPipe<ConsumerConsumeContext<NonIdempotentConsumer, TestMessage>> next =
            Substitute.For<IPipe<ConsumerConsumeContext<NonIdempotentConsumer, TestMessage>>>();

        await filter.Send(context, next);

        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task Send_WhenServiceProviderPayloadMissing_CallsNext()
    {
        IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>> logger =
            Substitute.For<IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>>>();
        MuonroiInboxFilter<IdempotentConsumer, TestMessage> filter = new(logger);

        ConsumerConsumeContext<IdempotentConsumer, TestMessage> context =
            Substitute.For<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>();
        context.TryGetPayload(out Arg.Any<IServiceProvider?>()).Returns(false);

        IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>> next =
            Substitute.For<IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>>();

        await filter.Send(context, next);

        await next.Received(1).Send(context);
    }

    [Fact]
    public async Task Send_WhenInboxStoreNotRegistered_CallsNext()
    {
        IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>> logger =
            Substitute.For<IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>>>();
        MuonroiInboxFilter<IdempotentConsumer, TestMessage> filter = new(logger);

        IServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        ConsumerConsumeContext<IdempotentConsumer, TestMessage> context =
            Substitute.For<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>();
        context.TryGetPayload(out Arg.Any<IServiceProvider?>())
            .Returns(callInfo =>
            {
                callInfo[0] = serviceProvider;
                return true;
            });

        IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>> next =
            Substitute.For<IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>>();

        await filter.Send(context, next);

        await next.Received(1).Send(context);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Send_WhenMessageIdNullOrEmpty_CallsNextWithoutCheckingInbox(bool useNull)
    {
        IMessageInboxStore store = Substitute.For<IMessageInboxStore>();
        ServiceCollection services = new();
        services.AddSingleton(store);
        IServiceProvider serviceProvider = services.BuildServiceProvider();

        IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>> logger =
            Substitute.For<IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>>>();
        MuonroiInboxFilter<IdempotentConsumer, TestMessage> filter = new(logger);

        ConsumerConsumeContext<IdempotentConsumer, TestMessage> context =
            Substitute.For<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>();
        context.MessageId.Returns(useNull ? (Guid?)null : Guid.Empty);
        context.TryGetPayload(out Arg.Any<IServiceProvider?>())
            .Returns(callInfo =>
            {
                callInfo[0] = serviceProvider;
                return true;
            });

        IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>> next =
            Substitute.For<IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>>();

        await filter.Send(context, next);

        await next.Received(1).Send(context);
        await store.DidNotReceive().HasBeenProcessedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Send_WhenAlreadyProcessed_SkipsNextAndLogs()
    {
        Guid messageId = Guid.NewGuid();
        IMessageInboxStore store = Substitute.For<IMessageInboxStore>();
        store.HasBeenProcessedAsync(messageId, nameof(IdempotentConsumer), Arg.Any<CancellationToken>())
            .Returns(true);

        ServiceCollection services = new();
        services.AddSingleton(store);
        IServiceProvider serviceProvider = services.BuildServiceProvider();

        IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>> logger =
            Substitute.For<IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>>>();
        MuonroiInboxFilter<IdempotentConsumer, TestMessage> filter = new(logger);

        ConsumerConsumeContext<IdempotentConsumer, TestMessage> context =
            Substitute.For<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>();
        context.MessageId.Returns(messageId);
        context.TryGetPayload(out Arg.Any<IServiceProvider?>())
            .Returns(callInfo =>
            {
                callInfo[0] = serviceProvider;
                return true;
            });

        IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>> next =
            Substitute.For<IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>>();

        await filter.Send(context, next);

        await next.DidNotReceive().Send(context);
        await store.DidNotReceive().RecordProcessedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        logger.Received(1).Info(Arg.Any<string>(), messageId, nameof(IdempotentConsumer));
    }

    [Fact]
    public async Task Send_WhenNotProcessed_CallsNextAndRecordsInInbox()
    {
        Guid messageId = Guid.NewGuid();
        IMessageInboxStore store = Substitute.For<IMessageInboxStore>();
        store.HasBeenProcessedAsync(messageId, nameof(IdempotentConsumer), Arg.Any<CancellationToken>())
            .Returns(false);

        ServiceCollection services = new();
        services.AddSingleton(store);
        IServiceProvider serviceProvider = services.BuildServiceProvider();

        IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>> logger =
            Substitute.For<IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>>>();
        MuonroiInboxFilter<IdempotentConsumer, TestMessage> filter = new(logger);

        ConsumerConsumeContext<IdempotentConsumer, TestMessage> context =
            Substitute.For<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>();
        context.MessageId.Returns(messageId);
        context.TryGetPayload(out Arg.Any<IServiceProvider?>())
            .Returns(callInfo =>
            {
                callInfo[0] = serviceProvider;
                return true;
            });

        IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>> next =
            Substitute.For<IPipe<ConsumerConsumeContext<IdempotentConsumer, TestMessage>>>();

        await filter.Send(context, next);

        await next.Received(1).Send(context);
        await store.Received(1).RecordProcessedAsync(messageId, nameof(IdempotentConsumer), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Probe_CreatesMuonroiInboxFilterScope()
    {
        IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>> logger =
            Substitute.For<IMLog<MuonroiInboxFilter<IdempotentConsumer, TestMessage>>>();
        MuonroiInboxFilter<IdempotentConsumer, TestMessage> filter = new(logger);
        ProbeContext probeContext = Substitute.For<ProbeContext>();

        filter.Probe(probeContext);

        probeContext.Received(1).CreateFilterScope("muonroi-inbox");
    }
}
