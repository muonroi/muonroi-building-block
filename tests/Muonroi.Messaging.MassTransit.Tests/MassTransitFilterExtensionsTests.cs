namespace Muonroi.Messaging.MassTransit.Tests;

public class MassTransitFilterExtensionsTests
{
    public sealed record DummyMessage(string Value);

    public sealed class DummyConsumer : IConsumer<DummyMessage>
    {
        public Task Consume(ConsumeContext<DummyMessage> context) => Task.CompletedTask;
    }

    public sealed class DummyRouter : IMessageRouter<DummyMessage>
    {
        public int Order => 1;
        public string Code => "dummy";
        public Task<IRoutingDecision> RouteAsync(DummyMessage message, IRoutingContext context, CancellationToken ct = default)
            => Task.FromResult(RoutingDecision.PassThrough);
    }

    public sealed class PassThroughConsumeFilter<T> : IFilter<ConsumeContext<T>> where T : class
    {
        public Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next) => next.Send(context);
        public void Probe(ProbeContext context) { }
    }

    public sealed class PassThroughPublishFilter<T> : IFilter<PublishContext<T>> where T : class
    {
        public Task Send(PublishContext<T> context, IPipe<PublishContext<T>> next) => next.Send(context);
        public void Probe(ProbeContext context) { }
    }

    public sealed class PassThroughSendFilter<T> : IFilter<SendContext<T>> where T : class
    {
        public Task Send(SendContext<T> context, IPipe<SendContext<T>> next) => next.Send(context);
        public void Probe(ProbeContext context) { }
    }

    [Fact]
    public void AddMessageRouter_NullServices_ThrowsMArgumentException()
    {
        IServiceCollection services = null!;

        MArgumentException ex = Assert.Throws<MArgumentException>(() =>
            services.AddMessageRouter<DummyMessage, DummyRouter>());

        ex.ParamName.Should().Be("services");
    }

    [Fact]
    public void AddMessageRouter_RegistersRouterAndInterface()
    {
        ServiceCollection services = new();

        IServiceCollection result = services.AddMessageRouter<DummyMessage, DummyRouter>();

        result.Should().BeSameAs(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IMessageRouter<DummyMessage> router = scope.ServiceProvider.GetRequiredService<IMessageRouter<DummyMessage>>();
        router.Should().BeOfType<DummyRouter>();
    }

    [Fact]
    public void AddFilters_And_ApplyRuntimePolicies_GuardNullArguments()
    {
        IBusRegistrationConfigurator nullConfigurator = null!;
        IBusRegistrationConfigurator validConfigurator = Substitute.For<IBusRegistrationConfigurator>();

        Assert.Throws<MArgumentException>(() => nullConfigurator.AddConsumeFilter(typeof(PassThroughConsumeFilter<>)));
        Assert.Throws<MArgumentException>(() => validConfigurator.AddConsumeFilter(null!));

        Assert.Throws<MArgumentException>(() => nullConfigurator.AddPublishFilter(typeof(PassThroughPublishFilter<>)));
        Assert.Throws<MArgumentException>(() => validConfigurator.AddPublishFilter(null!));

        Assert.Throws<MArgumentException>(() => nullConfigurator.AddSendFilter(typeof(PassThroughSendFilter<>)));
        Assert.Throws<MArgumentException>(() => validConfigurator.AddSendFilter(null!));

        Assert.Throws<MArgumentException>(() => nullConfigurator.ApplyRuntimePolicies(new MessageBusRuntimeConfigs()));
        Assert.Throws<MArgumentException>(() => validConfigurator.ApplyRuntimePolicies(null!));
    }

    [Fact]
    public async Task Filters_UseMuonroiInbox_And_ApplyRuntimePolicies_ExecuteCallbacksInMemoryBus()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IMLog<MuonroiInboxFilter<DummyConsumer, DummyMessage>>>());

        MessageBusRuntimeConfigs enabledRuntime = new()
        {
            PrefetchCount = 16,
            ConcurrentMessageLimit = 4,
            RetryCount = 2,
            RetryIntervalMs = 50,
            EnableInMemoryOutbox = true
        };

        services.AddMassTransit(x =>
        {
            x.AddConsumer<DummyConsumer>();
            x.AddConsumeFilter(typeof(PassThroughConsumeFilter<>));
            x.AddPublishFilter(typeof(PassThroughPublishFilter<>));
            x.AddSendFilter(typeof(PassThroughSendFilter<>));
            x.ApplyRuntimePolicies(enabledRuntime);

            x.UsingInMemory((context, cfg) =>
            {
                cfg.ConfigureEndpoints(context);
            });
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        await bus.StartAsync();
        try
        {
            await bus.Publish(new DummyMessage("hello"));
        }
        finally
        {
            await bus.StopAsync();
        }
    }

    [Fact]
    public void UseMuonroiInbox_RegistersConsumeFilterObserver()
    {
        ServiceCollection services = new();
        services.AddMassTransit(x =>
        {
            x.UsingInMemory((context, cfg) =>
            {
                cfg.UseMuonroiInbox(context);
            });
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        bus.Should().NotBeNull();
    }

    [Fact]
    public async Task ApplyRuntimePolicies_WhenAllPoliciesDisabled_SkipsOptionalPolicies()
    {
        ServiceCollection services = new();
        MessageBusRuntimeConfigs disabledRuntime = new()
        {
            PrefetchCount = 0,
            ConcurrentMessageLimit = 0,
            RetryCount = 0,
            RetryIntervalMs = 0,
            EnableInMemoryOutbox = false
        };

        services.AddMassTransit(x =>
        {
            x.AddConsumer<DummyConsumer>();
            x.ApplyRuntimePolicies(disabledRuntime);
            x.UsingInMemory((context, cfg) => cfg.ConfigureEndpoints(context));
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        await bus.StartAsync();
        try
        {
            await bus.Publish(new DummyMessage("no-policies"));
        }
        finally
        {
            await bus.StopAsync();
        }
    }
}
