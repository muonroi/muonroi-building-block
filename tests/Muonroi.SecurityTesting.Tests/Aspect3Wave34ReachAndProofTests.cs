using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 3 Wave 3.4 OSS regression tests covering:
/// 1. GAP 123-1 (P0 proof): <c>MSEC304</c> safe-method side-effect requires request-attributed mutating SQL;
///    a concurrent background job deleting a row during a read-only GET emits 0 findings and
///    <c>NotEvaluated: SideEffectNotAttributed</c>, while a GET deleting in its own handler emits High.
/// 2. B-7: Whitebox IL extraction of positional character constraints (<c>phone[0] != '0' || phone[1] is &lt; '3' or &gt; '9'</c>)
///    and static collection initializers read by <c>Contains</c> (<c>AllowedGenders.Contains(dto.Gender)</c>).
/// 3. GAP 112-2: Synthetic peer user creation via the app's own <see cref="DbContext"/> when DB holds
///    no second user with the owner's role (<c>SynthesizedPeerWithOwnerRole</c>).
/// 4. GAP 118-1 nit: Shared-framework roll-forward (<c>Microsoft.AspNetCore.*</c> 8.0.1 -> 8.0.31) excluded from drift.
/// </summary>
[Collection("SqlDiagnosticListenerSequential")]
public sealed class Aspect3Wave34ReachAndProofTests
{
    // =========================================================================
    // GAP 123-1 Generated Variant: Read-only GET + concurrent background DELETE -> 0 MSEC304, SideEffectNotAttributed
    // =========================================================================

    [Fact]
    public async Task Gap123_1_Variant_ReadOnlyGetWhileBackgroundTaskDeletesRow_EmitsZeroFindingsAndSideEffectNotAttributed()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"wave34_bgdel_{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbFile}";
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddDbContext<Wave34SideEffectDbContext>(opt => opt.UseSqlite(connStr));

            await using WebApplication app = builder.Build();
            using (IServiceScope seedScope = app.Services.CreateScope())
            {
                Wave34SideEffectDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave34SideEffectDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.ReadingListItems.AddRange(
                    new Wave34ReadingListItem { Id = 1, Title = "Item One" },
                    new Wave34ReadingListItem { Id = 2, Title = "Item Two" });
                await db.SaveChangesAsync();
            }

            // Read-only GET that never touches ReadingListItems; a separate detached background thread
            // (with ExecutionContext suppressed, like IHostedService / Hangfire) deletes row 2 during the window.
            app.MapGet("/api/wave34/server/jobs", async (IServiceScopeFactory scopeFactory) =>
            {
                Task bgDelete;
                using (ExecutionContext.SuppressFlow())
                {
                    bgDelete = Task.Run(async () =>
                    {
                        using IServiceScope bgScope = scopeFactory.CreateScope();
                        Wave34SideEffectDbContext bgDb = bgScope.ServiceProvider.GetRequiredService<Wave34SideEffectDbContext>();
                        Wave34ReadingListItem? item = await bgDb.ReadingListItems.FirstOrDefaultAsync(static r => r.Id == 2);
                        if (item is not null)
                        {
                            bgDb.ReadingListItems.Remove(item);
                            await bgDb.SaveChangesAsync();
                        }
                    });
                }

                await bgDelete;
                return Results.Ok(new[] { new { Job = "cleanup-reading-list" } });
            });

            await app.StartAsync();
            using HttpClient client = app.GetTestClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(app.Services);
            MApiSecurityGraph jobsGraph = new()
            {
                ApplicationName = "Wave34BackgroundDeleteApp",
                Endpoints = graph.Endpoints
                    .Where(static e => e.Transport.RouteTemplate.Contains("wave34/server/jobs", StringComparison.OrdinalIgnoreCase))
                    .ToList()
            };

            SimpleHostContext hostContext = new(app.Services, () => app.GetTestClient());
            hostContext.Properties[DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey] = builder.Services.ToList();

