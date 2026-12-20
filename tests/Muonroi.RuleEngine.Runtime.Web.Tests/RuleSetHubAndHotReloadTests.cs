using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.Ecosystem;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.RuleEngine.Runtime.Web.Extensions;
using Muonroi.RuleEngine.Runtime.Web.HotReload;
using Muonroi.RuleEngine.Runtime.Web.Hubs;
using Muonroi.RuleEngine.Runtime.Web.Services;

namespace Muonroi.RuleEngine.Runtime.Web.Tests;

public sealed class RuleSetHubAndHotReloadTests
{
    private sealed class AlwaysAdminHubAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            Claim[] claims =
            [
                new(ClaimTypes.Name, "hot-reload-client"),
                new(ClaimTypes.Role, "cp.admin")
            ];
            ClaimsIdentity identity = new(claims, "HubTest");
            AuthenticationTicket ticket = new(new ClaimsPrincipal(identity), "HubTest");
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private static (RuleSetChangeHub Hub, Mock<IGroupManager> Groups) CreateHub(ClaimsPrincipal? user)
    {
        Mock<HubCallerContext> context = new();
        context.SetupGet(c => c.ConnectionId).Returns("conn-1");
        context.SetupGet(c => c.User).Returns(user);

        Mock<IGroupManager> groups = new();
        groups.Setup(g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        groups.Setup(g => g.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        RuleSetChangeHub hub = new()
        {
            Context = context.Object,
            Groups = groups.Object
        };
        return (hub, groups);
    }

    [Fact]
    public void RuleSetChangeHub_BuildTenantGroup_ShouldTrimAndLowercase()
    {
        RuleSetChangeHub.BuildTenantGroup("  Tenant-ABC ").Should().Be("tenant:tenant-abc");
        RuleSetChangeHub.AllTenantsGroup.Should().Be("all-tenants");
    }

    [Fact]
    public async Task RuleSetChangeHub_JoinAllTenantsGroup_ShouldAddCallerToAllTenantsGroup()
    {
        (RuleSetChangeHub hub, Mock<IGroupManager> groups) = CreateHub(null);

        await hub.JoinAllTenantsGroup();

        groups.Verify(g => g.AddToGroupAsync("conn-1", "all-tenants", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RuleSetChangeHub_JoinAndLeaveTenantGroup_ShouldValidateTenantIdAndAuthorization()
    {
        // 1. Blank tenantId -> HubException
        (RuleSetChangeHub hubBlank, _) = CreateHub(null);
        Func<Task> blankJoin = () => hubBlank.JoinTenantGroup("  ");
        Func<Task> blankLeave = () => hubBlank.LeaveTenantGroup("");
        await blankJoin.Should().ThrowAsync<HubException>().WithMessage("*tenantId is required*");
        await blankLeave.Should().ThrowAsync<HubException>().WithMessage("*tenantId is required*");

        // 2. Null user & unauthenticated user -> HubException
        Func<Task> nullUserJoin = () => hubBlank.JoinTenantGroup("t1");
        await nullUserJoin.Should().ThrowAsync<HubException>().WithMessage("*Not authorized*");

        ClaimsPrincipal unauthUser = new(new ClaimsIdentity());
        (RuleSetChangeHub hubUnauth, _) = CreateHub(unauthUser);
        Func<Task> unauthLeave = () => hubUnauth.LeaveTenantGroup("t1");
        await unauthLeave.Should().ThrowAsync<HubException>().WithMessage("*Not authorized*");

        // 3. Role cp.admin -> allowed
        ClaimsPrincipal adminUser = new(new ClaimsIdentity([new Claim(ClaimTypes.Role, "cp.admin")], "Test"));
        (RuleSetChangeHub hubAdmin, Mock<IGroupManager> groupsAdmin) = CreateHub(adminUser);
        await hubAdmin.JoinTenantGroup("T1");
        await hubAdmin.LeaveTenantGroup("T1");
        groupsAdmin.Verify(g => g.AddToGroupAsync("conn-1", "tenant:t1", It.IsAny<CancellationToken>()), Times.Once);
        groupsAdmin.Verify(g => g.RemoveFromGroupAsync("conn-1", "tenant:t1", It.IsAny<CancellationToken>()), Times.Once);

        // 4. Role cp.approver -> allowed
        ClaimsPrincipal approverUser = new(new ClaimsIdentity([new Claim(ClaimTypes.Role, "cp.approver")], "Test"));
        (RuleSetChangeHub hubApprover, Mock<IGroupManager> groupsApprover) = CreateHub(approverUser);
        await hubApprover.JoinTenantGroup("T2");
        groupsApprover.Verify(g => g.AddToGroupAsync("conn-1", "tenant:t2", It.IsAny<CancellationToken>()), Times.Once);

        // 5. Permission claim cp.admin and cp.approver -> allowed
        ClaimsPrincipal permAdmin = new(new ClaimsIdentity([new Claim(ClaimConstants.Permission, "cp.admin")], "Test"));
        (RuleSetChangeHub hubPerm1, Mock<IGroupManager> gPerm1) = CreateHub(permAdmin);
        await hubPerm1.JoinTenantGroup("T3");
        gPerm1.Verify(g => g.AddToGroupAsync("conn-1", "tenant:t3", It.IsAny<CancellationToken>()), Times.Once);

        ClaimsPrincipal permApprover = new(new ClaimsIdentity([new Claim(ClaimConstants.Permission, "cp.approver")], "Test"));
        (RuleSetChangeHub hubPerm2, Mock<IGroupManager> gPerm2) = CreateHub(permApprover);
        await hubPerm2.JoinTenantGroup("T4");
        gPerm2.Verify(g => g.AddToGroupAsync("conn-1", "tenant:t4", It.IsAny<CancellationToken>()), Times.Once);

        // 6. TenantId claim matching -> allowed; mismatching or blank -> denied
        ClaimsPrincipal tenantUser = new(new ClaimsIdentity([new Claim(ClaimConstants.TenantId, " tenant-match ")], "Test"));
        (RuleSetChangeHub hubTenant, Mock<IGroupManager> gTenant) = CreateHub(tenantUser);
        await hubTenant.JoinTenantGroup("TENANT-MATCH");
        gTenant.Verify(g => g.AddToGroupAsync("conn-1", "tenant:tenant-match", It.IsAny<CancellationToken>()), Times.Once);

        Func<Task> wrongTenant = () => hubTenant.JoinTenantGroup("other-tenant");
        await wrongTenant.Should().ThrowAsync<HubException>();

        ClaimsPrincipal noTenantClaimUser = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "u1")], "Test"));
        (RuleSetChangeHub hubNoTenant, _) = CreateHub(noTenantClaimUser);
        Func<Task> missingTenant = () => hubNoTenant.JoinTenantGroup("t1");
        await missingTenant.Should().ThrowAsync<HubException>();
    }

    [Fact]
    public async Task RuleSetHubNotifier_CoversMultiTenantSingleTenantFallbackErrorAndLifecycle()
    {
        Func<RuleSetChangeEvent, Task>? handler = null;
        Mock<IDisposable> subscription = new();
        Mock<IRuleSetChangeNotifier> changeNotifier = new();
        changeNotifier.Setup(n => n.Subscribe(It.IsAny<Func<RuleSetChangeEvent, Task>>()))
            .Callback<Func<RuleSetChangeEvent, Task>>(cb => handler = cb)
            .Returns(subscription.Object);

        Mock<IClientProxy> allProxy = new();
        Mock<IClientProxy> tenantProxy = new();
        Mock<IClientProxy> allTenantsProxy = new();

        Mock<IHubClients> hubClients = new();
        hubClients.SetupGet(c => c.All).Returns(allProxy.Object);
        hubClients.Setup(c => c.Group("tenant:t1")).Returns(tenantProxy.Object);
        hubClients.Setup(c => c.Group(RuleSetChangeHub.AllTenantsGroup)).Returns(allTenantsProxy.Object);

        Mock<IHubContext<RuleSetChangeHub>> hubContext = new();
        hubContext.SetupGet(h => h.Clients).Returns(hubClients.Object);

        Mock<IMLog<RuleSetHubNotifier>> logger = new();
        Mock<IMEcosystemRegistry> eco = new();
        eco.Setup(e => e.Has(MCapability.MultiTenant)).Returns(true);

        RuleSetHubNotifier notifier = new(changeNotifier.Object, hubContext.Object, logger.Object, eco.Object);
        await notifier.StartAsync(CancellationToken.None);
        handler.Should().NotBeNull();

        // 1. Multi-tenant with TenantId -> routes to tenant group + all-tenants group
        RuleSetChangeEvent evt = new("t1", "Flow1", RuleSetChangeTypes.Saved, 1, DateTimeOffset.UtcNow);
        await handler!(evt);
        tenantProxy.Verify(p => p.SendCoreAsync("RuleSetChanged", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
        allTenantsProxy.Verify(p => p.SendCoreAsync("RuleSetChanged", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);

        // 2. Multi-tenant with blank TenantId -> falls back to Clients.All
        RuleSetChangeEvent blankTenantEvt = new("  ", "Flow1", RuleSetChangeTypes.Saved, 1, DateTimeOffset.UtcNow);
        await handler(blankTenantEvt);
        allProxy.Verify(p => p.SendCoreAsync("RuleSetChanged", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);

        // 3. Multi-tenant disabled -> falls back to Clients.All
        eco.Setup(e => e.Has(MCapability.MultiTenant)).Returns(false);
        await handler(evt);
        allProxy.Verify(p => p.SendCoreAsync("RuleSetChanged", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        // 4. Send throws -> caught and logged as warning
        allProxy.Setup(p => p.SendCoreAsync("RuleSetChanged", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("hub down"));
        await handler(evt);
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

        // 5. StopAsync (twice to cover null subscription branch) + Dispose
        await notifier.StopAsync(CancellationToken.None);
        await notifier.StopAsync(CancellationToken.None);
        notifier.Dispose();
        subscription.Verify(s => s.Dispose(), Times.Once);

        // 6. Null ecosystemRegistry + Dispose before Stop
        RuleSetHubNotifier singleTenantNotifier = new(changeNotifier.Object, hubContext.Object, logger.Object, ecosystemRegistry: null);
        await singleTenantNotifier.StartAsync(CancellationToken.None);
        singleTenantNotifier.Dispose();
        subscription.Verify(s => s.Dispose(), Times.Exactly(2));
    }

    [Fact]
    public void RuleSetHotReloadExtensions_AndOptions_ShouldValidateAndRegisterServices()
    {
        Action nullServices = () => ((IServiceCollection)null!).AddRuleSetHotReload(_ => { });
        Action nullConfigure = () => new ServiceCollection().AddRuleSetHotReload(null!);
        nullServices.Should().Throw<MArgumentException>();
        nullConfigure.Should().Throw<MArgumentException>();

        RuleSetHotReloadOptions defaultOpts = new();
        defaultOpts.ReconnectDelay.Should().Be(TimeSpan.FromSeconds(10));

        ServiceCollection services = new();
        services.AddSingleton(new Mock<IRuleSetChangeHandlerClient>().Object);
        services.AddRuleSetHotReload(opts =>
        {
            opts.ControlPlaneUrl = "https://cp.local";
            opts.TenantId = "t1";
            opts.SubscribeAllTenants = true;
            opts.AccessTokenFactory = () => Task.FromResult<string?>("tok");
            opts.ReconnectDelay = TimeSpan.FromSeconds(3);
        });

        ServiceProvider sp = services.BuildServiceProvider();
        RuleSetHotReloadOptions resolved = sp.GetRequiredService<RuleSetHotReloadOptions>();
        resolved.ControlPlaneUrl.Should().Be("https://cp.local");
        resolved.TenantId.Should().Be("t1");
        resolved.SubscribeAllTenants.Should().BeTrue();
        resolved.AccessTokenFactory.Should().NotBeNull();
        resolved.ReconnectDelay.Should().Be(TimeSpan.FromSeconds(3));
        sp.GetServices<IHostedService>().Should().ContainSingle(s => s is RuleSetHotReloadClient);
    }

    [Fact]
    public async Task RuleSetHotReloadClient_WhenUrlNotConfigured_ShouldExitImmediately()
    {
        Mock<IRuleSetChangeHandlerClient> handler = new();
        Mock<IMLog<RuleSetHotReloadClient>> logger = new();

        RuleSetHotReloadClient clientWithLogger = new(new RuleSetHotReloadOptions { ControlPlaneUrl = "  " }, handler.Object, logger.Object);
        await clientWithLogger.StartAsync(CancellationToken.None);
        if (clientWithLogger.ExecuteTask is not null)
        {
            await clientWithLogger.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await clientWithLogger.StopAsync(CancellationToken.None);
        logger.Verify(l => l.Info(It.IsAny<string>(), It.IsAny<object?[]>()), Times.Once);

        RuleSetHotReloadClient clientNoLogger = new(new RuleSetHotReloadOptions { ControlPlaneUrl = null }, handler.Object, logger: null);
        await clientNoLogger.StartAsync(CancellationToken.None);
        if (clientNoLogger.ExecuteTask is not null)
        {
            await clientNoLogger.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await clientNoLogger.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RuleSetHotReloadClient_WithLiveEphemeralSignalRHub_ReceivesEventsInAllModesAndHandlesClose()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("HubTest")
            .AddScheme<AuthenticationSchemeOptions, AlwaysAdminHubAuthHandler>("HubTest", null);
        builder.Services.AddAuthorization();
        builder.Services.AddSignalR();

        await using WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<RuleSetChangeHub>("/hubs/ruleset-changes");
        await app.StartAsync();

        IServer server = app.Services.GetRequiredService<IServer>();
        string baseUrl = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
        IHubContext<RuleSetChangeHub> hubContext = app.Services.GetRequiredService<IHubContext<RuleSetChangeHub>>();

        // 1. SubscribeAllTenants = true, base URL without /hubs/ruleset-changes, with AccessTokenFactory
        TaskCompletionSource<RuleSetChangeEvent> receivedAll = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IRuleSetChangeHandlerClient> handlerAll = new();
        handlerAll.Setup(h => h.OnRuleSetChangedAsync(It.IsAny<RuleSetChangeEvent>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetChangeEvent, CancellationToken>((e, _) => receivedAll.TrySetResult(e))
            .Returns(Task.CompletedTask);

        Mock<IMLog<RuleSetHotReloadClient>> logger = new();
        TaskCompletionSource connectedAll = new(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.Setup(l => l.Info(It.Is<string>(s => s.Contains("Connected")), It.IsAny<object[]>()))
            .Callback(() => connectedAll.TrySetResult());

        RuleSetHotReloadClient clientAll = new(
            new RuleSetHotReloadOptions
            {
                ControlPlaneUrl = baseUrl + "/",
                SubscribeAllTenants = true,
                AccessTokenFactory = () => Task.FromResult<string?>("bearer-token"),
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            },
            handlerAll.Object,
            logger.Object);

        await clientAll.StartAsync(CancellationToken.None);
        await connectedAll.Task.WaitAsync(TimeSpan.FromSeconds(10));

        RuleSetChangeEvent sentEvent = new("t-all", "FlowAll", RuleSetChangeTypes.Activated, 2, DateTimeOffset.UtcNow);
        await hubContext.Clients.Group(RuleSetChangeHub.AllTenantsGroup).SendAsync("RuleSetChanged", sentEvent);

        RuleSetChangeEvent gotAll = await receivedAll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        gotAll.WorkflowName.Should().Be("FlowAll");
        await clientAll.StopAsync(CancellationToken.None);

        // 2. Single-tenant mode with full hub URL (/hubs/ruleset-changes)
        TaskCompletionSource<RuleSetChangeEvent> receivedTenant = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IRuleSetChangeHandlerClient> handlerTenant = new();
        handlerTenant.Setup(h => h.OnRuleSetChangedAsync(It.IsAny<RuleSetChangeEvent>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetChangeEvent, CancellationToken>((e, _) => receivedTenant.TrySetResult(e))
            .Returns(Task.CompletedTask);

        TaskCompletionSource connectedTenant = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IMLog<RuleSetHotReloadClient>> loggerTenant = new();
        loggerTenant.Setup(l => l.Info(It.Is<string>(s => s.Contains("Connected")), It.IsAny<object[]>()))
            .Callback(() => connectedTenant.TrySetResult());

        RuleSetHotReloadClient clientTenant = new(
            new RuleSetHotReloadOptions
            {
                ControlPlaneUrl = $"{baseUrl}/hubs/ruleset-changes",
                SubscribeAllTenants = false,
                TenantId = "tenant-99",
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            },
            handlerTenant.Object,
            loggerTenant.Object);

        await clientTenant.StartAsync(CancellationToken.None);
        await connectedTenant.Task.WaitAsync(TimeSpan.FromSeconds(10));

        RuleSetChangeEvent tenantEvent = new("tenant-99", "FlowTenant", RuleSetChangeTypes.Saved, 1, DateTimeOffset.UtcNow);
        await hubContext.Clients.Group(RuleSetChangeHub.BuildTenantGroup("tenant-99")).SendAsync("RuleSetChanged", tenantEvent);

        RuleSetChangeEvent gotTenant = await receivedTenant.Task.WaitAsync(TimeSpan.FromSeconds(5));
        gotTenant.TenantId.Should().Be("tenant-99");
        await clientTenant.StopAsync(CancellationToken.None);

        // 3. Neither SubscribeAllTenants nor TenantId set
        TaskCompletionSource connectedNone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IMLog<RuleSetHotReloadClient>> loggerNone = new();
        loggerNone.Setup(l => l.Info(It.Is<string>(s => s.Contains("Connected")), It.IsAny<object[]>()))
            .Callback(() => connectedNone.TrySetResult());

        RuleSetHotReloadClient clientNone = new(
            new RuleSetHotReloadOptions
            {
                ControlPlaneUrl = baseUrl,
                SubscribeAllTenants = false,
                TenantId = null,
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            },
            new Mock<IRuleSetChangeHandlerClient>().Object,
            loggerNone.Object);

        await clientNone.StartAsync(CancellationToken.None);
        await connectedNone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await clientNone.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RuleSetHotReloadClient_WhenConnectionFails_ShouldLogWarningAndRetryWithZeroAndPositiveDelay()
    {
        // Reserve and immediately release a port so nothing is listening on it
        int unusedPort;
        using (TcpListener listener = new(IPAddress.Loopback, 0))
        {
            listener.Start();
            unusedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        string deadUrl = $"http://127.0.0.1:{unusedPort}";

        // Positive ReconnectDelay
        TaskCompletionSource warnHit1 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IMLog<RuleSetHotReloadClient>> logger1 = new();
        logger1.Setup(l => l.Warn(It.IsAny<string>(), It.IsAny<object[]>()))
            .Callback(() => warnHit1.TrySetResult());

        RuleSetHotReloadClient client1 = new(
            new RuleSetHotReloadOptions
            {
                ControlPlaneUrl = deadUrl,
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            },
            new Mock<IRuleSetChangeHandlerClient>().Object,
            logger1.Object);

        await client1.StartAsync(CancellationToken.None);
        await warnHit1.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await client1.StopAsync(CancellationToken.None);

        // Zero ReconnectDelay
        TaskCompletionSource warnHit2 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IMLog<RuleSetHotReloadClient>> logger2 = new();
        logger2.Setup(l => l.Warn(It.IsAny<string>(), It.IsAny<object[]>()))
            .Callback(() => warnHit2.TrySetResult());

        RuleSetHotReloadClient client2 = new(
            new RuleSetHotReloadOptions
            {
                ControlPlaneUrl = deadUrl,
                ReconnectDelay = TimeSpan.Zero
            },
            new Mock<IRuleSetChangeHandlerClient>().Object,
            logger2.Object);

        await client2.StartAsync(CancellationToken.None);
        await warnHit2.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await client2.StopAsync(CancellationToken.None);
    }
}
