using Microsoft.AspNetCore.Authorization;

namespace Muonroi.RuleEngine.CEP;

/// <summary>
/// Service registration helpers for CEP web hosting.
/// </summary>
public static class CepWebExtensions
{
    /// <summary>
    /// Registers CEP services, repositories, and controllers for web applications.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional CEP configuration delegate.</param>
    /// <returns>The updated service collection.</returns>
    public static IServiceCollection AddCepWeb(
        this IServiceCollection services,
        Action<CepOptions>? configure = null)
    {
        MGuard.NotNull(services);

        CepOptions options = new();
        configure?.Invoke(options);

        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        services.AddAuthorizationCore();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, CepDevelopmentAuthHandler>());
        services.TryAddSingleton<IMDateTimeService, MDateTimeService>();
        services.TryAddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.TryAddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            services.AddDbContext<CepConfigDbContext>((_, db) =>
            {
                db.UseNpgsql(options.PostgresConnectionString);
            });
            services.TryAddScoped<ICepConfigRepository, EfCoreCepConfigRepository>();
            services.AddHostedService<CepConfigDatabaseMigrator>();
        }
        else if (!string.IsNullOrWhiteSpace(options.SqlServerConnectionString))
        {
            services.AddDbContext<CepConfigDbContext>((_, db) =>
            {
                db.UseSqlServer(options.SqlServerConnectionString);
            });
            services.TryAddScoped<ICepConfigRepository, EfCoreCepConfigRepository>();
            services.AddHostedService<CepConfigDatabaseMigrator>();
        }
        else
        {
            services.TryAddSingleton<ICepConfigRepository, InMemoryCepConfigRepository>();
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUiEngineManifestContributor, Contributors.CepManifestContributor>());
        services.AddControllers().AddApplicationPart(typeof(Controllers.CepController).Assembly);
        return services;
    }
}
