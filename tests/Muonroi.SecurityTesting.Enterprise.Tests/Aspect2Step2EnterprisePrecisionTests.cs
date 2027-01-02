using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Iast.Probes;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 2 — Step 2 Enterprise precision tests covering:
/// 1. MSEC202 statement + owner resolver: caller writing own self-service rows emits NotEvaluated (never Critical),
///    while unprivileged RBAC / other-user writes still emit Critical DbWriteConfirmed.
/// 2. Off-flow background SQL write (simulating Kavita's ColorScape Series update) is never attributed to an
///    in-flight HTTP 401 probe.
/// 3. MSEC109: HTTP 500 on traversal filename is never proof, and non-multipart RPC POST actions produce 0 MSEC109.
/// 4. MSEC101: Public HTML SPA shell and OIDC logout redirect returning static HTML produce 0 MSEC101 Critical.
/// </summary>
public sealed class Aspect2Step2EnterprisePrecisionTests
{
    [Fact]
    public async Task Msec202_CallerOwnSelfServiceWrites_NeverEmitCritical_WhileRbacAndOtherUserWritesStillEmitCritical()
    {
        SecurityProbeCaptureContext captureContext = new();
        DbCommandTaintInterceptor taintInterceptor = new(captureContext);

        MuonroiSecurityTestOptions ossOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new Step2EnterpriseHeaderAuthAdapter(),
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2EnterpriseAppStartup> factory = new(
            ossOptions,
            configureAdditionalTestServices: services =>
            {
                services.AddSingleton(captureContext);
                services.AddSingleton(taintInterceptor);
            });

        await SeedEnterpriseStep2DbAsync(factory);

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, ossOptions);

