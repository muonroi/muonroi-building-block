namespace Muonroi.Grpc.Tests;

public class GrpcServicesConfigTests
{
    [Fact]
    public void Services_Property_Returns_Set_Value()
    {
        GrpcServiceConfig service = new()
        {
            Uri = "http://a"
        };
        Dictionary<string, GrpcServiceConfig> services = new()
        {
            ["a"] = service
        };
        GrpcServicesConfig configs = new()
        {
            Services = services
        };

        Assert.Same(services, configs.Services);
    }

    [Fact]
    public void Services_Property_Null_Or_Empty()
    {
        GrpcServicesConfig configs = new();

        Assert.NotNull(configs.Services);
        Assert.Empty(configs.Services);

        configs.Services = null!;
        Assert.Null(configs.Services);
    }

    [Fact]
    public void Uri_Property_Returns_Set_Value()
    {
        GrpcServiceConfig configs = new()
        {
            Uri = "http://x"
        };

        Assert.Equal("http://x", configs.Uri);
    }

    [Fact]
    public void Uri_Property_Defaults_To_Empty()
    {
        GrpcServiceConfig configs = new();

        Assert.Equal(string.Empty, configs.Uri);

        configs.Uri = null!;
        Assert.Null(configs.Uri);
    }

    [Fact]
    public void ClientDefaults_ForwardTenantId_Defaults_To_True()
    {
        GrpcClientDefaultsConfig configs = new();

        Assert.True(configs.ForwardTenantId);
        Assert.False(configs.ForwardAuthToken);
    }

    [Fact]
    public void ServiceConfig_Forwarding_Flags_Can_Be_Overridden()
    {
        GrpcServiceConfig configs = new()
        {
            ForwardAuthToken = true,
            ForwardTenantId = false
        };

        Assert.True(configs.ForwardAuthToken);
        Assert.False(configs.ForwardTenantId);
    }

    [Fact]
    public void All_Config_Properties_And_GrpcServiceOptions_RoundTrip()
    {
        GrpcMethodPolicyConfig methodPolicy = new()
        {
            TimeoutSeconds = 12,
            RetryCount = 2,
            InitialBackoffSeconds = 1,
            MaxBackoffSeconds = 6
        };
        methodPolicy.TimeoutSeconds.Should().Be(12);
        methodPolicy.RetryCount.Should().Be(2);
        methodPolicy.InitialBackoffSeconds.Should().Be(1);
        methodPolicy.MaxBackoffSeconds.Should().Be(6);

        GrpcServiceConfig serviceConfig = new()
        {
            Uri = "https://svc.local",
            TimeoutSeconds = 20,
            RetryCount = 4,
            InitialBackoffSeconds = 2,
            MaxBackoffSeconds = 16,
            LoadBalancingPolicy = "round_robin",
            MaxReceiveMessageSizeBytes = 1024,
            MaxSendMessageSizeBytes = 2048,
            ForwardAuthToken = true,
            ForwardTenantId = true,
            Methods = new Dictionary<string, GrpcMethodPolicyConfig> { ["Get"] = methodPolicy }
        };
        serviceConfig.TimeoutSeconds.Should().Be(20);
        serviceConfig.RetryCount.Should().Be(4);
        serviceConfig.InitialBackoffSeconds.Should().Be(2);
        serviceConfig.MaxBackoffSeconds.Should().Be(16);
        serviceConfig.LoadBalancingPolicy.Should().Be("round_robin");
        serviceConfig.MaxReceiveMessageSizeBytes.Should().Be(1024);
        serviceConfig.MaxSendMessageSizeBytes.Should().Be(2048);
        serviceConfig.Methods.Should().ContainKey("Get");

        GrpcClientDefaultsConfig defaults = new()
        {
            TimeoutSeconds = 30,
            RetryCount = 5,
            InitialBackoffSeconds = 3,
            MaxBackoffSeconds = 20,
            LoadBalancingPolicy = "round_robin",
            MaxReceiveMessageSizeBytes = 4096,
            MaxSendMessageSizeBytes = 8192,
            ForwardAuthToken = true,
            ForwardTenantId = false
        };
        defaults.TimeoutSeconds.Should().Be(30);
        defaults.RetryCount.Should().Be(5);
        defaults.InitialBackoffSeconds.Should().Be(3);
        defaults.MaxBackoffSeconds.Should().Be(20);
        defaults.LoadBalancingPolicy.Should().Be("round_robin");
        defaults.MaxReceiveMessageSizeBytes.Should().Be(4096);
        defaults.MaxSendMessageSizeBytes.Should().Be(8192);

        GrpcRateLimitConfig rateLimit = new()
        {
            Enabled = true,
            RequestsPerMinutePerApiKey = 100,
            RequestsPerMinutePerTenant = 200
        };
        rateLimit.Enabled.Should().BeTrue();
        rateLimit.RequestsPerMinutePerApiKey.Should().Be(100);
        rateLimit.RequestsPerMinutePerTenant.Should().Be(200);

        GrpcServerConfig server = new()
        {
            EnableDetailedErrors = false,
            MaxSendMessageSizeBytes = 10,
            MaxReceiveMessageSizeBytes = 20,
            ResponseCompressionAlgorithm = "gzip",
            ResponseCompressionLevel = "Fastest",
            EnableGrpcWeb = true,
            EnableGrpcWebForAllServices = true,
            EnableJsonTranscoding = true,
            RequireMutualTls = true,
            AllowedClientCertificateThumbprints = ["AABB"],
            RateLimit = rateLimit
        };
        server.EnableDetailedErrors.Should().BeFalse();
        server.MaxSendMessageSizeBytes.Should().Be(10);
        server.MaxReceiveMessageSizeBytes.Should().Be(20);
        server.ResponseCompressionAlgorithm.Should().Be("gzip");
        server.ResponseCompressionLevel.Should().Be("Fastest");
        server.EnableGrpcWeb.Should().BeTrue();
        server.EnableGrpcWebForAllServices.Should().BeTrue();
        server.EnableJsonTranscoding.Should().BeTrue();
        server.RequireMutualTls.Should().BeTrue();
        server.AllowedClientCertificateThumbprints.Should().Equal("AABB");
        server.RateLimit.Should().BeSameAs(rateLimit);

        GrpcServicesConfig root = new()
        {
            Server = server,
            ClientDefaults = defaults,
            Services = new Dictionary<string, GrpcServiceConfig> { ["svc"] = serviceConfig }
        };
        root.Server.Should().BeSameAs(server);
        root.ClientDefaults.Should().BeSameAs(defaults);

        Muonroi.Grpc.Grpc.GrpcServiceOptions dictOptions = new() { ["orders"] = "https://orders.local" };
        dictOptions["orders"].Should().Be("https://orders.local");
    }
}
