namespace Muonroi.Tenancy.SiteProfile.Web;

/// <summary>
/// Extension methods for registering per-site raw SQL / Dapper infrastructure.
/// Mirrors <see cref="SiteProfileDbContextExtensions.AddSiteDbInfrastructure"/> for SQL executor consumers.
/// </summary>
public static class SiteProfileDapperExtensions
{
    /// <summary>
    /// One-call setup for per-site SQL data access infrastructure.
    ///
    /// Registers:
    /// <list type="bullet">
    ///   <item>A scoped <see cref="ISiteConnectionStringProvider"/> — resolves write and read connection strings
    ///     per-request from the current site context, used by site SQL executor implementations.</item>
    ///   <item>A scoped <see cref="ISiteSqlExecutor"/> — resolved per-request via <see cref="ISiteProfileResolver"/>
    ///     from keyed registrations. Each site profile must register:
    ///     <c>services.AddKeyedScoped&lt;ISiteSqlExecutor, TImpl&gt;("SITE_CODE")</c></item>
    ///   <item>A scoped <see cref="ISiteSqlReadExecutor"/> — resolved per-request via <see cref="ISiteProfileResolver"/>
    ///     from keyed registrations. Falls back to the write <see cref="ISiteSqlExecutor"/> if it implements
    ///     <see cref="ISiteSqlReadExecutor"/> (common pattern: read impl also registers the write key).
    ///     Each site profile may register:
    ///     <c>services.AddKeyedScoped&lt;ISiteSqlReadExecutor, TReadImpl&gt;("SITE_CODE")</c></item>
    /// </list>
    ///
    /// Call this ONCE in Program.cs after <c>AddMultiSiteProfiles()</c>.
    ///
    /// <example>
    /// <code>
    /// // Program.cs
    /// services.AddMultiSiteProfiles(configuration, sp => workContextAccessor.WorkContext?.SiteCode, assemblies);
    /// services.AddSiteDapperInfrastructure(o =>
    /// {
    ///     o.WriteConnectionString = sp => workContextAccessor.WorkContext?.ConnectionString!;
    ///     o.ReadConnectionString = sp => workContextAccessor.WorkContext?.ReadOnlyConnectionString;
    ///     o.ConnectionStringTransform = cs => Cryptography.Decrypt(secretKey, cs);
    /// });
    ///
    /// // In each ISiteProfile.RegisterServices():
    /// services.AddKeyedScoped&lt;ISiteSqlExecutor, MySiteSqlExecutor&gt;("SITE_CODE");
    /// services.AddKeyedScoped&lt;ISiteSqlReadExecutor, MySiteSqlReadExecutor&gt;("SITE_CODE");
    ///
    /// // Repository constructor — site-aware, no manual SiteId needed:
    /// public MyRepo(ISiteSqlExecutor sqlExecutor, ISiteSqlReadExecutor sqlReadExecutor) { ... }
    /// </code>
    /// </example>
    /// <seealso cref="AddSiteSqlBuilder"/>
    /// </summary>
    public static IServiceCollection AddSiteDapperInfrastructure(
        this IServiceCollection services,
        Action<SiteDapperInfrastructureOptions> configure)
    {
        var options = new SiteDapperInfrastructureOptions();
        configure(options);

        if (options.WriteConnectionString is null)
            return MGuard.Fail<IServiceCollection>("SiteDapperInfrastructureOptions.WriteConnectionString resolver is required.");

        // Store options as singleton for downstream use by ISiteConnectionStringProvider
        services.AddSingleton(options);

        // Register ISiteConnectionStringProvider as scoped — resolves per-site connection strings.
        services.AddScoped<ISiteConnectionStringProvider>(sp =>
        {
            var opts = sp.GetRequiredService<SiteDapperInfrastructureOptions>();
            return new SiteConnectionStringProvider(opts, sp);
        });

        // Register ISiteSqlExecutor (write) as scoped — resolved by site key from ISiteProfileResolver.
        // Each ISiteProfile.RegisterServices() must register:
        //   services.AddKeyedScoped<ISiteSqlExecutor, TImpl>("SITE_CODE")
        services.AddScoped(sp =>
        {
            string siteId = SiteProfileScope.CurrentProfile?.SiteId
                ?? sp.GetRequiredService<ISiteProfileResolver>().Current.SiteId;

            return sp.GetKeyedService<ISiteSqlExecutor>(siteId)
                ?? sp.GetKeyedService<ISiteSqlExecutor>("default")
                ?? MGuard.Fail<ISiteSqlExecutor>(
                    $"No keyed ISiteSqlExecutor registered for site '{siteId}' or 'default'. " +
                    $"Ensure ISiteProfile.RegisterServices() calls: " +
                    $"services.AddKeyedScoped<ISiteSqlExecutor, TImpl>(\"{siteId}\")");
        });

        // Register ISiteSqlReadExecutor (read replica) as scoped — resolved by site key from ISiteProfileResolver.
        // Falls back to the write ISiteSqlExecutor if it also implements ISiteSqlReadExecutor,
        // or throws if neither keyed ISiteSqlReadExecutor nor a compatible ISiteSqlExecutor is available.
        services.AddScoped(sp =>
        {
            string siteId = SiteProfileScope.CurrentProfile?.SiteId
                ?? sp.GetRequiredService<ISiteProfileResolver>().Current.SiteId;

            // Try keyed ISiteSqlReadExecutor first (dedicated read replica)
            var sqlReadExecutor = sp.GetKeyedService<ISiteSqlReadExecutor>(siteId)
                ?? sp.GetKeyedService<ISiteSqlReadExecutor>("default");

            if (sqlReadExecutor is not null) return sqlReadExecutor;

            // Fall back: check if the write ISiteSqlExecutor also implements ISiteSqlReadExecutor
            var writeExecutor = sp.GetKeyedService<ISiteSqlExecutor>(siteId)
                ?? sp.GetKeyedService<ISiteSqlExecutor>("default");

            if (writeExecutor is ISiteSqlReadExecutor readCapable) return readCapable;

            return MGuard.Fail<ISiteSqlReadExecutor>(
                $"No keyed ISiteSqlReadExecutor registered for site '{siteId}' or 'default'. " +
                $"Either register a dedicated read replica: " +
                $"services.AddKeyedScoped<ISiteSqlReadExecutor, TReadImpl>(\"{siteId}\"), " +
                $"or make your ISiteSqlExecutor implementation also implement ISiteSqlReadExecutor.");
        });

        // Store optional ConnectionStringTransform as keyed singleton for downstream use
        if (options.ConnectionStringTransform is not null)
        {
            services.AddKeyedSingleton(
                "SiteDapper:ConnectionStringTransform",
                options.ConnectionStringTransform);
        }

        return services;
    }

