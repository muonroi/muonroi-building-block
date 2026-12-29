using System.Diagnostics;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Wave 3.7 regression tests covering:
/// 1. GAP 135-1(b): Request-pipeline middleware inserting an audit row on every request + 20 read-only GETs
///    emits 0 <c>MSEC304</c> findings while a genuinely mutating GET still emits <c>MSEC304 High</c>.
/// 2. GAP 135-1(a): Strict single-capture W3C <see cref="Activity"/> trace attribution ensures one SQL execution
///    is never attributed to multiple captures and unowned/mismatched-trace SQL is dropped.
/// 3. GAP 135-6: <see cref="DependencyVersionDriftDetector"/> compares <c>deps.json</c> <c>assemblyVersion</c>
///    against loaded <c>AssemblyName.Version</c> like-for-like (0 false positives on <c>TCIS.*</c>, <c>Serilog</c>,
///    <c>Microsoft.IdentityModel.Protocols</c>) while still catching real assembly or package drifts.
/// </summary>
public sealed class Aspect3Wave37AttributionAndFidelityTests
{
    private sealed class Wave37AuditRow
    {
        public int Id { get; set; }
        public string Path { get; set; } = string.Empty;
        public DateTime CreatedUtc { get; set; }
    }

    private sealed class Wave37OrderRow
    {
        public int Id { get; set; }
        public string Status { get; set; } = "Open";
    }

