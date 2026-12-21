using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Authorization;

namespace Muonroi.RuleEngine.CEP;

/// <summary>
/// Service registration helpers for CEP web hosting.
/// </summary>
public static class CepWebExtensions
{
    private const string NpgsqlAssemblyName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string NpgsqlExtensionsTypeName = "Microsoft.EntityFrameworkCore.NpgsqlDbContextOptionsBuilderExtensions";
    private const string SqlServerAssemblyName = "Microsoft.EntityFrameworkCore.SqlServer";
    private const string SqlServerExtensionsTypeName = "Microsoft.EntityFrameworkCore.SqlServerDbContextOptionsExtensions";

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

        if (options.ConfigureDbContext is not null)
        {
            Action<DbContextOptionsBuilder> configureDbContext = options.ConfigureDbContext;
            services.AddDbContext<CepConfigDbContext>((_, db) => configureDbContext(db));
            services.TryAddScoped<ICepConfigRepository, EfCoreCepConfigRepository>();
            services.AddHostedService<CepConfigDatabaseMigrator>();
        }
        else if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddDbContext<CepConfigDbContext>((_, db) =>
                InvokeRelationalProvider(db, connectionString, NpgsqlAssemblyName, NpgsqlExtensionsTypeName, "UseNpgsql"));
            services.TryAddScoped<ICepConfigRepository, EfCoreCepConfigRepository>();
            services.AddHostedService<CepConfigDatabaseMigrator>();
        }
        else if (!string.IsNullOrWhiteSpace(options.SqlServerConnectionString))
        {
            string connectionString = options.SqlServerConnectionString;
            services.AddDbContext<CepConfigDbContext>((_, db) =>
                InvokeRelationalProvider(db, connectionString, SqlServerAssemblyName, SqlServerExtensionsTypeName, "UseSqlServer"));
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

    [SuppressMessage(
        "Muonroi.CodeStandards",
        "MSTD0001",
        Justification = "Throws InvalidOperationException with installation instructions when an optional EF Core provider package is not loaded.")]
    private static void InvokeRelationalProvider(
        DbContextOptionsBuilder builder,
        string connectionString,
        string providerAssemblyName,
        string extensionTypeName,
        string methodName)
    {
        (Assembly? providerAssembly, Exception? loadError) = TryLoadProviderAssembly(providerAssemblyName);
        Type? extensionType = providerAssembly?.GetType(extensionTypeName, throwOnError: false);

        MethodInfo? useMethod = extensionType?.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m =>
                string.Equals(m.Name, methodName, StringComparison.Ordinal)
                && !m.IsGenericMethodDefinition
                && m.GetParameters() is { Length: >= 2 } parameters
                && parameters[0].ParameterType == typeof(DbContextOptionsBuilder)
                && parameters[1].ParameterType == typeof(string));

        if (useMethod is null)
        {
            throw new InvalidOperationException(
                $"EF Core provider '{providerAssemblyName}' is not loaded and '{methodName}' could not be invoked. " +
                $"Install the '{providerAssemblyName}' NuGet package or configure persistence explicitly via " +
                $"CepOptions.{nameof(CepOptions.ConfigureDbContext)}.",
                loadError);
        }

        ParameterInfo[] methodParameters = useMethod.GetParameters();
        object?[] invokeArgs = new object?[methodParameters.Length];
        invokeArgs[0] = builder;
        invokeArgs[1] = connectionString;
        for (int i = 2; i < methodParameters.Length; i++)
        {
            invokeArgs[i] = methodParameters[i].HasDefaultValue ? methodParameters[i].DefaultValue : null;
        }

        try
        {
            useMethod.Invoke(null, invokeArgs);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }
    }

    private static (Assembly? Assembly, Exception? Error) TryLoadProviderAssembly(string assemblyName)
    {
        Assembly? loaded = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));
        if (loaded is not null)
        {
            return (loaded, null);
        }

        try
        {
            return (Assembly.Load(new AssemblyName(assemblyName)), null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            // Optional EF Core provider package is not installed; return error so caller surfaces it in InvalidOperationException.
            return (null, ex);
        }
    }
}
