using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 2 — Step 2 OSS tests covering:
/// 1. EF Core IModel owner resolver (hops 0..4, RBAC tables, unowned catalog tables).
/// 2. Same-tenant gate rejecting unowned catalog tables with integer=1 columns (SiteTheme),
///    attacker-owned target rows (auth-keys/dashboard id=4), and caller-ownership OR shared-visibility SQL branches.
/// 3. FlowDataStateOracle empty-answer Pass requiring verified non-empty owner data (BACKLOG.md).
/// 4. Public HTML SPA fallback routes and controller-level [AllowAnonymous] detection (MSEC001).
/// </summary>
public sealed class Aspect2Step2OwnerResolverAndPrecisionTests
{
    [Fact]
    public async Task OwnerResolver_DiscoversUserEntity_DirectFk_MultiHopFk_RbacTables_AndUnownedCatalogTables_FromEfModel()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);

        resolver.HasModelMetadata.Should().BeTrue();
        resolver.HasDiscoveredUserTables.Should().BeTrue();
        resolver.UserTableNames.Should().Contain(t => t.Equals("Step2Users", StringComparison.OrdinalIgnoreCase));
        resolver.RbacTableNames.Should().Contain(t => t.Equals("Step2Roles", StringComparison.OrdinalIgnoreCase));
        resolver.RbacTableNames.Should().Contain(t => t.Equals("Step2UserRoles", StringComparison.OrdinalIgnoreCase));

        // Unowned catalog table (SiteThemes has Provider=1, IsDefault=1, zero FK to Step2Users).
        resolver.IsMappedWithoutUserOwner("Step2SiteThemes").Should().BeTrue();
        EntityRowOwnerResolution themeOwner = resolver.ResolveRowOwnerFromSnapshot(
            "Step2SiteThemes",
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["Provider"] = "1",
                ["IsDefault"] = "1",
                ["Name"] = "Dark"
            },
            rowKey: "1");
        themeOwner.Kind.Should().Be(EntityRowOwnerKind.UnownedOrShared);
        themeOwner.OwnerUserId.Should().BeNull();

        // Hop 1 direct FK (Step2AuthKeys.AppUserId -> Step2Users.Id).
        EntityRowOwnerResolution key4Owner = await resolver.ResolveRowOwnerFromDatabaseAsync(
            factory.Services, "Step2AuthKeys", "4");
        key4Owner.Kind.Should().Be(EntityRowOwnerKind.UserOwned);
        key4Owner.HopCount.Should().Be(1);
        key4Owner.OwnerUserId.Should().Be("2");

        // Hop 2 multi-hop FK (Step2BookmarkNotes -> Step2Bookmarks -> Step2Users).
        EntityRowOwnerResolution noteOwner = await resolver.ResolveRowOwnerFromDatabaseAsync(
            factory.Services, "Step2BookmarkNotes", "100");
        noteOwner.Kind.Should().Be(EntityRowOwnerKind.UserOwned);
        noteOwner.HopCount.Should().Be(2);
        noteOwner.OwnerUserId.Should().Be("1");
    }

    [Fact]
    public async Task SameTenantGate_UnownedCatalogWithInteger1Column_NeverEmitsCritical_ReturnsTableHasNoUserOwner()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);
        FlowEntityRowSnapshot themeSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Step2SiteThemes",
            EntityTypeName: nameof(Step2SiteTheme),
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["Provider"] = "1",
                ["IsDefault"] = "1",
                ["Name"] = "Dark"
            });

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":1,"name":"Dark","provider":1,"isDefault":true}]""",
            ownerSnapshot: themeSnapshot,
            targetEntityId: "1",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            entityOwnershipResolver: resolver);

        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("TableHasNoUserOwner");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
    }

    [Fact]
    public async Task SameTenantGate_TargetRowOwnedByAttacker_NeverEmitsCritical_ReturnsTargetRowOwnedByAttacker()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);
        FlowEntityRowSnapshot attackerOwnKeySnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Step2AuthKeys",
            EntityTypeName: nameof(Step2AuthKey),
            KeyValue: "4",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "4",
                ["AppUserId"] = "2",
                ["KeyValue"] = "key-of-user-2"
            });

        List<ObservedUserOwnershipFilterProof> sqlFilters =
        [
            new ObservedUserOwnershipFilterProof(
                "Step2AuthKeys",
                "AppUserId",
                "SELECT * FROM Step2AuthKeys WHERE AppUserId = @p0")
        ];

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":4,"keyValue":"key-of-user-2"}]""",
            ownerSnapshot: attackerOwnKeySnapshot,
            targetEntityId: "4",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            appProvenUserFilters: sqlFilters,
            entityOwnershipResolver: resolver);

        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("TargetRowOwnedByAttacker");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
    }

    [Fact]
    public async Task SameTenantGate_CallerOwnershipFilterWithOrSharedBranch_ReturnsNotEvaluated_WhileUnfilteredLeakStillFailsCritical()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);
        FlowEntityRowSnapshot victimSharedRuleSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Step2RemapRules",
            EntityTypeName: nameof(Step2RemapRule),
            KeyValue: "2",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "2",
                ["AppUserId"] = "1",
                ["IsGlobal"] = "1",
                ["SeriesName"] = "SharedSeries"
            });

        // Case 1: App SQL explicitly filters by AppUserId = 2 (attacker) OR IsGlobal = 1 -> shared-visibility branch.
        SqlStatementEvidenceRecord sharedSelect = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates:
            [
                new SqlWherePredicateTerm("AppUserId", "=", "2", false),
                new SqlWherePredicateTerm("IsGlobal", "=", "1", false)
            ],
            ReferencedIds: [],
            HasTenantPredicate: false,
            HasOwnerPredicate: true,
            IsScalarAggregateQuery: false,
            RowsReturned: 2,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\", \"r\".\"SeriesName\" FROM \"Step2RemapRules\" AS \"r\" WHERE \"r\".\"AppUserId\" = @__userId_0 OR \"r\".\"IsGlobal\" = 1",
            IsProbeAttributed: true);

        FlowLawEvaluationResult sharedResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":2,"seriesName":"SharedSeries"}]""",
            ownerSnapshot: victimSharedRuleSnapshot,
            targetEntityId: "2",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [sharedSelect]);

        sharedResult.Verdict.Should().Be("NotEvaluated");
        sharedResult.Reason.Should().Be("CallerOwnershipFilterWithSharedVisibilityBranch");

        // Case 2: True IDOR — unfiltered SELECT returning user 1's private row to user 2 -> STILL Critical!
        SqlStatementEvidenceRecord leakySelect = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates: [],
            ReferencedIds: [],
            HasTenantPredicate: false,
            HasOwnerPredicate: false,
            IsScalarAggregateQuery: false,
            RowsReturned: 2,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\", \"r\".\"SeriesName\" FROM \"Step2RemapRules\" AS \"r\"",
            IsProbeAttributed: true);

        FlowLawEvaluationResult leakyResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":2,"seriesName":"SharedSeries"}]""",
            ownerSnapshot: victimSharedRuleSnapshot,
            targetEntityId: "2",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [leakySelect]);

        leakyResult.Verdict.Should().Be("ConfirmedFail");
        leakyResult.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
    }

    [Fact]
    public void FlowDataStateOracle_EmptyAnswer_ReturnsPassOnlyWhenOwnerHasData_OtherwiseNotEvaluated()
    {
        FlowEntityRowSnapshot ownerSnap = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Workspaces",
            EntityTypeName: "Workspace",
            KeyValue: "ws-001",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "ws-001",
                ["TenantId"] = "tenant-a",
                ["Name"] = "Port A"
            });

        // 1. Owner response empty (false) -> NotEvaluated (never false Pass!).
        FlowLawEvaluationResult ownerEmpty = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":{"items":[],"totalCount":0}}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "ws-001",
            isIdScopedRead: true,
            ownerResponseHadData: false,
            requireOwnerNonEmptyForEmptyPass: true);

        ownerEmpty.Verdict.Should().Be("NotEvaluated");
        ownerEmpty.Reason.Should().Be("OwnerResponseEmptyOrUnverified");

        // 2. Owner response unverified (null) with requireOwnerNonEmptyForEmptyPass=true -> NotEvaluated.
        FlowLawEvaluationResult ownerUnverified = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":null}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "ws-001",
            isIdScopedRead: true,
            ownerResponseHadData: null,
            requireOwnerNonEmptyForEmptyPass: true);

        ownerUnverified.Verdict.Should().Be("NotEvaluated");
        ownerUnverified.Reason.Should().Be("OwnerResponseEmptyOrUnverified");

        // 3. Owner response verified non-empty (true) -> Pass!
        FlowLawEvaluationResult ownerHasData = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":{"items":[],"totalCount":0}}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "ws-001",
            isIdScopedRead: true,
            ownerResponseHadData: true,
            requireOwnerNonEmptyForEmptyPass: true);

        ownerHasData.Verdict.Should().Be("Pass");
        ownerHasData.Reason.Should().Be("EmptyPaginatedOrTrivialPayload");
    }

    [Fact]
    public async Task PublicHtmlSpaFallback_AndLogoutRedirect_ProduceZeroMsec001Critical()
    {
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            EnableBehavioralAuthVerification = true,
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2SpaFallbackAppStartup> factory = new(options);
        SecurityAuditOrchestrator orchestrator = new();

        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

        report.Findings.Should().NotContain(
            f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase)
                 && f.Severity == MSecuritySeverity.Critical
                 && (f.EndpointId.Contains("nonfile", StringComparison.OrdinalIgnoreCase)
                     || f.EndpointId.Contains("/Oidc/logout", StringComparison.OrdinalIgnoreCase)),
            "SPA fallback and redirect-to-start-page HTML endpoints must never emit MSEC001 Critical");
    }

    private static async Task SeedStep2DbAsync(MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        Step2OwnerDbContext db = scope.ServiceProvider.GetRequiredService<Step2OwnerDbContext>();
        await db.Database.EnsureCreatedAsync();
        if (!await db.Users.AnyAsync())
        {
            db.Users.AddRange(
                new Step2AppUser { Id = 1, UserName = "user-a", NormalizedUserName = "USER-A", Email = "a@local" },
                new Step2AppUser { Id = 2, UserName = "user-b", NormalizedUserName = "USER-B", Email = "b@local" });
            db.Roles.Add(new Step2AppRole { Id = 10, Name = "Admin", NormalizedName = "ADMIN" });
            db.UserRoles.Add(new IdentityUserRole<int> { UserId = 1, RoleId = 10 });
            db.SiteThemes.Add(new Step2SiteTheme { Id = 1, Name = "Dark", Provider = 1, IsDefault = true });
            db.AuthKeys.AddRange(
                new Step2AuthKey { Id = 1, AppUserId = 1, KeyValue = "key-a" },
                new Step2AuthKey { Id = 4, AppUserId = 2, KeyValue = "key-b" });
            db.Bookmarks.Add(new Step2Bookmark { Id = 10, AppUserId = 1, Title = "Ch1" });
            db.BookmarkNotes.Add(new Step2BookmarkNote { Id = 100, BookmarkId = 10, Text = "Private Note" });
            db.RemapRules.Add(new Step2RemapRule { Id = 2, AppUserId = 1, IsGlobal = true, SeriesName = "SharedSeries" });
            await db.SaveChangesAsync();
        }
    }

    public sealed class Step2AppUser : IdentityUser<int> { }
    public sealed class Step2AppRole : IdentityRole<int> { }

    public sealed class Step2SiteTheme
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Provider { get; set; }
        public bool IsDefault { get; set; }
    }

    public sealed class Step2AuthKey
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public string KeyValue { get; set; } = string.Empty;
        public Step2AppUser? AppUser { get; set; }
    }

    public sealed class Step2Bookmark
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public string Title { get; set; } = string.Empty;
        public Step2AppUser? AppUser { get; set; }
    }

    public sealed class Step2BookmarkNote
    {
        public int Id { get; set; }
        public int BookmarkId { get; set; }
        public string Text { get; set; } = string.Empty;
        public Step2Bookmark? Bookmark { get; set; }
    }

    public sealed class Step2RemapRule
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public bool IsGlobal { get; set; }
        public string SeriesName { get; set; } = string.Empty;
        public Step2AppUser? AppUser { get; set; }
    }

    public sealed class Step2OwnerDbContext(DbContextOptions<Step2OwnerDbContext> options) : DbContext(options)
    {
        public DbSet<Step2AppUser> Users => Set<Step2AppUser>();
        public DbSet<Step2AppRole> Roles => Set<Step2AppRole>();
        public DbSet<IdentityUserRole<int>> UserRoles => Set<IdentityUserRole<int>>();
        public DbSet<Step2SiteTheme> SiteThemes => Set<Step2SiteTheme>();
        public DbSet<Step2AuthKey> AuthKeys => Set<Step2AuthKey>();
        public DbSet<Step2Bookmark> Bookmarks => Set<Step2Bookmark>();
        public DbSet<Step2BookmarkNote> BookmarkNotes => Set<Step2BookmarkNote>();
        public DbSet<Step2RemapRule> RemapRules => Set<Step2RemapRule>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step2AppUser>().ToTable("Step2Users").HasKey(x => x.Id);
            modelBuilder.Entity<Step2AppRole>().ToTable("Step2Roles").HasKey(x => x.Id);
            modelBuilder.Entity<IdentityUserRole<int>>().ToTable("Step2UserRoles").HasKey(x => new { x.UserId, x.RoleId });
            modelBuilder.Entity<Step2SiteTheme>().ToTable("Step2SiteThemes").HasKey(x => x.Id);
            modelBuilder.Entity<Step2AuthKey>(b =>
            {
                b.ToTable("Step2AuthKeys").HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
            modelBuilder.Entity<Step2Bookmark>(b =>
            {
                b.ToTable("Step2Bookmarks").HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
            modelBuilder.Entity<Step2BookmarkNote>(b =>
            {
                b.ToTable("Step2BookmarkNotes").HasKey(x => x.Id);
                b.HasOne(x => x.Bookmark).WithMany().HasForeignKey(x => x.BookmarkId);
            });
            modelBuilder.Entity<Step2RemapRule>(b =>
            {
                b.ToTable("Step2RemapRules").HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
        }
    }

    public sealed class Step2OwnerModelAppStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
            services.AddDbContext<Step2OwnerDbContext>(opts => opts.UseSqlite("DataSource=:memory:"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/health", () => Results.Ok(new { ok = true }));
            });
        }
    }

    public sealed class Step2SpaFallbackAppStartup
    {
        private const string SpaHtml = "<!doctype html><html><head><base href=\"/\"></head><body></body></html>";

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/", () => Results.Content(SpaHtml, "text/html"));
                endpoints.MapGet("/Oidc/logout", () => Results.Content(SpaHtml, "text/html"));
                endpoints.MapGet("/{*path:nonfile}", () => Results.Content(SpaHtml, "text/html"));
            });
        }
    }
}
