using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Core.Abstractions.Models;
using Muonroi.RuleEngine.DecisionTable.Models;
using Muonroi.RuleEngine.DecisionTable.Stores;
using Muonroi.RuleEngine.DecisionTable.Validators;
using Muonroi.RuleEngine.DecisionTable.Web.Controllers;
using Muonroi.RuleEngine.DecisionTable.Web.ViewModels;
using NSubstitute;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Web.Tests;

public sealed class DecisionTableCompatControllerBaseTests
{
    private sealed class TestCompatController(IDecisionTableStore store, DecisionTableValidator validator)
        : DecisionTableCompatControllerBase(store, validator)
    {
        public string? CallResolveActor(string? actorFromRequest) => ResolveActor(actorFromRequest);
        public string CallResolveActorDefault() => ResolveActor();
        public MControllerExecutionContext? CallResolveExecutionContext() => ResolveExecutionContext();
        public string CallResolveCreateReason() => ResolveCreateReason();
        public string CallResolveUpdateReason() => ResolveUpdateReason();
        public string CallResolveReorderReason() => ResolveReorderReason();
    }

    private static TestCompatController CreateController(
        IDecisionTableStore store,
        HttpContext? httpContext = null)
    {
        TestCompatController controller = new(store, new DecisionTableValidator());
        if (httpContext is not null)
        {
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        }

        return controller;
    }