            InsideOutDifferentialOracle oracle = new(new MuonroiSecurityTestOptions());
            SecurityDeepSimulationModuleResult result = await oracle.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = hostContext,
                Graph = jobsGraph,
                Client = client,
                Profile = SecurityAuditProfile.SingleTenant
            });

            result.Findings
                .Where(static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC304, StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty(
                    "GAP 123-1: background row deletion outside the GET request's scope MUST NOT emit false MSEC304 High");

            result.OracleVerifications.Should().Contain(
                static v => string.Equals(v.RuleId, MSecurityRuleIds.MSEC304, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "SideEffectNotAttributed", StringComparison.OrdinalIgnoreCase),
                "GAP 123-1: unattributed before/after table diff must be recorded as NotEvaluated: SideEffectNotAttributed");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbFile))
            {
                File.Delete(dbFile);
            }
        }
    }

    // =========================================================================
    // GAP 123-1 Control: GET handler deletes row in its own handler -> MSEC304 High with AttributedSql
    // =========================================================================

    [Fact]
    public async Task Gap123_1_Control_GetHandlerDeletesRowDirectly_EmitsMsec304HighWithAttributedSql()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"wave34_directdel_{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbFile}";
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddDbContext<Wave34SideEffectDbContext>(opt => opt.UseSqlite(connStr));

            await using WebApplication app = builder.Build();
            using (IServiceScope seedScope = app.Services.CreateScope())
            {
                Wave34SideEffectDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave34SideEffectDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.ReadingListItems.Add(new Wave34ReadingListItem { Id = 10, Title = "Victim Row" });
                await db.SaveChangesAsync();
            }

            app.MapGet("/api/wave34/reading-list/purge", async (Wave34SideEffectDbContext db) =>
            {
                Wave34ReadingListItem? item = await db.ReadingListItems.FirstOrDefaultAsync(static r => r.Id == 10);
                if (item is not null)
                {
                    db.ReadingListItems.Remove(item);
                    await db.SaveChangesAsync();
                }

                return Results.Ok(new { purged = true });
            });

            await app.StartAsync();
            using HttpClient client = app.GetTestClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(app.Services);
            MApiSecurityGraph purgeGraph = new()
            {
                ApplicationName = "Wave34DirectDeleteApp",
                Endpoints = graph.Endpoints
                    .Where(static e => e.Transport.RouteTemplate.Contains("wave34/reading-list/purge", StringComparison.OrdinalIgnoreCase))
                    .ToList()
            };

            SimpleHostContext hostContext = new(app.Services, () => app.GetTestClient());
            hostContext.Properties[DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey] = builder.Services.ToList();

            InsideOutDifferentialOracle oracle = new(new MuonroiSecurityTestOptions());
            SecurityDeepSimulationModuleResult result = await oracle.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = hostContext,
                Graph = purgeGraph,
                Client = client,
                Profile = SecurityAuditProfile.SingleTenant
            });

            MSecurityFinding finding = result.Findings.Should().ContainSingle(
                static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC304, StringComparison.OrdinalIgnoreCase))
                .Subject;
            finding.Severity.Should().Be(MSecuritySeverity.High);
            finding.Evidence.Should().Contain("AttributedSql=[");
            finding.Evidence.Should().Contain("DELETE");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbFile))
            {
                File.Delete(dbFile);
            }
        }
    }

    // =========================================================================
    // B-7: Positional character comparisons + static collection initializer read by Contains
    // =========================================================================

    [Fact]
    public void WorkstreamB7_WhiteboxIlExtractor_ExtractsPositionalCharBoundsAndStaticCollectionContains()
    {
        IReadOnlyList<MFieldConstraintDescriptor> extracted = WhiteboxIlConstraintExtractor
            .ExtractConstraintsForDtoType(typeof(Wave34B7DriverDto));

        MFieldConstraintDescriptor? phone = extracted.FirstOrDefault(static c =>
            string.Equals(c.FieldPath, nameof(Wave34B7DriverDto.Phone), StringComparison.OrdinalIgnoreCase));
        phone.Should().NotBeNull("B-7 must extract phone length, digits, and positional char bounds");
        phone!.MinLength.Should().Be(10);
        phone.MaxLength.Should().Be(10);
        phone.DigitsOnly.Should().BeTrue();
        phone.PositionalCharConstraints.Should().NotBeNull();
        phone.PositionalCharConstraints!.Should().ContainKey(0).WhoseValue.Should().Be("0");
        phone.PositionalCharConstraints.Should().ContainKey(1).WhoseValue.Should().Be("3-9");

        MFieldConstraintDescriptor? gender = extracted.FirstOrDefault(static c =>
            string.Equals(c.FieldPath, nameof(Wave34B7DriverDto.Gender), StringComparison.OrdinalIgnoreCase));
        gender.Should().NotBeNull("B-7 must extract AllowedGenders static HashSet read by Contains");
        gender!.AllowedValues.Should().Contain(["Male", "Female", "Other"]);
    }

    // =========================================================================
    // GAP 112-2: Synthetic peer user created through app's DbContext when DB has only owner with role
    // =========================================================================

    [Fact]
    public async Task Gap112_2_SynthesizesPeerUserWithOwnerRoleInDbContext_WhenNoOtherUserHoldsRole()
    {
        await using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        Guid ownerId = Guid.Parse("11111111-1111-4111-8111-111111111101");
        Guid guestId = Guid.Parse("22222222-2222-4222-8222-222222222202");
        Guid crmRoleId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        Guid guestRoleId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

        ServiceCollection services = new();
        services.AddDbContext<SingleOwnerRoleDbContext>(opt => opt.UseSqlite(conn));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            SingleOwnerRoleDbContext db = seedScope.ServiceProvider.GetRequiredService<SingleOwnerRoleDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new SynthAppUser { Id = ownerId, UserName = "crm_owner", Email = "owner@test.local", TenantId = "tenant-a", IsActive = true },
                new SynthAppUser { Id = guestId, UserName = "guest_user", Email = "guest@test.local", TenantId = "tenant-a", IsActive = true });
            db.UserRoles.AddRange(
                new SynthAppUserRole { Id = Guid.NewGuid(), UserId = ownerId, RoleId = crmRoleId, TenantId = "tenant-a" },
                new SynthAppUserRole { Id = Guid.NewGuid(), UserId = guestId, RoleId = guestRoleId, TenantId = "tenant-a" });
            await db.SaveChangesAsync();
        }

        MApiSecurityEndpointNode ep = new()
        {
            EndpointId = "GET /api/crm/tickets",
            Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/crm/tickets" }
        };

        CombinatorialFlowMatrixRunner.SameTenantPeerDiscoveryResult discovery =
            await CombinatorialFlowMatrixRunner.TryDiscoverOrSynthesizeSameTenantPeerWithFunctionRightAsync(
                sp,
                ownerId.ToString("D"),
                guestId.ToString("D"),
                "tenant-a",
                ep,
                NullLogger.Instance,
                CancellationToken.None,
                excludeDefaultPeer: false);

        discovery.DiagnosticSubReason.Should().Be("SynthesizedPeerWithOwnerRole");
        discovery.WasSynthesized.Should().BeTrue();
        discovery.PeerUserId.Should().NotBeNullOrWhiteSpace();
        Guid synthPeerGuid = Guid.Parse(discovery.PeerUserId!);
        synthPeerGuid.Should().NotBe(ownerId);
        synthPeerGuid.Should().NotBe(guestId);

        using (IServiceScope verifyScope = sp.CreateScope())
        {
            SingleOwnerRoleDbContext db = verifyScope.ServiceProvider.GetRequiredService<SingleOwnerRoleDbContext>();
            SynthAppUser? persistedUser = await db.Users.FirstOrDefaultAsync(u => u.Id == synthPeerGuid);
            persistedUser.Should().NotBeNull("GAP 112-2: synthetic peer user must be persisted in app's Users table");
            persistedUser!.TenantId.Should().Be("tenant-a");
            persistedUser.IsActive.Should().BeTrue();

            bool hasOwnerRole = await db.UserRoles.AnyAsync(ur => ur.UserId == synthPeerGuid && ur.RoleId == crmRoleId);
            hasOwnerRole.Should().BeTrue("GAP 112-2: synthetic peer user must be granted the owner's role in UserRoles");
        }
    }

    // =========================================================================
    // GAP 118-1 Nit: Microsoft.AspNetCore.* shared-framework roll-forward excluded from drift
    // =========================================================================

    [Fact]
    public void Gap118_1_DependencyVersionDrift_IgnoresSharedFrameworkAspNetCoreRollForward()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deps_fw_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string depsPath = Path.Combine(tempDir, "SampleApp.deps.json");
        try
        {
            File.WriteAllText(
                depsPath,
                """
                {
                  "libraries": {
                    "Microsoft.AspNetCore.Http.Abstractions/8.0.1": { "type": "package" },
                    "Microsoft.AspNetCore.Mvc.Core/8.0.1": { "type": "package" },
                    "Muonroi.Mediator/1.0.0-alpha.15": { "type": "package" }
                  }
                }
                """);

            Dictionary<string, string> loaded = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Microsoft.AspNetCore.Http.Abstractions"] = "8.0.31",
                ["Microsoft.AspNetCore.Mvc.Core"] = "8.0.31",
                ["Muonroi.Mediator"] = "1.0.0-alpha.36"
            };

            IReadOnlyList<MDependencyVersionDriftRecord> drifts = DependencyVersionDriftDetector
                .DetectDriftFromDepsJson(depsPath, loaded, NullLogger.Instance);

            drifts.Should().ContainSingle(
                "shared-framework Microsoft.AspNetCore.* roll-forward must be excluded while Muonroi.Mediator drift is reported");
            drifts[0].PackageOrAssembly.Should().Be("Muonroi.Mediator");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // =========================================================================
    // Fixtures
    // =========================================================================

    private sealed class Wave34ReadingListItem
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    private sealed class Wave34SideEffectDbContext(DbContextOptions<Wave34SideEffectDbContext> options) : DbContext(options)
    {
        public DbSet<Wave34ReadingListItem> ReadingListItems => Set<Wave34ReadingListItem>();
    }

    public sealed class Wave34B7DriverDto
    {
        public string Phone { get; set; } = string.Empty;
        public string Gender { get; set; } = string.Empty;
    }

    public sealed class Wave34B7ValidatorService
    {
        private static readonly HashSet<string> AllowedGenders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Male",
            "Female",
            "Other"
        };

        public static bool Validate(Wave34B7DriverDto dto)
        {
            if (dto.Phone is null
                || dto.Phone.Length != 10
                || dto.Phone[0] != '0'
                || dto.Phone[1] is < '3' or > '9'
                || !dto.Phone.All(char.IsAsciiDigit))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(dto.Gender) || !AllowedGenders.Contains(dto.Gender))
            {
                return false;
            }

            return true;
        }
    }

    private sealed class SynthAppUser
    {
        public Guid Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    private sealed class SynthAppUserRole
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public Guid RoleId { get; set; }
        public string TenantId { get; set; } = string.Empty;
    }

    private sealed class SingleOwnerRoleDbContext(DbContextOptions<SingleOwnerRoleDbContext> options) : DbContext(options)
    {
        public DbSet<SynthAppUser> Users => Set<SynthAppUser>();
        public DbSet<SynthAppUserRole> UserRoles => Set<SynthAppUserRole>();
    }

    private sealed class SimpleHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }
}
