using System.Diagnostics;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Hosting;

/// <summary>
/// Captures ephemeral database container metadata (provider name, admin/default connection string,
/// and any distinct per-tenant databases) so scanners and simulation modules can inspect EF Core models cleanly.
/// </summary>
internal sealed record SecurityContainerDatabaseMetadata(
    string ProviderName,
    string ConnectionString,
    IReadOnlyList<(string DatabaseName, string ConnectionString)> DistinctDatabases);

/// <summary>
/// Captures a read-only snapshot of the host's <see cref="ServiceDescriptor"/> collection registered in DI
/// so <c>ApiAnatomyScanner</c> can bootstrap multi-tenant scopes when resolving tenant-dependent <see cref="DbContext"/> types.
/// </summary>
internal sealed class SecurityHostServiceDescriptorSnapshot
{
    public IReadOnlyList<ServiceDescriptor> Descriptors { get; internal set; } = [];
}

/// <summary>
/// Non-generic helper exposing relational EF Core provider <c>Use*</c> extension discovery for both
/// <see cref="MuonroiSecurityWebAppFactory{TEntryPoint}"/> and <c>ApiAnatomyScanner</c>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal static class SecurityDatabaseProviderHelper
{
    internal const string ContainerDatabaseMetadataPropertyKey = "Muonroi.SecurityTesting.ContainerDatabaseMetadata";

    internal static MethodInfo? FindRelationalUseExtension(string providerName)
    {
        (string AssemblyName, string TypeName, string MethodName)[] candidates = providerName switch
        {
            "PostgreSql" =>
            [
                ("Npgsql.EntityFrameworkCore.PostgreSQL", "Microsoft.EntityFrameworkCore.NpgsqlDbContextOptionsBuilderExtensions", "UseNpgsql")
            ],
            "SqlServer" =>
            [
                ("Microsoft.EntityFrameworkCore.SqlServer", "Microsoft.EntityFrameworkCore.SqlServerDbContextOptionsExtensions", "UseSqlServer")
            ],
            "MySql" =>
            [
                ("Pomelo.EntityFrameworkCore.MySql", "Microsoft.EntityFrameworkCore.MySqlDbContextOptionsBuilderExtensions", "UseMySql"),
                ("MySql.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.MySQLDbContextOptionsExtensions", "UseMySQL")
            ],
            _ => []
        };

        foreach ((string assemblyName, string typeName, string methodName) in candidates)
        {
            Assembly? asm = TryLoadOptionalAssembly(assemblyName);

            Type? extType = asm?.GetType(typeName, throwOnError: false);
            if (extType is null)
            {
                continue;
            }

            MethodInfo? match = extType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m =>
                    string.Equals(m.Name, methodName, StringComparison.Ordinal)
                    && !m.IsGenericMethodDefinition
                    && m.GetParameters().Length >= 2
                    && m.GetParameters()[0].ParameterType == typeof(DbContextOptionsBuilder)
                    && m.GetParameters()[1].ParameterType == typeof(string));

            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    internal static Assembly? TryLoadOptionalAssembly(string assemblyName)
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
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityDatabaseProviderHelper] Optional assembly '{AssemblyName}' is not present.",
                assemblyName);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityDatabaseProviderHelper] Could not load optional assembly '{AssemblyName}': {Message}",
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
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityDatabaseProviderHelper] Could not load {Assembly} from {Path}: {Message}",
                    assemblyName,
                    candidateDll,
                    ex.Message);
            }
        }

        return null;
    }
}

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
    private const string DatabaseFallbackReasonPropertyKey = "Muonroi.SecurityTesting.DatabaseFallbackReason";

    /// <summary>
    /// Host <see cref="Properties"/> key storing a concise summary of the startup readiness health preflight outcome.
    /// </summary>
    public const string StartupReadinessStatusPropertyKey = "Muonroi.SecurityTesting.StartupReadinessStatus";

    private readonly SandboxOutboundHttpSpy _outboundHttpSpy = new();
    private readonly SandboxMessageRouterSpy _messageRouterSpy = new();
    private readonly SandboxBackgroundJobSpy _backgroundJobSpy = new();
    private readonly ThreadSafeSandboxList<MiddlewareLifecycleObservation> _middlewareObservations = new();
    private readonly ConcurrentDictionary<string, object?> _properties = new(StringComparer.OrdinalIgnoreCase);

    private SqliteConnection? _sqliteConnection;
    private ISecurityDatabaseContainerHandle? _databaseContainer;
    private IDisposable? _processOutboundHttpGuard;
    private string? _containerConnectionString;
    private string? _resolvedContainerProviderName;
    private IReadOnlyList<(string DatabaseName, string ConnectionString)> _distinctContainerDatabases = [];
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
        _properties[SimulationPropertyKeys.PerRequestTimeout] = options.PerRequestTimeout;
        _properties[SimulationPropertyKeys.MaxTimeoutsPerEndpoint] = options.MaxTimeoutsPerEndpoint;
        _properties[SimulationPropertyKeys.TimedOutEndpointRegistry] = new SecurityEndpointTimeoutRegistry(options.MaxTimeoutsPerEndpoint);
        _properties[SimulationPropertyKeys.OutboundEscapedCalls] = _outboundHttpSpy.EscapedCalls;

        if (options.BlockProcessOutboundHttp)
        {
            _processOutboundHttpGuard = ProcessOutboundHttpGuard.Acquire(
                _outboundHttpSpy,
                this,
                NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance);
        }
        else
        {
            _properties[SimulationPropertyKeys.OutboundEscapeMonitorActive] = false;
        }

        if (options.EnableDeepRuntimeSimulation)
        {
            _properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] = _middlewareObservations;
        }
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
    /// Creates an in-process <see cref="HttpClient"/> with <see cref="WebApplicationFactoryClientOptions.AllowAutoRedirect"/>
    /// disabled so 3xx authentication/login redirects are observed directly rather than silently followed to a 200 login page,
    /// pre-populated with <see cref="MuonroiSecurityTestOptions.DefaultHeaders"/>.
    /// </summary>
    /// <returns>An in-process <see cref="HttpClient"/>.</returns>
    public HttpClient CreateSecurityClient()
    {
        WebApplicationFactoryClientOptions clientOptions = new()
        {
            AllowAutoRedirect = false,
            BaseAddress = ClientOptions.BaseAddress,
            HandleCookies = ClientOptions.HandleCookies,
            MaxAutomaticRedirections = ClientOptions.MaxAutomaticRedirections
        };
        HttpClient client = CreateClient(clientOptions);
        if (SecurityEndpointTimeoutGuard.IsTimeoutEnabled(SecurityOptions.PerRequestTimeout))
        {
            client.Timeout = SecurityOptions.PerRequestTimeout;
        }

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

        Dictionary<string, string?> effectiveHostOverrides = BuildEffectiveHostConfigurationOverrides();
        foreach (KeyValuePair<string, string?> kv in effectiveHostOverrides)
        {
            builder.UseSetting(kv.Key, kv.Value);
        }

        string? webContentRoot = builder.GetSetting(WebHostDefaults.ContentRootKey);
        if (string.IsNullOrWhiteSpace(webContentRoot) || !Directory.Exists(webContentRoot))
        {
            builder.UseContentRoot(AppContext.BaseDirectory);
        }

        if (!string.IsNullOrWhiteSpace(SecurityOptions.EnvironmentName))
        {
            builder.UseEnvironment(SecurityOptions.EnvironmentName);
        }

        IConfiguration? capturedConfiguration = null;
        builder.ConfigureServices((context, _) =>
        {
            capturedConfiguration = context.Configuration;
        });

        if (!string.IsNullOrWhiteSpace(_containerConnectionString))
        {
            string connStr = _containerConnectionString;
            string dbType = _resolvedContainerProviderName
                ?? (SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.PostgreSqlTestcontainer
                    ? "PostgreSql"
                    : "SqlServer");

            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                IConfigurationRoot snapshot = configBuilder.Build();
                Dictionary<string, string?> overrides = BuildContainerConnectionStringOverridesWithDatabases(
                    snapshot,
                    connStr,
                    dbType,
                    out List<(string DatabaseName, string ConnectionString)> distinctDatabases);
                _distinctContainerDatabases = distinctDatabases;
                if (distinctDatabases.Count >= 2)
                {
                    EnsureDistinctContainerDatabasesCreated(
                        dbType,
                        connStr,
                        distinctDatabases,
                        NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance);
                }

                configBuilder.AddInMemoryCollection(overrides);
            });
        }

        builder.ConfigureTestServices(services =>
        {
            IConfiguration? effectiveConfiguration = capturedConfiguration ?? TryResolveConfigurationFromServices(services);

            if (SecurityOptions.EnableDeepRuntimeSimulation
                && SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.UseApplicationDefault
                && !SecurityOptions.AllowNonLocalDatabase)
            {
                EnforceLocalDatabaseGuard(effectiveConfiguration);
            }

            if (SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.AutoDetectContainer)
            {
                StartAutoDetectedDatabaseContainerOrFallback(services, effectiveConfiguration);
            }

            RegisteredHostServiceCatalog catalog = CaptureHostServiceCatalog(services);
            _discoveredDbContextTypes = catalog.DbContextTypes;
            services.RemoveAll<RegisteredHostServiceCatalog>();
            services.AddSingleton(catalog);

            ReplaceSandboxInfrastructure(services);
            services.Configure<HostOptions>(static hostOptions =>
            {
                hostOptions.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
            });
            ApplyHostCustomizers(services);
            if (SecurityOptions.AutoVirtualizeExternalDependencies)
            {
                _ = ExternalDependencyAutoVirtualizer.VirtualizeExternalDependencies(
                    services,
                    _properties,
                    SecurityOptions.HostConfigurationOverrides);
            }

            ReconfigureDatabaseProviders(services, catalog.DbContextTypes);

            if (!string.IsNullOrWhiteSpace(_containerConnectionString))
            {
                string effectiveProvider = _resolvedContainerProviderName
                    ?? (SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.PostgreSqlTestcontainer
                        ? "PostgreSql"
                        : "SqlServer");
                SecurityContainerDatabaseMetadata dbMetadata = new(
                    effectiveProvider,
                    _containerConnectionString,
                    _distinctContainerDatabases);
                services.RemoveAll<SecurityContainerDatabaseMetadata>();
                services.AddSingleton(dbMetadata);
                _properties[SecurityDatabaseProviderHelper.ContainerDatabaseMetadataPropertyKey] = dbMetadata;
            }
            else if (_sqliteConnection is not null)
            {
                SecurityContainerDatabaseMetadata dbMetadata = new(
                    "Sqlite",
                    _sqliteConnection.ConnectionString,
                    []);
                services.RemoveAll<SecurityContainerDatabaseMetadata>();
                services.AddSingleton(dbMetadata);
                _properties[SecurityDatabaseProviderHelper.ContainerDatabaseMetadataPropertyKey] = dbMetadata;
            }

            if (SecurityOptions.BlockProcessOutboundHttp)
            {
                ProcessOutboundHttpGuard.RefreshAllowedEndpoints(this, effectiveConfiguration);
            }

            if (SecurityOptions.EnableDeepRuntimeSimulation)
            {
                _properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] = _middlewareObservations;
                services.Insert(
                    0,
                    ServiceDescriptor.Singleton<IStartupFilter>(
                        new MiddlewareLifecycleStartupFilter(_middlewareObservations)));
            }

            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IStartupFilter, SecurityProbeCorrelationStartupFilter>());
            services.AddMuonroiSecurityTesting();
            services.RemoveAll<MuonroiSecurityTestOptions>();
            services.AddSingleton(SecurityOptions);

            ConfigureAdditionalTestServices?.Invoke(services);

            if (SecurityOptions.EnableEnterprisePluginIfRegistered)
            {
                TryAutoWireEnterpriseAssembly(services);
            }

            try
            {
                _ = GrpcRootExceptionCaptureInterceptorFactory.TryRegisterInnermostInterceptor(services);
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[MuonroiSecurityWebAppFactory] Could not register innermost gRPC root exception capture interceptor: {Message}",
                    ex.Message);
            }

            if (SecurityOptions.AutoVirtualizeGrpcDownstreams)
            {
                if (!services.Any(static d => d.ServiceType == typeof(VirtualGrpcDownstreamHandler)))
                {
                    services.AddVirtualGrpcDownstream(new VirtualGrpcDownstreamHandler());
                }
                else
                {
                    VirtualGrpcDownstreamServiceCollectionExtensions.PromoteVirtualGrpcDownstreamFilterToHead(services);
                }
            }

            // Ensure SecurityMeshHost routing filters remain outermost ahead of VirtualGrpcDownstreamHandler,
            // sandbox, and SSRF filters so mesh-routed HTTP/gRPC calls hit real in-process peer TestServers.
            SecurityMeshHost.PromoteMeshFiltersToHead(services);

            SecurityHostServiceDescriptorSnapshot descriptorSnapshot = new();
            services.RemoveAll<SecurityHostServiceDescriptorSnapshot>();
            services.AddSingleton(descriptorSnapshot);

            List<ServiceDescriptor> capturedDescriptors = services.ToList();
            descriptorSnapshot.Descriptors = capturedDescriptors;
            _properties[DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey] = capturedDescriptors;
        });
    }

    /// <inheritdoc />
    protected override TestServer CreateServer(IWebHostBuilder builder)
    {
        TestServer server = base.CreateServer(builder);
        server.PreserveExecutionContext = true;
        return server;
    }

    /// <inheritdoc />
    protected override IHost CreateHost(IHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (!string.IsNullOrWhiteSpace(SecurityOptions.EnvironmentName))
        {
            builder.UseEnvironment(SecurityOptions.EnvironmentName);
        }

        builder.ConfigureHostConfiguration(configBuilder =>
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

            Dictionary<string, string?> hostOverrides = BuildEffectiveHostConfigurationOverrides(snapshot);
            if (hostOverrides.Count > 0)
            {
                configBuilder.AddInMemoryCollection(hostOverrides);
            }
        });

        IHost host = base.CreateHost(builder);

        if (host.Services.GetService<IServer>() is TestServer testServer)
        {
            testServer.PreserveExecutionContext = true;
        }

        if (SecurityOptions.DatabaseProvider != SecurityDatabaseProvider.UseApplicationDefault
            && (_discoveredDbContextTypes.Count > 0 || _distinctContainerDatabases.Count > 0))
        {
            InitializeRelationalSchemas(host.Services);
        }

        RunStartupHealthPreflight(host.Services);

        return host;
    }

    /// <summary>
    /// Computes the effective host configuration overrides with any relational connection strings redirected to the
    /// active ephemeral container connection string, so both <see cref="ConfigureWebHost"/> (<c>UseSetting</c>) and
    /// <see cref="CreateHost"/> (<c>ConfigureHostConfiguration</c>) supply live container connection strings to <c>Program.cs</c>.
    /// </summary>
    internal Dictionary<string, string?> BuildEffectiveHostConfigurationOverrides(IConfiguration? hostConfigurationSnapshot = null)
    {
        EnsureDatabaseInfrastructureStarted();

        Dictionary<string, string?> effectiveOverrides = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string?>? earlyContainerOverrides = null;

        if (!string.IsNullOrWhiteSpace(_containerConnectionString))
        {
            string dbType = _resolvedContainerProviderName
                ?? (SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.PostgreSqlTestcontainer
                    ? "PostgreSql"
                    : "SqlServer");

            ConfigurationBuilder combinedBuilder = new();
            if (hostConfigurationSnapshot is not null)
            {
                combinedBuilder.AddConfiguration(hostConfigurationSnapshot);
            }

            if (SecurityOptions.HostConfigurationOverrides is { Count: > 0 })
            {
                combinedBuilder.AddInMemoryCollection(SecurityOptions.HostConfigurationOverrides);
            }

            IConfigurationRoot combinedConfig = combinedBuilder.Build();
            earlyContainerOverrides = BuildContainerConnectionStringOverridesWithDatabases(
                combinedConfig,
                _containerConnectionString,
                dbType,
                out List<(string DatabaseName, string ConnectionString)> earlyDistinctDatabases);

            if (earlyDistinctDatabases.Count >= 2)
            {
                EnsureDistinctContainerDatabasesCreated(
                    dbType,
                    _containerConnectionString,
                    earlyDistinctDatabases,
                    NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance);
            }
        }

        if (SecurityOptions.HostConfigurationOverrides is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string?> kv in SecurityOptions.HostConfigurationOverrides)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    continue;
                }

                effectiveOverrides[kv.Key] = earlyContainerOverrides is not null
                    && earlyContainerOverrides.TryGetValue(kv.Key, out string? rewritten)
                    ? rewritten
                    : kv.Value;
            }
        }

        if (hostConfigurationSnapshot is not null && earlyContainerOverrides is not null)
        {
            foreach (KeyValuePair<string, string?> entry in hostConfigurationSnapshot.AsEnumerable())
            {
                if (string.IsNullOrWhiteSpace(entry.Key)
                    || !entry.Key.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase)
                    || IsNonRelationalConnectionStringKey(entry.Key)
                    || effectiveOverrides.ContainsKey(entry.Key))
                {
                    continue;
                }

                if (IsEmptyOrPlaceholderConnectionString(entry.Value)
                    && earlyContainerOverrides.TryGetValue(entry.Key, out string? rewritten))
                {
                    effectiveOverrides[entry.Key] = rewritten;
                }
            }
        }

        return effectiveOverrides;
    }

    private static bool IsEmptyOrPlaceholderConnectionString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        return value.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
            || value.Contains("<", StringComparison.Ordinal)
            || value.Contains("changeme", StringComparison.OrdinalIgnoreCase);
    }

    private void RunStartupHealthPreflight(IServiceProvider rootServices)
    {
        const int PreflightTimeoutMs = 2500;
        const int PerAttemptCancellationMs = 2000;

        ILogger logger = rootServices.GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(MuonroiSecurityWebAppFactory<TEntryPoint>))
            ?? NullLogger.Instance;

        Stopwatch totalSw = Stopwatch.StartNew();

        try
        {
            using IServiceScope scope = rootServices.CreateScope();
            Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService? healthCheckService =
                scope.ServiceProvider.GetService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>();
            if (healthCheckService is null)
            {
                RunHttpReadyFallbackPreflight(rootServices, logger, totalSw, PreflightTimeoutMs);
                return;
            }

            Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport? report = null;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(PerAttemptCancellationMs));
                Task<Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport> checkTask = Task.Run(
                    () => healthCheckService.CheckHealthAsync(cts.Token),
                    CancellationToken.None);

                bool completedInTime;
                try
                {
                    completedInTime = checkTask.Wait(TimeSpan.FromMilliseconds(PreflightTimeoutMs));
                }
                catch (AggregateException aggEx) when (IsCancellationException(aggEx))
                {
                    RecordPreflightTimeout(logger, PreflightTimeoutMs, aggEx.InnerException ?? aggEx);
                    return;
                }

                if (!completedInTime)
                {
                    RecordPreflightTimeout(logger, PreflightTimeoutMs, exception: null);
                    return;
                }

                try
                {
                    report = checkTask.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException oce)
                {
                    RecordPreflightTimeout(logger, PreflightTimeoutMs, oce);
                    return;
                }

                if (report.Status == Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy)
                {
                    totalSw.Stop();
                    string entriesSummary = FormatHealthReportEntries(report);
                    string healthyStatus = $"Healthy (Entries={entriesSummary}; ElapsedMs={totalSw.ElapsedMilliseconds})";
                    _properties[StartupReadinessStatusPropertyKey] = healthyStatus;
                    logger.LogInformation(
                        "[MuonroiSecurityWebAppFactory] Startup health preflight passed: {Status}",
                        healthyStatus);
                    return;
                }

                if (attempt < 5)
                {
                    Thread.Sleep(250);
                }
            }

            totalSw.Stop();
            if (report is null)
            {
                string emptyStatus = $"Unhealthy (Entries=none; ElapsedMs={totalSw.ElapsedMilliseconds})";
                _properties[StartupReadinessStatusPropertyKey] = emptyStatus;
                AppendEnvironmentHealthGap("StartupHealthPreflight=NoReport");
                logger.LogWarning(
                    "[MuonroiSecurityWebAppFactory] Startup health preflight completed without a health report: {Status}",
                    emptyStatus);
                return;
            }

            string finalEntries = FormatHealthReportEntries(report);
            string finalStatus = $"{report.Status} (Entries={finalEntries}; ElapsedMs={totalSw.ElapsedMilliseconds})";
            _properties[StartupReadinessStatusPropertyKey] = finalStatus;

            List<string> gaps = [];
            foreach (KeyValuePair<string, Microsoft.Extensions.Diagnostics.HealthChecks.HealthReportEntry> entry in report.Entries)
            {
                if (entry.Value.Status is Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy
                    or Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded)
                {
                    string description = entry.Value.Description
                        ?? entry.Value.Exception?.Message
                        ?? "No details provided";
                    gaps.Add($"HealthEntry={entry.Key}; Status={entry.Value.Status}; Description={description}");
                }
            }

            if (gaps.Count > 0)
            {
                AppendEnvironmentHealthGaps(gaps);
                logger.LogWarning(
                    "[MuonroiSecurityWebAppFactory] Startup health preflight recorded {Count} unhealthy/degraded health check(s) ({Status}): {Gaps}",
                    gaps.Count,
                    finalStatus,
                    string.Join(" | ", gaps));
            }
            else
            {
                logger.LogWarning(
                    "[MuonroiSecurityWebAppFactory] Startup health preflight returned non-healthy status without entries: {Status}",
                    finalStatus);
            }
        }
        catch (OperationCanceledException oce)
        {
            RecordPreflightTimeout(logger, PreflightTimeoutMs, oce);
        }
        catch (Exception ex)
        {
            totalSw.Stop();
            string errorStatus = $"Error ({ex.GetType().Name}: {ex.Message}; ElapsedMs={totalSw.ElapsedMilliseconds})";
            _properties[StartupReadinessStatusPropertyKey] = errorStatus;
            AppendEnvironmentHealthGap($"StartupHealthPreflight=Error({ex.GetType().Name}: {ex.Message})");
            logger.LogWarning(
                ex,
                "[MuonroiSecurityWebAppFactory] Startup health preflight failed with exception: {Status}",
                errorStatus);
        }
    }

    private void RunHttpReadyFallbackPreflight(
        IServiceProvider rootServices,
        ILogger logger,
        Stopwatch totalSw,
        int timeoutMs)
    {
        EndpointDataSource? endpointDataSource = rootServices.GetService<EndpointDataSource>();
        bool hasHealthReadyRoute = endpointDataSource?.Endpoints
            .OfType<RouteEndpoint>()
            .Any(static e => string.Equals(
                e.RoutePattern.RawText?.Trim('/'),
                "health/ready",
                StringComparison.OrdinalIgnoreCase)) == true;

        if (!hasHealthReadyRoute || rootServices.GetService<IServer>() is not TestServer testServer)
        {
            totalSw.Stop();
            string notConfigured = $"NotConfigured (NoHealthCheckService; ElapsedMs={totalSw.ElapsedMilliseconds})";
            _properties[StartupReadinessStatusPropertyKey] = notConfigured;
            logger.LogInformation(
                "[MuonroiSecurityWebAppFactory] Startup health preflight skipped (no HealthCheckService or /health/ready route): {Status}",
                notConfigured);
            return;
        }

        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(timeoutMs));
        Task<HttpResponseMessage> probeTask = Task.Run(
            async () =>
            {
                using HttpClient client = testServer.CreateClient();
                return await client.GetAsync("/health/ready", cts.Token).ConfigureAwait(false);
            },
            CancellationToken.None);

        bool completed;
        try
        {
            completed = probeTask.Wait(TimeSpan.FromMilliseconds(timeoutMs));
        }
        catch (AggregateException aggEx) when (IsCancellationException(aggEx))
        {
            RecordPreflightTimeout(logger, timeoutMs, aggEx.InnerException ?? aggEx);
            return;
        }

        if (!completed)
        {
            RecordPreflightTimeout(logger, timeoutMs, exception: null);
            return;
        }

        using HttpResponseMessage response = probeTask.GetAwaiter().GetResult();
        totalSw.Stop();
        int statusCode = (int)response.StatusCode;
        if (response.IsSuccessStatusCode)
        {
            string status = $"Healthy (Http=/health/ready:{statusCode}; ElapsedMs={totalSw.ElapsedMilliseconds})";
            _properties[StartupReadinessStatusPropertyKey] = status;
            logger.LogInformation(
                "[MuonroiSecurityWebAppFactory] Startup HTTP /health/ready preflight passed: {Status}",
                status);
        }
        else
        {
            string status = $"Unhealthy (Http=/health/ready:{statusCode}; ElapsedMs={totalSw.ElapsedMilliseconds})";
            _properties[StartupReadinessStatusPropertyKey] = status;
            AppendEnvironmentHealthGap($"HttpHealthReady=/health/ready; Status={statusCode}");
            logger.LogWarning(
                "[MuonroiSecurityWebAppFactory] Startup HTTP /health/ready preflight failed: {Status}",
                status);
        }
    }

    private void RecordPreflightTimeout(ILogger logger, int timeoutMs, Exception? exception)
    {
        string timeoutStatus = $"TimedOut ({timeoutMs}ms)";
        string timeoutGap = $"StartupHealthPreflight=TimedOut({timeoutMs}ms)";
        _properties[StartupReadinessStatusPropertyKey] = timeoutStatus;
        AppendEnvironmentHealthGap(timeoutGap);

        if (exception is not null)
        {
            logger.LogWarning(
                exception,
                "[MuonroiSecurityWebAppFactory] Startup health preflight timed out after {TimeoutMs}ms: {Gap}",
                timeoutMs,
                timeoutGap);
        }
        else
        {
            logger.LogWarning(
                "[MuonroiSecurityWebAppFactory] Startup health preflight timed out after {TimeoutMs}ms: {Gap}",
                timeoutMs,
                timeoutGap);
        }
    }

    private void AppendEnvironmentHealthGap(string gap)
        => AppendEnvironmentHealthGaps([gap]);

    private void AppendEnvironmentHealthGaps(IEnumerable<string> newGaps)
    {
        List<string> merged = [];
        if (_properties.TryGetValue(InsideOutDifferentialOracle.EnvironmentHealthGapsPropertyKey, out object? existing)
            && existing is IEnumerable<string> existingGaps)
        {
            merged.AddRange(existingGaps);
        }

        foreach (string gap in newGaps)
        {
            if (!string.IsNullOrWhiteSpace(gap)
                && !merged.Contains(gap, StringComparer.OrdinalIgnoreCase))
            {
                merged.Add(gap);
            }
        }

        if (merged.Count > 0)
        {
            _properties[InsideOutDifferentialOracle.EnvironmentHealthGapsPropertyKey] = merged;
        }
    }

    private static bool IsCancellationException(AggregateException aggregateException)
    {
        AggregateException flattened = aggregateException.Flatten();
        return flattened.InnerExceptions.Count > 0
            && flattened.InnerExceptions.All(static ex => ex is OperationCanceledException);
    }

    private static string FormatHealthReportEntries(Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport report)
    {
        if (report.Entries.Count == 0)
        {
            return "none";
        }

        return string.Join(
            ", ",
            report.Entries.Select(static kv => $"{kv.Key}:{kv.Value.Status}"));
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            SqliteConnection? sqlite = Interlocked.Exchange(ref _sqliteConnection, null);
            if (sqlite is not null)
            {
                try
                {
                    sqlite.Dispose();
                }
                catch (Exception ex)
                {
                    // Guard against native handle already released during forced GC watchdog cleanup.
                    NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                        ex,
                        "[MuonroiSecurityWebAppFactory] Ignoring SQLite dispose exception during teardown: {Message}",
                        ex.Message);
                }
            }

            ISecurityDatabaseContainerHandle? container = Interlocked.Exchange(ref _databaseContainer, null);
            container?.Dispose();

            IDisposable? outboundGuard = Interlocked.Exchange(ref _processOutboundHttpGuard, null);
            outboundGuard?.Dispose();
        }
    }

    private int _asyncDisposeStarted;

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _asyncDisposeStarted, 1) != 0)
        {
            return;
        }

        try
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
        catch (NullReferenceException ex)
        {
            // ASP.NET Core 8 WebApplicationFactory.DisposeAsync() can throw NRE during teardown when a host/server
            // reference was never initialized or already cleared during concurrent mesh shutdown.
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                ex,
                "[MuonroiSecurityWebAppFactory] Ignoring WebApplicationFactory.DisposeAsync NullReferenceException during teardown: {Message}",
                ex.Message);
        }

        SqliteConnection? sqlite = Interlocked.Exchange(ref _sqliteConnection, null);
        if (sqlite is not null)
        {
            try
            {
                await sqlite.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                    ex,
                    "[MuonroiSecurityWebAppFactory] Ignoring SQLite async dispose exception during teardown: {Message}",
                    ex.Message);
            }
        }

        ISecurityDatabaseContainerHandle? container = Interlocked.Exchange(ref _databaseContainer, null);
        if (container is not null)
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }

        IDisposable? outboundGuard = Interlocked.Exchange(ref _processOutboundHttpGuard, null);
        outboundGuard?.Dispose();

        GC.SuppressFinalize(this);
    }

    private void EnsureDatabaseInfrastructureStarted()
    {
        switch (SecurityOptions.DatabaseProvider)
        {
            case SecurityDatabaseProvider.SqliteInMemory:
                EnsureSqliteConnectionOpened();
                break;

            case SecurityDatabaseProvider.PostgreSqlTestcontainer:
                StartDatabaseContainer("PostgreSql", SecurityOptions.PostgreSqlContainerImage);
                break;

            case SecurityDatabaseProvider.MsSqlTestcontainer:
                StartDatabaseContainer("SqlServer", SecurityOptions.MsSqlContainerImage);
                break;

            case SecurityDatabaseProvider.UseApplicationDefault:
            case SecurityDatabaseProvider.AutoDetectContainer:
                break;
        }
    }

    private void EnsureSqliteConnectionOpened()
    {
        if (_sqliteConnection is null)
        {
            // Use a unique named shared-cache in-memory SQLite database so each scoped DbContext
            // opens its own thread-safe SqliteConnection while sharing the same schema and data
            // for the lifetime of this factory (anchored by the keep-alive _sqliteConnection).
            string connectionString = $"Data Source=msec_{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Default Timeout=30";
            _sqliteConnection = new SqliteConnection(connectionString);
            _sqliteConnection.Open();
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

        try
        {
            _databaseContainer = provider.Start(providerName, imageName);
            _containerConnectionString = _databaseContainer.ConnectionString;
            _resolvedContainerProviderName = providerName;
        }
        catch (Exception ex) when (SecurityOptions.RequireRealDatabaseContainer)
        {
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogWarning(
                ex,
                "[MuonroiSecurityWebAppFactory] RequireRealDatabaseContainer failed starting '{ProviderName}' container ('{ImageName}'): {Message}",
                providerName,
                imageName,
                ex.Message);

            throw new InvalidOperationException(
                $"RequireRealDatabaseContainer is enabled, but starting '{providerName}' container ('{imageName}') failed: {ex.Message}",
                ex);
        }
    }

    private void StartAutoDetectedDatabaseContainerOrFallback(
        IServiceCollection services,
        IConfiguration? configuration)
    {
        if (_databaseContainer is not null || _sqliteConnection is not null)
        {
            return;
        }

        string? detectedProvider = DetectConfiguredDatabaseProvider(services, configuration);
        if (string.IsNullOrWhiteSpace(detectedProvider))
        {
            if (SecurityOptions.RequireRealDatabaseContainer)
            {
                throw new InvalidOperationException(
                    "RequireRealDatabaseContainer is enabled with AutoDetectContainer, but no supported relational database provider (PostgreSql, SqlServer, or MySql) was detected in the application's services or configuration.");
            }

            EnsureSqliteConnectionOpened();
            _properties[DatabaseFallbackReasonPropertyKey] =
                "AutoDetectContainer found no PostgreSql, SqlServer, or MySql provider registration or connection string; fell back to SqliteInMemory.";
            return;
        }

        string imageName = detectedProvider switch
        {
            "PostgreSql" => SecurityOptions.PostgreSqlContainerImage,
            "SqlServer" => SecurityOptions.MsSqlContainerImage,
            "MySql" => SecurityOptions.MySqlContainerImage,
            _ => SecurityOptions.PostgreSqlContainerImage
        };

        ISecurityDatabaseContainerProvider? provider = SecurityOptions.DatabaseContainerProvider;
        if (provider is not null && !provider.CanHandle(detectedProvider))
        {
            provider = null;
        }

        provider ??= TryDiscoverContainerProvider(detectedProvider);
        if (provider is null)
        {
            if (SecurityOptions.RequireRealDatabaseContainer)
            {
                throw new InvalidOperationException(
                    $"RequireRealDatabaseContainer is enabled and detected '{detectedProvider}', but no ISecurityDatabaseContainerProvider capable of provisioning '{detectedProvider}' is installed or configured.");
            }

            EnsureSqliteConnectionOpened();
            _properties[DatabaseFallbackReasonPropertyKey] =
                $"AutoDetectContainer detected '{detectedProvider}', but no ISecurityDatabaseContainerProvider was available; fell back to SqliteInMemory.";
            return;
        }

        try
        {
            _databaseContainer = provider.Start(detectedProvider, imageName);
            _containerConnectionString = _databaseContainer.ConnectionString;
            _resolvedContainerProviderName = detectedProvider;
            if (configuration is not null && !string.IsNullOrWhiteSpace(_containerConnectionString))
            {
                Dictionary<string, string?> overrides = BuildContainerConnectionStringOverridesWithDatabases(
                    configuration,
                    _containerConnectionString,
                    detectedProvider,
                    out List<(string DatabaseName, string ConnectionString)> distinctDatabases);
                _distinctContainerDatabases = distinctDatabases;
                foreach (KeyValuePair<string, string?> kv in overrides)
                {
                    configuration[kv.Key] = kv.Value;
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogWarning(
                ex,
                "[MuonroiSecurityWebAppFactory] AutoDetectContainer failed to start '{ProviderName}' container ('{ImageName}'): {Message}",
                detectedProvider,
                imageName,
                ex.Message);

            if (SecurityOptions.RequireRealDatabaseContainer)
            {
                throw new InvalidOperationException(
                    $"RequireRealDatabaseContainer is enabled, but AutoDetectContainer failed to start '{detectedProvider}' container ('{imageName}'): {ex.Message}",
                    ex);
            }

            EnsureSqliteConnectionOpened();
            _properties[DatabaseFallbackReasonPropertyKey] =
                $"AutoDetectContainer detected '{detectedProvider}', but starting container '{imageName}' failed ({ex.Message}); fell back to SqliteInMemory.";
        }
    }

    /// <summary>
    /// Builds a generic configuration override dictionary redirecting canonical and discovered relational database
    /// connection strings (including multi-tenant database-per-tenant <c>*:ConnectionString</c> and named
    /// <c>ConnectionStrings:*</c> keys, while excluding non-relational broker/cache keys) to the ephemeral container.
    /// When multiple distinct database names are configured across relational keys (Tier-3 database-per-tenant or
    /// multi-database setups), each distinct database name is preserved on the ephemeral container server; single-DB
    /// apps keep <paramref name="containerConnectionString"/> unchanged.
    /// </summary>
    internal static Dictionary<string, string?> BuildContainerConnectionStringOverrides(
        IConfiguration? existingConfiguration,
        string containerConnectionString,
        string dbType)
    {
        return BuildContainerConnectionStringOverridesWithDatabases(
            existingConfiguration,
            containerConnectionString,
            dbType,
            out _);
    }

    internal static Dictionary<string, string?> BuildContainerConnectionStringOverridesWithDatabases(
        IConfiguration? existingConfiguration,
        string containerConnectionString,
        string dbType,
        out List<(string DatabaseName, string ConnectionString)> distinctDatabases)
    {
        distinctDatabases = [];

        Dictionary<string, string?> overrides = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionStrings:DefaultConnection"] = containerConnectionString,
            ["DatabaseConfigs:DbType"] = dbType,
            ["DatabaseConfigs:ConnectionStrings:PostgreSqlConnectionString"] = containerConnectionString,
            ["DatabaseConfigs:ConnectionStrings:SqlServerConnectionString"] = containerConnectionString,
            ["DatabaseConfigs:ConnectionStrings:MySqlConnectionString"] = containerConnectionString
        };

        if (existingConfiguration is null)
        {
            return overrides;
        }

        List<(string Key, string Value, string? SanitizedDbName, bool IsMultiTenantKey)> relationalEntries = [];
        HashSet<string> distinctMultiTenantDbNames = new(StringComparer.OrdinalIgnoreCase);
        List<KeyValuePair<string, string?>> configEntries = [.. existingConfiguration.AsEnumerable()];

        foreach (KeyValuePair<string, string?> entry in configEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.Key))
            {
                continue;
            }

            bool isNamedConnectionStringKey =
                entry.Key.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase);
            bool isSuffixedConnectionStringKey =
                entry.Key.EndsWith(":ConnectionString", StringComparison.OrdinalIgnoreCase);

            if ((!isNamedConnectionStringKey && !isSuffixedConnectionStringKey)
                || IsNonRelationalConnectionStringKey(entry.Key))
            {
                continue;
            }

            bool isMultiTenantKey = IsMultiTenantConnectionStringKey(entry.Key);

            if (string.IsNullOrWhiteSpace(entry.Value))
            {
                // Redirect empty relational ConnectionStrings:* entries (such as EventBus/Outbox/Inbox SQL DBs
                // left blank in appsettings.json) to the container's live database while ignoring parent sections.
                if (!isNamedConnectionStringKey)
                {
                    continue;
                }

                if (entry.Value is null && HasChildConfigurationKey(configEntries, entry.Key))
                {
                    continue;
                }

                relationalEntries.Add((entry.Key, string.Empty, null, isMultiTenantKey));
                continue;
            }

            string? extractedDbName = ExtractDatabaseNameFromConnectionString(entry.Value);
            string? sanitizedDbName = SanitizeDatabaseIdentifier(extractedDbName);
            relationalEntries.Add((entry.Key, entry.Value, sanitizedDbName, isMultiTenantKey));

            if (isMultiTenantKey && !string.IsNullOrWhiteSpace(sanitizedDbName))
            {
                distinctMultiTenantDbNames.Add(sanitizedDbName);
            }
        }

        // Preserve distinct per-tenant database names ONLY when >= 2 distinct databases originate from
        // multi-tenant configuration keys (Tier-3 database-per-tenant). Single-tenant apps that merely have
        // multiple config keys (e.g., Persistence:ConnectionString + ConfigurationStore:ConnectionString)
        // unify cleanly to containerConnectionString so EF Core provider rebinding stays active.
        bool preserveDistinctDatabases = distinctMultiTenantDbNames.Count >= 2;
        bool isSqlServer = string.Equals(dbType, "SqlServer", StringComparison.OrdinalIgnoreCase);
        HashSet<string> emittedDatabases = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string key, string _, string? sanitizedDbName, bool _) in relationalEntries)
        {
            if (preserveDistinctDatabases)
            {
                string? effectiveDbName = !string.IsNullOrWhiteSpace(sanitizedDbName)
                    ? sanitizedDbName
                    : (isSqlServer ? DeriveDedicatedDatabaseNameFromKey(key) : null);

                if (!string.IsNullOrWhiteSpace(effectiveDbName))
                {
                    string rewritten = RewriteConnectionStringDatabase(containerConnectionString, effectiveDbName);
                    overrides[key] = rewritten;
                    if (emittedDatabases.Add(effectiveDbName))
                    {
                        distinctDatabases.Add((effectiveDbName, rewritten));
                    }

                    continue;
                }
            }

            overrides[key] = containerConnectionString;
        }

        return overrides;
    }

    private static string DeriveDedicatedDatabaseNameFromKey(string configKey)
    {
        if (string.IsNullOrWhiteSpace(configKey))
        {
            return "muonroi_appdb";
        }

        string[] segments = configKey.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? rawSegment = null;
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            string candidate = segments[i];
            if (candidate.Equals("ConnectionString", StringComparison.OrdinalIgnoreCase)
                || candidate.Equals("ConnectionStrings", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            rawSegment = candidate;
            break;
        }

        if (string.IsNullOrWhiteSpace(rawSegment))
        {
            return "muonroi_appdb";
        }

        StringBuilder sb = new(rawSegment.Length);
        foreach (char c in rawSegment)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? char.ToLowerInvariant(c) : '_');
        }

        string cleaned = sb.ToString().Trim('_');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return "muonroi_appdb";
        }

        string derived = "muonroi_" + cleaned;
        return derived.Length > 63 ? derived[..63] : derived;
    }

    private static bool IsMultiTenantConnectionStringKey(string key)
    {
        return key.Contains("Tenants:", StringComparison.OrdinalIgnoreCase)
            || key.Contains("MultiTenancy:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasChildConfigurationKey(
        List<KeyValuePair<string, string?>> entries,
        string parentKey)
    {
        string prefix = parentKey + ":";
        foreach (KeyValuePair<string, string?> candidate in entries)
        {
            if (!string.IsNullOrWhiteSpace(candidate.Key)
                && candidate.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractDatabaseNameFromConnectionString(string connectionString)
    {
        string trimmed = connectionString.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        if (trimmed.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            string pathDb = uri.AbsolutePath.Trim('/');
            return string.IsNullOrWhiteSpace(pathDb) ? null : pathDb;
        }

        try
        {
            System.Data.Common.DbConnectionStringBuilder csb = new() { ConnectionString = trimmed };
            if (csb.TryGetValue("Database", out object? dbObj) && dbObj is string dbVal && !string.IsNullOrWhiteSpace(dbVal))
            {
                return dbVal;
            }

            if (csb.TryGetValue("Initial Catalog", out object? catObj) && catObj is string catVal && !string.IsNullOrWhiteSpace(catVal))
            {
                return catVal;
            }
        }
        catch (ArgumentException ex)
        {
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                ex,
                "[MuonroiSecurityWebAppFactory] Fallback semicolon parsing for connection string database extraction: {Message}",
                ex.Message);
        }

        string[] parts = trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string k = part[..eq].Trim();
            if (k.Equals("Database", StringComparison.OrdinalIgnoreCase)
                || k.Equals("Initial Catalog", StringComparison.OrdinalIgnoreCase))
            {
                string val = part[(eq + 1)..].Trim().Trim('"', '\'', '[', ']', '`');
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }

        return null;
    }

    private static string? SanitizeDatabaseIdentifier(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        string cleaned = rawName.Trim().Trim('"', '\'', '[', ']', '`');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return null;
        }

        if (cleaned.Equals("master", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("model", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("msdb", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("tempdb", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("postgres", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("template0", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("template1", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("mysql", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("information_schema", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("performance_schema", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("sys", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        StringBuilder sb = new(cleaned.Length);
        foreach (char c in cleaned)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        }

        string identifier = sb.ToString().Trim('_');
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return null;
        }

        if (char.IsDigit(identifier[0]))
        {
            identifier = "db_" + identifier;
        }

        return identifier.Length > 63 ? identifier[..63] : identifier;
    }

    private static string RewriteConnectionStringDatabase(string containerConnectionString, string sanitizedDatabaseName)
    {
        string trimmed = containerConnectionString.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            UriBuilder ub = new(uri) { Path = "/" + sanitizedDatabaseName };
            return ub.Uri.ToString();
        }

        try
        {
            System.Data.Common.DbConnectionStringBuilder csb = new() { ConnectionString = trimmed };
            _ = csb.Remove("Initial Catalog");
            _ = csb.Remove("Database");
            csb["Database"] = sanitizedDatabaseName;
            return csb.ConnectionString;
        }
        catch (ArgumentException ex)
        {
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                ex,
                "[MuonroiSecurityWebAppFactory] Fallback semicolon rewrite for database '{DatabaseName}': {Message}",
                sanitizedDatabaseName,
                ex.Message);
        }

        string[] parts = trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> kept = [];
        foreach (string part in parts)
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                string k = part[..eq].Trim();
                if (k.Equals("Database", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("Initial Catalog", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            kept.Add(part);
        }

        kept.Add($"Database={sanitizedDatabaseName}");
        return string.Join(';', kept) + ";";
    }

    private static bool IsNonRelationalConnectionStringKey(string key)
    {
        return key.Contains("Redis", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Kafka", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Rabbit", StringComparison.OrdinalIgnoreCase)
            || key.Contains("ServiceBus", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Mongo", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Blob", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Minio", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Storage", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Elastic", StringComparison.OrdinalIgnoreCase)
            || key.Contains("SignalR", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Inspects EF Core <see cref="DbContextOptions"/> / <c>IDbContextOptionsConfiguration&lt;&gt;</c> registrations
    /// and <see cref="IConfiguration"/> connection strings to detect the target relational database provider
    /// (<c>"PostgreSql"</c>, <c>"SqlServer"</c>, or <c>"MySql"</c>).
    /// </summary>
    /// <param name="services">Application service registrations.</param>
    /// <param name="configuration">Optional application configuration.</param>
    /// <returns>The normalized provider key, or <see langword="null"/> when no supported provider is detected.</returns>
    internal static string? DetectConfiguredDatabaseProvider(
        IServiceCollection services,
        IConfiguration? configuration)
    {
        ArgumentNullException.ThrowIfNull(services);

        foreach (ServiceDescriptor descriptor in services)
        {
            if (descriptor.IsKeyedService)
            {
                continue;
            }

            if (descriptor.ImplementationInstance is DbContextOptions dbContextOptions)
            {
                foreach (IDbContextOptionsExtension extension in dbContextOptions.Extensions)
                {
                    string? matchedExt = MatchProviderToken(extension.GetType().FullName);
                    if (matchedExt is not null)
                    {
                        return matchedExt;
                    }
                }
            }

            string? matchedService = MatchProviderToken(descriptor.ServiceType.FullName)
                ?? MatchProviderToken(descriptor.ImplementationType?.FullName)
                ?? MatchProviderToken(descriptor.ImplementationInstance?.GetType().FullName)
                ?? MatchProviderToken(descriptor.ImplementationFactory?.Method.DeclaringType?.FullName)
                ?? MatchProviderToken(descriptor.ImplementationFactory?.Method.Name);

            if (matchedService is not null)
            {
                return matchedService;
            }

            if (descriptor.ImplementationInstance is object instance
                && descriptor.ServiceType.IsGenericType
                && descriptor.ServiceType.Name.Contains("IDbContextOptionsConfiguration", StringComparison.Ordinal))
            {
                string? matchedConfig = InspectDbContextOptionsConfigurationInstance(instance);
                if (matchedConfig is not null)
                {
                    return matchedConfig;
                }
            }
        }

        if (configuration is null)
        {
            return null;
        }

        string? fromDbType = MatchProviderToken(configuration["DatabaseConfigs:DbType"]);
        if (fromDbType is not null)
        {
            return fromDbType;
        }

        List<IConfigurationSection> connectionEntries = [];
        connectionEntries.AddRange(configuration.GetSection("ConnectionStrings").GetChildren());
        connectionEntries.AddRange(configuration.GetSection("DatabaseConfigs:ConnectionStrings").GetChildren());

        foreach (IConfigurationSection entry in connectionEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.Value))
            {
                continue;
            }

            string? matchedValue = MatchProviderToken(entry.Value)
                ?? MatchConnectionStringHeuristics(entry.Value);
            if (matchedValue is not null)
            {
                return matchedValue;
            }
        }

        foreach (IConfigurationSection entry in connectionEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.Value))
            {
                continue;
            }

            string? matchedKey = MatchProviderToken(entry.Key);
            if (matchedKey is not null)
            {
                return matchedKey;
            }
        }

        return null;
    }

    /// <summary>
    /// Enforces the fail-closed sandbox guard when deep runtime simulation runs with
    /// <see cref="SecurityDatabaseProvider.UseApplicationDefault"/> and <see cref="MuonroiSecurityTestOptions.AllowNonLocalDatabase"/>
    /// is <see langword="false"/>, rejecting any configured connection string targeting a non-local remote host.
    /// </summary>
    /// <param name="configuration">Application configuration to inspect.</param>
    internal static void EnforceLocalDatabaseGuard(IConfiguration? configuration)
    {
        if (configuration is null)
        {
            return;
        }

        List<IConfigurationSection> sections = [];
        sections.AddRange(configuration.GetSection("ConnectionStrings").GetChildren());
        sections.AddRange(configuration.GetSection("DatabaseConfigs:ConnectionStrings").GetChildren());

        foreach (IConfigurationSection entry in sections)
        {
            if (string.IsNullOrWhiteSpace(entry.Value))
            {
                continue;
            }

            string host = ExtractConnectionStringHost(entry.Value);
            if (!IsAllowedLocalHost(host))
            {
                throw new InvalidOperationException(
                    $"Fail-closed deep simulation sandbox guard blocked non-local database connection string '{entry.Key}' targeting host '{host}'. " +
                    "Use SecurityDatabaseProvider.SqliteInMemory / AutoDetectContainer, point ConnectionStrings to localhost/127.0.0.1/::1/:memory:/(localdb), " +
                    "or explicitly opt in by setting MuonroiSecurityTestOptions.AllowNonLocalDatabase = true.");
            }
        }
    }

    private static string? InspectDbContextOptionsConfigurationInstance(object instance)
    {
        foreach (FieldInfo field in instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            object? value = field.GetValue(instance);
            if (value is null)
            {
                continue;
            }

            if (value is Delegate del)
            {
                string? matchedDelegate = MatchProviderToken(del.Method.DeclaringType?.FullName)
                    ?? MatchProviderToken(del.Method.Name)
                    ?? MatchProviderToken(del.Target?.GetType().FullName);
                if (matchedDelegate is not null)
                {
                    return matchedDelegate;
                }
            }
            else
            {
                string? matchedField = MatchProviderToken(value.GetType().FullName);
                if (matchedField is not null)
                {
                    return matchedField;
                }
            }
        }

        return null;
    }

    private static string? MatchProviderToken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (text.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Postgres", StringComparison.OrdinalIgnoreCase))
        {
            return "PostgreSql";
        }

        if (text.Contains("SqlServer", StringComparison.OrdinalIgnoreCase)
            || text.Contains("SqlClient", StringComparison.OrdinalIgnoreCase)
            || text.Contains("MsSql", StringComparison.OrdinalIgnoreCase))
        {
            return "SqlServer";
        }

        if (text.Contains("MySql", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Pomelo", StringComparison.OrdinalIgnoreCase))
        {
            return "MySql";
        }

        return null;
    }

    private static string? MatchConnectionStringHeuristics(string connectionString)
    {
        if (connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains(".sqlite", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (connectionString.Contains("Port=5432", StringComparison.OrdinalIgnoreCase)
            || (connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase)
                && connectionString.Contains("Username=", StringComparison.OrdinalIgnoreCase)))
        {
            return "PostgreSql";
        }

        if (connectionString.Contains("Port=3306", StringComparison.OrdinalIgnoreCase)
            || (connectionString.Contains("Server=", StringComparison.OrdinalIgnoreCase)
                && connectionString.Contains("Uid=", StringComparison.OrdinalIgnoreCase)))
        {
            return "MySql";
        }

        if (connectionString.Contains("Initial Catalog=", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains("Trusted_Connection=", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains("TrustServerCertificate=", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains("MultipleActiveResultSets=", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains("(localdb)", StringComparison.OrdinalIgnoreCase))
        {
            return "SqlServer";
        }

        return null;
    }

    private static string ExtractConnectionStringHost(string connectionString)
    {
        string trimmed = connectionString.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        if (trimmed.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.Trim('[', ']');
        }

        string[] parts = trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            int equalsIndex = part.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            string key = part[..equalsIndex].Trim();
            if (!key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("Server", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("Data Source", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("DataSource", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("Addr", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("Address", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("Network Address", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string value = part[(equalsIndex + 1)..].Trim().Trim('"', '\'');
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            if (value.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return ":memory:";
            }

            if ((key.Equals("Data Source", StringComparison.OrdinalIgnoreCase)
                 || key.Equals("DataSource", StringComparison.OrdinalIgnoreCase))
                && IsLocalDatabaseFilePath(value))
            {
                return ":memory:";
            }

            if (value.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase))
            {
                return "(localdb)";
            }

            if (value.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase))
            {
                value = value[4..];
            }
            else if (value.StartsWith("np:", StringComparison.OrdinalIgnoreCase))
            {
                value = value[3..];
            }

            int commaIdx = value.IndexOf(',');
            if (commaIdx >= 0)
            {
                value = value[..commaIdx];
            }

            if (value.StartsWith('['))
            {
                int closingBracket = value.IndexOf(']');
                if (closingBracket > 1)
                {
                    return value[1..closingBracket];
                }
            }

            if (value.Equals("::1", StringComparison.Ordinal))
            {
                return "::1";
            }

            int firstColon = value.IndexOf(':');
            int lastColon = value.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon)
            {
                value = value[..firstColon];
            }

            int backslashIdx = value.IndexOf('\\');
            if (backslashIdx > 0)
            {
                value = value[..backslashIdx];
            }

            return value.Trim();
        }

        return string.Empty;
    }

    private static bool IsLocalDatabaseFilePath(string value)
    {
        // Windows drive path (e.g., C:\temp\app.db or D:/data/app.sqlite)
        if (value.Length >= 3
            && char.IsLetter(value[0])
            && value[1] == ':'
            && (value[2] == '\\' || value[2] == '/'))
        {
            return true;
        }

        // Unix absolute local path (e.g., /tmp/app.db, excluding UNC //server/share)
        if (value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        // Relative SQLite file path (e.g., muonroi-rule-engine.db or ./data/app.sqlite)
        return value.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedLocalHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.Ordinal)
            || host.Equals("::1", StringComparison.Ordinal)
            || host.Equals("[::1]", StringComparison.Ordinal)
            || host.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase);
    }

    private static IConfiguration? TryResolveConfigurationFromServices(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor descriptor = services[i];
            if (descriptor.IsKeyedService)
            {
                continue;
            }

            if (descriptor.ServiceType == typeof(IConfiguration)
                && descriptor.ImplementationInstance is IConfiguration config)
            {
                return config;
            }
        }

        return null;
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

        if (!string.IsNullOrWhiteSpace(_containerConnectionString))
        {
            string providerName = _resolvedContainerProviderName
                ?? (SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.PostgreSqlTestcontainer
                    ? "PostgreSql"
                    : "SqlServer");

            // When multiple distinct per-tenant / per-service databases are configured and the application already
            // registers the matching relational provider, preserve its tenant-aware DbContextOptions<T> factories
            // so each request resolves its distinct rewritten database connection string from IConfiguration.
            if (_distinctContainerDatabases.Count >= 2)
            {
                string? registeredServiceProvider = DetectConfiguredDatabaseProvider(services, null);
                if (string.IsNullOrWhiteSpace(registeredServiceProvider)
                    || string.Equals(registeredServiceProvider, providerName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            MethodInfo? genericContainerHelper = typeof(MuonroiSecurityWebAppFactory<TEntryPoint>).GetMethod(
                nameof(ReplaceDbContextWithContainerProvider),
                BindingFlags.NonPublic | BindingFlags.Static);

            if (genericContainerHelper is not null)
            {
                foreach (Type ctxType in dbContextTypes)
                {
                    genericContainerHelper
                        .MakeGenericMethod(ctxType)
                        .Invoke(null, [services, providerName, _containerConnectionString, SecurityOptions.RequireRealDatabaseContainer]);
                }
            }

            return;
        }

        if (_sqliteConnection is not null)
        {
            MethodInfo? genericHelper = typeof(MuonroiSecurityWebAppFactory<TEntryPoint>).GetMethod(
                nameof(ReplaceDbContextWithSqlite),
                BindingFlags.NonPublic | BindingFlags.Static);

            if (genericHelper is not null)
            {
                string sqliteConnectionString = _sqliteConnection.ConnectionString;
                foreach (Type ctxType in dbContextTypes)
                {
                    genericHelper.MakeGenericMethod(ctxType).Invoke(null, [services, sqliteConnectionString]);
                }
            }
        }
    }

    private static void ReplaceDbContextWithSqlite<TDbContext>(
        IServiceCollection services,
        string connectionString)
        where TDbContext : DbContext
    {
        RemoveExistingDbContextOptions<TDbContext>(services);
        services.TryAddScoped(_ => new ScopedSqliteConnectionHolder(connectionString));

        services.AddScoped<DbContextOptions<TDbContext>>(sp =>
        {
            ScopedSqliteConnectionHolder holder = sp.GetRequiredService<ScopedSqliteConnectionHolder>();
            DbContextOptionsBuilder<TDbContext> builder = new();
            builder.UseSqlite(holder.Connection);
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

    private sealed class ScopedSqliteConnectionHolder : IDisposable, IAsyncDisposable
    {
        public SqliteConnection Connection { get; }

        public ScopedSqliteConnectionHolder(string connectionString)
        {
            Connection = new SqliteConnection(connectionString);
            Connection.Open();
        }

        public void Dispose() => Connection.Dispose();

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static void ReplaceDbContextWithContainerProvider<TDbContext>(
        IServiceCollection services,
        string providerName,
        string connectionString,
        bool requireRealDatabaseContainer)
        where TDbContext : DbContext
    {
        MethodInfo? providerExtension = FindRelationalUseExtension(providerName);
        if (providerExtension is null)
        {
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogWarning(
                "[MuonroiSecurityWebAppFactory] Could not locate EF Core relational extension method for provider '{ProviderName}' while rebinding DbContext '{DbContextType}'.",
                providerName,
                typeof(TDbContext).FullName);

            if (requireRealDatabaseContainer)
            {
                throw new InvalidOperationException(
                    $"Could not locate the EF Core '{providerName}' Use*() extension method to rebind '{typeof(TDbContext).Name}' to the ephemeral database container. " +
                    "Ensure the matching EF Core provider package (e.g., Npgsql.EntityFrameworkCore.PostgreSQL or Microsoft.EntityFrameworkCore.SqlServer) is present in the test output directory.");
            }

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

    internal static MethodInfo? FindRelationalUseExtension(string providerName)
        => SecurityDatabaseProviderHelper.FindRelationalUseExtension(providerName);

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

        if (!string.IsNullOrWhiteSpace(_containerConnectionString) && _distinctContainerDatabases.Count >= 2)
        {
            string providerName = _resolvedContainerProviderName
                ?? (SecurityOptions.DatabaseProvider == SecurityDatabaseProvider.PostgreSqlTestcontainer
                    ? "PostgreSql"
                    : "SqlServer");

            EnsureDistinctContainerDatabasesCreated(
                providerName,
                _containerConnectionString,
                _distinctContainerDatabases,
                logger);

            InitializeSchemasAcrossDistinctDatabases(
                rootServices,
                providerName,
                _distinctContainerDatabases,
                logger);
            return;
        }

        using IServiceScope scope = rootServices.CreateScope();
        foreach (Type ctxType in _discoveredDbContextTypes)
        {
            try
            {
                if (scope.ServiceProvider.GetService(ctxType) is DbContext dbContext)
                {
                    EnsureDbContextTablesCreated(dbContext, logger);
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

    private static void EnsureDistinctContainerDatabasesCreated(
        string providerName,
        string adminConnectionString,
        IReadOnlyList<(string DatabaseName, string ConnectionString)> distinctDatabases,
        ILogger logger)
    {
        Type? connectionType = ResolveRelationalDbConnectionType(providerName);
        if (connectionType is null)
        {
            logger.LogDebug(
                "[MuonroiSecurityWebAppFactory] Could not resolve ADO.NET DbConnection type for provider '{ProviderName}'; deferring DB creation to EF EnsureCreated.",
                providerName);
            return;
        }

        try
        {
            using System.Data.Common.DbConnection? connection =
                Activator.CreateInstance(connectionType, adminConnectionString) as System.Data.Common.DbConnection;
            if (connection is null)
            {
                return;
            }

            connection.Open();
            foreach ((string dbName, string _) in distinctDatabases)
            {
                try
                {
                    using System.Data.Common.DbCommand cmd = connection.CreateCommand();
                    if (string.Equals(providerName, "SqlServer", StringComparison.OrdinalIgnoreCase))
                    {
                        cmd.CommandText = $"IF DB_ID(N'{dbName}') IS NULL BEGIN CREATE DATABASE [{dbName}]; END";
                        _ = cmd.ExecuteNonQuery();
                    }
                    else if (string.Equals(providerName, "PostgreSql", StringComparison.OrdinalIgnoreCase))
                    {
                        cmd.CommandText = $"SELECT 1 FROM pg_database WHERE datname = '{dbName}'";
                        object? exists = cmd.ExecuteScalar();
                        if (exists is null or DBNull)
                        {
                            using System.Data.Common.DbCommand createCmd = connection.CreateCommand();
                            createCmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
                            _ = createCmd.ExecuteNonQuery();
                        }
                    }
                    else if (string.Equals(providerName, "MySql", StringComparison.OrdinalIgnoreCase))
                    {
                        cmd.CommandText = $"CREATE DATABASE IF NOT EXISTS `{dbName}`;";
                        _ = cmd.ExecuteNonQuery();
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "[MuonroiSecurityWebAppFactory] Failed creating distinct container database '{DatabaseName}' on '{ProviderName}': {Message}",
                        dbName,
                        providerName,
                        ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[MuonroiSecurityWebAppFactory] Failed opening admin connection to provision distinct '{ProviderName}' databases: {Message}",
                providerName,
                ex.Message);
        }
    }

    private void InitializeSchemasAcrossDistinctDatabases(
        IServiceProvider rootServices,
        string providerName,
        IReadOnlyList<(string DatabaseName, string ConnectionString)> distinctDatabases,
        ILogger logger)
    {
        if (_discoveredDbContextTypes.Count == 0)
        {
            return;
        }

        MethodInfo? providerExtension = FindRelationalUseExtension(providerName);
        if (providerExtension is null)
        {
            logger.LogWarning(
                "[MuonroiSecurityWebAppFactory] Could not locate EF Core relational extension for '{ProviderName}' while initializing schemas across distinct databases.",
                providerName);
            return;
        }

        foreach ((string dbName, string dbConnectionString) in distinctDatabases)
        {
            using IServiceScope scope = rootServices.CreateScope();
            foreach (Type ctxType in _discoveredDbContextTypes)
            {
                try
                {
                    Type optionsBuilderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(ctxType);
                    if (Activator.CreateInstance(optionsBuilderType) is not DbContextOptionsBuilder optionsBuilder)
                    {
                        continue;
                    }

                    ParameterInfo[] parameters = providerExtension.GetParameters();
                    object?[] invokeArgs = new object?[parameters.Length];
                    invokeArgs[0] = optionsBuilder;
                    invokeArgs[1] = dbConnectionString;
                    for (int i = 2; i < parameters.Length; i++)
                    {
                        invokeArgs[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
                    }

                    providerExtension.Invoke(null, invokeArgs);

                    if (ActivatorUtilities.CreateInstance(scope.ServiceProvider, ctxType, optionsBuilder.Options) is DbContext dbContext)
                    {
                        using (dbContext)
                        {
                            EnsureDbContextTablesCreated(dbContext, logger);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "[MuonroiSecurityWebAppFactory] EnsureCreated failed for DbContext {ContextType} on database '{DatabaseName}': {Message}",
                        ctxType.FullName,
                        dbName,
                        ex.Message);
                }
            }
        }
    }

    /// <summary>
    /// Ensures EF Core entity tables exist for <paramref name="dbContext"/> even when another startup bootstrapper
    /// (for example EventBus outbox/inbox, CAP, Hangfire, or Quartz) already created unrelated tables in the same
    /// database before <see cref="Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade.EnsureCreated"/> ran.
    /// </summary>
    internal static void EnsureDbContextTablesCreated(DbContext dbContext, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        if (dbContext.Database.EnsureCreated())
        {
            return;
        }

        // EF Core's EnsureCreated() returns false and skips table creation whenever ANY table already exists
        // in the database (such as [tcis_bus].* / cap.* / HangFire.* created by an IHostedService bootstrapper).
        // Verify whether the first mapped entity table actually exists; if missing, invoke IRelationalDatabaseCreator.CreateTables().
        IEntityType? firstMappedEntity = dbContext.Model
            .GetEntityTypes()
            .FirstOrDefault(static e => !e.IsOwned() && !string.IsNullOrWhiteSpace(e.GetTableName()));

        if (firstMappedEntity is null)
        {
            return;
        }

        string? tableName = firstMappedEntity.GetTableName();
        if (string.IsNullOrWhiteSpace(tableName) || RelationalTableExists(dbContext, tableName, firstMappedEntity.GetSchema()))
        {
            return;
        }

        Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator? creator =
            dbContext.Database.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>();
        if (creator is null)
        {
            return;
        }

        try
        {
            creator.CreateTables();
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[MuonroiSecurityWebAppFactory] IRelationalDatabaseCreator.CreateTables fallback for {ContextType} reported: {Message}",
                dbContext.GetType().FullName,
                ex.Message);
        }
    }

    private static bool RelationalTableExists(DbContext dbContext, string tableName, string? schemaName)
    {
        try
        {
            System.Data.Common.DbConnection connection = dbContext.Database.GetDbConnection();
            bool shouldClose = connection.State != System.Data.ConnectionState.Open;
            if (shouldClose)
            {
                connection.Open();
            }

            try
            {
                using System.Data.Common.DbCommand cmd = connection.CreateCommand();
                string provider = dbContext.Database.ProviderName ?? string.Empty;
                if (provider.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
                {
                    cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND lower(name) = lower(@t) LIMIT 1";
                    System.Data.Common.DbParameter p = cmd.CreateParameter();
                    p.ParameterName = "@t";
                    p.Value = tableName;
                    cmd.Parameters.Add(p);
                }
                else
                {
                    cmd.CommandText = string.IsNullOrWhiteSpace(schemaName)
                        ? "SELECT 1 FROM INFORMATION_SCHEMA.TABLES WHERE LOWER(TABLE_NAME) = LOWER(@t)"
                        : "SELECT 1 FROM INFORMATION_SCHEMA.TABLES WHERE LOWER(TABLE_NAME) = LOWER(@t) AND LOWER(TABLE_SCHEMA) = LOWER(@s)";
                    System.Data.Common.DbParameter pt = cmd.CreateParameter();
                    pt.ParameterName = "@t";
                    pt.Value = tableName;
                    cmd.Parameters.Add(pt);
                    if (!string.IsNullOrWhiteSpace(schemaName))
                    {
                        System.Data.Common.DbParameter ps = cmd.CreateParameter();
                        ps.ParameterName = "@s";
                        ps.Value = schemaName;
                        cmd.Parameters.Add(ps);
                    }
                }

                object? scalar = cmd.ExecuteScalar();
                return scalar is not null && scalar != DBNull.Value;
            }
            finally
            {
                if (shouldClose && connection.State == System.Data.ConnectionState.Open)
                {
                    connection.Close();
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger<MuonroiSecurityWebAppFactory<TEntryPoint>>.Instance.LogDebug(
                ex,
                "[MuonroiSecurityWebAppFactory] Could not verify existence of table '{Table}': {Message}",
                tableName,
                ex.Message);
            return true;
        }
    }

    private static Type? ResolveRelationalDbConnectionType(string providerName)
    {
        (string AssemblyName, string TypeName)[] candidates = providerName switch
        {
            "SqlServer" =>
            [
                ("Microsoft.Data.SqlClient", "Microsoft.Data.SqlClient.SqlConnection"),
                ("System.Data.SqlClient", "System.Data.SqlClient.SqlConnection")
            ],
            "PostgreSql" =>
            [
                ("Npgsql", "Npgsql.NpgsqlConnection")
            ],
            "MySql" =>
            [
                ("MySqlConnector", "MySqlConnector.MySqlConnection"),
                ("MySql.Data", "MySql.Data.MySqlClient.MySqlConnection")
            ],
            _ => []
        };

        foreach ((string assemblyName, string typeName) in candidates)
        {
            Assembly? asm = TryLoadOptionalAssembly(assemblyName);
            Type? connType = asm?.GetType(typeName, throwOnError: false);
            if (connType is not null && typeof(System.Data.Common.DbConnection).IsAssignableFrom(connType))
            {
                return connType;
            }
        }

        return null;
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

    /// <summary>
    /// Exports the canonical developer-ready <c>summary.json</c> for <paramref name="report"/> (preserving
    /// <c>Category</c>, <c>IsDevViewIncluded</c>, <c>DevViewExclusionReason</c>, <c>AffectedEndpoints</c>,
    /// <c>AffectedPersonas</c>, and <c>Coverage.Disclosure</c>) so consumer harnesses do not drop fields.
    /// </summary>
    /// <param name="report">The completed security audit report.</param>
    /// <param name="outputPath">Target file path (for example <c>summary.json</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static Task WriteCanonicalSummaryAsync(
        MSecurityAuditReport report,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        Reporting.SecuritySummaryJsonWriter writer = new();
        return writer.WriteToFileAsync(report, outputPath, cancellationToken);
    }
}
