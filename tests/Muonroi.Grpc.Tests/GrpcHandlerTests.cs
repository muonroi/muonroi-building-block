namespace Muonroi.Grpc.Tests;

using Muonroi.Governance.Abstractions.License;
using ServerGrpcServiceOptions = global::Grpc.AspNetCore.Server.GrpcServiceOptions;

public class GrpcHandlerTests
{
    private class DummyGrpcClient : ClientBase<DummyGrpcClient>
    {
        public DummyGrpcClient(CallInvoker callInvoker) : base(callInvoker)
        {
        }

        protected DummyGrpcClient()
        {
        }

        protected DummyGrpcClient(ClientBaseConfiguration configuration) : base(configuration)
        {
        }

        protected override DummyGrpcClient NewInstance(ClientBaseConfiguration configuration)
        {
            return new DummyGrpcClient(configuration);
        }
    }

    private class AnotherGrpcClient : ClientBase<AnotherGrpcClient>
    {
        public AnotherGrpcClient(CallInvoker callInvoker) : base(callInvoker)
        {
        }

        protected AnotherGrpcClient()
        {
        }

        protected AnotherGrpcClient(ClientBaseConfiguration configuration) : base(configuration)
        {
        }

        protected override AnotherGrpcClient NewInstance(ClientBaseConfiguration configuration)
        {
            return new AnotherGrpcClient(configuration);
        }
    }

    private static ServiceCollection CreateLicensedServices()
    {
        ServiceCollection services = [];
        services.AddLogging();
        services.AddSingleton(new LicenseState
        {
            IsValid = true,
            Tier = LicenseTier.Licensed,
            Features = [FreeTierFeatures.Premium.Grpc]
        });
        return services;
    }

    [Fact]
    public void AddGrpcServer_Registers_Interceptor()
    {
        ServiceCollection services = CreateLicensedServices();

        services.AddGrpcServer();

        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetService<GrpcServerInterceptor>().Should().NotBeNull();
    }

