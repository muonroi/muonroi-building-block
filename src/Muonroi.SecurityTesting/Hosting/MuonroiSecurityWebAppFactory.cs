using Microsoft.EntityFrameworkCore.Diagnostics;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Hosting;

/// <summary>
/// Deterministic in-process <see cref="WebApplicationFactory{TEntryPoint}"/> for ASP.NET Core API security and validation testing.
/// Replaces external cache and outbound HTTP dependencies with in-memory sandbox spies, invokes pluggable
/// <see cref="ISecurityHostCustomizer"/> extensions (such as <c>Muonroi.SecurityTesting.Extensions.Muonroi</c>),
/// provisions relational SQLite in-memory (or pluggable PostgreSQL / SQL Server Testcontainers),
/// and auto-wires <c>Muonroi.SecurityTesting.Enterprise</c> when installed.
/// </summary>
/// <typeparam name="TEntryPoint">Application entry point or marker class.</typeparam>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public class MuonroiSecurityWebAppFactory<TEntryPoint> : WebApplicationFactory<TEntryPoint>, ISecurityTestHostContext
    where TEntryPoint : class
{
    private const string MuonroiExtensionsAssemblyName = "Muonroi.SecurityTesting.Extensions.Muonroi";
    private const string TestcontainersAssemblyName = "Muonroi.SecurityTesting.Testcontainers";
    private const string EnterpriseAssemblyName = "Muonroi.SecurityTesting.Enterprise";

    private readonly SandboxOutboundHttpSpy _outboundHttpSpy = new();
    private readonly SandboxMessageRouterSpy _messageRouterSpy = new();
    private readonly SandboxBackgroundJobSpy _backgroundJobSpy = new();
    private readonly ConcurrentDictionary<string, object?> _properties = new(StringComparer.OrdinalIgnoreCase);

    private SqliteConnection? _sqliteConnection;
    private ISecurityDatabaseContainerHandle? _databaseContainer;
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
        ArgumentNullException.ThrowIfNull(options);
        SecurityOptions = options;
        ConfigureAdditionalTestServices = configureAdditionalTestServices;

        _properties[SandboxPropertyKeys.OutboundHttpUris] = _outboundHttpSpy.AttemptedUris;
        _properties[SandboxPropertyKeys.OutboundHttpRequests] = _outboundHttpSpy.AttemptedRequests;
        _properties[SandboxPropertyKeys.RoutedMessages] = _messageRouterSpy.RoutedMessages;
        _properties[SandboxPropertyKeys.ScheduledJobs] = _backgroundJobSpy.ScheduledJobs;
        _properties[SandboxPropertyKeys.MessageRouterSpyInstance] = _messageRouterSpy;
        _properties[SandboxPropertyKeys.BackgroundJobSpyInstance] = _backgroundJobSpy;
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
        ArgumentNullException.ThrowIfNull(builder);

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

        builder.ConfigureTestServices(services =>
        {
            RegisteredHostServiceCatalog catalog = CaptureHostServiceCatalog(services);
            _discoveredDbContextTypes = catalog.DbContextTypes;
            services.RemoveAll<RegisteredHostServiceCatalog>();
            services.AddSingleton(catalog);

            ReplaceSandboxInfrastructure(services);
            ApplyHostCustomizers(services);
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
        ArgumentNullException.ThrowIfNull(builder);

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

            if (_databaseContainer is not null)
            {
                _databaseContainer.Dispose();
                _databaseContainer = null;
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

        if (_databaseContainer is not null)
        {
            await _databaseContainer.DisposeAsync().ConfigureAwait(false);
            _databaseContainer = null;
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
                StartDatabaseContainer("PostgreSql", SecurityOptions.PostgreSqlContainerImage);
                break;

            case SecurityDatabaseProvider.MsSqlTestcontainer:
                StartDatabaseContainer("SqlServer", SecurityOptions.MsSqlContainerImage);
                break;

            case SecurityDatabaseProvider.UseApplicationDefault:
                break;
        }
    }

    private void StartDatabaseContainer(string providerName, string imageName)
    {
        if (_databaseContainer is not null)
        {
            return;
        }

        ISecurityDatabaseContainerProvider? provider = SecurityOptions.DatabaseContainerProvider;
        if (provider is not null && !provider.CanHandle(providerName))
        {
            provider = null;
        }

        provider ??= TryDiscoverContainerProvider(providerName);
        if (provider is null)
        {
            throw new InvalidOperationException(
                "Install package 'Muonroi.SecurityTesting.Testcontainers' or configure SecurityOptions.DatabaseContainerProvider to use Testcontainers.");
        }

        _databaseContainer = provider.Start(providerName, imageName);
        _containerConnectionString = _databaseContainer.ConnectionString;
    }

    private static ISecurityDatabaseContainerProvider? TryDiscoverContainerProvider(string providerName)
    {
        List<Assembly> candidateAssemblies = [];

        Assembly? testcontainersAssembly = TryLoadOptionalAssembly(TestcontainersAssemblyName);
        if (testcontainersAssembly is not null)
        {
            candidateAssemblies.Add(testcontainersAssembly);
        }

        foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (loaded.IsDynamic || candidateAssemblies.Contains(loaded))
            {
                continue;
            }

            string? name = loaded.GetName().Name;
            if (name is null
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.", StringComparison.Ordinal)
                || string.Equals(name, "System", StringComparison.Ordinal)
                || string.Equals(name, "netstandard", StringComparison.Ordinal))
            {
                continue;
            }

            candidateAssemblies.Add(loaded);
        }

        foreach (Assembly assembly in candidateAssemblies)
        {
            foreach (Type candidateType in GetLoadableTypes(assembly))
            {
                if (candidateType.IsAbstract
                    || candidateType.IsInterface
                    || !typeof(ISecurityDatabaseContainerProvider).IsAssignableFrom(candidateType))
                {
                    continue;
                }

                ConstructorInfo? ctor = candidateType.GetConstructor(Type.EmptyTypes);
                if (ctor is null)
                {
                    continue;
                }

                try
                {
                    if (Activator.CreateInstance(candidateType) is ISecurityDatabaseContainerProvider instance
                        && instance.CanHandle(providerName))
                    {
                        return instance;
                    }
                }
                catch (Exception ex)
                {
                    NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                        ex,
                        "[MuonroiSecurityWebAppFactory] Failed to instantiate ISecurityDatabaseContainerProvider '{TypeName}': {Message}",
                        candidateType.FullName,
                        ex.Message);
                }
            }
        }

        return null;
    }

    private void ApplyHostCustomizers(IServiceCollection services)
    {
        HashSet<Type> explicitTypes = [];
        List<ISecurityHostCustomizer> explicitCustomizers = [];

        foreach (ISecurityHostCustomizer customizer in SecurityOptions.HostCustomizers)
        {
            if (customizer is null)
            {
                continue;
            }

            explicitTypes.Add(customizer.GetType());
            explicitCustomizers.Add(customizer);
        }

        Assembly? extensionsAssembly = TryLoadOptionalAssembly(MuonroiExtensionsAssemblyName);
        if (extensionsAssembly is not null)
        {
            foreach (Type customizerType in GetLoadableTypes(extensionsAssembly))
            {
                if (customizerType.IsAbstract
                    || customizerType.IsInterface
                    || !typeof(ISecurityHostCustomizer).IsAssignableFrom(customizerType)
                    || explicitTypes.Contains(customizerType))
                {
                    continue;
                }

                ConstructorInfo? ctor = customizerType.GetConstructor(Type.EmptyTypes);
                if (ctor is null)
                {
                    continue;
                }

                try
                {
                    if (Activator.CreateInstance(customizerType) is ISecurityHostCustomizer discovered)
                    {
                        discovered.ConfigureTestServices(services, _properties);
                    }
                }
                catch (Exception ex)
                {
                    NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogWarning(
                        ex,
                        "[MuonroiSecurityWebAppFactory] Failed to execute auto-discovered ISecurityHostCustomizer '{TypeName}': {Message}",
                        customizerType.FullName,
                        ex.Message);
                }
            }
        }

        foreach (ISecurityHostCustomizer customizer in explicitCustomizers)
        {
            customizer.ConfigureTestServices(services, _properties);
        }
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
                && !string.Equals(st.Name, "MDbContext", StringComparison.Ordinal))
            {
                dbContextTypes.Add(st);
            }
            else if (st.IsGenericType
                && st.GetGenericTypeDefinition() == typeof(DbContextOptions<>)
                && st.GenericTypeArguments[0] is Type optCtxType
                && !optCtxType.IsAbstract
                && optCtxType != typeof(DbContext)
                && !string.Equals(optCtxType.Name, "MDbContext", StringComparison.Ordinal))
            {
                dbContextTypes.Add(optCtxType);
            }

            bool isTraceStoreService = string.Equals(st.Name, "ITraceSessionStore", StringComparison.Ordinal);

            if (d.ImplementationType is Type implType)
            {
                if (implType.IsGenericTypeDefinition
                    && string.Equals(implType.Name, "MDiagnosticsBehavior`2", StringComparison.Ordinal))
                {
                    hasDiagBehavior = true;
                }

                if (isTraceStoreService
                    && !string.Equals(implType.Name, "NoOpTraceSessionStore", StringComparison.Ordinal)
                    && !string.Equals(implType.Name, "SensitiveLeakTraceStoreSpy", StringComparison.Ordinal))
                {
                    hasRealTraceStore = true;
                }
            }
            else if (isTraceStoreService && d.ImplementationInstance is object inst)
            {
                string instName = inst.GetType().Name;
                if (string.Equals(instName, "SensitiveLeakTraceStoreSpy", StringComparison.Ordinal))
                {
                    PropertyInfo? innerStoreProp = inst.GetType().GetProperty(
                        "InnerStore",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    object? innerStore = innerStoreProp?.GetValue(inst);
                    if (innerStore is not null
                        && !string.Equals(innerStore.GetType().Name, "NoOpTraceSessionStore", StringComparison.Ordinal))
                    {
                        hasRealTraceStore = true;
                    }
                }
                else if (!string.Equals(instName, "NoOpTraceSessionStore", StringComparison.Ordinal))
                {
                    hasRealTraceStore = true;
                }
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
        // 1. Register standalone spy recorders (framework bridges such as Muonroi.SecurityTesting.Extensions.Muonroi wire adapters to these)
        services.AddSingleton(_messageRouterSpy);
        services.AddSingleton(_backgroundJobSpy);

        // 2. IDistributedCache -> deterministic in-memory MemoryDistributedCache
        services.RemoveAll<IDistributedCache>();
        services.AddDistributedMemoryCache();

        // 3. Outbound HttpClient interceptor filter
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
        ILogger<MuonroiSecurityWebAppFactory<TEntryPoint>> logger =
            rootServices.GetService<ILogger<MuonroiSecurityWebAppFactory<TEntryPoint>>>()
            ?? NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance;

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
                logger.LogWarning(
                    ex,
                    "[MuonroiSecurityWebAppFactory] EnsureCreated failed for DbContext {ContextType}: {Message}",
                    ctxType.FullName,
                    ex.Message);
            }
        }
    }

    private static void TryAutoWireEnterpriseAssembly(IServiceCollection services)
    {
        const string autoWireTypeName = "Muonroi.SecurityTesting.Enterprise.EnterpriseSecurityAutoWire";

        if (HasCustomNonEnterprisePlugin(services, EnterpriseAssemblyName))
        {
            return;
        }

        Assembly? enterpriseAssembly = TryLoadOptionalAssembly(EnterpriseAssemblyName);

        Type? autoWireType = enterpriseAssembly?.GetType(autoWireTypeName, throwOnError: false);
        MethodInfo? method = autoWireType?.GetMethod(
            "TryConfigureServices",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: [typeof(IServiceCollection)],
            modifiers: null);

        method?.Invoke(null, [services]);
    }

    private static Assembly? TryLoadOptionalAssembly(string assemblyName)
    {
        Assembly? existing = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a =>
                !a.IsDynamic
                && string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return Assembly.Load(assemblyName);
        }
        catch (FileNotFoundException ex)
        {
            // Optional extension assembly is absent when running standalone outside that package.
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                ex,
                "[MuonroiSecurityWebAppFactory] Optional assembly '{AssemblyName}' is not present.",
                assemblyName);
        }
        catch (Exception ex)
        {
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                ex,
                "[MuonroiSecurityWebAppFactory] Could not load optional assembly '{AssemblyName}': {Message}",
                assemblyName,
                ex.Message);
        }

        string candidateDll = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
        if (File.Exists(candidateDll))
        {
            try
            {
                return Assembly.LoadFrom(candidateDll);
            }
            catch (Exception ex)
            {
                NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                    ex,
                    "[MuonroiSecurityWebAppFactory] Could not load {Assembly} from {Path}: {Message}",
                    assemblyName,
                    candidateDll,
                    ex.Message);
            }
        }

        return null;
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                ex,
                "[MuonroiSecurityWebAppFactory] Partial type load while scanning '{AssemblyName}'.",
                assembly.GetName().Name);

            List<Type> loaded = [];
            foreach (Type? t in ex.Types)
            {
                if (t is not null)
                {
                    loaded.Add(t);
                }
            }

            return loaded;
        }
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
