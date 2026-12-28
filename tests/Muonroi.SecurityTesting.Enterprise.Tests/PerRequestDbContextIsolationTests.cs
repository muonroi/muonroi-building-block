using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Regression tests for per-request <see cref="DbContext"/> isolation, default <see cref="HttpContext"/> fallback,
/// install-populated table preservation (bypassing EF global query filters), and first-failure-per-table seeder stops
/// (Holdout App 2 P0 reach fix).
/// </summary>
public sealed class PerRequestDbContextIsolationTests
{
    private static string CreateTempSqlitePath(string prefix)
        => Path.Combine(Path.GetTempPath(), $"msec_prdb_{prefix}_{Guid.NewGuid():N}.db");

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort temp SQLite cleanup on Windows.
        }
    }

    private static (StatefulCrudAttackRunner Runner, DbCommandTaintInterceptor DbInterceptor)
        CreateRunner(EnterpriseSecurityAuditOptions options)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx, null, null);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(options));

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            Microsoft.Extensions.Options.Options.Create(options));

        return (runner, dbInterceptor);
    }

    [Fact]
    public async Task PerRequestUnconfiguredDbContext_IsIsolatedAndRecorded_WhileNormalDbContextStillSeeds_AndInstallPopulatedTableIsNotReInserted()
    {
        string dbPath = CreateTempSqlitePath("per_request_iso");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            // Pre-create SQLite schema and populate InstallJob (simulating an app installer) with a row that is
            // hidden from EF Global Query Filters outside an active tenant request.
            DbContextOptions<AlwaysConfiguredSqlDbContext> initOpts = new DbContextOptionsBuilder<AlwaysConfiguredSqlDbContext>()
                .UseSqlite(connStr)
                .Options;
            await using (AlwaysConfiguredSqlDbContext initDb = new(initOpts, new NullScopedTenantState()))
            {
                await initDb.Database.EnsureCreatedAsync();
                await initDb.Database.ExecuteSqlRawAsync(
                    "INSERT INTO InstallJobs (JobId, TenantKey, Name, Frequency) VALUES (1, 'site-default', 'SystemCleanup', '0 0 * * *')");
            }

            SimpleAuthAdapter adapter = new();
            EnterpriseSecurityAuditOptions options = new()
            {
                AuthAdapter = adapter,
                AuditProfile = SecurityAuditProfile.SingleTenant,
                TenantAId = "default",
                TenantBId = "default",
                UserAId = "1",
                UserBId = "2",
                ExportComplianceEvidencePack = false,
                EnableRuntimeRoleMatrix = false
            };

            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) = CreateRunner(options);

            ServiceCollection services = new();
            services.AddScoped<IScopedTenantDbState, NullScopedTenantState>();
            services.AddDbContext<PerRequestOnlyDbContext>();
            services.AddDbContext<AlwaysConfiguredSqlDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));

            RegisteredDbContextRegistry registry = new();
            registry.Register(typeof(PerRequestOnlyDbContext));
            registry.Register(typeof(AlwaysConfiguredSqlDbContext));
            services.AddSingleton(registry);
            services.AddSingleton<ISecurityDataSeeder, AutoEntityDatabaseSeeder>();

            await using ServiceProvider sp = services.BuildServiceProvider();

            // 1. Ownership resolver must isolate PerRequestOnlyDbContext, record DbContextUnavailable, and still index AlwaysConfiguredSqlDbContext.
            SecurityEntityOwnershipResolver ownershipResolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);
            ownershipResolver.HasModelMetadata.Should().BeTrue();
            ownershipResolver.UnavailableDbContexts.Should().Contain(
                entry => entry.StartsWith("DbContextUnavailable: PerRequestOnlyDbContext:", StringComparison.Ordinal));

            // 2. AutoEntityDatabaseSeeder must NOT abort on PerRequestOnlyDbContext, must seed empty SeededOrders,
            //    and must NOT re-insert into InstallJobs (which has 1 row hidden by global query filter).
            AutoEntityDatabaseSeeder seeder = new();
            await using (AsyncServiceScope seedScope = sp.CreateAsyncScope())
            {
                IReadOnlyDictionary<string, string> seeded = await seeder.SeedAsync(seedScope.ServiceProvider, "default", "1");
                seeded.Should().ContainKey("SeededOrder");
            }

            seeder.LastUnavailableDbContexts.Should().Contain(
                entry => entry.StartsWith("DbContextUnavailable: PerRequestOnlyDbContext:", StringComparison.Ordinal));
            seeder.LastConstraintFailureCountsByTable.Should().BeEmpty(
                "InstallJobs already has an install row and must never be re-inserted into");

            await using (AlwaysConfiguredSqlDbContext verifyDb = new(initOpts, new NullScopedTenantState()))
            {
                int seededOrdersCount = await verifyDb.SeededOrders.IgnoreQueryFilters().CountAsync();
                int installJobsCount = await verifyDb.InstallJobs.IgnoreQueryFilters().CountAsync();
                seededOrdersCount.Should().Be(1, "the normal DbContext empty table must still be seeded");
                installJobsCount.Should().Be(1, "the install-populated table must not receive duplicate inserts");
            }

            // 3. Full StatefulCrudAttackRunner audit must complete cleanly and record DbContextUnavailable in both
            //    OracleVerifications and EnvironmentHealthGaps.
            MinimalHostContext host = new(sp, () => new HttpClient(new StubHandler((req, _) =>
            {
                if (!req.Headers.Contains("X-Test-User"))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                string json = JsonSerializer.Serialize(new[] { new { id = 1, title = "seed" } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }))
            {
                BaseAddress = new Uri("https://localhost")
            });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "PerRequestDbIsolationTestApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/orders",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/orders",
                            ControllerTypeName = "OrdersController",
                            ActionMethodName = "List"
                        },
                        EndpointAuth = new MEndpointAuthMetadata
                        {
                            HasAuthorizeAttribute = true,
                            RequiresTenantIsolation = false,
                            IsOwnerScoped = false
                        }
                    }
                ]
            };

            StatefulCrudAttackRunSummary runResult = await runner.RunAsync(host, graph, CancellationToken.None);

            runResult.OracleVerifications.Should().Contain(v =>
                string.Equals(v.Reason, "DbContextUnavailable", StringComparison.Ordinal)
                && v.Details != null
                && v.Details.StartsWith("DbContextUnavailable: PerRequestOnlyDbContext:", StringComparison.Ordinal));

            host.Properties.Should().ContainKey("Muonroi.SecurityTesting.EnvironmentHealthGaps");
            IEnumerable<string> healthGaps = (IEnumerable<string>)host.Properties["Muonroi.SecurityTesting.EnvironmentHealthGaps"]!;
            healthGaps.Should().Contain(
                entry => entry.StartsWith("DbContextUnavailable: PerRequestOnlyDbContext:", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task HttpContextConfiguredDbContext_SucceedsOutsideActiveRequest_ViaSyntheticDefaultHttpContext()
    {
        string dbPath = CreateTempSqlitePath("http_ctx_db");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            ServiceCollection services = new();
            HttpContextAccessor httpContextAccessor = new();
            services.AddSingleton<IHttpContextAccessor>(httpContextAccessor);
            services.AddSingleton(new HttpContextDbConnectionMap(connStr));
            services.AddDbContext<HttpContextBoundDbContext>();

            RegisteredDbContextRegistry registry = new();
            registry.Register(typeof(HttpContextBoundDbContext));
            services.AddSingleton(registry);

            await using ServiceProvider sp = services.BuildServiceProvider();

            // Create schema while simulating a request host.
            httpContextAccessor.HttpContext = new DefaultHttpContext();
            httpContextAccessor.HttpContext.Request.Host = new HostString("localhost");
            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                HttpContextBoundDbContext initDb = initScope.ServiceProvider.GetRequiredService<HttpContextBoundDbContext>();
                await initDb.Database.EnsureCreatedAsync();
            }

            // Clear HttpContext to simulate running outside any active ASP.NET Core request pipeline.
            httpContextAccessor.HttpContext = null;

            List<string> unavailable = [];
            await using (AsyncServiceScope resolveScope = sp.CreateAsyncScope())
            {
                IReadOnlyList<DbContext> resolved = EndpointPayloadSynthesizer.ResolveScopedDbContexts(
                    resolveScope.ServiceProvider,
                    unavailable.Add);
                resolved.Should().Contain(db => db is HttpContextBoundDbContext);
            }

            unavailable.Should().BeEmpty();
            httpContextAccessor.HttpContext.Should().BeNull("synthetic default HttpContext must be restored on dispose");

            AutoEntityDatabaseSeeder seeder = new();
            await using (AsyncServiceScope seedScope = sp.CreateAsyncScope())
            {
                IReadOnlyDictionary<string, string> seeded = await seeder.SeedAsync(seedScope.ServiceProvider, "default", "1");
                seeded.Should().ContainKey("SiteSetting");
            }

            seeder.LastUnavailableDbContexts.Should().BeEmpty();
            httpContextAccessor.HttpContext.Should().BeNull();
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task DuplicateModularDbContexts_ConstraintFailure_StopsAfterFirstFailurePerTable()
    {
        string dbPath = CreateTempSqlitePath("constraint_stop");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            DbContextOptions<ModularAliasDbContextA> optsA = new DbContextOptionsBuilder<ModularAliasDbContextA>()
                .UseSqlite(connStr)
                .Options;
            await using (ModularAliasDbContextA initDb = new(optsA))
            {
                await initDb.Database.EnsureCreatedAsync();
                // Add an impossible CHECK constraint so any auto-seed INSERT fails on this table.
                await initDb.Database.ExecuteSqlRawAsync("DROP TABLE StrictAliases");
                await initDb.Database.ExecuteSqlRawAsync(
                    "CREATE TABLE StrictAliases (AliasId INTEGER PRIMARY KEY AUTOINCREMENT, Code TEXT NOT NULL CHECK (length(Code) = 99))");
            }

            ServiceCollection services = new();
            services.AddDbContext<ModularAliasDbContextA>(o => o.UseSqlite(connStr));
            services.AddDbContext<ModularAliasDbContextB>(o => o.UseSqlite(connStr));

            RegisteredDbContextRegistry registry = new();
            registry.Register(typeof(ModularAliasDbContextA));
            registry.Register(typeof(ModularAliasDbContextB));
            services.AddSingleton(registry);

            await using ServiceProvider sp = services.BuildServiceProvider();

            AutoEntityDatabaseSeeder seeder = new();
            await using (AsyncServiceScope scope = sp.CreateAsyncScope())
            {
                _ = await seeder.SeedAsync(scope.ServiceProvider, "default", "1");
            }

            seeder.LastConstraintFailureCountsByTable.Should().ContainKey("StrictAliases");
            seeder.LastConstraintFailureCountsByTable["StrictAliases"].Should().Be(
                1,
                "seeder must stop after the first constraint failure per table even when multiple DbContexts map the same table");
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task AutoSeeder_UsesPrimaryKeyOrderAndPrefersUserAId_OverCoveringIndexOrder()
    {
        string dbPath = CreateTempSqlitePath("user_pk_order");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            DbContextOptions<CoveringIndexUsersDbContext> opts = new DbContextOptionsBuilder<CoveringIndexUsersDbContext>()
                .UseSqlite(connStr)
                .Options;
            await using (CoveringIndexUsersDbContext initDb = new(opts))
            {
                await initDb.Database.EnsureCreatedAsync();
                // Mirror Kavita's AspNetUsers with UserNameIndex where 'EVAL-LOWPRIV' (Id=3) sorts BEFORE 'EVAL-OWNER' (Id=1).
                initDb.Users.AddRange(
                    new IndexedUser { Id = 1, UserName = "eval-owner", NormalizedUserName = "EVAL-OWNER" },
                    new IndexedUser { Id = 2, UserName = "eval-other", NormalizedUserName = "EVAL-OTHER" },
                    new IndexedUser { Id = 3, UserName = "eval-lowpriv", NormalizedUserName = "EVAL-LOWPRIV" });
                await initDb.SaveChangesAsync();
            }

            ServiceCollection services = new();
            services.AddDbContext<CoveringIndexUsersDbContext>(o => o.UseSqlite(connStr));
            RegisteredDbContextRegistry registry = new();
            registry.Register(typeof(CoveringIndexUsersDbContext));
            services.AddSingleton(registry);

            await using ServiceProvider sp = services.BuildServiceProvider();
            AutoEntityDatabaseSeeder seeder = new();
            await using (AsyncServiceScope scope = sp.CreateAsyncScope())
            {
                IReadOnlyDictionary<string, string> seeded = await seeder.SeedAsync(scope.ServiceProvider, "default", "1");
                seeded.Should().ContainKey("IndexedExternalSource");
            }

            await using (CoveringIndexUsersDbContext verifyDb = new(opts))
            {
                List<IndexedExternalSource> sources = await verifyDb.ExternalSources.ToListAsync();
                sources.Should().HaveCount(1);
                sources[0].AppUserId.Should().Be(1, "child rows seeded by AutoEntityDatabaseSeeder must belong to UserAId=1, never a low-priv user from UserNameIndex");
                sources[0].ApiKey.Should().NotBeNullOrWhiteSpace();
            }
        }
        finally
        {
            TryDeleteFile(dbPath);
        }
    }

    private interface IScopedTenantDbState
    {
        string? ConnectionString { get; }
        string? TenantKey { get; }
    }

    private sealed class NullScopedTenantState : IScopedTenantDbState
    {
        public string? ConnectionString => null;
        public string? TenantKey => null;
    }

    private sealed class PerRequestOnlyDbContext(IScopedTenantDbState tenantState) : DbContext
    {
        public DbSet<TenantScopedPage> Pages => Set<TenantScopedPage>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured && !string.IsNullOrWhiteSpace(tenantState.ConnectionString))
            {
                optionsBuilder.UseSqlite(tenantState.ConnectionString);
            }
        }
    }

    private sealed class TenantScopedPage
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    private sealed class AlwaysConfiguredSqlDbContext(
        DbContextOptions<AlwaysConfiguredSqlDbContext> options,
        IScopedTenantDbState tenantState) : DbContext(options)
    {
        public DbSet<SeededOrder> SeededOrders => Set<SeededOrder>();
        public DbSet<InstallJob> InstallJobs => Set<InstallJob>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SeededOrder>(b =>
            {
                b.ToTable("SeededOrders");
                b.HasKey(x => x.Id);
            });

            modelBuilder.Entity<InstallJob>(b =>
            {
                b.ToTable("InstallJobs");
                b.HasKey(x => x.JobId);
                b.Property(x => x.Frequency).IsRequired();
                // Simulates a tenant/site global query filter that hides install rows outside an active request.
                b.HasQueryFilter(x => x.TenantKey == tenantState.TenantKey);
            });
        }
    }

    private sealed class SeededOrder
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    private sealed class InstallJob
    {
        public int JobId { get; set; }
        public string TenantKey { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Frequency { get; set; } = string.Empty;
    }

    private sealed record HttpContextDbConnectionMap(string DefaultHostConnectionString);

    private sealed class HttpContextBoundDbContext(
        IHttpContextAccessor accessor,
        HttpContextDbConnectionMap connectionMap) : DbContext
    {
        public DbSet<SiteSetting> SiteSettings => Set<SiteSetting>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured && !string.IsNullOrWhiteSpace(accessor.HttpContext?.Request.Host.Host))
            {
                optionsBuilder.UseSqlite(connectionMap.DefaultHostConnectionString);
            }
        }
    }

    private sealed class SiteSetting
    {
        public int Id { get; set; }
        public string SettingKey { get; set; } = string.Empty;
    }

    private sealed class StrictAlias
    {
        public int AliasId { get; set; }
        public string Code { get; set; } = string.Empty;
    }

    private sealed class ModularAliasDbContextA(DbContextOptions<ModularAliasDbContextA> options) : DbContext(options)
    {
        public DbSet<StrictAlias> StrictAliases => Set<StrictAlias>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<StrictAlias>(b =>
            {
                b.ToTable("StrictAliases");
                b.HasKey(x => x.AliasId);
                b.Property(x => x.Code).IsRequired();
            });
        }
    }

    private sealed class ModularAliasDbContextB(DbContextOptions<ModularAliasDbContextB> options) : DbContext(options)
    {
        public DbSet<StrictAlias> StrictAliases => Set<StrictAlias>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<StrictAlias>(b =>
            {
                b.ToTable("StrictAliases");
                b.HasKey(x => x.AliasId);
                b.Property(x => x.Code).IsRequired();
            });
        }
    }

    private sealed class IndexedUser
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string NormalizedUserName { get; set; } = string.Empty;
    }

    private sealed class IndexedExternalSource
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Host { get; set; }
        public string? ApiKey { get; set; }
        public int AppUserId { get; set; }
        public IndexedUser? AppUser { get; set; }
    }

    private sealed class CoveringIndexUsersDbContext(DbContextOptions<CoveringIndexUsersDbContext> options) : DbContext(options)
    {
        public DbSet<IndexedUser> Users => Set<IndexedUser>();
        public DbSet<IndexedExternalSource> ExternalSources => Set<IndexedExternalSource>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<IndexedUser>(b =>
            {
                b.ToTable("AspNetUsers");
                b.HasKey(x => x.Id);
                b.HasIndex(x => x.NormalizedUserName).HasDatabaseName("UserNameIndex").IsUnique();
            });

            modelBuilder.Entity<IndexedExternalSource>(b =>
            {
                b.ToTable("AppUserExternalSource");
                b.HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
        }
    }

    private sealed class SimpleAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = "1",
                    Headers = new Dictionary<string, string> { ["X-Test-User"] = "1" }
                });
            }

            if (request.Persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    SubjectUserId = "2",
                    Headers = new Dictionary<string, string> { ["X-Test-User"] = "2" }
                });
            }

            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(new SecurityAuthEnvelope { Persona = request.Persona, IsSupported = true });
            }

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Test adapter"));
        }
    }

    private sealed class MinimalHostContext(IServiceProvider services, Func<HttpClient> clientFactory)
        : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
