using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Muonroi.Tenancy.SiteProfile.Web.HotReload;

namespace Muonroi.Tenancy.SiteProfile.Web.Tests.HotReload;

public class SiteProfileHotReloadClientTests
{
    private sealed class TestSiteProfileHub(TaskCompletionSource<string> subscribedTcs) : Hub
    {
        public Task Subscribe()
        {
            subscribedTcs.TrySetResult(Context.ConnectionId);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ExecuteAsync_NullOrWhitespaceControlPlaneUrl_ExitsImmediately()
    {
        var registry = new SiteProfileStateRegistry();
        var logMock = new Mock<IMLog<SiteProfileHotReloadClient>>();

        // With logger
        var client1 = new SiteProfileHotReloadClient(
            new SiteProfileHotReloadOptions { ControlPlaneUrl = "   " },
            registry,
            changeHandler: null,
            logger: logMock.Object);

        await client1.StartAsync(CancellationToken.None);
        await client1.ExecuteTask!;
        await client1.StopAsync(CancellationToken.None);

        logMock.Verify(l => l.Info(It.Is<string>(s => s.Contains("Hot-reload disabled"))), Times.Once);

        // Without logger (null branch)
        var client2 = new SiteProfileHotReloadClient(
            new SiteProfileHotReloadOptions { ControlPlaneUrl = null },
            registry);

        await client2.StartAsync(CancellationToken.None);
        await client2.ExecuteTask!;
        await client2.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_ConnectsToHub_SubscribesAndProcessesChangeEvents()
    {
        var subscribedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCalledTcs = new TaskCompletionSource<SiteProfileChangeEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(subscribedTcs);
        builder.Services.AddSignalR();

        await using var app = builder.Build();
        app.MapHub<TestSiteProfileHub>("/hubs/site-profile-changes");
        await app.StartAsync();

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        string baseUrl = addresses.First();

        var registry = new SiteProfileStateRegistry();
        var changeHandlerMock = new Mock<ISiteProfileChangeHandler>();
        changeHandlerMock
            .Setup(h => h.OnSiteProfileChangedAsync(It.IsAny<SiteProfileChangeEvent>(), It.IsAny<CancellationToken>()))
            .Callback<SiteProfileChangeEvent, CancellationToken>((evt, _) => handlerCalledTcs.TrySetResult(evt))
            .Returns(Task.CompletedTask);

        var logMock = new Mock<IMLog<SiteProfileHotReloadClient>>();

        // Base URL without suffix + changeHandler + logger
        var client = new SiteProfileHotReloadClient(
            new SiteProfileHotReloadOptions
            {
                ControlPlaneUrl = baseUrl + "/",
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            },
            registry,
            changeHandlerMock.Object,
            logMock.Object);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.StartAsync(cts.Token);

        // Wait for Subscribe call
        string connId = await subscribedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        connId.Should().NotBeNullOrEmpty();

        // Push event from server hub
        var hubContext = app.Services.GetRequiredService<IHubContext<TestSiteProfileHub>>();
        await hubContext.Clients.Client(connId).SendAsync("SiteProfileChanged", new SiteProfileChangeEvent("TCI", false));

        var received = await handlerCalledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        received.SiteId.Should().Be("TCI");
        received.IsEnabled.Should().BeFalse();
        registry.IsSiteEnabled("TCI").Should().BeFalse();

        await client.StopAsync(CancellationToken.None);
        await app.StopAsync();
    }

    [Fact]
    public async Task ExecuteAsync_FullHubUrlWithAccessTokenAndNullHandler_HandlesEventsAndServerClose()
    {
        var subscribedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(subscribedTcs);
        builder.Services.AddSignalR();

        await using var app = builder.Build();
        app.MapHub<TestSiteProfileHub>("/hubs/site-profile-changes");
        await app.StartAsync();

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        string fullHubUrl = addresses.First().TrimEnd('/') + "/hubs/site-profile-changes";

        var registry = new SiteProfileStateRegistry();
        bool tokenRequested = false;

        var client = new SiteProfileHotReloadClient(
            new SiteProfileHotReloadOptions
            {
                ControlPlaneUrl = fullHubUrl,
                AccessTokenFactory = () =>
                {
                    tokenRequested = true;
                    return Task.FromResult<string?>("fake-jwt");
                },
                ReconnectDelay = TimeSpan.Zero
            },
            registry,
            changeHandler: null,
            logger: null);

        await client.StartAsync(CancellationToken.None);

        string connId = await subscribedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        tokenRequested.Should().BeTrue();

        var hubContext = app.Services.GetRequiredService<IHubContext<TestSiteProfileHub>>();
        await hubContext.Clients.Client(connId).SendAsync("SiteProfileChanged", new SiteProfileChangeEvent("SG01", true));

        // Poll briefly for registry update
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (registry.IsSiteEnabled("SG01") is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        registry.IsSiteEnabled("SG01").Should().BeTrue();

        // Stop client cleanly
        await client.StopAsync(CancellationToken.None);
        await app.StopAsync();
    }

    [Fact]
    public async Task ExecuteAsync_UnreachableHub_RetriesWithDelayAndZeroDelayThenStopsOnCancellation()
    {
        var registry = new SiteProfileStateRegistry();
        var logMock = new Mock<IMLog<SiteProfileHotReloadClient>>();
        int warnCount = 0;
        var retriedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        logMock
            .Setup(l => l.Warn(It.IsAny<string>(), It.IsAny<object?[]>()))
            .Callback(() =>
            {
                if (Interlocked.Increment(ref warnCount) >= 1)
                {
                    retriedTcs.TrySetResult();
                }
            });

        // 1. Positive ReconnectDelay
        var client1 = new SiteProfileHotReloadClient(
            new SiteProfileHotReloadOptions
            {
                ControlPlaneUrl = "http://127.0.0.1:1",
                ReconnectDelay = TimeSpan.FromMilliseconds(20)
            },
            registry,
            logger: logMock.Object);

        await client1.StartAsync(CancellationToken.None);
        await retriedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client1.StopAsync(CancellationToken.None);

        warnCount.Should().BeGreaterOrEqualTo(1);

        // 2. Zero ReconnectDelay
        var retriedZeroTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logMock2 = new Mock<IMLog<SiteProfileHotReloadClient>>();
        logMock2
            .Setup(l => l.Warn(It.IsAny<string>(), It.IsAny<object?[]>()))
            .Callback(() => retriedZeroTcs.TrySetResult());

        var client2 = new SiteProfileHotReloadClient(
            new SiteProfileHotReloadOptions
            {
                ControlPlaneUrl = "http://127.0.0.1:1",
                ReconnectDelay = TimeSpan.Zero
            },
            registry,
            logger: logMock2.Object);

        await client2.StartAsync(CancellationToken.None);
        await retriedZeroTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client2.StopAsync(CancellationToken.None);
    }
}