    [Fact]
    public async Task ListAndGet_ShouldReturnExpectedResults()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableModel table = DecisionTableTestFixtures.CreateValidTable("dt-1");
        DecisionTablePageResult pageResult = new() { Items = [table], Total = 1, Page = 2, PageSize = 10 };
        store.QueryAsync(Arg.Any<DecisionTableQuery>(), Arg.Any<CancellationToken>()).Returns(pageResult);
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(table);
        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);

        TestCompatController controller = CreateController(store, new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() });

        OkObjectResult listResult = (await controller.List(page: 2, pageSize: 10, search: "Price"))
            .Should().BeOfType<OkObjectResult>().Subject;
        listResult.Value.Should().BeSameAs(pageResult);

        OkObjectResult getOk = (await controller.Get("dt-1")).Should().BeOfType<OkObjectResult>().Subject;
        getOk.Value.Should().BeSameAs(table);

        (await controller.Get("missing")).Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Create_ShouldValidateAndPersistValidTable()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        TestCompatController controller = CreateController(store, new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() });

        (await controller.Create(DecisionTableTestFixtures.CreateInvalidTable()))
            .Should().BeOfType<BadRequestObjectResult>();

        DecisionTableModel valid = DecisionTableTestFixtures.CreateValidTable();
        valid.Version = 0;
        CreatedAtActionResult created = (await controller.Create(valid))
            .Should().BeOfType<CreatedAtActionResult>().Subject;
        created.ActionName.Should().Be(nameof(DecisionTableCompatControllerBase.Get));
        valid.Version.Should().Be(1);
        await store.Received(1).SaveAsync(valid, "anonymous", "create", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_ShouldHandleNotFoundInvalidAndSavedOrFallbackTable()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableModel existing = DecisionTableTestFixtures.CreateValidTable("dt-1");
        TestCompatController controller = CreateController(store, new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() });

        // Not found
        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);
        (await controller.Update("missing", existing)).Should().BeOfType<NotFoundResult>();

        // Invalid
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(existing);
        (await controller.Update("dt-1", DecisionTableTestFixtures.CreateInvalidTable()))
            .Should().BeOfType<BadRequestObjectResult>();

        // Valid when GetByIdAsync returns saved instance
        DecisionTableModel updated = DecisionTableTestFixtures.CreateValidTable("other-id");
        DecisionTableModel persisted = DecisionTableTestFixtures.CreateValidTable("dt-1", "Persisted");
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(existing, persisted);

        OkObjectResult okSaved = (await controller.Update("dt-1", updated)).Should().BeOfType<OkObjectResult>().Subject;
        okSaved.Value.Should().BeSameAs(persisted);
        updated.Id.Should().Be("dt-1");

        // Valid when second GetByIdAsync returns null -> fallback to input table
        DecisionTableModel updated2 = DecisionTableTestFixtures.CreateValidTable("other-2");
        store.GetByIdAsync("dt-2", Arg.Any<CancellationToken>()).Returns(existing, (DecisionTableModel?)null);

        OkObjectResult okFallback = (await controller.Update("dt-2", updated2)).Should().BeOfType<OkObjectResult>().Subject;
        okFallback.Value.Should().BeSameAs(updated2);
    }

    [Fact]
    public async Task ReorderRows_ShouldHandleEmptyNotFoundAndSuccessBranches()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableModel table = DecisionTableTestFixtures.CreateValidTable("dt-1");
        TestCompatController controller = CreateController(store, new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() });

        // Empty RowIds
        (await controller.ReorderRows("dt-1", new DecisionTableRowReorderRequest { RowIds = [] }))
            .Should().BeOfType<BadRequestObjectResult>();

        // Store returns false -> NotFound (with explicit Actor and Reason)
        store.ReorderRowsAsync("dt-1", Arg.Any<IReadOnlyList<string>>(), "req-actor", "custom-reason", Arg.Any<CancellationToken>())
            .Returns(false);
        (await controller.ReorderRows("dt-1", new DecisionTableRowReorderRequest
        {
            RowIds = ["row-1"],
            Actor = "req-actor",
            Reason = "custom-reason"
        })).Should().BeOfType<NotFoundObjectResult>();

        // Store returns true -> Ok (with null Actor and null Reason to exercise fallbacks)
        store.ReorderRowsAsync("dt-1", Arg.Any<IReadOnlyList<string>>(), "anonymous", "reorder", Arg.Any<CancellationToken>())
            .Returns(true);
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(table);
        OkObjectResult ok = (await controller.ReorderRows("dt-1", new DecisionTableRowReorderRequest
        {
            RowIds = ["row-2", "row-1"],
            Actor = null,
            Reason = null
        })).Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(table);
    }

    [Fact]
    public async Task VersionsAndValidate_ShouldReturnExpectedResults()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        IReadOnlyList<DecisionTableVersionSnapshot> snapshots =
        [
            new DecisionTableVersionSnapshot { TableId = "dt-1", Version = 1, Table = DecisionTableTestFixtures.CreateValidTable("dt-1") }
        ];
        store.GetVersionHistoryAsync("dt-1", 1, 20, Arg.Any<CancellationToken>()).Returns(snapshots);
        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(DecisionTableTestFixtures.CreateValidTable("dt-1"));

        TestCompatController controller = CreateController(store);

        OkObjectResult versions = (await controller.Versions("dt-1")).Should().BeOfType<OkObjectResult>().Subject;
        versions.Value.Should().BeSameAs(snapshots);

        (await controller.Validate("missing")).Should().BeOfType<NotFoundObjectResult>();

        OkObjectResult validated = (await controller.Validate("dt-1")).Should().BeOfType<OkObjectResult>().Subject;
        validated.Value.Should().BeOfType<ValidationResult>().Which.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Export_ShouldCoverAllFormatsCsvEscapingAndErrors()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableModel table = DecisionTableTestFixtures.CreateCsvEscapingTable(includeNullCell: true);
        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);
        store.GetByIdAsync(table.Id, Arg.Any<CancellationToken>()).Returns(table);

        TestCompatController controller = CreateController(store);

        (await controller.Export("missing", "json")).Should().BeOfType<NotFoundObjectResult>();

        FileContentResult json = (await controller.Export(table.Id, "json")).Should().BeOfType<FileContentResult>().Subject;
        json.ContentType.Should().Be("application/json");
        json.FileDownloadName.Should().Be("CsvEscape.json");

        FileContentResult dmn = (await controller.Export(table.Id, "dmn")).Should().BeOfType<FileContentResult>().Subject;
        dmn.ContentType.Should().Be("application/xml");
        dmn.FileDownloadName.Should().Be("CsvEscape.dmn.xml");

        FileContentResult xml = (await controller.Export(table.Id, "xml")).Should().BeOfType<FileContentResult>().Subject;
        xml.ContentType.Should().Be("application/xml");
        xml.FileDownloadName.Should().Be("CsvEscape.dmn.xml");

        FileContentResult excel = (await controller.Export(table.Id, "excel")).Should().BeOfType<FileContentResult>().Subject;
        excel.ContentType.Should().Be("text/csv");
        excel.FileDownloadName.Should().Be("CsvEscape.csv");
        string csv = Encoding.UTF8.GetString(excel.FileContents);
        csv.Should().Contain("\"IN:Comma,Header\"");
        csv.Should().Contain("\"IN:Quote\"\"Header\"");
        csv.Should().Contain("\"OUT:Newline\nHeader\"");
        csv.Should().Contain("\"OUT:Cr\rHeader\"");
        csv.Should().Contain("plain,,ok,done");

        FileContentResult xlsx = (await controller.Export(table.Id, "xlsx")).Should().BeOfType<FileContentResult>().Subject;
        xlsx.ContentType.Should().Be("text/csv");

        (await controller.Export(table.Id, "yaml")).Should().BeOfType<BadRequestObjectResult>();
        (await controller.Export(table.Id, null!)).Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public void ExecutionContextAndActorResolution_ShouldCoverResolverAuthContextClaimsAndHeaders()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();

        // 1. Null HttpContext
        TestCompatController noHttpController = CreateController(store, httpContext: null);
        noHttpController.CallResolveExecutionContext().Should().BeNull();
        noHttpController.CallResolveActorDefault().Should().Be("anonymous");
        noHttpController.CallResolveActor("explicit-actor").Should().Be("explicit-actor");
        noHttpController.CallResolveCreateReason().Should().Be("create");
        noHttpController.CallResolveUpdateReason().Should().Be("update");
        noHttpController.CallResolveReorderReason().Should().Be("reorder");

        // 2. Registered IMControllerExecutionContextResolver returning Actor, then Username, then empty, then null
        IMControllerExecutionContextResolver resolver = Substitute.For<IMControllerExecutionContextResolver>();
        ServiceCollection resolverServices = new();
        resolverServices.AddSingleton(resolver);
        DefaultHttpContext resolverHttp = new() { RequestServices = resolverServices.BuildServiceProvider() };
        TestCompatController resolverController = CreateController(store, resolverHttp);

        resolver.Resolve(resolverHttp).Returns(new MControllerExecutionContext { Actor = "ctx-actor", Username = "ctx-user" });
        resolverController.CallResolveActorDefault().Should().Be("ctx-actor");

        resolver.Resolve(resolverHttp).Returns(new MControllerExecutionContext { Actor = "  ", Username = "ctx-user" });
        resolverController.CallResolveActorDefault().Should().Be("ctx-user");

        resolver.Resolve(resolverHttp).Returns(new MControllerExecutionContext { Actor = null, Username = null });
        resolverController.CallResolveActorDefault().Should().Be("anonymous");

        // Resolver returns null -> falls back to BuildFallbackExecutionContext
        resolver.Resolve(resolverHttp).Returns((MControllerExecutionContext?)null);
        resolverController.CallResolveExecutionContext().Should().NotBeNull();

        // 3. Fallback with IAuthenticateInfoContext populated (IsAuthenticated = true)
        Guid authGuid = Guid.NewGuid();
        IAuthenticateInfoContext authInfo = Substitute.For<IAuthenticateInfoContext>();
        authInfo.CurrentUsername.Returns("auth-user");
        authInfo.TenantId.Returns("auth-tenant");
        authInfo.CurrentUserGuid.Returns(authGuid.ToString());
        authInfo.Permission.Returns("Perm.A, Perm.B; perm.a | Perm.C");
        authInfo.IsAuthenticated.Returns(true);

        ServiceCollection authServices = new();
        authServices.AddSingleton(authInfo);
        DefaultHttpContext authHttp = new() { RequestServices = authServices.BuildServiceProvider() };
        authHttp.Request.Headers["X-Actor"] = "header-actor";
        TestCompatController authController = CreateController(store, authHttp);

        MControllerExecutionContext? authExecCtx = authController.CallResolveExecutionContext();
        authExecCtx.Should().NotBeNull();
        authExecCtx!.Username.Should().Be("auth-user");
        authExecCtx.Actor.Should().Be("header-actor");
        authExecCtx.TenantId.Should().Be("auth-tenant");
        authExecCtx.UserId.Should().Be(authGuid);
        authExecCtx.IsAuthenticated.Should().BeTrue();
        authExecCtx.Permissions.Should().Equal("Perm.A", "Perm.B", "Perm.C");

        // 4. Fallback with IAuthenticateInfoContext where IsAuthenticated = false and nullable props null -> falls through to ClaimsPrincipal (ClaimConstants)
        Guid claimGuid = Guid.NewGuid();
        IAuthenticateInfoContext emptyAuth = Substitute.For<IAuthenticateInfoContext>();
        emptyAuth.CurrentUsername.Returns((string)null!);
        emptyAuth.TenantId.Returns((string?)null);
        emptyAuth.CurrentUserGuid.Returns((string)null!);
        emptyAuth.Permission.Returns((string?)null);
        emptyAuth.IsAuthenticated.Returns(false);

        ServiceCollection emptyAuthServices = new();
        emptyAuthServices.AddSingleton(emptyAuth);
        DefaultHttpContext claimsHttp = new()
        {
            RequestServices = emptyAuthServices.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimConstants.Username, "claim-user"),
                    new Claim(ClaimConstants.TenantId, "claim-tenant"),
                    new Claim(ClaimConstants.UserIdentifier, claimGuid.ToString()),
                    new Claim(ClaimConstants.Permission, "Read,Write")
                ],
                authenticationType: "TestAuth"))
        };
        TestCompatController claimsController = CreateController(store, claimsHttp);

        MControllerExecutionContext? claimsCtx = claimsController.CallResolveExecutionContext();
        claimsCtx.Should().NotBeNull();
        claimsCtx!.Username.Should().Be("claim-user");
        claimsCtx.Actor.Should().Be("claim-user");
        claimsCtx.TenantId.Should().Be("claim-tenant");
        claimsCtx.UserId.Should().Be(claimGuid);
        claimsCtx.IsAuthenticated.Should().BeTrue();
        claimsCtx.Permissions.Should().Equal("Read", "Write");

        // 5. Fallback with Identity.Name + ClaimTypes.NameIdentifier + X-Tenant-Id + X-Permissions
        Guid nameIdGuid = Guid.NewGuid();
        DefaultHttpContext identityHttp = new()
        {
            RequestServices = new ServiceCollection().BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "identity-user"),
                    new Claim(ClaimTypes.NameIdentifier, nameIdGuid.ToString())
                ],
                authenticationType: "Bearer"))
        };
        identityHttp.Request.Headers["X-Tenant-Id"] = "  hdr-tenant  ";
        identityHttp.Request.Headers["X-Permissions"] = "Admin";
        TestCompatController identityController = CreateController(store, identityHttp);

        MControllerExecutionContext? identityCtx = identityController.CallResolveExecutionContext();
        identityCtx.Should().NotBeNull();
        identityCtx!.Username.Should().Be("identity-user");
        identityCtx.TenantId.Should().Be("hdr-tenant");
        identityCtx.UserId.Should().Be(nameIdGuid);
        identityCtx.Permissions.Should().Equal("Admin");

        // 6. Fallback with headers: X-Username, TenantId, X-User-Id (invalid GUID), whitespace X-Actor, empty X-Permissions, User without Identity
        DefaultHttpContext headerOnlyHttp = new()
        {
            RequestServices = new ServiceCollection().BuildServiceProvider(),
            User = new ClaimsPrincipal()
        };
        headerOnlyHttp.Request.Headers["X-Username"] = "hdr-user";
        headerOnlyHttp.Request.Headers["X-Actor"] = "   ";
        headerOnlyHttp.Request.Headers["TenantId"] = "legacy-tenant";
        headerOnlyHttp.Request.Headers["X-User-Id"] = "not-a-guid";
        headerOnlyHttp.Request.Headers["X-Permissions"] = "   ";
        TestCompatController headerOnlyController = CreateController(store, headerOnlyHttp);

        MControllerExecutionContext? headerCtx = headerOnlyController.CallResolveExecutionContext();
        headerCtx.Should().NotBeNull();
        headerCtx!.Username.Should().Be("hdr-user");
        headerCtx.Actor.Should().Be("hdr-user");
        headerCtx.TenantId.Should().Be("legacy-tenant");
        headerCtx.UserId.Should().BeNull();
        headerCtx.IsAuthenticated.Should().BeFalse();
        headerCtx.Permissions.Should().BeEmpty();
    }
}
