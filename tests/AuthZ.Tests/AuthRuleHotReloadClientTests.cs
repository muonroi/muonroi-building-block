using System.Collections.Concurrent;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions;
using NSubstitute;

namespace Muonroi.AuthZ.Tests;

public class AuthRuleHotReloadClientTests
{
    [Fact]
    public void AuthRuleHotReloadOptions_HasExpectedDefaultsAndSupportsAccessTokenFactory()
    {
        AuthRuleHotReloadOptions options = new();

        options.ControlPlaneUrl.Should().BeNull();
        options.TenantId.Should().BeNull();
        options.AccessTokenFactory.Should().BeNull();
        options.ReconnectDelay.Should().Be(TimeSpan.FromSeconds(10));

        Func<Task<string?>> factory = () => Task.FromResult<string?>("token-123");
        options.AccessTokenFactory = factory;
        options.AccessTokenFactory.Should().BeSameAs(factory);
    }

    [Fact]
    public async Task StartAsync_WhenControlPlaneUrlMissing_LogsInfoAndCompletes()
    {
        IMLog<AuthRuleHotReloadClient> logger = Substitute.For<IMLog<AuthRuleHotReloadClient>>();
        IAuthRuleChangeHandler handler = Substitute.For<IAuthRuleChangeHandler>();
        AuthRuleHotReloadClient client = new(
            new AuthRuleHotReloadOptions { ControlPlaneUrl = "   " },
            handler,
            new TestTenantContext(),
            logger);

        await client.StartAsync(CancellationToken.None);
        if (client.ExecuteTask is not null)
        {
            await client.ExecuteTask;
        }
        await client.StopAsync(CancellationToken.None);

        logger.Received(1).Info("[AuthZ] Hot-reload disabled - ControlPlaneUrl not configured.");
        await handler.DidNotReceiveWithAnyArgs().OnAuthRuleChangedAsync(default, default);
    }

