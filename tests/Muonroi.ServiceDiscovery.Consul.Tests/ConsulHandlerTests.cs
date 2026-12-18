using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions;

namespace Muonroi.ServiceDiscovery.Consul.Tests;

public class ConsulHandlerTests
{
    private sealed class LogSink
    {
        public List<string> Warnings { get; } = [];
    }

    private sealed class NoOpScope : IMLogContextScope
    {
        public void Dispose()
        {
        }
    }

    private sealed class FakeMLog<T>(LogSink sink) : IMLog<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => new NoOpScope();
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }

        public IMLogContextScope BeginProperty(string key, object? value) => new NoOpScope();
        public void Info(string messageTemplate, params object?[] args) { }
        public void Warn(string messageTemplate, params object?[] args) => sink.Warnings.Add(messageTemplate);
        public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
        public void Debug(string messageTemplate, params object?[] args) { }
        public void InfoTrace(string messageTemplate, params object?[] args) { }
        public void InfoContext(string message, object? request = null, object? result = null,
            string memberName = "", string filePath = "", int lineNumber = 0) { }
        public void ErrorContext(Exception ex, string message, object? request = null,
            string memberName = "", string filePath = "", int lineNumber = 0) { }
        public void Audit(string action, string objectType, string objectId, bool isSuccess = true,
            string? previousStatus = null, string? newStatus = null, object? extraData = null,
            string memberName = "", string filePath = "", int lineNumber = 0) { }
    }

    private static IWebHostEnvironment CreateEnvironment(string environmentName = "Production")
    {
        Mock<IWebHostEnvironment> envMock = new();
        envMock.Setup(x => x.EnvironmentName).Returns(environmentName);
        return envMock.Object;
    }

    private static (IApplicationBuilder App, LogSink Sink, Mock<IAgentEndpoint> AgentMock, CancellationTokenSource StoppingCts)
        CreateApp(
            ConsulConfigs? configs,
            bool registerConsulClient = true,
            bool addServerAddressesFeature = false,
            params string[] serverAddresses)
    {
        LogSink sink = new();
        ServiceCollection services = new();
        services.AddSingleton(sink);
        services.AddSingleton(typeof(IMLog<>), typeof(FakeMLog<>));

        if (configs is not null)
        {
            services.AddSingleton(configs);
        }

        Mock<IAgentEndpoint> agentMock = new();
        agentMock
            .Setup(a => a.ServiceDeregister(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WriteResult());
        agentMock
            .Setup(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()))
            .ReturnsAsync(new WriteResult());

        if (registerConsulClient)
        {
            Mock<IConsulClient> clientMock = new();
            clientMock.Setup(c => c.Agent).Returns(agentMock.Object);
            services.AddSingleton(clientMock.Object);
        }

        CancellationTokenSource stoppingCts = new();
        Mock<IHostApplicationLifetime> lifetimeMock = new();
        lifetimeMock.Setup(l => l.ApplicationStopping).Returns(stoppingCts.Token);
        services.AddSingleton(lifetimeMock.Object);

        ServiceProvider provider = services.BuildServiceProvider();

        FeatureCollection features = new();
        if (addServerAddressesFeature)
        {
            ServerAddressesFeature addressesFeature = new();
            foreach (string addr in serverAddresses)
            {
                addressesFeature.Addresses.Add(addr);
            }

            features.Set<IServerAddressesFeature>(addressesFeature);
        }

        ApplicationBuilder app = new(provider, features);
        return (app, sink, agentMock, stoppingCts);
    }

    [Fact]
    public void AddServiceDiscovery_UseDiscoveryFalse_Should_Not_Register_ConsulClient()
    {
        ServiceCollection services = new();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConsulConfigs:Enable"] = "true",
                ["ConsulConfigs:UseDiscovery"] = "false",
                ["ConsulConfigs:ServiceName"] = "orders-api",
                ["ConsulConfigs:ConsulAddress"] = "http://localhost:8500"
            })
            .Build();

        services.AddServiceDiscovery(config, CreateEnvironment("Production"));
        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetService<ConsulConfigs>().Should().NotBeNull();
        provider.GetService<IConsulClient>().Should().BeNull();
    }

    [Fact]
    public void AddServiceDiscovery_Missing_ConsulAddress_Should_Not_Register_ConsulClient()
    {
        ServiceCollection services = new();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConsulConfigs:Enable"] = "true",
                ["ConsulConfigs:UseDiscovery"] = "true",
                ["ConsulConfigs:ServiceName"] = "orders-api"
            })
            .Build();

        services.AddServiceDiscovery(config, CreateEnvironment("Production"));
        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetService<ConsulConfigs>().Should().NotBeNull();
        provider.GetService<IConsulClient>().Should().BeNull();
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_NullConsulConfigs_Should_ReturnAppWithoutCallingConsul()
    {
        (IApplicationBuilder app, LogSink sink, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs: null);
        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            sink.Warnings.Should().BeEmpty();
            agentMock.Verify(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()), Times.Never);
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_EnableFalse_Should_ReturnAppEarly()
    {
        ConsulConfigs configs = new()
        {
            Enable = false,
            UseDiscovery = true,
            ServiceName = "svc",
            ConsulAddress = "http://localhost:8500"
        };

        (IApplicationBuilder app, LogSink sink, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs);
        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            sink.Warnings.Should().BeEmpty();
            agentMock.Verify(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()), Times.Never);
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_UseDiscoveryFalse_Should_ReturnAppEarly()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = false,
            ServiceName = "svc",
            ConsulAddress = "http://localhost:8500"
        };

        (IApplicationBuilder app, LogSink sink, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs);
        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            sink.Warnings.Should().BeEmpty();
            agentMock.Verify(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()), Times.Never);
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_DevelopmentEnvironment_Should_ReturnAppEarly()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "svc",
            ConsulAddress = "http://localhost:8500",
            ServiceAddress = "127.0.0.1",
            ServicePort = 5000
        };

        (IApplicationBuilder app, LogSink sink, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs);
        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Development"));

            result.Should().BeSameAs(app);
            sink.Warnings.Should().BeEmpty();
            agentMock.Verify(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()), Times.Never);
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_MissingServiceName_Should_LogWarningAndReturn()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "",
            ConsulAddress = "http://localhost:8500"
        };

        (IApplicationBuilder app, LogSink sink, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs);
        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            sink.Warnings.Should().ContainSingle(w => w.Contains("missing or incomplete"));
            agentMock.Verify(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()), Times.Never);
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_MissingConsulAddress_Should_LogWarningAndReturn()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "orders-api",
            ConsulAddress = null
        };

        (IApplicationBuilder app, LogSink sink, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs);
        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            sink.Warnings.Should().ContainSingle(w => w.Contains("missing or incomplete"));
            agentMock.Verify(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()), Times.Never);
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_NoConsulClientRegistered_Should_LogWarningAndReturn()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "orders-api",
            ConsulAddress = "http://localhost:8500",
            ServiceAddress = "10.0.0.1",
            ServicePort = 5000
        };

        (IApplicationBuilder app, LogSink sink, _, CancellationTokenSource cts) =
            CreateApp(configs, registerConsulClient: false);
        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            sink.Warnings.Should().ContainSingle(w => w.Contains("Consul client is not registered"));
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_ExplicitAddressAndPort_Should_RegisterAndDeregisterOnStop()
    {
        Dictionary<string, string> meta = new() { ["env"] = "prod", ["version"] = "2.0" };
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "orders-api",
            ConsulAddress = "http://localhost:8500",
            ServiceAddress = "10.0.0.5",
            ServicePort = 8080,
            ServiceMetadata = meta
        };

        (IApplicationBuilder app, LogSink sink, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs);

        AgentServiceRegistration? captured = null;
        agentMock
            .Setup(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()))
            .Callback<AgentServiceRegistration>(reg => captured = reg)
            .ReturnsAsync(new WriteResult());

        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            sink.Warnings.Should().BeEmpty();
            captured.Should().NotBeNull();
            captured!.ID.Should().StartWith("orders-api-");
            captured.Name.Should().Be("orders-api");
            captured.Address.Should().Be("10.0.0.5");
            captured.Port.Should().Be(8080);
            captured.Meta.Should().BeSameAs(meta);

            agentMock.Verify(a => a.ServiceDeregister(captured.ID, It.IsAny<CancellationToken>()), Times.Once);
            agentMock.Verify(a => a.ServiceRegister(captured), Times.Once);

            cts.Cancel();

            agentMock.Verify(a => a.ServiceDeregister(captured.ID, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_FallbackToServerAddressesFeature_Should_ExtractHostAndPort()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "billing-api",
            ConsulAddress = "http://localhost:8500",
            ServiceAddress = "   ",
            ServicePort = 0
        };

        (IApplicationBuilder app, _, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs, registerConsulClient: true, addServerAddressesFeature: true, "http://127.0.0.1:5055");

        AgentServiceRegistration? captured = null;
        agentMock
            .Setup(a => a.ServiceRegister(It.IsAny<AgentServiceRegistration>()))
            .Callback<AgentServiceRegistration>(reg => captured = reg)
            .ReturnsAsync(new WriteResult());

        using (cts)
        {
            IApplicationBuilder result = await app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            captured.Should().NotBeNull();
            captured!.Name.Should().Be("billing-api");
            captured.Address.Should().Be("127.0.0.1");
            captured.Port.Should().Be(5055);

            cts.Cancel();
            agentMock.Verify(a => a.ServiceDeregister(captured.ID, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_NoAddressAndNoServerFeature_Should_ThrowMConfigurationException()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "billing-api",
            ConsulAddress = "http://localhost:8500",
            ServiceAddress = null,
            ServicePort = 0
        };

        (IApplicationBuilder app, _, _, CancellationTokenSource cts) =
            CreateApp(configs, registerConsulClient: true, addServerAddressesFeature: false);
        using (cts)
        {
            Func<Task> act = () => app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            await act.Should().ThrowAsync<MConfigurationException>()
                .WithMessage("*Service address or port could not be determined*");
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_NoAddressAndEmptyServerAddresses_Should_ThrowMConfigurationException()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "billing-api",
            ConsulAddress = "http://localhost:8500",
            ServiceAddress = "",
            ServicePort = 0
        };

        (IApplicationBuilder app, _, _, CancellationTokenSource cts) =
            CreateApp(configs, registerConsulClient: true, addServerAddressesFeature: true);
        using (cts)
        {
            Func<Task> act = () => app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            await act.Should().ThrowAsync<MConfigurationException>();
        }
    }

    [Fact]
    public async Task UseServiceDiscoveryAsync_AddressPresentButPortZero_Should_ThrowMConfigurationException()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "billing-api",
            ConsulAddress = "http://localhost:8500",
            ServiceAddress = "10.0.0.9",
            ServicePort = 0
        };

        (IApplicationBuilder app, _, _, CancellationTokenSource cts) =
            CreateApp(configs, registerConsulClient: true, addServerAddressesFeature: false);
        using (cts)
        {
            Func<Task> act = () => app.UseServiceDiscoveryAsync(CreateEnvironment("Production"));

            await act.Should().ThrowAsync<MConfigurationException>();
        }
    }

    [Fact]
    public void UseServiceDiscovery_SynchronousWrapper_Should_RegisterService()
    {
        ConsulConfigs configs = new()
        {
            Enable = true,
            UseDiscovery = true,
            ServiceName = "sync-api",
            ConsulAddress = "http://localhost:8500",
            ServiceAddress = "10.0.0.2",
            ServicePort = 9090
        };

        (IApplicationBuilder app, _, Mock<IAgentEndpoint> agentMock, CancellationTokenSource cts) =
            CreateApp(configs);
        using (cts)
        {
            IApplicationBuilder result = app.UseServiceDiscovery(CreateEnvironment("Production"));

            result.Should().BeSameAs(app);
            agentMock.Verify(
                a => a.ServiceRegister(
                    It.Is<AgentServiceRegistration>(r =>
                        r.Name == "sync-api" &&
                        r.Address == "10.0.0.2" &&
                        r.Port == 9090)),
                Times.Once);
        }
    }
}
