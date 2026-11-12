using Microsoft.EntityFrameworkCore.Diagnostics;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Muonroi.SecurityTesting.Hosting;

/// <summary>
/// Deterministic in-process <see cref="WebApplicationFactory{TEntryPoint}"/> for Muonroi API security and validation testing.
/// Configures synchronous <see cref="IMLog{T}"/> logging, replaces external messaging/job/cache/HTTP dependencies
/// with in-memory sandbox spies, provisions relational SQLite in-memory (or PostgreSQL / SQL Server Testcontainers),
/// and auto-wires <c>Muonroi.SecurityTesting.Enterprise</c> when installed.
/// </summary>
/// <typeparam name="TEntryPoint">Application entry point or marker class.</typeparam>
public class MuonroiSecurityWebAppFactory<TEntryPoint> : WebApplicationFactory<TEntryPoint>, ISecurityTestHostContext
    where TEntryPoint : class
{
    private readonly SandboxOutboundHttpSpy _outboundHttpSpy = new();
    private readonly SandboxMessageRouterSpy _messageRouterSpy = new();
    private readonly SandboxBackgroundJobSpy _backgroundJobSpy = new();
    private readonly ConcurrentDictionary<string, object?> _properties = new(StringComparer.OrdinalIgnoreCase);

    private SqliteConnection? _sqliteConnection;
    private PostgreSqlContainer? _postgresContainer;
    private MsSqlContainer? _msSqlContainer;
    private string? _containerConnectionString;
    private IReadOnlyList<Type> _discoveredDbContextTypes = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="MuonroiSecurityWebAppFactory{TEntryPoint}"/> class with default options.
    /// </summary>
    public MuonroiSecurityWebAppFactory()
        : this(new MuonroiSecurityTestOptions(), null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MuonroiSecurityWebAppFactory{TEntryPoint}"/> class.
    /// </summary>
    /// <param name="options">Security test host options.</param>
    /// <param name="configureAdditionalTestServices">Optional test service override callback.</param>
    public MuonroiSecurityWebAppFactory(
        MuonroiSecurityTestOptions options,
        Action<IServiceCollection>? configureAdditionalTestServices = null)
    {
        SecurityOptions = MGuard.NotNull(options);
        ConfigureAdditionalTestServices = configureAdditionalTestServices;

        _properties[SandboxPropertyKeys.OutboundHttpUris] = _outboundHttpSpy.AttemptedUris;
        _properties[SandboxPropertyKeys.OutboundHttpRequests] = _outboundHttpSpy.AttemptedRequests;
        _properties[SandboxPropertyKeys.RoutedMessages] = _messageRouterSpy.RoutedMessages;
        _properties[SandboxPropertyKeys.ScheduledJobs] = _backgroundJobSpy.ScheduledJobs;
    }

    /// <summary>
    /// Gets the active <see cref="MuonroiSecurityTestOptions"/> governing this factory.
    /// </summary>
    public MuonroiSecurityTestOptions SecurityOptions { get; }

    /// <summary>
    /// Gets or sets an optional callback invoked during <see cref="ConfigureWebHost"/> to register or override test services.
    /// </summary>
    public Action<IServiceCollection>? ConfigureAdditionalTestServices { get; set; }

    /// <summary>
    /// Gets the outbound HTTP spy capturing blocked external <see cref="HttpClient"/> calls.
    /// </summary>
    public SandboxOutboundHttpSpy OutboundHttpSpy => _outboundHttpSpy;

    /// <summary>
    /// Gets the in-memory message router spy capturing routed messages.
    /// </summary>
    public SandboxMessageRouterSpy MessageRouterSpy => _messageRouterSpy;

    /// <summary>
    /// Gets the in-memory background job spy capturing scheduled jobs.
    /// </summary>
    public SandboxBackgroundJobSpy BackgroundJobSpy => _backgroundJobSpy;

    /// <inheritdoc />
    public IDictionary<string, object?> Properties => _properties;

    /// <inheritdoc />
    HttpClient ISecurityTestHostContext.CreateClient() => CreateSecurityClient();

    /// <summary>
    /// Creates an in-process <see cref="HttpClient"/> pre-populated with <see cref="MuonroiSecurityTestOptions.DefaultHeaders"/>.
    /// </summary>
    /// <returns>An in-process <see cref="HttpClient"/>.</returns>
    public HttpClient CreateSecurityClient()
    {
        HttpClient client = CreateClient();
        foreach ((string key, string value) in SecurityOptions.DefaultHeaders)
        {
            if (!client.DefaultRequestHeaders.Contains(key))
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation(key, value);
            }
        }

        return client;
    }

    /// <inheritdoc />
    protected override IHostBuilder? CreateHostBuilder()
    {
        IHostBuilder? hostBuilder = base.CreateHostBuilder();
        if (hostBuilder is not null)
        {
            return hostBuilder;
        }

        if (HasStartupMethods(typeof(TEntryPoint)))
        {
            return Host.CreateDefaultBuilder()
                .ConfigureWebHostDefaults(static webBuilder =>
                {
                    webBuilder.UseContentRoot(AppContext.BaseDirectory);
                    webBuilder.UseStartup<TEntryPoint>();
                });
        }

        return null;
    }

    /// <inheritdoc />
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        MGuard.NotNull(builder);

        string? webContentRoot = builder.GetSetting(WebHostDefaults.ContentRootKey);
        if (string.IsNullOrWhiteSpace(webContentRoot) || !Directory.Exists(webContentRoot))
        {
            builder.UseContentRoot(AppContext.BaseDirectory);
        }

        if (!string.IsNullOrWhiteSpace(SecurityOptions.EnvironmentName))
        {
            builder.UseEnvironment(SecurityOptions.EnvironmentName);
        }

        EnsureDatabaseInfrastructureStarted();

        if (!string.IsNullOrWhiteSpace(_containerConnectionString))
        {
            string connStr = _containerConnectionString;
            string dbType = SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.PostgreSqlTestcontainer
                ? "PostgreSql"
                : "SqlServer";

            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                Dictionary<string, string?> overrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["ConnectionStrings:DefaultConnection"] = connStr,
                    ["DatabaseConfigs:DbType"] = dbType,
                    ["DatabaseConfigs:ConnectionStrings:PostgreSqlConnectionString"] = connStr,
                    ["DatabaseConfigs:ConnectionStrings:SqlServerConnectionString"] = connStr
                };
                configBuilder.AddInMemoryCollection(overrides);
            });
        }

        builder.ConfigureLogging(logging =>
        {
            logging.AddMuonroiLogging(useAsyncQueue: false);
        });

        builder.ConfigureTestServices(services =>
        {
            EnforceSynchronousMuonroiLogging(services);
            RegisteredHostServiceCatalog catalog = CaptureHostServiceCatalog(services);
            _discoveredDbContextTypes = catalog.DbContextTypes;
            services.RemoveAll<RegisteredHostServiceCatalog>();
            services.AddSingleton(catalog);

            ReplaceSandboxInfrastructure(services);
            ReconfigureDatabaseProviders(services, catalog.DbContextTypes);

            services.AddMuonroiSecurityTesting();
            services.RemoveAll<MuonroiSecurityTestOptions>();
            services.AddSingleton(SecurityOptions);

            ConfigureAdditionalTestServices?.Invoke(services);

            if (SecurityOptions.EnableEnterprisePluginIfRegistered)
            {
                TryAutoWireEnterpriseAssembly(services);
            }
        });
    }

    /// <inheritdoc />
    protected override IHost CreateHost(IHostBuilder builder)
    {
        MGuard.NotNull(builder);

        if (!string.IsNullOrWhiteSpace(SecurityOptions.EnvironmentName))
        {
            builder.UseEnvironment(SecurityOptions.EnvironmentName);
        }

        builder.ConfigureHostConfiguration(static configBuilder =>
        {
            IConfigurationRoot snapshot = configBuilder.Build();
            string? configuredRoot = snapshot[HostDefaults.ContentRootKey];
            if (!string.IsNullOrWhiteSpace(configuredRoot) && !Directory.Exists(configuredRoot))
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [HostDefaults.ContentRootKey] = AppContext.BaseDirectory
                });
            }
        });

        IHost host = base.CreateHost(builder);

        if (SecurityOptions.DatabaseProvider != SecurityDatabaseProvider.UseApplicationDefault
            && _discoveredDbContextTypes.Count > 0)
        {
            InitializeRelationalSchemas(host.Services);
        }

        return host;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _sqliteConnection?.Dispose();
            _sqliteConnection = null;

            if (_postgresContainer is not null)
            {
                _postgresContainer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _postgresContainer = null;
            }

            if (_msSqlContainer is not null)
            {
                _msSqlContainer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _msSqlContainer = null;
            }
        }
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);

        if (_sqliteConnection is not null)
        {
            await _sqliteConnection.DisposeAsync().ConfigureAwait(false);
            _sqliteConnection = null;
        }

        if (_postgresContainer is not null)
        {
            await _postgresContainer.DisposeAsync().ConfigureAwait(false);
            _postgresContainer = null;
        }

        if (_msSqlContainer is not null)
        {
            await _msSqlContainer.DisposeAsync().ConfigureAwait(false);
            _msSqlContainer = null;
        }

        GC.SuppressFinalize(this);
    }

    private void EnsureDatabaseInfrastructureStarted()
    {
        switch (SecurityOptions.DatabaseProvider)
        {
            case SecurityDatabaseProvider.SqliteInMemory:
                if (_sqliteConnection is null)
                {
                    _sqliteConnection = new SqliteConnection("DataSource=:memory:");
                    _sqliteConnection.Open();
                }

                break;

            case SecurityDatabaseProvider.PostgreSqlTestcontainer:
                if (_postgresContainer is null)
                {
                    _postgresContainer = new PostgreSqlBuilder(SecurityOptions.PostgreSqlContainerImage).Build();
                    _postgresContainer.StartAsync().GetAwaiter().GetResult();
                    _containerConnectionString = _postgresContainer.GetConnectionString();
                }

                break;

            case SecurityDatabaseProvider.MsSqlTestcontainer:
                if (_msSqlContainer is null)
                {
                    _msSqlContainer = new MsSqlBuilder(SecurityOptions.MsSqlContainerImage).Build();
                    _msSqlContainer.StartAsync().GetAwaiter().GetResult();
                    _containerConnectionString = _msSqlContainer.GetConnectionString();
                }

                break;

            case SecurityDatabaseProvider.UseApplicationDefault:
                break;
        }
    }

    private static void EnforceSynchronousMuonroiLogging(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            string? implName = d.ImplementationType?.Name;
            string serviceName = d.ServiceType.Name;

            if (string.Equals(implName, "LogBackgroundProcessor", StringComparison.Ordinal)
                || string.Equals(serviceName, "IMuonroiLogQueue", StringComparison.Ordinal)
                || string.Equals(serviceName, "DiskBufferStore", StringComparison.Ordinal))
            {
                services.RemoveAt(i);
            }
        }

        services.TryAddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();
    }

    private static RegisteredHostServiceCatalog CaptureHostServiceCatalog(IServiceCollection services)
    {
        HashSet<Type> dbContextTypes = [];
        bool hasDiagBehavior = false;
        bool hasRealTraceStore = false;

        foreach (ServiceDescriptor d in services)
        {
            Type st = d.ServiceType;
            if (!st.IsAbstract
                && !st.IsGenericTypeDefinition
                && typeof(DbContext).IsAssignableFrom(st)
                && st != typeof(DbContext)
                && st != typeof(MDbContext))
            {
                dbContextTypes.Add(st);
            }
            else if (st.IsGenericType
                && st.GetGenericTypeDefinition() == typeof(DbContextOptions<>)
                && st.GenericTypeArguments[0] is Type optCtxType
                && !optCtxType.IsAbstract
                && optCtxType != typeof(DbContext)
                && optCtxType != typeof(MDbContext))
            {
                dbContextTypes.Add(optCtxType);
            }

            if (d.ImplementationType is Type implType)
            {
                if (implType.IsGenericTypeDefinition
                    && string.Equals(implType.Name, "MDiagnosticsBehavior`2", StringComparison.Ordinal))
                {
                    hasDiagBehavior = true;
                }

                if (st == typeof(ITraceSessionStore)
                    && !string.Equals(implType.Name, "NoOpTraceSessionStore", StringComparison.Ordinal)
                    && !string.Equals(implType.Name, "SensitiveLeakTraceStoreSpy", StringComparison.Ordinal))
                {
                    hasRealTraceStore = true;
                }
            }
            else if (st == typeof(ITraceSessionStore)
                && d.ImplementationInstance is object inst
                && !string.Equals(inst.GetType().Name, "NoOpTraceSessionStore", StringComparison.Ordinal)
                && !string.Equals(inst.GetType().Name, "SensitiveLeakTraceStoreSpy", StringComparison.Ordinal))
            {
                hasRealTraceStore = true;
            }
        }

        return new RegisteredHostServiceCatalog
        {
            DbContextTypes = [.. dbContextTypes],
            HasDiagnosticsPipelineBehavior = hasDiagBehavior,
            HasRealTraceSessionStore = hasRealTraceStore
        };
    }

    private void ReplaceSandboxInfrastructure(IServiceCollection services)
    {
        // 1. Outbound IMessageRouter<T> -> SandboxMessageRouterSpy<T>
        for (int i = services.Count - 1; i >= 0; i--)
        {
            Type st = services[i].ServiceType;
            if ((st.IsGenericTypeDefinition && st == typeof(IMessageRouter<>))
                || (st.IsGenericType && st.GetGenericTypeDefinition() == typeof(IMessageRouter<>)))
            {
                services.RemoveAt(i);
            }
        }

        services.AddSingleton(_messageRouterSpy);
        services.AddSingleton(typeof(IMessageRouter<>), typeof(SandboxMessageRouterSpy<>));

        // 2. IBackgroundJobScheduler -> SandboxBackgroundJobSpy
        services.RemoveAll<IBackgroundJobScheduler>();
        services.AddSingleton(_backgroundJobSpy);
        services.AddSingleton<IBackgroundJobScheduler>(_backgroundJobSpy);

        // 3. IDistributedCache -> deterministic in-memory MemoryDistributedCache
        services.RemoveAll<IDistributedCache>();
        services.AddDistributedMemoryCache();

        // 4. Outbound HttpClient interceptor filter
        services.AddSingleton(_outboundHttpSpy);
        services.AddSingleton<IHttpMessageHandlerBuilderFilter, SandboxHttpMessageHandlerBuilderFilter>();
    }

    private void ReconfigureDatabaseProviders(IServiceCollection services, IReadOnlyList<Type> dbContextTypes)
    {
        if (SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.UseApplicationDefault || dbContextTypes.Count == 0)
        {
            return;
        }

        if (SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.SqliteInMemory && _sqliteConnection is not null)
        {
            MethodInfo? genericHelper = typeof(MuonroiSecurityWebAppFactory<TEntryPoint>).GetMethod(
                nameof(ReplaceDbContextWithSqlite),
                BindingFlags.NonPublic | BindingFlags.Static);

            if (genericHelper is not null)
            {
                foreach (Type ctxType in dbContextTypes)
                {
                    genericHelper.MakeGenericMethod(ctxType).Invoke(null, [services, _sqliteConnection]);
                }
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(_containerConnectionString))
        {
            MethodInfo? genericContainerHelper = typeof(MuonroiSecurityWebAppFactory<TEntryPoint>).GetMethod(
                nameof(ReplaceDbContextWithContainerProvider),
                BindingFlags.NonPublic | BindingFlags.Static);

            if (genericContainerHelper is not null)
            {
                foreach (Type ctxType in dbContextTypes)
                {
                    genericContainerHelper
                        .MakeGenericMethod(ctxType)
                        .Invoke(null, [services, SecurityOptions.DatabaseProvider, _containerConnectionString]);
                }
            }
        }
    }

    private static void ReplaceDbContextWithSqlite<TDbContext>(
        IServiceCollection services,
        SqliteConnection sharedConnection)
        where TDbContext : DbContext
    {
        RemoveExistingDbContextOptions<TDbContext>(services);

        services.AddScoped<DbContextOptions<TDbContext>>(sp =>
        {
            DbContextOptionsBuilder<TDbContext> builder = new();
            builder.UseSqlite(sharedConnection);
            IInterceptor[] interceptors = sp.GetServices<IInterceptor>().ToArray();
            if (interceptors.Length > 0)
            {
                builder.AddInterceptors(interceptors);
            }

            return builder.Options;
        });

        services.AddScoped<DbContextOptions>(sp => sp.GetRequiredService<DbContextOptions<TDbContext>>());
        services.TryAddScoped<TDbContext>();
    }

    private static void ReplaceDbContextWithContainerProvider<TDbContext>(
        IServiceCollection services,
        SecurityDatabaseProvider provider,
        string connectionString)
        where TDbContext : DbContext
    {
        MethodInfo? providerExtension = FindRelationalUseExtension(provider);
        if (providerExtension is null)
        {
            return;
        }

        RemoveExistingDbContextOptions<TDbContext>(services);

        services.AddScoped<DbContextOptions<TDbContext>>(sp =>
        {
            DbContextOptionsBuilder<TDbContext> builder = new();
            ParameterInfo[] parameters = providerExtension.GetParameters();
            object?[] invokeArgs = new object?[parameters.Length];
            invokeArgs[0] = builder;
            invokeArgs[1] = connectionString;
            for (int i = 2; i < parameters.Length; i++)
            {
                invokeArgs[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
            }

            providerExtension.Invoke(null, invokeArgs);
            IInterceptor[] interceptors = sp.GetServices<IInterceptor>().ToArray();
            if (interceptors.Length > 0)
            {
                builder.AddInterceptors(interceptors);
            }

            return builder.Options;
        });

        services.AddScoped<DbContextOptions>(sp => sp.GetRequiredService<DbContextOptions<TDbContext>>());
        services.TryAddScoped<TDbContext>();
    }

    private static MethodInfo? FindRelationalUseExtension(SecurityDatabaseProvider provider)
    {
        (string AssemblyName, string TypeName, string MethodName) target = provider switch
        {
            SecurityDatabaseProvider.PostgreSqlTestcontainer => (
                "Npgsql.EntityFrameworkCore.PostgreSQL",
                "Microsoft.EntityFrameworkCore.NpgsqlDbContextOptionsBuilderExtensions",
                "UseNpgsql"),
            SecurityDatabaseProvider.MsSqlTestcontainer => (
                "Microsoft.EntityFrameworkCore.SqlServer",
                "Microsoft.EntityFrameworkCore.SqlServerDbContextOptionsExtensions",
                "UseSqlServer"),
            _ => (string.Empty, string.Empty, string.Empty)
        };

        if (string.IsNullOrEmpty(target.TypeName))
        {
            return null;
        }

        Assembly? asm = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, target.AssemblyName, StringComparison.OrdinalIgnoreCase));

        Type? extType = asm?.GetType(target.TypeName, throwOnError: false);
        if (extType is null)
        {
            return null;
        }

        return extType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m =>
                string.Equals(m.Name, target.MethodName, StringComparison.Ordinal)
                && !m.IsGenericMethodDefinition
                && m.GetParameters().Length >= 2
                && m.GetParameters()[0].ParameterType == typeof(DbContextOptionsBuilder)
                && m.GetParameters()[1].ParameterType == typeof(string));
    }

    private static void RemoveExistingDbContextOptions<TDbContext>(IServiceCollection services)
        where TDbContext : DbContext
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            Type st = services[i].ServiceType;
            if (st == typeof(DbContextOptions<TDbContext>) || st == typeof(DbContextOptions))
            {
                services.RemoveAt(i);
                continue;
            }

            if (st.IsGenericType
                && st.GenericTypeArguments.Length == 1
                && st.GenericTypeArguments[0] == typeof(TDbContext)
                && st.Name.Contains("IDbContextOptionsConfiguration", StringComparison.Ordinal))
            {
                services.RemoveAt(i);
            }
        }
    }

    private void InitializeRelationalSchemas(IServiceProvider rootServices)
    {
        IMLog<MuonroiSecurityWebAppFactory<TEntryPoint>> logger =
            rootServices.GetService<IMLog<MuonroiSecurityWebAppFactory<TEntryPoint>>>()
            ?? FallbackNullMLog<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance;

        using IServiceScope scope = rootServices.CreateScope();
        foreach (Type ctxType in _discoveredDbContextTypes)
        {
            try
            {
                if (scope.ServiceProvider.GetService(ctxType) is DbContext dbContext)
                {
                    dbContext.Database.EnsureCreated();
                }
            }
            catch (Exception ex)
            {
                logger.Warn(
                    "[MuonroiSecurityWebAppFactory] EnsureCreated failed for DbContext {ContextType}: {Message}",
                    ctxType.FullName,
                    ex.Message);
            }
        }
    }

    private static void TryAutoWireEnterpriseAssembly(IServiceCollection services)
    {
        const string enterpriseAssemblyName = "Muonroi.SecurityTesting.Enterprise";
        const string autoWireTypeName = "Muonroi.SecurityTesting.Enterprise.EnterpriseSecurityAutoWire";

        if (HasCustomNonEnterprisePlugin(services, enterpriseAssemblyName))
        {
            return;
        }

        Assembly? enterpriseAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(static a =>
                !a.IsDynamic
                && string.Equals(a.GetName().Name, enterpriseAssemblyName, StringComparison.OrdinalIgnoreCase));

        if (enterpriseAssembly is null)
        {
            string candidateDll = Path.Combine(AppContext.BaseDirectory, enterpriseAssemblyName + ".dll");
            if (File.Exists(candidateDll))
            {
                try
                {
                    enterpriseAssembly = Assembly.LoadFrom(candidateDll);
                }
                catch (Exception ex)
                {
                    FallbackNullMLog<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.Debug(
                        "[MuonroiSecurityWebAppFactory] Could not load {Assembly} from {Path}: {Message}",
                        enterpriseAssemblyName,
                        candidateDll,
                        ex.Message);
                }
            }
        }

        Type? autoWireType = enterpriseAssembly?.GetType(autoWireTypeName, throwOnError: false);
        MethodInfo? method = autoWireType?.GetMethod(
            "TryConfigureServices",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: [typeof(IServiceCollection)],
            modifiers: null);

        method?.Invoke(null, [services]);
    }

    private static bool HasCustomNonEnterprisePlugin(IServiceCollection services, string enterpriseAssemblyName)
    {
        foreach (ServiceDescriptor d in services)
        {
            if (d.ServiceType != typeof(ISecuritySuiteEnterprisePlugin))
            {
                continue;
            }

            Assembly? descriptorAssembly = d.ImplementationType?.Assembly
                ?? d.ImplementationInstance?.GetType().Assembly
                ?? d.ImplementationFactory?.Method.DeclaringType?.Assembly;

            if (descriptorAssembly is null
                || !string.Equals(descriptorAssembly.GetName().Name, enterpriseAssemblyName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasStartupMethods(Type entryPointType)
    {
        MethodInfo? configure = entryPointType.GetMethod(
            "Configure",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
        return configure is not null;
    }
}
