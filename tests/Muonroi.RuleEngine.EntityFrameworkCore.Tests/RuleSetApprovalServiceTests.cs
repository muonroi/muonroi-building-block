using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions.Rules;
using Muonroi.RuleEngine.Runtime.Rules;
using NSubstitute;

namespace Muonroi.RuleEngine.EntityFrameworkCore.Tests;

public sealed class RuleSetApprovalServiceTests
{
    private static RuleEngineDbContext CreateContext()
    {
        DbContextOptions<RuleEngineDbContext> options = new DbContextOptionsBuilder<RuleEngineDbContext>()
            .UseInMemoryDatabase($"approval-svc-{Guid.NewGuid():N}")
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
    public async Task SubmitForApprovalAsync_CoversGuardsInvalidStateAndSuccessWithAndWithoutNotifier()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetAuditStore audit = Substitute.For<IRuleSetAuditStore>();
        IRuleSetChangeNotifier notifier = Substitute.For<IRuleSetChangeNotifier>();
        ISystemExecutionContextAccessor accessor = CreateContextAccessor("tenant-1");

        RuleSetApprovalService svcWithNotifier = new(db, audit, notifier, accessor);
        RuleSetApprovalService svcNoNotifier = new(db, audit, notifier: null, executionContextAccessor: null);

        // Guards
        await FluentActions.Awaiting(() => svcWithNotifier.SubmitForApprovalAsync("", 1, "alice")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.SubmitForApprovalAsync("wf", 1, "")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.SubmitForApprovalAsync("wf", 0, "alice")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.SubmitForApprovalAsync("wf", 1, "alice")).Should().ThrowAsync<MNotFoundException>();

        // Seed Active (invalid status), Rejected (passes service guard, hits DbContext immutability guard), Draft (valid)
        db.RuleSets.AddRange(
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "tenant-1", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.Active },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "tenant-1", WorkflowName = "wf", Version = 2, Json = "{}", Status = RuleSetStatus.Draft },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "tenant-1", WorkflowName = "wf", Version = 3, Json = "{}", Status = RuleSetStatus.Rejected },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "default", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.Draft });
        await db.SaveChangesAsync();

        await FluentActions.Awaiting(() => svcWithNotifier.SubmitForApprovalAsync("wf", 1, "alice"))
            .Should().ThrowAsync<MInternalException>()
            .WithMessage("*cannot be submitted*");

        // Rejected status passes service status check then is rejected by DbContext transition guard
        await FluentActions.Awaiting(() => svcWithNotifier.SubmitForApprovalAsync("wf", 3, "alice"))
            .Should().ThrowAsync<MInternalException>();
        db.ChangeTracker.Clear();

        // Valid submission with notifier
        RuleSetRecord submitted = await svcWithNotifier.SubmitForApprovalAsync(" wf ", 2, " alice ");
        submitted.Status.Should().Be(RuleSetStatus.PendingApproval);
        submitted.SubmittedBy.Should().Be("alice");
        submitted.SubmittedAt.Should().NotBeNull();
        await audit.Received(1).AppendAsync(Arg.Is<RuleSetAuditEntry>(e => e.Action == "SubmitForApproval" && e.Actor == "alice"), Arg.Any<CancellationToken>());
        await notifier.Received(1).PublishAsync(Arg.Is<RuleSetChangeEvent>(e => e.ChangeType == RuleSetChangeTypes.SubmittedForApproval), Arg.Any<CancellationToken>());

        // Valid submission without notifier (uses default tenant fallback)
        RuleSetRecord submittedDefault = await svcNoNotifier.SubmitForApprovalAsync("wf", 1, "bob");
        submittedDefault.Status.Should().Be(RuleSetStatus.PendingApproval);
        submittedDefault.TenantId.Should().Be("default");
    }

    [Fact]
    public async Task ApproveAsync_CoversGuardsMakerCheckerAndSuccessWithAndWithoutNotifier()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetAuditStore audit = Substitute.For<IRuleSetAuditStore>();
        IRuleSetChangeNotifier notifier = Substitute.For<IRuleSetChangeNotifier>();
        ISystemExecutionContextAccessor accessor = CreateContextAccessor("tenant-1");

        RuleSetApprovalService svcWithNotifier = new(db, audit, notifier, accessor);
        RuleSetApprovalService svcNoNotifier = new(db, audit, notifier: null, CreateContextAccessor("  "));

        // Guards
        await FluentActions.Awaiting(() => svcWithNotifier.ApproveAsync("", 1, "bob")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.ApproveAsync("wf", 1, "")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.ApproveAsync("wf", 0, "bob")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.ApproveAsync("wf", 1, "bob")).Should().ThrowAsync<MNotFoundException>();

        db.RuleSets.AddRange(
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "tenant-1", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.Draft },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "tenant-1", WorkflowName = "wf", Version = 2, Json = "{}", Status = RuleSetStatus.PendingApproval, SubmittedBy = "alice" },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "default", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.PendingApproval, SubmittedBy = null });
        await db.SaveChangesAsync();

        // Wrong status
        await FluentActions.Awaiting(() => svcWithNotifier.ApproveAsync("wf", 1, "bob"))
            .Should().ThrowAsync<MInternalException>()
            .WithMessage("*cannot be approved*");

        // Maker-checker violation (case-insensitive)
        await FluentActions.Awaiting(() => svcWithNotifier.ApproveAsync("wf", 2, "ALICE"))
            .Should().ThrowAsync<MInternalException>()
            .WithMessage("*Maker-checker violation*");

        // Valid approval with notifier
        RuleSetRecord approved = await svcWithNotifier.ApproveAsync(" wf ", 2, " bob ");
        approved.Status.Should().Be(RuleSetStatus.Approved);
        approved.ApprovedBy.Should().Be("bob");
        approved.ApprovedAt.Should().NotBeNull();
        await audit.Received(1).AppendAsync(Arg.Is<RuleSetAuditEntry>(e => e.Action == "Approve" && e.Actor == "bob"), Arg.Any<CancellationToken>());
        await notifier.Received(1).PublishAsync(Arg.Is<RuleSetChangeEvent>(e => e.ChangeType == RuleSetChangeTypes.Approved), Arg.Any<CancellationToken>());

        // Valid approval without notifier and with null SubmittedBy
        RuleSetRecord approvedNoSubmitter = await svcNoNotifier.ApproveAsync("wf", 1, "carol");
        approvedNoSubmitter.Status.Should().Be(RuleSetStatus.Approved);
        approvedNoSubmitter.ApprovedBy.Should().Be("carol");
    }

    [Fact]
    public async Task RejectAsync_CoversGuardsInvalidStateAndSuccessWithAndWithoutNotifier()
    {
        await using RuleEngineDbContext db = CreateContext();
        IRuleSetAuditStore audit = Substitute.For<IRuleSetAuditStore>();
        IRuleSetChangeNotifier notifier = Substitute.For<IRuleSetChangeNotifier>();
        ISystemExecutionContextAccessor accessor = CreateContextAccessor("tenant-1");

        RuleSetApprovalService svcWithNotifier = new(db, audit, notifier, accessor);
        RuleSetApprovalService svcNoNotifier = new(db, audit, notifier: null, CreateContextAccessor(""));

        // Guards
        await FluentActions.Awaiting(() => svcWithNotifier.RejectAsync("", 1, "bob", "bad")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.RejectAsync("wf", 1, "", "bad")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.RejectAsync("wf", 1, "bob", "")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.RejectAsync("wf", 0, "bob", "bad")).Should().ThrowAsync<MArgumentException>();
        await FluentActions.Awaiting(() => svcWithNotifier.RejectAsync("wf", 1, "bob", "bad")).Should().ThrowAsync<MNotFoundException>();

        db.RuleSets.AddRange(
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "tenant-1", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.Draft },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "tenant-1", WorkflowName = "wf", Version = 2, Json = "{}", Status = RuleSetStatus.PendingApproval, SubmittedBy = "alice" },
            new RuleSetRecord { Id = Guid.NewGuid(), TenantId = "default", WorkflowName = "wf", Version = 1, Json = "{}", Status = RuleSetStatus.PendingApproval, SubmittedBy = "alice" });
        await db.SaveChangesAsync();

        // Wrong status
        await FluentActions.Awaiting(() => svcWithNotifier.RejectAsync("wf", 1, "bob", "not pending"))
            .Should().ThrowAsync<MInternalException>()
            .WithMessage("*cannot be rejected*");

        // Valid rejection with notifier
        RuleSetRecord rejected = await svcWithNotifier.RejectAsync(" wf ", 2, " bob ", "  missing test  ");
        rejected.Status.Should().Be(RuleSetStatus.Draft);
        rejected.RejectedBy.Should().Be("bob");
        rejected.RejectedReason.Should().Be("missing test");
        await audit.Received(1).AppendAsync(Arg.Is<RuleSetAuditEntry>(e => e.Action == "Reject" && e.Detail == "missing test"), Arg.Any<CancellationToken>());
        await notifier.Received(1).PublishAsync(Arg.Is<RuleSetChangeEvent>(e => e.ChangeType == RuleSetChangeTypes.Rejected), Arg.Any<CancellationToken>());

        // Valid rejection without notifier
        RuleSetRecord rejectedNoNotifier = await svcNoNotifier.RejectAsync("wf", 1, "carol", "needs work");
        rejectedNoNotifier.Status.Should().Be(RuleSetStatus.Draft);
        rejectedNoNotifier.RejectedBy.Should().Be("carol");
    }
}
