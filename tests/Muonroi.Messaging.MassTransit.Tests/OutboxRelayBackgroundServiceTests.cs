namespace Muonroi.Messaging.MassTransit.Tests;

public class OutboxRelayBackgroundServiceTests
{
    public class SampleEvent
    {
        public string Data { get; set; } = string.Empty;
    }

    [Fact]
    public async Task RelayPendingAsync_Publishes_Pending_Events()
    {
        // Arrange
        IServiceCollection services = new ServiceCollection();
        IEventOutboxStore store = Substitute.For<IEventOutboxStore>();
        IMJsonSerializeService jsonService = Substitute.For<IMJsonSerializeService>();
        IPublishEndpoint publishEndpoint = Substitute.For<IPublishEndpoint>();

        services.AddSingleton(store);
        services.AddSingleton(jsonService);
        services.AddSingleton(publishEndpoint);
        IServiceProvider provider = services.BuildServiceProvider();

        IOptions<MessageBusConfigs> options = Substitute.For<IOptions<MessageBusConfigs>>();
        options.Value.Returns(new MessageBusConfigs());

        OutboxRelayBackgroundService service = new(provider, options, Substitute.For<IMLog<OutboxRelayBackgroundService>>());

        SampleEvent evt = new() { Data = "test" };
        EventOutbox outbox1 = new()
        {
            Id = 1,
            Status = EventOutboxStatus.Pending,
            EventType = typeof(SampleEvent).AssemblyQualifiedName,
            EventContent = "{\"Data\":\"test\"}"
        };

        store.EventOutboxes.Returns(new[] { outbox1 }.AsQueryable());
        jsonService.Deserialize<SampleEvent>(outbox1.EventContent).Returns(evt);

        // NSubstitute with Reflection invoke can be tricky, so we test if the status is updated.
        // IPublishEndpoint.Publish<T> will be invoked. 
        // Act
        await service.RelayPendingAsync(CancellationToken.None);

        // Assert
        Assert.Equal(EventOutboxStatus.Published, outbox1.Status);
        await store.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RelayPendingAsync_Marks_Failed_When_Type_Missing()
    {
        // Arrange
        IServiceCollection services = new ServiceCollection();
        IEventOutboxStore store = Substitute.For<IEventOutboxStore>();
        IMJsonSerializeService jsonService = Substitute.For<IMJsonSerializeService>();
        IPublishEndpoint publishEndpoint = Substitute.For<IPublishEndpoint>();

        services.AddSingleton(store);
        services.AddSingleton(jsonService);
        services.AddSingleton(publishEndpoint);
        IServiceProvider provider = services.BuildServiceProvider();

        IOptions<MessageBusConfigs> options = Substitute.For<IOptions<MessageBusConfigs>>();
        options.Value.Returns(new MessageBusConfigs());

        OutboxRelayBackgroundService service = new(provider, options, Substitute.For<IMLog<OutboxRelayBackgroundService>>());

        EventOutbox outbox1 = new()
        {
            Id = 1,
            Status = EventOutboxStatus.Pending,
            EventType = "UnknownNamespace.UnknownType, UnknownAssembly",
            EventContent = "{}"
        };

        store.EventOutboxes.Returns(new[] { outbox1 }.AsQueryable());

        // Act
        await service.RelayPendingAsync(CancellationToken.None);

        // Assert
        Assert.Equal(EventOutboxStatus.Failed, outbox1.Status);
        Assert.Contains("Cannot resolve type", outbox1.ErrorMessage);
        await store.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RelayPendingAsync_WhenStoreNotRegistered_LogsWarningAndReturns()
    {
        IServiceProvider provider = new ServiceCollection().BuildServiceProvider();
        IOptions<MessageBusConfigs> options = Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs());
        IMLog<OutboxRelayBackgroundService> log = Substitute.For<IMLog<OutboxRelayBackgroundService>>();

        OutboxRelayBackgroundService service = new(provider, options, log);

        await service.RelayPendingAsync(CancellationToken.None);

        log.Received(1).Warn(Arg.Any<string>());
    }

    [Fact]
    public async Task RelayPendingAsync_WhenNoPendingEvents_ReturnsWithoutSaving()
    {
        ServiceCollection services = new();
        IEventOutboxStore store = Substitute.For<IEventOutboxStore>();
        store.EventOutboxes.Returns(Array.Empty<EventOutbox>().AsQueryable());
        services.AddSingleton(store);
        services.AddSingleton(Substitute.For<IMJsonSerializeService>());
        services.AddSingleton(Substitute.For<IPublishEndpoint>());

        OutboxRelayBackgroundService service = new(
            services.BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs()),
            Substitute.For<IMLog<OutboxRelayBackgroundService>>());

        await service.RelayPendingAsync(CancellationToken.None);

        await store.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RelayPendingAsync_HandlesMissingTypeOrContent_NullDeserialization_ShortTypeName_AndPublishFailure()
    {
        ServiceCollection services = new();
        IEventOutboxStore store = Substitute.For<IEventOutboxStore>();
        IMJsonSerializeService jsonService = Substitute.For<IMJsonSerializeService>();
        IPublishEndpoint publishEndpoint = Substitute.For<IPublishEndpoint>();
        IMDateTimeService dateTimeService = Substitute.For<IMDateTimeService>();
        DateTime fixedNow = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        dateTimeService.UtcNow().Returns(fixedNow);

        services.AddSingleton(store);
        services.AddSingleton(jsonService);
        services.AddSingleton(publishEndpoint);

        IMLog<OutboxRelayBackgroundService> log = Substitute.For<IMLog<OutboxRelayBackgroundService>>();
        OutboxRelayBackgroundService service = new(
            services.BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs()),
            log,
            dateTimeService);

        EventOutbox missingType = new() { Id = 1, Status = EventOutboxStatus.Pending, EventType = " ", EventContent = "{}" };
        EventOutbox missingContent = new() { Id = 2, Status = EventOutboxStatus.Pending, EventType = nameof(SampleEvent), EventContent = "" };
        EventOutbox nullDeserialized = new() { Id = 3, Status = EventOutboxStatus.Pending, EventType = nameof(SampleEvent), EventContent = "null" };
        EventOutbox shortNameSuccess = new() { Id = 4, Status = EventOutboxStatus.Pending, EventType = typeof(SampleEvent).FullName, EventContent = "{\"Data\":\"ok\"}" };
        EventOutbox publishError = new() { Id = 5, Status = EventOutboxStatus.Pending, EventType = typeof(SampleEvent).AssemblyQualifiedName, EventContent = "{\"Data\":\"fail\"}" };

        SampleEvent okEvent = new() { Data = "ok" };
        SampleEvent failEvent = new() { Data = "fail" };

        jsonService.Deserialize<SampleEvent>("null").Returns((SampleEvent)null!);
        jsonService.Deserialize<SampleEvent>("{\"Data\":\"ok\"}").Returns(okEvent);
        jsonService.Deserialize<SampleEvent>("{\"Data\":\"fail\"}").Returns(failEvent);

        publishEndpoint.Publish(okEvent, Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        publishEndpoint.Publish(failEvent, Arg.Any<CancellationToken>()).Returns(_ => Task.FromException(new InvalidOperationException("broker down")));

        store.EventOutboxes.Returns(new[] { missingType, missingContent, nullDeserialized, shortNameSuccess, publishError }.AsQueryable());

        await service.RelayPendingAsync(CancellationToken.None);

        missingType.Status.Should().Be(EventOutboxStatus.Failed);
        missingType.ErrorMessage.Should().Contain("missing");

        missingContent.Status.Should().Be(EventOutboxStatus.Failed);
        missingContent.ErrorMessage.Should().Contain("missing");

        nullDeserialized.Status.Should().Be(EventOutboxStatus.Failed);
        nullDeserialized.ErrorMessage.Should().Contain("null");

        shortNameSuccess.Status.Should().Be(EventOutboxStatus.Published);
        shortNameSuccess.LastModificationTime.Should().Be(fixedNow);

        publishError.Status.Should().Be(EventOutboxStatus.Failed);
        publishError.ErrorMessage.Should().Be("broker down");
        publishError.LastModificationTime.Should().Be(fixedNow);
        log.Received(1).Error(Arg.Any<Exception>(), Arg.Any<string>(), publishError.Id);
        await store.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RelayPendingAsync_WhenPublishFailsWithoutDateTimeService_UsesUtcFallback()
    {
        ServiceCollection services = new();
        IEventOutboxStore store = Substitute.For<IEventOutboxStore>();
        IMJsonSerializeService jsonService = Substitute.For<IMJsonSerializeService>();
        IPublishEndpoint publishEndpoint = Substitute.For<IPublishEndpoint>();

        services.AddSingleton(store);
        services.AddSingleton(jsonService);
        services.AddSingleton(publishEndpoint);

        OutboxRelayBackgroundService service = new(
            services.BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs()),
            Substitute.For<IMLog<OutboxRelayBackgroundService>>());

        EventOutbox badJson = new() { Id = 9, Status = EventOutboxStatus.Pending, EventType = typeof(SampleEvent).AssemblyQualifiedName, EventContent = "{bad" };
        jsonService.Deserialize<SampleEvent>("{bad").Throws(new InvalidOperationException("bad json"));
        store.EventOutboxes.Returns(new[] { badJson }.AsQueryable());

        await service.RelayPendingAsync(CancellationToken.None);

        badJson.Status.Should().Be(EventOutboxStatus.Failed);
        badJson.LastModificationTime.Should().NotBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_WhenDisabled_LogsAndReturnsImmediately()
    {
        IMLog<OutboxRelayBackgroundService> log = Substitute.For<IMLog<OutboxRelayBackgroundService>>();
        OutboxRelayBackgroundService service = new(
            new ServiceCollection().BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs
            {
                OutboxRelay = new OutboxRelayConfigs { Enabled = false }
            }),
            log);

        await service.StartAsync(CancellationToken.None);
        if (service.ExecuteTask is not null)
        {
            await service.ExecuteTask;
        }
        await service.StopAsync(CancellationToken.None);

        log.Received(1).Info(Arg.Is<string>(s => s.Contains("disabled")));
    }

    [Fact]
    public async Task ExecuteAsync_WhenEnabled_RunsRelayLoopCleanlyUntilCancelled()
    {
        TaskCompletionSource<bool> relayCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IMLog<OutboxRelayBackgroundService> log = Substitute.For<IMLog<OutboxRelayBackgroundService>>();
        log.When(x => x.Warn(Arg.Any<string>()))
            .Do(_ => relayCalled.TrySetResult(true));

        OutboxRelayBackgroundService service = new(
            new ServiceCollection().BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs
            {
                OutboxRelay = new OutboxRelayConfigs { Enabled = true, PollingIntervalMs = 20 }
            }),
            log);

        await service.StartAsync(CancellationToken.None);
        Task completed = await Task.WhenAny(relayCalled.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        await service.StopAsync(CancellationToken.None);

        completed.Should().BeSameAs(relayCalled.Task);
        log.Received().Warn(Arg.Any<string>());
    }

    [Fact]
    public async Task ExecuteAsync_WhenEnabled_LoopsAndHandlesExceptionsUntilCancelled()
    {
        TaskCompletionSource<bool> errorLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IMLog<OutboxRelayBackgroundService> log = Substitute.For<IMLog<OutboxRelayBackgroundService>>();
        log.When(x => x.Error(Arg.Any<Exception>(), Arg.Any<string>()))
            .Do(_ => errorLogged.TrySetResult(true));

        IServiceProvider throwingProvider = Substitute.For<IServiceProvider>();
        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Throws(new InvalidOperationException("scope failure"));
        throwingProvider.GetService(typeof(IServiceScopeFactory)).Returns(scopeFactory);

        OutboxRelayBackgroundService service = new(
            throwingProvider,
            Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs
            {
                OutboxRelay = new OutboxRelayConfigs { Enabled = true, PollingIntervalMs = 20 }
            }),
            log);

        await service.StartAsync(CancellationToken.None);
        Task completed = await Task.WhenAny(errorLogged.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        await service.StopAsync(CancellationToken.None);

        completed.Should().BeSameAs(errorLogged.Task);
        log.Received().Info(Arg.Is<string>(s => s.Contains("starting")));
        log.Received().Error(Arg.Any<Exception>(), Arg.Any<string>());
    }
}
