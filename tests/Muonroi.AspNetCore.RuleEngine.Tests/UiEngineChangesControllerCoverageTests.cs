using System.Diagnostics;

namespace Muonroi.AspNetCore.RuleEngine.Tests;

public class UiEngineChangesControllerCoverageTests : IDisposable
{
    private readonly ICatalogScanService _catalogScanService = Substitute.For<ICatalogScanService>();
    private readonly IRuleChangeStore _changeStore = Substitute.For<IRuleChangeStore>();
    private readonly IRuleChangeProposalStore _proposalStore = Substitute.For<IRuleChangeProposalStore>();
    private readonly IOptionsMonitor<RuleOptions> _ruleOptionsMonitor = Substitute.For<IOptionsMonitor<RuleOptions>>();
    private readonly IAuthorizationService _authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IAuthorizationPolicyProvider _policyProvider = Substitute.For<IAuthorizationPolicyProvider>();
    private readonly IMDateTimeService _dateTimeService = Substitute.For<IMDateTimeService>();
    private readonly IUiEngineSchemaNotifier _schemaNotifier = Substitute.For<IUiEngineSchemaNotifier>();
    private readonly IMLog<UiEngineChangesController> _logger = Substitute.For<IMLog<UiEngineChangesController>>();
    private readonly RuleOptions _ruleOptions = new();

