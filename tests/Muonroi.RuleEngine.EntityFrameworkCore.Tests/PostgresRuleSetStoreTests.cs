using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions.Rules;
using Muonroi.RuleEngine.Runtime.Rules;
using NSubstitute;

namespace Muonroi.RuleEngine.EntityFrameworkCore.Tests;

public sealed class PostgresRuleSetStoreTests
{
    private static RuleEngineDbContext CreateContext()
    {
        DbContextOptions<RuleEngineDbContext> options = new DbContextOptionsBuilder<RuleEngineDbContext>()
            .UseInMemoryDatabase($"ruleset-store-{Guid.NewGuid():N}")
            .Options;
        return new RuleEngineDbContext(options);
    }

    private static ISystemExecutionContextAccessor CreateContextAccessor(string? tenantId)
    {
        ISystemExecutionContext ctx = Substitute.For<ISystemExecutionContext>();
        ctx.TenantId.Returns(tenantId);
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns(ctx);
        return accessor;
    }

    [Fact]
    public async Task SaveAsync_Guards_ThrowOnInvalidArguments()
    {
        await using RuleEngineDbContext db = CreateContext();
        PostgresRuleSetStore store = new(db);

        await FluentActions.Awaiting(() => store.SaveAsync("", "{}"))
            .Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => store.SaveAsync("wf", null!))
            .Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task SaveAsync_WithoutApproval_ActivatesNewVersionAndSupersedesPrevious()
    {
        await using RuleEngineDbContext db = CreateContext();
        ISystemExecutionContextAccessor accessor = CreateContextAccessor("tenant-a");
        PostgresRuleSetStore store = new(db, new RuleControlPlaneOptions { RequireApproval = false }, accessor);

        await store.SaveAsync("  orders  ", "{\"v\":1}");
        await store.SaveAsync("orders", "{\"v\":2}");

        List<RuleSetRecord> records = await db.RuleSets.OrderBy(x => x.Version).ToListAsync();
        records.Should().HaveCount(2);

        records[0].TenantId.Should().Be("tenant-a");
        records[0].WorkflowName.Should().Be("orders");
        records[0].Version.Should().Be(1);
        records[0].IsActive.Should().BeFalse();
        records[0].Status.Should().Be(RuleSetStatus.Superseded);

        records[1].Version.Should().Be(2);
        records[1].IsActive.Should().BeTrue();
        records[1].Status.Should().Be(RuleSetStatus.Active);
        records[1].ApprovedBy.Should().Be("system");
        records[1].ApprovedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task SaveAsync_WithoutApproval_DeactivatesNonActiveStatusMarkedIsActive()
    {
        await using RuleEngineDbContext db = CreateContext();
        db.RuleSets.Add(new RuleSetRecord
        {
            Id = Guid.NewGuid(),
            TenantId = "default",
            WorkflowName = "wf",
            Version = 1,
            Json = "{\"v\":1}",
            Status = RuleSetStatus.Approved,
            IsActive = true
        });
        await db.SaveChangesAsync();

        PostgresRuleSetStore store = new(db, new RuleControlPlaneOptions { RequireApproval = false }, CreateContextAccessor("  "));
        await store.SaveAsync("wf", "{\"v\":2}");

        RuleSetRecord v1 = await db.RuleSets.SingleAsync(x => x.Version == 1);
        v1.IsActive.Should().BeFalse();
        v1.Status.Should().Be(RuleSetStatus.Approved);
    }

    [Fact]
    public async Task SaveAsync_WithApprovalRequired_CreatesDraftWithoutDeactivatingActive()
    {
        await using RuleEngineDbContext db = CreateContext();
        PostgresRuleSetStore noApprovalStore = new(db, new RuleControlPlaneOptions { RequireApproval = false }, CreateContextAccessor(null));
        await noApprovalStore.SaveAsync("wf", "{\"v\":1}");

        PostgresRuleSetStore approvalStore = new(db, new RuleControlPlaneOptions { RequireApproval = true }, CreateContextAccessor(null));
        await approvalStore.SaveAsync("wf", "{\"v\":2}");

        List<RuleSetRecord> records = await db.RuleSets.OrderBy(x => x.Version).ToListAsync();
        records[0].IsActive.Should().BeTrue();
        records[0].Status.Should().Be(RuleSetStatus.Active);
        records[1].IsActive.Should().BeFalse();
        records[1].Status.Should().Be(RuleSetStatus.Draft);
        records[1].ApprovedBy.Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_ReturnsRequestedVersionOrActiveOrNull()
    {
        await using RuleEngineDbContext db = CreateContext();
        PostgresRuleSetStore store = new(db, null, CreateContextAccessor("t1"));

        await FluentActions.Awaiting(() => store.GetAsync("   "))
            .Should().ThrowAsync<MArgumentException>();

        (await store.GetAsync("missing")).Should().BeNull();

        await store.SaveAsync("wf", "{\"v\":1}");
        await store.SaveAsync("wf", "{\"v\":2}");

        (await store.GetAsync("wf")).Should().Be("{\"v\":2}");
        (await store.GetAsync("wf", 1)).Should().Be("{\"v\":1}");
        (await store.GetAsync("wf", 99)).Should().BeNull();
    }

    [Fact]
    public async Task SetActiveVersionAsync_CoversGuardsApprovalAndActivationPaths()
    {
        await using RuleEngineDbContext db = CreateContext();
        ISystemExecutionContextAccessor accessor = CreateContextAccessor("t1");
        PostgresRuleSetStore store = new(db, new RuleControlPlaneOptions { RequireApproval = true }, accessor);

        await FluentActions.Awaiting(() => store.SetActiveVersionAsync("", 1))
            .Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => store.SetActiveVersionAsync("wf", 0))
            .Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => store.SetActiveVersionAsync("wf", 1))
            .Should().ThrowAsync<MNotFoundException>();

        // Seed Draft, PendingApproval, Rejected, Approved, and Active records
        db.RuleSets.AddRange(
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.Draft, IsActive = false },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 2, Json = "{}", Status = RuleSetStatus.PendingApproval, IsActive = false },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 3, Json = "{}", Status = RuleSetStatus.Rejected, IsActive = false },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 4, Json = "{}", Status = RuleSetStatus.Active, IsActive = true },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 5, Json = "{}", Status = RuleSetStatus.Approved, IsActive = false },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 6, Json = "{}", Status = RuleSetStatus.Approved, IsActive = true });
        await db.SaveChangesAsync();

        // Draft/PendingApproval/Rejected blocked when RequireApproval=true
        await FluentActions.Awaiting(() => store.SetActiveVersionAsync("wf", 1)).Should().ThrowAsync<MInternalException>();
        await FluentActions.Awaiting(() => store.SetActiveVersionAsync("wf", 2)).Should().ThrowAsync<MInternalException>();
        await FluentActions.Awaiting(() => store.SetActiveVersionAsync("wf", 3)).Should().ThrowAsync<MInternalException>();

        // Activating already-active v4 hits item.Id == target.Id continue branch & deactivates v6 (non-Active status)
        await store.SetActiveVersionAsync("wf", 4);
        (await db.RuleSets.SingleAsync(x => x.Version == 4)).IsActive.Should().BeTrue();
        (await db.RuleSets.SingleAsync(x => x.Version == 6)).IsActive.Should().BeFalse();

        // Activating Approved v5 supersedes Active v4
        await store.SetActiveVersionAsync("wf", 5);
        (await db.RuleSets.SingleAsync(x => x.Version == 5)).Status.Should().Be(RuleSetStatus.Active);
        (await db.RuleSets.SingleAsync(x => x.Version == 5)).IsActive.Should().BeTrue();
        (await db.RuleSets.SingleAsync(x => x.Version == 4)).Status.Should().Be(RuleSetStatus.Superseded);
        (await db.RuleSets.SingleAsync(x => x.Version == 4)).IsActive.Should().BeFalse();

        // Without RequireApproval, Draft v1 can be activated directly
        PostgresRuleSetStore noApprovalStore = new(db, new RuleControlPlaneOptions { RequireApproval = false }, accessor);
        await noApprovalStore.SetActiveVersionAsync("wf", 1);
        (await db.RuleSets.SingleAsync(x => x.Version == 1)).Status.Should().Be(RuleSetStatus.Active);
    }

    [Fact]
    public async Task QueryMethods_VersionsDetailsActiveAndWorkflows_ReturnExpectedResults()
    {
        await using RuleEngineDbContext db = CreateContext();
        ISystemExecutionContextAccessor accessorA = CreateContextAccessor("tenant-a");
        ISystemExecutionContextAccessor accessorB = CreateContextAccessor("tenant-b");

        PostgresRuleSetStore storeA = new(db, new RuleControlPlaneOptions { RequireApproval = true }, accessorA);
        PostgresRuleSetStore storeB = new(db, new RuleControlPlaneOptions { RequireApproval = false }, accessorB);

        await FluentActions.Awaiting(() => storeA.GetVersionsAsync("")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => storeA.GetVersionDetailsAsync("")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => storeA.GetActiveVersionAsync("")).Should().ThrowAsync<MArgumentException>();

        (await storeA.GetActiveVersionAsync("missing")).Should().BeNull();

        // Tenant A has only Draft versions (no active) -> GetActiveVersionAsync falls back to highest version
        await storeA.SaveAsync("beta", "{\"v\":1}");
        await storeA.SaveAsync("beta", "{\"v\":2}");
        await storeA.SaveAsync("alpha", "{\"v\":1}");

        // Tenant B has active versions
        await storeB.SaveAsync("gamma", "{\"v\":1}");
        await storeB.SaveAsync("gamma", "{\"v\":2}");

        (await storeA.GetVersionsAsync("beta")).Should().Equal(1, 2);
        (await storeA.GetActiveVersionAsync("beta")).Should().Be(2);
        (await storeB.GetActiveVersionAsync("gamma")).Should().Be(2);

        var page = await storeA.GetVersionDetailsAsync("beta", limit: 1, offset: 1);
        page.Should().ContainSingle();
        page[0].Version.Should().Be(1);
        page[0].Status.Should().Be("Draft");
        page[0].IsActive.Should().BeFalse();

        (await storeA.GetWorkflowsAsync()).Should().Equal("alpha", "beta");
        (await storeB.GetWorkflowsAsync()).Should().Equal("gamma");
    }
}
