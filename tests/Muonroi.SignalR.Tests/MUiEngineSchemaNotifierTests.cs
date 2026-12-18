using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.Models;
using Muonroi.Logging.Abstractions;
using ServicesHub = Muonroi.SignalR.Services.MUiEngineHub;
using ServicesNotifier = Muonroi.SignalR.Services.MUiEngineSchemaNotifier;
using SignalRHub = Muonroi.SignalR.SignalR.MUiEngineHub;
using SignalRNotifier = Muonroi.SignalR.SignalR.MUiEngineSchemaNotifier;

namespace Muonroi.SignalR.Tests;

public sealed class MUiEngineSchemaNotifierTests
{
    [Fact]
    public async Task SignalRNotifier_NotifySchemaChangedAsync_WhenSchemaVersionIsNull_ShouldThrowMArgumentException()
    {
        IServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        IMLog<SignalRNotifier> logger = Substitute.For<IMLog<SignalRNotifier>>();
        SignalRNotifier notifier = new(serviceProvider, logger);

        Func<Task> act = () => notifier.NotifySchemaChangedAsync(null!);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task SignalRNotifier_NotifySchemaChangedAsync_WhenHubContextUnavailable_ShouldLogDebugAndSkipBroadcast()
    {
        IServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        IMLog<SignalRNotifier> logger = Substitute.For<IMLog<SignalRNotifier>>();
        SignalRNotifier notifier = new(serviceProvider, logger);
        MUiEngineSchemaVersion schemaVersion = new() { SchemaHash = "hash-skip" };

        await notifier.NotifySchemaChangedAsync(schemaVersion);

        logger.ReceivedCalls().Should().ContainSingle(call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log) &&
            call.GetArguments().Length > 0 &&
            Equals(call.GetArguments()[0], LogLevel.Debug));
    }

    [Fact]
    public async Task SignalRNotifier_NotifySchemaChangedAsync_WhenHubContextAvailable_ShouldBroadcastToWatcherGroup()
    {
        IHubContext<SignalRHub> hubContext = Substitute.For<IHubContext<SignalRHub>>();
        IHubClients clients = Substitute.For<IHubClients>();
        IClientProxy groupProxy = Substitute.For<IClientProxy>();
        hubContext.Clients.Returns(clients);
        clients.Group(SignalRHub.MSchemaWatcherGroup).Returns(groupProxy);

        ServiceCollection services = new();
        services.AddSingleton(hubContext);
        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        IMLog<SignalRNotifier> logger = Substitute.For<IMLog<SignalRNotifier>>();
        SignalRNotifier notifier = new(serviceProvider, logger);

        MUiEngineSchemaVersion schemaVersion = new() { SchemaHash = "hash-123", OpenApiHash = "oa-456" };
        using CancellationTokenSource cts = new();

        await notifier.NotifySchemaChangedAsync(schemaVersion, cts.Token);

        await groupProxy.Received(1).SendCoreAsync(
            "SchemaChanged",
            Arg.Is<object?[]>(args =>
                args.Length == 2 &&
                Equals(args[0], "hash-123") &&
                ReferenceEquals(args[1], schemaVersion)),
            cts.Token);
    }

    [Fact]
    public async Task ServicesNotifier_NotifySchemaChangedAsync_WhenSchemaVersionIsNull_ShouldThrowMArgumentException()
    {
        IHubContext<ServicesHub> hubContext = Substitute.For<IHubContext<ServicesHub>>();
        ServicesNotifier notifier = new(hubContext);

        Func<Task> act = () => notifier.NotifySchemaChangedAsync(null!);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task ServicesNotifier_NotifySchemaChangedAsync_ShouldBroadcastToWatcherGroup()
    {
        IHubContext<ServicesHub> hubContext = Substitute.For<IHubContext<ServicesHub>>();
        IHubClients clients = Substitute.For<IHubClients>();
        IClientProxy groupProxy = Substitute.For<IClientProxy>();
        hubContext.Clients.Returns(clients);
        clients.Group(ServicesHub.MSchemaWatcherGroup).Returns(groupProxy);

        ServicesNotifier notifier = new(hubContext);
        MUiEngineSchemaVersion schemaVersion = new() { SchemaHash = "hash-svc-789", OpenApiHash = "oa-svc" };
        using CancellationTokenSource cts = new();

        await notifier.NotifySchemaChangedAsync(schemaVersion, cts.Token);

        await groupProxy.Received(1).SendCoreAsync(
            "SchemaChanged",
            Arg.Is<object?[]>(args =>
                args.Length == 2 &&
                Equals(args[0], "hash-svc-789") &&
                ReferenceEquals(args[1], schemaVersion)),
            cts.Token);
    }
}
