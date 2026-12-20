namespace Muonroi.Data.Dapper.Tests;

public sealed class MConnectionStringProviderTests
{
    [Fact]
    public void GetConnectionString_WhenInConnectionStringsSection_ReturnsConnectionString()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:default:ConnectionString"] = "Host=pg1;Database=app;"
            })
            .Build();

        MConnectionStringProvider provider = new(config);

        string result = provider.GetConnectionString("default");

        result.Should().Be("Host=pg1;Database=app;");
    }

    [Fact]
    public void GetConnectionString_WhenInRootKey_FallsBackToDirectConfigurationKey()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["reporting:ConnectionString"] = "Host=pg2;Database=reports;"
            })
            .Build();

        MConnectionStringProvider provider = new(config);

        string result = provider.GetConnectionString("reporting", enableMasterSlave: true, readOnly: true);

        result.Should().Be("Host=pg2;Database=reports;");
    }

    [Fact]
    public void GetConnectionString_WhenMissing_ReturnsEmptyString()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        MConnectionStringProvider provider = new(config);

        string result = provider.GetConnectionString("missing");

        result.Should().BeEmpty();
    }
}
