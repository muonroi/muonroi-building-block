using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Muonroi.Messaging.MassTransit.Tests;

public class KafkaBusConfiguratorAndConfigsTests
{
    private static int GetUnusedPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void KafkaConfigs_And_MessageBusConfigs_HaveExpectedDefaultsAndSetters()
    {
        KafkaConfigs kafka = new();
        kafka.Host.Should().BeEmpty();
        kafka.Topic.Should().BeEmpty();
        kafka.GroupId.Should().Be("consumer-group");
        kafka.ClientId.Should().Be("muonroi-messagebus");
        kafka.EnableAutoCommit.Should().BeTrue();
        kafka.SecurityProtocol.Should().BeEmpty();
        kafka.SaslMechanism.Should().BeEmpty();
        kafka.SaslUsername.Should().BeEmpty();
        kafka.SaslPassword.Should().BeEmpty();
        kafka.DeadLetterTopic.Should().BeEmpty();

        kafka.Host = "localhost:9092";
        kafka.Topic = "orders";
        kafka.GroupId = "g1";
        kafka.ClientId = "c1";
        kafka.EnableAutoCommit = false;
        kafka.SecurityProtocol = "SaslSsl";
        kafka.SaslMechanism = "Plain";
        kafka.SaslUsername = "user";
        kafka.SaslPassword = "pass";
        kafka.DeadLetterTopic = "orders.dlq";

        kafka.Topic.Should().Be("orders");
        kafka.GroupId.Should().Be("g1");
        kafka.EnableAutoCommit.Should().BeFalse();
        kafka.DeadLetterTopic.Should().Be("orders.dlq");

        MessageBusConfigs busConfigs = new()
        {
            BusType = BusType.Kafka,
            Kafka = kafka,
            OutboxRelay = new OutboxRelayConfigs
            {
                Enabled = false,
                PollingIntervalMs = 1000,
                BatchSize = 50,
                MaxRetryFailedCount = 3
            }
        };

        busConfigs.BusType.Should().Be(BusType.Kafka);
        busConfigs.Kafka.Should().BeSameAs(kafka);
        busConfigs.OutboxRelay.Enabled.Should().BeFalse();
        busConfigs.OutboxRelay.PollingIntervalMs.Should().Be(1000);
        busConfigs.OutboxRelay.BatchSize.Should().Be(50);
        busConfigs.OutboxRelay.MaxRetryFailedCount.Should().Be(3);
    }

    [Fact]
    public void Configure_Throws_WhenKafkaConfigMissing()
    {
        KafkaBusConfigurator configurator = new();
        MessageBusConfigs configs = new() { Kafka = null };

        MInternalException ex = Assert.Throws<MInternalException>(() =>
            configurator.Configure(Substitute.For<IBusRegistrationConfigurator>(), configs));

        ex.Message.Should().Be("Kafka configuration missing");
    }

    [Fact]
    public void Configure_WithSaslAndPrefix_BuildsBusWithoutConnecting()
    {
        KafkaBusConfigurator configurator = new();
        MessageBusConfigs configs = new()
        {
            BusType = BusType.Kafka,
            Kafka = new KafkaConfigs
            {
                Host = "127.0.0.1:9092",
                ClientId = "test-client",
                SecurityProtocol = "SaslSsl",
                SaslMechanism = "Plain",
                SaslUsername = "kafka-user",
                SaslPassword = "kafka-password"
            },
            Runtime = new MessageBusRuntimeConfigs { EndpointPrefix = "svc" }
        };

        ServiceCollection services = new();
        services.AddMassTransit(x => configurator.Configure(x, configs));

        using ServiceProvider provider = services.BuildServiceProvider();
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        bus.Should().NotBeNull();
    }

    [Fact]
    public void Configure_WithoutPrefixAndWithoutSasl_BuildsBusWithoutConnecting()
    {
        KafkaBusConfigurator configurator = new();
        MessageBusConfigs configs = new()
        {
            BusType = BusType.Kafka,
            Kafka = new KafkaConfigs
            {
                Host = "127.0.0.1:9092",
                ClientId = "plain-client",
                SecurityProtocol = string.Empty
            },
            Runtime = new MessageBusRuntimeConfigs { EndpointPrefix = string.Empty }
        };

        ServiceCollection services = new();
        services.AddMassTransit(x => configurator.Configure(x, configs));

        using ServiceProvider provider = services.BuildServiceProvider();
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        bus.Should().NotBeNull();
    }

    [Fact]
    public void Configure_WithProtocolButInvalidMechanismAndEmptyUsername_BuildsBus()
    {
        KafkaBusConfigurator configurator = new();
        MessageBusConfigs configs = new()
        {
            BusType = BusType.Kafka,
            Kafka = new KafkaConfigs
            {
                Host = "127.0.0.1:9092",
                ClientId = "partial-sasl-client",
                SecurityProtocol = "SaslPlaintext",
                SaslMechanism = "not-a-valid-mechanism",
                SaslUsername = string.Empty
            }
        };

        ServiceCollection services = new();
        services.AddMassTransit(x => configurator.Configure(x, configs));

        using ServiceProvider provider = services.BuildServiceProvider();
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        bus.Should().NotBeNull();
    }

    [Fact]
    public async Task KafkaHealthCheck_WithUnreachableBrokerAndSaslOptions_ReturnsUnhealthy()
    {
        int unusedPort = GetUnusedPort();
        KafkaHealthCheck healthCheck = new(new KafkaConfigs
        {
            Host = $"127.0.0.1:{unusedPort}",
            ClientId = "hc-sasl",
            SecurityProtocol = "SaslSsl",
            SaslMechanism = "Plain",
            SaslUsername = "user",
            SaslPassword = "secret"
        });

        HealthCheckResult result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Exception.Should().NotBeNull();
    }

    [Fact]
    public async Task KafkaHealthCheck_WithEmptyOptionalSecurityFields_ReturnsUnhealthyWhenUnreachable()
    {
        int unusedPort = GetUnusedPort();
        KafkaHealthCheck healthCheck = new(new KafkaConfigs
        {
            Host = $"127.0.0.1:{unusedPort}",
            ClientId = "hc-plain",
            SecurityProtocol = string.Empty,
            SaslMechanism = string.Empty,
            SaslUsername = string.Empty,
            SaslPassword = string.Empty
        });

        HealthCheckResult result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Exception.Should().NotBeNull();
    }
}
