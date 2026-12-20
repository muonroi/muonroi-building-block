using MongoDB.Driver;
using Muonroi.Data.EntityFrameworkCore.MongoDb;

namespace Muonroi.Data.EntityFrameworkCore.Tests;

public class MongoDbContextConfiguratorTests
{
    private sealed class TestMongoDbContext(
        DbContextOptions<TestMongoDbContext> options,
        IMediator mediator)
        : MDbContext(options, mediator, new TestLicenseGuard(), null, new MDateTimeService())
    {
    }

    private sealed class SampleMongoEntity : MMongoDbEntity
    {
        public SampleMongoEntity(string? id = null)
        {
            Id = id;
        }
    }

    [Fact]
    public void Configure_Throws_MInternalException()
    {
        MongoDbContextConfigurator<TestMongoDbContext> configurator = new();
        DbContextOptionsBuilder<TestMongoDbContext> builder = new();

        Action act = () => configurator.Configure(builder, "mongodb://localhost:27017");

        act.Should().Throw<MInternalException>()
            .WithMessage("*MongoDB does not use DbContextOptionsBuilder*");
    }

    [Fact]
    public void ConfigureMongoDb_Throws_When_ConnectionString_Missing()
    {
        MongoDbContextConfigurator<TestMongoDbContext> configurator = new();
        ServiceCollection services = new();
        IConfiguration configuration = new ConfigurationBuilder().Build();

        Action act = () => configurator.ConfigureMongoDb(services, configuration);

        act.Should().Throw<MInternalException>()
            .WithMessage("*connection string is not configured*");
    }

    [Fact]
    public void ConfigureMongoDb_Throws_When_DatabaseName_Missing()
    {
        MongoDbContextConfigurator<TestMongoDbContext> configurator = new();
        ServiceCollection services = new();
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:MongoDbConnectionString"] = "mongodb://localhost:27017"
            })
            .Build();

        Action act = () => configurator.ConfigureMongoDb(services, configuration);

        act.Should().Throw<MInternalException>()
            .WithMessage("*database name is not configured*");
    }

    [Fact]
    public void ConfigureMongoDb_Registers_Client_Session_And_DatabaseConfigs()
    {
        MongoDbContextConfigurator<TestMongoDbContext> configurator = new();
        ServiceCollection services = new();
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:MongoDbConnectionString"] = "mongodb://localhost:27017",
                ["DatabaseConfigs:DatabaseName"] = "muonroi_test_db",
                ["DatabaseConfigs:DbType"] = "MongoDb"
            })
            .Build();

        IServiceCollection returned = configurator.ConfigureMongoDb(services, configuration);

        returned.Should().BeSameAs(services);
        services.Should().Contain(sd => sd.ServiceType == typeof(IMongoClient) && sd.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(sd => sd.ServiceType == typeof(IClientSessionHandle) && sd.Lifetime == ServiceLifetime.Scoped);
        services.Should().Contain(sd => sd.ServiceType == typeof(DatabaseConfigs) && sd.Lifetime == ServiceLifetime.Singleton);

        using ServiceProvider sp = services.BuildServiceProvider();
        sp.GetRequiredService<IMongoClient>().Should().NotBeNull();
        DatabaseConfigs configs = sp.GetRequiredService<DatabaseConfigs>();
        configs.DbType.Should().Be("MongoDb");
    }

    [Fact]
    public void MMongoDbEntity_Properties_Can_Be_Set_And_Read()
    {
        DateTime created = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime modified = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        SampleMongoEntity entity = new("507f1f77bcf86cd799439011")
        {
            CreatedDate = created,
            LastModifiedDate = modified
        };

        entity.Id.Should().Be("507f1f77bcf86cd799439011");
        entity.CreatedDate.Should().Be(created);
        entity.LastModifiedDate.Should().Be(modified);

        SampleMongoEntity defaults = new();
        defaults.Id.Should().BeNull();
        defaults.CreatedDate.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
        defaults.LastModifiedDate.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
    }
}
