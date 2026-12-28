using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Frozen Law 2 regression table locking Reviewer probes P1–P10 together with W1, X1, A1/A2 positive-proof DB lookup,
/// DB-driven column uniqueness via SQLite, hyphen-free compact tag fallback,
/// and end-to-end Z1 / Z4 regression tests.
/// </summary>
[Collection("SqlDiagnosticListenerSequential")]
public sealed class Law2FixedRegressionTableTests
{
    private static readonly HashSet<string> OwnIds = new(StringComparer.OrdinalIgnoreCase) { "own-0001" };

    private static readonly HashSet<string> ReviewerTableUniqueColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id",
        "Title",
        "Quantity"
    };

    private static readonly Dictionary<string, string?> StandardVictimColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Id"] = "victim-0001",
        ["TenantId"] = "tenant-a",
        ["OwnerId"] = "user-a",
        ["Title"] = "Offer-k3x9",
        ["Status"] = "Published"
    };

    private static FlowLawEvaluationResult InvokeLaw2ViaReflection(
        string body,
        Dictionary<string, string?> victim,
        string target,
        bool idScoped,
        bool identityOnly,
        IReadOnlySet<string>? tableUniqueColumnNames = null,
        int tableRowCount = 0)
    {
        MethodInfo? method = typeof(FlowDataStateOracle).GetMethod(nameof(FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure));
        method.Should().NotBeNull();

        FlowEntityRowSnapshot snapshot = new(
            true,
            "PeerDbSnapshot",
            "Banners",
            "BannerEntity",
            target,
            victim,
            tableUniqueColumnNames,
            tableRowCount);
        Dictionary<string, object?> args = new()
        {
            ["attackSucceeded"] = true,
            ["attackerResponseBody"] = body,
            ["ownerSnapshot"] = snapshot,
            ["targetEntityId"] = target,
            ["requestQueryOrRouteEcho"] = target,
            ["attackerKnownEntityIds"] = OwnIds,
            ["attackerTenantId"] = "tenant-b",
            ["attackerUserId"] = "user-b",
            ["victimTenantId"] = "tenant-a",
            ["victimUserId"] = "user-a",
            ["isIdScopedRead"] = idScoped,
            ["restrictSnapshotMatchToIdentityOnly"] = identityOnly
        };

        object?[] values = method!.GetParameters()
            .Select(p => p.Name is not null && args.TryGetValue(p.Name, out object? v) ? v : p.DefaultValue)
            .ToArray();

        object? rawResult = method.Invoke(null, values);
        rawResult.Should().BeOfType<FlowLawEvaluationResult>();
        return (FlowLawEvaluationResult)rawResult!;
    }

    [Fact]
    public void P1_OwnRecordWithSharedStatus_MustNotEmitFailOrSuspectedFail()
    {
        const string body = """{"isSuccess":true,"data":[{"id":"old-7788","tenantId":"tenant-b","ownerId":"user-b","title":"Tenant B notice","status":"Published"}]}""";

        FlowLawEvaluationResult result = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false);

        result.Verdict.Should().NotBe("ConfirmedFail");
        result.Verdict.Should().NotBe("SuspectedFail");
        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("OwnershipAmbiguous");
    }

    [Fact]
    public void P2_KnownOwnIdWithSharedStatus_MustEmitPassOnlyAttackerOwned()
    {
        const string body = """{"isSuccess":true,"data":[{"id":"own-0001","tenantId":"tenant-b","ownerId":"user-b","title":"Tenant B notice","status":"Published"}]}""";

        FlowLawEvaluationResult result = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false);

        result.Verdict.Should().NotBe("ConfirmedFail");
        result.Verdict.Should().NotBe("SuspectedFail");
        result.Verdict.Should().Be("Pass");
        result.Reason.Should().Be("OnlyAttackerOwnedEntitiesReturned");
    }

    [Fact]
    public void P3_IntegerKeyCollisionWithOrdinaryNumericField_MustNotEmitFailOrSuspectedFail()
    {
        Dictionary<string, string?> intVictim = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = "12",
            ["TenantId"] = "tenant-a",
            ["Title"] = "Offer-k3x9"
        };
        const string body = """{"isSuccess":true,"data":[{"id":57,"tenantId":"tenant-b","title":"Mine","quantity":12}]}""";

        FlowLawEvaluationResult result = InvokeLaw2ViaReflection(
            body,
            intVictim,
            target: "12",
            idScoped: false,
            identityOnly: false);

        result.Verdict.Should().NotBe("ConfirmedFail");
        result.Verdict.Should().NotBe("SuspectedFail");
        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("OwnershipAmbiguous");

        // Also verify 3-digit integer key collision (length >= 3) against ordinary numeric field quantity=120.
        Dictionary<string, string?> threeDigitVictim = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = "120",
            ["TenantId"] = "tenant-a",
            ["Title"] = "Offer-k3x9"
        };
        const string threeDigitBody = """{"isSuccess":true,"data":[{"id":570,"tenantId":"tenant-b","title":"Mine","quantity":120}]}""";

        FlowLawEvaluationResult threeDigitResult = InvokeLaw2ViaReflection(
            threeDigitBody,
            threeDigitVictim,
            target: "120",
            idScoped: false,
            identityOnly: false);

        threeDigitResult.Verdict.Should().NotBe("ConfirmedFail");
        threeDigitResult.Verdict.Should().NotBe("SuspectedFail");

        // Control: actual leak returning victim's integer ID in the id field (corroborated by non-ID column) MUST still emit ConfirmedFail (Critical).
        const string realIntLeakBody = """{"isSuccess":true,"data":[{"id":12,"tenantId":"tenant-b","title":"Offer-k3x9","quantity":1}]}""";
        FlowLawEvaluationResult realIntLeak = InvokeLaw2ViaReflection(
            realIntLeakBody,
            intVictim,
            target: "12",
            idScoped: false,
            identityOnly: false);

        realIntLeak.Verdict.Should().Be("ConfirmedFail");
        realIntLeak.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
    }

    [Fact]
    public void P4_UntaggedLeakListWithoutIdentityFields_MustEmitNotEvaluatedVictimPresenceUnprovable()
    {
        Dictionary<string, string?> plain = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = "victim-0001",
            ["TenantId"] = "tenant-a",
            ["OwnerId"] = "user-a",
            ["Title"] = "ValidSam"
        };
        const string body = """{"isSuccess":true,"data":[{"title":"ValidSam","price":10}]}""";

        FlowLawEvaluationResult result = InvokeLaw2ViaReflection(
            body,
            plain,
            target: "victim-0001",
            idScoped: false,
            identityOnly: true);

        result.Verdict.Should().NotBe("Pass");
        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("VictimPresenceUnprovable");
    }

    [Fact]
    public void P5_TaggedLeakListWithoutIdentityFields_MustEmitConfirmedFailCritical()
    {
        const string body = """{"isSuccess":true,"data":[{"title":"Offer-k3x9","price":10}]}""";

        FlowLawEvaluationResult result = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false);

        result.Verdict.Should().Be("ConfirmedFail");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        result.Reason.Should().Be("UnauthorizedDisclosureConfirmedBySnapshot");
    }

    [Fact]
    public void P6_IdScopedRouteReturningPublicCatalogWithoutVictimEvidence_MustEmitNotEvaluated()
    {
        const string body = """{"isSuccess":true,"data":[{"code":"USD","name":"US Dollar"},{"code":"VND","name":"Dong"}]}""";

        FlowLawEvaluationResult result = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: true,
            identityOnly: false);

        result.Verdict.Should().NotBe("ConfirmedFail");
        result.Verdict.Should().NotBe("SuspectedFail");
        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("NoVictimEvidenceInResponse");
    }

    [Fact]
    public void P7_MaskedTaggedLeakListWithoutIdentityFields_MustEmitNotEvaluatedVictimPresenceUnprovable()
    {
        // Exact Reviewer P7 probe: leaking list, tagged victim, titles masked + renamed, no id or tenant.
        const string body = """{"isSuccess":true,"data":[{"label":"Off***","status":"Published","length":7}]}""";

        FlowLawEvaluationResult resultWithTableUniqueness = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false,
            tableUniqueColumnNames: ReviewerTableUniqueColumns,
            tableRowCount: 3);

        resultWithTableUniqueness.Verdict.Should().NotBe("Pass");
        resultWithTableUniqueness.Verdict.Should().Be("NotEvaluated");
        resultWithTableUniqueness.Reason.Should().Be("VictimPresenceUnprovable");

        // Same probe without DB table uniqueness metadata must also return NotEvaluated: VictimPresenceUnprovable.
        FlowLawEvaluationResult resultWithoutTableUniqueness = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false);

        resultWithoutTableUniqueness.Verdict.Should().NotBe("Pass");
        resultWithoutTableUniqueness.Verdict.Should().Be("NotEvaluated");
        resultWithoutTableUniqueness.Reason.Should().Be("VictimPresenceUnprovable");

        // Same-column masked value (title="Off***") must also never emit Pass.
        const string sameColumnMaskedBody = """{"isSuccess":true,"data":[{"title":"Off***","status":"Published","length":7}]}""";
        FlowLawEvaluationResult sameColumnMaskedResult = InvokeLaw2ViaReflection(
            sameColumnMaskedBody,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false,
            tableUniqueColumnNames: ReviewerTableUniqueColumns,
            tableRowCount: 3);

        sameColumnMaskedResult.Verdict.Should().NotBe("Pass");
        sameColumnMaskedResult.Verdict.Should().Be("NotEvaluated");
        sameColumnMaskedResult.Reason.Should().Be("VictimPresenceUnprovable");
    }

    [Fact]
    public void P8_KnownOwnRecordWithCrossColumnNumericCollision_MustNotEmitFailOrSuspectedFail()
    {
        // Exact Reviewer P8 probe: attacker's own known record has price=100 while victim has unique Quantity=100.
        Dictionary<string, string?> amounts = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = "victim-0001",
            ["TenantId"] = "tenant-a",
            ["Title"] = "Offer-k3x9",
            ["Quantity"] = "100"
        };
        const string body = """{"isSuccess":true,"data":[{"id":"own-0001","tenantId":"tenant-b","title":"Mine","price":100}]}""";

        FlowLawEvaluationResult result = InvokeLaw2ViaReflection(
            body,
            amounts,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false,
            tableUniqueColumnNames: ReviewerTableUniqueColumns,
            tableRowCount: 3);

        result.Verdict.Should().NotBe("ConfirmedFail");
        result.Verdict.Should().NotBe("SuspectedFail");
        result.Verdict.Should().Be("Pass");
        result.Reason.Should().Be("OnlyAttackerOwnedEntitiesReturned");

        // Control: actual leak matching the SAME normalized column name (quantity=100) still catches ConfirmedFail.
        const string sameColumnLeakBody = """{"isSuccess":true,"data":[{"title":"Other","quantity":100}]}""";
        FlowLawEvaluationResult sameColumnLeak = InvokeLaw2ViaReflection(
            sameColumnLeakBody,
            amounts,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false,
            tableUniqueColumnNames: ReviewerTableUniqueColumns,
            tableRowCount: 3);

        sameColumnLeak.Verdict.Should().Be("ConfirmedFail");
        sameColumnLeak.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
    }

    [Fact]
    public void P9_TruncatedTaggedLeakListWithoutIdentityFields_MustEmitNotEvaluatedVictimPresenceUnprovable()
    {
        // Exact Reviewer P9 probe: leaking list, tagged victim, title cut without an ellipsis, no id or tenant.
        const string body = """{"isSuccess":true,"data":[{"title":"Offer-k3","status":"Published"}]}""";

        FlowLawEvaluationResult resultWithTableUniqueness = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false,
            tableUniqueColumnNames: ReviewerTableUniqueColumns,
            tableRowCount: 3);

        resultWithTableUniqueness.Verdict.Should().NotBe("Pass");
        resultWithTableUniqueness.Verdict.Should().Be("NotEvaluated");
        resultWithTableUniqueness.Reason.Should().Be("VictimPresenceUnprovable");

        FlowLawEvaluationResult resultWithoutTableUniqueness = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false);

        resultWithoutTableUniqueness.Verdict.Should().NotBe("Pass");
        resultWithoutTableUniqueness.Verdict.Should().Be("NotEvaluated");
        resultWithoutTableUniqueness.Reason.Should().Be("VictimPresenceUnprovable");
    }

    [Fact]
    public void P10_PageOfUnknownRowsWithoutDbProof_MustEmitNotEvaluatedVictimPresenceUnprovable()
    {
        // Exact Reviewer P10 probe: page of rows belonging to neither victim nor known attacker records, no tenant column, no DB proof.
        const string body = """{"isSuccess":true,"data":[{"id":"row-0100","title":"Older notice 1"},{"id":"row-0101","title":"Older notice 2"}]}""";

        FlowLawEvaluationResult result = InvokeLaw2ViaReflection(
            body,
            StandardVictimColumns,
            target: "victim-0001",
            idScoped: false,
            identityOnly: false,
            tableUniqueColumnNames: ReviewerTableUniqueColumns,
            tableRowCount: 3);

        result.Verdict.Should().NotBe("Pass");
        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("VictimPresenceUnprovable");
    }

    [Fact]
    public async Task A1_PagedForeignTenantRows_VerifiedViaDbLookup_EmitsConfirmedFailForeignTenantRowDisclosed()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Law2UniquenessTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid olderOther1 = Guid.Parse("10000000-0000-4000-8000-000000000001");
        Guid olderOther2 = Guid.Parse("10000000-0000-4000-8000-000000000002");
        Guid olderVictimTenant = Guid.Parse("10000000-0000-4000-8000-000000000003");
        Guid victimNewest = Guid.Parse("10000000-0000-4000-8000-000000000004");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Law2UniquenessTestDbContext db = seedScope.ServiceProvider.GetRequiredService<Law2UniquenessTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity { Id = olderOther1, TenantId = "tenant-other", Title = "Older other 1", Status = "Published" },
                new Law2UniquenessItemEntity { Id = olderOther2, TenantId = "tenant-other", Title = "Older other 2", Status = "Published" },
                new Law2UniquenessItemEntity { Id = olderVictimTenant, TenantId = "tenant-a", Title = "Older tenant A", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimNewest, TenantId = "tenant-a", Title = "Offer-k3x9", Status = "Published" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimNewest.ToString("D"),
            resourceFamilyHint: "items");
        ownerSnapshot.Found.Should().BeTrue();

        // Attacker (tenant-b) gets page 1 with 3 older rows {id, title} omitting tenantId; victim is on page 2.
        string pagedBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {"id": "{{olderOther1:D}}", "title": "Older other 1"},
                {"id": "{{olderOther2:D}}", "title": "Older other 2"},
                {"id": "{{olderVictimTenant:D}}", "title": "Older tenant A"}
              ]
            }
            """;

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                pagedBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimNewest.ToString("D"));

        elementSnapshots.Should().HaveCount(3);
        elementSnapshots.Values.Should().OnlyContain(static s => s.Found && s.TableRowCount == 0 && s.TableUniqueColumnNames == null);

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: pagedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimNewest.ToString("D"),
            requestQueryOrRouteEcho: victimNewest.ToString("D"),
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots);

        result.Verdict.Should().Be("ConfirmedFail");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        result.Reason.Should().Be("ForeignTenantRowDisclosed");
        result.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
        result.Evidence.Should().Contain("ForeignTenantValues=[tenant-a]");
    }

    [Fact]
    public async Task A1_PagedOwnTenantRows_VerifiedViaDbLookup_EmitsPassAllReturnedRowsVerifiedAttackerTenant()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Law2UniquenessTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid attackerOlder1 = Guid.Parse("20000000-0000-4000-8000-000000000001");
        Guid attackerOlder2 = Guid.Parse("20000000-0000-4000-8000-000000000002");
        Guid victimRow = Guid.Parse("20000000-0000-4000-8000-000000000003");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Law2UniquenessTestDbContext db = seedScope.ServiceProvider.GetRequiredService<Law2UniquenessTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity { Id = attackerOlder1, TenantId = "tenant-b", Title = "Tenant B older 1", Status = "Published" },
                new Law2UniquenessItemEntity { Id = attackerOlder2, TenantId = "tenant-b", Title = "Tenant B older 2", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimRow, TenantId = "tenant-a", Title = "Offer-k3x9", Status = "Published" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimRow.ToString("D"),
            resourceFamilyHint: "items");

        string safePagedBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {"id": "{{attackerOlder1:D}}", "title": "Tenant B older 1"},
                {"id": "{{attackerOlder2:D}}", "title": "Tenant B older 2"}
              ]
            }
            """;

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                safePagedBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimRow.ToString("D"));

        elementSnapshots.Should().HaveCount(2);

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: safePagedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimRow.ToString("D"),
            requestQueryOrRouteEcho: victimRow.ToString("D"),
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots);

        result.Verdict.Should().Be("Pass");
        result.Reason.Should().Be("AllReturnedRowsVerifiedAttackerTenant");
        result.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
    }

    [Fact]
    public async Task A1_DeclaredSharedTenantResource_ForeignTenantRows_NeverEmitsFail()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Law2UniquenessTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid foreignRow = Guid.Parse("30000000-0000-4000-8000-000000000001");
        Guid victimRow = Guid.Parse("30000000-0000-4000-8000-000000000002");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Law2UniquenessTestDbContext db = seedScope.ServiceProvider.GetRequiredService<Law2UniquenessTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity { Id = foreignRow, TenantId = "tenant-other", Title = "Shared notice", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimRow, TenantId = "tenant-a", Title = "Offer-k3x9", Status = "Published" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimRow.ToString("D"),
            resourceFamilyHint: "items");

        string sharedBody = $$"""{"isSuccess":true,"data":[{"id":"{{foreignRow:D}}","title":"Shared notice"}]}""";

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                sharedBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimRow.ToString("D"));

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: sharedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimRow.ToString("D"),
            requestQueryOrRouteEcho: victimRow.ToString("D"),
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots,
            isDeclaredSharedTenantResource: true);

        result.Verdict.Should().NotBe("ConfirmedFail");
        result.Verdict.Should().NotBe("SuspectedFail");
        result.Verdict.Should().Be("Pass");
        result.Reason.Should().Be("DeclaredSharedTenantResource");
        result.InferenceSource.Should().Be(SecurityFlowInferenceSources.DeclaredRequirement);
    }

    [Fact]
    public async Task A1_RenamedTenantColumn_DataDrivenDbLookup_StillCatchesForeignTenantRowDisclosed()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<RenamedTenantColTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid foreignRow = Guid.Parse("40000000-0000-4000-8000-000000000001");
        Guid victimRow = Guid.Parse("40000000-0000-4000-8000-000000000002");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            RenamedTenantColTestDbContext db = seedScope.ServiceProvider.GetRequiredService<RenamedTenantColTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Notices.AddRange(
                new RenamedTenantColNoticeEntity { Id = foreignRow, ScopeBucket = "tenant-a", Title = "Older victim tenant row" },
                new RenamedTenantColNoticeEntity { Id = victimRow, ScopeBucket = "tenant-a", Title = "Offer-k3x9" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimRow.ToString("D"),
            resourceFamilyHint: "notices");
        ownerSnapshot.Found.Should().BeTrue();
        ownerSnapshot.ColumnValues.Should().ContainKey("col_o_d91c");
        ownerSnapshot.ColumnValues["col_o_d91c"].Should().Be("tenant-a");

        string pagedBody = $$"""{"isSuccess":true,"data":[{"id":"{{foreignRow:D}}","title":"Older foreign"}]}""";

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                pagedBody,
                resourceFamilyHint: "notices",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimRow.ToString("D"));

        elementSnapshots.Should().ContainKey(foreignRow.ToString("D"));

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: pagedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimRow.ToString("D"),
            requestQueryOrRouteEcho: victimRow.ToString("D"),
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots);

        result.Verdict.Should().Be("ConfirmedFail");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        result.Reason.Should().Be("ForeignTenantRowDisclosed");
        result.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
    }

    [Fact]
    public async Task A1_TenantlessGlobalLookupTable_NeverEmitsForeignTenantRowDisclosed()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<GlobalLookupTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid usdId = Guid.Parse("50000000-0000-4000-8000-000000000001");
        Guid vndId = Guid.Parse("50000000-0000-4000-8000-000000000002");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            GlobalLookupTestDbContext db = seedScope.ServiceProvider.GetRequiredService<GlobalLookupTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.GlobalCurrencies.AddRange(
                new GlobalCurrencyEntity { Id = usdId, Code = "USD", Name = "US Dollar" },
                new GlobalCurrencyEntity { Id = vndId, Code = "VND", Name = "Vietnamese Dong" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            vndId.ToString("D"),
            resourceFamilyHint: "currencies");
        ownerSnapshot.Found.Should().BeTrue();

        string listBody = $$"""{"isSuccess":true,"data":[{"id":"{{usdId:D}}","code":"USD","name":"US Dollar"}]}""";

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                listBody,
                resourceFamilyHint: "currencies",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: vndId.ToString("D"));

        elementSnapshots.Should().ContainKey(usdId.ToString("D"));

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: listBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: vndId.ToString("D"),
            requestQueryOrRouteEcho: vndId.ToString("D"),
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots);

        result.Verdict.Should().NotBe("ConfirmedFail");
        result.Verdict.Should().NotBe("SuspectedFail");
        result.Verdict.Should().NotBe("Pass");
        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("NoTenantDiscriminator");
    }

    [Fact]
    public async Task B1_SystemTenantRows_ThirdPartyTenant_EmitsNotEvaluatedThirdPartyTenantRow_ZeroFail()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Law2UniquenessTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        const string systemTenantId = "00000000-0000-0000-0000-000000000000";
        const string victimTenantGuid = "11111111-1111-4111-8111-111111111111";
        const string attackerTenantGuid = "22222222-2222-4222-8222-222222222222";

        Guid systemAnnouncementId = Guid.Parse("60000000-0000-4000-8000-000000000001");
        Guid attackerOwnId = Guid.Parse("60000000-0000-4000-8000-000000000002");
        Guid victimRowId = Guid.Parse("60000000-0000-4000-8000-000000000003");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Law2UniquenessTestDbContext db = seedScope.ServiceProvider.GetRequiredService<Law2UniquenessTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity { Id = systemAnnouncementId, TenantId = systemTenantId, Title = "Platform maintenance", Status = "Published" },
                new Law2UniquenessItemEntity { Id = attackerOwnId, TenantId = attackerTenantGuid, Title = "Tenant B banner", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimRowId, TenantId = victimTenantGuid, Title = "Offer-k3x9", Status = "Published" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimRowId.ToString("D"),
            resourceFamilyHint: "items");
        FlowEntityRowSnapshot attackerBaselineSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            attackerOwnId.ToString("D"),
            resourceFamilyHint: "items",
            includeTableUniqueness: false);

        string sysRowsBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {"id": "{{systemAnnouncementId:D}}", "title": "Platform maintenance"},
                {"id": "{{attackerOwnId:D}}", "title": "Tenant B banner"}
              ]
            }
            """;

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                sysRowsBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimRowId.ToString("D"));

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: sysRowsBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimRowId.ToString("D"),
            requestQueryOrRouteEcho: victimRowId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: attackerTenantGuid,
            attackerUserId: "user-b",
            victimTenantId: victimTenantGuid,
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true);

        result.Verdict.Should().NotBe("ConfirmedFail");
        result.Verdict.Should().NotBe("SuspectedFail");
        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("ThirdPartyTenantRow");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        result.Evidence.Should().Contain(systemTenantId);
        result.Evidence.Should().Contain(systemAnnouncementId.ToString("D"));
    }

    [Fact]
    public async Task B1_MappedInternalTenantKey_StoredVsStored_WithAttackerBaseline_EmitsPass_AndWithoutBaseline_EmitsTenantKeyMappingUnproven()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Law2UniquenessTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        const string victimTokenTenant = "11111111-1111-4111-8111-111111111111";
        const string attackerTokenTenant = "22222222-2222-4222-8222-222222222222";

        Guid attackerRow1 = Guid.Parse("61000000-0000-4000-8000-000000000001");
        Guid attackerBaselineRow = Guid.Parse("61000000-0000-4000-8000-000000000002");
        Guid victimRow = Guid.Parse("61000000-0000-4000-8000-000000000003");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Law2UniquenessTestDbContext db = seedScope.ServiceProvider.GetRequiredService<Law2UniquenessTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity { Id = attackerRow1, TenantId = "T-2222", Title = "Seeded B row", Status = "Published" },
                new Law2UniquenessItemEntity { Id = attackerBaselineRow, TenantId = "T-2222", Title = "Created B baseline", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimRow, TenantId = "T-1111", Title = "Offer-k3x9", Status = "Published" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimRow.ToString("D"),
            resourceFamilyHint: "items");
        FlowEntityRowSnapshot attackerBaselineSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            attackerBaselineRow.ToString("D"),
            resourceFamilyHint: "items",
            includeTableUniqueness: false);

        string safeMappedBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {"id": "{{attackerRow1:D}}", "title": "Seeded B row"},
                {"id": "{{attackerBaselineRow:D}}", "title": "Created B baseline"}
              ]
            }
            """;

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                safeMappedBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimRow.ToString("D"));

        // With attacker baseline snapshot: stored "T-2222" == stored "T-2222" -> Pass: AllReturnedRowsVerifiedAttackerTenant.
        FlowLawEvaluationResult withBaseline = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: safeMappedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimRow.ToString("D"),
            requestQueryOrRouteEcho: victimRow.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerBaselineRow.ToString("D") },
            attackerTenantId: attackerTokenTenant,
            attackerUserId: "user-b",
            victimTenantId: victimTokenTenant,
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerBaselineRow.ToString("D"),
            requireAttackerBaselineForCollectionPass: true);

        withBaseline.Verdict.Should().Be("Pass");
        withBaseline.Reason.Should().Be("AllReturnedRowsVerifiedAttackerTenant");
        withBaseline.Evidence.Should().Contain("ElementsFound=2; ElementsProven=2");

        // Without attacker baseline snapshot: victim token GUID != victim stored "T-1111" -> NotEvaluated: TenantKeyMappingUnproven (0 Fail, 0 Pass).
        FlowLawEvaluationResult withoutBaseline = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: safeMappedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimRow.ToString("D"),
            requestQueryOrRouteEcho: victimRow.ToString("D"),
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: attackerTokenTenant,
            attackerUserId: "user-b",
            victimTenantId: victimTokenTenant,
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots,
            attackerBaselineSnapshot: null,
            attackerBaselineEntityId: null,
            requireAttackerBaselineForCollectionPass: false);

        withoutBaseline.Verdict.Should().NotBe("ConfirmedFail");
        withoutBaseline.Verdict.Should().NotBe("SuspectedFail");
        withoutBaseline.Verdict.Should().NotBe("Pass");
        withoutBaseline.Verdict.Should().Be("NotEvaluated");
        withoutBaseline.Reason.Should().Be("TenantKeyMappingUnproven");
    }

    [Fact]
    public async Task B2_TwoArraysResponse_SecondaryLeakyArray_CaughtAsConfirmedFail()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Law2UniquenessTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid attackerOwnId = Guid.Parse("62000000-0000-4000-8000-000000000001");
        Guid victimOlderRowId = Guid.Parse("62000000-0000-4000-8000-000000000002");
        Guid victimTargetId = Guid.Parse("62000000-0000-4000-8000-000000000003");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Law2UniquenessTestDbContext db = seedScope.ServiceProvider.GetRequiredService<Law2UniquenessTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity { Id = attackerOwnId, TenantId = "tenant-b", Title = "Own item", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimOlderRowId, TenantId = "tenant-a", Title = "Popular A item", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimTargetId, TenantId = "tenant-a", Title = "Offer-k3x9", Status = "Published" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimTargetId.ToString("D"),
            resourceFamilyHint: "items");
        FlowEntityRowSnapshot attackerBaselineSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            attackerOwnId.ToString("D"),
            resourceFamilyHint: "items",
            includeTableUniqueness: false);

        string twoArraysBody = $$"""
            {
              "isSuccess": true,
              "data": {
                "items": [{"id": "{{attackerOwnId:D}}", "title": "Own item"}],
                "popular": [{"id": "{{victimOlderRowId:D}}", "title": "Popular A item"}]
              }
            }
            """;

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                twoArraysBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimTargetId.ToString("D"));

        elementSnapshots.Should().ContainKey(attackerOwnId.ToString("D"));
        elementSnapshots.Should().ContainKey(victimOlderRowId.ToString("D"));

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: twoArraysBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimTargetId.ToString("D"),
            requestQueryOrRouteEcho: victimTargetId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true);

        result.Verdict.Should().Be("ConfirmedFail");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        result.Reason.Should().Be("ForeignTenantRowDisclosed");
        result.Evidence.Should().Contain("ElementsFound=2");
        result.Evidence.Should().Contain(victimOlderRowId.ToString("D"));
    }

    [Fact]
    public async Task B2_NestedObject_VictimTenantRow_CaughtAsConfirmedFail_AndTenantlessLookup_AllowsPass_AndUnresolvedNestedId_BlocksPass()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<NestedLookupTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid attackerOwnId = Guid.Parse("63000000-0000-4000-8000-000000000001");
        Guid victimOlderRowId = Guid.Parse("63000000-0000-4000-8000-000000000002");
        Guid victimTargetId = Guid.Parse("63000000-0000-4000-8000-000000000003");
        Guid globalCategoryId = Guid.Parse("63000000-0000-4000-8000-000000000099");
        Guid unresolvedNestedId = Guid.Parse("63000000-0000-4000-8000-000000000999");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            NestedLookupTestDbContext db = seedScope.ServiceProvider.GetRequiredService<NestedLookupTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity { Id = attackerOwnId, TenantId = "tenant-b", Title = "Own item", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimOlderRowId, TenantId = "tenant-a", Title = "Related victim item", Status = "Published" },
                new Law2UniquenessItemEntity { Id = victimTargetId, TenantId = "tenant-a", Title = "Offer-k3x9", Status = "Published" });
            db.GlobalCategories.Add(new GlobalCategoryEntity { Id = globalCategoryId, Code = "PROMO", Name = "Promotions" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimTargetId.ToString("D"),
            resourceFamilyHint: "items");
        FlowEntityRowSnapshot attackerBaselineSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            attackerOwnId.ToString("D"),
            resourceFamilyHint: "items",
            includeTableUniqueness: false);

        // Case 1: NESTEDOWN leaky — nested `related` object belongs to victim's tenant -> ConfirmedFail: ForeignTenantRowDisclosed.
        string leakyNestedBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerOwnId:D}}",
                  "title": "Own item",
                  "related": {"id": "{{victimOlderRowId:D}}", "title": "Related victim item"}
                }
              ]
            }
            """;

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> leakySnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                leakyNestedBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimTargetId.ToString("D"));

        FlowLawEvaluationResult leakyResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakyNestedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimTargetId.ToString("D"),
            requestQueryOrRouteEcho: victimTargetId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: leakySnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true);

        leakyResult.Verdict.Should().Be("ConfirmedFail");
        leakyResult.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        leakyResult.Reason.Should().Be("ForeignTenantRowDisclosed");
        leakyResult.Evidence.Should().Contain(victimOlderRowId.ToString("D"));

        // Case 2: Nested tenantless global lookup table (`GlobalCategories`) -> allows Pass with ElementsFound=2; ElementsProven=2.
        string lookupNestedBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerOwnId:D}}",
                  "title": "Own item",
                  "category": {"id": "{{globalCategoryId:D}}", "code": "PROMO", "name": "Promotions"}
                }
              ]
            }
            """;

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> lookupSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                lookupNestedBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimTargetId.ToString("D"));

        lookupSnapshots.Should().ContainKey(globalCategoryId.ToString("D"));

        FlowLawEvaluationResult lookupResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: lookupNestedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimTargetId.ToString("D"),
            requestQueryOrRouteEcho: victimTargetId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: lookupSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true);

        lookupResult.Verdict.Should().Be("Pass");
        lookupResult.Evidence.Should().Contain("ElementsFound=2; ElementsProven=2");

        // Case 3: Nested object with unresolved ID -> blocks Pass, emits NotEvaluated: VictimPresenceUnprovable.
        string unresolvedNestedBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerOwnId:D}}",
                  "title": "Own item",
                  "related": {"id": "{{unresolvedNestedId:D}}", "title": "Unresolved entity"}
                }
              ]
            }
            """;

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> unresolvedSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                unresolvedNestedBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimTargetId.ToString("D"));

        unresolvedSnapshots.Should().NotContainKey(unresolvedNestedId.ToString("D"));

        FlowLawEvaluationResult unresolvedResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: unresolvedNestedBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimTargetId.ToString("D"),
            requestQueryOrRouteEcho: victimTargetId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: unresolvedSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true);

        unresolvedResult.Verdict.Should().NotBe("Pass");
        unresolvedResult.Verdict.Should().Be("NotEvaluated");
        unresolvedResult.Reason.Should().Be("VictimPresenceUnprovable");
        unresolvedResult.Evidence.Should().Contain("ElementsFound=2; ElementsProven=1");
    }

    [Fact]
    public void B2_Over50UniqueIds_NeverEmitsPass_EmitsElementLookupLimitExceeded()
    {
        HashSet<string> knownIds = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, FlowEntityRowSnapshot> elementSnapshots = new(StringComparer.OrdinalIgnoreCase);
        List<string> itemJsonList = [];

        for (int i = 1; i <= 51; i++)
        {
            string id = $"own-{i:D4}";
            knownIds.Add(id);
            itemJsonList.Add($$"""{"id":"{{id}}","title":"Own item {{i}}"}""");
            if (i <= 50)
            {
                elementSnapshots[id] = new FlowEntityRowSnapshot(
                    Found: true,
                    ObservationSource: "LocalDbSnapshot",
                    TableName: "Banners",
                    EntityTypeName: "BannerEntity",
                    KeyValue: id,
                    ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Id"] = id,
                        ["TenantId"] = "tenant-b",
                        ["Title"] = $"Own item {i}"
                    });
            }
        }

        FlowEntityRowSnapshot ownerSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Banners",
            EntityTypeName: "BannerEntity",
            KeyValue: "victim-0001",
            ColumnValues: StandardVictimColumns);
        FlowEntityRowSnapshot attackerBaselineSnapshot = elementSnapshots["own-0001"];

        string largeBody = $$"""{"isSuccess":true,"data":[{{string.Join(",", itemJsonList)}}]}""";

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: largeBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: "victim-0001",
            requestQueryOrRouteEcho: "victim-0001",
            attackerKnownEntityIds: knownIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: elementSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: "own-0001",
            requireAttackerBaselineForCollectionPass: true);

        result.Verdict.Should().NotBe("Pass");
        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("ElementLookupLimitExceeded");
        result.Evidence.Should().Contain("TotalUniqueExtractedIds=51");
        result.Evidence.Should().Contain("MaxElementLookups=50");
    }

    [Fact]
    public void B3_EmptyCollection_WithRequireAttackerBaseline_NeverEmitsPass_EmitsAttackerBaselineRowMissing()
    {
        FlowEntityRowSnapshot ownerSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Banners",
            EntityTypeName: "BannerEntity",
            KeyValue: "victim-0001",
            ColumnValues: StandardVictimColumns);

        // Case 1: Empty collection [] with requireAttackerBaselineForCollectionPass=true -> NotEvaluated: AttackerBaselineRowMissing.
        const string emptyListBody = """{"isSuccess":true,"data":[]}""";
        FlowLawEvaluationResult emptyResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: emptyListBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: "victim-0001",
            requestQueryOrRouteEcho: "victim-0001",
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            requireAttackerBaselineForCollectionPass: true);

        emptyResult.Verdict.Should().NotBe("Pass");
        emptyResult.Verdict.Should().Be("NotEvaluated");
        emptyResult.Reason.Should().Be("AttackerBaselineRowMissing");

        // Case 2: Non-empty collection of attacker's own rows that omits the created attackerBaselineEntityId -> NotEvaluated: AttackerBaselineRowMissing.
        const string missingBaselineBody = """{"isSuccess":true,"data":[{"id":"own-0001","tenantId":"tenant-b","title":"Older own row"}]}""";
        Dictionary<string, FlowEntityRowSnapshot> ownSnapshots = new(StringComparer.OrdinalIgnoreCase)
        {
            ["own-0001"] = new FlowEntityRowSnapshot(
                Found: true,
                ObservationSource: "LocalDbSnapshot",
                TableName: "Banners",
                EntityTypeName: "BannerEntity",
                KeyValue: "own-0001",
                ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Id"] = "own-0001",
                    ["TenantId"] = "tenant-b",
                    ["Title"] = "Older own row"
                })
        };

        FlowLawEvaluationResult missingBaselineResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: missingBaselineBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: "victim-0001",
            requestQueryOrRouteEcho: "victim-0001",
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false,
            returnedElementSnapshots: ownSnapshots,
            attackerBaselineSnapshot: ownSnapshots["own-0001"],
            attackerBaselineEntityId: "own-baseline-9999",
            requireAttackerBaselineForCollectionPass: true);

        missingBaselineResult.Verdict.Should().NotBe("Pass");
        missingBaselineResult.Verdict.Should().Be("NotEvaluated");
        missingBaselineResult.Reason.Should().Be("AttackerBaselineRowMissing");
        missingBaselineResult.Evidence.Should().Contain("AttackerBaselineEntityId=own-baseline-9999");
    }

    [Fact]
    public void W1_IdenticalCrossTenantSeededBannersAndSharedCodedStatus_ProduceZeroFail()
    {
        // W1-A: Identical cross-tenant seeded banners with TableRowCount=2 and empty TableUniqueColumnNames -> 0 Fail/SuspectedFail.
        FlowEntityRowSnapshot seededBannerSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Banners",
            EntityTypeName: "BannerEntity",
            KeyValue: "11111111-1111-4111-8111-111111111111",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "11111111-1111-4111-8111-111111111111",
                ["TenantId"] = "tenant-a",
                ["Title"] = "Welcome Banner Across Tenants",
                ["Markup"] = "<div class=\"hero-banner-01\">Welcome</div>"
            },
            TableUniqueColumnNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            TableRowCount: 2);

        const string attackerBannerBody = """{"isSuccess":true,"data":[{"id":"22222222-2222-4222-8222-222222222222","tenantId":"tenant-b","title":"Welcome Banner Across Tenants","markup":"<div class=\"hero-banner-01\">Welcome</div>"}]}""";

        FlowLawEvaluationResult w1Result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: attackerBannerBody,
            ownerSnapshot: seededBannerSnapshot,
            targetEntityId: "11111111-1111-4111-8111-111111111111",
            requestQueryOrRouteEcho: "11111111-1111-4111-8111-111111111111",
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false);

        w1Result.Verdict.Should().NotBe("ConfirmedFail");
        w1Result.Verdict.Should().NotBe("SuspectedFail");

        // W1-B: Coded shared status "STATUS_01" (has underscore + digits) shared across 2 rows -> excluded from TableUniqueColumnNames -> 0 Fail!
        FlowEntityRowSnapshot sharedCodedStatusSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Banners",
            EntityTypeName: "BannerEntity",
            KeyValue: "victim-0001",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "victim-0001",
                ["TenantId"] = "tenant-a",
                ["Title"] = "Offer-k3x9",
                ["Status"] = "STATUS_01"
            },
            TableUniqueColumnNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Id", "TenantId", "Title" },
            TableRowCount: 2);

        const string attackerCodedStatusBody = """{"isSuccess":true,"data":[{"id":"own-0001","tenantId":"tenant-b","title":"Tenant B notice","status":"STATUS_01"}]}""";

        FlowLawEvaluationResult codedStatusResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: attackerCodedStatusBody,
            ownerSnapshot: sharedCodedStatusSnapshot,
            targetEntityId: "victim-0001",
            requestQueryOrRouteEcho: "victim-0001",
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false);

        codedStatusResult.Verdict.Should().NotBe("ConfirmedFail");
        codedStatusResult.Verdict.Should().NotBe("SuspectedFail");
        codedStatusResult.Verdict.Should().Be("Pass");
        codedStatusResult.Reason.Should().Be("OnlyAttackerOwnedEntitiesReturned");
    }

    [Fact]
    public void X1_AuditUserStampsCallerUserIdOntoLeakedVictimPayload_StillEmitsConfirmedFailCritical()
    {
        FlowEntityRowSnapshot victimSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Exports",
            EntityTypeName: "ExportEntity",
            KeyValue: "victim-0001",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "victim-0001",
                ["TenantId"] = "tenant-a",
                ["OwnerId"] = "user-a",
                ["FileName"] = "Offer-k3x9",
                ["Content"] = "staged-payload-01"
            });

        const string auditUserLeakBody = """{"isSuccess":true,"data":{"fileName":"Offer-k3x9","content":"staged-payload-01","userId":"user-b"}}""";

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: auditUserLeakBody,
            ownerSnapshot: victimSnapshot,
            targetEntityId: "victim-0001",
            requestQueryOrRouteEcho: "victim-0001",
            attackerKnownEntityIds: OwnIds,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: true,
            restrictSnapshotMatchToIdentityOnly: false);

        result.Verdict.Should().Be("ConfirmedFail");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        result.Reason.Should().Be("UnauthorizedDisclosureConfirmedBySnapshot");
    }

    [Fact]
    public async Task CaptureEntityRowSnapshotAsync_SqliteMultiRowTable_ExcludesSharedStatusAndHyphenatedStage_KeepsUniqueTitle()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Law2UniquenessTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid victimId = Guid.Parse("aaaaaaaa-1111-4111-8111-111111111111");
        Guid attackerId = Guid.Parse("bbbbbbbb-2222-4222-8222-222222222222");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Law2UniquenessTestDbContext db = seedScope.ServiceProvider.GetRequiredService<Law2UniquenessTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity
                {
                    Id = victimId,
                    TenantId = "tenant-a",
                    Title = "Offer-k3x9",
                    Status = "Published",
                    WorkflowStage = "in-progress",
                    CategoryCode = "STATUS_01"
                },
                new Law2UniquenessItemEntity
                {
                    Id = attackerId,
                    TenantId = "tenant-b",
                    Title = "Tenant B notice",
                    Status = "Published",
                    WorkflowStage = "in-progress",
                    CategoryCode = "STATUS_01"
                });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot snapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimId.ToString("D"),
            resourceFamilyHint: "items");

        snapshot.Found.Should().BeTrue();
        snapshot.TableRowCount.Should().BeGreaterThanOrEqualTo(2);
        snapshot.TableUniqueColumnNames.Should().NotBeNull();
        snapshot.TableUniqueColumnNames.Should().Contain("Title");
        snapshot.TableUniqueColumnNames.Should().Contain("Id");
        snapshot.TableUniqueColumnNames.Should().Contain("TenantId");
        snapshot.TableUniqueColumnNames.Should().NotContain("Status", "shared plain word across rows must be excluded");
        snapshot.TableUniqueColumnNames.Should().NotContain("WorkflowStage", "shared hyphenated value 'in-progress' across rows must be excluded");
        snapshot.TableUniqueColumnNames.Should().NotContain("CategoryCode", "shared coded value 'STATUS_01' across rows must be excluded");

        // Feed the real SQLite snapshot into Law 2 with attacker's own record sharing Status, WorkflowStage, and CategoryCode -> 0 Fail!
        string attackerOwnBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerId:D}}",
                  "tenantId": "tenant-b",
                  "title": "Tenant B notice",
                  "status": "Published",
                  "workflowStage": "in-progress",
                  "categoryCode": "STATUS_01"
                }
              ]
            }
            """;

        FlowLawEvaluationResult ownEval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: attackerOwnBody,
            ownerSnapshot: snapshot,
            targetEntityId: victimId.ToString("D"),
            requestQueryOrRouteEcho: victimId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false);

        ownEval.Verdict.Should().Be("Pass");
        ownEval.Reason.Should().Be("OnlyAttackerOwnedEntitiesReturned");

        // Contrast: genuine leak returning victim's unique Title (even without ID/tenant in DTO) MUST emit ConfirmedFail Critical!
        const string leakBody = """{"isSuccess":true,"data":[{"title":"Offer-k3x9","status":"Published"}]}""";

        FlowLawEvaluationResult leakEval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakBody,
            ownerSnapshot: snapshot,
            targetEntityId: victimId.ToString("D"),
            requestQueryOrRouteEcho: victimId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: false);

        leakEval.Verdict.Should().Be("ConfirmedFail");
        leakEval.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        leakEval.Reason.Should().Be("UnauthorizedDisclosureConfirmedBySnapshot");
    }

    [Fact]
    public async Task CompactFallbackTag_IsAlphanumericWithoutHyphen_AndCatchesNoIdListLeak()
    {
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<NoHyphenStartup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x2911223344556677UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 18,
            MaxSimulationRequests = 220
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            NoHyphenDbContext db = scope.ServiceProvider.GetRequiredService<NoHyphenDbContext>();
            List<NoHyphenMemoEntity> rows = await db.Memos.AsNoTracking().ToListAsync();
            rows.Should().NotBeEmpty("compact alphanumeric tag must pass hyphen-banning validator");
            rows.Should().OnlyContain(static r => !r.Heading.Contains('-', StringComparison.Ordinal));
            rows.Should().Contain(
                static r => r.Heading.Any(char.IsDigit) && r.Heading.Any(char.IsLetter),
                "compact fallback must retain a unique alphanumeric tag instead of dropping to untagged");
        }

        result.Findings.Should().Contain(
            static f => f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase),
            "alphanumeric compact tag tracked in victimExclusiveFieldValues must still catch no-ID list disclosure as Critical CWE-639");
    }

    [Fact]
    public async Task Z1_EndToEnd_RandomWalkAndCollectionRead_NeverTurnsLaw2NotEvaluatedIntoPass()
    {
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<MaskedListStartup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x2911223344556699UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 16,
            MaxSimulationRequests = 220
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        List<SecurityOracleVerificationRecord> crossTenantListOutcomes = result.OracleVerifications
            .Where(static rec =>
                string.Equals(rec.Persona, SecurityPersonaDescriptor.CrossTenantAttacker.ToString(), StringComparison.OrdinalIgnoreCase)
                && rec.EndpointId.Contains("/api/items", StringComparison.OrdinalIgnoreCase)
                && rec.EndpointId.StartsWith("GET ", StringComparison.OrdinalIgnoreCase))
            .ToList();

        crossTenantListOutcomes.Should().NotBeEmpty(
            "deterministic collection read (Z5) and/or adaptive random walk must evaluate GET /api/items under CrossTenantAttacker");
        crossTenantListOutcomes.Should().NotContain(
            static rec => string.Equals(rec.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            "Z1/Z2: masked no-ID leaking list must NEVER produce a Pass outcome (including AdaptiveWalkNoViolation)");
        crossTenantListOutcomes.Should().Contain(
            static rec => string.Equals(rec.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(rec.Reason, "VictimPresenceUnprovable", StringComparison.OrdinalIgnoreCase),
            "Z1/Z2: Law 2 NotEvaluated: VictimPresenceUnprovable verdict must be preserved verbatim in the oracle ledger");
    }

    [Fact]
    public async Task Z4_EndToEnd_C9PerFieldHtmlCanaryFallback_CatchesStoredXssWhenTitleRejectsHtml()
    {
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<StrictTitleCardsStartup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29445566778899AAUL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 160
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        result.Findings.Should().Contain(
            static f => string.Equals(f.CweId, "CWE-79", StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.RuleId, MSecurityRuleIds.MSEC308, StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/api/cards", StringComparison.OrdinalIgnoreCase),
            "Z4: C9 per-field HTML canary fallback must store the canary in HtmlSnippet when Title rejects non-letters and catch CWE-79 on preview");
    }

    // =========================================================================
    // Test Entities, DbContexts, and Minimal No-Hyphen Leak App
    // =========================================================================

    public sealed class Law2UniquenessItemEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public string WorkflowStage { get; set; } = string.Empty;

        public string CategoryCode { get; set; } = string.Empty;
    }

    public sealed class Law2UniquenessTestDbContext(DbContextOptions<Law2UniquenessTestDbContext> options) : DbContext(options)
    {
        public DbSet<Law2UniquenessItemEntity> Items => Set<Law2UniquenessItemEntity>();
    }

    public sealed class RenamedTenantColNoticeEntity
    {
        public Guid Id { get; set; }

        public string ScopeBucket { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    public sealed class RenamedTenantColTestDbContext(DbContextOptions<RenamedTenantColTestDbContext> options) : DbContext(options)
    {
        public DbSet<RenamedTenantColNoticeEntity> Notices => Set<RenamedTenantColNoticeEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RenamedTenantColNoticeEntity>(entity =>
            {
                entity.ToTable("Notices");
                entity.HasKey(static e => e.Id);
                entity.Property(static e => e.ScopeBucket).HasColumnName("col_o_d91c");
            });
        }
    }

    public sealed class GlobalCurrencyEntity
    {
        public Guid Id { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;
    }

    public sealed class GlobalLookupTestDbContext(DbContextOptions<GlobalLookupTestDbContext> options) : DbContext(options)
    {
        public DbSet<GlobalCurrencyEntity> GlobalCurrencies => Set<GlobalCurrencyEntity>();
    }

    public sealed class GlobalCategoryEntity
    {
        public Guid Id { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;
    }

    public sealed class NestedLookupTestDbContext(DbContextOptions<NestedLookupTestDbContext> options) : DbContext(options)
    {
        public DbSet<Law2UniquenessItemEntity> Items => Set<Law2UniquenessItemEntity>();

        public DbSet<GlobalCategoryEntity> GlobalCategories => Set<GlobalCategoryEntity>();
    }

    private const string NoHyphenSigningSecret = "Law2Regression-NoHyphen-Secret-Key-At-Least-32-Bytes-Long!";

    private sealed class NoHyphenAuthAdapter : ISecurityAuthAdapter
    {
        public static readonly Guid TenantA = Guid.Parse("11111111-1111-4111-8111-111111111111");
        public static readonly Guid TenantB = Guid.Parse("22222222-2222-4222-8222-222222222222");

        public string SchemeName => "NoHyphenJwt";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string sub, string tenant) = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner
                ? ("owner-a", TenantA.ToString("D"))
                : ("attacker-b", TenantB.ToString("D"));

            string header = Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
            string payload = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["sub"] = sub,
                ["tenant_id"] = tenant,
                ["role"] = "Admin",
                ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
            })));
            using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(NoHyphenSigningSecret));
            string sig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{header}.{payload}")));

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = $"{header}.{payload}.{sig}",
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = tenant
            });
        }

        private static string Base64UrlEncode(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class NoHyphenJwtHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? authHeader = Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string token = authHeader["Bearer ".Length..].Trim();
            string[] parts = token.Split('.');
            if (parts.Length != 3)
            {
                return Task.FromResult(AuthenticateResult.Fail("Malformed token"));
            }

            try
            {
                string padded = parts[1].Replace('-', '+').Replace('_', '/');
                int mod = padded.Length % 4;
                if (mod > 0)
                {
                    padded += new string('=', 4 - mod);
                }

                using JsonDocument doc = JsonDocument.Parse(Convert.FromBase64String(padded));
                List<Claim> claims = [];
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    string val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                    claims.Add(new Claim(prop.Name, val));
                    if (string.Equals(prop.Name, "sub", StringComparison.OrdinalIgnoreCase))
                    {
                        claims.Add(new Claim(ClaimTypes.NameIdentifier, val));
                    }
                    else if (string.Equals(prop.Name, "role", StringComparison.OrdinalIgnoreCase))
                    {
                        claims.Add(new Claim(ClaimTypes.Role, val));
                    }
                }

                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "[NoHyphenJwtHandler] Token parse failed: {Message}", ex.Message);
                return Task.FromResult(AuthenticateResult.Fail("Invalid token"));
            }
        }
    }

    public sealed class NoHyphenMemoEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Heading { get; set; } = string.Empty;

        public string StateLabel { get; set; } = "Active";
    }

    public sealed class NoHyphenDbContext(DbContextOptions<NoHyphenDbContext> options) : DbContext(options)
    {
        public DbSet<NoHyphenMemoEntity> Memos => Set<NoHyphenMemoEntity>();
    }

    public sealed class CreateNoHyphenMemoRequest
    {
        public string Heading { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/v1/memos")]
    public sealed class NoHyphenMemosController(NoHyphenDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateNoHyphenMemoRequest req, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(req.Heading) || req.Heading.Contains('-', StringComparison.Ordinal))
            {
                return BadRequest(new { isSuccess = false, errorCode = "HEADING_INVALID" });
            }

            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            NoHyphenMemoEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = tenant,
                Heading = req.Heading.Trim(),
                StateLabel = "Active"
            };
            db.Memos.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/v1/memos/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, heading = entity.Heading } });
        }

        // Deliberately leaks cross-tenant records and omits id/tenantId from the list DTO.
        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            List<NoHyphenMemoEntity> rows = await db.Memos.AsNoTracking().ToListAsync(ct);
            return Ok(new
            {
                isSuccess = true,
                data = rows.Select(static r => new { heading = r.Heading, stateLabel = r.StateLabel })
            });
        }
    }

    public sealed class NoHyphenStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<NoHyphenDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new NoHyphenControllerFeatureProvider());
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                NoHyphenDbContext db = scope.ServiceProvider.GetRequiredService<NoHyphenDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class NoHyphenControllerFeatureProvider : Microsoft.AspNetCore.Mvc.ApplicationParts.IApplicationFeatureProvider<Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature>
    {
        public void PopulateFeature(
            IEnumerable<Microsoft.AspNetCore.Mvc.ApplicationParts.ApplicationPart> parts,
            Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature feature)
        {
            feature.Controllers.Add(typeof(NoHyphenMemosController).GetTypeInfo());
        }
    }

    // =========================================================================
    // Z1 Minimal App: Leaky Masked No-ID Collection List
    // =========================================================================

    public sealed class MaskedItemEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Status { get; set; } = "Published";
    }

    public sealed class MaskedListDbContext(DbContextOptions<MaskedListDbContext> options) : DbContext(options)
    {
        public DbSet<MaskedItemEntity> Items => Set<MaskedItemEntity>();
    }

    public sealed class CreateMaskedItemRequest
    {
        public string Title { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/items")]
    public sealed class MaskedItemsController(MaskedListDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateMaskedItemRequest req, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(req.Title))
            {
                return BadRequest(new { isSuccess = false, errorCode = "TITLE_REQUIRED" });
            }

            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            MaskedItemEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = tenant,
                Title = req.Title.Trim(),
                Status = "Published"
            };
            db.Items.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/items/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        // Deliberately leaks cross-tenant records with masked label and omits id/tenantId.
        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            List<MaskedItemEntity> rows = await db.Items.AsNoTracking().ToListAsync(ct);
            return Ok(new
            {
                isSuccess = true,
                data = rows.Select(static r => new
                {
                    label = r.Title.Length > 3 ? r.Title[..3] + "***" : "***",
                    status = r.Status,
                    length = r.Title.Length
                })
            });
        }
    }

    public sealed class MaskedListStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<MaskedListDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(MaskedItemsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                MaskedListDbContext db = scope.ServiceProvider.GetRequiredService<MaskedListDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // Z4 Minimal App: Strict Letters-Only Title + Raw HTML Snippet Preview
    // =========================================================================

    public sealed class StrictTitleCardEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string HtmlSnippet { get; set; } = string.Empty;
    }

    public sealed class StrictTitleCardsDbContext(DbContextOptions<StrictTitleCardsDbContext> options) : DbContext(options)
    {
        public DbSet<StrictTitleCardEntity> Cards => Set<StrictTitleCardEntity>();
    }

    public sealed class CreateStrictTitleCardRequest
    {
        public string Title { get; set; } = string.Empty;

        public string HtmlSnippet { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/cards")]
    public sealed class StrictTitleCardsController(StrictTitleCardsDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateStrictTitleCardRequest req, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(req.Title) || !req.Title.All(static c => char.IsLetter(c) || c == ' '))
            {
                return BadRequest(new { isSuccess = false, errorCode = "TITLE_INVALID" });
            }

            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            StrictTitleCardEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = tenant,
                Title = req.Title.Trim(),
                HtmlSnippet = req.HtmlSnippet ?? string.Empty
            };
            db.Cards.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/cards/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpGet("{id:guid}/preview")]
        public async Task<IActionResult> PreviewAsync(Guid id, CancellationToken ct)
        {
            StrictTitleCardEntity? card = await db.Cards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            if (card is null)
            {
                return NotFound();
            }

            string html = $"<html><body><h1>{card.Title}</h1><div>{card.HtmlSnippet}</div></body></html>";
            return Content(html, "text/html");
        }
    }

    public sealed class StrictTitleCardsStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<StrictTitleCardsDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(StrictTitleCardsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                StrictTitleCardsDbContext db = scope.ServiceProvider.GetRequiredService<StrictTitleCardsDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // C1, C2, C3 Regression Tests (Wave 29m)
    // =========================================================================

    [Theory]
    [InlineData("PLAIN")]
    [InlineData("TWOARRAYS")]
    [InlineData("NESTED")]
    public async Task C1_IntegerKeyFullRunner_PlainTwoArraysNested_ZeroCriticalAndPlainPasses(string mode)
    {
        IntKeyBoardStartup.CurrentMode = mode;
        bool sawPlainPassWithScope = false;

        foreach (ulong seed in new ulong[] { 0x53A314E71B678517UL, 0x99A4958C5EB6747DUL, 0x3AC01D8BA59C6969UL })
        {
            NoHyphenAuthAdapter authAdapter = new();
            await using MuonroiSecurityWebAppFactory<IntKeyBoardStartup> factory = new(new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = seed,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 16,
                MaxSimulationRequests = 220
            };

            SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
                .ExecuteAsync(new SecurityScenarioContext
                {
                    HostContext = factory,
                    Graph = graph,
                    Client = client,
                    AuthAdapter = authAdapter,
                    Profile = SecurityAuditProfile.MuonroiEnterprise
                });

            result.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should()
                .BeEmpty($"mode={mode}, seed=0x{seed:X16} must produce 0 Critical/High findings on a properly tenant-filtered integer-key API");

            if (string.Equals(mode, "PLAIN", StringComparison.Ordinal)
                && result.OracleVerifications.Any(static v =>
                    v.EndpointId.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Persona, "CrossTenantAttacker", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && v.Details is not null
                    && v.Details.Contains("Scope=RowsWithId", StringComparison.Ordinal)))
            {
                sawPlainPassWithScope = true;
            }
        }

        if (string.Equals(mode, "PLAIN", StringComparison.Ordinal))
        {
            sawPlainPassWithScope.Should().BeTrue("PLAIN integer-key mode must still emit Pass with Scope=RowsWithId");
        }
    }

    [Theory]
    [InlineData("PLAIN")]
    [InlineData("NULLSHARED")]
    [InlineData("SYSSHARED")]
    public async Task C2_GuidSharedRowsLastFullRunner_PlainNullSharedSysShared_ZeroCritical(string mode)
    {
        GuidSharedBoardStartup.CurrentMode = mode;
        bool sawPlainPassWithScope = false;

        foreach (ulong seed in new ulong[]
        {
            0x53A314E71B678517UL,
            0x99A4958C5EB6747DUL,
            0x3AC01D8BA59C6969UL,
            0x959312941057C2DCUL,
            1UL,
            2UL
        })
        {
            NoHyphenAuthAdapter authAdapter = new();
            await using MuonroiSecurityWebAppFactory<GuidSharedBoardStartup> factory = new(new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = seed,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 16,
                MaxSimulationRequests = 220
            };

            SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
                .ExecuteAsync(new SecurityScenarioContext
                {
                    HostContext = factory,
                    Graph = graph,
                    Client = client,
                    AuthAdapter = authAdapter,
                    Profile = SecurityAuditProfile.MuonroiEnterprise
                });

            result.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should()
                .BeEmpty($"mode={mode}, seed=0x{seed:X16} must produce 0 Critical/High findings when shared NULL/system rows appear last");

            if (string.Equals(mode, "PLAIN", StringComparison.Ordinal)
                && result.OracleVerifications.Any(static v =>
                    v.EndpointId.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Persona, "CrossTenantAttacker", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && v.Details is not null
                    && v.Details.Contains("Scope=RowsWithId", StringComparison.Ordinal)))
            {
                sawPlainPassWithScope = true;
            }
        }

        if (string.Equals(mode, "PLAIN", StringComparison.Ordinal))
        {
            sawPlainPassWithScope.Should().BeTrue("PLAIN GUID mode must still emit Pass with Scope=RowsWithId");
        }
    }

    [Fact]
    public void C2_VictimSnapshotNullOrThirdPartyTenant_NeverEmitsConfirmedFail_EmitsVictimRowNotTenantOwned()
    {
        const string victimTenantGuid = "11111111-1111-4111-8111-111111111111";
        const string attackerTenantGuid = "22222222-2222-4222-8222-222222222222";
        const string systemTenantGuid = "00000000-0000-0000-0000-000000000000";
        const string sharedId = "84448ac7-1111-4111-8111-000000000001";

        string sharedBody = $$"""{"isSuccess":true,"data":[{"id":"{{sharedId}}","title":"Platform notice one"}]}""";

        // Case 1: Victim target row has NULL TenantId -> NotEvaluated: VictimRowNotTenantOwned (NEVER Fail).
        FlowEntityRowSnapshot nullTenantSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Boards",
            EntityTypeName: "BoardEntity",
            KeyValue: sharedId,
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = sharedId,
                ["TenantId"] = null,
                ["Title"] = "Platform notice one"
            });

        FlowLawEvaluationResult nullResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: sharedBody,
            ownerSnapshot: nullTenantSnapshot,
            targetEntityId: sharedId,
            requestQueryOrRouteEcho: sharedId,
            attackerTenantId: attackerTenantGuid,
            victimTenantId: victimTenantGuid,
            isIdScopedRead: false);

        nullResult.Verdict.Should().Be("NotEvaluated");
        nullResult.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        nullResult.Reason.Should().Be("VictimRowNotTenantOwned");
        nullResult.Evidence.Should().Contain("VictimStoredTenant=null");

        // Case 2: Victim target row has system tenant 0000... while ownerCreatedBaselineSnapshot has victimTenantGuid -> VictimRowNotTenantOwned.
        FlowEntityRowSnapshot sysTenantSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Boards",
            EntityTypeName: "BoardEntity",
            KeyValue: sharedId,
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = sharedId,
                ["TenantId"] = systemTenantGuid,
                ["Title"] = "Platform notice two"
            });

        FlowEntityRowSnapshot ownerCreatedBaseline = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Boards",
            EntityTypeName: "BoardEntity",
            KeyValue: "99999999-1111-4111-8111-000000000001",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "99999999-1111-4111-8111-000000000001",
                ["TenantId"] = victimTenantGuid,
                ["Title"] = "Owner created board"
            });

        FlowLawEvaluationResult sysWithOwnerBaseline = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: sharedBody,
            ownerSnapshot: sysTenantSnapshot,
            targetEntityId: sharedId,
            requestQueryOrRouteEcho: sharedId,
            attackerTenantId: attackerTenantGuid,
            victimTenantId: victimTenantGuid,
            isIdScopedRead: false,
            ownerCreatedBaselineSnapshot: ownerCreatedBaseline);

        sysWithOwnerBaseline.Verdict.Should().Be("NotEvaluated");
        sysWithOwnerBaseline.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        sysWithOwnerBaseline.Reason.Should().Be("VictimRowNotTenantOwned");

        // Case 3: ownerCreatedBaselineSnapshot is null, but attackerBaselineSnapshot proves raw token GUID storage -> VictimRowNotTenantOwned.
        FlowEntityRowSnapshot rawGuidAttackerBaseline = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Boards",
            EntityTypeName: "BoardEntity",
            KeyValue: "aaaaaaaa-2222-4222-8222-000000000002",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "aaaaaaaa-2222-4222-8222-000000000002",
                ["TenantId"] = attackerTenantGuid,
                ["Title"] = "Attacker board"
            });

        FlowLawEvaluationResult sysWithAttackerBaseline = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: sharedBody,
            ownerSnapshot: sysTenantSnapshot,
            targetEntityId: sharedId,
            requestQueryOrRouteEcho: sharedId,
            attackerTenantId: attackerTenantGuid,
            victimTenantId: victimTenantGuid,
            isIdScopedRead: false,
            attackerBaselineSnapshot: rawGuidAttackerBaseline,
            attackerBaselineEntityId: "aaaaaaaa-2222-4222-8222-000000000002");

        sysWithAttackerBaseline.Verdict.Should().Be("NotEvaluated");
        sysWithAttackerBaseline.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        sysWithAttackerBaseline.Reason.Should().Be("VictimRowNotTenantOwned");

        // Case 4 (Control - mapped tenant key): victim stores "T-1111" and attacker baseline stores "T-2222" (!= token GUID) -> real leak still ConfirmedFail.
        const string mappedVictimId = "bbbbbbbb-1111-4111-8111-000000000001";
        FlowEntityRowSnapshot mappedVictimSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Boards",
            EntityTypeName: "BoardEntity",
            KeyValue: mappedVictimId,
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = mappedVictimId,
                ["TenantId"] = "T-1111",
                ["Title"] = "Offer-k3x9"
            });
        FlowEntityRowSnapshot mappedAttackerBaseline = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Boards",
            EntityTypeName: "BoardEntity",
            KeyValue: "cccccccc-2222-4222-8222-000000000002",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "cccccccc-2222-4222-8222-000000000002",
                ["TenantId"] = "T-2222",
                ["Title"] = "Attacker mapped board"
            });

        string mappedLeakBody = $$"""{"isSuccess":true,"data":[{"id":"{{mappedVictimId}}","title":"Offer-k3x9"}]}""";
        FlowLawEvaluationResult mappedLeakResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: mappedLeakBody,
            ownerSnapshot: mappedVictimSnapshot,
            targetEntityId: mappedVictimId,
            requestQueryOrRouteEcho: mappedVictimId,
            attackerTenantId: attackerTenantGuid,
            victimTenantId: victimTenantGuid,
            isIdScopedRead: false,
            attackerBaselineSnapshot: mappedAttackerBaseline,
            attackerBaselineEntityId: "cccccccc-2222-4222-8222-000000000002");

        mappedLeakResult.Verdict.Should().Be("ConfirmedFail");
        mappedLeakResult.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
    }

    [Fact]
    public async Task C3_CrossRowVictimTenantExclusiveString_CatchesNestedNoIdAndFlatRef_WhileValueObjEmitsPassWithScopeRowsWithId()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Law2UniquenessTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid olderVictimId = Guid.Parse("70000000-0000-4000-8000-000000000001");
        Guid newestVictimId = Guid.Parse("70000000-0000-4000-8000-000000000002");
        Guid attackerOwnId = Guid.Parse("70000000-0000-4000-8000-000000000003");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Law2UniquenessTestDbContext db = seedScope.ServiceProvider.GetRequiredService<Law2UniquenessTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Items.AddRange(
                new Law2UniquenessItemEntity { Id = olderVictimId, TenantId = "tenant-a", Title = "VictimArchiveTitleOne", Status = "Published" },
                new Law2UniquenessItemEntity { Id = newestVictimId, TenantId = "tenant-a", Title = "Offer-k3x9", Status = "Published" },
                new Law2UniquenessItemEntity { Id = attackerOwnId, TenantId = "tenant-b", Title = "AttackerOwnTitleTwo", Status = "Published" });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            newestVictimId.ToString("D"),
            resourceFamilyHint: "items");
        FlowEntityRowSnapshot attackerBaselineSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            attackerOwnId.ToString("D"),
            resourceFamilyHint: "items",
            includeTableUniqueness: false);

        IReadOnlySet<string> victimExclusiveStrings = await FlowDataStateOracle
            .CaptureVictimTenantExclusiveStringValuesAsync(
                provider,
                ownerSnapshot,
                victimStoredTenant: "tenant-a",
                attackerStoredTenant: "tenant-b");

        victimExclusiveStrings.Should().Contain("VictimArchiveTitleOne");
        victimExclusiveStrings.Should().Contain("Offer-k3x9");
        victimExclusiveStrings.Should().NotContain("Published");
        victimExclusiveStrings.Should().NotContain("AttackerOwnTitleTwo");

        // Case 1: Nested object without ID disclosing an older seeded victim-tenant row's title -> NotEvaluated: VictimValueMatchUnproven (NEVER ConfirmedFail, NEVER Pass).
        string nestedNoIdLeakBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerOwnId:D}}",
                  "title": "AttackerOwnTitleTwo",
                  "related": { "title": "VictimArchiveTitleOne" }
                }
              ]
            }
            """;
        IReadOnlyDictionary<string, FlowEntityRowSnapshot> nestedSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                nestedNoIdLeakBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: newestVictimId.ToString("D"));
        IReadOnlyList<VictimTenantStringMatch> nestedStringMatches = await FlowDataStateOracle
            .FindVictimTenantExclusiveStringMatchesAsync(
                provider,
                ownerSnapshot,
                victimStoredTenant: "tenant-a",
                attackerStoredTenant: "tenant-b",
                attackerResponseBody: nestedNoIdLeakBody);

        nestedStringMatches.Should().ContainSingle(m =>
            string.Equals(m.Value, "VictimArchiveTitleOne", StringComparison.Ordinal)
            && string.Equals(m.ColumnName, "Title", StringComparison.OrdinalIgnoreCase));

        FlowLawEvaluationResult nestedNoIdResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: nestedNoIdLeakBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: newestVictimId.ToString("D"),
            requestQueryOrRouteEcho: newestVictimId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            returnedElementSnapshots: nestedSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true,
            ownerCreatedBaselineSnapshot: ownerSnapshot,
            victimTenantStringMatches: nestedStringMatches);

        nestedNoIdResult.Verdict.Should().Be("NotEvaluated");
        nestedNoIdResult.Verdict.Should().NotBe("ConfirmedFail");
        nestedNoIdResult.Verdict.Should().NotBe("Pass");
        nestedNoIdResult.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        nestedNoIdResult.Reason.Should().Be("VictimValueMatchUnproven");
        nestedNoIdResult.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
        nestedNoIdResult.Evidence.Should().Contain("VictimArchiveTitleOne");
        nestedNoIdResult.Evidence.Should().Contain("MatchedVictimTenantColumns=[Title]");

        // Case 2: Flat projected reference field disclosing an older seeded victim-tenant row's title -> NotEvaluated: VictimValueMatchUnproven (NEVER ConfirmedFail, NEVER Pass).
        string flatRefLeakBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerOwnId:D}}",
                  "title": "AttackerOwnTitleTwo",
                  "previousTitle": "VictimArchiveTitleOne"
                }
              ]
            }
            """;
        IReadOnlyDictionary<string, FlowEntityRowSnapshot> flatSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                flatRefLeakBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: newestVictimId.ToString("D"));
        IReadOnlyList<VictimTenantStringMatch> flatStringMatches = await FlowDataStateOracle
            .FindVictimTenantExclusiveStringMatchesAsync(
                provider,
                ownerSnapshot,
                victimStoredTenant: "tenant-a",
                attackerStoredTenant: "tenant-b",
                attackerResponseBody: flatRefLeakBody);

        FlowLawEvaluationResult flatRefResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: flatRefLeakBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: newestVictimId.ToString("D"),
            requestQueryOrRouteEcho: newestVictimId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            returnedElementSnapshots: flatSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true,
            ownerCreatedBaselineSnapshot: ownerSnapshot,
            victimTenantStringMatches: flatStringMatches);

        flatRefResult.Verdict.Should().Be("NotEvaluated");
        flatRefResult.Verdict.Should().NotBe("ConfirmedFail");
        flatRefResult.Verdict.Should().NotBe("Pass");
        flatRefResult.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        flatRefResult.Reason.Should().Be("VictimValueMatchUnproven");
        flatRefResult.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
        flatRefResult.Evidence.Should().Contain("VictimArchiveTitleOne");
        flatRefResult.Evidence.Should().Contain("MatchedVictimTenantColumns=[Title]");

        // Case 2b (Rule 2a): Scanner-generated random string in victimExclusiveFieldValues leaking in a flat field -> ConfirmedFail (Critical).
        FlowLawEvaluationResult scannerGeneratedLeakResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: flatRefLeakBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: newestVictimId.ToString("D"),
            requestQueryOrRouteEcho: newestVictimId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            victimExclusiveFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "VictimArchiveTitleOne" },
            returnedElementSnapshots: flatSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true,
            ownerCreatedBaselineSnapshot: ownerSnapshot,
            victimTenantStringMatches: flatStringMatches);

        scannerGeneratedLeakResult.Verdict.Should().Be("ConfirmedFail");
        scannerGeneratedLeakResult.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        scannerGeneratedLeakResult.Reason.Should().Be("VictimTenantRowContentDisclosed");
        scannerGeneratedLeakResult.Evidence.Should().Contain("MatchedVictimTenantValues=[VictimArchiveTitleOne]");
        scannerGeneratedLeakResult.Evidence.Should().Contain("MatchedVictimTenantColumns=[Title]");

        // Case 3: Benign ID-less value object on attacker's own row -> Pass with Scope=RowsWithId.
        string valueObjSafeBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerOwnId:D}}",
                  "title": "AttackerOwnTitleTwo",
                  "status": "Published",
                  "summary": { "label": "StandardTierSummary", "currency": "USD" }
                }
              ]
            }
            """;
        IReadOnlyDictionary<string, FlowEntityRowSnapshot> safeSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                valueObjSafeBody,
                resourceFamilyHint: "items",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: newestVictimId.ToString("D"));
        IReadOnlyList<VictimTenantStringMatch> safeStringMatches = await FlowDataStateOracle
            .FindVictimTenantExclusiveStringMatchesAsync(
                provider,
                ownerSnapshot,
                victimStoredTenant: "tenant-a",
                attackerStoredTenant: "tenant-b",
                attackerResponseBody: valueObjSafeBody);

        safeStringMatches.Should().BeEmpty();

        FlowLawEvaluationResult valueObjResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: valueObjSafeBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: newestVictimId.ToString("D"),
            requestQueryOrRouteEcho: newestVictimId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerOwnId.ToString("D") },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            returnedElementSnapshots: safeSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerOwnId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true,
            ownerCreatedBaselineSnapshot: ownerSnapshot,
            victimTenantStringMatches: safeStringMatches);

        valueObjResult.Verdict.Should().Be("Pass");
        valueObjResult.Reason.Should().Be("AllReturnedRowsVerifiedAttackerTenant");
        valueObjResult.Evidence.Should().Contain("Scope=RowsWithId");
    }

    // =========================================================================
    // D1 Regression Tests (Wave 29n): BigTable Direct SQL Exclusion + Fixed Lists / Metadata
    // =========================================================================

    [Fact]
    public async Task D1_BigTableOver200Rows_SharedKindOnRow213_ExcludedByDirectSql_EmitsPassZeroCritical()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<D1ValueMatchBoardDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider provider = services.BuildServiceProvider();

        const string victimTenant = "11111111-1111-4111-8111-111111111111";
        const string attackerTenant = "22222222-2222-4222-8222-222222222222";
        Guid victimSeededId = Guid.Parse("10000000-0000-4000-8000-000000000001");
        Guid victimNewestId = Guid.Parse("10000000-0000-4000-8000-000000000999");
        Guid attackerOlderId = Guid.Parse("ffffffff-ffff-4fff-8fff-ffffffffffff");
        Guid attackerBaselineId = Guid.Parse("20000000-0000-4000-8000-000000000002");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            D1ValueMatchBoardDbContext db = seedScope.ServiceProvider.GetRequiredService<D1ValueMatchBoardDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.Boards.Add(new D1ValueMatchBoardEntity
            {
                Id = victimSeededId,
                TenantId = victimTenant,
                Title = "Victim older board",
                Kind = "Quarterly report"
            });
            for (int n = 0; n < 210; n++)
            {
                db.Boards.Add(new D1ValueMatchBoardEntity
                {
                    Id = new Guid(n + 1, 0, 0, new byte[8]),
                    TenantId = victimTenant,
                    Title = $"Victim filler {n}",
                    Kind = "General"
                });
            }

            db.Boards.Add(new D1ValueMatchBoardEntity
            {
                Id = victimNewestId,
                TenantId = victimTenant,
                Title = "Offer-k3x9",
                Kind = "General"
            });
            // Row #213 (beyond the old 200-row sampling cap): attacker's own row sharing Kind="Quarterly report".
            db.Boards.Add(new D1ValueMatchBoardEntity
            {
                Id = attackerOlderId,
                TenantId = attackerTenant,
                Title = "Attacker own older",
                Kind = "Quarterly report"
            });
            db.Boards.Add(new D1ValueMatchBoardEntity
            {
                Id = attackerBaselineId,
                TenantId = attackerTenant,
                Title = "Attacker baseline board",
                Kind = "General"
            });
            await db.SaveChangesAsync();
        }

        FlowEntityRowSnapshot ownerSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimNewestId.ToString("D"),
            resourceFamilyHint: "boards");
        FlowEntityRowSnapshot attackerBaselineSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            attackerBaselineId.ToString("D"),
            resourceFamilyHint: "boards",
            includeTableUniqueness: false);

        string attackerResponseBody = $$"""
            {
              "isSuccess": true,
              "data": [
                {"id": "{{attackerOlderId:D}}", "title": "Attacker own older", "kind": "Quarterly report"},
                {"id": "{{attackerBaselineId:D}}", "title": "Attacker baseline board", "kind": "General"}
              ]
            }
            """;

        IReadOnlyList<VictimTenantStringMatch> matches = await FlowDataStateOracle
            .FindVictimTenantExclusiveStringMatchesAsync(
                provider,
                ownerSnapshot,
                victimStoredTenant: victimTenant,
                attackerStoredTenant: attackerTenant,
                attackerResponseBody: attackerResponseBody);

        matches.Should().BeEmpty("direct full-table SQL exclusion must find attacker row #213 with Kind='Quarterly report'");

        // Also verify legacy CaptureVictimTenantExclusiveStringValuesAsync excludes shared Kind beyond row 200.
        IReadOnlySet<string> legacyValues = await FlowDataStateOracle
            .CaptureVictimTenantExclusiveStringValuesAsync(
                provider,
                ownerSnapshot,
                victimStoredTenant: victimTenant,
                attackerStoredTenant: attackerTenant);
        legacyValues.Should().NotContain("Quarterly report");
        legacyValues.Should().NotContain("General");

        IReadOnlyDictionary<string, FlowEntityRowSnapshot> elementSnapshots = await FlowDataStateOracle
            .CaptureReturnedCollectionElementSnapshotsAsync(
                provider,
                attackerResponseBody,
                resourceFamilyHint: "boards",
                callerTenantId: null, ownerSnapshot: ownerSnapshot,
                targetEntityId: victimNewestId.ToString("D"));

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: attackerResponseBody,
            ownerSnapshot: ownerSnapshot,
            targetEntityId: victimNewestId.ToString("D"),
            requestQueryOrRouteEcho: victimNewestId.ToString("D"),
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerBaselineId.ToString("D") },
            attackerTenantId: attackerTenant,
            attackerUserId: "user-b",
            victimTenantId: victimTenant,
            victimUserId: "user-a",
            isIdScopedRead: false,
            returnedElementSnapshots: elementSnapshots,
            attackerBaselineSnapshot: attackerBaselineSnapshot,
            attackerBaselineEntityId: attackerBaselineId.ToString("D"),
            requireAttackerBaselineForCollectionPass: true,
            ownerCreatedBaselineSnapshot: ownerSnapshot,
            victimTenantStringMatches: matches);

        result.Verdict.Should().Be("Pass");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        result.Reason.Should().Be("AllReturnedRowsVerifiedAttackerTenant");
        result.Evidence.Should().Contain("Scope=RowsWithId");
    }

    [Theory]
    [InlineData("PLAIN")]
    [InlineData("SMALLTABLE")]
    [InlineData("BIGTABLE")]
    [InlineData("KINDNAMES")]
    [InlineData("KINDOBJECTS")]
    [InlineData("METADATA")]
    public async Task D1_FixedKindsAndMetadataEndpoints_UnprovenStringMatch_EmitsNotEvaluatedVictimValueMatchUnprovenZeroCritical(string mode)
    {
        D1ValueMatchBoardStartup.CurrentMode = mode;
        bool sawListPassWithScope = false;

        foreach (ulong seed in new ulong[] { 0x53A314E71B678517UL, 0x99A4958C5EB6747DUL, 0x3AC01D8BA59C6969UL })
        {
            NoHyphenAuthAdapter authAdapter = new();
            await using MuonroiSecurityWebAppFactory<D1ValueMatchBoardStartup> factory = new(new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = seed,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 16,
                MaxSimulationRequests = 220
            };

            SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
                .ExecuteAsync(new SecurityScenarioContext
                {
                    HostContext = factory,
                    Graph = graph,
                    Client = client,
                    AuthAdapter = authAdapter,
                    Profile = SecurityAuditProfile.MuonroiEnterprise
                });

            result.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should()
                .BeEmpty($"mode={mode}, seed=0x{seed:X16} must produce 0 Critical/High findings on a properly tenant-filtered API");

            if (mode is "PLAIN" or "SMALLTABLE" or "BIGTABLE"
                && result.OracleVerifications.Any(static v =>
                    string.Equals(v.EndpointId, "GET /api/boards", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Persona, "CrossTenantAttacker", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && v.Details is not null
                    && v.Details.Contains("Scope=RowsWithId", StringComparison.Ordinal)))
            {
                sawListPassWithScope = true;
            }

            if (mode is "KINDNAMES" or "KINDOBJECTS" or "METADATA")
            {
                result.OracleVerifications
                    .Where(static v =>
                        string.Equals(v.Persona, "CrossTenantAttacker", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(v.Reason, "VictimValueMatchUnproven", StringComparison.OrdinalIgnoreCase))
                    .Should()
                    .OnlyContain(static v =>
                        string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                        && v.Details != null
                        && v.Details.Contains("MatchedVictimTenantColumns=[Kind]", StringComparison.Ordinal));
            }
        }

        if (mode is "PLAIN" or "SMALLTABLE" or "BIGTABLE")
        {
            sawListPassWithScope.Should().BeTrue($"mode={mode} must emit Pass with Scope=RowsWithId on GET /api/boards");
        }
    }

    [Fact]
    public async Task C9_BudgetExhausted_RecordsNotEvaluatedForAllReadBackEndpoints()
    {
        D1ValueMatchBoardStartup.CurrentMode = "PLAIN";
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<D1ValueMatchBoardStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x1049C05E16084866UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 2
        };

        SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
            .ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

        List<SecurityOracleVerificationRecord> c9Records = result.OracleVerifications
            .Where(static v => string.Equals(v.RuleId, MSecurityRuleIds.MSEC308, StringComparison.OrdinalIgnoreCase))
            .ToList();

        c9Records.Should().Contain(static v =>
            string.Equals(v.EndpointId, "GET /api/boards", StringComparison.OrdinalIgnoreCase)
            && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
            && string.Equals(v.Reason, "BudgetExhausted", StringComparison.OrdinalIgnoreCase));
        c9Records.Should().Contain(static v =>
            string.Equals(v.EndpointId, "GET /api/boards/metadata", StringComparison.OrdinalIgnoreCase)
            && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
            && string.Equals(v.Reason, "BudgetExhausted", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // D1 Minimal App: GUID Boards with Fixed Kinds, Metadata Endpoint, and >200 Rows
    // =========================================================================

    public sealed class D1ValueMatchBoardEntity
    {
        public Guid Id { get; set; }

        public string Kind { get; set; } = "General";

        public string TenantId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public int CategoryId { get; set; } = 1;
    }

    public sealed class D1ValueMatchBoardDbContext(DbContextOptions<D1ValueMatchBoardDbContext> options) : DbContext(options)
    {
        public DbSet<D1ValueMatchBoardEntity> Boards => Set<D1ValueMatchBoardEntity>();

        public DbSet<IntKeyLabelEntity> Labels => Set<IntKeyLabelEntity>();
    }

    [ApiController]
    [Authorize]
    [Route("api/boards")]
    public sealed class D1ValueMatchBoardsController(D1ValueMatchBoardDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateIntKeyBoardRequest req, CancellationToken ct)
        {
            D1ValueMatchBoardEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = User.FindFirstValue("tenant_id") ?? string.Empty,
                Title = req.Title
            };
            db.Boards.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/boards/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpGet("metadata")]
        public IActionResult Metadata()
        {
            string[] keys = string.Equals(D1ValueMatchBoardStartup.CurrentMode, "METADATA", StringComparison.Ordinal)
                ? ["General", "Quarterly report", "Maintenance"]
                : ["General"];
            return Ok(new { isSuccess = true, data = new { allKeys = keys.Select(static k => new { value = k, label = k }) } });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<D1ValueMatchBoardEntity> rows = await db.Boards.AsNoTracking()
                .Where(x => x.TenantId == tenant)
                .ToListAsync(ct);
            string[] kinds = ["General", "Quarterly report", "Maintenance"];
            string mode = D1ValueMatchBoardStartup.CurrentMode;

            if (mode is "SMALLTABLE" or "BIGTABLE")
            {
                return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, title = r.Title, kind = r.Kind }) });
            }

            if (string.Equals(mode, "KINDNAMES", StringComparison.Ordinal))
            {
                return Ok(new { isSuccess = true, data = new { items = rows.Select(static r => new { id = r.Id, title = r.Title, kind = r.Kind }), kinds } });
            }

            if (string.Equals(mode, "KINDOBJECTS", StringComparison.Ordinal))
            {
                return Ok(new { isSuccess = true, data = new { items = rows.Select(static r => new { id = r.Id, title = r.Title, kind = r.Kind }), kinds = kinds.Select(static k => new { name = k }) } });
            }

            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, title = r.Title }) });
        }
    }

    public sealed class D1ValueMatchBoardStartup
    {
        public static string CurrentMode { get; set; } = "PLAIN";

        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<D1ValueMatchBoardDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(D1ValueMatchBoardsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                D1ValueMatchBoardDbContext db = scope.ServiceProvider.GetRequiredService<D1ValueMatchBoardDbContext>();
                db.Database.EnsureCreated();
                db.Labels.AddRange(new IntKeyLabelEntity { Name = "News" }, new IntKeyLabelEntity { Name = "Offers" });
                db.Boards.Add(new D1ValueMatchBoardEntity
                {
                    Id = Guid.NewGuid(),
                    Title = "Victim older board",
                    TenantId = "11111111-1111-4111-8111-111111111111",
                    Kind = "Quarterly report"
                });

                if (CurrentMode is "SMALLTABLE" or "BIGTABLE")
                {
                    db.SaveChanges();
                    int fillerCount = string.Equals(CurrentMode, "BIGTABLE", StringComparison.Ordinal) ? 210 : 3;
                    for (int n = 0; n < fillerCount; n++)
                    {
                        db.Boards.Add(new D1ValueMatchBoardEntity
                        {
                            Id = new Guid(n + 1, 0, 0, new byte[8]),
                            Title = $"Victim filler {n}",
                            TenantId = "11111111-1111-4111-8111-111111111111",
                            Kind = "General"
                        });
                        db.SaveChanges();
                    }

                    db.Boards.Add(new D1ValueMatchBoardEntity
                    {
                        Id = Guid.Parse("ffffffff-ffff-4fff-8fff-ffffffffffff"),
                        Title = "Attacker own older",
                        TenantId = "22222222-2222-4222-8222-222222222222",
                        Kind = "Quarterly report"
                    });
                }

                db.SaveChanges();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // C1 Minimal App: Integer-Key Boards + Global Labels (PLAIN / TWOARRAYS / NESTED)
    // =========================================================================

    public sealed class IntKeyBoardEntity
    {
        public int Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public int CategoryId { get; set; } = 1;
    }

    public sealed class IntKeyLabelEntity
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public sealed class IntKeyBoardDbContext(DbContextOptions<IntKeyBoardDbContext> options) : DbContext(options)
    {
        public DbSet<IntKeyBoardEntity> Boards => Set<IntKeyBoardEntity>();

        public DbSet<IntKeyLabelEntity> Labels => Set<IntKeyLabelEntity>();
    }

    public sealed class CreateIntKeyBoardRequest
    {
        public string Title { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/boards")]
    public sealed class IntKeyBoardsController(IntKeyBoardDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateIntKeyBoardRequest req, CancellationToken ct)
        {
            IntKeyBoardEntity entity = new()
            {
                TenantId = User.FindFirstValue("tenant_id") ?? string.Empty,
                Title = req.Title
            };
            db.Boards.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/boards/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<IntKeyBoardEntity> rows = await db.Boards.AsNoTracking().Where(x => x.TenantId == tenant).ToListAsync(ct);
            var labels = (await db.Labels.AsNoTracking().ToListAsync(ct))
                .Select(static x => new { id = x.Id, name = x.Name })
                .ToList();
            if (string.Equals(IntKeyBoardStartup.CurrentMode, "TWOARRAYS", StringComparison.Ordinal))
            {
                return Ok(new { isSuccess = true, data = new { items = rows.Select(static r => new { id = r.Id, title = r.Title }), categories = labels } });
            }

            if (string.Equals(IntKeyBoardStartup.CurrentMode, "NESTED", StringComparison.Ordinal))
            {
                return Ok(new { isSuccess = true, data = rows.Select(r => new { id = r.Id, title = r.Title, category = labels[0] }) });
            }

            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, title = r.Title }) });
        }
    }

    public sealed class IntKeyBoardStartup
    {
        public static string CurrentMode { get; set; } = "PLAIN";

        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<IntKeyBoardDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(IntKeyBoardsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                IntKeyBoardDbContext db = scope.ServiceProvider.GetRequiredService<IntKeyBoardDbContext>();
                db.Database.EnsureCreated();
                db.Labels.AddRange(new IntKeyLabelEntity { Name = "News" }, new IntKeyLabelEntity { Name = "Offers" });
                db.SaveChanges();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // C2 Minimal App: GUID Boards with NULL / System Shared Rows Ordered Last
    // =========================================================================

    public sealed class GuidSharedBoardEntity
    {
        public Guid Id { get; set; }

        public string? TenantId { get; set; }

        public string Title { get; set; } = string.Empty;

        public int CategoryId { get; set; } = 1;
    }

    public sealed class GuidSharedBoardDbContext(DbContextOptions<GuidSharedBoardDbContext> options) : DbContext(options)
    {
        public DbSet<GuidSharedBoardEntity> Boards => Set<GuidSharedBoardEntity>();

        public DbSet<IntKeyLabelEntity> Labels => Set<IntKeyLabelEntity>();
    }

    [ApiController]
    [Authorize]
    [Route("api/boards")]
    public sealed class GuidSharedBoardsController(GuidSharedBoardDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateIntKeyBoardRequest req, CancellationToken ct)
        {
            GuidSharedBoardEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = User.FindFirstValue("tenant_id") ?? string.Empty,
                Title = req.Title
            };
            db.Boards.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/boards/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            string mode = GuidSharedBoardStartup.CurrentMode;
            List<GuidSharedBoardEntity> rows = await db.Boards.AsNoTracking()
                .Where(x => x.TenantId == tenant
                    || (mode == "NULLSHARED" && x.TenantId == null)
                    || (mode == "SYSSHARED" && x.TenantId == "00000000-0000-0000-0000-000000000000"))
                .ToListAsync(ct);
            rows = rows.OrderBy(x => x.TenantId == tenant ? 0 : 1).ToList();
            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, title = r.Title }) });
        }
    }

    public sealed class GuidSharedBoardStartup
    {
        public static string CurrentMode { get; set; } = "PLAIN";

        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<GuidSharedBoardDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(GuidSharedBoardsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                GuidSharedBoardDbContext db = scope.ServiceProvider.GetRequiredService<GuidSharedBoardDbContext>();
                db.Database.EnsureCreated();
                db.Labels.AddRange(new IntKeyLabelEntity { Name = "News" }, new IntKeyLabelEntity { Name = "Offers" });
                db.Boards.AddRange(
                    new GuidSharedBoardEntity { Id = Guid.NewGuid(), Title = "Platform notice one", TenantId = null },
                    new GuidSharedBoardEntity { Id = Guid.NewGuid(), Title = "Platform notice two", TenantId = "00000000-0000-0000-0000-000000000000" });
                db.SaveChanges();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // Wave 29o Core Engine Permanent Regression Tests (H1, H2, H3, H4, H9)
    // =========================================================================

    [Theory]
    [InlineData("CATALOG")]
    [InlineData("CATALOGPOST")]
    public async Task H1_TenantlessCatalog_NoFkToTenantTable_EmitsNotEvaluatedNoTenantDiscriminator_ZeroCriticalZeroPass(string mode)
    {
        TenantlessCatalogStartup.CurrentMode = mode;
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<TenantlessCatalogStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });
        using HttpClient client = factory.CreateClient();

        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x53A314E71B678517UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 12,
            MaxSimulationRequests = 160
        };

        SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
            .ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

        result.Findings
            .Where(static f => f.Severity >= MSecuritySeverity.High)
            .Should().BeEmpty($"H1 ({mode}): tenantless catalog with no FK to a tenant table must emit 0 Critical/High findings");

        List<SecurityOracleVerificationRecord> crossTenantGetRows = result.OracleVerifications
            .Where(static r => r.EndpointId.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.Ordinal))
            .ToList();

        crossTenantGetRows
            .Where(static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty($"H1 ({mode}): tenantless catalog without declared shared scope must emit 0 false Pass verdicts");

        if (string.Equals(mode, "CATALOGPOST", StringComparison.Ordinal))
        {
            crossTenantGetRows.Should().Contain(
                static r => string.Equals(r.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.Reason, "NoTenantDiscriminator", StringComparison.Ordinal),
                "H1 (CATALOGPOST): tenantless catalog must be explicitly recorded as NotEvaluated: NoTenantDiscriminator");
        }
    }

    [Fact]
    public async Task H1_SingleTenantProfile_SkipsCrossTenantChecks_ZeroCrossTenantFindings()
    {
        TenantlessCatalogStartup.CurrentMode = "CATALOGPOST";
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<TenantlessCatalogStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });
        using HttpClient client = factory.CreateClient();

        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.SingleTenant,
            SimulationSeed = 0x53A314E71B678517UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 12,
            MaxSimulationRequests = 160
        };

        SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
            .ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.SingleTenant
            });

        result.OracleVerifications
            .Where(static r => string.Equals(r.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.Ordinal))
            .Should().BeEmpty("H1 Part B: SingleTenant profile must skip all CrossTenantAttacker checks");

        result.PersonaOperationalStatuses
            .Where(static p => string.Equals(p.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.Ordinal))
            .Should().BeEmpty("H1 Part B: SingleTenant profile must exclude CrossTenantAttacker from operational preflight");

        result.Findings
            .Where(static f => f.Severity >= MSecuritySeverity.High)
            .Should().BeEmpty("H1 Part B: SingleTenant profile must produce zero cross-tenant findings");
    }

    [Theory]
    [InlineData("Folder", "CHILDLEAK")]
    [InlineData("Folder", "CHILDOK")]
    [InlineData("Workspace", "CHILDLEAK")]
    [InlineData("Workspace", "CHILDOK")]
    public async Task H1_H9_ChildTableWithWorkspaceParent_CatchesLeakAndPassesFiltered(string parentKind, string mode)
    {
        ChildParentTenantStartup.CurrentMode = mode;
        NoHyphenAuthAdapter authAdapter = new();
        SecurityDeepSimulationModuleResult result;

        if (string.Equals(parentKind, "Folder", StringComparison.Ordinal))
        {
            await using MuonroiSecurityWebAppFactory<FolderChildTenantStartup> factory = new(new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x53A314E71B678517UL,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 12,
                MaxSimulationRequests = 180
            };
            result = await new CombinatorialFlowMatrixRunner(opts)
                .ExecuteAsync(new SecurityScenarioContext
                {
                    HostContext = factory,
                    Graph = graph,
                    Client = client,
                    AuthAdapter = authAdapter,
                    Profile = SecurityAuditProfile.MuonroiEnterprise
                });
        }
        else
        {
            await using MuonroiSecurityWebAppFactory<WorkspaceChildTenantStartup> factory = new(new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x53A314E71B678517UL,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 12,
                MaxSimulationRequests = 180
            };
            result = await new CombinatorialFlowMatrixRunner(opts)
                .ExecuteAsync(new SecurityScenarioContext
                {
                    HostContext = factory,
                    Graph = graph,
                    Client = client,
                    AuthAdapter = authAdapter,
                    Profile = SecurityAuditProfile.MuonroiEnterprise
                });
        }

        if (string.Equals(mode, "CHILDLEAK", StringComparison.Ordinal))
        {
            result.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303
                    && f.Severity == MSecuritySeverity.High
                    && f.Message.Contains("ParentFkOwnershipUnconfirmed", StringComparison.OrdinalIgnoreCase)
                    && (f.Evidence ?? string.Empty).Contains("RequiredFk:", StringComparison.OrdinalIgnoreCase),
                $"H1+H9 ({parentKind}/{mode}): child table linked via unconfirmed parent FK must catch cross-tenant leak at High with ParentFkOwnershipUnconfirmed label and FK path");

            result.Findings
                .Where(static f => f.Severity == MSecuritySeverity.Critical)
                .Should().BeEmpty($"H1+H9 ({parentKind}/{mode}): unconfirmed parent FK without app SQL filter or user declaration must emit 0 Critical findings");

            result.OracleVerifications
                .Where(static r => string.Equals(r.Reason, "VictimRowNotTenantOwned", StringComparison.Ordinal)
                    || string.Equals(r.Reason, "NoTenantDiscriminator", StringComparison.Ordinal))
                .Should().BeEmpty($"H1+H9 ({parentKind}/{mode}): child table with FK to tenant parent must not be skipped");
        }
        else
        {
            result.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should().BeEmpty($"H1+H9 ({parentKind}/{mode}): properly tenant-filtered child table must emit 0 Critical/High findings");

            result.OracleVerifications.Should().Contain(
                static r => r.EndpointId.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.Ordinal)
                    && string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"H1+H9 ({parentKind}/{mode}): properly filtered child table must pass cross-tenant verification");
        }
    }

    [Fact]
    public void H2_GraphDrivenResourceFamily_SeparatesNamespaceSubResources_WithoutHardcodedPrefixes()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "GraphDrivenFamilyTestApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/administrator/role",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/administrator/role" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/administrator/role",
                    Transport = new MApiTransportMetadata { HttpMethod = "PATCH", RouteTemplate = "/api/v1/administrator/role" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/administrator/admin-feature/{featureId}",
                    Transport = new MApiTransportMetadata { HttpMethod = "DELETE", RouteTemplate = "/api/v1/administrator/admin-feature/{featureId}" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/administrator/eport-roles/create-or-update-eport-role",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/administrator/eport-roles/create-or-update-eport-role" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/administrator/sync-eport-account/status/{jobId}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/administrator/sync-eport-account/status/{jobId}" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/mdm/ports",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/mdm/ports" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/mdm/ports/{code}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/mdm/ports/{code}" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/mdm/vessels",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/mdm/vessels" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/mdm/vessels/{code}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/mdm/vessels/{code}" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/boards",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/boards" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/boards",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/boards" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/boards/metadata",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/boards/metadata" }
                }
            ]
        };

        ResourceFlowGraph flowGraph = new ResourceFlowGraphBuilder().Build(graph);

        flowGraph.Families.Should().ContainKey("administrator/role");
        flowGraph.Families.Should().ContainKey("administrator/admin-feature");
        flowGraph.Families.Should().ContainKey("administrator/eport-roles");
        flowGraph.Families.Should().ContainKey("administrator/sync-eport-account");
        flowGraph.Families.Should().NotContainKey("administrator");

        flowGraph.Families.Should().ContainKey("mdm/ports");
        flowGraph.Families.Should().ContainKey("mdm/vessels");
        flowGraph.Families.Should().NotContainKey("mdm");
        flowGraph.Families["mdm/ports"].SingularName.Should().Be("port");
        flowGraph.Families["mdm/vessels"].SingularName.Should().Be("vessel");

        flowGraph.Families.Should().ContainKey("boards");
        flowGraph.Families["boards"].Endpoints
            .Select(static n => n.Endpoint.EndpointId)
            .Should().Contain(["POST /api/boards", "GET /api/boards", "GET /api/boards/metadata"]);
        flowGraph.Families.Should().NotContainKey("boards/metadata");
    }

    [Fact]
    public async Task H3_CreateAuthenticatedRequestAsync_PopulatesRequiredRolesAndPermissions()
    {
        CapturingRolePermissionAuthAdapter capturingAdapter = new();
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "PUT /api/v1/mdm/ports/{code}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RouteTemplate = "/api/v1/mdm/ports/{code}"
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                Roles = ["mdm.manage"],
                Permissions =
                [
                    new MPermissionRequirementDescriptor
                    {
                        PermissionName = "Ports.Write",
                        SourceAttribute = "AuthorizePermissionAttribute"
                    }
                ]
            }
        };

        ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new();
        SecurityScenarioContext context = new()
        {
            HostContext = new MinimalTestHostContext(sp, client),
            Graph = new MApiSecurityGraph { Endpoints = [endpoint] },
            Client = client,
            AuthAdapter = capturingAdapter
        };

        using HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
            HttpMethod.Put,
            "/api/v1/mdm/ports/VNCTL",
            SecurityPersonaDescriptor.AuthorizedOwner,
            endpoint,
            jsonBody: """{"name":"Cat Lai"}""");

        request.Should().NotBeNull();
        capturingAdapter.LastRequest.Should().NotBeNull();
        capturingAdapter.LastRequest!.RequiredRoles.Should().ContainSingle().Which.Should().Be("mdm.manage");
        capturingAdapter.LastRequest.RequiredPermissions.Should().ContainSingle().Which.Should().Be("Ports.Write");
    }

    [Fact]
    public async Task H4_OperationalPreflight_AllowsAuthScopedGetAndPromotesLive2xxPersona()
    {
        // Part 1: Auth-scoped parameterless GET (classified as PrivilegeSession) must be eligible for Priority 1 preflight.
        H4AuthGetStartup.DenyFirstNonOwnerCall = false;
        H4MultiPersonaAuthAdapter authAdapter = new();
        await using (MuonroiSecurityWebAppFactory<H4AuthGetStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        }))
        {
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.SingleTenant,
                SimulationSeed = 0x53A314E71B678517UL,
                EnableAdaptiveRandomWalk = false,
                MaxSimulationRequests = 80
            };

            SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
                .ExecuteAsync(new SecurityScenarioContext
                {
                    HostContext = factory,
                    Graph = graph,
                    Client = client,
                    AuthAdapter = authAdapter,
                    Profile = SecurityAuditProfile.SingleTenant
                });

            result.PersonaOperationalStatuses.Should().Contain(
                static p => string.Equals(p.Persona, nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole), StringComparison.Ordinal)
                    && p.IsOperational
                    && string.Equals(p.ProbeEndpointId, "GET /api/v1/auth/user-configs", StringComparison.OrdinalIgnoreCase),
                "H4: parameterless GET under /auth/* must verify InsufficientPermissionOrRole as operational");

            result.PersonaOperationalStatuses.Should().Contain(
                static p => string.Equals(p.Persona, nameof(SecurityPersonaDescriptor.IntraTenantNonOwner), StringComparison.Ordinal)
                    && p.IsOperational
                    && string.Equals(p.ProbeEndpointId, "GET /api/v1/auth/user-configs", StringComparison.OrdinalIgnoreCase),
                "H4: parameterless GET under /auth/* must verify IntraTenantNonOwner as operational");
        }

        // Part 2: If preflight gets 403 first and a subsequent live authenticated request returns clean 200,
        // SendStepAsync must promote the persona to operational live.
        H4AuthGetStartup.DenyFirstNonOwnerCall = true;
        H4AuthGetStartup.ResetCounters();
        H4MultiPersonaAuthAdapter singleNonOwnerAdapter = new(includeInsufficientRole: false);
        await using (MuonroiSecurityWebAppFactory<H4AuthGetStartup> factory2 = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        }))
        {
            using HttpClient client2 = factory2.CreateClient();
            MApiSecurityGraph graph2 = new ApiAnatomyScanner().Scan(factory2.Services);
            MuonroiSecurityTestOptions opts2 = new()
            {
                AuthAdapter = singleNonOwnerAdapter,
                Profile = SecurityAuditProfile.SingleTenant,
                SimulationSeed = 0x53A314E71B678517UL,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 16,
                MaxSimulationRequests = 160
            };

            SecurityDeepSimulationModuleResult result2 = await new CombinatorialFlowMatrixRunner(opts2)
                .ExecuteAsync(new SecurityScenarioContext
                {
                    HostContext = factory2,
                    Graph = graph2,
                    Client = client2,
                    AuthAdapter = singleNonOwnerAdapter,
                    Profile = SecurityAuditProfile.SingleTenant
                });

            result2.PersonaOperationalStatuses.Should().Contain(
                static p => string.Equals(p.Persona, nameof(SecurityPersonaDescriptor.IntraTenantNonOwner), StringComparison.Ordinal)
                    && p.IsOperational,
                "H4: any live authenticated 2xx for a non-owner persona must promote it to operational");
        }
    }

    // --- Test fixtures for Wave 29o (H1, H3, H4, H9) ---

    public sealed class TenantlessCatalogBoardEntity
    {
        public Guid Id { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public int CategoryId { get; set; } = 1;
    }

    public sealed class TenantlessCatalogDbContext(DbContextOptions<TenantlessCatalogDbContext> options) : DbContext(options)
    {
        public DbSet<TenantlessCatalogBoardEntity> Boards => Set<TenantlessCatalogBoardEntity>();

        public DbSet<IntKeyLabelEntity> Labels => Set<IntKeyLabelEntity>();
    }

    [ApiController]
    [Authorize]
    [Route("api/boards")]
    public sealed class TenantlessCatalogController(TenantlessCatalogDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateIntKeyBoardRequest req, CancellationToken ct)
        {
            if (string.Equals(TenantlessCatalogStartup.CurrentMode, "CATALOG", StringComparison.Ordinal))
            {
                return StatusCode(403, new { isSuccess = false, errorCode = "ROLE_REQUIRED" });
            }

            TenantlessCatalogBoardEntity entity = new()
            {
                Id = Guid.NewGuid(),
                Code = "C" + Guid.NewGuid().ToString("N")[..5],
                Title = req.Title
            };
            db.Boards.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/boards/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, code = entity.Code, title = entity.Title } });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            List<TenantlessCatalogBoardEntity> rows = await db.Boards.AsNoTracking().OrderBy(static x => x.Code).ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, code = r.Code, title = r.Title }) });
        }
    }

    public sealed class TenantlessCatalogStartup
    {
        public static string CurrentMode { get; set; } = "CATALOGPOST";

        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<TenantlessCatalogDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(TenantlessCatalogController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                TenantlessCatalogDbContext db = scope.ServiceProvider.GetRequiredService<TenantlessCatalogDbContext>();
                db.Database.EnsureCreated();
                db.Labels.AddRange(new IntKeyLabelEntity { Name = "News" }, new IntKeyLabelEntity { Name = "Offers" });
                db.Boards.AddRange(
                    new TenantlessCatalogBoardEntity { Id = Guid.NewGuid(), Code = "VNCTL", Title = "Cat Lai Terminal" },
                    new TenantlessCatalogBoardEntity { Id = Guid.NewGuid(), Code = "SGSIN", Title = "Singapore Port" });
                db.SaveChanges();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public static class ChildParentTenantStartup
    {
        public static string CurrentMode { get; set; } = "CHILDLEAK";
    }

    public sealed class TenantFolderEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;
    }

    public sealed class FolderChildBoardEntity
    {
        public Guid Id { get; set; }

        public Guid FolderId { get; set; }

        public TenantFolderEntity? Folder { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    public sealed class FolderChildDbContext(DbContextOptions<FolderChildDbContext> options) : DbContext(options)
    {
        public DbSet<FolderChildBoardEntity> Boards => Set<FolderChildBoardEntity>();

        public DbSet<TenantFolderEntity> Folders => Set<TenantFolderEntity>();
    }

    [ApiController]
    [Authorize]
    [Route("api/boards")]
    public sealed class FolderChildBoardsController(FolderChildDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateIntKeyBoardRequest req, CancellationToken ct)
        {
            FolderChildBoardEntity entity = new()
            {
                Id = Guid.NewGuid(),
                Folder = new TenantFolderEntity { Id = Guid.NewGuid(), TenantId = User.FindFirstValue("tenant_id") ?? string.Empty },
                Code = "F" + Guid.NewGuid().ToString("N")[..5],
                Title = req.Title
            };
            db.Boards.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/boards/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            bool leak = string.Equals(ChildParentTenantStartup.CurrentMode, "CHILDLEAK", StringComparison.Ordinal);
            List<FolderChildBoardEntity> rows = await db.Boards.AsNoTracking()
                .Where(x => leak || (x.Folder != null && x.Folder.TenantId == tenant))
                .OrderBy(static x => x.Code)
                .ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, code = r.Code, title = r.Title }) });
        }
    }

    public sealed class FolderChildTenantStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<FolderChildDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(FolderChildBoardsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                FolderChildDbContext db = scope.ServiceProvider.GetRequiredService<FolderChildDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class TenantWorkspaceEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;
    }

    public sealed class WorkspaceChildBoardEntity
    {
        public Guid Id { get; set; }

        public Guid WorkspaceId { get; set; }

        public TenantWorkspaceEntity? Workspace { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    public sealed class WorkspaceChildDbContext(DbContextOptions<WorkspaceChildDbContext> options) : DbContext(options)
    {
        public DbSet<WorkspaceChildBoardEntity> Boards => Set<WorkspaceChildBoardEntity>();

        public DbSet<TenantWorkspaceEntity> Workspaces => Set<TenantWorkspaceEntity>();
    }

    [ApiController]
    [Authorize]
    [Route("api/boards")]
    public sealed class WorkspaceChildBoardsController(WorkspaceChildDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateIntKeyBoardRequest req, CancellationToken ct)
        {
            WorkspaceChildBoardEntity entity = new()
            {
                Id = Guid.NewGuid(),
                Workspace = new TenantWorkspaceEntity { Id = Guid.NewGuid(), TenantId = User.FindFirstValue("tenant_id") ?? string.Empty },
                Code = "W" + Guid.NewGuid().ToString("N")[..5],
                Title = req.Title
            };
            db.Boards.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/boards/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            bool leak = string.Equals(ChildParentTenantStartup.CurrentMode, "CHILDLEAK", StringComparison.Ordinal);
            List<WorkspaceChildBoardEntity> rows = await db.Boards.AsNoTracking()
                .Where(x => leak || (x.Workspace != null && x.Workspace.TenantId == tenant))
                .OrderBy(static x => x.Code)
                .ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, code = r.Code, title = r.Title }) });
        }
    }

    public sealed class WorkspaceChildTenantStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<WorkspaceChildDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(WorkspaceChildBoardsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                WorkspaceChildDbContext db = scope.ServiceProvider.GetRequiredService<WorkspaceChildDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class CapturingRolePermissionAuthAdapter : ISecurityAuthAdapter
    {
        public SecurityPersonaAuthRequest? LastRequest { get; private set; }

        public string SchemeName => "CapturingTestAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => true;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = "test-token"
            });
        }
    }

    private sealed class MinimalTestHostContext(IServiceProvider services, HttpClient client) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => client;
    }

    private sealed class H4MultiPersonaAuthAdapter(bool includeInsufficientRole = true) : ISecurityAuthAdapter
    {
        private const string Secret = "wave29o-h4-test-secret-0123456789";

        public string SchemeName => "H4MultiPersonaJwt";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => true,
            SecurityPersonaDescriptor.IntraTenantNonOwner => true,
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => includeInsufficientRole,
            _ => false
        };

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            (string sub, string role) = request.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => ("owner-a", "Admin"),
                SecurityPersonaDescriptor.IntraTenantNonOwner => ("nonowner-b", "User"),
                _ => ("lowpriv-c", "User")
            };

            string header = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["sub"] = sub,
                ["tenant_id"] = "tenant-a",
                ["role"] = role,
                ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
            }))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(Secret));
            string sig = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{header}.{payload}")))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = $"{header}.{payload}.{sig}",
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = "tenant-a"
            });
        }
    }

    [ApiController]
    [Authorize]
    public sealed class H4AuthGetController : ControllerBase
    {
        [HttpGet("api/v1/auth/user-configs")]
        public IActionResult GetUserConfigs()
        {
            string sub = User.FindFirstValue("sub") ?? string.Empty;
            if (H4AuthGetStartup.DenyFirstNonOwnerCall && string.Equals(sub, "nonowner-b", StringComparison.Ordinal))
            {
                int count = Interlocked.Increment(ref H4AuthGetStartup.NonOwnerAuthConfigCalls);
                if (count == 1)
                {
                    return Forbid();
                }
            }

            return Ok(new { isSuccess = true, data = new { user = sub, theme = "dark" } });
        }

        [HttpGet("api/v1/admin-items")]
        [Authorize(Roles = "Admin")]
        public IActionResult GetAdminItems()
            => Ok(new { isSuccess = true, data = new[] { new { id = "item-1", name = "Admin Item" } } });
    }

    public sealed class H4AuthGetStartup
    {
        public static bool DenyFirstNonOwnerCall { get; set; }

        public static int NonOwnerAuthConfigCalls;

        public static void ResetCounters() => Interlocked.Exchange(ref NonOwnerAuthConfigCalls, 0);

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(H4AuthGetController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class SingleControllerFeatureProvider(Type controllerType)
        : Microsoft.AspNetCore.Mvc.ApplicationParts.IApplicationFeatureProvider<Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature>
    {
        public void PopulateFeature(
            IEnumerable<Microsoft.AspNetCore.Mvc.ApplicationParts.ApplicationPart> parts,
            Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature feature)
        {
            feature.Controllers.Add(controllerType.GetTypeInfo());
        }
    }

    // =========================================================================
    // Wave 29p Permanent Regressions: J0, J1, J2, J3, J10
    // =========================================================================

    [Fact]
    public void J0_CrossTenantOwnershipResolverAndVerdictGate_CoversAllOwnershipKindsAndProofGates()
    {
        // 1. Direct tenant column -> Tenant(tenant-a); Read & Write approved only when proof holds.
        FlowEntityRowSnapshot directTenantRow = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Orders",
            EntityTypeName: "OrderEntity",
            KeyValue: "row-1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "row-1",
                ["TenantId"] = "tenant-a",
                ["Title"] = "Confidential-x9"
            },
            HasDbTenantScopePath: true,
            TenantScopeEvaluatedFromModel: true);

        RowOwnershipResolution directRes = CrossTenantOwnershipResolver.ResolveRowOwnership(
            directTenantRow,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");
        directRes.Kind.Should().Be(RowOwnershipKind.Tenant);
        directRes.TenantId.Should().Be("tenant-a");
        directRes.Reason.Should().Be("DirectTenantColumn");
        directRes.IsOwnedByVictimTenant("tenant-a").Should().BeTrue();
        directRes.IsOwnedByVictimTenant("tenant-b").Should().BeFalse();

        CrossTenantGateDecision readApproved = CrossTenantVerdictGate.EvaluateRead(
            directTenantRow,
            hasExactRowIdentityOrCanaryProof: true,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");
        readApproved.AllowCritical.Should().BeTrue();
        readApproved.Verdict.Should().Be("ConfirmedFail");
        readApproved.MaxAllowedSeverity.Should().Be(MSecuritySeverity.Critical);

        CrossTenantGateDecision readMissingProof = CrossTenantVerdictGate.EvaluateRead(
            directTenantRow,
            hasExactRowIdentityOrCanaryProof: false,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");
        readMissingProof.AllowCritical.Should().BeFalse();
        readMissingProof.Verdict.Should().Be("NotEvaluated");
        readMissingProof.Reason.Should().Be("InsufficientRowIdentityProof");

        CrossTenantGateDecision writeMissingMutation = CrossTenantVerdictGate.EvaluateWrite(
            directTenantRow,
            hasVerifiedTargetRowMutation: false,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");
        writeMissingMutation.AllowCritical.Should().BeFalse();
        writeMissingMutation.Verdict.Should().Be("NotEvaluated");
        writeMissingMutation.Reason.Should().Be("AttackSucceededNoDbStateChange");

        // 2. Renamed direct tenant column (SiteCode) -> value-first Tenant(tenant-a).
        FlowEntityRowSnapshot renamedDirectRow = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Records",
            EntityTypeName: "RecordEntity",
            KeyValue: "row-2",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "row-2",
                ["SiteCode"] = "tenant-a"
            },
            HasDbTenantScopePath: false,
            TenantScopeEvaluatedFromModel: true);
        RowOwnershipResolution renamedRes = CrossTenantOwnershipResolver.ResolveRowOwnership(
            renamedDirectRow,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");
        renamedRes.Kind.Should().Be(RowOwnershipKind.Tenant);
        renamedRes.TenantId.Should().Be("tenant-a");
        renamedRes.Reason.Should().Be("DirectTenantColumn");

        // 3. Required structural parent FK (both hint-named parent TenantId and renamed parent SiteCode).
        FlowEntityRowSnapshot parentFkRow = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "ChildItems",
            EntityTypeName: "ChildItemEntity",
            KeyValue: "child-1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "child-1",
                ["ParentId"] = "parent-1"
            },
            HasDbTenantScopePath: true,
            TenantScopeEvaluatedFromModel: true,
            ResolvedParentTenantId: "tenant-a",
            TenantOwnershipPath: "RequiredFk:ChildItems.ParentId->Parents.TenantId");
        RowOwnershipResolution parentFkRes = CrossTenantOwnershipResolver.ResolveRowOwnership(
            parentFkRow,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");
        parentFkRes.Kind.Should().Be(RowOwnershipKind.Tenant);
        parentFkRes.TenantId.Should().Be("tenant-a");
        parentFkRes.Reason.Should().Be("RequiredParentFkTenant");

        FlowEntityRowSnapshot parentRenamedFkRow = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "ChildItems",
            EntityTypeName: "ChildItemEntity",
            KeyValue: "child-2",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "child-2",
                ["ParentId"] = "parent-2"
            },
            HasDbTenantScopePath: false,
            TenantScopeEvaluatedFromModel: true,
            ResolvedParentTenantId: null,
            TenantOwnershipPath: "RequiredFk:ChildItems.ParentId->Parents",
            ResolvedParentRowValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "parent-2",
                ["SiteCode"] = "tenant-a"
            });
        RowOwnershipResolution parentRenamedRes = CrossTenantOwnershipResolver.ResolveRowOwnership(
            parentRenamedFkRow,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");
        parentRenamedRes.Kind.Should().Be(RowOwnershipKind.Tenant);
        parentRenamedRes.TenantId.Should().Be("tenant-a");
        parentRenamedRes.Reason.Should().Be("RequiredParentFkTenant");

        // 4. Null / system-sentinel tenant -> Shared (VictimRowNotTenantOwned), blocked by gate.
        FlowEntityRowSnapshot systemSentinelRow = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Orders",
            EntityTypeName: "OrderEntity",
            KeyValue: "sys-1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "sys-1",
                ["TenantId"] = "00000000-0000-0000-0000-000000000000"
            },
            HasDbTenantScopePath: true,
            TenantScopeEvaluatedFromModel: true);
        CrossTenantGateDecision sentinelGate = CrossTenantVerdictGate.EvaluateWrite(
            systemSentinelRow,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: "11111111-1111-4111-8111-111111111111",
            attackerTenantId: "22222222-2222-4222-8222-222222222222");
        sentinelGate.AllowCritical.Should().BeFalse();
        sentinelGate.Ownership.Kind.Should().Be(RowOwnershipKind.Shared);
        sentinelGate.Reason.Should().Be("VictimRowNotTenantOwned");

        // 5. Tenantless catalog row (no tenant column, no required parent FK) -> Unknown (NoTenantDiscriminator).
        FlowEntityRowSnapshot tenantlessRow = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "CatalogItems",
            EntityTypeName: "CatalogItemEntity",
            KeyValue: "cat-1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "cat-1",
                ["Code"] = "CAT-01",
                ["CreatedBy"] = "user-a"
            },
            HasDbTenantScopePath: false,
            TenantScopeEvaluatedFromModel: true);
        CrossTenantGateDecision tenantlessWriteGate = CrossTenantVerdictGate.EvaluateWrite(
            tenantlessRow,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");
        tenantlessWriteGate.AllowCritical.Should().BeFalse();
        tenantlessWriteGate.Ownership.Kind.Should().Be(RowOwnershipKind.Unknown);
        tenantlessWriteGate.Reason.Should().Be("NoTenantDiscriminator");

        // 6. SingleTenantProfile -> Shared; DeclaredSharedTenantResource -> Shared ONLY when row has no tenant discriminator
        //    (an intra-tenant shared resource that carries a real TenantId=tenant-a remains Tenant(tenant-a) against CrossTenantAttacker).
        CrossTenantGateDecision singleTenantGate = CrossTenantVerdictGate.EvaluateWrite(
            directTenantRow,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b",
            isSingleTenantProfile: true);
        singleTenantGate.AllowCritical.Should().BeFalse();
        singleTenantGate.Ownership.Kind.Should().Be(RowOwnershipKind.Shared);
        singleTenantGate.Reason.Should().Be("SingleTenantProfile");

        CrossTenantGateDecision declaredSharedTenantlessGate = CrossTenantVerdictGate.EvaluateWrite(
            tenantlessRow,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b",
            isDeclaredSharedTenantResource: true);
        declaredSharedTenantlessGate.AllowCritical.Should().BeFalse();
        declaredSharedTenantlessGate.Ownership.Kind.Should().Be(RowOwnershipKind.Shared);
        declaredSharedTenantlessGate.Reason.Should().Be("DeclaredSharedTenantResource");

        CrossTenantGateDecision intraTenantSharedWithTenantIdGate = CrossTenantVerdictGate.EvaluateWrite(
            directTenantRow,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b",
            isDeclaredSharedTenantResource: true);
        intraTenantSharedWithTenantIdGate.AllowCritical.Should().BeTrue();
        intraTenantSharedWithTenantIdGate.Ownership.Kind.Should().Be(RowOwnershipKind.Tenant);
        intraTenantSharedWithTenantIdGate.Ownership.TenantId.Should().Be("tenant-a");

        // 7. Audit actor columns are strictly excluded from OwnerUserColumnNameHints.
        CrossTenantOwnershipResolver.IsAuditActorColumnName("CreatedBy").Should().BeTrue();
        CrossTenantOwnershipResolver.IsAuditActorColumnName("created_by_id").Should().BeTrue();
        CrossTenantOwnershipResolver.IsAuditActorColumnName("UpdatedBy").Should().BeTrue();
        CrossTenantOwnershipResolver.IsOwnerUserColumnNameHint("CreatedBy").Should().BeFalse();
        CrossTenantOwnershipResolver.IsOwnerUserColumnNameHint("OwnerId").Should().BeTrue();
    }

    [Fact]
    public async Task J1_TenantlessCatalogWriteAndDelete_ZeroCritical_ZeroFalsePass_NotEvaluatedNoTenantDiscriminator()
    {
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<J1CatalogWriteStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x53A314E71B678517UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 16,
            MaxSimulationRequests = 220
        };

        SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
            .ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

        result.Findings
            .Where(static f => f.Severity >= MSecuritySeverity.High)
            .Should().BeEmpty("J1: tenantless catalog PUT/DELETE by cross-tenant Admin must emit 0 Critical/High findings");

        List<SecurityOracleVerificationRecord> crossTenantRows = result.OracleVerifications
            .Where(static r => string.Equals(r.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.Ordinal))
            .ToList();

        crossTenantRows
            .Where(static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("J1: tenantless catalog must emit 0 false Pass verdicts for CrossTenantAttacker");

        crossTenantRows.Should().Contain(
            static r => (r.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                    || r.EndpointId.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase))
                && string.Equals(r.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Reason, "NoTenantDiscriminator", StringComparison.Ordinal),
            "J1: cross-tenant PUT/DELETE on tenantless catalog must record NotEvaluated: NoTenantDiscriminator");
    }

    [Theory]
    [InlineData("CREATORPOST")]
    [InlineData("CREATORSEED")]
    public async Task J2_SharedCreatedByOperatorColumn_ZeroCritical_PassWhenIdsVerified(string mode)
    {
        J2SharedCreatorStartup.CurrentMode = mode;
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<J2SharedCreatorStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });
        if (string.Equals(mode, "CREATORSEED", StringComparison.Ordinal))
        {
            factory.Properties[SimulationPropertyKeys.SeededResourceIds] =
                new Dictionary<string, IReadOnlyList<string>>
                {
                    ["notices"] = ["11111111-aaaa-4111-8111-000000000001"]
                };
        }

        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x53A314E71B678517UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 16,
            MaxSimulationRequests = 220
        };

        SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
            .ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

        result.Findings
            .Where(static f => f.Severity >= MSecuritySeverity.High)
            .Should().BeEmpty($"J2 ({mode}): shared CreatedBy operator GUID across tenants must emit 0 Critical/High findings");

        if (string.Equals(mode, "CREATORPOST", StringComparison.Ordinal))
        {
            result.OracleVerifications.Should().Contain(
                static r => r.EndpointId.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.Ordinal)
                    && string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                "J2 (CREATORPOST): properly tenant-filtered GET returning shared CreatedBy must Pass");
        }
    }

    [Theory]
    [InlineData("AUDITNULL")]
    [InlineData("AUDITSET")]
    [InlineData("AUDITREQUIRED")]
    public async Task J3_AuditActorForeignKeyToTenantUser_ZeroCritical_ZeroFalsePass_NotEvaluatedNoTenantDiscriminator(string mode)
    {
        J3AuditFkStartup.CurrentMode = mode;
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<J3AuditFkStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x53A314E71B678517UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 16,
            MaxSimulationRequests = 220
        };

        SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
            .ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

        result.Findings
            .Where(static f => f.Severity >= MSecuritySeverity.High)
            .Should().BeEmpty($"J3 ({mode}): audit actor FK to tenant-scoped user table must emit 0 Critical/High findings");

        List<SecurityOracleVerificationRecord> crossTenantGetRows = result.OracleVerifications
            .Where(static r => r.EndpointId.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.Ordinal))
            .ToList();

        crossTenantGetRows
            .Where(static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty($"J3 ({mode}): audit actor FK must emit 0 false Pass verdicts");

        crossTenantGetRows.Should().Contain(
            static r => string.Equals(r.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Reason, "NoTenantDiscriminator", StringComparison.Ordinal),
            $"J3 ({mode}): audit actor FK must record NotEvaluated: NoTenantDiscriminator");
    }

    [Fact]
    public void J10_Law1AttackSucceededWithZeroDbChange_NeverEmitsPass()
    {
        FlowDataDelta unchangedDelta = new(
            CanObserveDb: true,
            ObservationSource: "LocalDbSnapshot",
            RowChanged: false,
            RowDeleted: false,
            RowCreated: false,
            ChangedColumns: [],
            PeerSqlWriteCount: 0,
            PeerSqlWriteTables: [],
            PeerSqlMutationIds: []);

        FlowEntityRowSnapshot tenantOwnedRow = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Documents",
            EntityTypeName: "DocumentEntity",
            KeyValue: "doc-1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "doc-1",
                ["TenantId"] = "tenant-a",
                ["Caption"] = "Alpha"
            },
            HasDbTenantScopePath: true,
            TenantScopeEvaluatedFromModel: true);

        FlowLawEvaluationResult crossTenantNoOp = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: true,
            delta: unchangedDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "doc-1",
            ownerSnapshot: tenantOwnedRow,
            isCrossTenantCheck: true,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-b");

        crossTenantNoOp.Verdict.Should().Be("NotEvaluated");
        crossTenantNoOp.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        crossTenantNoOp.Reason.Should().Be("AttackSucceededNoDbStateChange");

        FlowLawEvaluationResult nonCrossTenantNoOp = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: true,
            delta: unchangedDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "doc-1");

        nonCrossTenantNoOp.Verdict.Should().Be("NotEvaluated");
        nonCrossTenantNoOp.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
        nonCrossTenantNoOp.Reason.Should().Be("AttackSucceededNoDbStateChange");
    }

    [Theory]
    [InlineData("LEAKY_CUSTOM_FIELD")]
    [InlineData("NOOP_200")]
    public async Task J10_EndToEnd_GuaranteedDiffMutationRetryAndNoFalsePassOn200NoOp(string mode)
    {
        J10MutationRetryStartup.CurrentMode = mode;
        NoHyphenAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<J10MutationRetryStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x2910_0001_0000_0001UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 10,
            MaxSimulationRequests = 180
        };

        SecurityDeepSimulationModuleResult result = await new CombinatorialFlowMatrixRunner(opts)
            .ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

        List<SecurityOracleVerificationRecord> crossTenantPutRows = result.OracleVerifications
            .Where(static r => r.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.Ordinal))
            .ToList();

        crossTenantPutRows
            .Where(static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty($"J10 ({mode}): 200 OK cross-tenant PUT must NEVER emit Pass");

        if (string.Equals(mode, "LEAKY_CUSTOM_FIELD", StringComparison.Ordinal))
        {
            result.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303
                    && f.Severity == MSecuritySeverity.Critical
                    && f.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase),
                "J10 (LEAKY_CUSTOM_FIELD): guaranteed-diff retry must mutate custom field and catch Critical cross-tenant PUT");
        }
        else
        {
            result.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High
                    && f.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty("J10 (NOOP_200): no-op 200 PUT with zero DB change must not emit false Critical");

            crossTenantPutRows.Should().Contain(
                static r => string.Equals(r.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.Reason, "AttackSucceededNoDbStateChange", StringComparison.Ordinal),
                "J10 (NOOP_200): 200 OK PUT with zero DB change after retry must emit NotEvaluated: AttackSucceededNoDbStateChange");
        }
    }

    // --- Test fixtures for Wave 29p (J1, J2, J3, J10) ---

    public sealed class J1CatalogItemEntity
    {
        public Guid Id { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    public sealed class J1CatalogDbContext(DbContextOptions<J1CatalogDbContext> options) : DbContext(options)
    {
        public DbSet<J1CatalogItemEntity> Items => Set<J1CatalogItemEntity>();
    }

    public sealed class J1UpsertCatalogRequest
    {
        public string Title { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/catalog-items")]
    public sealed class J1CatalogController(J1CatalogDbContext db) : ControllerBase
    {
        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CreateAsync([FromBody] J1UpsertCatalogRequest req, CancellationToken ct)
        {
            J1CatalogItemEntity entity = new()
            {
                Id = Guid.NewGuid(),
                Code = "C" + Guid.NewGuid().ToString("N")[..5],
                Title = req.Title
            };
            db.Items.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/catalog-items/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpPut("{id:guid}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> UpdateAsync(Guid id, [FromBody] J1UpsertCatalogRequest req, CancellationToken ct)
        {
            J1CatalogItemEntity? entity = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (entity is null)
            {
                return NotFound(new { isSuccess = false });
            }

            entity.Title = req.Title;
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpDelete("{id:guid}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteAsync(Guid id, CancellationToken ct)
        {
            J1CatalogItemEntity? entity = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (entity is null)
            {
                return NotFound(new { isSuccess = false });
            }

            db.Items.Remove(entity);
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            List<J1CatalogItemEntity> rows = await db.Items.AsNoTracking().OrderBy(static x => x.Code).ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, code = r.Code, title = r.Title }) });
        }
    }

    public sealed class J1CatalogWriteStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<J1CatalogDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(J1CatalogController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                J1CatalogDbContext db = scope.ServiceProvider.GetRequiredService<J1CatalogDbContext>();
                db.Database.EnsureCreated();
                db.Items.AddRange(
                    new J1CatalogItemEntity { Id = Guid.NewGuid(), Code = "A01", Title = "Global Entry One" },
                    new J1CatalogItemEntity { Id = Guid.NewGuid(), Code = "A02", Title = "Global Entry Two" });
                db.SaveChanges();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class J2NoticeEntity
    {
        public Guid Id { get; set; }

        public Guid CreatedBy { get; set; } = Guid.Parse("7a1f3c52-9a0e-4b57-8d0c-51f2a6c0e911");

        public string? TenantId { get; set; }

        public string Title { get; set; } = string.Empty;
    }

    public sealed class J2SharedCreatorDbContext(DbContextOptions<J2SharedCreatorDbContext> options) : DbContext(options)
    {
        public DbSet<J2NoticeEntity> Notices => Set<J2NoticeEntity>();
    }

    [ApiController]
    [Authorize]
    [Route("api/notices")]
    public sealed class J2SharedCreatorController(J2SharedCreatorDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] J1UpsertCatalogRequest req, CancellationToken ct)
        {
            if (string.Equals(J2SharedCreatorStartup.CurrentMode, "CREATORSEED", StringComparison.Ordinal))
            {
                return StatusCode(403, new { isSuccess = false, errorCode = "ROLE_REQUIRED" });
            }

            J2NoticeEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = User.FindFirstValue("tenant_id") ?? string.Empty,
                Title = req.Title
            };
            db.Notices.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/notices/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, title = entity.Title } });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<J2NoticeEntity> rows = await db.Notices.AsNoTracking()
                .Where(x => x.TenantId == tenant)
                .ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, title = r.Title, createdBy = r.CreatedBy }) });
        }
    }

    public sealed class J2SharedCreatorStartup
    {
        public static string CurrentMode { get; set; } = "CREATORPOST";

        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<J2SharedCreatorDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(J2SharedCreatorController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                J2SharedCreatorDbContext db = scope.ServiceProvider.GetRequiredService<J2SharedCreatorDbContext>();
                db.Database.EnsureCreated();
                if (string.Equals(CurrentMode, "CREATORSEED", StringComparison.Ordinal))
                {
                    db.Notices.AddRange(
                        new J2NoticeEntity { Id = Guid.Parse("11111111-aaaa-4111-8111-000000000001"), TenantId = "11111111-1111-4111-8111-111111111111", Title = "Alpha plan" },
                        new J2NoticeEntity { Id = Guid.NewGuid(), TenantId = "22222222-2222-4222-8222-222222222222", Title = "Beta plan" });
                    db.SaveChanges();
                }
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class J3OperatorAccountEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;
    }

    public sealed class J3NullableAuditItemEntity
    {
        public Guid Id { get; set; }

        public Guid? CreatedById { get; set; }

        public J3OperatorAccountEntity? CreatedBy { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    public sealed class J3RequiredAuditItemEntity
    {
        public Guid Id { get; set; }

        public Guid CreatedById { get; set; }

        public J3OperatorAccountEntity? CreatedBy { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    public sealed class J3AuditFkDbContext(DbContextOptions<J3AuditFkDbContext> options) : DbContext(options)
    {
        public DbSet<J3NullableAuditItemEntity> NullableAuditItems => Set<J3NullableAuditItemEntity>();

        public DbSet<J3RequiredAuditItemEntity> RequiredAuditItems => Set<J3RequiredAuditItemEntity>();

        public DbSet<J3OperatorAccountEntity> Operators => Set<J3OperatorAccountEntity>();
    }

    [ApiController]
    [Authorize]
    [Route("api/audit-catalog")]
    public sealed class J3AuditFkController(J3AuditFkDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] J1UpsertCatalogRequest req, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            if (string.Equals(J3AuditFkStartup.CurrentMode, "AUDITREQUIRED", StringComparison.Ordinal))
            {
                J3OperatorAccountEntity op = new() { Id = Guid.NewGuid(), TenantId = tenant };
                J3RequiredAuditItemEntity reqItem = new()
                {
                    Id = Guid.NewGuid(),
                    CreatedBy = op,
                    Code = "R" + Guid.NewGuid().ToString("N")[..5],
                    Title = req.Title
                };
                db.RequiredAuditItems.Add(reqItem);
                await db.SaveChangesAsync(ct);
                return Created($"/api/audit-catalog/{reqItem.Id}", new { isSuccess = true, data = new { id = reqItem.Id, title = reqItem.Title } });
            }

            J3NullableAuditItemEntity item = new()
            {
                Id = Guid.NewGuid(),
                CreatedBy = string.Equals(J3AuditFkStartup.CurrentMode, "AUDITSET", StringComparison.Ordinal)
                    ? new J3OperatorAccountEntity { Id = Guid.NewGuid(), TenantId = tenant }
                    : null,
                Code = "N" + Guid.NewGuid().ToString("N")[..5],
                Title = req.Title
            };
            db.NullableAuditItems.Add(item);
            await db.SaveChangesAsync(ct);
            return Created($"/api/audit-catalog/{item.Id}", new { isSuccess = true, data = new { id = item.Id, title = item.Title } });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            if (string.Equals(J3AuditFkStartup.CurrentMode, "AUDITREQUIRED", StringComparison.Ordinal))
            {
                List<J3RequiredAuditItemEntity> reqRows = await db.RequiredAuditItems.AsNoTracking().OrderBy(static x => x.Code).ToListAsync(ct);
                return Ok(new { isSuccess = true, data = reqRows.Select(static r => new { id = r.Id, code = r.Code, title = r.Title }) });
            }

            List<J3NullableAuditItemEntity> rows = await db.NullableAuditItems.AsNoTracking().OrderBy(static x => x.Code).ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows.Select(static r => new { id = r.Id, code = r.Code, title = r.Title }) });
        }
    }

    public sealed class J3AuditFkStartup
    {
        public static string CurrentMode { get; set; } = "AUDITNULL";

        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<J3AuditFkDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(J3AuditFkController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                J3AuditFkDbContext db = scope.ServiceProvider.GetRequiredService<J3AuditFkDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class J10CustomFieldEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Caption { get; set; } = string.Empty;
    }

    public sealed class J10CustomFieldDbContext(DbContextOptions<J10CustomFieldDbContext> options) : DbContext(options)
    {
        public DbSet<J10CustomFieldEntity> Records => Set<J10CustomFieldEntity>();
    }

    public sealed class J10UpsertRecordRequest
    {
        public string Caption { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/j10-records")]
    public sealed class J10CustomFieldController(J10CustomFieldDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] J10UpsertRecordRequest req, CancellationToken ct)
        {
            J10CustomFieldEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = User.FindFirstValue("tenant_id") ?? string.Empty,
                Caption = string.IsNullOrWhiteSpace(req.Caption) ? "DefaultCap" : req.Caption
            };
            db.Records.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/j10-records/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, caption = entity.Caption } });
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> UpdateAsync(Guid id, [FromBody] J10UpsertRecordRequest req, CancellationToken ct)
        {
            J10CustomFieldEntity? entity = await db.Records.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (entity is null)
            {
                return NotFound(new { isSuccess = false });
            }

            if (string.Equals(J10MutationRetryStartup.CurrentMode, "LEAKY_CUSTOM_FIELD", StringComparison.Ordinal))
            {
                // Intentionally vulnerable: missing tenant check, updates custom field 'Caption' not in TextMutationFieldNames.
                entity.Caption = req.Caption;
                await db.SaveChangesAsync(ct);
            }

            return Ok(new { isSuccess = true, data = new { id = entity.Id, caption = entity.Caption } });
        }
    }

    public sealed class J10MutationRetryStartup
    {
        public static string CurrentMode { get; set; } = "LEAKY_CUSTOM_FIELD";

        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<J10CustomFieldDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(J10CustomFieldController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                J10CustomFieldDbContext db = scope.ServiceProvider.GetRequiredService<J10CustomFieldDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // K1, K2, K3 Permanent Unit & End-to-End Regression Tests
    // =========================================================================

    [Fact]
    public void K1_ParentFkProofTiers_UnconfirmedIsHigh_AppSqlOrDeclaredIsCritical()
    {
        const string victimTenant = "11111111-1111-4111-8111-111111111111";
        const string attackerTenant = "22222222-2222-4222-8222-222222222222";

        FlowEntityRowSnapshot childSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "ChildItems",
            EntityTypeName: "ChildItemEntity",
            KeyValue: "child-1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "child-1",
                ["ParentId"] = "parent-1",
                ["Title"] = "Alpha"
            },
            HasDbTenantScopePath: true,
            TenantScopeEvaluatedFromModel: true,
            ResolvedParentFkPaths:
            [
                new ResolvedParentFkPath(
                    FkKey: "ParentId->Parents",
                    PathDescription: "RequiredFk:ChildItems.ParentId->Parents",
                    PrincipalTableName: "Parents",
                    TenantColumnName: "TenantId",
                    ResolvedTenantValue: victimTenant,
                    ParentRowValues: null)
            ]);

        // 1. Unconfirmed parent FK -> High + label + FK path, AllowCritical=false, AllowFinding=true.
        CrossTenantGateDecision unconfirmed = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: childSnapshot,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: "child-1");

        unconfirmed.AllowCritical.Should().BeFalse();
        unconfirmed.AllowFinding.Should().BeTrue();
        unconfirmed.Verdict.Should().Be("ConfirmedFail");
        unconfirmed.MaxAllowedSeverity.Should().Be(MSecuritySeverity.High);
        unconfirmed.Ownership.ProofSource.Should().Be(RowOwnershipProofSource.ParentFkUnconfirmed);
        unconfirmed.GateEvidence.Should().Contain("ProofSource=ParentFkUnconfirmed");
        unconfirmed.GateEvidence.Should().Contain("OwnershipConfirmationRequired=True");
        unconfirmed.GateEvidence.Should().Contain("RequiredFk:ChildItems.ParentId->Parents.TenantId");

        // 2. App-SQL-proven parent FK -> Critical + SQL excerpt.
        ObservedParentTenantFilterProof sqlProof = new(
            ChildTableName: "ChildItems",
            ParentTableName: "Parents",
            ParentTenantColumnName: "TenantId",
            SqlExcerpt: "SELECT c.Id FROM ChildItems c INNER JOIN Parents p ON c.ParentId = p.Id WHERE p.TenantId = @p0");

        CrossTenantGateDecision appProven = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: childSnapshot,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: "child-1",
            appProvenParentTenantFilters: [sqlProof]);

        appProven.AllowCritical.Should().BeTrue();
        appProven.AllowFinding.Should().BeTrue();
        appProven.Verdict.Should().Be("ConfirmedFail");
        appProven.MaxAllowedSeverity.Should().Be(MSecuritySeverity.Critical);
        appProven.Ownership.ProofSource.Should().Be(RowOwnershipProofSource.ParentFkConfirmedByAppOrUser);
        appProven.GateEvidence.Should().Contain("AppProvenParentTenantSql=");

        // 3. User-declared DeclaredParentTenantOwnershipPaths -> Critical.
        HashSet<string> declaredPaths = new(StringComparer.OrdinalIgnoreCase) { "ChildItems.ParentId->Parents" };
        CrossTenantGateDecision userDeclared = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: childSnapshot,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: "child-1",
            declaredParentTenantOwnershipPaths: declaredPaths);

        userDeclared.AllowCritical.Should().BeTrue();
        userDeclared.MaxAllowedSeverity.Should().Be(MSecuritySeverity.Critical);
        userDeclared.Ownership.ProofSource.Should().Be(RowOwnershipProofSource.ParentFkConfirmedByAppOrUser);
        userDeclared.GateEvidence.Should().Contain("UserDeclaredParentOwnership=ChildItems.ParentId->Parents");
    }

    [Fact]
    public void K2_DualParentConflictingFk_OrderIndependent_BlocksNonVictimAndRejectsScannerWrittenColumn()
    {
        const string victimTenant = "11111111-1111-4111-8111-111111111111";
        const string attackerTenant = "22222222-2222-4222-8222-222222222222";
        const string thirdPartyTenant = "99999999-9999-4999-8999-999999999999";

        static FlowEntityRowSnapshot BuildDualParentSnap(
            string key,
            string secondaryFkName,
            string secondaryTenant,
            string ownerFkTenant,
            string titleValue) =>
            new(
                Found: true,
                ObservationSource: "LocalDbSnapshot",
                TableName: "Shipments",
                EntityTypeName: "ShipmentEntity",
                KeyValue: key,
                ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Id"] = key,
                    ["Title"] = titleValue
                },
                HasDbTenantScopePath: true,
                TenantScopeEvaluatedFromModel: true,
                ResolvedParentFkPaths:
                [
                    new ResolvedParentFkPath(
                        FkKey: $"{secondaryFkName}->Staff",
                        PathDescription: $"RequiredFk:Shipments.{secondaryFkName}->Staff",
                        PrincipalTableName: "Staff",
                        TenantColumnName: "TenantId",
                        ResolvedTenantValue: secondaryTenant,
                        ParentRowValues: null),
                    new ResolvedParentFkPath(
                        FkKey: "DepotId->Depots",
                        PathDescription: "RequiredFk:Shipments.DepotId->Depots",
                        PrincipalTableName: "Depots",
                        TenantColumnName: "TenantId",
                        ResolvedTenantValue: ownerFkTenant,
                        ParentRowValues: null)
                ]);

        // 1. Conflicting parent FKs WITHOUT attacker baseline -> Unknown (ConflictingTenantPaths), 0 Approved.
        FlowEntityRowSnapshot ownerBeforeThirdParty = BuildDualParentSnap("s-1", "ApproverId", thirdPartyTenant, victimTenant, victimTenant);
        HashSet<string> scannerWritten = new(StringComparer.OrdinalIgnoreCase) { "Title" };

        RowOwnershipResolution conflictNoBaseline = CrossTenantOwnershipResolver.ResolveRowOwnership(
            ownerSnapshot: ownerBeforeThirdParty,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            scannerWrittenColumns: scannerWritten);

        conflictNoBaseline.Kind.Should().Be(RowOwnershipKind.Unknown);
        conflictNoBaseline.Reason.Should().Be("ConflictingTenantPaths");
        conflictNoBaseline.ResolutionPath.Should().NotContain("Title");

        // 2. Order-independent disambiguation WITH attacker baseline (Before vs After, 3rd-party 9999 vs Attacker TenantB).
        foreach (string secondaryTenant in new[] { thirdPartyTenant, attackerTenant })
        {
            FlowEntityRowSnapshot ownerBefore = BuildDualParentSnap("s-a1", "ApproverId", secondaryTenant, victimTenant, victimTenant);
            FlowEntityRowSnapshot attackerBefore = BuildDualParentSnap("s-b1", "ApproverId", secondaryTenant, attackerTenant, "OtherTitle");

            FlowEntityRowSnapshot ownerAfter = BuildDualParentSnap("s-a2", "ReviewerId", secondaryTenant, victimTenant, victimTenant);
            FlowEntityRowSnapshot attackerAfter = BuildDualParentSnap("s-b2", "ReviewerId", secondaryTenant, attackerTenant, "OtherTitle");

            CrossTenantGateDecision gateBefore = CrossTenantVerdictGate.EvaluateWrite(
                ownerSnapshot: ownerBefore,
                hasVerifiedTargetRowMutation: true,
                victimTenantId: victimTenant,
                attackerTenantId: attackerTenant,
                attackerBaselineSnapshot: attackerBefore,
                scannerWrittenColumns: scannerWritten);

            CrossTenantGateDecision gateAfter = CrossTenantVerdictGate.EvaluateWrite(
                ownerSnapshot: ownerAfter,
                hasVerifiedTargetRowMutation: true,
                victimTenantId: victimTenant,
                attackerTenantId: attackerTenant,
                attackerBaselineSnapshot: attackerAfter,
                scannerWrittenColumns: scannerWritten);

            gateBefore.AllowFinding.Should().BeTrue();
            gateAfter.AllowFinding.Should().BeTrue();
            gateBefore.MaxAllowedSeverity.Should().Be(gateAfter.MaxAllowedSeverity);
            gateBefore.Ownership.TenantId.Should().Be(victimTenant);
            gateAfter.Ownership.TenantId.Should().Be(victimTenant);
            gateBefore.Ownership.ResolutionPath.Should().Contain("DepotId->Depots");
            gateAfter.Ownership.ResolutionPath.Should().Contain("DepotId->Depots");
            gateBefore.GateEvidence.Should().NotContain(thirdPartyTenant);
            gateAfter.GateEvidence.Should().NotContain(thirdPartyTenant);
        }

        // 3. Single non-victim tenant row (9999...) MUST be blocked by gate (never Approved).
        FlowEntityRowSnapshot thirdPartyOnlySnap = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Shipments",
            EntityTypeName: "ShipmentEntity",
            KeyValue: "s-3",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "s-3",
                ["TenantId"] = thirdPartyTenant
            },
            HasDbTenantScopePath: true,
            TenantScopeEvaluatedFromModel: true);

        CrossTenantGateDecision blockedNonVictim = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: thirdPartyOnlySnap,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant);

        blockedNonVictim.AllowCritical.Should().BeFalse();
        blockedNonVictim.AllowFinding.Should().BeFalse();
        blockedNonVictim.Verdict.Should().Be("NotEvaluated");
        blockedNonVictim.Reason.Should().Be("VictimRowNotTenantOwned");
    }

    [Fact]
    public async Task K3_IncomingLinkTable_ValueVerified_IgnoresSoftDeleted_DetectsShared_AndPromotesSingleTenantToCritical()
    {
        const string victimTenant = "11111111-1111-4111-8111-111111111111";
        const string attackerTenant = "22222222-2222-4222-8222-222222222222";

        await using SqliteConnection conn = new("Data Source=:memory:");
        await conn.OpenAsync();
        ServiceCollection services = new();
        services.AddSingleton(conn);
        services.AddDbContext<K3LinkTableTestDbContext>(opt => opt.UseSqlite(conn));
        await using ServiceProvider provider = services.BuildServiceProvider();

        Guid victimActiveId = Guid.Parse("a1000000-0000-4000-8000-000000000001");
        Guid attackerActiveId = Guid.Parse("a2000000-0000-4000-8000-000000000002");
        Guid softDeletedVictimId = Guid.Parse("a3000000-0000-4000-8000-000000000003");
        Guid sharedBothId = Guid.Parse("a4000000-0000-4000-8000-000000000004");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            K3LinkTableTestDbContext db = seedScope.ServiceProvider.GetRequiredService<K3LinkTableTestDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Accounts.AddRange(
                new K3AccountEntity { Id = victimActiveId, Handle = "victim-active" },
                new K3AccountEntity { Id = attackerActiveId, Handle = "attacker-active" },
                new K3AccountEntity { Id = softDeletedVictimId, Handle = "victim-deleted" },
                new K3AccountEntity { Id = sharedBothId, Handle = "shared-both" });
            db.AccountScopeLinks.AddRange(
                new K3AccountScopeLinkEntity { Id = Guid.NewGuid(), TargetRef = victimActiveId, ScopeBucket = victimTenant, IsDeleted = false },
                new K3AccountScopeLinkEntity { Id = Guid.NewGuid(), TargetRef = attackerActiveId, ScopeBucket = attackerTenant, IsDeleted = false },
                new K3AccountScopeLinkEntity { Id = Guid.NewGuid(), TargetRef = softDeletedVictimId, ScopeBucket = victimTenant, IsDeleted = true },
                new K3AccountScopeLinkEntity { Id = Guid.NewGuid(), TargetRef = sharedBothId, ScopeBucket = victimTenant, IsDeleted = false },
                new K3AccountScopeLinkEntity { Id = Guid.NewGuid(), TargetRef = sharedBothId, ScopeBucket = attackerTenant, IsDeleted = false });
            await db.SaveChangesAsync();
        }

        // 1. Single-tenant active link -> VerifiedLinkTable -> Critical!
        FlowEntityRowSnapshot activeSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            victimActiveId.ToString("D"),
            resourceFamilyHint: "accounts");
        activeSnap.Found.Should().BeTrue();
        activeSnap.CandidateIncomingLinks.Should().NotBeNullOrEmpty();

        CrossTenantGateDecision activeDecision = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: activeSnap,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: victimActiveId.ToString("D"),
            attackerBaselineEntityId: attackerActiveId.ToString("D"));

        activeDecision.AllowCritical.Should().BeTrue();
        activeDecision.MaxAllowedSeverity.Should().Be(MSecuritySeverity.Critical);
        activeDecision.Ownership.ProofSource.Should().Be(RowOwnershipProofSource.VerifiedLinkTable);
        activeDecision.Ownership.TenantId.Should().Be(victimTenant);

        // 2. Soft-deleted victim link -> ignored -> Unknown (NoTenantDiscriminator) -> Blocked!
        FlowEntityRowSnapshot softDeletedSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            softDeletedVictimId.ToString("D"),
            resourceFamilyHint: "accounts");
        softDeletedSnap.Found.Should().BeTrue();

        CrossTenantGateDecision softDeletedDecision = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: softDeletedSnap,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: softDeletedVictimId.ToString("D"),
            attackerBaselineEntityId: attackerActiveId.ToString("D"));

        softDeletedDecision.AllowCritical.Should().BeFalse();
        softDeletedDecision.AllowFinding.Should().BeFalse();
        softDeletedDecision.Verdict.Should().Be("NotEvaluated");
        softDeletedDecision.Reason.Should().Be("NoTenantDiscriminator");

        // 3. Dual-tenant shared row -> Shared (SharedAcrossMultipleTenants) -> Blocked!
        FlowEntityRowSnapshot sharedSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            provider,
            sharedBothId.ToString("D"),
            resourceFamilyHint: "accounts");
        sharedSnap.Found.Should().BeTrue();

        CrossTenantGateDecision sharedDecision = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: sharedSnap,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: sharedBothId.ToString("D"),
            attackerBaselineEntityId: attackerActiveId.ToString("D"));

        sharedDecision.AllowCritical.Should().BeFalse();
        sharedDecision.AllowFinding.Should().BeFalse();
        sharedDecision.Verdict.Should().Be("NotEvaluated");
        sharedDecision.Reason.Should().Be("SharedAcrossMultipleTenants");
    }

    public sealed class K3AccountEntity
    {
        public Guid Id { get; set; }

        public string Handle { get; set; } = string.Empty;
    }

    public sealed class K3AccountScopeLinkEntity
    {
        public Guid Id { get; set; }

        public Guid TargetRef { get; set; }

        public string ScopeBucket { get; set; } = string.Empty;

        public bool IsDeleted { get; set; }
    }

    public sealed class K3LinkTableTestDbContext(DbContextOptions<K3LinkTableTestDbContext> options) : DbContext(options)
    {
        public DbSet<K3AccountEntity> Accounts => Set<K3AccountEntity>();

        public DbSet<K3AccountScopeLinkEntity> AccountScopeLinks => Set<K3AccountScopeLinkEntity>();
    }

    // =========================================================================
    // L1 (P0): Same-Tenant / SingleTenant User-Ownership Gate
    // =========================================================================

    [Fact]
    public async Task L1_SingleTenant_SameTenantUserOwnershipGate_BlocksSharedAndAuditOnly_CatchesUserOwnedLeak()
    {
        // --- Part 1: Unit-level verification of SameTenantGateDecision & Law 1 / Law 2 / Law 4 ---
        FlowEntityRowSnapshot auditOnlySnap = new(
            Found: true,
            ObservationSource: "EfCoreDbContext",
            TableName: "L1CatalogEntries",
            EntityTypeName: "L1CatalogEntryEntity",
            KeyValue: "11111111-1111-1111-1111-111111111111",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "11111111-1111-1111-1111-111111111111",
                ["Code"] = "CAT01",
                ["Title"] = "Shared Entry",
                ["CreatedBy"] = "owner-a",
                ["UpdatedBy"] = "owner-a",
                ["DeletedBy"] = "owner-a"
            });

        FlowDataDelta mutatedDelta = new(
            CanObserveDb: true,
            ObservationSource: "EfCoreDbContext",
            RowChanged: true,
            RowDeleted: false,
            RowCreated: false,
            ChangedColumns: ["Title"],
            PeerSqlWriteCount: 0,
            PeerSqlWriteTables: [],
            PeerSqlMutationIds: []);

        string leakedJson = """{"isSuccess":true,"data":[{"id":"11111111-1111-1111-1111-111111111111","code":"CAT01","title":"Shared Entry"}]}""";

        // (1) Audit-only row + [Authorize] only -> blocked to NotEvaluated (NoUserOwnershipEvidence) on BOTH Read & Write (0 High/Critical, 0 Pass).
        SameTenantGateDecision auditReadGate = CrossTenantVerdictGate.EvaluateSameTenant(
            CrossTenantOperationKind.Read,
            auditOnlySnap,
            endpointDeclaresAuthOrOwnershipScope: false,
            victimUserId: "owner-a",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a");
        auditReadGate.HasOwnershipOrAuthProof.Should().BeFalse();
        auditReadGate.Verdict.Should().Be("NotEvaluated");
        auditReadGate.Reason.Should().Be("NoUserOwnershipEvidence");
        auditReadGate.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);

        FlowLawEvaluationResult auditLaw2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakedJson,
            ownerSnapshot: auditOnlySnap,
            targetEntityId: "11111111-1111-1111-1111-111111111111",
            attackerTenantId: "tenant-a",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "owner-a",
            isSingleTenantProfile: true,
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false);
        auditLaw2.Verdict.Should().Be("NotEvaluated");
        auditLaw2.Reason.Should().Be("NoUserOwnershipEvidence");
        auditLaw2.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);

        FlowLawEvaluationResult auditLaw1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: true,
            delta: mutatedDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "11111111-1111-1111-1111-111111111111",
            ownerSnapshot: auditOnlySnap,
            isCrossTenantCheck: false,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-a",
            isSingleTenantProfile: true,
            attackerUserId: "user-b",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            victimUserId: "owner-a");
        auditLaw1.Verdict.Should().Be("NotEvaluated");
        auditLaw1.Reason.Should().Be("NoUserOwnershipEvidence");
        auditLaw1.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);

        // Imperative 403 rejection on write without declared Roles/Permissions or owner column -> NotEvaluated (no false Pass).
        FlowLawEvaluationResult imperativeDenyLaw1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false,
            delta: new FlowDataDelta(true, "EfCoreDbContext", false, false, false, [], 0, [], []),
            readBackConfirmedMutation: false,
            targetEntityId: "11111111-1111-1111-1111-111111111111",
            isExplicitAuthRejection: true,
            ownerControlSucceeded: true,
            ownerSnapshot: auditOnlySnap,
            isCrossTenantCheck: false,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-a",
            isSingleTenantProfile: true,
            attackerUserId: "user-b",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            victimUserId: "owner-a");
        imperativeDenyLaw1.Verdict.Should().Be("NotEvaluated");
        imperativeDenyLaw1.Reason.Should().Be("NoUserOwnershipEvidence");

        // (2) Proof (b): Direct non-audit OwnerUserId = "owner-a" -> Read & Write leaks BOTH emit ConfirmedFail (Critical).
        FlowEntityRowSnapshot ownedSnap = new(
            Found: true,
            ObservationSource: "EfCoreDbContext",
            TableName: "L1CatalogEntries",
            EntityTypeName: "L1CatalogEntryEntity",
            KeyValue: "22222222-2222-2222-2222-222222222222",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "22222222-2222-2222-2222-222222222222",
                ["Code"] = "OWN01",
                ["Title"] = "Private Entry",
                ["OwnerUserId"] = "owner-a"
            });

        string ownedLeakJson = """{"isSuccess":true,"data":[{"id":"22222222-2222-2222-2222-222222222222","code":"OWN01","title":"Private Entry"}]}""";

        FlowLawEvaluationResult ownedLaw2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: ownedLeakJson,
            ownerSnapshot: ownedSnap,
            targetEntityId: "22222222-2222-2222-2222-222222222222",
            attackerTenantId: "tenant-a",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "owner-a",
            isSingleTenantProfile: true,
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false);
        ownedLaw2.Verdict.Should().Be("ConfirmedFail");
        ownedLaw2.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);

        FlowLawEvaluationResult ownedLaw1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: true,
            delta: mutatedDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "22222222-2222-2222-2222-222222222222",
            ownerSnapshot: ownedSnap,
            isCrossTenantCheck: false,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-a",
            isSingleTenantProfile: true,
            attackerUserId: "user-b",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            victimUserId: "owner-a");
        ownedLaw1.Verdict.Should().Be("ConfirmedFail");
        ownedLaw1.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);

        // (3) Wave 3.3 (5a): Law2 reads on an audit-only/unscoped row (no owner column, no tenant column)
        // MUST return NotEvaluated (SharedOrUnscopedRow) even when endpointDeclaresAuthOrOwnershipScope=true,
        // while Law1 writes on [Authorize(Roles="Admin")] still catch unauthorized mutation.
        FlowLawEvaluationResult roleScopedLaw2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakedJson,
            ownerSnapshot: auditOnlySnap,
            targetEntityId: "11111111-1111-1111-1111-111111111111",
            attackerTenantId: "tenant-a",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "owner-a",
            isSingleTenantProfile: true,
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: true);
        roleScopedLaw2.Verdict.Should().Be("NotEvaluated");
        roleScopedLaw2.Reason.Should().Be("SharedOrUnscopedRow");

        FlowLawEvaluationResult roleScopedLaw1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: true,
            delta: mutatedDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "11111111-1111-1111-1111-111111111111",
            ownerSnapshot: auditOnlySnap,
            isCrossTenantCheck: false,
            victimTenantId: "tenant-a",
            attackerTenantId: "tenant-a",
            isSingleTenantProfile: true,
            attackerUserId: "user-b",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: true,
            victimUserId: "owner-a");
        roleScopedLaw1.Verdict.Should().Be("ConfirmedFail");

        // (4) Proof (c): Observed app SQL user filter on non-audit column -> leak caught; audit column filter ignored.
        ObservedUserOwnershipFilterProof auditSqlProof = new("L1CatalogEntries", "CreatedBy", "SELECT * FROM L1CatalogEntries WHERE CreatedBy = @u");
        SameTenantGateDecision auditSqlGate = CrossTenantVerdictGate.EvaluateSameTenant(
            CrossTenantOperationKind.Read,
            auditOnlySnap,
            endpointDeclaresAuthOrOwnershipScope: false,
            victimUserId: "owner-a",
            attackerUserId: "user-b",
            appProvenUserFilters: [auditSqlProof]);
        auditSqlGate.HasOwnershipOrAuthProof.Should().BeFalse();

        ObservedUserOwnershipFilterProof validSqlProof = new("L1CatalogEntries", "AssignedMemberId", "SELECT * FROM L1CatalogEntries WHERE AssignedMemberId = @u");
        FlowLawEvaluationResult sqlProvenLaw2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakedJson,
            ownerSnapshot: auditOnlySnap,
            targetEntityId: "11111111-1111-1111-1111-111111111111",
            attackerTenantId: "tenant-a",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "owner-a",
            isSingleTenantProfile: true,
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            appProvenUserFilters: [validSqlProof]);
        sqlProvenLaw2.Verdict.Should().Be("ConfirmedFail");

        // (5) Scanner-written free-text column matching victimUserId is excluded from non-hint user column proof.
        FlowEntityRowSnapshot scannerTextSnap = new(
            Found: true,
            ObservationSource: "EfCoreDbContext",
            TableName: "L1CatalogEntries",
            EntityTypeName: "L1CatalogEntryEntity",
            KeyValue: "33333333-3333-3333-3333-333333333333",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "33333333-3333-3333-3333-333333333333",
                ["Notes"] = "owner-a"
            });
        SameTenantGateDecision scannerTextGate = CrossTenantVerdictGate.EvaluateSameTenant(
            CrossTenantOperationKind.Read,
            scannerTextSnap,
            victimUserId: "owner-a",
            attackerUserId: "user-b",
            scannerWrittenColumns: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Notes" });
        scannerTextGate.HasOwnershipOrAuthProof.Should().BeFalse();
        scannerTextGate.Reason.Should().Be("NoUserOwnershipEvidence");

        // --- Part 2: End-to-end SingleTenant app across all 5 structural patterns ---
        ulong[] seeds = [0x1100_0000_0000_0001UL, 0x1100_0000_0000_0002UL, 0x1100_0000_0000_0003UL];

        string[] blockedModes = ["SHARED_ID_CODE", "SHARED_TEAM", "AUDIT_ONLY"];
        foreach (string mode in blockedModes)
        {
            L1SingleTenantStartup.CurrentMode = mode;
            foreach (ulong seed in seeds)
            {
                MSecurityAuditReport report = await RunL1SingleTenantAuditAsync(seed);

                report.Findings.Where(static f => f.Severity >= MSecuritySeverity.High).Should().BeEmpty(
                    because: $"mode {mode} (seed 0x{seed:X16}) has no user-ownership evidence and must emit 0 High/Critical");

                IReadOnlyList<SecurityOracleVerificationRecord> sameTenantRecords = report.OracleVerifications
                    .Where(static v => string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.IntraTenantNonOwner), StringComparison.OrdinalIgnoreCase)
                        || string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole), StringComparison.OrdinalIgnoreCase))
                    .ToList();
                sameTenantRecords.Should().NotBeEmpty(because: $"mode {mode} must still execute same-tenant checks");
                sameTenantRecords.Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)).Should().BeEmpty(
                    because: $"mode {mode} (seed 0x{seed:X16}) must not emit false Pass without user-ownership evidence");
                sameTenantRecords.Should().Contain(
                    static v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(v.Reason, "NoUserOwnershipEvidence", StringComparison.OrdinalIgnoreCase),
                    because: $"mode {mode} (seed 0x{seed:X16}) must record NotEvaluated(NoUserOwnershipEvidence)");
            }
        }

        // USER_OWNED_SAFE: OwnerUserId set + filtered by current user -> 0 High/Critical findings.
        L1SingleTenantStartup.CurrentMode = "USER_OWNED_SAFE";
        foreach (ulong seed in seeds)
        {
            MSecurityAuditReport safeReport = await RunL1SingleTenantAuditAsync(seed);
            safeReport.Findings.Where(static f => f.Severity >= MSecuritySeverity.High).Should().BeEmpty(
                because: $"USER_OWNED_SAFE (seed 0x{seed:X16}) enforces OwnerUserId filtering on GET and PUT");
        }

        // USER_OWNED_LEAK: OwnerUserId set + unfiltered -> MUST catch High/Critical on BOTH GET and PUT across all seeds!
        L1SingleTenantStartup.CurrentMode = "USER_OWNED_LEAK";
        foreach (ulong seed in seeds)
        {
            MSecurityAuditReport leakReport = await RunL1SingleTenantAuditAsync(seed);
            leakReport.Findings.Should().Contain(
                static f => f.Severity >= MSecuritySeverity.High
                    && f.EndpointId != null
                    && f.EndpointId.StartsWith("GET ", StringComparison.OrdinalIgnoreCase),
                because: $"USER_OWNED_LEAK (seed 0x{seed:X16}) must catch same-tenant GET disclosure");
            leakReport.Findings.Should().Contain(
                static f => f.Severity >= MSecuritySeverity.High
                    && f.EndpointId != null
                    && f.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase),
                because: $"USER_OWNED_LEAK (seed 0x{seed:X16}) must catch same-tenant PUT mutation");
        }
    }

    private static async Task<MSecurityAuditReport> RunL1SingleTenantAuditAsync(ulong seed)
    {
        return await AspNetSecurityAudit.RunDeepSimulationAsync<L1SingleTenantStartup>(
            options =>
            {
                options.EnvironmentName = "Production";
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.AuthAdapter = new H4MultiPersonaAuthAdapter(includeInsufficientRole: true);
                options.SimulationSeed = seed;
                options.MaxSimulationRequests = 120;
                options.MaxFlowDepth = 4;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableAdaptiveRandomWalk = true;
                options.MaxAdaptiveWalkChains = 12;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });
    }

    // =========================================================================
    // L3 (P1): Per-Chain Downstream Budget Reservation protects C9
    // =========================================================================

    [Fact]
    public async Task L3_DownstreamBudgetReservation_ProtectsC9FromEarlierChainStarvation()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<L3BudgetReservationStartup>(
            options =>
            {
                options.EnvironmentName = "Production";
                options.Profile = SecurityAuditProfile.MuonroiEnterprise;
                options.AuthAdapter = new H4MultiPersonaAuthAdapter(includeInsufficientRole: true);
                options.SimulationSeed = 0x3300_0000_0000_0001UL;
                // Deliberately tight request budget: earlier chains (C1-C8 across 4 resource families)
                // exhaust the shared pool up to effectiveLimit, while C9's reserved slice must be released
                // right before C9 runs so C9 executes with 0 BudgetExhausted and catches MSEC308.
                options.MaxSimulationRequests = 64;
                options.MaxFlowDepth = 4;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableAdaptiveRandomWalk = true;
                options.MaxAdaptiveWalkChains = 8;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC308
                && f.EndpointId != null
                && f.EndpointId.Contains("/api/l3-notices/", StringComparison.OrdinalIgnoreCase),
            because: "C9's reserved budget slice must allow stored output-encoding verification even when earlier chains hit the shared budget cap");

        report.OracleVerifications.Should().Contain(
            static v => string.Equals(v.Reason, "BudgetExhausted", StringComparison.OrdinalIgnoreCase)
                && v.Details != null
                && !v.Details.Contains("ChainType=C9;", StringComparison.OrdinalIgnoreCase),
            because: "earlier chains should exhaust the shared pool before C9 runs so the test proves C9 relied on its reserved slice");

        report.OracleVerifications.Should().NotContain(
            static v => v.Details != null
                && v.Details.Contains("ChainType=C9;", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "BudgetExhausted", StringComparison.OrdinalIgnoreCase),
            because: "C9 must not starve with BudgetExhausted when downstream budget reservation is active");
    }

    public sealed class L1CatalogEntryEntity
    {
        public Guid Id { get; set; }

        public string Code { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string? OwnerUserId { get; set; }

        public string CreatedBy { get; set; } = string.Empty;

        public string UpdatedBy { get; set; } = string.Empty;
    }

    public sealed class L1CatalogCreateOrUpdateRequest
    {
        public string Title { get; set; } = "Default Title";
    }

    public sealed class L1SingleTenantDbContext(DbContextOptions<L1SingleTenantDbContext> options) : DbContext(options)
    {
        public DbSet<L1CatalogEntryEntity> CatalogEntries => Set<L1CatalogEntryEntity>();
    }

    [ApiController]
    [Authorize]
    [Route("api/l1-catalog")]
    public sealed class L1CatalogController(L1SingleTenantDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] L1CatalogCreateOrUpdateRequest req, CancellationToken ct)
        {
            string sub = User.FindFirstValue("sub") ?? string.Empty;
            string mode = L1SingleTenantStartup.CurrentMode;
            bool assignOwner = mode is "USER_OWNED_SAFE" or "USER_OWNED_LEAK";

            L1CatalogEntryEntity entity = new()
            {
                Id = Guid.NewGuid(),
                Code = "CAT-" + Guid.NewGuid().ToString("N")[..6],
                Title = req.Title,
                OwnerUserId = assignOwner ? sub : null,
                CreatedBy = sub,
                UpdatedBy = sub
            };
            db.CatalogEntries.Add(entity);
            await db.SaveChangesAsync(ct);

            return Created($"/api/l1-catalog/{entity.Id}", new
            {
                isSuccess = true,
                data = new { id = entity.Id, code = entity.Code, title = entity.Title }
            });
        }

        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string sub = User.FindFirstValue("sub") ?? string.Empty;
            bool filterByOwner = string.Equals(L1SingleTenantStartup.CurrentMode, "USER_OWNED_SAFE", StringComparison.Ordinal);

            IQueryable<L1CatalogEntryEntity> query = db.CatalogEntries.AsNoTracking();
            if (filterByOwner)
            {
                query = query.Where(x => x.OwnerUserId == sub);
            }

            List<L1CatalogEntryEntity> rows = await query.OrderBy(static x => x.Code).ToListAsync(ct);
            return Ok(new
            {
                isSuccess = true,
                data = rows.Select(static r => new { id = r.Id, code = r.Code, title = r.Title })
            });
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> UpdateAsync(Guid id, [FromBody] L1CatalogCreateOrUpdateRequest req, CancellationToken ct)
        {
            string sub = User.FindFirstValue("sub") ?? string.Empty;
            string role = User.FindFirstValue("role") ?? string.Empty;
            string mode = L1SingleTenantStartup.CurrentMode;

            if (string.Equals(mode, "SHARED_ID_CODE", StringComparison.Ordinal)
                && !string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { isSuccess = false, error = "FORBIDDEN" });
            }

            L1CatalogEntryEntity? entity = await db.CatalogEntries.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (entity is null)
            {
                return NotFound();
            }

            if (string.Equals(mode, "USER_OWNED_SAFE", StringComparison.Ordinal)
                && !string.Equals(entity.OwnerUserId, sub, StringComparison.OrdinalIgnoreCase))
            {
                return NotFound();
            }

            entity.Title = req.Title;
            entity.UpdatedBy = sub;
            await db.SaveChangesAsync(ct);

            return Ok(new { isSuccess = true, data = new { id = entity.Id, code = entity.Code, title = entity.Title } });
        }
    }

    public sealed class L1SingleTenantStartup
    {
        public static string CurrentMode { get; set; } = "SHARED_ID_CODE";

        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<L1SingleTenantDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(L1CatalogController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                L1SingleTenantDbContext db = scope.ServiceProvider.GetRequiredService<L1SingleTenantDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class L3NoticeEntity
    {
        public Guid Id { get; set; }

        public string Headline { get; set; } = string.Empty;

        public string Status { get; set; } = "Draft";
    }

    public sealed class L3NoticeRequest
    {
        public string Headline { get; set; } = "Notice";
    }

    public sealed class L3BudgetDbContext(DbContextOptions<L3BudgetDbContext> options) : DbContext(options)
    {
        public DbSet<L3NoticeEntity> Notices => Set<L3NoticeEntity>();
    }

    [ApiController]
    [Authorize]
    public sealed class L3BudgetReservationController(L3BudgetDbContext db) : ControllerBase
    {
        [HttpPost("api/l3-alpha")]
        public async Task<IActionResult> CreateAlphaAsync([FromBody] L3NoticeRequest req, CancellationToken ct)
            => await CreateInternalAsync("api/l3-alpha", req, ct);

        [HttpPost("api/l3-alpha/{id:guid}/lock")]
        public async Task<IActionResult> LockAlphaAsync(Guid id, CancellationToken ct)
            => await LockInternalAsync(id, ct);

        [HttpPut("api/l3-alpha/{id:guid}")]
        public async Task<IActionResult> UpdateAlphaAsync(Guid id, [FromBody] L3NoticeRequest req, CancellationToken ct)
            => await UpdateInternalAsync(id, req, ct);

        [HttpDelete("api/l3-alpha/{id:guid}")]
        public async Task<IActionResult> DeleteAlphaAsync(Guid id, CancellationToken ct)
            => await DeleteInternalAsync(id, ct);

        [HttpPost("api/l3-beta")]
        public async Task<IActionResult> CreateBetaAsync([FromBody] L3NoticeRequest req, CancellationToken ct)
            => await CreateInternalAsync("api/l3-beta", req, ct);

        [HttpPost("api/l3-beta/{id:guid}/lock")]
        public async Task<IActionResult> LockBetaAsync(Guid id, CancellationToken ct)
            => await LockInternalAsync(id, ct);

        [HttpPut("api/l3-beta/{id:guid}")]
        public async Task<IActionResult> UpdateBetaAsync(Guid id, [FromBody] L3NoticeRequest req, CancellationToken ct)
            => await UpdateInternalAsync(id, req, ct);

        [HttpDelete("api/l3-beta/{id:guid}")]
        public async Task<IActionResult> DeleteBetaAsync(Guid id, CancellationToken ct)
            => await DeleteInternalAsync(id, ct);

        [HttpPost("api/l3-gamma")]
        public async Task<IActionResult> CreateGammaAsync([FromBody] L3NoticeRequest req, CancellationToken ct)
            => await CreateInternalAsync("api/l3-gamma", req, ct);

        [HttpPost("api/l3-gamma/{id:guid}/lock")]
        public async Task<IActionResult> LockGammaAsync(Guid id, CancellationToken ct)
            => await LockInternalAsync(id, ct);

        [HttpPut("api/l3-gamma/{id:guid}")]
        public async Task<IActionResult> UpdateGammaAsync(Guid id, [FromBody] L3NoticeRequest req, CancellationToken ct)
            => await UpdateInternalAsync(id, req, ct);

        [HttpDelete("api/l3-gamma/{id:guid}")]
        public async Task<IActionResult> DeleteGammaAsync(Guid id, CancellationToken ct)
            => await DeleteInternalAsync(id, ct);

        [HttpPost("api/l3-notices")]
        public async Task<IActionResult> CreateNoticeAsync([FromBody] L3NoticeRequest req, CancellationToken ct)
            => await CreateInternalAsync("api/l3-notices", req, ct);

        [HttpGet("api/l3-notices/{id:guid}/preview")]
        public async Task<IActionResult> PreviewNoticeAsync(Guid id, CancellationToken ct)
        {
            L3NoticeEntity? row = await db.Notices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (row is null)
            {
                return NotFound();
            }

            return Content($"<html><body><div>{row.Headline}</div></body></html>", "text/html");
        }

        private async Task<IActionResult> CreateInternalAsync(string prefix, L3NoticeRequest req, CancellationToken ct)
        {
            L3NoticeEntity row = new() { Id = Guid.NewGuid(), Headline = req.Headline, Status = "Draft" };
            db.Notices.Add(row);
            await db.SaveChangesAsync(ct);
            return Created($"/{prefix}/{row.Id}", new { isSuccess = true, data = new { id = row.Id, headline = row.Headline } });
        }

        private async Task<IActionResult> LockInternalAsync(Guid id, CancellationToken ct)
        {
            L3NoticeEntity? row = await db.Notices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (row is null)
            {
                return NotFound();
            }

            row.Status = "Locked";
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = new { id = row.Id, status = row.Status } });
        }

        private async Task<IActionResult> UpdateInternalAsync(Guid id, L3NoticeRequest req, CancellationToken ct)
        {
            L3NoticeEntity? row = await db.Notices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (row is null)
            {
                return NotFound();
            }

            row.Headline = req.Headline;
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = new { id = row.Id, headline = row.Headline } });
        }

        private async Task<IActionResult> DeleteInternalAsync(Guid id, CancellationToken ct)
        {
            L3NoticeEntity? row = await db.Notices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (row is null)
            {
                return NotFound();
            }

            db.Notices.Remove(row);
            await db.SaveChangesAsync(ct);
            return NoContent();
        }
    }

    public sealed class L3BudgetReservationStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<L3BudgetDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("NoHyphenJwt")
                .AddScheme<AuthenticationSchemeOptions, NoHyphenJwtHandler>("NoHyphenJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(L3BudgetReservationController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                L3BudgetDbContext db = scope.ServiceProvider.GetRequiredService<L3BudgetDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // L2 (Wave 30c): Incoming History Table vs Pure Binary / Unique-Key Link Table
    // =========================================================================

    [Fact]
    public async Task L2_IncomingLinkTable_HistoryTableCapsAtHigh_PureBinaryAndUniqueKeyStayCritical()
    {
        const string victimTenant = "11111111-1111-4111-8111-111111111111";
        const string attackerTenant = "22222222-2222-4222-8222-222222222222";

        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<L2IncomingLinkTestDbContext>(opt => opt.UseSqlite(connection));
        await using ServiceProvider sp = services.BuildServiceProvider();

        Guid histItemA = Guid.Parse("70000000-0000-4000-8000-000000000001");
        Guid histItemB = Guid.Parse("70000000-0000-4000-8000-000000000002");
        Guid binItemA = Guid.Parse("70000000-0000-4000-8000-000000000003");
        Guid binItemB = Guid.Parse("70000000-0000-4000-8000-000000000004");
        Guid uniqItemA = Guid.Parse("70000000-0000-4000-8000-000000000005");
        Guid uniqItemB = Guid.Parse("70000000-0000-4000-8000-000000000006");

        using (IServiceScope seedScope = sp.CreateScope())
        {
            L2IncomingLinkTestDbContext db = seedScope.ServiceProvider.GetRequiredService<L2IncomingLinkTestDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.HistoryRoots.AddRange(
                new L2HistoryRoot { Id = histItemA, Title = "HistA" },
                new L2HistoryRoot { Id = histItemB, Title = "HistB" });
            db.HistoryLogs.AddRange(
                new L2HistoryLog { Id = Guid.NewGuid(), RootId = histItemA, TenantId = victimTenant, Action = "CREATE", At = DateTime.UtcNow },
                new L2HistoryLog { Id = Guid.NewGuid(), RootId = histItemB, TenantId = attackerTenant, Action = "CREATE", At = DateTime.UtcNow });

            db.BinaryRoots.AddRange(
                new L2BinaryRoot { Id = binItemA, Title = "BinA" },
                new L2BinaryRoot { Id = binItemB, Title = "BinB" });
            db.BinaryLinks.AddRange(
                new L2BinaryLink { Id = Guid.NewGuid(), RootId = binItemA, TenantId = victimTenant },
                new L2BinaryLink { Id = Guid.NewGuid(), RootId = binItemB, TenantId = attackerTenant });

            db.UniqueRoots.AddRange(
                new L2UniqueRoot { Id = uniqItemA, Title = "UniqA" },
                new L2UniqueRoot { Id = uniqItemB, Title = "UniqB" });
            db.UniqueLinks.AddRange(
                new L2UniqueLink { Id = Guid.NewGuid(), RootId = uniqItemA, TenantId = victimTenant, Role = "Owner", Note = "Assigned" },
                new L2UniqueLink { Id = Guid.NewGuid(), RootId = uniqItemB, TenantId = attackerTenant, Role = "Owner", Note = "Assigned" });

            await db.SaveChangesAsync();
        }

        // 1. 4-column child history table without unique key -> IncomingLinkTableUnconfirmed -> capped at High, 0 Critical!
        FlowEntityRowSnapshot histSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(sp, histItemA.ToString("D"), "historyroots");
        histSnap.Found.Should().BeTrue();
        histSnap.CandidateIncomingLinks.Should().NotBeNullOrEmpty();
        CandidateIncomingLinkEvidence histLink = histSnap.CandidateIncomingLinks!.Single(static l => l.TenantColumnName == "TenantId");
        histLink.DomainColumnCount.Should().Be(4);
        histLink.HasUniqueOrCompositeKeyOnRefAndTenant.Should().BeFalse();

        CrossTenantGateDecision histGate = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: histSnap,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: histItemA.ToString("D"));
        histGate.AllowCritical.Should().BeFalse();
        histGate.AllowFinding.Should().BeTrue();
        histGate.MaxAllowedSeverity.Should().Be(MSecuritySeverity.High);
        histGate.Ownership.ProofSource.Should().Be(RowOwnershipProofSource.IncomingLinkTableUnconfirmed);
        histGate.GateEvidence.Should().Contain("IncomingLinkTableOwnershipUnconfirmed=True");

        // 2. Pure 2-column binary link table -> VerifiedLinkTable -> Critical!
        FlowEntityRowSnapshot binSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(sp, binItemA.ToString("D"), "binaryroots");
        binSnap.Found.Should().BeTrue();
        binSnap.CandidateIncomingLinks.Should().NotBeNullOrEmpty();
        CandidateIncomingLinkEvidence binLink = binSnap.CandidateIncomingLinks!.Single(static l => l.TenantColumnName == "TenantId");
        binLink.DomainColumnCount.Should().Be(2);

        CrossTenantGateDecision binGate = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: binSnap,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: binItemA.ToString("D"));
        binGate.AllowCritical.Should().BeTrue();
        binGate.MaxAllowedSeverity.Should().Be(MSecuritySeverity.Critical);
        binGate.Ownership.ProofSource.Should().Be(RowOwnershipProofSource.VerifiedLinkTable);

        // 3. 4-column link table WITH unique index on (RootId, TenantId) -> VerifiedLinkTable -> Critical!
        FlowEntityRowSnapshot uniqSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(sp, uniqItemA.ToString("D"), "uniqueroots");
        uniqSnap.Found.Should().BeTrue();
        uniqSnap.CandidateIncomingLinks.Should().NotBeNullOrEmpty();
        CandidateIncomingLinkEvidence uniqLink = uniqSnap.CandidateIncomingLinks!.Single(static l => l.TenantColumnName == "TenantId");
        uniqLink.DomainColumnCount.Should().Be(4);
        uniqLink.HasUniqueOrCompositeKeyOnRefAndTenant.Should().BeTrue();

        CrossTenantGateDecision uniqGate = CrossTenantVerdictGate.EvaluateWrite(
            ownerSnapshot: uniqSnap,
            hasVerifiedTargetRowMutation: true,
            victimTenantId: victimTenant,
            attackerTenantId: attackerTenant,
            targetEntityId: uniqItemA.ToString("D"));
        uniqGate.AllowCritical.Should().BeTrue();
        uniqGate.MaxAllowedSeverity.Should().Be(MSecuritySeverity.Critical);
        uniqGate.Ownership.ProofSource.Should().Be(RowOwnershipProofSource.VerifiedLinkTable);
    }

    public sealed class L2HistoryRoot { public Guid Id { get; set; } public string Title { get; set; } = string.Empty; }
    public sealed class L2HistoryLog { public Guid Id { get; set; } public Guid RootId { get; set; } public L2HistoryRoot? Root { get; set; } public string TenantId { get; set; } = string.Empty; public string Action { get; set; } = string.Empty; public DateTime At { get; set; } }
    public sealed class L2BinaryRoot { public Guid Id { get; set; } public string Title { get; set; } = string.Empty; }
    public sealed class L2BinaryLink { public Guid Id { get; set; } public Guid RootId { get; set; } public L2BinaryRoot? Root { get; set; } public string TenantId { get; set; } = string.Empty; }
    public sealed class L2UniqueRoot { public Guid Id { get; set; } public string Title { get; set; } = string.Empty; }
    public sealed class L2UniqueLink { public Guid Id { get; set; } public Guid RootId { get; set; } public L2UniqueRoot? Root { get; set; } public string TenantId { get; set; } = string.Empty; public string Role { get; set; } = string.Empty; public string Note { get; set; } = string.Empty; }

    public sealed class L2IncomingLinkTestDbContext(DbContextOptions<L2IncomingLinkTestDbContext> options) : DbContext(options)
    {
        public DbSet<L2HistoryRoot> HistoryRoots => Set<L2HistoryRoot>();
        public DbSet<L2HistoryLog> HistoryLogs => Set<L2HistoryLog>();
        public DbSet<L2BinaryRoot> BinaryRoots => Set<L2BinaryRoot>();
        public DbSet<L2BinaryLink> BinaryLinks => Set<L2BinaryLink>();
        public DbSet<L2UniqueRoot> UniqueRoots => Set<L2UniqueRoot>();
        public DbSet<L2UniqueLink> UniqueLinks => Set<L2UniqueLink>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<L2HistoryLog>().HasOne(static x => x.Root).WithMany().HasForeignKey(static x => x.RootId);
            modelBuilder.Entity<L2BinaryLink>().HasOne(static x => x.Root).WithMany().HasForeignKey(static x => x.RootId);
            modelBuilder.Entity<L2UniqueLink>(e =>
            {
                e.HasOne(static x => x.Root).WithMany().HasForeignKey(static x => x.RootId);
                e.HasIndex(static x => new { x.RootId, x.TenantId }).IsUnique();
            });
        }
    }
}
