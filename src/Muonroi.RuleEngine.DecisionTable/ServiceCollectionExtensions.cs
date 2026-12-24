using Muonroi.RuleEngine.Abstractions.Execution;

using System.Reflection;

namespace Muonroi.RuleEngine.DecisionTable;

/// <summary>
/// Dependency injection helpers for the decision table engine.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers decision table services and storage.
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configure">Optional configuration action for engine options.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddDecisionTableEngine(
        this IServiceCollection services,
        Action<DecisionTableEngineOptions>? configure = null)
    {
        DecisionTableEngineOptions options = new();
        configure?.Invoke(options);

        services.AddSingleton(Options.Create(options));
        services.TryAddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.TryAddSingleton<IMDateTimeService, MDateTimeService>();

        if (options.ConfigureDbContext is not null)
        {
            Action<DbContextOptionsBuilder> configureDbContext = options.ConfigureDbContext;
            services.AddDbContext<DecisionTableDbContext>((_, db) =>
            {
                configureDbContext(db);
            });
            services.AddScoped<IDecisionTableStore, EfCoreDecisionTableStore>();
            services.AddHostedService<DecisionTableDatabaseMigrator>();
        }
        else if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddDbContext<DecisionTableDbContext>((_, db) =>
            {
                InvokeEfProviderExtension(
                    db,
                    "Npgsql.EntityFrameworkCore.PostgreSQL",
                    "Microsoft.EntityFrameworkCore.NpgsqlDbContextOptionsBuilderExtensions",
                    "UseNpgsql",
                    connectionString);
            });
            services.AddScoped<IDecisionTableStore, EfCoreDecisionTableStore>();
            services.AddHostedService<DecisionTableDatabaseMigrator>();
        }
        else if (!string.IsNullOrWhiteSpace(options.SqlServerConnectionString))
        {
            string connectionString = options.SqlServerConnectionString;
            services.AddDbContext<DecisionTableDbContext>((_, db) =>
            {
                InvokeEfProviderExtension(
                    db,
                    "Microsoft.EntityFrameworkCore.SqlServer",
                    "Microsoft.EntityFrameworkCore.SqlServerDbContextOptionsExtensions",
                    "UseSqlServer",
                    connectionString);
            });
            services.AddScoped<IDecisionTableStore, EfCoreDecisionTableStore>();
            services.AddHostedService<DecisionTableDatabaseMigrator>();
        }
        else
        {
            services.AddSingleton<IDecisionTableStore, InMemoryDecisionTableStore>();
        }

        services.AddSingleton<SimplifiedFeelCellEvaluator>();
        services.AddSingleton<IFeelCellEvaluator, FullFeelCellEvaluator>();
        services.AddSingleton<DecisionTableValidator>();
        services.AddSingleton<OverlapDetector>();
        services.AddSingleton<MultiColumnOverlapDetector>();
        services.AddSingleton<RedundancyDetector>();
        services.AddSingleton<GapDetector>();
        services.AddSingleton<DecisionTableStaticAnalyzer>();
        services.AddSingleton<IRuleStaticAnalyzer>(
            sp => sp.GetRequiredService<DecisionTableStaticAnalyzer>());
        // Singleton so idempotency keys dedupe across requests/scopes.
        // TryAdd: a host-registered shared store (DB/Redis) wins.
        services.TryAddSingleton<IRuleIdempotencyStore, InMemoryDecisionIdempotencyStore>();
        services.AddSingleton<IDecisionTableExecutor, DecisionTableExecutor>();
        services.AddSingleton<DecisionTableDiffer>();
        services.AddSingleton<IDecisionTableConverter, DecisionTableToJsonConverter>();
        services.AddSingleton<DecisionTableToRuleConverter>();
        services.AddSingleton<ExcelToDecisionTableConverter>();
        services.AddSingleton<DecisionTableJsonSerializer>();
        services.AddSingleton<DecisionTableXmlSerializer>();

        // DMN 1.3 import/export are available as static utility classes:
        //   DmnExporter.ExportToDmnXml(table)    — model → DMN 1.3 XML
        //   DmnImporter.ImportFromDmnXml(xml)    — DMN 1.3 XML → model
        //   DmnHitPolicyMapper.ToDmnString(...)  — bidirectional hit policy mapping
        return services;
    }

    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Throws InvalidOperationException with NuGet installation guidance when the host application has not referenced the requested optional EF Core database provider.")]
    private static void InvokeEfProviderExtension(
        DbContextOptionsBuilder db,
        string assemblyName,
        string extensionTypeName,
        string methodName,
        string connectionString)
    {
        Assembly providerAssembly;
        try
        {
            providerAssembly = Assembly.Load(new AssemblyName(assemblyName));
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            throw new InvalidOperationException(
                $"EF Core database provider assembly '{assemblyName}' is required for '{methodName}', but could not be loaded ({ex.Message}). " +
                $"Install the '{assemblyName}' NuGet package in your host application, or configure EF Core directly via '{nameof(DecisionTableEngineOptions)}.{nameof(DecisionTableEngineOptions.ConfigureDbContext)}'.",
                ex);
        }

        Type? extensionType = providerAssembly.GetType(extensionTypeName, throwOnError: false);
        if (extensionType is null)
        {
            throw new InvalidOperationException(
                $"Could not find EF Core provider extension type '{extensionTypeName}' in assembly '{assemblyName}'. " +
                $"Install a compatible version of '{assemblyName}' or configure EF Core directly via '{nameof(DecisionTableEngineOptions)}.{nameof(DecisionTableEngineOptions.ConfigureDbContext)}'.");
        }

        MethodInfo? method = extensionType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m =>
            {
                if (!string.Equals(m.Name, methodName, StringComparison.Ordinal) || m.IsGenericMethod)
                {
                    return false;
                }

                ParameterInfo[] parameters = m.GetParameters();
                return parameters.Length is 2 or 3
                    && parameters[0].ParameterType == typeof(DbContextOptionsBuilder)
                    && parameters[1].ParameterType == typeof(string);
            });

        if (method is null)
        {
            throw new InvalidOperationException(
                $"Could not find '{extensionTypeName}.{methodName}(DbContextOptionsBuilder, string, ...)' in assembly '{assemblyName}'. " +
                $"Install a compatible version of '{assemblyName}' or configure EF Core directly via '{nameof(DecisionTableEngineOptions)}.{nameof(DecisionTableEngineOptions.ConfigureDbContext)}'.");
        }

        ParameterInfo[] methodParameters = method.GetParameters();
        object?[] args = methodParameters.Length == 2
            ? [db, connectionString]
            : [db, connectionString, null];

        method.Invoke(null, args);
    }
}
