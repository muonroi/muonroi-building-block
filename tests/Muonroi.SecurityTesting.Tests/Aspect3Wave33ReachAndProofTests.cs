using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 3 Wave 3.3 OSS regression tests covering:
/// 1. 5a (P0 Proof): Law2 / MSEC303 adaptive walk MUST NOT emit Critical on shared/unscoped rows
///    without owner or tenant scope columns (<c>NotEvaluated: SharedOrUnscopedRow</c>); owned rows
///    read by an out-of-audience reader MUST still emit <c>ConfirmedFail</c> with <c>RowScopeColumns</c>.
/// 2. B-4 (Workstream B): Whitebox IL constraint extraction (<c>Length ==/!= N</c>, <c>char.IsAsciiDigit</c>,
///    <c>DateTime.TryParseExact</c>, static <c>Regex</c>, <c>Enum.IsDefined</c>).
/// 3. GAP 112-2: DB role-catalog peer discovery across both <c>UserRoles</c> and direct <c>Users.RoleId</c> FK
///    with CLR-typed parameters.
/// 4. GAP 118-1: Scan-time <c>DependencyVersionDrift</c> detection comparing <c>.deps.json</c> against loaded assemblies.
/// </summary>
public sealed class Aspect3Wave33ReachAndProofTests
{
    // =========================================================================
    // 5a: Shared/Unscoped Configuration Row MUST NOT emit Critical
    // =========================================================================