    public UiEngineChangesControllerCoverageTests()
    {
        _ruleOptionsMonitor.CurrentValue.Returns(_ruleOptions);
        _dateTimeService.UtcNow().Returns(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        TenantContext.CurrentTenantId = null;
    }

    public void Dispose()
    {
        TenantContext.CurrentTenantId = null;
    }

    private UiEngineChangesController CreateController(
        IUiEngineSchemaNotifier? notifier = null,
        bool includeDefaultNotifier = true,
        ClaimsPrincipal? user = null)
    {
        var controller = new UiEngineChangesController(
            _catalogScanService,
            _changeStore,
            _proposalStore,
            _ruleOptionsMonitor,
            _authorizationService,
            _policyProvider,
            _dateTimeService,
            includeDefaultNotifier ? (notifier ?? _schemaNotifier) : null,
            _logger);

        var httpContext = new DefaultHttpContext();
        if (user != null)
        {
            httpContext.User = user;
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static ActivityListener StartUiEngineActivityListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Muonroi.UiEngine.Changes",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private void SetupPolicyResult(string policyName, bool succeeded)
    {
        var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        _policyProvider.GetPolicyAsync(policyName).Returns(policy);
        _authorizationService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), policyName)
            .Returns(succeeded ? AuthorizationResult.Success() : AuthorizationResult.Failed());
    }

    private void SetupCatalog(
        string route,
        IEnumerable<string> bindingRuleCodes,
        IEnumerable<MUiEngineCatalogRuleDescriptor> scannedRules)
    {
        var binding = new MUiEngineCatalogBinding { EndpointRoute = route };
        foreach (var code in bindingRuleCodes)
        {
            binding.Rules.Add(new MUiEngineCatalogRuleRef { Code = code });
        }

        _catalogScanService.BuildBindingsAsync(Arg.Any<CancellationToken>())
            .Returns(new List<MUiEngineCatalogBinding> { binding });
        _catalogScanService.ScanRulesAsync(Arg.Any<CancellationToken>())
            .Returns(scannedRules.ToList());
    }

    [Fact]
    public async Task Validate_ShouldReportAllValidationErrorsAndWarnings()
    {
        var controller = CreateController();

        // 1. Empty orderedRuleCodes + missing binding + whitespace route normalization
        _catalogScanService.BuildBindingsAsync(Arg.Any<CancellationToken>())
            .Returns(new List<MUiEngineCatalogBinding>());

        var emptyResult = await controller.Validate(new RuleOrderChangeRequest
        {
            EndpointRoute = "   ",
            OrderedRuleCodes = ["  "]
        }, CancellationToken.None);

        var emptyValidation = (RuleOrderChangeValidationResult)((OkObjectResult)emptyResult.Result!).Value!;
        emptyValidation.IsValid.Should().BeFalse();
        emptyValidation.Errors.Should().Contain("orderedRuleCodes is required.");
        emptyValidation.Errors.Should().Contain(e => e.Contains("No catalog binding found for endpoint route '/'"));

        // 2. Duplicates + unavailable rule + missing descriptor + missing dependency + wrong order + omitted warning
        SetupCatalog(
            "/api/orders",
            ["r1", "r2", "r3", "unscanned", "omitted"],
            [
                new MUiEngineCatalogRuleDescriptor { Code = "r1", DependsOn = ["r2"] },
                new MUiEngineCatalogRuleDescriptor { Code = "r2", DependsOn = ["missingDep"] },
                new MUiEngineCatalogRuleDescriptor { Code = "r3", DependsOn = [] }
            ]);

        var dupResult = await controller.Validate(new RuleOrderChangeRequest
        {
            EndpointRoute = "api///orders",
            TenantId = "t1",
            OrderedRuleCodes = ["r1", "r2", "unscanned", "unknown"]
        }, CancellationToken.None);

        var dupValidation = (RuleOrderChangeValidationResult)((OkObjectResult)dupResult.Result!).Value!;
        dupValidation.IsValid.Should().BeFalse();
        dupValidation.Errors.Should().Contain(e => e.Contains("not available"));
        dupValidation.Errors.Should().Contain(e => e.Contains("must be placed after dependency 'r2'"));
        dupValidation.Errors.Should().Contain(e => e.Contains("requires dependency 'missingDep'"));
        dupValidation.Warnings.Should().Contain(w => w.Contains("omitted"));

        // 3. Explicit duplicate codes (with missing binding so validation returns duplicates error without hitting ToDictionary)
        _catalogScanService.BuildBindingsAsync(Arg.Any<CancellationToken>())
            .Returns(new List<MUiEngineCatalogBinding>());

        var duplicateCodesResult = await controller.Validate(new RuleOrderChangeRequest
        {
            EndpointRoute = "/api/dups",
            OrderedRuleCodes = ["r1", "R1"]
        }, CancellationToken.None);
        var dupCodeVal = (RuleOrderChangeValidationResult)((OkObjectResult)duplicateCodesResult.Result!).Value!;
        dupCodeVal.IsValid.Should().BeFalse();
        dupCodeVal.Errors.Should().Contain("orderedRuleCodes has duplicates.");
    }

    [Fact]
    public async Task Validate_ShouldDetectCircularDependency_AndAllowValidDiamondDependencies()
    {
        var controller = CreateController();

        // Circular dependency: r1 -> r2 -> r1
        SetupCatalog(
            "/api/cycle",
            ["r1", "r2"],
            [
                new MUiEngineCatalogRuleDescriptor { Code = "r1", DependsOn = ["r2"] },
                new MUiEngineCatalogRuleDescriptor { Code = "r2", DependsOn = ["r1"] }
            ]);

        var cycleRes = await controller.Validate(new RuleOrderChangeRequest
        {
            EndpointRoute = "/api/cycle",
            OrderedRuleCodes = ["r1", "r2"]
        }, CancellationToken.None);
        var cycleVal = (RuleOrderChangeValidationResult)((OkObjectResult)cycleRes.Result!).Value!;
        cycleVal.IsValid.Should().BeFalse();
        cycleVal.Errors.Should().Contain("orderedRuleCodes introduces a circular dependency.");

        // Valid diamond dependency: r1 <- r2, r1 <- r3, r2 <- r3 (exercises visited.Contains == true)
        SetupCatalog(
            "/api/diamond",
            ["r1", "r2", "r3"],
            [
                new MUiEngineCatalogRuleDescriptor { Code = "r1", DependsOn = [] },
                new MUiEngineCatalogRuleDescriptor { Code = "r2", DependsOn = ["r1"] },
                new MUiEngineCatalogRuleDescriptor { Code = "r3", DependsOn = ["r1", "r2"] }
            ]);

        var diamondRes = await controller.Validate(new RuleOrderChangeRequest
        {
            EndpointRoute = "/api/diamond",
            OrderedRuleCodes = ["r1", "r2", "r3"]
        }, CancellationToken.None);
        var diamondVal = (RuleOrderChangeValidationResult)((OkObjectResult)diamondRes.Result!).Value!;
        diamondVal.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task AllGuardedEndpoints_ShouldReturnForbid_WhenPolicyDenied()
    {
        SetupPolicyResult(UiEnginePolicyNames.Apply, succeeded: false);
        SetupPolicyResult(UiEnginePolicyNames.Propose, succeeded: false);
        var controller = CreateController();

        (await controller.Apply(new RuleOrderChangeRequest(), CancellationToken.None))
            .Result.Should().BeOfType<ForbidResult>();
        (await controller.Propose(new ProposeRuleChangeRequest(), CancellationToken.None))
            .Result.Should().BeOfType<ForbidResult>();
        (await controller.ApproveProposal(Guid.NewGuid(), null, CancellationToken.None))
            .Result.Should().BeOfType<ForbidResult>();
        (await controller.RejectProposal(Guid.NewGuid(), null, CancellationToken.None))
            .Result.Should().BeOfType<ForbidResult>();
        (await controller.Rollback(new RuleOrderRollbackRequest(), CancellationToken.None))
            .Result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task Apply_ShouldCoverBadRequest_NullNotifier_ExistingTenantMap_ActivityTags_AndUserClaimResolution()
    {
        SetupPolicyResult(UiEnginePolicyNames.Apply, succeeded: true);
        using var listener = StartUiEngineActivityListener();

        // 1. Invalid request -> BadRequest
        _catalogScanService.BuildBindingsAsync(Arg.Any<CancellationToken>())
            .Returns(new List<MUiEngineCatalogBinding>());
        var controller = CreateController();
        var badRes = await controller.Apply(new RuleOrderChangeRequest
        {
            EndpointRoute = "/missing",
            OrderedRuleCodes = []
        }, CancellationToken.None);
        badRes.Result.Should().BeOfType<BadRequestObjectResult>();

        // 2. Valid request with null schemaNotifier, pre-existing tenant toggle map, TenantContext fallback, and claims
        TenantContext.CurrentTenantId = "ctx-tenant";
        _ruleOptions.TenantRuleToggles["ctx-tenant"] = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        SetupCatalog("/api/items", ["r1", "r2"], [new MUiEngineCatalogRuleDescriptor { Code = "r1" }]);
        _changeStore.ApplyAsync(Arg.Any<RuleOrderChangeRequest>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RuleChangeRecord { EndpointRoute = "/api/items", NewOrder = ["r1"] });

        var userWithUserIdentifier = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimConstants.UserIdentifier, "uid-1")], "test"));
        var controllerNoNotifier = CreateController(includeDefaultNotifier: false, user: userWithUserIdentifier);

