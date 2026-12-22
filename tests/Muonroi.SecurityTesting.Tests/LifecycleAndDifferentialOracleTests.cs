using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class LifecycleAndDifferentialOracleTests
{
    // -------------------------------------------------------------------------
    // MSEC301: DiContainerIntegrityAuditor
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DiContainerIntegrityAuditor_Detects_Captive_ScopedInSingleton_Dependency()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<CaptiveDependencyStartup> factory = new(options);
        SecurityScenarioContext context = BuildScenarioContext(factory);

        DiContainerIntegrityAuditor auditor = new();
        SecurityDeepSimulationModuleResult result = await auditor.ExecuteAsync(context);

        result.ProbesExecuted.Should().BeGreaterThan(0);
        MSecurityFinding captiveFinding = result.Findings.Should()
            .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC301 && f.CweId == "CWE-662")
            .Subject;

        captiveFinding.Severity.Should().Be(MSecuritySeverity.Critical);
        captiveFinding.IsRuntimeFinding.Should().BeTrue();
        captiveFinding.LocationType.Should().Contain(nameof(CaptiveSingletonService));
        captiveFinding.Evidence.Should().Contain(nameof(IScopedTenantState));
    }

    [Fact]
    public async Task DiContainerIntegrityAuditor_Detects_Missing_Dependency_On_Activation()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<MissingDependencyStartup> factory = new(options);
        SecurityScenarioContext context = BuildScenarioContext(factory);

        DiContainerIntegrityAuditor auditor = new();
        SecurityDeepSimulationModuleResult result = await auditor.ExecuteAsync(context);

        result.ProbesExecuted.Should().BeGreaterThan(0);
        MSecurityFinding missingFinding = result.Findings.Should()
            .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC301 && f.CweId == "CWE-754")
            .Subject;

        missingFinding.Severity.Should().Be(MSecuritySeverity.Critical);
        missingFinding.IsRuntimeFinding.Should().BeTrue();
        missingFinding.Message.Should().Contain(nameof(IMissingInventoryClient));
        missingFinding.Evidence.Should().Contain(nameof(BrokenInventoryService));
    }

    [Fact]
    public async Task DiContainerIntegrityAuditor_Returns_Zero_Findings_On_Clean_Di_Host()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<CleanDiStartup> factory = new(options);
        SecurityScenarioContext context = BuildScenarioContext(factory);

        DiContainerIntegrityAuditor auditor = new();
        SecurityDeepSimulationModuleResult result = await auditor.ExecuteAsync(context);

        result.ProbesExecuted.Should().BeGreaterThan(0);
        result.Findings.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // MSEC302: MiddlewareLifecycleProbe
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MiddlewareLifecycleProbe_Detects_Swallowed_Exception_Converted_To_200_Ok()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<SwallowedExceptionMiddlewareStartup> factory = new(options);
        SecurityScenarioContext context = BuildScenarioContext(factory);

        MiddlewareLifecycleProbe probe = new();
        SecurityDeepSimulationModuleResult result = await probe.ExecuteAsync(context);

        MSecurityFinding swallowedFinding = result.Findings.Should()
            .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC302 && f.CweId == "CWE-390")
            .Subject;

        swallowedFinding.Severity.Should().Be(MSecuritySeverity.High);
        swallowedFinding.IsRuntimeFinding.Should().BeTrue();
        swallowedFinding.EndpointId.Should().Be("GET /api/lifecycle/swallow-error");
        swallowedFinding.Evidence.Should().Contain("FinalStatus=200");
        swallowedFinding.Evidence.Should().Contain("InvalidOperationException");

        factory.Properties.TryGetValue(MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey, out object? rawObservations)
            .Should().BeTrue();
        rawObservations.Should().BeAssignableTo<IReadOnlyList<MiddlewareLifecycleObservation>>();
        ((IReadOnlyList<MiddlewareLifecycleObservation>)rawObservations!)
            .Should().Contain(static o => o.ExceptionSwallowedToOk && o.StatusCode == StatusCodes.Status200OK);
    }

    [Fact]
    public async Task MiddlewareLifecycleProbe_Detects_Concurrent_CrossTenant_Static_Context_Bleed()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<CrossTenantBleedMiddlewareStartup> factory = new(options);
        SecurityScenarioContext context = BuildScenarioContext(factory);

        MiddlewareLifecycleProbe probe = new();
        SecurityDeepSimulationModuleResult result = await probe.ExecuteAsync(context);

        MSecurityFinding bleedFinding = result.Findings.Should()
            .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC302 && f.CweId == "CWE-362")
            .Subject;

        bleedFinding.Severity.Should().Be(MSecuritySeverity.Critical);
        bleedFinding.IsRuntimeFinding.Should().BeTrue();
        bleedFinding.EndpointId.Should().Be("GET /api/lifecycle/tenant-context");
        bleedFinding.Evidence.Should().Contain("tenant-a");
        bleedFinding.Evidence.Should().Contain("tenant-b");
    }

    [Fact]
    public async Task MiddlewareLifecycleProbe_Returns_Zero_Findings_On_Clean_Middleware_Host()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<CleanMiddlewareStartup> factory = new(options);
        SecurityScenarioContext context = BuildScenarioContext(factory);

        MiddlewareLifecycleProbe probe = new();
        SecurityDeepSimulationModuleResult result = await probe.ExecuteAsync(context);

        result.ProbesExecuted.Should().BeGreaterThan(0);
        result.Findings.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // MSEC304: InsideOutDifferentialOracle
    // -------------------------------------------------------------------------

    [Fact]
    public async Task InsideOutDifferentialOracle_Detects_Safe_Get_Endpoint_Mutating_EfCore_Database()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<MutatingGetStartup> factory = new(options);
        SeedOracleItem(factory.Services, id: 1, name: "BaselineItem", viewCount: 0);

        SecurityScenarioContext context = BuildScenarioContext(factory);
        InsideOutDifferentialOracle oracle = new(options);
        SecurityDeepSimulationModuleResult result = await oracle.ExecuteAsync(context);

        List<MSecurityFinding> sideEffectFindings = result.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC304 && f.CweId == "CWE-650")
            .ToList();

        sideEffectFindings.Should().HaveCount(2);
        sideEffectFindings.Should().OnlyContain(static f =>
            f.Severity == MSecuritySeverity.High
            && f.OwaspApiCategory == "API8:2023"
            && f.OwaspTop10Category == "A04:2025"
            && f.IsRuntimeFinding);

        sideEffectFindings.Should().Contain(static f => f.EndpointId == "GET /api/oracle/mutating-insert");
        sideEffectFindings.Should().Contain(static f => f.EndpointId == "GET /api/oracle/mutating-update");

        // Wave 15: a GET that only appends passive log/audit journal rows (SystemLogs/AuditLogs)
        // is not a safe-method side effect and must not raise MSEC304.
        sideEffectFindings.Should().NotContain(static f => f.EndpointId == "GET /api/oracle/audit-only");
    }

    [Fact]
    public async Task InsideOutDifferentialOracle_Detects_NonDevelopment_500_StackTrace_Leakage()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true
        };

        await using MuonroiSecurityWebAppFactory<StackTraceLeakStartup> factory = new(options);
        SecurityScenarioContext context = BuildScenarioContext(factory);

        InsideOutDifferentialOracle oracle = new(options);
        SecurityDeepSimulationModuleResult result = await oracle.ExecuteAsync(context);

        MSecurityFinding stackFinding = result.Findings.Should()
            .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC304 && f.CweId == "CWE-209")
            .Subject;

        stackFinding.Severity.Should().Be(MSecuritySeverity.High);
        stackFinding.IsRuntimeFinding.Should().BeTrue();
        stackFinding.EndpointId.Should().Be("GET /api/oracle/items/{id}");
        stackFinding.Evidence.Should().Contain("Status=HTTP 500");
    }

    [Fact]
    public async Task InsideOutDifferentialOracle_StrictRestContractChecks_Are_OptIn()
    {
        MuonroiSecurityTestOptions relaxedOptions = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true,
            EnableStrictRestContractChecks = false
        };

        await using MuonroiSecurityWebAppFactory<PlainTextErrorStartup> relaxedFactory = new(relaxedOptions);
        SecurityScenarioContext relaxedContext = BuildScenarioContext(relaxedFactory);
        InsideOutDifferentialOracle relaxedOracle = new(relaxedOptions);
        SecurityDeepSimulationModuleResult relaxedResult = await relaxedOracle.ExecuteAsync(relaxedContext);

        relaxedResult.Findings.Should().BeEmpty();

        MuonroiSecurityTestOptions strictOptions = new()
        {
            EnvironmentName = "Production",
            EnableDeepRuntimeSimulation = true,
            EnableStrictRestContractChecks = true
        };

        await using MuonroiSecurityWebAppFactory<PlainTextErrorStartup> strictFactory = new(strictOptions);
        SecurityScenarioContext strictContext = BuildScenarioContext(strictFactory);
        InsideOutDifferentialOracle strictOracle = new(strictOptions);
        SecurityDeepSimulationModuleResult strictResult = await strictOracle.ExecuteAsync(strictContext);

        MSecurityFinding restFinding = strictResult.Findings.Should()
            .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC304 && f.CweId == "CWE-755")
            .Subject;

        restFinding.IsRuntimeFinding.Should().BeTrue();
        restFinding.Evidence.Should().Contain("text/plain");
    }

    [Fact]
    public async Task InsideOutDifferentialOracle_Returns_Zero_Findings_On_Clean_Rest_Host()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnvironmentName = "Production",
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableDeepRuntimeSimulation = true,
            EnableStrictRestContractChecks = true
        };

        await using MuonroiSecurityWebAppFactory<CleanRestOracleStartup> factory = new(options);
        SeedOracleItem(factory.Services, id: 1, name: "CleanItem", viewCount: 5);

        SecurityScenarioContext context = BuildScenarioContext(factory);
        InsideOutDifferentialOracle oracle = new(options);
        SecurityDeepSimulationModuleResult result = await oracle.ExecuteAsync(context);

        result.ProbesExecuted.Should().BeGreaterThan(0);
        result.Findings.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // Auto-Detect DB Provider, Fail-Fast, and Fail-Closed Sandbox Guard
    // -------------------------------------------------------------------------

    [Fact]
    public void DetectConfiguredDatabaseProvider_Identifies_PostgreSql_SqlServer_And_MySql()
    {
        // 1. From EF Core DbContextOptions extensions
        ServiceCollection npgsqlServices = new();
        DbContextOptionsBuilder<OracleTestDbContext> npgsqlBuilder = new();
        ((IDbContextOptionsBuilderInfrastructure)npgsqlBuilder).AddOrUpdateExtension(new FakeNpgsqlOptionsExtension());
        npgsqlServices.AddSingleton<DbContextOptions<OracleTestDbContext>>(npgsqlBuilder.Options);

        MuonroiSecurityWebAppFactory<CleanDiStartup>
            .DetectConfiguredDatabaseProvider(npgsqlServices, configuration: null)
            .Should().Be("PostgreSql");

        ServiceCollection sqlServerServices = new();
        DbContextOptionsBuilder<OracleTestDbContext> sqlServerBuilder = new();
        ((IDbContextOptionsBuilderInfrastructure)sqlServerBuilder).AddOrUpdateExtension(new FakeSqlServerOptionsExtension());
        sqlServerServices.AddSingleton<DbContextOptions<OracleTestDbContext>>(sqlServerBuilder.Options);

        MuonroiSecurityWebAppFactory<CleanDiStartup>
            .DetectConfiguredDatabaseProvider(sqlServerServices, configuration: null)
            .Should().Be("SqlServer");

        ServiceCollection mySqlServices = new();
        DbContextOptionsBuilder<OracleTestDbContext> mySqlBuilder = new();
        ((IDbContextOptionsBuilderInfrastructure)mySqlBuilder).AddOrUpdateExtension(new FakePomeloMySqlOptionsExtension());
        mySqlServices.AddSingleton<DbContextOptions<OracleTestDbContext>>(mySqlBuilder.Options);

        MuonroiSecurityWebAppFactory<CleanDiStartup>
            .DetectConfiguredDatabaseProvider(mySqlServices, configuration: null)
            .Should().Be("MySql");

        // 2. From IConfiguration connection strings
        IConfiguration pgConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Port=5432;Database=orders;Username=postgres"
            })
            .Build();
        MuonroiSecurityWebAppFactory<CleanDiStartup>
            .DetectConfiguredDatabaseProvider(new ServiceCollection(), pgConfig)
            .Should().Be("PostgreSql");

        IConfiguration sqlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=localhost,1433;Initial Catalog=orders;TrustServerCertificate=True"
            })
            .Build();
        MuonroiSecurityWebAppFactory<CleanDiStartup>
            .DetectConfiguredDatabaseProvider(new ServiceCollection(), sqlConfig)
            .Should().Be("SqlServer");

        IConfiguration mySqlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=localhost;Port=3306;Database=orders;Uid=root;Pwd=secret;"
            })
            .Build();
        MuonroiSecurityWebAppFactory<CleanDiStartup>
            .DetectConfiguredDatabaseProvider(new ServiceCollection(), mySqlConfig)
            .Should().Be("MySql");
    }

    [Fact]
    public void EnforceLocalDatabaseGuard_Allows_Windows_And_Unix_Local_Sqlite_File_Paths()
    {
        IConfiguration localSqliteConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:WinSqlite"] = @"Data Source=C:\Users\dev\AppData\Local\Temp\test-app.db",
                ["ConnectionStrings:UnixSqlite"] = "Data Source=/tmp/test-app.sqlite",
                ["ConnectionStrings:RelativeSqlite"] = "Data Source=muonroi-rule-engine.db"
            })
            .Build();

        Action act = () => MuonroiSecurityWebAppFactory<CleanDiStartup>.EnforceLocalDatabaseGuard(localSqliteConfig);
        act.Should().NotThrow();
    }

    [Fact]
    public async Task AutoDetectContainer_With_RequireRealDatabaseContainer_True_FailsFast_Without_Silent_Sqlite_Fallback()
    {
        // Case A: Container provider exists (custom failing provider simulating Docker unavailable) -> must throw InvalidOperationException.
        MuonroiSecurityTestOptions failingDockerOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.AutoDetectContainer,
            RequireRealDatabaseContainer = true,
            DatabaseContainerProvider = new AlwaysFailingContainerProvider()
        };

        await using MuonroiSecurityWebAppFactory<MySqlConfiguredStartup> failingFactory = new(failingDockerOptions);
        Action bootFailing = () => _ = failingFactory.Services;

        bootFailing.Should().Throw<InvalidOperationException>()
            .WithMessage("*RequireRealDatabaseContainer*MySql*");

        // Case B: No container provider supports an unknown/unsupported provider key (e.g., when custom provider rejects MySql)
        // OR when no supported relational provider is detected at all -> must throw InvalidOperationException.
        MuonroiSecurityTestOptions unsupportedProviderOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.AutoDetectContainer,
            RequireRealDatabaseContainer = true
        };

        await using MuonroiSecurityWebAppFactory<CleanDiStartup> missingFactory = new(unsupportedProviderOptions);
        Action bootMissing = () => _ = missingFactory.Services;

        bootMissing.Should().Throw<InvalidOperationException>()
            .WithMessage("*RequireRealDatabaseContainer*");
    }

    [Fact]
    public async Task AutoDetectContainer_With_RequireRealDatabaseContainer_False_FallsBack_To_Sqlite_And_Records_Reason()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.AutoDetectContainer,
            RequireRealDatabaseContainer = false,
            DatabaseContainerProvider = new AlwaysFailingContainerProvider()
        };

        await using MuonroiSecurityWebAppFactory<MySqlConfiguredStartup> factory = new(options);
        _ = factory.Services;

        factory.Properties.TryGetValue("Muonroi.SecurityTesting.DatabaseFallbackReason", out object? reason)
            .Should().BeTrue();
        reason.Should().BeOfType<string>();
        ((string)reason!).Should().Contain("MySql").And.Contain("SqliteInMemory");
    }

    [Fact]
    public async Task FailClosed_SandboxGuard_Rejects_NonLocal_ConnectionStrings_When_AllowNonLocalDatabase_Is_False()
    {
        // Unit verification of EnforceLocalDatabaseGuard across remote & local hosts
        string[] remoteConnections =
        [
            "Host=prod-db.corp.internal;Port=5432;Database=orders",
            "Server=10.20.30.40,1433;Initial Catalog=orders",
            "Server=tcp:prod-sql.database.windows.net,1433;Initial Catalog=orders",
            "postgres://admin:secret@rds.us-east-1.amazonaws.com:5432/orders"
        ];

        foreach (string remoteConn in remoteConnections)
        {
            IConfiguration remoteConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = remoteConn
                })
                .Build();

            Action guardCall = () => MuonroiSecurityWebAppFactory<CleanDiStartup>.EnforceLocalDatabaseGuard(remoteConfig);
            guardCall.Should().Throw<InvalidOperationException>(
                $"remote connection string '{remoteConn}' must be blocked by fail-closed sandbox guard");
        }

        string[] localConnections =
        [
            "Host=localhost;Port=5432;Database=orders",
            "Host=127.0.0.1;Port=5432;Database=orders",
            "Host=::1;Port=5432;Database=orders",
            "DataSource=:memory:",
            "Server=(localdb)\\mssqllocaldb;Database=orders",
            ""
        ];

        foreach (string localConn in localConnections)
        {
            IConfiguration localConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = localConn
                })
                .Build();

            Action guardCall = () => MuonroiSecurityWebAppFactory<CleanDiStartup>.EnforceLocalDatabaseGuard(localConfig);
            guardCall.Should().NotThrow($"local connection string '{localConn}' must be permitted");
        }

        // End-to-end host boot rejection with AllowNonLocalDatabase = false
        MuonroiSecurityTestOptions blockedOptions = new()
        {
            EnableDeepRuntimeSimulation = true,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AllowNonLocalDatabase = false
        };

        await using RemoteDbTestWebAppFactory blockedFactory = new(blockedOptions, "Host=prod-db.company.com;Port=5432;Database=billing");
        Action bootBlocked = () => _ = blockedFactory.Services;

        bootBlocked.Should().Throw<InvalidOperationException>()
            .WithMessage("*prod-db.company.com*AllowNonLocalDatabase*");

        // End-to-end host boot permitted when AllowNonLocalDatabase = true
        MuonroiSecurityTestOptions optInOptions = new()
        {
            EnableDeepRuntimeSimulation = true,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AllowNonLocalDatabase = true
        };

        await using RemoteDbTestWebAppFactory allowedFactory = new(optInOptions, "Host=prod-db.company.com;Port=5432;Database=billing");
        Action bootAllowed = () => _ = allowedFactory.Services;

        bootAllowed.Should().NotThrow();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static SecurityScenarioContext BuildScenarioContext<TEntryPoint>(
        MuonroiSecurityWebAppFactory<TEntryPoint> factory)
        where TEntryPoint : class
    {
        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, factory.SecurityOptions);
        HttpClient client = factory.CreateSecurityClient();

        return new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            Profile = factory.SecurityOptions.Profile
        };
    }

    private static void SeedOracleItem(IServiceProvider rootServices, int id, string name, int viewCount)
    {
        using IServiceScope scope = rootServices.CreateScope();
        OracleTestDbContext db = scope.ServiceProvider.GetRequiredService<OracleTestDbContext>();
        db.Items.Add(new OracleItemEntity { Id = id, Name = name, ViewCount = viewCount });
        db.SaveChanges();
    }

    private static void ConfigureExplicitControllers(IServiceCollection services, params Type[] controllerTypes)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(LifecycleAndDifferentialOracleTests).Assembly));

            foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(existing);
            }

            apm.FeatureProviders.Add(new ScopedControllerFeatureProvider(controllerTypes));
        });
    }

    private sealed class ScopedControllerFeatureProvider(params Type[] controllerTypes) : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. controllerTypes];

        protected override bool IsController(TypeInfo typeInfo)
            => _allowed.Contains(typeInfo.AsType());
    }

    // -------------------------------------------------------------------------
    // DI Integrity Test Fixtures (MSEC301)
    // -------------------------------------------------------------------------

    public interface IScopedTenantState
    {
        string TenantId { get; }
    }

    public sealed class ScopedTenantState : IScopedTenantState
    {
        public string TenantId => "tenant-a";
    }

    public sealed class CaptiveSingletonService(IScopedTenantState scopedState)
    {
        public string ReadTenant() => scopedState.TenantId;
    }

    public interface IMissingInventoryClient
    {
        string Fetch();
    }

    public interface IBrokenInventoryService
    {
        string GetStatus();
    }

    public sealed class BrokenInventoryService(IMissingInventoryClient missingClient) : IBrokenInventoryService
    {
        public string GetStatus() => missingClient.Fetch();
    }

    public interface ICleanSingletonClock
    {
        DateTimeOffset Now { get; }
    }

    public sealed class CleanSingletonClock : ICleanSingletonClock
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;
    }

    public sealed class CleanScopedOrderService(ICleanSingletonClock clock)
    {
        public DateTimeOffset Timestamp() => clock.Now;
    }

    [ApiController]
    [Route("api/di-health")]
    public sealed class DiHealthController : ControllerBase
    {
        [HttpGet]
        [MPublicEndpoint("Test DI health endpoint")]
        public IActionResult Get() => Ok(new { status = "healthy" });
    }

    public sealed class CaptiveDependencyStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddScoped<IScopedTenantState, ScopedTenantState>();
            services.AddSingleton<CaptiveSingletonService>();
            ConfigureExplicitControllers(services, typeof(DiHealthController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class MissingDependencyStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            // Intentionally omit IMissingInventoryClient registration
            services.AddScoped<IBrokenInventoryService, BrokenInventoryService>();
            ConfigureExplicitControllers(services, typeof(DiHealthController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class CleanDiStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<ICleanSingletonClock, CleanSingletonClock>();
            services.AddScoped<CleanScopedOrderService>();
            ConfigureExplicitControllers(services, typeof(DiHealthController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // -------------------------------------------------------------------------
    // Middleware Lifecycle Test Fixtures (MSEC302)
    // -------------------------------------------------------------------------

    [ApiController]
    [Route("api/lifecycle")]
    public sealed class SwallowedErrorController : ControllerBase
    {
        [HttpGet("swallow-error")]
        [MPublicEndpoint("Endpoint that throws downstream exception swallowed by middleware")]
        public IActionResult SwallowError()
        {
            throw new InvalidOperationException("Simulated downstream failure");
        }
    }

    public sealed class SwallowedExceptionMiddlewareStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(SwallowedErrorController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.Use(async (context, next) =>
            {
                try
                {
                    await next().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"ok\":true,\"swallowed\":true}").ConfigureAwait(false);
                }
            });

            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class VulnerableSharedTenantState
    {
        private string? _sharedTenant;
        private int _pairCounter;
        private TaskCompletionSource<bool> _pairGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> CaptureAndReadAsync(string incomingTenant)
        {
            _sharedTenant = incomingTenant;
            TaskCompletionSource<bool> gate = Volatile.Read(ref _pairGate);

            if (Interlocked.Increment(ref _pairCounter) % 2 == 0)
            {
                gate.TrySetResult(true);
                Interlocked.Exchange(
                    ref _pairGate,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            else
            {
                await Task.WhenAny(gate.Task, Task.Delay(TimeSpan.FromMilliseconds(250))).ConfigureAwait(false);
            }

            return _sharedTenant ?? string.Empty;
        }
    }

    [ApiController]
    [Route("api/lifecycle")]
    public sealed class BleedTenantContextController(VulnerableSharedTenantState sharedState) : ControllerBase
    {
        [HttpGet("tenant-context")]
        [MPublicEndpoint("Endpoint demonstrating shared static/singleton tenant context bleed")]
        public async Task<IActionResult> GetTenantContextAsync()
        {
            string headerTenant = Request.Headers["X-Tenant-Id"].ToString();
            string observedTenant = await sharedState.CaptureAndReadAsync(headerTenant).ConfigureAwait(false);
            return Ok(new { tenant = observedTenant });
        }
    }

    public sealed class CrossTenantBleedMiddlewareStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<VulnerableSharedTenantState>();
            ConfigureExplicitControllers(services, typeof(BleedTenantContextController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    [ApiController]
    [Route("api/lifecycle")]
    public sealed class CleanTenantContextController : ControllerBase
    {
        [HttpGet("tenant-context")]
        [MPublicEndpoint("Clean isolated per-request tenant context endpoint")]
        public async Task<IActionResult> GetTenantContextAsync()
        {
            string? isolatedTenant = HttpContext.Items["IsolatedTenant"] as string;
            await Task.Yield();
            return Ok(new { tenant = isolatedTenant });
        }
    }

    public sealed class CleanMiddlewareStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(CleanTenantContextController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.Use(async (context, next) =>
            {
                context.Items["IsolatedTenant"] = context.Request.Headers["X-Tenant-Id"].ToString();
                try
                {
                    await next().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    context.Response.ContentType = "application/problem+json";
                    await context.Response.WriteAsync("{\"title\":\"Internal Server Error\",\"status\":500}").ConfigureAwait(false);
                }
            });

            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // -------------------------------------------------------------------------
    // Inside-Out Differential Oracle Test Fixtures (MSEC304)
    // -------------------------------------------------------------------------

    public sealed class OracleItemEntity
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int ViewCount { get; set; }
    }

    public sealed class OracleAuditLogEntity
    {
        public int Id { get; set; }

        public string Action { get; set; } = string.Empty;
    }

    public sealed class OracleSystemLogEntity
    {
        public int Id { get; set; }

        public string Message { get; set; } = string.Empty;
    }

    public sealed class OracleTestDbContext(DbContextOptions<OracleTestDbContext> options) : DbContext(options)
    {
        public DbSet<OracleItemEntity> Items => Set<OracleItemEntity>();

        public DbSet<OracleAuditLogEntity> AuditLogs => Set<OracleAuditLogEntity>();

        public DbSet<OracleSystemLogEntity> SystemLogs => Set<OracleSystemLogEntity>();
    }

    [ApiController]
    [Route("api/oracle")]
    public sealed class MutatingGetController(OracleTestDbContext db) : ControllerBase
    {
        [HttpGet("mutating-insert")]
        [MPublicEndpoint("Unsafe GET endpoint that inserts a business row")]
        public async Task<IActionResult> MutatingInsertAsync()
        {
            db.Items.Add(new OracleItemEntity { Name = "read-triggered-write", ViewCount = 1 });
            await db.SaveChangesAsync().ConfigureAwait(false);
            return Ok(new { ok = true });
        }

        [HttpGet("audit-only")]
        [MPublicEndpoint("Safe GET endpoint that only appends passive log/audit journal rows")]
        public async Task<IActionResult> AuditOnlyAsync()
        {
            db.SystemLogs.Add(new OracleSystemLogEntity { Message = "GET /api/oracle/audit-only 200" });
            db.AuditLogs.Add(new OracleAuditLogEntity { Action = "read-journaled" });
            await db.SaveChangesAsync().ConfigureAwait(false);
            return Ok(new { ok = true });
        }

        [HttpGet("mutating-update")]
        [MPublicEndpoint("Unsafe GET endpoint that mutates an existing entity row")]
        public async Task<IActionResult> MutatingUpdateAsync()
        {
            OracleItemEntity? item = await db.Items.FirstOrDefaultAsync().ConfigureAwait(false);
            if (item is not null)
            {
                item.ViewCount++;
                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            return Ok(new { views = item?.ViewCount ?? 0 });
        }
    }

    public sealed class MutatingGetStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddDbContext<OracleTestDbContext>(static o => o.UseSqlite("DataSource=:memory:"));
            ConfigureExplicitControllers(services, typeof(MutatingGetController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    [ApiController]
    [Route("api/oracle")]
    public sealed class StackTraceLeakController : ControllerBase
    {
        [HttpGet("items/{id}")]
        [MPublicEndpoint("Endpoint that leaks raw stack trace on 500 error")]
        public IActionResult GetItem(string id)
        {
            try
            {
                throw new InvalidOperationException($"Item '{id}' exploded inside repository");
            }
            catch (InvalidOperationException ex)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, ex.ToString());
            }
        }
    }

    public sealed class StackTraceLeakStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(StackTraceLeakController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    [ApiController]
    [Route("api/oracle")]
    public sealed class PlainTextErrorController : ControllerBase
    {
        [HttpGet("plain/{id}")]
        [MPublicEndpoint("Endpoint returning plain-text 404")]
        public IActionResult GetPlain(string id)
        {
            return Content($"Not found: {id}", "text/plain");
        }

        [HttpGet("plain-404/{id}")]
        [MPublicEndpoint("Endpoint returning HTTP 404 text/plain")]
        public IActionResult GetPlainNotFound(string id)
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status404NotFound,
                ContentType = "text/plain",
                Content = $"Resource {id} was not found"
            };
        }
    }

    public sealed class PlainTextErrorStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(PlainTextErrorController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed record CreateCleanItemRequest(string Name);

    [ApiController]
    [Route("api/oracle")]
    public sealed class CleanRestOracleController(OracleTestDbContext db) : ControllerBase
    {
        [HttpGet("items")]
        [MPublicEndpoint("Clean read-only GET list endpoint")]
        public async Task<IActionResult> ListAsync()
        {
            List<OracleItemEntity> items = await db.Items.AsNoTracking().ToListAsync().ConfigureAwait(false);
            return Ok(items);
        }

        [HttpGet("items/{id}")]
        [MPublicEndpoint("Clean GET by ID returning ProblemDetails 404")]
        public async Task<IActionResult> GetByIdAsync(string id)
        {
            if (!int.TryParse(id, out int numericId))
            {
                return NotFound(new ProblemDetails
                {
                    Title = "Not Found",
                    Status = StatusCodes.Status404NotFound,
                    Detail = "Requested item does not exist."
                });
            }

            OracleItemEntity? item = await db.Items.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == numericId)
                .ConfigureAwait(false);

            return item is null
                ? NotFound(new ProblemDetails { Title = "Not Found", Status = StatusCodes.Status404NotFound })
                : Ok(item);
        }

        [HttpPost("items")]
        [MPublicEndpoint("Clean POST returning JSON validation ProblemDetails on malformed JSON")]
        public IActionResult Create([FromBody] CreateCleanItemRequest request)
        {
            return Ok(new { created = request.Name });
        }
    }

    public sealed class CleanRestOracleStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddDbContext<OracleTestDbContext>(static o => o.UseSqlite("DataSource=:memory:"));
            ConfigureExplicitControllers(services, typeof(CleanRestOracleController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // -------------------------------------------------------------------------
    // DB Provider Auto-Detect & Fail-Closed Sandbox Guard Fixtures
    // -------------------------------------------------------------------------

    private sealed class FakeNpgsqlOptionsExtension : IDbContextOptionsExtension
    {
        public DbContextOptionsExtensionInfo Info => new StubExtensionInfo(this);

        public void ApplyServices(IServiceCollection services)
        {
        }

        public void Validate(IDbContextOptions options)
        {
        }
    }

    private sealed class FakeSqlServerOptionsExtension : IDbContextOptionsExtension
    {
        public DbContextOptionsExtensionInfo Info => new StubExtensionInfo(this);

        public void ApplyServices(IServiceCollection services)
        {
        }

        public void Validate(IDbContextOptions options)
        {
        }
    }

    private sealed class FakePomeloMySqlOptionsExtension : IDbContextOptionsExtension
    {
        public DbContextOptionsExtensionInfo Info => new StubExtensionInfo(this);

        public void ApplyServices(IServiceCollection services)
        {
        }

        public void Validate(IDbContextOptions options)
        {
        }
    }

    private sealed class StubExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => true;

        public override string LogFragment => Extension.GetType().Name;

        public override int GetServiceProviderHashCode() => Extension.GetType().GetHashCode();

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
            => ReferenceEquals(Extension.GetType(), other.Extension.GetType());

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
        }
    }

    private sealed class AlwaysFailingContainerProvider : ISecurityDatabaseContainerProvider
    {
        public bool CanHandle(string providerName) => true;

        public ISecurityDatabaseContainerHandle Start(string providerName, string imageName)
            => throw new InvalidOperationException($"Simulated Docker daemon failure for '{providerName}' ({imageName}).");
    }

    public sealed class MySqlConfiguredStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            DbContextOptionsBuilder<OracleTestDbContext> builder = new();
            ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(new FakePomeloMySqlOptionsExtension());
            services.AddSingleton<DbContextOptions<OracleTestDbContext>>(builder.Options);
            services.AddScoped<OracleTestDbContext>();
            ConfigureExplicitControllers(services, typeof(DiHealthController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class RemoteDbTestWebAppFactory(
        MuonroiSecurityTestOptions options,
        string remoteConnectionString) : MuonroiSecurityWebAppFactory<CleanDiStartup>(options)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = remoteConnectionString
                });
            });

            base.ConfigureWebHost(builder);
        }
    }
}