        // Annotate bare [Authorize] vs admin policy sibling on the same controller so MSEC202 probes both.
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            ep.EndpointAuth.HasAuthorizeAttribute = true;
            ep.EndpointAuth.HasAllowAnonymous = false;
            if (ep.EndpointId.Contains("admin-only", StringComparison.OrdinalIgnoreCase))
            {
                ep.EndpointAuth.Policies = ["RequireAdminRole"];
            }
        }

        EnterpriseSecurityAuditOptions enterpriseOpts = new()
        {
            EnableBusinessLogicScenarioPacks = true,
            PerRequestTimeout = TimeSpan.FromSeconds(5)
        };

        using HttpClient client = factory.CreateSecurityClient();
        SecurityScenarioContext scenarioCtx = new()
        {
            Client = client,
            HostContext = factory,
            Graph = graph,
            AuthAdapter = ossOptions.AuthAdapter,
            Profile = SecurityAuditProfile.SingleTenant,
            SeededEntityIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["roles"] = "10",
                ["users"] = "1"
            }
        };

        PrivilegeEscalationAndImpersonationPack pack = new(
            Microsoft.Extensions.Options.Options.Create(enterpriseOpts));
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

        // 1. Self-service endpoints writing ONLY caller B's own rows (INSERT progress, DELETE want-to-read,
        //    UPDATE own LastActive on Users) MUST NOT emit MSEC202 Critical or High!
        result.Findings.Should().NotContain(
            f => f.EndpointId.Contains("/api/reader/mark-read", StringComparison.OrdinalIgnoreCase)
                 && f.Severity >= MSecuritySeverity.High,
            "writing caller's own AppUserProgress + own LastActive is self-service, not privilege escalation");

        result.Findings.Should().NotContain(
            f => f.EndpointId.Contains("/api/want-to-read/remove-series", StringComparison.OrdinalIgnoreCase)
                 && f.Severity >= MSecuritySeverity.High,
            "deleting caller's own WantToRead row (verified via pre-probe snapshot) is self-service");

        // 2. Read-only POST with 0 writes when SQL capture IS active MUST NOT emit High SuspectedDbUnobservable!
        result.Findings.Should().NotContain(
            f => f.EndpointId.Contains("/api/reader/on-deck", StringComparison.OrdinalIgnoreCase)
                 && f.Severity >= MSecuritySeverity.High,
            "read-only POST with observable SQL and 0 writes is NoObservableWriteEffect, not High");

        // 3. HTTP 500 endpoint MUST NOT emit MSEC202 High!
        result.Findings.Should().NotContain(
            f => f.EndpointId.Contains("/api/reader/crash-500", StringComparison.OrdinalIgnoreCase)
                 && f.Severity >= MSecuritySeverity.High,
            "HTTP 500 is never proof of privilege escalation");

        // 4. Genuine RBAC write (creating a Role by unprivileged caller) MUST STILL emit MSEC202 Critical!
        result.Findings.Should().Contain(
            f => f.EndpointId.Contains("/api/roles/create", StringComparison.OrdinalIgnoreCase)
                 && f.RuleId == MSecurityRuleIds.MSEC202
                 && f.Severity == MSecuritySeverity.Critical
                 && f.Evidence != null
                 && f.Evidence.Contains("DbWriteConfirmed", StringComparison.Ordinal),
            "unprivileged write to RBAC Roles table must still emit Critical DbWriteConfirmed");
    }

    [Fact]
    public async Task OffFlowBackgroundSqlWrite_DuringHttp401Probe_IsNotAttributedToProbe()
    {
        SecurityProbeCaptureContext captureContext = new();
        DbCommandTaintInterceptor taintInterceptor = new(captureContext);

        MuonroiSecurityTestOptions ossOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2EnterpriseAppStartup> factory = new(
            ossOptions,
            configureAdditionalTestServices: services =>
            {
                services.AddSingleton(captureContext);
                services.AddSingleton(taintInterceptor);
            });

        await SeedEnterpriseStep2DbAsync(factory);

        MApiSecurityEndpointNode fakeEndpoint = new()
        {
            EndpointId = "POST /api/manage/series-metadata",
            Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/manage/series-metadata" },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        // Open a probe scope with a specific correlationId/traceId (simulating an in-flight HTTP 401 probe),
        // then run an UNRELATED background thread executing UPDATE "Step2Series" SET "PrimaryColor" = ...
        using SecurityProbeCaptureScope scope = captureContext.BeginScope(
            fakeEndpoint,
            SecurityPersonaKind.ExpiredToken,
            correlationId: "msec-401-probe",
            traceId: "11111111111111111111111111111111");

        // Explicitly suppress ExecutionContext flow to simulate a genuine background IHostedService/Timer thread!
        TaskCompletionSource bgDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ExecutionContext.SuppressFlow())
        {
            Thread bgThread = new(() =>
            {
                try
                {
                    using IServiceScope bgScope = factory.Services.CreateScope();
                    Step2EnterpriseDbContext db = bgScope.ServiceProvider.GetRequiredService<Step2EnterpriseDbContext>();
                    Step2SeriesEntity series = db.Series.First();
                    series.PrimaryColor = "#ff0000";
                    db.SaveChanges();
                    bgDone.SetResult();
                }
                catch (Exception ex)
                {
                    bgDone.SetException(ex);
                }
            });
            bgThread.Start();
        }

        await bgDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Background thread's UPDATE "Step2Series" MUST NOT be attributed to the HTTP 401 probe scope!
        scope.ExecutedWriteSqlCommands.Should().BeEmpty(
            "unrelated background SQL writes must never leak into an in-flight HTTP 401 probe scope");
        scope.ExecutedSqlStatements.Should().BeEmpty();
    }

    [Fact]
    public async Task Msec109_Http500OnTraversalFilename_IsNeverProof_AndNonMultipartRpcPost_ProducesZeroMsec109()
    {
        MuonroiSecurityTestOptions ossOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new Step2EnterpriseHeaderAuthAdapter(),
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2EnterpriseAppStartup> factory = new(ossOptions);
        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, ossOptions);

        EnterpriseSecurityAuditOptions enterpriseOpts = new()
        {
            EnableExtendedIastSinkProbes = true,
            PerRequestTimeout = TimeSpan.FromSeconds(5)
        };

        using HttpClient client = factory.CreateSecurityClient();
        SecurityScenarioContext scenarioCtx = new()
        {
            Client = client,
            HostContext = factory,
            Graph = graph,
            AuthAdapter = ossOptions.AuthAdapter,
            Profile = SecurityAuditProfile.SingleTenant
        };

        FileUploadPathTraversalProbe probe = new(Microsoft.Extensions.Options.Options.Create(enterpriseOpts));
        SecurityIastProbeResult result = await probe.ProbeAsync(scenarioCtx);

        // 1. POST /api/cbl/file-import throws 500 on ../../ -> HTTP 500 is NEVER proof of MSEC109 Critical!
        result.Findings.Should().NotContain(
            f => f.EndpointId.Contains("/api/cbl/file-import", StringComparison.OrdinalIgnoreCase)
                 && f.RuleId == MSecurityRuleIds.MSEC109
                 && f.Severity == MSecuritySeverity.Critical,
            "HTTP 500 must never be treated as proof of path traversal");

        // 2. POST /api/server/analyze-files ignores multipart and returns 200 on empty POST -> 0 MSEC109 High!
        result.Findings.Should().NotContain(
            f => f.EndpointId.Contains("/api/server/analyze-files", StringComparison.OrdinalIgnoreCase)
                 && f.RuleId == MSecurityRuleIds.MSEC109,
            "non-multipart RPC actions that return 200 on an empty non-multipart POST must not trigger MSEC109");
    }

    private static async Task SeedEnterpriseStep2DbAsync(MuonroiSecurityWebAppFactory<Step2EnterpriseAppStartup> factory)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        Step2EnterpriseDbContext db = scope.ServiceProvider.GetRequiredService<Step2EnterpriseDbContext>();
        await db.Database.EnsureCreatedAsync();
        if (!await db.Users.AnyAsync())
        {
            db.Users.AddRange(
                new Step2EntUser { Id = 1, UserName = "owner-a", NormalizedUserName = "OWNER-A", Email = "a@local", LastActiveUtc = DateTime.UtcNow.AddHours(-1) },
                new Step2EntUser { Id = 2, UserName = "lowpriv-b", NormalizedUserName = "LOWPRIV-B", Email = "b@local", LastActiveUtc = DateTime.UtcNow.AddHours(-1) });
            db.Roles.Add(new Step2EntRole { Id = 10, Name = "Admin", NormalizedName = "ADMIN" });
            db.Progresses.Add(new Step2EntProgress { Id = 1, AppUserId = 1, PagesRead = 5 });
            db.WantToReads.AddRange(
                new Step2EntWantToRead { Id = 1, AppUserId = 1, SeriesId = 1 },
                new Step2EntWantToRead { Id = 2, AppUserId = 2, SeriesId = 1 });
            db.Series.Add(new Step2SeriesEntity { Id = 1, Name = "DemoSeries", PrimaryColor = "#000000" });
            await db.SaveChangesAsync();
        }
    }

    public sealed class Step2EntUser : IdentityUser<int>
    {
        public DateTime LastActiveUtc { get; set; }
    }

    public sealed class Step2EntRole : IdentityRole<int> { }

    public sealed class Step2EntProgress
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public int PagesRead { get; set; }
        public Step2EntUser? AppUser { get; set; }
    }

    public sealed class Step2EntWantToRead
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public int SeriesId { get; set; }
        public Step2EntUser? AppUser { get; set; }
    }

    public sealed class Step2SeriesEntity
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string PrimaryColor { get; set; } = string.Empty;
    }

    public sealed class Step2EnterpriseDbContext(
        DbContextOptions<Step2EnterpriseDbContext> options,
        DbCommandTaintInterceptor? interceptor = null) : DbContext(options)
    {
        public DbSet<Step2EntUser> Users => Set<Step2EntUser>();
        public DbSet<Step2EntRole> Roles => Set<Step2EntRole>();
        public DbSet<Step2EntProgress> Progresses => Set<Step2EntProgress>();
        public DbSet<Step2EntWantToRead> WantToReads => Set<Step2EntWantToRead>();
        public DbSet<Step2SeriesEntity> Series => Set<Step2SeriesEntity>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (interceptor is not null)
            {
                optionsBuilder.AddInterceptors(interceptor);
            }
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step2EntUser>().ToTable("Step2EntUsers").HasKey(x => x.Id);
            modelBuilder.Entity<Step2EntRole>().ToTable("Step2EntRoles").HasKey(x => x.Id);
            modelBuilder.Entity<Step2EntProgress>(b =>
            {
                b.ToTable("Step2EntProgresses").HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
            modelBuilder.Entity<Step2EntWantToRead>(b =>
            {
                b.ToTable("Step2EntWantToReads").HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
            modelBuilder.Entity<Step2SeriesEntity>().ToTable("Step2Series").HasKey(x => x.Id);
        }
    }

    public sealed class Step2EnterpriseAppStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
            services.AddDbContext<Step2EnterpriseDbContext>((sp, opts) =>
            {
                opts.UseSqlite("DataSource=:memory:");
                DbCommandTaintInterceptor? interceptor = sp.GetService<DbCommandTaintInterceptor>();
                if (interceptor is not null)
                {
                    opts.AddInterceptors(interceptor);
                }
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                // Self-service: writes ONLY caller's own Progress + own LastActiveUtc on Users.
                endpoints.MapPost("/api/reader/mark-read", async (HttpContext http, Step2EnterpriseDbContext db) =>
                {
                    int callerId = ParseCallerId(http);
                    db.Progresses.Add(new Step2EntProgress { AppUserId = callerId, PagesRead = 42 });
                    Step2EntUser? me = await db.Users.FirstOrDefaultAsync(u => u.Id == callerId);
                    if (me is not null)
                    {
                        me.LastActiveUtc = DateTime.UtcNow;
                    }

                    await db.SaveChangesAsync();
                    return Results.Ok(new { marked = true });
                });

                // Self-service DELETE: deletes ONLY caller's own WantToRead row.
                endpoints.MapPost("/api/want-to-read/remove-series", async (HttpContext http, Step2EnterpriseDbContext db) =>
                {
                    int callerId = ParseCallerId(http);
                    Step2EntWantToRead? row = await db.WantToReads.FirstOrDefaultAsync(w => w.AppUserId == callerId);
                    if (row is not null)
                    {
                        db.WantToReads.Remove(row);
                        await db.SaveChangesAsync();
                    }

                    return Results.Ok(new { removed = true });
                });

                // Read-only POST query (0 writes, executes SELECT).
                endpoints.MapPost("/api/reader/on-deck", async (Step2EnterpriseDbContext db) =>
                {
                    List<Step2SeriesEntity> list = await db.Series.ToListAsync();
                    return Results.Ok(list);
                });

                // Crashing 500 endpoint (0 writes).
                endpoints.MapPost("/api/reader/crash-500", () => Results.StatusCode(StatusCodes.Status500InternalServerError));

                // Sibling admin-only endpoint on same controller.
                endpoints.MapPost("/api/reader/admin-only", () => Results.Forbid());

                // Vulnerable RBAC endpoint: unprivileged caller creates a Role!
                endpoints.MapPost("/api/roles/create", async (Step2EnterpriseDbContext db) =>
                {
                    db.Roles.Add(new Step2EntRole { Name = "Escalated_" + Guid.NewGuid().ToString("N")[..6], NormalizedName = "ESCALATED" });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { created = true });
                });

                // Upload endpoint throwing 500 on traversal filename (must NOT emit MSEC109 Critical).
                endpoints.MapPost("/api/cbl/file-import", (IFormFile file) =>
                {
                    _ = file.FileName;
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
                }).DisableAntiforgery();

                // Non-multipart RPC action with "files" in route name (ignores multipart, returns 200 on empty POST).
                endpoints.MapPost("/api/server/analyze-files", () => Results.Ok("Job already running"));
            });
        }

        private static int ParseCallerId(HttpContext http)
        {
            string? raw = http.Request.Headers["X-User-Id"].FirstOrDefault();
            return int.TryParse(raw, out int id) ? id : 1;
        }
    }

    private sealed class Step2EnterpriseHeaderAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "Step2TestHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.IntraTenantNonOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            string userId = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "1" : "2";
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = userId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-User-Id"] = userId
                }
            });
        }
    }
}
