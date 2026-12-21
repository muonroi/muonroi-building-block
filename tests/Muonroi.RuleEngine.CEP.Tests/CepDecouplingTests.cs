using System.Reflection;
using Microsoft.Extensions.Hosting;

namespace Muonroi.RuleEngine.CEP.Tests;

public sealed class CepDecouplingTests
{
    [Fact]
    public void CepAssembly_HasZeroDatabaseProviderReferences()
    {
        string[] forbiddenPatterns =
        [
            "Npgsql",
            "SqlServer",
            "Muonroi.Data.EntityFrameworkCore.PostgreSQL",
            "Muonroi.Data.EntityFrameworkCore.SqlServer"
        ];

        Assembly cepAssembly = typeof(CepWebExtensions).Assembly;
        string[] referencedNames = cepAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        string[] violations = referencedNames
            .Where(name => forbiddenPatterns.Any(pattern =>
                name.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void AddCepWeb_ConfigureDbContext_TakesPrecedenceAndConfiguresEfCorePersistence()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMediator, StubMediator>();

        services.AddCepWeb(options =>
        {
            options.PostgresConnectionString = "Host=127.0.0.1;Database=ignored;Username=postgres;Password=test";
            options.ConfigureDbContext = db => db.UseSqlite("DataSource=:memory:");
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        DbContextOptions<CepConfigDbContext> dbOptions =
            scope.ServiceProvider.GetRequiredService<DbContextOptions<CepConfigDbContext>>();

        Assert.NotNull(dbOptions);
        ServiceDescriptor repoDescriptor = Assert.Single(services, x => x.ServiceType == typeof(ICepConfigRepository));
        Assert.Equal(ServiceLifetime.Scoped, repoDescriptor.Lifetime);
        Assert.Equal(typeof(EfCoreCepConfigRepository), repoDescriptor.ImplementationType);
        Assert.Contains(
            services,
            x => x.ServiceType == typeof(IHostedService) &&
                 x.ImplementationType == typeof(CepConfigDatabaseMigrator));
    }

    [Fact]
    public void AddCepWeb_PostgresConnectionString_WhenProviderNotLoaded_ThrowsClearInvalidOperationException()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMediator, StubMediator>();

        services.AddCepWeb(options =>
            options.PostgresConnectionString = "Host=127.0.0.1;Database=cep_test;Username=postgres;Password=test");

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<DbContextOptions<CepConfigDbContext>>());

        Assert.Contains("Npgsql.EntityFrameworkCore.PostgreSQL", ex.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(CepOptions.ConfigureDbContext), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddCepWeb_SqlServerConnectionString_WhenProviderNotLoaded_ThrowsClearInvalidOperationException()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMediator, StubMediator>();

        services.AddCepWeb(options =>
            options.SqlServerConnectionString = "Server=127.0.0.1;Database=cep_test;Trusted_Connection=False;User Id=sa;Password=TestPassword1!;");

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<DbContextOptions<CepConfigDbContext>>());

        Assert.Contains("Microsoft.EntityFrameworkCore.SqlServer", ex.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(CepOptions.ConfigureDbContext), ex.Message, StringComparison.Ordinal);
    }
}