    [Fact]
    public async Task ExecuteAsync_WithBaseUrlExplicitTenantAndTokenFactory_SubscribesAndForwardsAuthRuleChanged()
    {
        await using TestHubHost host = await TestHubHost.StartAsync();

        TaskCompletionSource<Guid> receivedRuleSet = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IAuthRuleChangeHandler handler = Substitute.For<IAuthRuleChangeHandler>();
        handler.OnAuthRuleChangedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                receivedRuleSet.TrySetResult(callInfo.Arg<Guid>());
                return Task.CompletedTask;
            });

        bool tokenFactoryCalled = false;
        IMLog<AuthRuleHotReloadClient> logger = Substitute.For<IMLog<AuthRuleHotReloadClient>>();
        AuthRuleHotReloadClient client = new(
            new AuthRuleHotReloadOptions
            {
                ControlPlaneUrl = host.BaseUrl + "/",
                TenantId = "tenant-explicit",
                AccessTokenFactory = () =>
                {
                    tokenFactoryCalled = true;
                    return Task.FromResult<string?>("bearer-test-token");
                },
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            },
            handler,
            new TestTenantContext { TenantId = "tenant-ambient" },
            logger);

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        await client.StartAsync(cts.Token);

        string subscribedTenant = await host.State.FirstSubscription.Task.WaitAsync(TimeSpan.FromSeconds(5));
        subscribedTenant.Should().Be("tenant-explicit");
        tokenFactoryCalled.Should().BeTrue();
        host.State.CapturedAuthHeaders.Should().Contain(h => h == "Bearer bearer-test-token");

        Guid expectedRuleSetId = Guid.NewGuid();
        await host.HubContext.Clients.Group("tenant-explicit").SendAsync("AuthRuleChanged", expectedRuleSetId, cts.Token);

        Guid receivedId = await receivedRuleSet.Task.WaitAsync(TimeSpan.FromSeconds(5));
        receivedId.Should().Be(expectedRuleSetId);

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_WithFullHubUrlAndAmbientTenant_FallsBackToTenantContext()
    {
        await using TestHubHost host = await TestHubHost.StartAsync();

        AuthRuleHotReloadClient client = new(
            new AuthRuleHotReloadOptions
            {
                ControlPlaneUrl = $"{host.BaseUrl}/hubs/auth-rule-changes",
                TenantId = null,
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            },
            Substitute.For<IAuthRuleChangeHandler>(),
            new TestTenantContext { TenantId = "tenant-from-context" },
            Substitute.For<IMLog<AuthRuleHotReloadClient>>());

        await client.StartAsync(CancellationToken.None);

        string subscribedTenant = await host.State.FirstSubscription.Task.WaitAsync(TimeSpan.FromSeconds(5));
        subscribedTenant.Should().Be("tenant-from-context");

        await client.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_WhenNoTenantIdAvailable_SkipsSubscribeAndLogsWarning()
    {
        await using TestHubHost host = await TestHubHost.StartAsync();

        TaskCompletionSource warningLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IMLog<AuthRuleHotReloadClient> logger = Substitute.For<IMLog<AuthRuleHotReloadClient>>();
        logger.When(l => l.Warn(Arg.Any<string>(), Arg.Any<object?[]>()))
            .Do(_ => warningLogged.TrySetResult());

        AuthRuleHotReloadClient client = new(
            new AuthRuleHotReloadOptions
            {
                ControlPlaneUrl = host.BaseUrl,
                TenantId = null,
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            },
            Substitute.For<IAuthRuleChangeHandler>(),
            new TestTenantContext { TenantId = null },
            logger);

        await client.StartAsync(CancellationToken.None);

        await warningLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.State.SubscribedTenants.Should().BeEmpty();

        await client.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public async Task ExecuteAsync_WhenHubUnreachable_LogsWarningAndExitsCleanlyOnStop(int reconnectDelayMs)
    {
        int unusedPort = GetUnusedPort();
        TaskCompletionSource warningLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IMLog<AuthRuleHotReloadClient> logger = Substitute.For<IMLog<AuthRuleHotReloadClient>>();
        logger.When(l => l.Warn(Arg.Any<string>(), Arg.Any<object?[]>()))
            .Do(_ => warningLogged.TrySetResult());

        AuthRuleHotReloadClient client = new(
            new AuthRuleHotReloadOptions
            {
                ControlPlaneUrl = $"http://127.0.0.1:{unusedPort}",
                TenantId = "tenant-retry",
                ReconnectDelay = TimeSpan.FromMilliseconds(reconnectDelayMs)
            },
            Substitute.For<IAuthRuleChangeHandler>(),
            new TestTenantContext(),
            logger);

        await client.StartAsync(CancellationToken.None);
        await warningLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.StopAsync(CancellationToken.None);

        logger.Received().Warn(
            "[AuthZ] Hot-reload connection failed: {Message}. Retrying in {DelaySeconds}s.",
            Arg.Any<object?[]>());
    }

    private static int GetUnusedPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class TestTenantContext : ITenantContext
    {
        public string? TenantId { get; set; }
        public string? Language { get; set; }
        public bool AllowCrossTenantAccess { get; set; }
    }

    private sealed class TestHubState
    {
        public ConcurrentBag<string> SubscribedTenants { get; } = [];
        public ConcurrentBag<string> CapturedAuthHeaders { get; } = [];
        public TaskCompletionSource<string> FirstSubscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TestAuthRuleHub(TestHubState state) : Hub
    {
        public override Task OnConnectedAsync()
        {
            string? authHeader = Context.GetHttpContext()?.Request.Headers.Authorization.ToString();
            if (!string.IsNullOrEmpty(authHeader))
            {
                state.CapturedAuthHeaders.Add(authHeader);
            }

            return base.OnConnectedAsync();
        }

        public async Task Subscribe(string tenantId)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, tenantId);
            state.SubscribedTenants.Add(tenantId);
            state.FirstSubscription.TrySetResult(tenantId);
        }
    }

    private sealed class TestHubHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private TestHubHost(WebApplication app, string baseUrl, TestHubState state)
        {
            _app = app;
            BaseUrl = baseUrl;
            State = state;
            HubContext = app.Services.GetRequiredService<IHubContext<TestAuthRuleHub>>();
        }

        public string BaseUrl { get; }
        public TestHubState State { get; }
        public IHubContext<TestAuthRuleHub> HubContext { get; }

        public static async Task<TestHubHost> StartAsync()
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            TestHubState state = new();
            builder.Services.AddSingleton(state);
            builder.Services.AddSignalR();

            WebApplication app = builder.Build();
            app.MapHub<TestAuthRuleHub>("/hubs/auth-rule-changes");

            await app.StartAsync();

            IServerAddressesFeature addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!;

            return new TestHubHost(app, addresses.Addresses.First(), state);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
