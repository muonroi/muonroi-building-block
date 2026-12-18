namespace Muonroi.AspNetCore.RuleEngine.Tests;

public class StoreTests
{
    private readonly InMemoryRuleChangeStore _changeStore;
    private readonly InMemoryRuleChangeProposalStore _proposalStore;
    private readonly IMDateTimeService _dateTimeService;

    public StoreTests()
    {
        _dateTimeService = Substitute.For<IMDateTimeService>();
        _dateTimeService.UtcNow().Returns(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _changeStore = new InMemoryRuleChangeStore(_dateTimeService);
        _proposalStore = new InMemoryRuleChangeProposalStore(_dateTimeService);
    }

    [Fact]
    public async Task ChangeStore_ApplyAndGet_ShouldWork()
    {
        // Arrange
        var request = new RuleOrderChangeRequest
        {
            TenantId = "tenant1",
            EndpointRoute = "/test",
            OrderedRuleCodes = ["rule1", "rule2"]
        };

        // Act
        var record = await _changeStore.ApplyAsync(request, "user1", CancellationToken.None);
        var current = await _changeStore.GetCurrentAsync("tenant1", "/test", CancellationToken.None);
        var history = await _changeStore.GetHistoryAsync("tenant1", "/test", CancellationToken.None);

        // Assert
        record.NewOrder.Should().Equal("rule1", "rule2");
        current.Should().Equal("rule1", "rule2");
        history.Should().HaveCount(1);
    }

    [Fact]
    public async Task ChangeStore_MissingEntries_ShouldReturnEmptyOrNull()
    {
        var current = await _changeStore.GetCurrentAsync("missing", "/none", CancellationToken.None);
        var history = await _changeStore.GetHistoryAsync("missing", "/none", CancellationToken.None);
        var rollback = await _changeStore.RollbackAsync("missing", "/none", "user1", CancellationToken.None);

        current.Should().BeEmpty();
        history.Should().BeEmpty();
        rollback.Should().BeNull();
    }

    [Fact]
    public async Task ChangeStore_NormalizationAndDefaults_ShouldHandleBlankAndDirtyInputs()
    {
        var request = new RuleOrderChangeRequest
        {
            TenantId = "   ",
            EndpointRoute = "  orders///items  ",
            OrderedRuleCodes = [" ", "rule1", "RULE1", " rule2 "]
        };

        var record = await _changeStore.ApplyAsync(request, "   ", CancellationToken.None);
        record.TenantId.Should().Be("_global");
        record.EndpointRoute.Should().Be("/orders/items");
        record.AppliedBy.Should().Be("system");
        record.NewOrder.Should().Equal("rule1", "rule2");

        var rootRequest = new RuleOrderChangeRequest
        {
            TenantId = null,
            EndpointRoute = "   ",
            OrderedRuleCodes = ["r1"]
        };
        var rootRecord = await _changeStore.ApplyAsync(rootRequest, "admin", CancellationToken.None);
        rootRecord.EndpointRoute.Should().Be("/");
        rootRecord.TenantId.Should().Be("_global");

        var rollback = await _changeStore.RollbackAsync("", "", "   ", CancellationToken.None);
        rollback.Should().NotBeNull();
        rollback!.AppliedBy.Should().Be("system");
        rollback.NewOrder.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangeStore_Rollback_ShouldWork()
    {
        // Arrange
        var request1 = new RuleOrderChangeRequest
        {
            TenantId = "tenant1",
            EndpointRoute = "/test",
            OrderedRuleCodes = ["rule1"]
        };
        await _changeStore.ApplyAsync(request1, "user1", CancellationToken.None);

        var request2 = new RuleOrderChangeRequest
        {
            TenantId = "tenant1",
            EndpointRoute = "/test",
            OrderedRuleCodes = ["rule1", "rule2"]
        };
        await _changeStore.ApplyAsync(request2, "user1", CancellationToken.None);

        // Act
        var rolledBack = await _changeStore.RollbackAsync("tenant1", "/test", "user1", CancellationToken.None);
        var current = await _changeStore.GetCurrentAsync("tenant1", "/test", CancellationToken.None);

        // Assert
        rolledBack.Should().NotBeNull();
        rolledBack!.NewOrder.Should().Equal("rule1");
        current.Should().Equal("rule1");
    }

    [Fact]
    public async Task ChangeStore_ShouldThrow_WhenCancellationRequested()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var request = new RuleOrderChangeRequest { TenantId = "t", EndpointRoute = "/a", OrderedRuleCodes = ["r"] };

        await FluentActions.Invoking(() => _changeStore.GetCurrentAsync("t", "/a", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Invoking(() => _changeStore.ApplyAsync(request, "u", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Invoking(() => _changeStore.RollbackAsync("t", "/a", "u", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Invoking(() => _changeStore.GetHistoryAsync("t", "/a", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ProposalStore_ProposeApproveReject_ShouldWork()
    {
        // Arrange
        var request = new ProposeRuleChangeRequest
        {
            TenantId = "tenant1",
            EndpointRoute = "/test",
            OrderedRuleCodes = ["rule1"]
        };

        // Act & Assert - Propose
        var proposal = await _proposalStore.ProposeAsync(request, "proposer", CancellationToken.None);
        proposal.Status.Should().Be(ProposalStatus.Pending);

        var fetched = await _proposalStore.GetAsync(proposal.ProposalId, CancellationToken.None);
        fetched.Should().NotBeNull();
        fetched!.ProposalId.Should().Be(proposal.ProposalId);

        var missing = await _proposalStore.GetAsync(Guid.NewGuid(), CancellationToken.None);
        missing.Should().BeNull();

        var pending = await _proposalStore.ListPendingAsync("tenant1", CancellationToken.None);
        pending.Should().Contain(p => p.ProposalId == proposal.ProposalId);

        // Act & Assert - Approve
        var approved = await _proposalStore.ApproveAsync(proposal.ProposalId, "approver", "ok", CancellationToken.None);
        approved!.Status.Should().Be(ProposalStatus.Approved);
        approved.ReviewedBy.Should().Be("approver");

        // Re-approving / rejecting already approved proposal returns unchanged clone
        var reApproved = await _proposalStore.ApproveAsync(proposal.ProposalId, "other", "again", CancellationToken.None);
        reApproved!.Status.Should().Be(ProposalStatus.Approved);
        reApproved.ReviewedBy.Should().Be("approver");

        var rejectAfterApprove = await _proposalStore.RejectAsync(proposal.ProposalId, "other", "no", CancellationToken.None);
        rejectAfterApprove!.Status.Should().Be(ProposalStatus.Approved);

        // Act & Assert - Reject (new proposal)
        var proposal2 = await _proposalStore.ProposeAsync(request, "proposer", CancellationToken.None);
        var rejected = await _proposalStore.RejectAsync(proposal2.ProposalId, "rejecter", "no", CancellationToken.None);
        rejected!.Status.Should().Be(ProposalStatus.Rejected);

        // Missing IDs for Approve / Reject
        (await _proposalStore.ApproveAsync(Guid.NewGuid(), "a", null, CancellationToken.None)).Should().BeNull();
        (await _proposalStore.RejectAsync(Guid.NewGuid(), "a", null, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ProposalStore_NormalizationDefaultsAndTenantFiltering_ShouldWork()
    {
        var req1 = new ProposeRuleChangeRequest
        {
            TenantId = "  ",
            EndpointRoute = "api//v1///items",
            OrderedRuleCodes = ["  ", "r1", "R1", " r2 "],
            Note = "note1"
        };
        var p1 = await _proposalStore.ProposeAsync(req1, "   ", CancellationToken.None);
        p1.TenantId.Should().Be("_global");
        p1.EndpointRoute.Should().Be("/api/v1/items");
        p1.ProposedBy.Should().Be("system");
        p1.OrderedRuleCodes.Should().Equal("r1", "r2");

        var req2 = new ProposeRuleChangeRequest
        {
            TenantId = "other-tenant",
            EndpointRoute = "   ",
            OrderedRuleCodes = ["r3"]
        };
        var p2 = await _proposalStore.ProposeAsync(req2, "u2", CancellationToken.None);
        p2.EndpointRoute.Should().Be("/");

        var globalPending = await _proposalStore.ListPendingAsync("", CancellationToken.None);
        globalPending.Should().ContainSingle(x => x.ProposalId == p1.ProposalId);

        // Approve & Reject with blank reviewer -> "system"
        var approved = await _proposalStore.ApproveAsync(p1.ProposalId, "  ", "ok", CancellationToken.None);
        approved!.ReviewedBy.Should().Be("system");

        var rejected = await _proposalStore.RejectAsync(p2.ProposalId, "  ", "nope", CancellationToken.None);
        rejected!.ReviewedBy.Should().Be("system");
    }

    [Fact]
    public async Task ProposalStore_ShouldThrow_WhenCancellationRequested()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var req = new ProposeRuleChangeRequest { TenantId = "t", EndpointRoute = "/a", OrderedRuleCodes = ["r"] };

        await FluentActions.Invoking(() => _proposalStore.ProposeAsync(req, "u", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Invoking(() => _proposalStore.GetAsync(Guid.NewGuid(), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Invoking(() => _proposalStore.ApproveAsync(Guid.NewGuid(), "u", null, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Invoking(() => _proposalStore.RejectAsync(Guid.NewGuid(), "u", null, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Invoking(() => _proposalStore.ListPendingAsync("t", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }
}