    [Fact]
    public void AddGrpcServer_Applies_Configured_Server_Options()
    {
        ServiceCollection services = CreateLicensedServices();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServicesConfig:Server:MaxSendMessageSizeBytes"] = "2048",
                ["GrpcServicesConfig:Server:MaxReceiveMessageSizeBytes"] = "4096",
                ["GrpcServicesConfig:Server:EnableDetailedErrors"] = "false"
            })
            .Build();

        services.AddGrpcServer(config);

        ServerGrpcServiceOptions options = services.BuildServiceProvider()
            .GetRequiredService<IOptions<ServerGrpcServiceOptions>>()
            .Value;

        options.MaxSendMessageSize.Should().Be(2048);
        options.MaxReceiveMessageSize.Should().Be(4096);
        options.EnableDetailedErrors.Should().BeFalse();
    }

    [Fact]
    public void AddGrpcClient_Adds_Client()
    {
        ServiceCollection services = CreateLicensedServices();
        services.AddGrpcServer();

        GrpcHandler.AddGrpcClient<DummyGrpcClient>(services, "http://localhost");

        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetService<DummyGrpcClient>().Should().NotBeNull();
    }

    [Fact]
    public void AddGrpcClient_Adds_Client_Without_Server_Registration()
    {
        ServiceCollection services = CreateLicensedServices();

        GrpcHandler.AddGrpcClient<DummyGrpcClient>(services, "http://localhost");

        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetService<DummyGrpcClient>().Should().NotBeNull();
        provider.GetService<ISystemExecutionContextAccessor>().Should().NotBeNull();
        provider.GetService<GrpcClientTelemetryInterceptor>().Should().NotBeNull();
    }

    [Fact]
    public void AddGrpcClients_Adds_Multiple()
    {
        ServiceCollection services = CreateLicensedServices();
        services.AddGrpcServer();

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServicesConfig:Services:ClientA:Uri"] = "http://localhost",
                ["GrpcServicesConfig:Services:ClientB:Uri"] = "http://localhost"
            })
            .Build();

        services.AddGrpcClients(configuration, new Dictionary<string, Type>
        {
            ["ClientA"] = typeof(DummyGrpcClient),
            ["ClientB"] = typeof(AnotherGrpcClient)
        });

        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetService<DummyGrpcClient>().Should().NotBeNull();
        provider.GetService<AnotherGrpcClient>().Should().NotBeNull();
    }

    [Fact]
    public void AddGrpcClients_Binds_Legacy_GrpcServices_Section()
    {
        ServiceCollection services = CreateLicensedServices();
        services.AddGrpcServer();

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServices:Services:ClientA:Uri"] = "http://localhost"
            })
            .Build();

        services.AddGrpcClients(configuration, new Dictionary<string, Type>
        {
            ["ClientA"] = typeof(DummyGrpcClient)
        });

        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetService<DummyGrpcClient>().Should().NotBeNull();
    }

    [Fact]
    public void AddGrpcClients_Binds_Forwarding_Flags_Into_Active_Config_Model()
    {
        ServiceCollection services = CreateLicensedServices();

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServicesConfig:ClientDefaults:ForwardAuthToken"] = "true",
                ["GrpcServicesConfig:ClientDefaults:ForwardTenantId"] = "true",
                ["GrpcServicesConfig:Services:ClientA:Uri"] = "http://localhost",
                ["GrpcServicesConfig:Services:ClientA:ForwardTenantId"] = "false"
            })
            .Build();

        services.AddGrpcClients(configuration, new Dictionary<string, Type>
        {
            ["ClientA"] = typeof(DummyGrpcClient)
        });

        ServiceProvider provider = services.BuildServiceProvider();
        GrpcServicesConfig config = provider.GetRequiredService<IOptions<GrpcServicesConfig>>().Value;

        config.ClientDefaults.ForwardAuthToken.Should().BeTrue();
        config.Services!["ClientA"].ForwardTenantId.Should().BeFalse();
    }

    [Fact]
    public void AddGrpcClient_ByType_InvalidUri_Throws()
    {
        ServiceCollection services = CreateLicensedServices();
        services.AddGrpcServer();

        MethodInfo method = typeof(GrpcHandler).GetMethod("AddGrpcClient", BindingFlags.NonPublic | BindingFlags.Static)!;

        Action action = () => method.Invoke(null, [services, typeof(DummyGrpcClient), "ht tp:/bad"]);

        action.Should().Throw<TargetInvocationException>();
    }

    [Fact]
    public void AddGrpcClient_ByType_ValidUri_Registers_Client()
    {
        ServiceCollection services = CreateLicensedServices();

        MethodInfo method = typeof(GrpcHandler).GetMethod("AddGrpcClient", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? builder = method.Invoke(null, [services, typeof(DummyGrpcClient), "http://localhost:5050"]);

        builder.Should().BeAssignableTo<IHttpClientBuilder>();
        ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<DummyGrpcClient>().Should().NotBeNull();
    }

    [Fact]
    public async Task AddGrpcServer_Configures_JsonTranscoding_Compression_And_HealthCheck()
    {
        ServiceCollection services = CreateLicensedServices();
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServicesConfig:Server:EnableJsonTranscoding"] = "true",
                ["GrpcServicesConfig:Server:ResponseCompressionLevel"] = "InvalidLevelValue",
                ["GrpcServicesConfig:Server:ResponseCompressionAlgorithm"] = "gzip"
            })
            .Build();

        services.AddGrpcServer(config);

        ServiceProvider provider = services.BuildServiceProvider();
        ServerGrpcServiceOptions options = provider.GetRequiredService<IOptions<ServerGrpcServiceOptions>>().Value;
        options.ResponseCompressionLevel.Should().Be(System.IO.Compression.CompressionLevel.Optimal);

        Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService hc =
            provider.GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>();
        Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport report = await hc.CheckHealthAsync();
        report.Status.Should().Be(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy);
        report.Entries.Should().ContainKey("grpc-runtime");
    }

    [Fact]
    public void AddGrpcServer_And_AddGrpcClients_Validate_Null_Arguments_And_Missing_ServiceUri()
    {
        IServiceCollection? nullServices = null;
        Action nullServer = () => nullServices!.AddGrpcServer();
        nullServer.Should().Throw<Muonroi.Core.Abstractions.Exceptions.MArgumentException>();

        Action nullClient = () => GrpcHandler.AddGrpcClient<DummyGrpcClient>(nullServices!, "http://localhost");
        nullClient.Should().Throw<Muonroi.Core.Abstractions.Exceptions.MArgumentException>();

        ServiceCollection services = CreateLicensedServices();
        IConfiguration emptyConfig = new ConfigurationBuilder().Build();

        Action nullClientsServices = () => nullServices!.AddGrpcClients(emptyConfig, []);
        Action nullClientsConfig = () => services.AddGrpcClients(null!, []);
        Action nullClientsMap = () => services.AddGrpcClients(emptyConfig, null!);

        nullClientsServices.Should().Throw<Muonroi.Core.Abstractions.Exceptions.MArgumentException>();
        nullClientsConfig.Should().Throw<Muonroi.Core.Abstractions.Exceptions.MArgumentException>();
        nullClientsMap.Should().Throw<Muonroi.Core.Abstractions.Exceptions.MArgumentException>();

        // Missing service entry -> MGuard.Fail
        Action missingKey = () => services.AddGrpcClients(emptyConfig, new Dictionary<string, Type>
        {
            ["MissingClient"] = typeof(DummyGrpcClient)
        });
        missingKey.Should().Throw<Exception>();

        // Blank URI -> MGuard.Fail
        IConfiguration blankUriConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServicesConfig:Services:ClientA:Uri"] = "   "
            })
            .Build();
        Action blankUri = () => services.AddGrpcClients(blankUriConfig, new Dictionary<string, Type>
        {
            ["ClientA"] = typeof(DummyGrpcClient)
        });
        blankUri.Should().Throw<Exception>();
    }

    [Fact]
    public void AddGrpcClients_Applies_ChannelOptions_For_RoundRobin_And_ZeroRetry_And_PerServiceOverrides()
    {
        ServiceCollection services = CreateLicensedServices();
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServicesConfig:ClientDefaults:LoadBalancingPolicy"] = "pick_first",
                ["GrpcServicesConfig:ClientDefaults:RetryCount"] = "2",
                ["GrpcServicesConfig:Services:ClientA:Uri"] = "http://localhost:5001",
                ["GrpcServicesConfig:Services:ClientA:LoadBalancingPolicy"] = "round_robin",
                ["GrpcServicesConfig:Services:ClientA:MaxReceiveMessageSizeBytes"] = "1024",
                ["GrpcServicesConfig:Services:ClientA:MaxSendMessageSizeBytes"] = "2048",
                ["GrpcServicesConfig:Services:ClientA:TimeoutSeconds"] = "15",
                ["GrpcServicesConfig:Services:ClientA:RetryCount"] = "0",
                ["GrpcServicesConfig:Services:ClientA:InitialBackoffSeconds"] = "2",
                ["GrpcServicesConfig:Services:ClientA:MaxBackoffSeconds"] = "10",
                ["GrpcServicesConfig:Services:ClientA:ForwardAuthToken"] = "true",
                ["GrpcServicesConfig:Services:ClientA:ForwardTenantId"] = "false",
                ["GrpcServicesConfig:Services:ClientB:Uri"] = "http://localhost:5002"
            })
            .Build();

        services.AddGrpcClients(configuration, new Dictionary<string, Type>
        {
            ["ClientA"] = typeof(DummyGrpcClient),
            ["ClientB"] = typeof(AnotherGrpcClient)
        });

        ServiceProvider provider = services.BuildServiceProvider();
        // Resolving typed clients triggers ConfigureChannel -> ApplyClientChannelOptions, BuildServiceConfig, BuildMethodConfig, ResolveLoadBalancingConfig, and GrpcClientAuthInterceptor<TClient>
        provider.GetRequiredService<DummyGrpcClient>().Should().NotBeNull();
        provider.GetRequiredService<AnotherGrpcClient>().Should().NotBeNull();
    }

    [Fact]
    public void UseGrpcTransport_Handles_Null_Disabled_And_Enabled_GrpcWeb()
    {
        Microsoft.AspNetCore.Builder.IApplicationBuilder? nullApp = null;
        Action nullAct = () => nullApp!.UseGrpcTransport();
        nullAct.Should().Throw<Muonroi.Core.Abstractions.Exceptions.MArgumentException>();

        ServiceProvider provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        Microsoft.AspNetCore.Builder.ApplicationBuilder app = new(provider);

        // Null configuration -> returns app immediately
        app.UseGrpcTransport(null).Should().BeSameAs(app);

        // Disabled gRPC-Web
        IConfiguration disabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServicesConfig:Server:EnableGrpcWeb"] = "false"
            })
            .Build();
        app.UseGrpcTransport(disabledConfig).Should().BeSameAs(app);

        // Enabled gRPC-Web
        IConfiguration enabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GrpcServicesConfig:Server:EnableGrpcWeb"] = "true",
                ["GrpcServicesConfig:Server:EnableGrpcWebForAllServices"] = "true"
            })
            .Build();
        app.UseGrpcTransport(enabledConfig).Should().BeSameAs(app);
    }
}

internal static class MetadataAssertions
{
    public static string? GetValue(this Metadata metadata, string key)
    {
        return metadata.FirstOrDefault(x => x.Key == key)?.Value;
    }
}
