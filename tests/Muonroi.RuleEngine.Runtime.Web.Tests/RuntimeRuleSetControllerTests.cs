using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.RuleEngine.Runtime.Web.Controllers;
using Muonroi.RuleEngine.Runtime.Web.ViewModels;

namespace Muonroi.RuleEngine.Runtime.Web.Tests;

public sealed class RuntimeRuleSetControllerTests
{
    private const string ValidLegacyRuleSetJson =
        """{"WorkflowName":"OrderFlow","Rules":[{"RuleName":"CheckTotal","Expression":"true"}]}""";

    private static (RuntimeRuleSetController Controller, Mock<IRuleSetStore> Store, Mock<IRuleSetAuditStore> Audit, Mock<IRuleSetDefinitionValidator> Validator, SystemExecutionContextAccessor ContextAccessor)
        CreateController(
            ClaimsPrincipal? user = null,
            string? actorHeader = null,
            string? tenantId = "tenant-a",
            bool useCustomValidator = true)
    {
        Mock<IRuleSetStore> store = new();
        Mock<IRuleSetAuditStore> audit = new();
        Mock<IRuleSetDefinitionValidator> validator = new();
        validator.Setup(v => v.Validate(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string wf, string _) => new RuleSetValidationResult
            {
                WorkflowName = wf,
                Shape = "LegacyWorkflow"
            });

        SystemExecutionContextAccessor contextAccessor = new();
        if (tenantId is not null)
        {
            contextAccessor.Set(SystemExecutionContext.Empty.With(tenantId: tenantId));
        }

        RulesEngineService service = new(
            store.Object,
            settings: null,
            licenseGuard: null,
            runtimeCache: null,
            notifier: null,
            serviceProvider: null,
            validator: useCustomValidator ? validator.Object : null,
            canaryRolloutService: null,
            executionContextAccessor: contextAccessor);

        RuntimeRuleSetController controller = new(service, audit.Object, contextAccessor);
        DefaultHttpContext httpContext = new();
        if (user is not null)
        {
            httpContext.User = user;
        }

        if (actorHeader is not null)
        {
            httpContext.Request.Headers["X-Actor"] = actorHeader;
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };

        return (controller, store, audit, validator, contextAccessor);
    }