        var okRes = await controllerNoNotifier.Apply(new RuleOrderChangeRequest
        {
            EndpointRoute = "api//items",
            TenantId = null,
            OrderedRuleCodes = ["r1"]
        }, CancellationToken.None);
        okRes.Result.Should().BeOfType<OkObjectResult>();
        _ruleOptions.TenantRuleToggles["ctx-tenant"]["r1"].Should().BeTrue();
        _ruleOptions.TenantRuleToggles["ctx-tenant"]["r2"].Should().BeFalse();
        await _changeStore.Received().ApplyAsync(Arg.Any<RuleOrderChangeRequest>(), "uid-1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Propose_ShouldCoverBadRequest_ActivityTags_AndNameIdentifierClaim()
    {
        SetupPolicyResult(UiEnginePolicyNames.Propose, succeeded: true);
        using var listener = StartUiEngineActivityListener();

        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "name-id-1")], "test"));
        var controller = CreateController(user: user);

        // Invalid -> BadRequest
        _catalogScanService.BuildBindingsAsync(Arg.Any<CancellationToken>())
            .Returns(new List<MUiEngineCatalogBinding>());
        var badRes = await controller.Propose(new ProposeRuleChangeRequest
        {
            EndpointRoute = "/missing",
            OrderedRuleCodes = []
        }, CancellationToken.None);
        badRes.Result.Should().BeOfType<BadRequestObjectResult>();

        // Valid -> Ok with Activity active
        SetupCatalog("/api/propose", ["r1"], [new MUiEngineCatalogRuleDescriptor { Code = "r1" }]);
        _proposalStore.ProposeAsync(Arg.Any<ProposeRuleChangeRequest>(), "name-id-1", Arg.Any<CancellationToken>())
            .Returns(new RuleChangeProposal { TenantId = "t1", EndpointRoute = "/api/propose", OrderedRuleCodes = ["r1"] });

        var okRes = await controller.Propose(new ProposeRuleChangeRequest
        {
            TenantId = "t1",
            EndpointRoute = "/api/propose",
            OrderedRuleCodes = ["r1"],
            Note = "n"
        }, CancellationToken.None);
        okRes.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task ApproveProposal_ShouldCoverNotFound_Conflict_BadRequest_NullApproveResult_AndActivityTags()
    {
        SetupPolicyResult(UiEnginePolicyNames.Apply, succeeded: true);
        using var listener = StartUiEngineActivityListener();

        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test"));
        var controller = CreateController(user: user);

        // 1. Not found on GetAsync
        var missingId = Guid.NewGuid();
        _proposalStore.GetAsync(missingId, Arg.Any<CancellationToken>()).Returns((RuleChangeProposal?)null);
        (await controller.ApproveProposal(missingId, null, CancellationToken.None))
            .Result.Should().BeOfType<NotFoundObjectResult>();

        // 2. Conflict (already approved)
        var approvedId = Guid.NewGuid();
        _proposalStore.GetAsync(approvedId, Arg.Any<CancellationToken>()).Returns(new RuleChangeProposal
        {
            ProposalId = approvedId,
            Status = ProposalStatus.Approved
        });
        (await controller.ApproveProposal(approvedId, null, CancellationToken.None))
            .Result.Should().BeOfType<ConflictObjectResult>();

        // 3. Invalid validation -> BadRequest
        var invalidId = Guid.NewGuid();
        _proposalStore.GetAsync(invalidId, Arg.Any<CancellationToken>()).Returns(new RuleChangeProposal
        {
            ProposalId = invalidId,
            Status = ProposalStatus.Pending,
            EndpointRoute = "/missing",
            OrderedRuleCodes = []
        });
        _catalogScanService.BuildBindingsAsync(Arg.Any<CancellationToken>())
            .Returns(new List<MUiEngineCatalogBinding>());
        (await controller.ApproveProposal(invalidId, null, CancellationToken.None))
            .Result.Should().BeOfType<BadRequestObjectResult>();

        // 4. ApproveAsync returns null -> NotFound
        var raceId = Guid.NewGuid();
        _proposalStore.GetAsync(raceId, Arg.Any<CancellationToken>()).Returns(new RuleChangeProposal
        {
            ProposalId = raceId,
            Status = ProposalStatus.Pending,
            TenantId = "t1",
            EndpointRoute = "/api/ok",
            OrderedRuleCodes = ["r1"]
        });
        SetupCatalog("/api/ok", ["r1"], [new MUiEngineCatalogRuleDescriptor { Code = "r1" }]);
        _proposalStore.ApproveAsync(raceId, "alice", null, Arg.Any<CancellationToken>())
            .Returns((RuleChangeProposal?)null);
        (await controller.ApproveProposal(raceId, null, CancellationToken.None))
            .Result.Should().BeOfType<NotFoundObjectResult>();

        // 5. Success with ActivityListener and null request
        var okId = Guid.NewGuid();
        var pendingProposal = new RuleChangeProposal
        {
            ProposalId = okId,
            Status = ProposalStatus.Pending,
            TenantId = "t1",
            EndpointRoute = "/api/ok",
            OrderedRuleCodes = ["r1"]
        };
        _proposalStore.GetAsync(okId, Arg.Any<CancellationToken>()).Returns(pendingProposal);
        _proposalStore.ApproveAsync(okId, "alice", null, Arg.Any<CancellationToken>()).Returns(pendingProposal);
        _changeStore.ApplyAsync(Arg.Any<RuleOrderChangeRequest>(), "alice", Arg.Any<CancellationToken>())
            .Returns(new RuleChangeRecord { EndpointRoute = "/api/ok", NewOrder = ["r1"] });

        var okRes = await controller.ApproveProposal(okId, null, CancellationToken.None);
        okRes.Result.Should().BeOfType<OkObjectResult>();
        var approvalResponse = (RuleChangeApprovalResponse)((OkObjectResult)okRes.Result!).Value!;
        approvalResponse.Proposal.ProposalId.Should().Be(okId);
        approvalResponse.ChangeRecord.NewOrder.Should().Equal("r1");
    }

    [Fact]
    public async Task RejectProposal_ShouldCoverNotFound_Conflict_NullRejectResult_AndActivityTags()
    {
        SetupPolicyResult(UiEnginePolicyNames.Apply, succeeded: true);
        using var listener = StartUiEngineActivityListener();
        var controller = CreateController();

        // 1. NotFound on GetAsync
        var missingId = Guid.NewGuid();
        _proposalStore.GetAsync(missingId, Arg.Any<CancellationToken>()).Returns((RuleChangeProposal?)null);
        (await controller.RejectProposal(missingId, null, CancellationToken.None))
            .Result.Should().BeOfType<NotFoundObjectResult>();

        // 2. Conflict (already rejected)
        var alreadyId = Guid.NewGuid();
        _proposalStore.GetAsync(alreadyId, Arg.Any<CancellationToken>()).Returns(new RuleChangeProposal
        {
            ProposalId = alreadyId,
            Status = ProposalStatus.Rejected
        });
        (await controller.RejectProposal(alreadyId, null, CancellationToken.None))
            .Result.Should().BeOfType<ConflictObjectResult>();

        // 3. RejectAsync returns null -> NotFound
        var raceId = Guid.NewGuid();
        _proposalStore.GetAsync(raceId, Arg.Any<CancellationToken>()).Returns(new RuleChangeProposal
        {
            ProposalId = raceId,
            Status = ProposalStatus.Pending
        });
        _proposalStore.RejectAsync(raceId, "system", null, Arg.Any<CancellationToken>())
            .Returns((RuleChangeProposal?)null);
        (await controller.RejectProposal(raceId, null, CancellationToken.None))
            .Result.Should().BeOfType<NotFoundObjectResult>();

        // 4. Success with ActivityListener and null request
        var okId = Guid.NewGuid();
        var pending = new RuleChangeProposal
        {
            ProposalId = okId,
            TenantId = "t1",
            EndpointRoute = "/api/rej",
            Status = ProposalStatus.Pending
        };
        _proposalStore.GetAsync(okId, Arg.Any<CancellationToken>()).Returns(pending);
        _proposalStore.RejectAsync(okId, "system", null, Arg.Any<CancellationToken>()).Returns(pending);
        (await controller.RejectProposal(okId, null, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Rollback_ShouldCoverNotFound_NonEmptyOrders_AndActivityTags()
    {
        SetupPolicyResult(UiEnginePolicyNames.Apply, succeeded: true);
        using var listener = StartUiEngineActivityListener();
        var controller = CreateController();

        // 1. No history -> NotFound
        _changeStore.RollbackAsync("t1", "/api/none", "system", Arg.Any<CancellationToken>())
            .Returns((RuleChangeRecord?)null);
        var notFound = await controller.Rollback(new RuleOrderRollbackRequest
        {
            TenantId = "t1",
            EndpointRoute = "/api/none"
        }, CancellationToken.None);
        notFound.Result.Should().BeOfType<NotFoundObjectResult>();

        // 2. Success with PreviousOrder, NewOrder, CurrentOrder populated + ActivityListener
        _changeStore.RollbackAsync("t1", "/api/rb", "system", Arg.Any<CancellationToken>())
            .Returns(new RuleChangeRecord
            {
                TenantId = "t1",
                EndpointRoute = "/api/rb",
                PreviousOrder = ["r1", "r2"],
                NewOrder = ["r1"]
            });
        _changeStore.GetCurrentAsync("t1", "/api/rb", Arg.Any<CancellationToken>())
            .Returns(new List<string> { "r1", "r3" });

        var ok = await controller.Rollback(new RuleOrderRollbackRequest
        {
            TenantId = "t1",
            EndpointRoute = "api//rb"
        }, CancellationToken.None);
        ok.Result.Should().BeOfType<OkObjectResult>();
        _ruleOptions.TenantRuleToggles["t1"]["r1"].Should().BeTrue();
        _ruleOptions.TenantRuleToggles["t1"]["r2"].Should().BeFalse();
        _ruleOptions.TenantRuleToggles["t1"]["r3"].Should().BeTrue();
    }
}
