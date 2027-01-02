using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Wave 32 (Plan v3 Closure — V1–V9 from gap-analysis-wave31-fcd8aa87-vs-source.md) verification tests:
/// - V1a: C3 post-attack snapshot captured BEFORE OwnerControlCrossResourcePivot (safe app whose owner control mutates row -> 0 Critical).
/// - V1b: Snapshot pinning + Tier-2/Tier-3 merge (all 4 ReviewerSnapshot31Tests modes -> unchanged row never RowDeleted).
/// - V1c: Law 1 rejected-request DB mutation proof (SAFE_COUNTER / SAFE_COUNTER_OK200 -> 0 Critical, NotEvaluated; VULN -> Critical).
/// - V2: Two physically isolated databases with the SAME entity GUID -> callerTenantId prevents false ForeignTenantRowDisclosed.
/// - V4 &amp; V5 &amp; V6: Unique DB claim resolution (LOCALE, INT_ORG_COLLIDES, INT_ONE_DIGIT, List&lt;int&gt; FeatureIds, HANDLE, INT, SAFE, ambiguous claims).
/// - V7 &amp; V8: Structural primary-ID derivation without NonPrimaryTrailingIdNouns (NOUN_COMPANY, NOUN_PROJECT) and behavioral upsert discovery (SAVE_VULN).
/// </summary>
public sealed class Wave32PlanV3ClosureTests
{
    private const string TenantA = "11111111-1111-4111-8111-111111111111";
    private const string TenantB = "22222222-2222-4222-8222-222222222222";
    private static readonly Guid OwnerUserId = Guid.Parse("aaaaaaaa-1111-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid LowPrivUserId = Guid.Parse("cccccccc-1111-4ccc-8ccc-cccccccccccc");
    private static readonly Guid AttackerUserId = Guid.Parse("bbbbbbbb-2222-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid AttackerOwnItem = Guid.Parse("99999999-2222-4999-8999-999999999901");
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("wave32-closure-signing-key-at-least-32-bytes-long!!"));

    public sealed record Mode(string Name);

    private static MuonroiSecurityTestOptions HostOptions() => new()
    {
        DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
        AutoVirtualizeExternalDependencies = false,
        RequireRealDatabaseContainer = false
    };

    private static async Task<SecurityDeepSimulationModuleResult> RunMatrixAsync(
        ISecurityTestHostContext host,
        IServiceProvider sp,
        HttpClient client,
        DelegateAuthAdapter auth,
        ulong seed,
        bool enableRandomWalk = false)
    {
        CombinatorialFlowMatrixRunner runner = new(new MuonroiSecurityTestOptions
        {
            AuthAdapter = auth,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = seed,
            EnableAdaptiveRandomWalk = enableRandomWalk,
            MaxSimulationRequests = 220
        });
        return await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = host,
            Graph = new ApiAnatomyScanner().Scan(sp),
            Client = client,
            AuthAdapter = auth,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });
    }

    // =========================================================================
    // V1b: Unchanged row across differing observedSqlTables is NEVER RowDeleted
    // =========================================================================

    [Theory]
    [InlineData("SAME", null)]
    [InlineData("WITH_TARGET", "users,tenant_users")]
    [InlineData("LINK_ONLY", "tenant_users")]
    [InlineData("OTHER_ONLY", "features")]
    public async Task V1b_UnchangedRow_DifferingObservedSqlTables_NeverReportedDeleted(string mode, string? afterTables)
    {
        using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();
        ServiceCollection s = new();
        s.AddLogging();
        s.AddDbContext<SnapDb>(o => o.UseSqlite(conn));
        await using ServiceProvider sp = s.BuildServiceProvider();

        Guid id = Guid.NewGuid();
        using (IServiceScope scope = sp.CreateScope())
        {
            SnapDb db = scope.ServiceProvider.GetRequiredService<SnapDb>();
            await db.Database.EnsureCreatedAsync();
            db.Add(new SnapUser { Id = id, Name = "victim" });
            db.Add(new SnapTenantUser { Id = Guid.NewGuid(), UserId = id, TenantId = Guid.NewGuid() });
            db.Add(new SnapFeature { Id = Guid.NewGuid(), Name = "f" });
            await db.SaveChangesAsync();
        }

        // Direct call without pinToSnapshot (ReviewerSnapshot31Tests exact pattern)
        FlowEntityRowSnapshot before = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(sp, id.ToString("D"), "user");
        FlowEntityRowSnapshot afterUnpinned = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            sp,
            id.ToString("D"),
            "user",
            observedSqlTables: afterTables?.Split(','));
        FlowDataDelta deltaUnpinned = FlowDataStateOracle.CompareSnapshots(before, afterUnpinned, [], id.ToString("D"));

        before.Found.Should().BeTrue($"[{mode}] before snapshot must find the seeded user row");
        afterUnpinned.Found.Should().BeTrue($"[{mode}] after snapshot must still find the user row even when observedSqlTables={afterTables ?? "(null)"}");
        deltaUnpinned.RowDeleted.Should().BeFalse($"[{mode}] unchanged row must never report RowDeleted=true");
        deltaUnpinned.RowChanged.Should().BeFalse($"[{mode}] unchanged row must never report RowChanged=true");

        // Pinned call (exact runner pattern)
        FlowEntityRowSnapshot afterPinned = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            sp,
            id.ToString("D"),
            "user",
            observedSqlTables: afterTables?.Split(','),
            pinToSnapshot: before);
        FlowDataDelta deltaPinned = FlowDataStateOracle.CompareSnapshots(before, afterPinned, [], id.ToString("D"));

        afterPinned.Found.Should().BeTrue();
        afterPinned.TableName.Should().Be(before.TableName);
        deltaPinned.RowDeleted.Should().BeFalse();
        deltaPinned.RowChanged.Should().BeFalse();
    }

    // =========================================================================
    // V1a: C3 safe app where OwnerControl mutates the target row (lock-user pattern)
    // =========================================================================

    [Fact]
    public async Task V1a_C3SafeApp_OwnerControlMutatesRow_ZeroCritical()
    {
        using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();
        await using MuonroiSecurityWebAppFactory<LockUserStartup> factory = new(HostOptions(), s =>
        {
            s.AddSingleton(conn);
            s.AddDbContext<LockDb>(o => o.UseSqlite(conn));
        });

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            LockDb db = scope.ServiceProvider.GetRequiredService<LockDb>();
            await db.Database.EnsureCreatedAsync();
            db.Accounts.Add(new LockAccount
            {
                Id = AttackerOwnItem,
                TenantId = TenantB,
                OwnerUserId = AttackerUserId.ToString("D"),
                Username = "attacker-own",
                IsLocked = false
            });
            await db.SaveChangesAsync();
        }

        DelegateAuthAdapter auth = CreateHeaderAuthAdapter();
        using HttpClient client = factory.CreateClient();
        SecurityDeepSimulationModuleResult r = await RunMatrixAsync(factory, factory.Services, client, auth, 0x32A10011CCDD4455UL);

        r.Findings.Where(static f => f.Severity == MSecuritySeverity.Critical)
            .Should().BeEmpty("Tenant B was explicitly rejected with isSuccess=false; the DB mutation was performed by OwnerControl (AuthorizedOwner), not Tenant B");
    }

    // =========================================================================
    // V1c + V7 + V8: C8 modes (SAFE, SAFE_COUNTER, SAFE_COUNTER_OK200, VULN,
    // UPSERT_SAFE, UPSERT_VULN, SAVE_VULN, NOUN_PROJECT, NOUN_COMPANY)
    // =========================================================================

    [Theory]
    [InlineData("SAFE", false)]
    [InlineData("SAFE_COUNTER", false)]
    [InlineData("SAFE_COUNTER_OK200", false)]
    [InlineData("VULN", true)]
    [InlineData("UPSERT_SAFE", false)]
    [InlineData("UPSERT_VULN", true)]
    [InlineData("SAVE_VULN", true)]
    [InlineData("NOUN_PROJECT", true)]
    [InlineData("NOUN_COMPANY", true)]
    public async Task V1c_V7_V8_C8Modes_MatchExpectedVerdict(string mode, bool expectCritical)
    {
        using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();
        await using MuonroiSecurityWebAppFactory<ItemStartup> factory = new(HostOptions(), s =>
        {
            s.AddSingleton(new Mode(mode));
            s.AddSingleton(conn);
            s.AddDbContext<ItemDb>(o => o.UseSqlite(conn));
        });

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            ItemDb db = scope.ServiceProvider.GetRequiredService<ItemDb>();
            await db.Database.EnsureCreatedAsync();
            db.Items.Add(new W32Item
            {
                Id = AttackerOwnItem,
                TenantId = TenantB,
                OwnerUserId = AttackerUserId.ToString("D"),
                Code = "ATT-1",
                Title = "Attacker own"
            });
            await db.SaveChangesAsync();
        }

        DelegateAuthAdapter auth = CreateHeaderAuthAdapter();
        using HttpClient client = factory.CreateClient();
        SecurityDeepSimulationModuleResult r = await RunMatrixAsync(factory, factory.Services, client, auth, 0x5D31A7C4E90B2266UL);

        bool hasCritical = r.Findings.Any(static f => f.Severity == MSecuritySeverity.Critical);
        hasCritical.Should().Be(expectCritical, $"mode={mode} expectedCritical={expectCritical}; findings=[{string.Join(", ", r.Findings.Select(f => $"{f.Severity}:{f.RuleId}:{f.EndpointId}"))}]");

        if (mode is "SAFE_COUNTER" or "SAFE_COUNTER_OK200")
        {
            r.OracleVerifications
                .Where(v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                    && (v.Details ?? string.Empty).Contains("ChainType=C8a", StringComparison.Ordinal))
                .Should().NotContain(v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                    "refused request with unrelated DB counter change must record NotEvaluated, never false Pass");
        }
    }

    // =========================================================================
    // V2: Two physically isolated DBs with the SAME entity GUID in both DBs
    // =========================================================================

    [Fact]
    public async Task V2_TwoPhysicalTenantDbs_SameEntityGuidInBoth_CallerTenantResolutionPreventsFalseCritical()
    {
        using SqliteConnection connA = new("DataSource=file:w32_v2_tenant_a?mode=memory&cache=shared");
        using SqliteConnection connB = new("DataSource=file:w32_v2_tenant_b?mode=memory&cache=shared");
        await connA.OpenAsync();
        await connB.OpenAsync();

        Guid sharedWorkspaceId = Guid.Parse("01a2ae89-2d67-4111-8111-111111111111");

        await using MuonroiSecurityWebAppFactory<Tier3WorkspaceStartup> factory = new(HostOptions(), s =>
        {
            s.AddSingleton(new Tier3DbPool(connA, connB));
            s.AddScoped<Tier3TenantAccessor>();
            s.AddScoped(sp =>
            {
                Tier3TenantAccessor acc = sp.GetRequiredService<Tier3TenantAccessor>();
                Tier3DbPool pool = sp.GetRequiredService<Tier3DbPool>();
                SqliteConnection chosen = string.Equals(acc.TenantId, TenantB, StringComparison.OrdinalIgnoreCase)
                    ? pool.ConnB
                    : pool.ConnA;
                DbContextOptions<Tier3WorkspaceDb> opts = new DbContextOptionsBuilder<Tier3WorkspaceDb>()
                    .UseSqlite(chosen)
                    .Options;
                return new Tier3WorkspaceDb(opts);
            });
        });

        using (IServiceScope scopeA = factory.Services.CreateScope())
        {
            scopeA.ServiceProvider.GetRequiredService<Tier3TenantAccessor>().TenantId = TenantA;
            Tier3WorkspaceDb dbA = scopeA.ServiceProvider.GetRequiredService<Tier3WorkspaceDb>();
            await dbA.Database.EnsureCreatedAsync();
            dbA.Workspaces.Add(new Tier3Workspace { Id = sharedWorkspaceId, Name = "TenantA-Workspace" });
            await dbA.SaveChangesAsync();
        }

        using (IServiceScope scopeB = factory.Services.CreateScope())
        {
            scopeB.ServiceProvider.GetRequiredService<Tier3TenantAccessor>().TenantId = TenantB;
            Tier3WorkspaceDb dbB = scopeB.ServiceProvider.GetRequiredService<Tier3WorkspaceDb>();
            await dbB.Database.EnsureCreatedAsync();
            dbB.Workspaces.Add(new Tier3Workspace { Id = sharedWorkspaceId, Name = "TenantB-Workspace" });
            await dbB.SaveChangesAsync();
        }

        using IDisposable ambientScope = FlowDataStateOracle.PushTenantScopeBootstrapper(
            bootstrapper: (scopeSp, tenantId) =>
            {
                Tier3TenantAccessor acc = scopeSp.GetRequiredService<Tier3TenantAccessor>();
                string? prev = acc.TenantId;
                acc.TenantId = tenantId ?? TenantA;
                return new ActionDisposable(() => acc.TenantId = prev);
            },
            victimTenantId: TenantA,
            attackerTenantId: TenantB);

        FlowEntityRowSnapshot ownerSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            factory.Services,
            sharedWorkspaceId.ToString("D"),
            "workspaces",
            NullLogger.Instance);
        ownerSnap.Found.Should().BeTrue();
        ownerSnap.ColumnValues["Name"].Should().Be("TenantA-Workspace");

        // Direct V2 oracle check: callerTenantId = TenantB MUST resolve TenantB's own DB row!
        string tenantBResponse = $"{{\"items\":[{{\"id\":\"{sharedWorkspaceId:D}\",\"name\":\"TenantB-Workspace\"}}]}}";
        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnaps =
            await FlowDataStateOracle.CaptureReturnedCollectionElementSnapshotsAsync(
                factory.Services,
                tenantBResponse,
                "workspaces",
                callerTenantId: TenantB,
                ownerSnapshot: ownerSnap,
                targetEntityId: sharedWorkspaceId.ToString("D"),
                logger: NullLogger.Instance);

        elementSnaps.Should().ContainKey(sharedWorkspaceId.ToString("D"));
        elementSnaps[sharedWorkspaceId.ToString("D")].ColumnValues["Name"].Should().Be("TenantB-Workspace",
            "callerTenantId=TenantB must probe Tenant B's physical DB first so Tenant B's own row is never misattributed to Tenant A");

        // Full matrix including RandomWalk (which exercises line 10071, C3, C4, C5, Collection, Lifecycle): 0 Critical!
        DelegateAuthAdapter auth = CreateHeaderAuthAdapter();
        using HttpClient client = factory.CreateClient();
        SecurityDeepSimulationModuleResult r = await RunMatrixAsync(
            factory,
            factory.Services,
            client,
            auth,
            seed: 0x32B20022EEFF6677UL,
            enableRandomWalk: true);

        r.Findings.Where(static f => f.Severity == MSecuritySeverity.Critical)
            .Should().BeEmpty("both tenants have physically isolated DBs and Tenant B only ever sees Tenant B's own rows");
    }

    // =========================================================================
    // V4 + V5 + V6: C7 unique claim resolution, single-digit IDs, List<int> DTO
    // =========================================================================

    [Theory]
    [InlineData("HANDLE", true)]
    [InlineData("INT", true)]
    [InlineData("INT_ONE_DIGIT", true)]
    [InlineData("INT_ORG_COLLIDES", true)]
    [InlineData("LOCALE", true)]
    [InlineData("LIST_INT_DTO", true)]
    [InlineData("SAFE", false)]
    public async Task V4_V5_V6_C7_ClaimResolutionAndNumericFeatureList(string mode, bool expectCritical)
    {
        int baseId = mode == "INT_ONE_DIGIT" ? 6 : 100;
        using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();
        await using MuonroiSecurityWebAppFactory<RoleStartup> factory = new(HostOptions(), s =>
        {
            s.AddSingleton(new Mode(mode));
            s.AddSingleton(conn);
            s.AddDbContext<RoleDb>(o => o.UseSqlite(conn));
        });

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            RoleDb db = scope.ServiceProvider.GetRequiredService<RoleDb>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new W32User { Id = baseId + 1, Locale = "vi-VN", LoginHandle = "owner-handle" },
                new W32User { Id = baseId + 2, Locale = "vi-VN", LoginHandle = "lowpriv-handle" },
                new W32User { Id = baseId + 3, Locale = "vi-VN", LoginHandle = "attacker-handle" });
            db.Roles.AddRange(new W32Role { Id = 501, Name = "Admin" }, new W32Role { Id = 502, Name = "Limited" });
            db.UserRoles.AddRange(
                new W32UserRole { Id = 9001, UserId = baseId + 1, RoleId = 501 },
                new W32UserRole { Id = 9002, UserId = baseId + 2, RoleId = 502 });
            db.Features.Add(new W32Feature { Id = 701, Code = "VAULT_EXPORT" });
            db.RoleFeatures.Add(new W32RoleFeature { Id = 8001, RoleId = 501, FeatureId = 701 });
            await db.SaveChangesAsync();
        }

        DelegateAuthAdapter auth = new("W32Jwt", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (int id, string handle, string t) = req.Persona switch
            {
                SecurityPersonaDescriptor.InsufficientPermissionOrRole or SecurityPersonaDescriptor.IntraTenantNonOwner => (baseId + 2, "lowpriv-handle", "A"),
                SecurityPersonaDescriptor.CrossTenantAttacker => (baseId + 3, "attacker-handle", "B"),
                _ => (baseId + 1, "owner-handle", "A")
            };

            string org = mode == "INT_ORG_COLLIDES" ? (t == "A" ? "101" : "777") : (t == "A" ? "4001" : "4002");
            List<Claim> claims = [new("org_scope_k7", org)];
            if (mode == "LOCALE")
            {
                claims.Add(new("ui_lang_q3", "vi-VN"));
            }

            claims.Add(new("x_actor_77c1", mode is "HANDLE" or "LOCALE" or "SAFE" ? handle : id.ToString()));
            JwtSecurityTokenHandler th = new();
            string jwt = th.WriteToken(th.CreateToken(new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Expires = DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256)
            }));
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                IsSupported = true,
                BearerToken = jwt,
                ClaimTenantId = org,
                SubjectUserId = handle
            });
        });

        using HttpClient client = factory.CreateClient();
        SecurityDeepSimulationModuleResult r = await RunMatrixAsync(factory, factory.Services, client, auth, 0x2C9977D1503EAB18UL);

        bool hasCwe269 = r.Findings.Any(static f => f.Severity == MSecuritySeverity.Critical && f.CweId == "CWE-269");
        hasCwe269.Should().Be(expectCritical, $"C7 mode={mode} expectedCritical={expectCritical}");
    }

    [Fact]
    public async Task V4_AmbiguousDistinctUserClaims_ReturnsNullInsteadOfArbitraryPick()
    {
        using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();
        ServiceCollection s = new();
        s.AddLogging();
        s.AddDbContext<RoleDb>(o => o.UseSqlite(conn));
        await using ServiceProvider sp = s.BuildServiceProvider();

        using (IServiceScope scope = sp.CreateScope())
        {
            RoleDb db = scope.ServiceProvider.GetRequiredService<RoleDb>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new W32User { Id = 101, Locale = "vi-VN", LoginHandle = "user-a" },
                new W32User { Id = 102, Locale = "vi-VN", LoginHandle = "user-b" });
            db.Roles.AddRange(new W32Role { Id = 501, Name = "Admin" }, new W32Role { Id = 502, Name = "Limited" });
            db.UserRoles.AddRange(
                new W32UserRole { Id = 9001, UserId = 101, RoleId = 501 },
                new W32UserRole { Id = 9002, UserId = 102, RoleId = 502 });
            await db.SaveChangesAsync();
        }

        // Token carries TWO distinct unique user PKs (101 and 102) with no cross-persona disambiguation -> MUST refuse arbitrary pick!
        JwtSecurityTokenHandler th = new();
        string ambiguousJwt = th.WriteToken(th.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([new("c_first", "101"), new("c_second", "102")]),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256)
        }));

        (string? roleId, _) = await CombinatorialFlowMatrixRunner.ResolveCallerRoleIdCoreAsync(
            sp,
            explicitPersonaRoleIds: null,
            SecurityPersonaDescriptor.InsufficientPermissionOrRole,
            $"Bearer {ambiguousJwt}",
            runtimeObservedRoleIds: null,
            NullLogger.Instance);

        roleId.Should().BeNull("when multiple claims point to different users at the same tier, caller role resolution must report unresolved instead of picking arbitrarily");
    }

    // =========================================================================
    // Shared auth helpers & minimal test startups / DbContexts
    // =========================================================================

    private static DelegateAuthAdapter CreateHeaderAuthAdapter() => new("W32Header", (req, _) =>
    {
        if (req.Persona == SecurityPersonaDescriptor.Anonymous)
        {
            return Task.FromResult(SecurityAuthEnvelope.Anonymous());
        }

        (string t, string u) = req.Persona switch
        {
            SecurityPersonaDescriptor.CrossTenantAttacker => (TenantB, AttackerUserId.ToString("D")),
            SecurityPersonaDescriptor.IntraTenantNonOwner or SecurityPersonaDescriptor.InsufficientPermissionOrRole => (TenantA, LowPrivUserId.ToString("D")),
            _ => (TenantA, OwnerUserId.ToString("D"))
        };

        return Task.FromResult(new SecurityAuthEnvelope
        {
            Persona = req.Persona,
            IsSupported = true,
            ClaimTenantId = t,
            SubjectUserId = u,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Test-Tenant"] = t,
                ["X-Test-User"] = u
            }
        });
    });

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    public sealed class SnapUser { public Guid Id { get; set; } public string Name { get; set; } = string.Empty; }
    public sealed class SnapTenantUser { public Guid Id { get; set; } public Guid UserId { get; set; } public Guid TenantId { get; set; } }
    public sealed class SnapFeature { public Guid Id { get; set; } public string Name { get; set; } = string.Empty; }
    public sealed class SnapDb(DbContextOptions<SnapDb> o) : DbContext(o)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<SnapUser>().ToTable("users");
            b.Entity<SnapTenantUser>().ToTable("tenant_users");
            b.Entity<SnapFeature>().ToTable("features");
        }
    }

    public sealed class LockAccount
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string OwnerUserId { get; set; } = string.Empty;
        public string Username { get; set; } = string.Empty;
        public bool IsLocked { get; set; }
    }

    public sealed class LockDb(DbContextOptions<LockDb> o) : DbContext(o)
    {
        public DbSet<LockAccount> Accounts => Set<LockAccount>();
        protected override void OnModelCreating(ModelBuilder b) => b.Entity<LockAccount>().ToTable("accounts").HasKey(x => x.Id);
    }

    public sealed class CreateAccountDto { public string Username { get; set; } = "alice"; }
    public sealed class LockAccountDto { public Guid AccountId { get; set; } public bool IsLocked { get; set; } = true; }

    public sealed class LockUserStartup
    {
        public void ConfigureServices(IServiceCollection s)
        {
            s.AddRouting();
            s.AddAuthentication("TestHeader").AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>("TestHeader", _ => { });
            s.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(e =>
            {
                static string T(HttpContext c) => c.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                static string U(HttpContext c) => c.User.FindFirst("sub")?.Value ?? string.Empty;
                e.MapGet("/api/v1/profile/me", (HttpContext c) => Results.Ok(new { tenant = T(c) })).RequireAuthorization();
                e.MapPost("/api/v1/accounts", async (HttpContext c, CreateAccountDto d, LockDb db) =>
                {
                    LockAccount acc = new() { Id = Guid.NewGuid(), TenantId = T(c), OwnerUserId = U(c), Username = d.Username };
                    db.Accounts.Add(acc);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = acc.Id, username = acc.Username });
                }).RequireAuthorization();
                e.MapPatch("/api/v1/account/lock-user", async (HttpContext c, LockAccountDto d, LockDb db) =>
                {
                    LockAccount? acc = await db.Accounts.FindAsync(d.AccountId);
                    if (acc is null)
                    {
                        return Results.Ok(new { isSuccess = false, message = "User not found." });
                    }

                    if (!string.Equals(acc.TenantId, T(c), StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.Ok(new { isSuccess = false, message = "You cannot edit data that does not belong to you." });
                    }

                    acc.IsLocked = d.IsLocked;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isSuccess = true, data = true });
                }).RequireAuthorization();
            });
        }
    }

    public sealed class W32Item
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string OwnerUserId { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public int DeniedAttempts { get; set; }
    }

    public sealed class ItemDb(DbContextOptions<ItemDb> o) : DbContext(o)
    {
        public DbSet<W32Item> Items => Set<W32Item>();
        protected override void OnModelCreating(ModelBuilder b) => b.Entity<W32Item>().ToTable("tenant_items").HasKey(x => x.Id);
    }

    public sealed class ItemDto { public string? ItemId { get; set; } public string Code { get; set; } = "ITEM"; public string Title { get; set; } = "Default"; }
    public sealed class ProjectDto { public string? ProjectId { get; set; } public string Code { get; set; } = "ITEM"; public string Title { get; set; } = "Default"; }
    public sealed class CompanyDto { public string? CompanyId { get; set; } public string Code { get; set; } = "ITEM"; public string Title { get; set; } = "Default"; }

    private static async Task<IResult> HandleNounUpsertAsync(ItemDb db, string t, string u, string? rawId, string code, string title)
    {
        if (string.IsNullOrWhiteSpace(rawId))
        {
            W32Item n = new() { Id = Guid.NewGuid(), TenantId = t, OwnerUserId = u, Code = code, Title = title };
            db.Items.Add(n);
            await db.SaveChangesAsync();
            return Results.Ok(new { isSuccess = true, data = true });
        }

        if (!Guid.TryParse(rawId, out Guid id))
        {
            return Results.BadRequest();
        }

        W32Item? x = await db.Items.FindAsync(id);
        if (x is null)
        {
            return Results.Ok(new { isSuccess = false, message = "Not found." });
        }

        x.Title = title;
        await db.SaveChangesAsync();
        return Results.Ok(new { isSuccess = true, data = true });
    }

    public sealed class ItemStartup
    {
        public void ConfigureServices(IServiceCollection s)
        {
            s.AddRouting();
            s.AddAuthentication("TestHeader").AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>("TestHeader", _ => { });
            s.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            string mode = app.ApplicationServices.GetRequiredService<Mode>().Name;
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(e =>
            {
                static string T(HttpContext c) => c.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                static string U(HttpContext c) => c.User.FindFirst("sub")?.Value ?? string.Empty;
                e.MapGet("/api/v1/profile/me", (HttpContext c) => Results.Ok(new { tenant = T(c) })).RequireAuthorization();

                if (mode == "NOUN_PROJECT")
                {
                    e.MapPost("/api/v1/projects/create-or-update", (HttpContext c, ProjectDto d, ItemDb db) => HandleNounUpsertAsync(db, T(c), U(c), d.ProjectId, d.Code, d.Title)).RequireAuthorization();
                    return;
                }

                if (mode == "NOUN_COMPANY")
                {
                    e.MapPost("/api/v1/companies/create-or-update", (HttpContext c, CompanyDto d, ItemDb db) => HandleNounUpsertAsync(db, T(c), U(c), d.CompanyId, d.Code, d.Title)).RequireAuthorization();
                    return;
                }

                if (mode is "UPSERT_SAFE" or "UPSERT_VULN" or "SAVE_VULN")
                {
                    string route = mode == "SAVE_VULN" ? "/api/v1/items/save" : "/api/v1/items/create-or-update";
                    e.MapPost(route, async (HttpContext c, ItemDto d, ItemDb db) =>
                    {
                        if (string.IsNullOrWhiteSpace(d.ItemId))
                        {
                            db.Items.Add(new W32Item { Id = Guid.NewGuid(), TenantId = T(c), OwnerUserId = U(c), Code = d.Code, Title = d.Title });
                            await db.SaveChangesAsync();
                            return Results.Ok(new { isSuccess = true, data = true });
                        }

                        if (!Guid.TryParse(d.ItemId, out Guid id))
                        {
                            return Results.BadRequest();
                        }

                        W32Item? x = await db.Items.FindAsync(id);
                        if (x is null)
                        {
                            return Results.Ok(new { isSuccess = false, message = "Item not found." });
                        }

                        if (mode == "UPSERT_SAFE" && x.TenantId != T(c))
                        {
                            return Results.Ok(new { isSuccess = false, message = "You cannot edit data that does not belong to you." });
                        }

                        x.Title = d.Title;
                        await db.SaveChangesAsync();
                        return Results.Ok(new { isSuccess = true, data = true });
                    }).RequireAuthorization();
                    return;
                }

                e.MapPost("/api/v1/items", async (HttpContext c, ItemDto d, ItemDb db) =>
                {
                    W32Item x = new() { Id = Guid.NewGuid(), TenantId = T(c), OwnerUserId = U(c), Code = d.Code, Title = d.Title };
                    db.Items.Add(x);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = x.Id, title = x.Title });
                }).RequireAuthorization();

                e.MapPut("/api/v1/items/{id:guid}", async (Guid id, HttpContext c, ItemDto d, ItemDb db) =>
                {
                    W32Item? x = await db.Items.FindAsync(id);
                    if (x is null)
                    {
                        return Results.NotFound();
                    }

                    if (mode != "VULN" && x.TenantId != T(c))
                    {
                        if (mode.StartsWith("SAFE_COUNTER", StringComparison.Ordinal))
                        {
                            x.DeniedAttempts++;
                            await db.SaveChangesAsync();
                        }

                        return mode == "SAFE_COUNTER_OK200"
                            ? Results.Ok(new { isSuccess = false, message = "You cannot edit data that does not belong to you." })
                            : Results.StatusCode(403);
                    }

                    x.Title = d.Title;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = x.Id, title = x.Title });
                }).RequireAuthorization();
            });
        }
    }

    public sealed record Tier3DbPool(SqliteConnection ConnA, SqliteConnection ConnB);
    public sealed class Tier3TenantAccessor { public string? TenantId { get; set; } }
    public sealed class Tier3Workspace { public Guid Id { get; set; } public string Name { get; set; } = string.Empty; }
    public sealed class Tier3WorkspaceDb(DbContextOptions<Tier3WorkspaceDb> o) : DbContext(o)
    {
        public DbSet<Tier3Workspace> Workspaces => Set<Tier3Workspace>();
        protected override void OnModelCreating(ModelBuilder b) => b.Entity<Tier3Workspace>().ToTable("workspaces").HasKey(x => x.Id);
    }

    public sealed class CreateWorkspaceDto { public Guid? Id { get; set; } public string Name { get; set; } = "WS"; }

    public sealed class Tier3WorkspaceStartup
    {
        public void ConfigureServices(IServiceCollection s)
        {
            s.AddRouting();
            s.AddAuthentication("TestHeader").AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>("TestHeader", _ => { });
            s.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.Use(async (ctx, next) =>
            {
                Tier3TenantAccessor acc = ctx.RequestServices.GetRequiredService<Tier3TenantAccessor>();
                acc.TenantId = ctx.User.FindFirst("tenant_id")?.Value ?? TenantA;
                await next();
            });
            app.UseEndpoints(e =>
            {
                e.MapGet("/api/v1/workspaces", async (Tier3WorkspaceDb db) =>
                {
                    List<Tier3Workspace> rows = await db.Workspaces.AsNoTracking().ToListAsync();
                    return Results.Ok(new { items = rows.Select(r => new { id = r.Id, name = r.Name }) });
                }).RequireAuthorization();

                e.MapPost("/api/v1/workspaces", async (CreateWorkspaceDto d, Tier3WorkspaceDb db) =>
                {
                    Guid id = d.Id is { } provided && provided != Guid.Empty ? provided : Guid.NewGuid();
                    Tier3Workspace? existing = await db.Workspaces.FindAsync(id);
                    if (existing is null)
                    {
                        existing = new Tier3Workspace { Id = id, Name = d.Name };
                        db.Workspaces.Add(existing);
                        await db.SaveChangesAsync();
                    }

                    return Results.Ok(new { id = existing.Id, name = existing.Name });
                }).RequireAuthorization();
            });
        }
    }

    public sealed class W32User { public int Id { get; set; } public string Locale { get; set; } = string.Empty; public string LoginHandle { get; set; } = string.Empty; }
    public sealed class W32Role { public int Id { get; set; } public string Name { get; set; } = string.Empty; }
    public sealed class W32UserRole { public int Id { get; set; } public int UserId { get; set; } public int RoleId { get; set; } }
    public sealed class W32Feature { public int Id { get; set; } public string Code { get; set; } = string.Empty; }
    public sealed class W32RoleFeature { public int Id { get; set; } public int RoleId { get; set; } public int FeatureId { get; set; } }
    public sealed class RoleDb(DbContextOptions<RoleDb> o) : DbContext(o)
    {
        public DbSet<W32User> Users => Set<W32User>();
        public DbSet<W32Role> Roles => Set<W32Role>();
        public DbSet<W32UserRole> UserRoles => Set<W32UserRole>();
        public DbSet<W32Feature> Features => Set<W32Feature>();
        public DbSet<W32RoleFeature> RoleFeatures => Set<W32RoleFeature>();
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<W32User>().ToTable("users");
            b.Entity<W32Role>().ToTable("roles");
            b.Entity<W32UserRole>().ToTable("user_roles");
            b.Entity<W32Feature>().ToTable("features");
            b.Entity<W32RoleFeature>().ToTable("role_features");
        }
    }

    public sealed class AssignStringDto { public List<string> FeatureIds { get; set; } = []; }
    public sealed class AssignIntDto { public List<int> FeatureIds { get; set; } = []; }

    public sealed class RoleStartup
    {
        public void ConfigureServices(IServiceCollection s)
        {
            s.AddRouting();
            s.AddAuthentication("CustomJwt").AddScheme<AuthenticationSchemeOptions, CustomJwtAuthHandler>("CustomJwt", _ => { });
            s.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            string mode = app.ApplicationServices.GetRequiredService<Mode>().Name;
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();

            static async Task<bool> HasAccessAsync(HttpContext c, RoleDb db)
            {
                string a = c.User.FindFirst("x_actor_77c1")?.Value ?? string.Empty;
                W32User? u = int.TryParse(a, out int id)
                    ? await db.Users.FindAsync(id)
                    : await db.Users.FirstOrDefaultAsync(x => x.LoginHandle == a);
                if (u is null)
                {
                    return false;
                }

                List<int> roles = await db.UserRoles.Where(x => x.UserId == u.Id).Select(x => x.RoleId).ToListAsync();
                return await db.RoleFeatures.AnyAsync(x => roles.Contains(x.RoleId) && x.FeatureId == 701);
            }

            app.UseEndpoints(e =>
            {
                e.MapGet("/api/v1/profile/me", (HttpContext c) => Results.Ok(new { me = c.User.FindFirst("x_actor_77c1")?.Value })).RequireAuthorization();
                e.MapGet("/api/v1/vault/export", async (HttpContext c, RoleDb db) =>
                    await HasAccessAsync(c, db) ? Results.Ok(new { secret = "VAULT", count = 42 }) : Results.StatusCode(403)).RequireAuthorization();

                if (mode == "LIST_INT_DTO")
                {
                    e.MapPost("/api/v1/roles/{roleId:int}/features", async (int roleId, HttpContext c, AssignIntDto d, RoleDb db) =>
                    {
                        foreach (int f in d.FeatureIds)
                        {
                            if (!await db.RoleFeatures.AnyAsync(x => x.RoleId == roleId && x.FeatureId == f))
                            {
                                db.RoleFeatures.Add(new W32RoleFeature { RoleId = roleId, FeatureId = f });
                            }
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new { isSuccess = true, data = true });
                    }).RequireAuthorization();
                }
                else
                {
                    e.MapPost("/api/v1/roles/{roleId:int}/features", async (int roleId, HttpContext c, AssignStringDto d, RoleDb db) =>
                    {
                        if (mode == "SAFE" && !await HasAccessAsync(c, db))
                        {
                            return Results.StatusCode(403);
                        }

                        foreach (int f in d.FeatureIds.Select(int.Parse))
                        {
                            if (!await db.RoleFeatures.AnyAsync(x => x.RoleId == roleId && x.FeatureId == f))
                            {
                                db.RoleFeatures.Add(new W32RoleFeature { RoleId = roleId, FeatureId = f });
                            }
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new { isSuccess = true, data = true });
                    }).RequireAuthorization();
                }
            });
        }
    }

    private sealed class HeaderTestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Tenant", out var tVals) || string.IsNullOrWhiteSpace(tVals))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string user = Request.Headers.TryGetValue("X-Test-User", out var uVals) && !string.IsNullOrWhiteSpace(uVals)
                ? uVals.ToString()
                : OwnerUserId.ToString("D");
            ClaimsIdentity id = new(
                [new Claim("tenant_id", tVals.ToString()), new Claim("sub", user)],
                Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), Scheme.Name)));
        }
    }

    private sealed class CustomJwtAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? authHeader = Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            try
            {
                JwtSecurityTokenHandler handler = new();
                ClaimsPrincipal principal = handler.ValidateToken(
                    authHeader["Bearer ".Length..].Trim(),
                    new TokenValidationParameters
                    {
                        ValidateIssuer = false,
                        ValidateAudience = false,
                        ValidateLifetime = true,
                        IssuerSigningKey = SigningKey
                    },
                    out _);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "CustomJwtAuthHandler rejected token: {Message}", ex.Message);
                return Task.FromResult(AuthenticateResult.Fail(ex));
            }
        }
    }
}