    /// <summary>
    /// Registers SiteSqlBuilder infrastructure:
    /// <list type="bullet">
    ///   <item><see cref="DefaultSiteColumnMap"/> as keyed singleton with key <c>"default"</c> —
    ///     fallback for sites without custom column maps (PascalCase to UPPER_SNAKE_CASE).</item>
    ///   <item><see cref="ISiteColumnMap"/> via <see cref="SiteProfileExtensions.AddSiteResolvedService{TService}"/> —
    ///     resolves the keyed ISiteColumnMap by current site ID, falls back to <c>"default"</c>.</item>
    ///   <item><see cref="SiteSqlBuilder"/> as scoped — receives the site-resolved ISiteColumnMap.</item>
    /// </list>
    ///
    /// Sites override column mappings by registering their custom map in
    /// <see cref="ISiteProfile.RegisterServices"/>:
    /// <code>
    /// services.AddKeyedSingleton&lt;ISiteColumnMap, MySiteColumnMap&gt;("SITE_CODE");
    /// </code>
    ///
    /// Call once in Program.cs after <c>AddMultiSiteProfiles()</c>.
    /// This is an opt-in call, separate from <see cref="AddSiteDapperInfrastructure"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSiteSqlBuilder(this IServiceCollection services)
    {
        // Default column map — PascalCase to UPPER_SNAKE_CASE (fallback for all sites)
        services.AddKeyedSingleton<ISiteColumnMap, DefaultSiteColumnMap>("default");

        // Per-site resolution — tries exact site key, falls back to "default"
        services.AddSiteResolvedService<ISiteColumnMap>();

        // SiteSqlBuilder scoped — receives site-resolved ISiteColumnMap
        services.AddScoped<SiteSqlBuilder>();

        return services;
    }

    // -----------------------------------------------------------------------
    // Internal adapter types
    // -----------------------------------------------------------------------

    /// <summary>
    /// Scoped <see cref="ISiteConnectionStringProvider"/> that delegates to consumer-provided resolvers.
    /// Distinguishes write vs read requests via the connectionName and readOnly flag.
    /// </summary>
    private sealed class SiteConnectionStringProvider(
        SiteDapperInfrastructureOptions options,
        IServiceProvider sp) : ISiteConnectionStringProvider
    {
        public string GetConnectionString(string connectionName, bool enableMasterSlave = false, bool readOnly = false)
        {
            // Determine if this is a read-replica request
            bool isReadRequest = readOnly
                || (!string.IsNullOrEmpty(connectionName)
                    && connectionName.Contains("Read", StringComparison.OrdinalIgnoreCase));

            string? raw = null;

            if (isReadRequest && options.ReadConnectionString is not null)
            {
                raw = options.ReadConnectionString(sp);
            }

            // Fall back to write connection string if no read string configured or not read request
            raw ??= MGuard.NotNull(options.WriteConnectionString)(sp);

            return options.ConnectionStringTransform is not null
                ? options.ConnectionStringTransform(raw)
                : raw;
        }
    }
}
