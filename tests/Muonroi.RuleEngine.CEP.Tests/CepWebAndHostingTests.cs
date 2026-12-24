using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.Models;
using Muonroi.RuleEngine.CEP.Contributors;

namespace Muonroi.RuleEngine.CEP.Tests;

public sealed class CepWebAndHostingTests
{
    [Fact]
    public void TelemetryDescriptor_ExposesCepActivitySourceAndMeterNames()
    {
        CepTelemetryDescriptor descriptor = new();

        Assert.Contains(CepMetrics.ActivitySourceName, descriptor.ActivitySourceNames);
        Assert.Contains(CepMetrics.MeterName, descriptor.MeterNames);
    }

    [Fact]
    public void AddCepWeb_NullServices_ThrowsMArgumentException()
    {
        IServiceCollection? services = null;

        Assert.Throws<MArgumentException>(() => services!.AddCepWeb());
    }

    [Fact]
    public void AddCepWeb_DefaultOptions_RegistersInMemoryRepositoryAndManifestContributor()
    {
        ServiceCollection services = new();

        services.AddCepWeb();

        ServiceDescriptor repoDescriptor = Assert.Single(services, x => x.ServiceType == typeof(ICepConfigRepository));
        Assert.Equal(ServiceLifetime.Singleton, repoDescriptor.Lifetime);
        Assert.Equal(typeof(InMemoryCepConfigRepository), repoDescriptor.ImplementationType);
        Assert.Contains(
            services,
            x => x.ServiceType == typeof(IUiEngineManifestContributor) &&
                 x.ImplementationType == typeof(CepManifestContributor));
    }

    [Fact]
    public void AddCepWeb_ConfigureDbContext_ConfiguresDbContextRepositoryAndMigrator()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMediator, StubMediator>();

        services.AddCepWeb(options =>
            options.ConfigureDbContext = db => db.UseSqlite("DataSource=:memory:"));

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
    public void AddCepWeb_PostgresConnectionString_RegistersEfCoreServicesAndRequiresNpgsqlProvider()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMediator, StubMediator>();

        services.AddCepWeb(options =>
            options.PostgresConnectionString = "Host=127.0.0.1;Database=cep_test;Username=postgres;Password=test");