    [Fact]
    public async Task ListWorkflows_ShouldReturnSummariesForAllWorkflows()
    {
        (RuntimeRuleSetController controller, Mock<IRuleSetStore> store, _, _, _) = CreateController();
        store.Setup(s => s.GetWorkflowsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(["FlowA", "FlowB"]);
        store.Setup(s => s.GetVersionsAsync("FlowA", It.IsAny<CancellationToken>()))
            .ReturnsAsync([1, 2]);
        store.Setup(s => s.GetActiveVersionAsync("FlowA", It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);
        store.Setup(s => s.GetVersionsAsync("FlowB", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        store.Setup(s => s.GetActiveVersionAsync("FlowB", It.IsAny<CancellationToken>()))
            .ReturnsAsync((int?)null);

        IActionResult result = await controller.ListWorkflows();

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        List<RuleSetWorkflowSummary> items = ok.Value.Should().BeAssignableTo<List<RuleSetWorkflowSummary>>().Subject;
        items.Should().HaveCount(2);
        items[0].WorkflowName.Should().Be("FlowA");
        items[0].ActiveVersion.Should().Be(2);
        items[0].Versions.Should().Equal(1, 2);
        items[1].WorkflowName.Should().Be("FlowB");
        items[1].ActiveVersion.Should().BeNull();
        items[1].Versions.Should().BeEmpty();
    }

    [Fact]
    public async Task GetVersions_ShouldMapVersionDetails()
    {
        (RuntimeRuleSetController controller, Mock<IRuleSetStore> store, _, _, _) = CreateController();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        store.Setup(s => s.GetVersionDetailsAsync("OrderFlow", 5, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([(2, "Active", true, now), (1, "Superseded", false, now.AddHours(-1))]);

        IActionResult result = await controller.GetVersions("OrderFlow", limit: 5, offset: 1);

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        RuleSetVersionItem[] items = ok.Value.Should().BeOfType<RuleSetVersionItem[]>().Subject;
        items.Should().HaveCount(2);
        items[0].Version.Should().Be(2);
        items[0].Status.Should().Be("Active");
        items[0].IsActive.Should().BeTrue();
        items[0].CreatedAt.Should().Be(now);
        items[1].Version.Should().Be(1);
        items[1].IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Export_WhenNotFound_ShouldReturn404()
    {
        (RuntimeRuleSetController controller, Mock<IRuleSetStore> store, _, _, _) = CreateController();
        store.Setup(s => s.GetAsync("Missing", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        IActionResult result = await controller.Export("Missing");

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Export_WithExplicitAndNullVersion_ShouldReturnExportResponse()
    {
        (RuntimeRuleSetController controller, Mock<IRuleSetStore> store, _, _, _) = CreateController();
        store.Setup(s => s.GetAsync("OrderFlow", 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ValidLegacyRuleSetJson);
        store.Setup(s => s.GetAsync("OrderFlow", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ValidLegacyRuleSetJson);
        store.Setup(s => s.GetActiveVersionAsync("OrderFlow", It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);

        OkObjectResult explicitRes = (await controller.Export("OrderFlow", version: 3))
            .Should().BeOfType<OkObjectResult>().Subject;
        RuleSetExportResponse explicitPayload = explicitRes.Value.Should().BeOfType<RuleSetExportResponse>().Subject;
        explicitPayload.WorkflowName.Should().Be("OrderFlow");
        explicitPayload.Version.Should().Be(3);
        explicitPayload.RuleSetJson.Should().Be(ValidLegacyRuleSetJson);
        explicitPayload.ValidationShape.Should().Be("LegacyWorkflow");

        OkObjectResult activeRes = (await controller.Export("OrderFlow", version: null))
            .Should().BeOfType<OkObjectResult>().Subject;
        RuleSetExportResponse activePayload = activeRes.Value.Should().BeOfType<RuleSetExportResponse>().Subject;
        activePayload.Version.Should().Be(4);
    }

    [Fact]
    public async Task Save_WhenRuleSetMissing_ShouldThrowGuardException()
    {
        (RuntimeRuleSetController controller, _, _, _, _) = CreateController();

        Func<Task> act = () => controller.Save("OrderFlow", new SaveRuleSetRequest());

        await act.Should().ThrowAsync<MException>();
    }

    [Fact]
    public async Task Save_WhenRuleSetNullJson_ShouldThrowGuardException()
    {
        (RuntimeRuleSetController controller, _, _, _, _) = CreateController();
        using JsonDocument nullDoc = JsonDocument.Parse("null");

        Func<Task> act = () => controller.Save("OrderFlow", new SaveRuleSetRequest
        {
            RuleSet = nullDoc.RootElement.Clone()
        });

        await act.Should().ThrowAsync<MException>();
    }

    [Fact]
    public async Task Save_WhenValidationFails_ShouldReturnBadRequest()
    {
        (RuntimeRuleSetController controller, _, _, Mock<IRuleSetDefinitionValidator> validator, _) = CreateController();
        RuleSetValidationResult invalid = new() { WorkflowName = "OrderFlow" };
        invalid.Errors.Add(new RuleSetValidationIssue("E01", "Invalid rule"));
        validator.Setup(v => v.Validate("OrderFlow", It.IsAny<string>())).Returns(invalid);

        using JsonDocument doc = JsonDocument.Parse(ValidLegacyRuleSetJson);
        IActionResult result = await controller.Save("OrderFlow", new SaveRuleSetRequest
        {
            RuleSet = doc.RootElement.Clone()
        });

        BadRequestObjectResult bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.Value.Should().BeSameAs(invalid);
    }

    [Fact]
    public async Task Save_ActivateAfterSaveTrue_WithEmptyVersions_ShouldDefaultSavedVersionToOneAndAudit()
    {
        (RuntimeRuleSetController controller, Mock<IRuleSetStore> store, Mock<IRuleSetAuditStore> audit, _, _) =
            CreateController(tenantId: "tenant-1");
        store.Setup(s => s.GetActiveVersionAsync("OrderFlow", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        store.Setup(s => s.GetVersionsAsync("OrderFlow", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        RuleSetAuditEntry? capturedAudit = null;
        audit.Setup(a => a.AppendAsync(It.IsAny<RuleSetAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetAuditEntry, CancellationToken>((entry, _) => capturedAudit = entry)
            .Returns(Task.CompletedTask);

        using JsonDocument doc = JsonDocument.Parse(ValidLegacyRuleSetJson);
        IActionResult result = await controller.Save("OrderFlow", new SaveRuleSetRequest
        {
            RuleSet = doc.RootElement.Clone(),
            ActivateAfterSave = true,
            Actor = "alice",
            Detail = "initial save"
        });

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        RuleSetSaveResponse payload = ok.Value.Should().BeOfType<RuleSetSaveResponse>().Subject;
        payload.WorkflowName.Should().Be("OrderFlow");
        payload.SavedVersion.Should().Be(1);
        payload.ActiveVersion.Should().Be(1);
        payload.Activated.Should().BeTrue();

        capturedAudit.Should().NotBeNull();
        capturedAudit!.Action.Should().Be("Save");
        capturedAudit.Actor.Should().Be("alice");
        capturedAudit.Detail.Should().Be("initial save");
        capturedAudit.TenantId.Should().Be("tenant-1");
        capturedAudit.Version.Should().Be(1);
    }

    [Fact]
    public async Task Save_ActivateAfterSaveFalse_WithPreviousActiveVersion_ShouldRestorePreviousActive()
    {
        (RuntimeRuleSetController controller, Mock<IRuleSetStore> store, Mock<IRuleSetAuditStore> audit, _, _) =
            CreateController(tenantId: "");
        store.SetupSequence(s => s.GetActiveVersionAsync("OrderFlow", It.IsAny<CancellationToken>()))
            .ReturnsAsync(2)
            .ReturnsAsync(2);
        store.Setup(s => s.GetVersionsAsync("OrderFlow", It.IsAny<CancellationToken>()))
            .ReturnsAsync([1, 2, 3]);

        RuleSetAuditEntry? capturedAudit = null;
        audit.Setup(a => a.AppendAsync(It.IsAny<RuleSetAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetAuditEntry, CancellationToken>((entry, _) => capturedAudit = entry)
            .Returns(Task.CompletedTask);

        using JsonDocument doc = JsonDocument.Parse(ValidLegacyRuleSetJson);
        IActionResult result = await controller.Save("OrderFlow", new SaveRuleSetRequest
        {
            RuleSet = doc.RootElement.Clone(),
            ActivateAfterSave = false
        });

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        RuleSetSaveResponse payload = ok.Value.Should().BeOfType<RuleSetSaveResponse>().Subject;
        payload.SavedVersion.Should().Be(3);
        payload.ActiveVersion.Should().Be(2);
        payload.Activated.Should().BeFalse();

        store.Verify(s => s.SetActiveVersionAsync("OrderFlow", 2, It.IsAny<CancellationToken>()), Times.Once);
        capturedAudit!.TenantId.Should().Be("default");
        capturedAudit.Actor.Should().BeNull();
    }

    [Fact]
    public async Task Save_ActivateAfterSaveFalse_WithoutPreviousActiveVersion_ShouldStayActivated()
    {
        (RuntimeRuleSetController controller, Mock<IRuleSetStore> store, _, _, _) = CreateController();
        store.Setup(s => s.GetActiveVersionAsync("OrderFlow", It.IsAny<CancellationToken>()))
            .ReturnsAsync((int?)null);
        store.Setup(s => s.GetVersionsAsync("OrderFlow", It.IsAny<CancellationToken>()))
            .ReturnsAsync([1]);

        using JsonDocument doc = JsonDocument.Parse(ValidLegacyRuleSetJson);
        OkObjectResult ok = (await controller.Save("OrderFlow", new SaveRuleSetRequest
        {
            RuleSet = doc.RootElement.Clone(),
            ActivateAfterSave = false
        })).Should().BeOfType<OkObjectResult>().Subject;

        RuleSetSaveResponse payload = ok.Value.Should().BeOfType<RuleSetSaveResponse>().Subject;
        payload.Activated.Should().BeTrue();
        store.Verify(s => s.SetActiveVersionAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Activate_ShouldResolveActorFromClaimIdentityHeaderOrNull()
    {
        // 1. Explicit actor in request
        (RuntimeRuleSetController c1, Mock<IRuleSetStore> s1, Mock<IRuleSetAuditStore> a1, _, _) = CreateController();
        s1.Setup(s => s.GetVersionsAsync("W1", It.IsAny<CancellationToken>())).ReturnsAsync([1, 2]);
        s1.Setup(s => s.GetActiveVersionAsync("W1", It.IsAny<CancellationToken>())).ReturnsAsync(2);
        RuleSetAuditEntry? e1 = null;
        a1.Setup(a => a.AppendAsync(It.IsAny<RuleSetAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetAuditEntry, CancellationToken>((e, _) => e1 = e)
            .Returns(Task.CompletedTask);

        OkObjectResult r1 = (await c1.Activate("W1", 2, new ActivateRuleSetRequest { Actor = "explicit", Detail = "promote" }))
            .Should().BeOfType<OkObjectResult>().Subject;
        RuleSetWorkflowSummary summary1 = r1.Value.Should().BeOfType<RuleSetWorkflowSummary>().Subject;
        summary1.ActiveVersion.Should().Be(2);
        e1!.Actor.Should().Be("explicit");
        e1.Detail.Should().Be("promote");

        // 2. ClaimTypes.Name
        ClaimsPrincipal claimUser = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "claim-user")], "Test"));
        (RuntimeRuleSetController c2, Mock<IRuleSetStore> s2, Mock<IRuleSetAuditStore> a2, _, _) = CreateController(user: claimUser);
        s2.Setup(s => s.GetVersionsAsync("W1", It.IsAny<CancellationToken>())).ReturnsAsync([1]);
        RuleSetAuditEntry? e2 = null;
        a2.Setup(a => a.AppendAsync(It.IsAny<RuleSetAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetAuditEntry, CancellationToken>((e, _) => e2 = e)
            .Returns(Task.CompletedTask);
        await c2.Activate("W1", 1, request: null);
        e2!.Actor.Should().Be("claim-user");

        // 3. Identity.Name fallback (no ClaimTypes.Name claim)
        ClaimsPrincipal identityUser = new(new GenericIdentity("identity-user"));
        (RuntimeRuleSetController c3, Mock<IRuleSetStore> s3, Mock<IRuleSetAuditStore> a3, _, _) = CreateController(user: identityUser);
        s3.Setup(s => s.GetVersionsAsync("W1", It.IsAny<CancellationToken>())).ReturnsAsync([1]);
        RuleSetAuditEntry? e3 = null;
        a3.Setup(a => a.AppendAsync(It.IsAny<RuleSetAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetAuditEntry, CancellationToken>((e, _) => e3 = e)
            .Returns(Task.CompletedTask);
        await c3.Activate("W1", 1);
        e3!.Actor.Should().Be("identity-user");

        // 4. X-Actor header non-empty
        (RuntimeRuleSetController c4, Mock<IRuleSetStore> s4, Mock<IRuleSetAuditStore> a4, _, _) = CreateController(actorHeader: "header-actor");
        s4.Setup(s => s.GetVersionsAsync("W1", It.IsAny<CancellationToken>())).ReturnsAsync([1]);
        RuleSetAuditEntry? e4 = null;
        a4.Setup(a => a.AppendAsync(It.IsAny<RuleSetAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetAuditEntry, CancellationToken>((e, _) => e4 = e)
            .Returns(Task.CompletedTask);
        await c4.Activate("W1", 1);
        e4!.Actor.Should().Be("header-actor");

        // 5. X-Actor header whitespace -> null
        (RuntimeRuleSetController c5, Mock<IRuleSetStore> s5, Mock<IRuleSetAuditStore> a5, _, _) = CreateController(actorHeader: "   ");
        s5.Setup(s => s.GetVersionsAsync("W1", It.IsAny<CancellationToken>())).ReturnsAsync([1]);
        RuleSetAuditEntry? e5 = null;
        a5.Setup(a => a.AppendAsync(It.IsAny<RuleSetAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<RuleSetAuditEntry, CancellationToken>((e, _) => e5 = e)
            .Returns(Task.CompletedTask);
        await c5.Activate("W1", 1);
        e5!.Actor.Should().BeNull();
    }

    [Fact]
    public async Task Validate_ShouldReturnValidationResult()
    {
        (RuntimeRuleSetController controller, _, _, _, _) = CreateController();
        using JsonDocument doc = JsonDocument.Parse(ValidLegacyRuleSetJson);

        OkObjectResult ok = (await controller.Validate("OrderFlow", new ValidateRuleSetRequest
        {
            RuleSet = doc.RootElement.Clone()
        })).Should().BeOfType<OkObjectResult>().Subject;

        RuleSetValidationResult res = ok.Value.Should().BeOfType<RuleSetValidationResult>().Subject;
        res.IsValid.Should().BeTrue();
        res.WorkflowName.Should().Be("OrderFlow");
    }

    [Fact]
    public async Task DryRun_WhenInvalid_ShouldReturnBadRequest()
    {
        (RuntimeRuleSetController controller, _, _, Mock<IRuleSetDefinitionValidator> validator, _) = CreateController();
        RuleSetValidationResult invalid = new() { WorkflowName = "OrderFlow" };
        invalid.Errors.Add(new RuleSetValidationIssue("E02", "Bad syntax"));
        validator.Setup(v => v.Validate("OrderFlow", It.IsAny<string>())).Returns(invalid);

        using JsonDocument ruleDoc = JsonDocument.Parse(ValidLegacyRuleSetJson);
        using JsonDocument ctxDoc = JsonDocument.Parse("""{"total":50}""");

        BadRequestObjectResult bad = (await controller.DryRun("OrderFlow", new DryRunRuleSetRequest
        {
            RuleSet = ruleDoc.RootElement.Clone(),
            Context = ctxDoc.RootElement.Clone()
        })).Should().BeOfType<BadRequestObjectResult>().Subject;

        bad.Value.Should().BeSameAs(invalid);
    }

    [Fact]
    public async Task DryRun_WhenValidLegacyRuleSet_ShouldReturnSuccessAndWriteAudit()
    {
        (RuntimeRuleSetController controller, _, Mock<IRuleSetAuditStore> audit, _, _) = CreateController();
        using JsonDocument ruleDoc = JsonDocument.Parse(ValidLegacyRuleSetJson);
        using JsonDocument ctxDoc = JsonDocument.Parse("""{"total":50}""");

        IActionResult result = await controller.DryRun("OrderFlow", new DryRunRuleSetRequest
        {
            RuleSet = ruleDoc.RootElement.Clone(),
            Context = ctxDoc.RootElement.Clone()
        });

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        RuleSetDryRunResponse response = ok.Value.Should().BeOfType<RuleSetDryRunResponse>().Subject;
        response.IsSuccess.Should().BeTrue();
        response.Errors.Should().BeEmpty();
        response.Facts.Should().NotBeNull();
        audit.Verify(a => a.AppendAsync(
            It.Is<RuleSetAuditEntry>(e => e.Action == "DryRun" && e.WorkflowName == "OrderFlow"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DryRun_WhenExecutionThrows_ShouldReturnBadRequestWithErrorMessage()
    {
        (RuntimeRuleSetController controller, _, _, _, _) = CreateController();
        // Code-based ruleset without contextType causes RulesEngineService.DryRunAsync to throw
        using JsonDocument ruleDoc = JsonDocument.Parse("""{"WorkflowName":"CodeFlow","Rules":["RULE_A"]}""");
        using JsonDocument ctxDoc = JsonDocument.Parse("""{"a":1}""");

        IActionResult result = await controller.DryRun("CodeFlow", new DryRunRuleSetRequest
        {
            RuleSet = ruleDoc.RootElement.Clone(),
            Context = ctxDoc.RootElement.Clone(),
            ContextType = null
        });

        BadRequestObjectResult bad = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        RuleSetDryRunResponse response = bad.Value.Should().BeOfType<RuleSetDryRunResponse>().Subject;
        response.IsSuccess.Should().BeFalse();
        response.Facts.Should().BeEmpty();
        response.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Audit_ShouldQueryAuditStoreAndReturnOk()
    {
        (RuntimeRuleSetController controller, _, Mock<IRuleSetAuditStore> audit, _, _) = CreateController();
        RuleSetAuditPage page = new()
        {
            Page = 2,
            PageSize = 25,
            TotalCount = 1,
            Items = [new RuleSetAuditEntry { WorkflowName = "OrderFlow", Action = "Save" }]
        };
        audit.Setup(a => a.QueryAsync("OrderFlow", 2, 25, It.IsAny<CancellationToken>()))
            .ReturnsAsync(page);

        OkObjectResult ok = (await controller.Audit("OrderFlow", page: 2, pageSize: 25))
            .Should().BeOfType<OkObjectResult>().Subject;

        ok.Value.Should().BeSameAs(page);
    }
}
