using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Wave 3.6 regression tests covering:
/// 1. GAP 132-1: Non-framework pinned assembly version drift is elevated into <c>Coverage.FidelityViolations</c>
///    as a scan-quality failure (not Info) and emitted in SARIF.
/// 2. Item 3 (132): Primary keys (<c>EfModelUserTable:&lt;Table&gt;.&lt;PrimaryKey&gt;</c> or shared-PK FKs) are NEVER
///    accepted as row-scope evidence for Law2 / same-tenant <c>MSEC303</c> Critical; configuration tables with
///    <c>UserName</c>/<c>Email</c> in an Identity app are never misclassified as user tables, and unscoped reads
///    return <c>NotEvaluated: SharedOrUnscopedRow</c>.
/// </summary>
public sealed class Aspect3Wave36FidelityAndScopeProofTests
{
    private sealed class Wave36AppUser : IdentityUser<int>;

    private sealed class Wave36SmtpConfig
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
    }

    private sealed class Wave36SharedPkProfile
    {
        public int Id { get; set; }
        public string Theme { get; set; } = string.Empty;
        public Wave36AppUser? User { get; set; }
    }

    private sealed class Wave36UserNote
    {
        public int Id { get; set; }
        public int OwnerUserId { get; set; }
        public string SecretBody { get; set; } = string.Empty;
        public Wave36AppUser? OwnerUser { get; set; }
    }

    private sealed class Wave36DbContext(DbContextOptions<Wave36DbContext> options) : DbContext(options)
    {
        public DbSet<Wave36AppUser> Users => Set<Wave36AppUser>();
        public DbSet<Wave36SmtpConfig> SmtpConfigs => Set<Wave36SmtpConfig>();
        public DbSet<Wave36SharedPkProfile> SharedPkProfiles => Set<Wave36SharedPkProfile>();
        public DbSet<Wave36UserNote> UserNotes => Set<Wave36UserNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Wave36AppUser>().ToTable("AspNetUsers").HasKey(x => x.Id);
            modelBuilder.Entity<Wave36SmtpConfig>().ToTable("SmtpConfigs").HasKey(x => x.Id);

            // Shared-PK 1:1 FK (FK column == PK column Id)
            modelBuilder.Entity<Wave36SharedPkProfile>().ToTable("SharedPkProfiles").HasKey(x => x.Id);
            modelBuilder.Entity<Wave36SharedPkProfile>()
                .HasOne(x => x.User)
                .WithOne()
                .HasForeignKey<Wave36SharedPkProfile>(x => x.Id);

            // Genuine non-PK FK to user table
            modelBuilder.Entity<Wave36UserNote>().ToTable("UserNotes").HasKey(x => x.Id);
            modelBuilder.Entity<Wave36UserNote>()
                .HasOne(x => x.OwnerUser)
                .WithMany()
                .HasForeignKey(x => x.OwnerUserId);
        }
    }

    [Fact]
    public void Item3_ConfigTableWithUserNameAndEmailInIdentityApp_IsNotTaggedAsUserTable_AndLaw2ReturnsSharedOrUnscopedRow()
    {
        ServiceCollection services = new();
        services.AddDbContext<Wave36DbContext>(o => o.UseSqlite("Data Source=:memory:"));
        using ServiceProvider sp = services.BuildServiceProvider();

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);
        TableUserOwnershipInfo? smtpInfo = resolver.GetTableOwnership("SmtpConfigs");
        smtpInfo.Should().NotBeNull();
        smtpInfo!.IsUserTable.Should().BeFalse(
            "a configuration table with UserName+Email in an Identity app must not be misclassified as IsUserTable");
        smtpInfo.IsUnownedInModel.Should().BeTrue();

        FlowEntityRowSnapshot configSnapshot = new(
            Found: true,
            ObservationSource: "EfCoreSql",
            TableName: "SmtpConfigs",
            EntityTypeName: nameof(Wave36SmtpConfig),
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["UserName"] = "smtp-relay",
                ["Email"] = "noreply@example.com",
                ["Host"] = "smtp.internal"
            },
            TableRowCount: 1);

        string responseBody = """{"id":1,"userName":"smtp-relay","email":"noreply@example.com","host":"smtp.internal"}""";
        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: responseBody,
            ownerSnapshot: configSnapshot,
            targetEntityId: "1",
            attackerTenantId: "TENANT-A",
            attackerUserId: "2",
            victimTenantId: "TENANT-A",
            victimUserId: "1",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: true,
            entityOwnershipResolver: resolver);

        result.Verdict.Should().Be("NotEvaluated",
            "reading a configuration row with no non-PK user/tenant FK must never be a Law2 Critical");
        result.Reason.Should().Be("SharedOrUnscopedRow");
        result.Evidence.Should().NotContain("EfModelUserTable");
    }

    [Fact]
    public void Item3_PrimaryKeyAndSharedPkFk_AreNeverScopeEvidence_WhileNonPkFkChainStillProvesLaw2Critical()
    {
        ServiceCollection services = new();
        services.AddDbContext<Wave36DbContext>(o => o.UseSqlite("Data Source=:memory:"));
        using ServiceProvider sp = services.BuildServiceProvider();

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);

        // 1. User table row (HopCount == 0, EfModelUserTable:<Table>.<PrimaryKey>) is NOT valid FK-chain scope evidence.
        EntityRowOwnerResolution userTableRes = resolver.ResolveRowOwnerFromSnapshot(
            "AspNetUsers",
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["Id"] = "1" },
            rowKey: "1");
        userTableRes.ResolutionPath.Should().StartWith("EfModelUserTable:");
        resolver.IsValidNonPkScopeFkResolution("AspNetUsers", userTableRes).Should().BeFalse(
            "a row's own primary key (EfModelUserTable:<Table>.<PK>) is never FK-chain scope evidence");

        // Also test the exact cross-tenant (non-same-tenant) Law2 branch with EfModelUserTable: must NOT emit FkChain:EfModelUserTable!
        FlowEntityRowSnapshot userRowSnap = new(
            Found: true,
            ObservationSource: "EfCoreSql",
            TableName: "AspNetUsers",
            EntityTypeName: nameof(Wave36AppUser),
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["UserName"] = "admin-user",
                ["Email"] = "admin@example.com"
            },
            TableRowCount: 2);

        FlowLawEvaluationResult userPkOnlyVerdict = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"id":1,"userName":"admin-user","email":"admin@example.com"}""",
            ownerSnapshot: userRowSnap,
            targetEntityId: "1",
            attackerTenantId: null,
            attackerUserId: "2",
            victimTenantId: null,
            victimUserId: "1",
            isSingleTenantProfile: true,
            isSameTenantCheck: false,
            endpointDeclaresAuthOrOwnershipScope: true,
            entityOwnershipResolver: resolver);

        userPkOnlyVerdict.Verdict.Should().Be("NotEvaluated",
            "when only a primary key exists (no non-PK owner or tenant column), Law2 must return NotEvaluated: SharedOrUnscopedRow");
        userPkOnlyVerdict.Reason.Should().Be("SharedOrUnscopedRow");
        userPkOnlyVerdict.Evidence.Should().NotContain("FkChain:EfModelUserTable");

        // 2. Shared-PK 1:1 FK (Id -> AspNetUsers.Id) MUST NOT start an ownership FK chain.
        TableUserOwnershipInfo? sharedPkInfo = resolver.GetTableOwnership("SharedPkProfiles");
        sharedPkInfo.Should().NotBeNull();
        sharedPkInfo!.DirectUserFkColumns.Should().BeEmpty(
            "an FK chain must start at a non-PK column of the row");
        sharedPkInfo.OwnershipChainToUser.Should().BeEmpty();

        FlowEntityRowSnapshot sharedPkSnap = new(
            Found: true,
            ObservationSource: "EfCoreSql",
            TableName: "SharedPkProfiles",
            EntityTypeName: nameof(Wave36SharedPkProfile),
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["Theme"] = "dark-ocean-theme"
            },
            TableRowCount: 2);

        FlowLawEvaluationResult sharedPkVerdict = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"id":1,"theme":"dark-ocean-theme"}""",
            ownerSnapshot: sharedPkSnap,
            targetEntityId: "1",
            attackerTenantId: "TENANT-A",
            attackerUserId: "2",
            victimTenantId: "TENANT-A",
            victimUserId: "1",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: true,
            entityOwnershipResolver: resolver);

        sharedPkVerdict.Verdict.Should().Be("NotEvaluated");
        sharedPkVerdict.Reason.Should().Be("SharedOrUnscopedRow");

        // 3. Genuine non-PK FK (OwnerUserId -> AspNetUsers.Id) STILL proves Law2 Critical!
        FlowEntityRowSnapshot noteSnap = new(
            Found: true,
            ObservationSource: "EfCoreSql",
            TableName: "UserNotes",
            EntityTypeName: nameof(Wave36UserNote),
            KeyValue: "42",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "42",
                ["OwnerUserId"] = "1",
                ["SecretBody"] = "confidential-owner-secret-payload"
            },
            TableRowCount: 2);

        EntityRowOwnerResolution noteRes = resolver.ResolveRowOwnerFromSnapshot("UserNotes", noteSnap.ColumnValues, "42");
        resolver.IsValidNonPkScopeFkResolution("UserNotes", noteRes).Should().BeTrue();

        FlowLawEvaluationResult noteVerdict = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"id":42,"ownerUserId":1,"secretBody":"confidential-owner-secret-payload"}""",
            ownerSnapshot: noteSnap,
            targetEntityId: "42",
            attackerTenantId: "TENANT-A",
            attackerUserId: "2",
            victimTenantId: "TENANT-A",
            victimUserId: "1",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: true,
            entityOwnershipResolver: resolver);

        noteVerdict.Verdict.Should().Be("ConfirmedFail");
        noteVerdict.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
    }

    [Fact]
    public void Gap132_1_NonFrameworkPinnedDependencyDrift_ElevatesToCoverageFidelityViolationsAndSarif()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-drift-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string depsPath = Path.Combine(tempDir, "SampleApp.deps.json");
            File.WriteAllText(
                depsPath,
                """
                {
                  "libraries": {
                    "SampleApp/1.0.0": { "type": "project" },
                    "Muonroi.Logging.Abstractions/1.0.0-alpha.15": { "type": "package" },
                    "System.Text.Json/8.0.0": { "type": "package" },
                    "Microsoft.AspNetCore.Authentication.JwtBearer/8.0.0": { "type": "package" }
                  }
                }
                """);

            Dictionary<string, string> loaded = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Muonroi.Logging.Abstractions"] = "1.0.0-alpha.36",
                ["System.Text.Json"] = "8.0.5",
                ["Microsoft.AspNetCore.Authentication.JwtBearer"] = "8.0.10"
            };

            IReadOnlyList<MDependencyVersionDriftRecord> drifts = DependencyVersionDriftDetector.DetectDriftFromDepsJson(depsPath, loaded);
            drifts.Should().ContainSingle();
            drifts[0].PackageOrAssembly.Should().Be("Muonroi.Logging.Abstractions");

            IReadOnlyList<MFidelityViolationRecord> violations = DependencyVersionDriftDetector.ToFidelityViolations(drifts);
            violations.Should().ContainSingle();
            violations[0].Category.Should().Be("DependencyVersionDrift");
            violations[0].Severity.Should().Be("ScanQualityFailure");
            violations[0].AppPinnedVersion.Should().Be("1.0.0-alpha.15");
            violations[0].LoadedVersion.Should().Be("1.0.0-alpha.36");

            MSecurityAuditReport report = new()
            {
                Graph = new MApiSecurityGraph { ApplicationName = "SampleApp" },
                Coverage = new MSecurityCoverageAxisReport
                {
                    DependencyVersionDrift = drifts,
                    FidelityViolations = violations
                }
            };
            report.Coverage.HasFidelityViolations.Should().BeTrue();

            string sarif = new SarifReportWriter().Serialize(report);
            using JsonDocument sarifDoc = JsonDocument.Parse(sarif);
            JsonElement props = sarifDoc.RootElement
                .GetProperty("runs")[0]
                .GetProperty("properties");
            props.GetProperty("hasFidelityViolations").GetBoolean().Should().BeTrue();
            props.GetProperty("fidelityViolations").GetArrayLength().Should().Be(1);
            props.GetProperty("fidelityViolations")[0].GetProperty("Severity").GetString().Should().Be("ScanQualityFailure");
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