        ServiceDescriptor repoDescriptor = Assert.Single(services, x => x.ServiceType == typeof(ICepConfigRepository));
        Assert.Equal(ServiceLifetime.Scoped, repoDescriptor.Lifetime);
        Assert.Equal(typeof(EfCoreCepConfigRepository), repoDescriptor.ImplementationType);
        Assert.Contains(
            services,
            x => x.ServiceType == typeof(IHostedService) &&
                 x.ImplementationType == typeof(CepConfigDatabaseMigrator));

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<DbContextOptions<CepConfigDbContext>>());
        Assert.Contains("Npgsql.EntityFrameworkCore.PostgreSQL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddCepWeb_SqlServerConnectionString_RegistersEfCoreServicesAndRequiresSqlServerProvider()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMediator, StubMediator>();

        services.AddCepWeb(options =>
            options.SqlServerConnectionString = "Server=127.0.0.1;Database=cep_test;Trusted_Connection=False;User Id=sa;Password=TestPassword1!;");

        ServiceDescriptor repoDescriptor = Assert.Single(services, x => x.ServiceType == typeof(ICepConfigRepository));
        Assert.Equal(ServiceLifetime.Scoped, repoDescriptor.Lifetime);
        Assert.Equal(typeof(EfCoreCepConfigRepository), repoDescriptor.ImplementationType);
        Assert.Contains(
            services,
            x => x.ServiceType == typeof(IHostedService) &&
                 x.ImplementationType == typeof(CepConfigDatabaseMigrator));

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<DbContextOptions<CepConfigDbContext>>());
        Assert.Contains("Microsoft.EntityFrameworkCore.SqlServer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CepDevelopmentAuthHandler_NullContext_ThrowsMArgumentException()
    {
        CepDevelopmentAuthHandler handler = new(
            Microsoft.Extensions.Options.Options.Create(new CepOptions { AllowAnonymousRuleStudioInDevelopment = true }),
            new FakeHostEnvironment(Environments.Development));

        await Assert.ThrowsAsync<MArgumentException>(() => handler.HandleAsync(null!));
    }

    [Fact]
    public async Task CepDevelopmentAuthHandler_NullHostEnvironment_DoesNotSucceed()
    {
        CepDevelopmentAuthHandler handler = new(
            Microsoft.Extensions.Options.Options.Create(new CepOptions { AllowAnonymousRuleStudioInDevelopment = true }),
            hostEnvironment: null);

        AuthorizationHandlerContext context = CreateAuthContext(CreateEndpointForController(typeof(CepController)));

        await handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task CepDevelopmentAuthHandler_EndpointResource_SucceedsForCepController()
    {
        CepDevelopmentAuthHandler handler = new(
            Microsoft.Extensions.Options.Options.Create(new CepOptions { AllowAnonymousRuleStudioInDevelopment = true }),
            new FakeHostEnvironment(Environments.Development));

        AuthorizationHandlerContext context = CreateAuthContext(CreateEndpointForController(typeof(CepController)));

        await handler.HandleAsync(context);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task CepDevelopmentAuthHandler_AuthorizationFilterContextResource_SucceedsForCepController()
    {
        CepDevelopmentAuthHandler handler = new(
            Microsoft.Extensions.Options.Options.Create(new CepOptions { AllowAnonymousRuleStudioInDevelopment = true }),
            new FakeHostEnvironment(Environments.Development));

        DefaultHttpContext httpContext = new();
        httpContext.SetEndpoint(CreateEndpointForController(typeof(CepController)));
        ActionContext actionContext = new(httpContext, new RouteData(), new ActionDescriptor());
        AuthorizationFilterContext filterContext = new(actionContext, []);

        AuthorizationHandlerContext context = CreateAuthContext(filterContext);

        await handler.HandleAsync(context);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task CepDevelopmentAuthHandler_UnsupportedResourceOrMissingMetadata_DoesNotSucceed()
    {
        CepDevelopmentAuthHandler handler = new(
            Microsoft.Extensions.Options.Options.Create(new CepOptions { AllowAnonymousRuleStudioInDevelopment = true }),
            new FakeHostEnvironment(Environments.Development));

        AuthorizationHandlerContext unknownResourceContext = CreateAuthContext("not-an-endpoint");
        await handler.HandleAsync(unknownResourceContext);
        Assert.False(unknownResourceContext.HasSucceeded);

        AuthorizationHandlerContext nullResourceContext = CreateAuthContext(null);
        await handler.HandleAsync(nullResourceContext);
        Assert.False(nullResourceContext.HasSucceeded);

        Endpoint noMetadataEndpoint = new(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "empty");
        AuthorizationHandlerContext noMetadataContext = CreateAuthContext(noMetadataEndpoint);
        await handler.HandleAsync(noMetadataContext);
        Assert.False(noMetadataContext.HasSucceeded);
    }

    [Fact]
    public async Task CepConfigDatabaseMigrator_SkipsWhenNoConnectionStringOrAutoMigrateDisabled()
    {
        using ServiceProvider emptyProvider = new ServiceCollection().BuildServiceProvider();

        CepConfigDatabaseMigrator noConnMigrator = new(
            emptyProvider,
            Microsoft.Extensions.Options.Options.Create(new CepOptions()));
        await noConnMigrator.StartAsync(CancellationToken.None);
        await noConnMigrator.StopAsync(CancellationToken.None);

        CepConfigDatabaseMigrator postgresDisabledMigrator = new(
            emptyProvider,
            Microsoft.Extensions.Options.Options.Create(new CepOptions
            {
                PostgresConnectionString = "Host=localhost;Database=cep;",
                AutoMigrateDatabase = false
            }));
        await postgresDisabledMigrator.StartAsync(CancellationToken.None);

        CepConfigDatabaseMigrator sqlServerDisabledMigrator = new(
            emptyProvider,
            Microsoft.Extensions.Options.Options.Create(new CepOptions
            {
                SqlServerConnectionString = "Server=localhost;Database=cep;",
                AutoMigrateDatabase = false
            }));
        await sqlServerDisabledMigrator.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CepConfigDatabaseMigrator_EnsuresCreated_WhenAutoMigrateEnabledAndNoMigrations()
    {
        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton<IMediator, StubMediator>();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new CepOptions
        {
            SqlServerConnectionString = "Server=localhost;Database=cep;",
            Schema = null,
            AutoMigrateDatabase = true
        }));
        services.AddDbContext<CepConfigDbContext>(opts => opts.UseSqlite(connection));

        using ServiceProvider provider = services.BuildServiceProvider();
        CepConfigDatabaseMigrator migrator = new(
            provider,
            provider.GetRequiredService<IOptions<CepOptions>>());

        await migrator.StartAsync(CancellationToken.None);

        using IServiceScope scope = provider.CreateScope();
        CepConfigDbContext db = scope.ServiceProvider.GetRequiredService<CepConfigDbContext>();
        Assert.True(await db.Database.CanConnectAsync());
        Assert.Empty(await db.Configs.ToListAsync());

        await migrator.StopAsync(CancellationToken.None);
    }

    private static AuthorizationHandlerContext CreateAuthContext(object? resource)
    {
        return new AuthorizationHandlerContext(
            [new DenyAnonymousAuthorizationRequirement()],
            new ClaimsPrincipal(new ClaimsIdentity()),
            resource);
    }

    private static Endpoint CreateEndpointForController(Type controllerType)
    {
        ControllerActionDescriptor descriptor = new()
        {
            ControllerTypeInfo = controllerType.GetTypeInfo()
        };
        return new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(descriptor),
            controllerType.Name);
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "CepTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
