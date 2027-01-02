using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Configuration;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Interfaces;

namespace Muonroi.Core.Tests;

public class CoreServiceCollectionExtensionsTests
{
    [Fact]
    public void AddCoreServices_Registers_Core_Dependencies_When_Optional_Configs_Are_Null()
    {
        ServiceCollection services = [];
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "false",
                ["RedisConfigs:Host"] = "localhost",
                ["RedisConfigs:Port"] = "6379",
                ["RedisConfigs:Password"] = "pass",
                ["RedisConfigs:KeyPrefix"] = "app:",
                ["PaginationConfigs:DefaultPageIndex"] = "2",
                ["PaginationConfigs:DefaultPageSize"] = "25",
                ["PaginationConfigs:MaxPageSize"] = "100",
                ["TokenConfigs:Issuer"] = "muonroi-issuer",
                ["TokenConfigs:Audience"] = "muonroi-audience"
            })
            .Build();

        IServiceCollection returned = services.AddCoreServices(
            configuration,
            isSecretDefault: true,
            secretKey: string.Empty,
            paginationConfigs: null,
            tokenConfig: null);

        returned.Should().BeSameAs(services);

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<ILoggerFactory>().Should().NotBeNull();
        // Core-purity: AddCoreServices no longer registers ASP.NET Core services
        // (IHttpContextAccessor/ProblemDetails) or the Muonroi.Logging implementation.
        services.Should().NotContain(sd => sd.ServiceType.Name == "IHttpContextAccessor");
        provider.GetRequiredService<IMJsonSerializeService>().Should().NotBeNull();
        provider.GetRequiredService<IMDateTimeService>().Should().BeOfType<MDateTimeService>();
        provider.GetRequiredService<ISystemExecutionContextAccessor>().Should().NotBeNull();
        provider.GetRequiredService<IContextResolver>().Should().NotBeNull();
        provider.GetRequiredService<ITenantContextPolicy>().Should().NotBeNull();

        RedisConfigs redis = provider.GetRequiredService<RedisConfigs>();
        redis.Host.Should().Be("localhost");
        redis.Port.Should().Be("6379");
        redis.Password.Should().Be("pass");
        redis.KeyPrefix.Should().Be("app:");

        MPaginationConfig pagination = provider.GetRequiredService<MPaginationConfig>();
        pagination.DefaultPageIndex.Should().Be(2);
        pagination.DefaultPageSize.Should().Be(25);
        pagination.MaxPageSize.Should().Be(100);

        MTokenInfo token = provider.GetRequiredService<MTokenInfo>();
        token.Issuer.Should().Be("muonroi-issuer");
        token.Audience.Should().Be("muonroi-audience");
    }

    [Fact]
    public void AddCoreServices_Uses_Provided_Pagination_And_Token_Config_Instances()
    {
        ServiceCollection services = [];
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "false",
                ["CustomPagination:DefaultPageIndex"] = "3",
                ["CustomToken:Issuer"] = "custom-issuer"
            })
            .Build();

        MPaginationConfig customPagination = new("CustomPagination");
        MTokenInfo customToken = new() { SectionName = "CustomToken" };

        services.AddCoreServices(
            configuration,
            isSecretDefault: true,
            secretKey: string.Empty,
            paginationConfigs: customPagination,
            tokenConfig: customToken);

        using ServiceProvider provider = services.BuildServiceProvider();
        MPaginationConfig resolvedPagination = provider.GetRequiredService<MPaginationConfig>();
        resolvedPagination.Should().BeSameAs(customPagination);
        resolvedPagination.DefaultPageIndex.Should().Be(3);

        MTokenInfo resolvedToken = provider.GetRequiredService<MTokenInfo>();
        resolvedToken.Should().BeSameAs(customToken);
        resolvedToken.Issuer.Should().Be("custom-issuer");
    }

    [Fact]
    public void AddRedisConfiguration_Throws_When_Services_Or_Configuration_Is_Null()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();
        ServiceCollection services = [];

        Action nullServices = () => CoreServiceCollectionExtensions.AddRedisConfiguration(null!, configuration);
        Action nullConfig = () => services.AddRedisConfiguration(null!);

        nullServices.Should().Throw<MArgumentException>();
        nullConfig.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddRedisConfiguration_Decrypts_Values_With_ProjectSeed_When_Encryption_Enabled()
    {
        const string secretKey = "redis-secret-key";
        const string projectSeed = "seed-123";
        string derivedKey = MCryptographyExtension.GenerateSha256String(secretKey + projectSeed);

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["SecretKey"] = secretKey,
                ["LicenseConfigs:ProjectSeed"] = projectSeed,
                ["RedisConfigs:Host"] = MCryptographyExtension.Encrypt(derivedKey, "redis.internal"),
                ["RedisConfigs:Port"] = MCryptographyExtension.Encrypt(derivedKey, "6380"),
                ["RedisConfigs:Password"] = MCryptographyExtension.Encrypt(derivedKey, "s3cr3t"),
                ["RedisConfigs:KeyPrefix"] = MCryptographyExtension.Encrypt(derivedKey, "prod:")
            })
            .Build();

        ServiceCollection services = [];
        services.AddRedisConfiguration(configuration, isSecretDefault: true);

        using ServiceProvider provider = services.BuildServiceProvider();
        RedisConfigs redis = provider.GetRequiredService<RedisConfigs>();
        redis.Host.Should().Be("redis.internal");
        redis.Port.Should().Be("6380");
        redis.Password.Should().Be("s3cr3t");
        redis.KeyPrefix.Should().Be("prod:");
    }

    [Fact]
    public void AddRedisConfiguration_Falls_Back_To_Empty_When_Decrypted_Value_Is_Null()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableEncryption"] = "true",
                ["RedisConfigs:Host"] = "MissingHostKey",
                ["RedisConfigs:Port"] = "MissingPortKey",
                ["RedisConfigs:Password"] = "MissingPasswordKey",
                ["RedisConfigs:KeyPrefix"] = "MissingPrefixKey"
            })
            .Build();

        ServiceCollection services = [];
        services.AddRedisConfiguration(configuration, isSecretDefault: false, secretKey: "custom-secret");

        using ServiceProvider provider = services.BuildServiceProvider();
        RedisConfigs redis = provider.GetRequiredService<RedisConfigs>();
        redis.Host.Should().BeEmpty();
        redis.Port.Should().BeEmpty();
        redis.Password.Should().BeEmpty();
        redis.KeyPrefix.Should().BeEmpty();
    }
}
