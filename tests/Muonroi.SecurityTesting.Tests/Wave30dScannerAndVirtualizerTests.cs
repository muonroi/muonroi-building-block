using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Scanner;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave30dScannerAndVirtualizerTests
{
    public sealed class Wave30dComplexQueryDto
    {
        public string RequiredCode { get; set; } = string.Empty;
        public string? OptionalFilter { get; set; }
        public int PageIndex { get; set; } = 1;
        public DateTime? FromDate { get; set; }
    }

    public sealed class Wave30dComplexQueryValidator : AbstractValidator<Wave30dComplexQueryDto>
    {
        public Wave30dComplexQueryValidator()
        {
            RuleFor(x => x.RequiredCode).NotEmpty().MaximumLength(32);
            RuleFor(x => x.PageIndex).GreaterThanOrEqualTo(1);
        }
    }

    public sealed class Wave30dUploadFormDto
    {
        public string Title { get; set; } = string.Empty;
        public IFormFile? Thumbnail { get; set; }
    }

    public sealed class Wave30dDummyHub : Hub
    {
        public Task Ping() => Task.CompletedTask;
    }

    public interface IWave30dKafkaService
    {
        string Ping();
    }

    private sealed class RealWave30dKafkaService : IWave30dKafkaService
    {
        private readonly global::Confluent.Kafka.IProducer<string, byte[]>? _producer = null;
        public string Ping() => _producer is null ? "real-kafka" : "real-kafka";
    }

    public interface IWave30dRedisCacheProvider
    {
        string Ping();
    }

    private sealed class RealWave30dRedisCacheProvider : IWave30dRedisCacheProvider
    {
        private readonly global::StackExchange.Redis.IConnectionMultiplexer? _mux = null;
        public string Ping() => _mux is null ? "real-redis" : "real-redis";
    }

    [Fact]
    public async Task ApiAnatomyScanner_SkipsSignalRTransportRoutes_CapturesFromForm_AndExpandsComplexQueryDtoWithValidator()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(Wave30dSampleController).Assembly);
        builder.Services.AddSignalR();
        builder.Services.AddScoped<IValidator<Wave30dComplexQueryDto>, Wave30dComplexQueryValidator>();

        await using WebApplication app = builder.Build();
        app.MapControllers();
        app.MapHub<Wave30dDummyHub>("/hubs/wave30d-live");
        await app.StartAsync();

        // Force endpoint data source materialization without binding a socket.
        EndpointDataSource dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        dataSource.Endpoints.Should().Contain(e => e.Metadata.GetMetadata<HubMetadata>() != null);

        ApiAnatomyScanner scanner = new(NullLogger<ApiAnatomyScanner>.Instance);
        MApiSecurityGraph graph = scanner.Scan(app.Services);

        // 1. SignalR transport endpoints (/hubs/wave30d-live and /hubs/wave30d-live/negotiate) must be skipped.
        graph.Endpoints.Should().NotContain(e =>
            e.Transport.RouteTemplate.Contains("wave30d-live", StringComparison.OrdinalIgnoreCase));

        // 2. [FromForm] endpoint captures "Form" parameter source and RequestBodyTypeName.
        MApiSecurityEndpointNode uploadEp = graph.Endpoints.Single(e =>
            e.Transport.RouteTemplate.Contains("wave30d/upload", StringComparison.OrdinalIgnoreCase));
        uploadEp.Transport.RequestBodyTypeName.Should().Contain(nameof(Wave30dUploadFormDto));
        uploadEp.Transport.Parameters.Should().Contain(p =>
            string.Equals(p.Source, "Form", StringComparison.OrdinalIgnoreCase));

        // 3. Complex [FromQuery] DTO expands all writable scalar properties with accurate IsOptional + validator extraction.
        MApiSecurityEndpointNode searchEp = graph.Endpoints.Single(e =>
            e.Transport.RouteTemplate.Contains("wave30d/search", StringComparison.OrdinalIgnoreCase));
        searchEp.Transport.Parameters.Should().Contain(p =>
            p.Name == nameof(Wave30dComplexQueryDto.RequiredCode) && !p.IsOptional);
        searchEp.Transport.Parameters.Should().Contain(p =>
            p.Name == nameof(Wave30dComplexQueryDto.OptionalFilter) && p.IsOptional);
        searchEp.Transport.Parameters.Should().Contain(p =>
            p.Name == nameof(Wave30dComplexQueryDto.PageIndex) && p.IsOptional);
        searchEp.Transport.Parameters.Should().Contain(p =>
            p.Name == nameof(Wave30dComplexQueryDto.FromDate) && p.IsOptional);

        searchEp.ValidationAndStorage.FieldConstraints.Should().Contain(c =>
            c.FieldPath == nameof(Wave30dComplexQueryDto.RequiredCode) && c.IsNotEmpty && c.MaxLength == 32);
    }

    [Fact]
    public void ExternalDependencyAutoVirtualizer_PreservesLiveLoopbackKafkaAndRedis_AndVirtualizesOfflineOrDisabledConfigs()
    {
        // Case A: Explicit live loopback Kafka + enabled loopback Redis -> both real implementations preserved.
        ServiceCollection liveServices = new();
        liveServices.AddSingleton<IWave30dKafkaService, RealWave30dKafkaService>();
        liveServices.AddSingleton<IWave30dRedisCacheProvider, RealWave30dRedisCacheProvider>();

        Dictionary<string, string?> liveConfig = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Producer:BootstrapServers"] = "127.0.0.1:29092",
            ["RedisConfigs:Enable"] = "true",
            ["RedisConfigs:Host"] = "127.0.0.1",
            ["RedisConfigs:Port"] = "6379"
        };

        int liveVirtualized = ExternalDependencyAutoVirtualizer.VirtualizeExternalDependencies(
            liveServices,
            new Dictionary<string, object?>(),
            liveConfig);

        liveVirtualized.Should().Be(0);
        using (ServiceProvider sp = liveServices.BuildServiceProvider())
        {
            sp.GetRequiredService<IWave30dKafkaService>().Ping().Should().Be("real-kafka");
            sp.GetRequiredService<IWave30dRedisCacheProvider>().Ping().Should().Be("real-redis");
        }

        // Case B: Disabled Redis (Enable=false even with 127.0.0.1:6379) & non-loopback Kafka -> both virtualized.
        ServiceCollection offlineServices = new();
        offlineServices.AddSingleton<IWave30dKafkaService, RealWave30dKafkaService>();
        offlineServices.AddSingleton<IWave30dRedisCacheProvider, RealWave30dRedisCacheProvider>();

        Dictionary<string, string?> offlineConfig = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Producer:BootstrapServers"] = "kafka.prod.internal:9092",
            ["RedisConfigs:Enable"] = "false",
            ["RedisConfigs:Host"] = "127.0.0.1",
            ["RedisConfigs:Port"] = "6379"
        };

        int offlineVirtualized = ExternalDependencyAutoVirtualizer.VirtualizeExternalDependencies(
            offlineServices,
            new Dictionary<string, object?>(),
            offlineConfig);

        offlineVirtualized.Should().Be(2);
        using (ServiceProvider sp = offlineServices.BuildServiceProvider())
        {
            sp.GetRequiredService<IWave30dKafkaService>().GetType().Should().NotBe(typeof(RealWave30dKafkaService));
            sp.GetRequiredService<IWave30dRedisCacheProvider>().GetType().Should().NotBe(typeof(RealWave30dRedisCacheProvider));
        }
    }
}

[ApiController]
[Route("api/v1/wave30d")]
[Authorize]
public sealed class Wave30dSampleController : ControllerBase
{
    [HttpGet("search")]
    public IActionResult Search([FromQuery] Wave30dScannerAndVirtualizerTests.Wave30dComplexQueryDto query) => Ok(query);

    [HttpPost("upload")]
    public IActionResult Upload([FromForm] Wave30dScannerAndVirtualizerTests.Wave30dUploadFormDto form) => Ok(form.Title);
}