    [Fact]
    public void Proof5a_SharedConfigurationRow_NoOwnerOrTenantColumns_ReturnsSharedOrUnscopedRowNotCritical()
    {
        FlowEntityRowSnapshot sharedRowSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Settings",
            EntityTypeName: "Setting",
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["SiteName"] = "Portal",
                ["Theme"] = "Default"
            },
            HasDbTenantScopePath: false,
            TenantScopeEvaluatedFromModel: true);

        SameTenantGateDecision gate = CrossTenantVerdictGate.EvaluateSameTenant(
            CrossTenantOperationKind.Read,
            ownerSnapshot: sharedRowSnapshot,
            endpointDeclaresAuthOrOwnershipScope: true,
            victimUserId: "user-owner",
            attackerUserId: "user-lowpriv",
            victimTenantId: "tenant-a",
            targetEntityId: "1");

        gate.HasOwnershipOrAuthProof.Should().BeFalse();
        gate.Verdict.Should().Be("NotEvaluated");
        gate.Reason.Should().Be("SharedOrUnscopedRow");

        // Also verify FlowDataStateOracle Law2 evaluation directly refuses to emit ConfirmedFail on a shared row.
        FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: "{\"id\":1,\"siteName\":\"Portal\",\"theme\":\"Default\"}",
            ownerSnapshot: sharedRowSnapshot,
            targetEntityId: "1",
            attackerTenantId: "tenant-a",
            attackerUserId: "user-lowpriv",
            victimTenantId: "tenant-a",
            victimUserId: "user-owner",
            isSingleTenantProfile: true);

        law2.Verdict.Should().Be("NotEvaluated",
            "5a: Law2 MUST NOT emit Critical on a shared configuration row with no owner or tenant scope columns");
        law2.Reason.Should().Be("SharedOrUnscopedRow");
    }

    [Fact]
    public void Proof5a_Control_UserOwnedRowReadByDifferentUser_EmitsConfirmedFailWithRowScopeColumns()
    {
        FlowEntityRowSnapshot ownedRowSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "CustomerInvoices",
            EntityTypeName: "CustomerInvoice",
            KeyValue: "42",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "42",
                ["OwnerUserId"] = "user-owner",
                ["SecretMemo"] = "Invoice-Private-Secret-88421"
            },
            HasDbTenantScopePath: false,
            TenantScopeEvaluatedFromModel: true);

        FlowLawEvaluationResult law2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: "{\"id\":42,\"ownerUserId\":\"user-owner\",\"secretMemo\":\"Invoice-Private-Secret-88421\"}",
            ownerSnapshot: ownedRowSnapshot,
            targetEntityId: "42",
            attackerTenantId: "tenant-a",
            attackerUserId: "user-attacker",
            victimTenantId: "tenant-a",
            victimUserId: "user-owner",
            isSingleTenantProfile: true);

        law2.Verdict.Should().Be("ConfirmedFail");
        law2.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        law2.Evidence.Should().Contain("RowScopeColumns=");
        law2.Evidence.Should().Contain("OwnerUserId=user-owner");
        law2.Evidence.Should().Contain("ReaderUserId=user-attacker");
    }

    // =========================================================================
    // B-4: Whitebox IL Constraint Extraction
    // =========================================================================

    [Fact]
    public void WorkstreamB4_WhiteboxIlExtractor_ExtractsLengthDigitsDateFormatRegexAndEnumFromServiceCode()
    {
        IReadOnlyList<MFieldConstraintDescriptor> extracted = WhiteboxIlConstraintExtractor
            .ExtractConstraintsForDtoType(typeof(Wave33CodeValidatedCitizenDto));

        MFieldConstraintDescriptor? citizenId = extracted.FirstOrDefault(static c =>
            string.Equals(c.FieldPath, nameof(Wave33CodeValidatedCitizenDto.CitizenId), StringComparison.OrdinalIgnoreCase));
        citizenId.Should().NotBeNull("B-4 must extract citizenId.Length != 12 and char.IsAsciiDigit");
        citizenId!.MinLength.Should().Be(12);
        citizenId.MaxLength.Should().Be(12);
        citizenId.DigitsOnly.Should().BeTrue();
        citizenId.RegexPattern.Should().Be(@"^\d{12}$");

        MFieldConstraintDescriptor? birthDate = extracted.FirstOrDefault(static c =>
            string.Equals(c.FieldPath, nameof(Wave33CodeValidatedCitizenDto.BirthDate), StringComparison.OrdinalIgnoreCase));
        birthDate.Should().NotBeNull("B-4 must extract DateTime.TryParseExact format string");
        birthDate!.DateFormat.Should().Be("dd/MM/yyyy");

        MFieldConstraintDescriptor? tier = extracted.FirstOrDefault(static c =>
            string.Equals(c.FieldPath, nameof(Wave33CodeValidatedCitizenDto.Tier), StringComparison.OrdinalIgnoreCase));
        tier.Should().NotBeNull("B-4 must extract Enum.IsDefined allowed values");
        tier!.AllowedValues.Should().Contain(["Standard", "Priority", "Vip"]);

        MFieldConstraintDescriptor? plateCode = extracted.FirstOrDefault(static c =>
            string.Equals(c.FieldPath, nameof(Wave33CodeValidatedCitizenDto.PlateCode), StringComparison.OrdinalIgnoreCase));
        plateCode.Should().NotBeNull("B-4 must extract static readonly Regex pattern");
        plateCode!.RegexPattern.Should().Be(@"^[A-Z]{2}\d{4}$");
    }

    // =========================================================================
    // GAP 112-2: Peer discovery via direct Users.RoleId FK (Guid / int typed)
    // =========================================================================

    [Fact]
    public async Task Gap112_2_TryDiscoverSameTenantPeer_FindsPeerViaDirectUsersRoleIdFkWithGuidColumns()
    {
        await using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        Guid ownerId = Guid.Parse("11111111-1111-4111-8111-111111111101");
        Guid peerWithRightId = Guid.Parse("22222222-2222-4222-8222-222222222202");
        Guid lowPrivId = Guid.Parse("33333333-3333-4333-8333-333333333303");
        Guid crmRoleId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        Guid guestRoleId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

        ServiceCollection services = new();
        services.AddDbContext<DirectRoleUsersDbContext>(opt => opt.UseSqlite(conn));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope seedScope = sp.CreateScope())
        {
            DirectRoleUsersDbContext db = seedScope.ServiceProvider.GetRequiredService<DirectRoleUsersDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new DirectRoleUser { Id = ownerId, TenantId = "tenant-a", RoleId = crmRoleId },
                new DirectRoleUser { Id = peerWithRightId, TenantId = "tenant-a", RoleId = crmRoleId },
                new DirectRoleUser { Id = lowPrivId, TenantId = "tenant-a", RoleId = guestRoleId });
            await db.SaveChangesAsync();
        }

        MApiSecurityEndpointNode ep = new()
        {
            EndpointId = "GET /api/crm/tickets",
            Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/crm/tickets" }
        };

        string? discovered = await CombinatorialFlowMatrixRunner.TryDiscoverSameTenantPeerWithFunctionRightAsync(
            sp,
            ownerId.ToString(),
            lowPrivId.ToString(),
            "tenant-a",
            ep,
            NullLogger.Instance,
            CancellationToken.None,
            excludeDefaultPeer: false);

        discovered.Should().NotBeNullOrWhiteSpace();
        Guid.Parse(discovered!).Should().Be(peerWithRightId);
    }

    // =========================================================================
    // GAP 118-1: DependencyVersionDrift detection against <App>.deps.json
    // =========================================================================

    [Fact]
    public void Gap118_1_DependencyVersionDriftDetector_ReportsDriftedLibraryVersionAndIgnoresMatchedAndFramework()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"deps_drift_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string depsPath = Path.Combine(tempDir, "SampleTargetApp.deps.json");

        try
        {
            File.WriteAllText(
                depsPath,
                """
                {
                  "libraries": {
                    "SampleTargetApp/1.0.0": { "type": "project" },
                    "Muonroi.Auth/1.0.0-alpha.15": { "type": "package" },
                    "Muonroi.Core/1.0.0-alpha.15": { "type": "package" },
                    "Serilog/3.1.1": { "type": "package" },
                    "System.Text.Json/8.0.0": { "type": "package" }
                  }
                }
                """);

            Dictionary<string, string> loaded = new(StringComparer.OrdinalIgnoreCase)
            {
                ["SampleTargetApp"] = "1.0.0",
                ["Muonroi.Auth"] = "1.0.0-alpha.36+abc1234",
                ["Muonroi.Core"] = "1.0.0-alpha.15",
                ["Serilog"] = "3.1.1.0",
                ["System.Text.Json"] = "8.0.5"
            };

            IReadOnlyList<MDependencyVersionDriftRecord> drifts = DependencyVersionDriftDetector
                .DetectDriftFromDepsJson(depsPath, loaded, NullLogger.Instance);

            drifts.Should().ContainSingle(
                "only Muonroi.Auth drifted from alpha.15 to alpha.36; matched packages, project entries, and System.* must not report drift");
            drifts[0].PackageOrAssembly.Should().Be("Muonroi.Auth");
            drifts[0].AppPinnedVersion.Should().Be("1.0.0-alpha.15");
            drifts[0].LoadedVersion.Should().Be("1.0.0-alpha.36");
            drifts[0].DepsJsonPath.Should().Be(depsPath);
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
    // Test Models & Whitebox Validator Fixture
    // =========================================================================

    public enum Wave33DriverTier
    {
        Standard = 1,
        Priority = 2,
        Vip = 3
    }

    public sealed class Wave33CodeValidatedCitizenDto
    {
        public string CitizenId { get; set; } = string.Empty;
        public string BirthDate { get; set; } = string.Empty;
        public string Tier { get; set; } = string.Empty;
        public string PlateCode { get; set; } = string.Empty;
    }

    public sealed class Wave33CodeValidatorService
    {
        private static readonly Regex PlateCodeRegex = new(@"^[A-Z]{2}\d{4}$", RegexOptions.Compiled);

        public static bool Validate(Wave33CodeValidatedCitizenDto dto)
        {
            if (dto.CitizenId is null || dto.CitizenId.Length != 12 || !dto.CitizenId.All(char.IsAsciiDigit))
            {
                return false;
            }

            if (!DateTime.TryParseExact(
                    dto.BirthDate,
                    "dd/MM/yyyy",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out _))
            {
                return false;
            }

            if (!Enum.TryParse<Wave33DriverTier>(dto.Tier, ignoreCase: true, out Wave33DriverTier parsed)
                || !Enum.IsDefined(typeof(Wave33DriverTier), parsed))
            {
                return false;
            }

            if (!PlateCodeRegex.IsMatch(dto.PlateCode ?? string.Empty))
            {
                return false;
            }

            return true;
        }
    }

    private sealed class DirectRoleUser
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public Guid RoleId { get; set; }
    }

    private sealed class DirectRoleUsersDbContext(DbContextOptions<DirectRoleUsersDbContext> options) : DbContext(options)
    {
        public DbSet<DirectRoleUser> Users => Set<DirectRoleUser>();
    }
}
