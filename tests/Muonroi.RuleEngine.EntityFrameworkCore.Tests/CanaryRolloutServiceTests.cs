using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions.Rules;
using Muonroi.RuleEngine.Runtime.Rules;
using NSubstitute;

namespace Muonroi.RuleEngine.EntityFrameworkCore.Tests;

public sealed class CanaryRolloutServiceTests
{
    private static RuleEngineDbContext CreateContext()
    {
        DbContextOptions<RuleEngineDbContext> options = new DbContextOptionsBuilder<RuleEngineDbContext>()
            .UseInMemoryDatabase($"canary-svc-{Guid.NewGuid():N}")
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
    public async Task StartCanaryAsync_ValidatesGuardsTargetsAndRuleStatus()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        IRuleSetAuditStore audit = Substitute.For<IRuleSetAuditStore>();
        CanaryRolloutService svc = new(db, store, audit, executionContextAccessor: CreateContextAccessor("t1"));

        // Basic guards
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(null!)).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "", Version = 1, TargetPercentage = 10 })).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 0, TargetPercentage = 10 })).Should().ThrowAsync<MArgumentException>();

        // Missing target (null array & empty array)
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 1, TargetTenantIds = null!, TargetPercentage = null }))
            .Should().ThrowAsync<MInternalException>();
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 1, TargetTenantIds = [], TargetPercentage = null }))
            .Should().ThrowAsync<MInternalException>();

        // Out of range percentages
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 1, TargetPercentage = 0 }))
            .Should().ThrowAsync<MInternalException>();
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 1, TargetPercentage = 100 }))
            .Should().ThrowAsync<MInternalException>();

        // Rule not found
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 1, TargetPercentage = 10 }))
            .Should().ThrowAsync<MNotFoundException>();

        // Disallowed statuses: Draft, PendingApproval, Rejected
        db.RuleSets.AddRange(
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.Draft },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 2, Json = "{}", Status = RuleSetStatus.PendingApproval },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 3, Json = "{}", Status = RuleSetStatus.Rejected });
        await db.SaveChangesAsync();

        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 1, TargetPercentage = 10 })).Should().ThrowAsync<MInternalException>();
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 2, TargetPercentage = 10 })).Should().ThrowAsync<MInternalException>();
        await FluentActions.Awaiting(() => svc.StartCanaryAsync(new StartCanaryRequest { WorkflowName = "wf", Version = 3, TargetPercentage = 10 })).Should().ThrowAsync<MInternalException>();
    }

    [Fact]
    public async Task StartCanaryAsync_SupersedesExistingAndNormalizesTenantsAndPercentage()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        IRuleSetAuditStore audit = Substitute.For<IRuleSetAuditStore>();
        IRuleSetChangeNotifier notifier = Substitute.For<IRuleSetChangeNotifier>();
        using MemoryCache cache = new(new MemoryCacheOptions());
        ISystemExecutionContextAccessor accessor = CreateContextAccessor("t1");

        db.RuleSets.AddRange(
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.Approved },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "t1", WorkflowName = "wf", Version = 2, Json = "{}", Status = RuleSetStatus.Active });
        await db.SaveChangesAsync();

        CanaryRolloutService svc = new(db, store, audit, notifier, cache, accessor);

        // Start tenant-targeted canary with whitespace/duplicates and empty StartedBy -> defaults to "system"
        CanaryRolloutRecord first = await svc.StartCanaryAsync(new StartCanaryRequest
        {
            WorkflowName = " wf ",
            Version = 1,
            TargetTenantIds = [" tenant-b ", "tenant-a", "TENANT-A", "   "],
            StartedBy = ""
        });
        first.TargetTenantIds.Should().Equal("tenant-a", "tenant-b");
        first.StartedBy.Should().Be("system");
        first.Status.Should().Be(CanaryStatus.Active);

        // Start percentage canary without notifier/cache (supersedes first)
        CanaryRolloutService svcBare = new(db, store, audit, notifier: null, memoryCache: null, accessor);
        CanaryRolloutRecord second = await svcBare.StartCanaryAsync(new StartCanaryRequest
        {
            WorkflowName = "wf",
            Version = 2,
            TargetTenantIds = null!,
            TargetPercentage = 25,
            StartedBy = "  alice  "
        });
        second.TargetTenantIds.Should().BeEmpty();
        second.TargetPercentage.Should().Be(25);
        second.StartedBy.Should().Be("alice");

        CanaryRolloutRecord reloadedFirst = await db.CanaryRollouts.SingleAsync(x => x.Id == first.Id);
        reloadedFirst.Status.Should().Be(CanaryStatus.RolledBack);
        reloadedFirst.RolledBackBy.Should().Be("alice");
        reloadedFirst.RollbackReason.Should().Contain("Superseded");

        await audit.Received(1).AppendAsync(Arg.Is<RuleSetAuditEntry>(e => e.Action == "StartCanary" && e.Detail == "tenants:tenant-a,tenant-b"), Arg.Any<CancellationToken>());
        await audit.Received(1).AppendAsync(Arg.Is<RuleSetAuditEntry>(e => e.Action == "StartCanary" && e.Detail == "percentage:25"), Arg.Any<CancellationToken>());
        await notifier.Received(1).PublishAsync(Arg.Is<RuleSetChangeEvent>(e => e.ChangeType == RuleSetChangeTypes.CanaryStarted), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PromoteAndRollbackCanaryAsync_CoverGuardsInvalidStateAndSuccessPaths()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        IRuleSetAuditStore audit = Substitute.For<IRuleSetAuditStore>();
        IRuleSetChangeNotifier notifier = Substitute.For<IRuleSetChangeNotifier>();
        using MemoryCache cache = new(new MemoryCacheOptions());
        ISystemExecutionContextAccessor accessor = CreateContextAccessor(null); // -> "default"

        CanaryRolloutService svc = new(db, store, audit, notifier, cache, accessor);
        CanaryRolloutService svcNoDeps = new(db, store, audit, notifier: null, memoryCache: null, executionContextAccessor: null);

        // Promote guards
        await FluentActions.Awaiting(() => svc.PromoteCanaryAsync(Guid.Empty, "alice")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svc.PromoteCanaryAsync(Guid.NewGuid(), "")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svc.PromoteCanaryAsync(Guid.NewGuid(), "alice")).Should().ThrowAsync<MNotFoundException>();

        // Rollback guards
        await FluentActions.Awaiting(() => svc.RollbackCanaryAsync(Guid.Empty, "alice", "err")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svc.RollbackCanaryAsync(Guid.NewGuid(), "", "err")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svc.RollbackCanaryAsync(Guid.NewGuid(), "alice", "")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svc.RollbackCanaryAsync(Guid.NewGuid(), "alice", "err")).Should().ThrowAsync<MNotFoundException>();

        CanaryRolloutRecord r1 = new() { Id = Guid.NewGuid(), TenantId = "default", WorkflowName = "wf", Version = 2, Status = CanaryStatus.Active, TargetPercentage = 50 };
        CanaryRolloutRecord r2 = new() { Id = Guid.NewGuid(), TenantId = "default", WorkflowName = "wf", Version = 3, Status = CanaryStatus.Active, TargetPercentage = 50 };
        CanaryRolloutRecord r3 = new() { Id = Guid.NewGuid(), TenantId = "default", WorkflowName = "wf", Version = 4, Status = CanaryStatus.Active, TargetPercentage = 50 };
        CanaryRolloutRecord r4 = new() { Id = Guid.NewGuid(), TenantId = "default", WorkflowName = "wf", Version = 5, Status = CanaryStatus.Active, TargetPercentage = 50 };
        db.CanaryRollouts.AddRange(r1, r2, r3, r4);
        await db.SaveChangesAsync();

        // Promote r1 with notifier & cache
        await svc.PromoteCanaryAsync(r1.Id, " alice ");
        (await db.CanaryRollouts.SingleAsync(x => x.Id == r1.Id)).Status.Should().Be(CanaryStatus.Promoted);
        await store.Received(1).SetActiveVersionAsync("wf", 2, Arg.Any<CancellationToken>());
        await notifier.Received(1).PublishAsync(Arg.Is<RuleSetChangeEvent>(e => e.ChangeType == RuleSetChangeTypes.CanaryPromoted), Arg.Any<CancellationToken>());

        // Promoting non-active r1 fails
        await FluentActions.Awaiting(() => svc.PromoteCanaryAsync(r1.Id, "alice")).Should().ThrowAsync<MInternalException>();

        // Promote r2 without notifier & cache
        await svcNoDeps.PromoteCanaryAsync(r2.Id, "bob");
        (await db.CanaryRollouts.SingleAsync(x => x.Id == r2.Id)).Status.Should().Be(CanaryStatus.Promoted);

        // Rollback r3 with notifier & cache
        await svc.RollbackCanaryAsync(r3.Id, " carol ", "  regression  ");
        CanaryRolloutRecord rolled = await db.CanaryRollouts.SingleAsync(x => x.Id == r3.Id);
        rolled.Status.Should().Be(CanaryStatus.RolledBack);
        rolled.RolledBackBy.Should().Be("carol");
        rolled.RollbackReason.Should().Be("regression");
        await notifier.Received(1).PublishAsync(Arg.Is<RuleSetChangeEvent>(e => e.ChangeType == RuleSetChangeTypes.CanaryRolledBack), Arg.Any<CancellationToken>());

        // Rolling back non-active r3 fails
        await FluentActions.Awaiting(() => svc.RollbackCanaryAsync(r3.Id, "carol", "again")).Should().ThrowAsync<MInternalException>();

        // Rollback r4 without notifier & cache
        await svcNoDeps.RollbackCanaryAsync(r4.Id, "dave", "cleanup");
        (await db.CanaryRollouts.SingleAsync(x => x.Id == r4.Id)).Status.Should().Be(CanaryStatus.RolledBack);
    }

    [Fact]
    public async Task LookupMethods_CoverTenantListPercentageUnconfiguredAndCaching()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        IRuleSetAuditStore audit = Substitute.For<IRuleSetAuditStore>();
        using MemoryCache cache = new(new MemoryCacheOptions());
        ISystemExecutionContextAccessor accessor = CreateContextAccessor("cp-tenant");

        CanaryRolloutService svc = new(db, store, audit, memoryCache: cache, executionContextAccessor: accessor);
        CanaryRolloutService svcNoCache = new(db, store, audit, memoryCache: null, executionContextAccessor: accessor);

        // Guards & blank tenantId
        await FluentActions.Awaiting(() => svc.GetCanaryVersionForTenantAsync("", "t1")).Should().ThrowAsync<MArgumentException>();
        (await svc.GetCanaryVersionForTenantAsync("wf", "   ")).Should().BeNull();
        (await svc.IsCanaryActiveForTenantAsync("wf", "")).Should().BeFalse();

        // Seed 3 active rollouts:
        // 1) empty targets & null percentage (hits !rollout.TargetPercentage.HasValue -> false)
        // 2) explicit tenant list
        // 3) percentage bucket
        DateTimeOffset now = DateTimeOffset.UtcNow;
        db.CanaryRollouts.AddRange(
            new CanaryRolloutRecord { Id = Guid.NewGuid(), TenantId = "cp-tenant", WorkflowName = "wf-empty", Version = 1, Status = CanaryStatus.Active, TargetTenantIds = [], TargetPercentage = null, StartedAt = now },
            new CanaryRolloutRecord { Id = Guid.NewGuid(), TenantId = "cp-tenant", WorkflowName = "wf-list", Version = 2, Status = CanaryStatus.Active, TargetTenantIds = ["alpha"], StartedAt = now },
            new CanaryRolloutRecord { Id = Guid.NewGuid(), TenantId = "cp-tenant", WorkflowName = "wf-pct", Version = 3, Status = CanaryStatus.Active, TargetTenantIds = [], TargetPercentage = 50, StartedAt = now });
        await db.SaveChangesAsync();

        // Empty targets -> null
        (await svc.GetCanaryVersionForTenantAsync("wf-empty", "any")).Should().BeNull();

        // Explicit tenant match (case-insensitive) & non-match + cache hit on second call
        (await svc.IsCanaryActiveForTenantAsync("wf-list", "ALPHA")).Should().BeTrue();
        (await svc.GetCanaryVersionForTenantAsync("wf-list", "ALPHA")).Should().Be(2); // cache hit!
        (await svc.GetCanaryVersionForTenantAsync("wf-list", "beta")).Should().BeNull();
        (await svcNoCache.GetCanaryVersionForTenantAsync("wf-list", "alpha")).Should().Be(2);

        // Percentage targeting: deterministically find one tenant with bucket < 50 and one with bucket >= 50
        string inBucket = Enumerable.Range(0, 500)
            .Select(i => $"tenant-in-{i}")
            .First(t => (SHA256.HashData(Encoding.UTF8.GetBytes(t))[0] % 100) < 50);
        string outBucket = Enumerable.Range(0, 500)
            .Select(i => $"tenant-out-{i}")
            .First(t => (SHA256.HashData(Encoding.UTF8.GetBytes(t))[0] % 100) >= 50);

        (await svc.GetCanaryVersionForTenantAsync("wf-pct", inBucket)).Should().Be(3);
        (await svc.GetCanaryVersionForTenantAsync("wf-pct", outBucket)).Should().BeNull();
    }
}
