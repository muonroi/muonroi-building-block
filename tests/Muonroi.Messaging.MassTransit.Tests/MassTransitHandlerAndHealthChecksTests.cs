using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Muonroi.Governance.License;

namespace Muonroi.Messaging.MassTransit.Tests;

public class MassTransitHandlerAndHealthChecksTests
{
    private static LicenseState CreateEnterpriseLicense() => new()
    {
        IsValid = true,
        Tier = LicenseTier.Enterprise
    };

    private static int GetUnusedPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void AddMessageBus_WithoutLicense_ThrowsLicenseException()
    {
        ServiceCollection services = new();
        IConfiguration configuration = new ConfigurationBuilder().Build();

        Assert.Throws<LicenseException>(() => services.AddMessageBus(configuration));
    }

    [Fact]
    public void AddMessageBus_WithUnsupportedBusType_ThrowsMInternalException()
    {
        ServiceCollection services = new();
        services.AddSingleton(CreateEnterpriseLicense());

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{MessageBusConfigs.SectionName}:BusType"] = "999"
            })
            .Build();

        MInternalException ex = Assert.Throws<MInternalException>(() => services.AddMessageBus(configuration));

        ex.Message.Should().Be("Unsupported bus type");
    }

    [Fact]
    public void AddMessageBus_WithRabbitMq_ConfiguresBusOpenTelemetryAndHealthCheck()
    {
        ServiceCollection services = new();
        services.AddSingleton(CreateEnterpriseLicense());

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{MessageBusConfigs.SectionName}:BusType"] = nameof(BusType.RabbitMq),
                [$"{MessageBusConfigs.SectionName}:Runtime:EndpointPrefix"] = "orders",
                [$"{MessageBusConfigs.SectionName}:RabbitMq:Host"] = "127.0.0.1",
                [$"{MessageBusConfigs.SectionName}:RabbitMq:Port"] = "5672",
                [$"{MessageBusConfigs.SectionName}:RabbitMq:VirtualHost"] = "/",
                [$"{MessageBusConfigs.SectionName}:RabbitMq:Username"] = "guest",
                [$"{MessageBusConfigs.SectionName}:RabbitMq:Password"] = "guest",
                [$"{MessageBusConfigs.SectionName}:RabbitMq:UseSsl"] = "true",
                [$"{MessageBusConfigs.SectionName}:RabbitMq:SslServerName"] = "rabbit.local",
                [$"{MessageBusConfigs.SectionName}:RabbitMq:UseQuorumQueues"] = "true"
            })
            .Build();

        bool callbackInvoked = false;
        services.AddMessageBus(
            configuration,
            consumersAssembly: typeof(MassTransitHandlerAndHealthChecksTests).Assembly,
            configure: _ => callbackInvoked = true);

        callbackInvoked.Should().BeTrue();
        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetService<ISystemExecutionContextAccessor>().Should().NotBeNull();
        provider.GetService<IContextResolver>().Should().NotBeNull();
        provider.GetService<ITenantContextPolicy>().Should().NotBeNull();
        provider.GetRequiredService<IBusControl>().Should().NotBeNull();

        IOptions<HealthCheckServiceOptions> hcOptions = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>();
        hcOptions.Value.Registrations.Should().Contain(r => r.Name == "rabbitmq");
    }

    [Fact]
    public void AddMessageBus_WithKafka_AndEmptyPrefix_ConfiguresBusAndHealthCheck()
    {
        ServiceCollection services = new();
        services.AddSingleton(CreateEnterpriseLicense());

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{MessageBusConfigs.SectionName}:BusType"] = nameof(BusType.Kafka),
                [$"{MessageBusConfigs.SectionName}:Kafka:Host"] = "127.0.0.1:9092",
                [$"{MessageBusConfigs.SectionName}:Kafka:ClientId"] = "kafka-app"
            })
            .Build();

        services.AddMessageBus(configuration);

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IBusControl>().Should().NotBeNull();

        IOptions<HealthCheckServiceOptions> hcOptions = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>();
        hcOptions.Value.Registrations.Should().Contain(r => r.Name == "kafka");
    }

    [Fact]
    public void AddOutboxRelay_RegistersSingletonHostedServiceAndInterface()
    {
        ServiceCollection services = new();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new MessageBusConfigs()));
        services.AddSingleton(Substitute.For<IMLog<OutboxRelayBackgroundService>>());

        services.AddOutboxRelay();

        using ServiceProvider provider = services.BuildServiceProvider();
        OutboxRelayBackgroundService concrete = provider.GetRequiredService<OutboxRelayBackgroundService>();
        IOutboxRelayService iface = provider.GetRequiredService<IOutboxRelayService>();
        IEnumerable<IHostedService> hostedServices = provider.GetServices<IHostedService>();

        iface.Should().BeSameAs(concrete);
        hostedServices.Should().Contain(concrete);
    }

    [Fact]
    public void RabbitMqBusConfigurator_BuildsBusWithSslQuorumAndPlainConfigurations()
    {
        RabbitMqBusConfigurator configurator = new();

        // SSL with server name + quorum queues + prefix
        ServiceCollection services1 = new();
        services1.AddMassTransit(x => configurator.Configure(x, new MessageBusConfigs
        {
            BusType = BusType.RabbitMq,
            RabbitMq = new RabbitMqConfigs
            {
                Host = "127.0.0.1",
                Port = 5671,
                VirtualHost = "/app",
                Username = "u1",
                Password = "p1",
                HeartbeatSeconds = 15,
                PublisherConfirmation = true,
                UseSsl = true,
                SslServerName = "broker.internal",
                UseQuorumQueues = true
            },
            Runtime = new MessageBusRuntimeConfigs { EndpointPrefix = "billing" }
        }));

        using (ServiceProvider p1 = services1.BuildServiceProvider())
        {
            p1.GetRequiredService<IBusControl>().Should().NotBeNull();
        }

        // SSL without server name, no quorum queues, no prefix
        ServiceCollection services2 = new();
        services2.AddMassTransit(x => configurator.Configure(x, new MessageBusConfigs
        {
            BusType = BusType.RabbitMq,
            RabbitMq = new RabbitMqConfigs
            {
                Host = "127.0.0.1",
                Port = 5672,
                VirtualHost = "/",
                Username = "u2",
                Password = "p2",
                UseSsl = true,
                SslServerName = string.Empty,
                UseQuorumQueues = false
            },
            Runtime = new MessageBusRuntimeConfigs { EndpointPrefix = string.Empty }
        }));

        using (ServiceProvider p2 = services2.BuildServiceProvider())
        {
            p2.GetRequiredService<IBusControl>().Should().NotBeNull();
        }

        // Plain (no SSL)
        ServiceCollection services3 = new();
        services3.AddMassTransit(x => configurator.Configure(x, new MessageBusConfigs
        {
            BusType = BusType.RabbitMq,
            RabbitMq = new RabbitMqConfigs
            {
                Host = "127.0.0.1",
                Port = 5672,
                VirtualHost = "/",
                Username = "u3",
                Password = "p3",
                UseSsl = false,
                UseQuorumQueues = false
            }
        }));

        using (ServiceProvider p3 = services3.BuildServiceProvider())
        {
            p3.GetRequiredService<IBusControl>().Should().NotBeNull();
        }
    }

    [Fact]
    public async Task RabbitMqHealthCheck_WhenBrokerUnreachable_ReturnsUnhealthy()
    {
        int unusedPort = GetUnusedPort();
        RabbitMqHealthCheck healthCheck = new(new RabbitMqConfigs
        {
            Host = "127.0.0.1",
            Port = unusedPort,
            Username = "guest",
            Password = "guest",
            VirtualHost = "/"
        });

        HealthCheckResult result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Be("RabbitMQ is down");
        result.Exception.Should().NotBeNull();
    }
}