    private sealed class Wave37DbContext(DbContextOptions<Wave37DbContext> options) : DbContext(options)
    {
        public DbSet<Wave37AuditRow> AuditRows => Set<Wave37AuditRow>();
        public DbSet<Wave37OrderRow> Orders => Set<Wave37OrderRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Wave37AuditRow>().ToTable("RequestAuditLog").HasKey(x => x.Id);
            modelBuilder.Entity<Wave37OrderRow>().ToTable("Orders").HasKey(x => x.Id);
        }
    }

    private sealed class TestServerHostContext(TestServer server) : ISecurityTestHostContext
    {
        public IServiceProvider Services => server.Services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => server.CreateClient();
    }

    [Fact]
    public async Task Gap135_1_MiddlewareAuditInsertPerRequestPlus20ReadOnlyGets_EmitsZeroMsec304_WhileMutatingGetStillDetected()
    {
        using SqliteConnection conn = new("Data Source=:memory:");
        await conn.OpenAsync();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<Wave37DbContext>(o => o.UseSqlite(conn));
        builder.Services.AddAuthorization();

        await using WebApplication app = builder.Build();
        using (IServiceScope initScope = app.Services.CreateScope())
        {
            Wave37DbContext db = initScope.ServiceProvider.GetRequiredService<Wave37DbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Orders.Add(new Wave37OrderRow { Id = 1, Status = "Open" });
            await db.SaveChangesAsync();
        }

        // Request-pipeline middleware: inserts 1 audit row on EVERY request regardless of endpoint (all return 200 OK).
        app.Use(async (ctx, next) =>
        {
            Wave37DbContext db = ctx.RequestServices.GetRequiredService<Wave37DbContext>();
            db.AuditRows.Add(new Wave37AuditRow
            {
                Path = ctx.Request.Path.Value ?? "/",
                CreatedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            await next();
        });

        // 20 read-only GET endpoints (including one that reads RequestAuditLog so write-only-sink rule alone would NOT hide it!)
        for (int i = 1; i <= 20; i++)
        {
            int idx = i;
            app.MapGet($"/api/v1/readonly/{idx}", [AllowAnonymous] async (Wave37DbContext db) =>
            {
                int count = idx == 1
                    ? await db.AuditRows.CountAsync()
                    : await db.Orders.CountAsync();
                return Results.Ok(new { endpoint = idx, count });
            });
        }

        // 1 genuinely buggy mutating GET endpoint updating a domain table (Orders)
        app.MapGet("/api/v1/orders/mutating-get", [AllowAnonymous] async (Wave37DbContext db) =>
        {
            Wave37OrderRow order = await db.Orders.FirstAsync();
            order.Status = "CancelledByGet";
            await db.SaveChangesAsync();
            return Results.Ok(new { order.Id, order.Status });
        });

        await app.StartAsync();
        TestServer server = app.GetTestServer();
        TestServerHostContext hostContext = new(server);

        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(server.Services);
        graph.Endpoints.Count.Should().Be(21);

        InsideOutDifferentialOracle oracle = new(new MuonroiSecurityTestOptions());
        using HttpClient client = server.CreateClient();
        SecurityScenarioContext simContext = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = null,
            Profile = SecurityAuditProfile.SingleTenant
        };

        SecurityDeepSimulationModuleResult result = await oracle.ExecuteAsync(simContext);
        List<MSecurityFinding> msec304Findings = result.Findings
            .Where(static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC304, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Zero MSEC304 on all 20 read-only GETs despite middleware INSERT on every single request (even with SELECT on RequestAuditLog!).
        msec304Findings.Where(static f => f.EndpointId.Contains("/api/v1/readonly/", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("middleware per-request INSERT across 20 read-only GETs must be classified as PerRequestPipelineWrite with 0 MSEC304");

        // The genuinely mutating GET MUST still be detected as MSEC304 High!
        msec304Findings.Should().ContainSingle(
            static f => f.EndpointId.Contains("/api/v1/orders/mutating-get", StringComparison.OrdinalIgnoreCase)
                && f.Severity == MSecuritySeverity.High);
    }

    [Fact]
    public async Task Gap135_1a_SingleCaptureTraceAttribution_NeverFanOutsOrAttachesMismatchedTraceSql()
    {
        using SqliteConnection conn = new("Data Source=:memory:");
        await conn.OpenAsync();

        DbContextOptions<Wave37DbContext> dbOpts = new DbContextOptionsBuilder<Wave37DbContext>()
            .UseSqlite(conn)
            .Options;
        using (Wave37DbContext initDb = new(dbOpts))
        {
            await initDb.Database.EnsureCreatedAsync();
        }

        using ScopedEfSqlAuditListener listener = new();

        List<ObservedSqlCommand> bufferA;
        List<ObservedSqlCommand> bufferB;

        using Activity actA = new Activity("ProbeA").SetIdFormat(ActivityIdFormat.W3C).Start();
        using IDisposable capA = listener.BeginCapture(out bufferA, allowFallbackAcrossThreads: false);

        // Execute a DB insert under Trace A
        using (Wave37DbContext dbA = new(dbOpts))
        {
            dbA.AuditRows.Add(new Wave37AuditRow { Path = "/trace-a", CreatedUtc = DateTime.UtcNow });
            await dbA.SaveChangesAsync();
        }

        // Execute a DB insert under a DIFFERENT Trace B while capA is still open on the stack
        Activity? saved = Activity.Current;
        Activity.Current = null;
        try
        {
            using Activity actB = new Activity("ProbeB").SetIdFormat(ActivityIdFormat.W3C).Start();
            using IDisposable capB = listener.BeginCapture(out bufferB, allowFallbackAcrossThreads: false);
            using (Wave37DbContext dbB = new(dbOpts))
            {
                dbB.Orders.Add(new Wave37OrderRow { Status = "TraceB" });
                await dbB.SaveChangesAsync();
            }

            // Execute an unowned background SQL insert with NO Activity.Current while both captures are open
            Activity? savedB = Activity.Current;
            Activity.Current = null;
            try
            {
                using Wave37DbContext dbBg = new(dbOpts);
                dbBg.Orders.Add(new Wave37OrderRow { Status = "BackgroundUnowned" });
                await dbBg.SaveChangesAsync();
            }
            finally
            {
                Activity.Current = savedB;
            }
        }
        finally
        {
            Activity.Current = saved;
        }

        // Buffer A saw ONLY RequestAuditLog (trace A), NEVER Orders (trace B or background)!
        bufferA.Where(static c => c.Operation == "INSERT").Select(static c => c.TableName)
            .Should().Equal("RequestAuditLog");

        // Buffer B saw ONLY its single Orders insert (trace B), NEVER RequestAuditLog and NEVER BackgroundUnowned!
        bufferB.Where(static c => c.Operation == "INSERT").Should().ContainSingle();
        bufferB.Where(static c => c.Operation == "INSERT").Single().TableName.Should().Be("Orders");
    }

    [Fact]
    public void Gap135_6_DependencyVersionDrift_ComparesAssemblyVersionLikeForLike_ZeroFalsePositivesOnInformationalOrPrereleaseSuffixes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-gap135-drift-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string appDepsPath = Path.Combine(tempDir, "App.deps.json");
            File.WriteAllText(
                appDepsPath,
                """
                {
                  "targets": {
                    ".NETCoreApp,Version=v8.0": {
                      "App/1.0.0": { "runtime": { "App.dll": {} } },
                      "TCIS.Core/1.0.1-rc.2": {
                        "runtime": {
                          "lib/net8.0/TCIS.Core.dll": { "assemblyVersion": "1.0.0.0", "fileVersion": "1.0.0.0" }
                        }
                      },
                      "Serilog/4.1.0": {
                        "runtime": {
                          "lib/net8.0/Serilog.dll": { "assemblyVersion": "4.1.0.0", "fileVersion": "4.1.0.0" }
                        }
                      },
                      "Microsoft.IdentityModel.Protocols/7.1.2": {
                        "runtime": {
                          "lib/net8.0/Microsoft.IdentityModel.Protocols.dll": { "assemblyVersion": "7.1.2.0", "fileVersion": "7.1.2.41121" }
                        }
                      },
                      "Muonroi.Logging.Abstractions/1.0.0-alpha.15": {
                        "runtime": {
                          "lib/net8.0/Muonroi.Logging.Abstractions.dll": { "assemblyVersion": "1.0.0.0", "fileVersion": "1.0.0.0" }
                        }
                      },
                      "Contoso.DriftedLib/2.0.0": {
                        "runtime": {
                          "lib/net8.0/Contoso.DriftedLib.dll": { "assemblyVersion": "2.0.0.0", "fileVersion": "2.0.0.0" }
                        }
                      }
                    }
                  },
                  "libraries": {
                    "App/1.0.0": { "type": "project" },
                    "TCIS.Core/1.0.1-rc.2": { "type": "package" },
                    "Serilog/4.1.0": { "type": "package" },
                    "Microsoft.IdentityModel.Protocols/7.1.2": { "type": "package" },
                    "Muonroi.Logging.Abstractions/1.0.0-alpha.15": { "type": "package" },
                    "Contoso.DriftedLib/2.0.0": { "type": "package" }
                  }
                }
                """);

            // Loaded AssemblyName.Version values (exact like-for-like against targets.*.runtime.*.assemblyVersion).
            Dictionary<string, string> loadedAssemblyVersions = new(StringComparer.OrdinalIgnoreCase)
            {
                ["TCIS.Core"] = "1.0.0.0",
                ["Serilog"] = "4.1.0.0",
                ["Microsoft.IdentityModel.Protocols"] = "7.1.2.0",
                ["Muonroi.Logging.Abstractions"] = "1.0.0.0",
                ["Contoso.DriftedLib"] = "3.1.0.0"
            };

            IReadOnlyList<MDependencyVersionDriftRecord> asmDrifts =
                DependencyVersionDriftDetector.DetectDriftFromDepsJson(appDepsPath, loadedAssemblyVersions, NullLogger.Instance);
            asmDrifts.Should().ContainSingle(
                "TCIS.Core (1.0.1-rc.2 -> asm 1.0.0.0), Serilog (4.1.0 -> asm 4.1.0.0), and Microsoft.IdentityModel.Protocols (7.1.2 -> asm 7.1.2.0) must NOT be false drifts");
            asmDrifts[0].PackageOrAssembly.Should().Be("Contoso.DriftedLib");
            asmDrifts[0].AppPinnedVersion.Should().Be("2.0.0.0");
            asmDrifts[0].LoadedVersion.Should().Be("3.1.0.0");

            // Package-level like-for-like comparison between app.deps.json and harness.deps.json catches prerelease lifts
            // (e.g. Muonroi.Logging.Abstractions 1.0.0-alpha.15 -> 1.0.0-alpha.36) even when AssemblyVersion is 1.0.0.0!
            string harnessDepsPath = Path.Combine(tempDir, "Harness.deps.json");
            File.WriteAllText(
                harnessDepsPath,
                """
                {
                  "libraries": {
                    "Harness/1.0.0": { "type": "project" },
                    "TCIS.Core/1.0.1-rc.2": { "type": "package" },
                    "Serilog/4.1.0": { "type": "package" },
                    "Microsoft.IdentityModel.Protocols/7.1.2": { "type": "package" },
                    "Muonroi.Logging.Abstractions/1.0.0-alpha.36": { "type": "package" }
                  }
                }
                """);

            IReadOnlyList<MDependencyVersionDriftRecord> pkgDrifts =
                DependencyVersionDriftDetector.DetectPackageDriftBetweenDepsJson(
                    appDepsPath,
                    harnessDepsPath,
                    loadedAssemblyVersions,
                    NullLogger.Instance);
            pkgDrifts.Should().ContainSingle();
            pkgDrifts[0].PackageOrAssembly.Should().Be("Muonroi.Logging.Abstractions");
            pkgDrifts[0].AppPinnedVersion.Should().Be("1.0.0-alpha.15");
            pkgDrifts[0].LoadedVersion.Should().Be("1.0.0-alpha.36");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
