using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Muonroi.RuleEngine.DecisionTable.Models;
using Muonroi.RuleEngine.DecisionTable.Stores;
using Muonroi.RuleEngine.DecisionTable.Validators;
using Muonroi.RuleEngine.DecisionTable.Web.Controllers;
using Muonroi.RuleEngine.DecisionTable.Web.ViewModels;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Web.Tests;

public sealed class DecisionTableControllerTests
{
    private static DecisionTableController CreateController(
        IDecisionTableStore? store = null,
        IDecisionTableExecutor? executor = null,
        HttpContext? httpContext = null)
    {
        DecisionTableController controller = new(
            store ?? Substitute.For<IDecisionTableStore>(),
            new DecisionTableValidator(),
            executor ?? Substitute.For<IDecisionTableExecutor>());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext ?? new DefaultHttpContext()
        };
        return controller;
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("First", HitPolicy.First)]
    [InlineData("collect_sum", HitPolicy.CollectSum)]
    [InlineData("not_a_policy", null)]
    public async Task List_ShouldPassFiltersAndParseHitPolicy(string? rawHitPolicy, HitPolicy? expectedHitPolicy)
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTablePageResult expected = new() { Items = [], Total = 0, Page = 2, PageSize = 15 };
        DecisionTableQuery? captured = null;
        store.QueryAsync(Arg.Do<DecisionTableQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(expected);

        DecisionTableController controller = CreateController(store);
        IActionResult result = await controller.List(
            page: 2,
            pageSize: 15,
            search: "abc",
            tenantId: "t1",
            hitPolicy: rawHitPolicy,
            includeDeleted: true);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(expected);
        captured.Should().NotBeNull();
        captured!.Page.Should().Be(2);
        captured.PageSize.Should().Be(15);
        captured.Search.Should().Be("abc");
        captured.TenantId.Should().Be("t1");
        captured.IncludeDeleted.Should().BeTrue();
        captured.HitPolicy.Should().Be(expectedHitPolicy);
    }

    [Fact]
    public async Task Get_ShouldReturnOkWhenFoundAndNotFoundWhenMissing()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableModel table = DecisionTableTestFixtures.CreateValidTable("dt-1");
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(table);
        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);

        DecisionTableController controller = CreateController(store);

        (await controller.Get("dt-1")).Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(table);
        (await controller.Get("missing")).Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Create_ShouldValidateAndResolveActorAcrossAllAuthAndHeaderBranches()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();

        // Invalid table -> BadRequest
        DecisionTableController invalidCtrl = CreateController(store);
        (await invalidCtrl.Create(DecisionTableTestFixtures.CreateInvalidTable()))
            .Should().BeOfType<BadRequestObjectResult>();

        // Authenticated user with Name
        DefaultHttpContext authHttp = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Bearer"))
        };
        DecisionTableController authCtrl = CreateController(store, httpContext: authHttp);
        DecisionTableModel t1 = DecisionTableTestFixtures.CreateValidTable();
        t1.Version = 0;
        CreatedAtActionResult created1 = (await authCtrl.Create(t1)).Should().BeOfType<CreatedAtActionResult>().Subject;
        created1.ActionName.Should().Be(nameof(DecisionTableController.Get));
        t1.Version.Should().Be(1);
        await store.Received(1).SaveAsync(t1, "alice", "create", Arg.Any<CancellationToken>());

        // Authenticated user with empty Name + X-Actor header
        DefaultHttpContext headerHttp = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([], "Bearer"))
        };
        headerHttp.Request.Headers["X-Actor"] = "hdr-actor";
        DecisionTableController headerCtrl = CreateController(store, httpContext: headerHttp);
        DecisionTableModel t2 = DecisionTableTestFixtures.CreateValidTable();
        await headerCtrl.Create(t2);
        await store.Received(1).SaveAsync(t2, "hdr-actor", "create", Arg.Any<CancellationToken>());

        // Unauthenticated user + whitespace X-Actor header -> null actor
        DefaultHttpContext wsHeaderHttp = new()
        {
            User = new ClaimsPrincipal()
        };
        wsHeaderHttp.Request.Headers["X-Actor"] = "   ";
        DecisionTableController wsCtrl = CreateController(store, httpContext: wsHeaderHttp);
        DecisionTableModel t3 = DecisionTableTestFixtures.CreateValidTable();
        await wsCtrl.Create(t3);
        await store.Received(1).SaveAsync(t3, null, "create", Arg.Any<CancellationToken>());

        // No X-Actor header and null User -> null actor
        DefaultHttpContext anonHttp = new() { User = null! };
        DecisionTableController anonCtrl = CreateController(store, httpContext: anonHttp);
        DecisionTableModel t4 = DecisionTableTestFixtures.CreateValidTable();
        await anonCtrl.Create(t4);
        await store.Received(1).SaveAsync(t4, null, "create", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_ShouldHandleNotFoundInvalidPersistedAndFallback()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableModel existing = DecisionTableTestFixtures.CreateValidTable("dt-1");
        DecisionTableController controller = CreateController(store);

        // Missing
        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);
        (await controller.Update("missing", existing)).Should().BeOfType<NotFoundResult>();

        // Invalid
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(existing);
        (await controller.Update("dt-1", DecisionTableTestFixtures.CreateInvalidTable()))
            .Should().BeOfType<BadRequestObjectResult>();

        // Valid with persisted returned
        DecisionTableModel updated = DecisionTableTestFixtures.CreateValidTable("temp");
        DecisionTableModel persisted = DecisionTableTestFixtures.CreateValidTable("dt-1", "Saved");
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(existing, persisted);
        (await controller.Update("dt-1", updated)).Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(persisted);

        // Valid with null persisted -> returns input table
        DecisionTableModel updated2 = DecisionTableTestFixtures.CreateValidTable("temp2");
        store.GetByIdAsync("dt-2", Arg.Any<CancellationToken>()).Returns(existing, (DecisionTableModel?)null);
        (await controller.Update("dt-2", updated2)).Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(updated2);
    }

    [Fact]
    public async Task BulkUpsertAndBulkDelete_ShouldHandleEmptyInvalidAndValidRequests()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableBulkResult bulkResult = new() { ProcessedCount = 2 };
        store.BulkUpsertAsync(Arg.Any<IReadOnlyList<DecisionTableModel>>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(bulkResult);
        store.BulkDeleteAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(bulkResult);

        DecisionTableController controller = CreateController(store);

        // BulkUpsert empty
        (await controller.BulkUpsert(new DecisionTableBulkUpsertRequest { Tables = [] }))
            .Should().BeOfType<BadRequestObjectResult>();

        // BulkUpsert with invalid table
        (await controller.BulkUpsert(new DecisionTableBulkUpsertRequest
        {
            Tables = [DecisionTableTestFixtures.CreateInvalidTable()]
        })).Should().BeOfType<BadRequestObjectResult>();

        // BulkUpsert with one table having empty Id and one having existing Id
        DecisionTableModel withEmptyId = DecisionTableTestFixtures.CreateValidTable(id: "  ");
        DecisionTableModel withExistingId = DecisionTableTestFixtures.CreateValidTable(id: "keep-id");
        OkObjectResult upsertOk = (await controller.BulkUpsert(new DecisionTableBulkUpsertRequest
        {
            Tables = [withEmptyId, withExistingId],
            Actor = "bulk-actor",
            Reason = "batch"
        })).Should().BeOfType<OkObjectResult>().Subject;
        upsertOk.Value.Should().BeSameAs(bulkResult);
        withEmptyId.Id.Should().NotBeNullOrWhiteSpace();
        withExistingId.Id.Should().Be("keep-id");

        // BulkDelete empty
        (await controller.BulkDelete(new DecisionTableBulkDeleteRequest { Ids = [] }))
            .Should().BeOfType<BadRequestObjectResult>();

        // BulkDelete valid
        OkObjectResult deleteOk = (await controller.BulkDelete(new DecisionTableBulkDeleteRequest
        {
            Ids = ["id-1", "id-2"],
            Actor = "del-actor",
            Reason = "cleanup"
        })).Should().BeOfType<OkObjectResult>().Subject;
        deleteOk.Value.Should().BeSameAs(bulkResult);
    }

    [Fact]
    public async Task Import_ShouldValidateFileFormatAndSupportJsonExcelAndDmn()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableController controller = CreateController(store);

        // Null and empty file
        (await controller.Import(null!)).Should().BeOfType<BadRequestObjectResult>();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile([], "empty.json")))
            .Should().BeOfType<BadRequestObjectResult>();

        // Unsupported explicit format & unsupported extension
        IFormFile dummyFile = DecisionTableTestFixtures.CreateFormFile(Encoding.UTF8.GetBytes("{}"), "data.txt");
        (await controller.Import(dummyFile, format: "yaml")).Should().BeOfType<BadRequestObjectResult>();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(Encoding.UTF8.GetBytes("{}"), "data.txt"), format: null))
            .Should().BeOfType<BadRequestObjectResult>();

        // JSON "null" -> deserializes to null -> fallback new DecisionTableModel() -> validation fails -> BadRequest
        IFormFile nullJsonFile = DecisionTableTestFixtures.CreateFormFile(Encoding.UTF8.GetBytes("null"), "null.json");
        (await controller.Import(nullJsonFile, format: "json")).Should().BeOfType<BadRequestObjectResult>();

        // Valid JSON with empty Id (inferred from .json extension)
        DecisionTableModel jsonTable = DecisionTableTestFixtures.CreateValidTable(id: "");
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(jsonTable));
        CreatedAtActionResult jsonCreated = (await controller.Import(
            DecisionTableTestFixtures.CreateFormFile(jsonBytes, "rules.json"),
            format: null))
            .Should().BeOfType<CreatedAtActionResult>().Subject;
        DecisionTableModel importedJson = jsonCreated.Value.Should().BeOfType<DecisionTableModel>().Subject;
        importedJson.Id.Should().NotBeNullOrWhiteSpace();

        // Valid JSON with explicit Id
        DecisionTableModel jsonTableWithId = DecisionTableTestFixtures.CreateValidTable(id: "fixed-id");
        byte[] jsonWithIdBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(jsonTableWithId));
        CreatedAtActionResult jsonWithIdCreated = (await controller.Import(
            DecisionTableTestFixtures.CreateFormFile(jsonWithIdBytes, "rules.bin"),
            format: "JSON"))
            .Should().BeOfType<CreatedAtActionResult>().Subject;
        jsonWithIdCreated.Value.Should().BeOfType<DecisionTableModel>().Which.Id.Should().Be("fixed-id");

        // Excel import: via .xlsx extension, explicit "excel", explicit "xlsx", explicit "xls", and .xls extension
        byte[] xlsxBytes = DecisionTableTestFixtures.CreateMinimalXlsxBytes();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(xlsxBytes, "pricing.xlsx"), format: null, tenantId: "t1"))
            .Should().BeOfType<CreatedAtActionResult>();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(xlsxBytes, "pricing.dat"), format: "excel"))
            .Should().BeOfType<CreatedAtActionResult>();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(xlsxBytes, "pricing.dat"), format: "xlsx"))
            .Should().BeOfType<CreatedAtActionResult>();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(xlsxBytes, "pricing.dat"), format: "xls"))
            .Should().BeOfType<CreatedAtActionResult>();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(xlsxBytes, "pricing.xls"), format: null))
            .Should().BeOfType<CreatedAtActionResult>();

        // DMN full XML (with explicit "dmn", explicit "xml", and .dmn/.xml extensions)
        const string fullDmn = """
            <?xml version="1.0" encoding="UTF-8"?>
            <definitions xmlns="https://www.omg.org/spec/DMN/20191111/MODEL/">
              <decision id="dec-1" name="FullDecision">
                <description>Full DMN description</description>
                <decisionTable id="dt-1" hitPolicy="Unique">
                  <input id="in-wrap-1">
                    <inputExpression id="in-1"><text>Age</text></inputExpression>
                  </input>
                  <outputClause id="out-1" name="Discount" label="DiscountPct" />
                  <rule id="rule-1">
                    <inputEntry><text>&gt;= 18</text></inputEntry>
                    <outputEntry><text>10</text></outputEntry>
                  </rule>
                </decisionTable>
              </decision>
            </definitions>
            """;
        byte[] fullDmnBytes = Encoding.UTF8.GetBytes(fullDmn);
        CreatedAtActionResult dmnCreated = (await controller.Import(
            DecisionTableTestFixtures.CreateFormFile(fullDmnBytes, "model.dmn"), format: null, tenantId: "t-dmn"))
            .Should().BeOfType<CreatedAtActionResult>().Subject;
        DecisionTableModel importedDmn = dmnCreated.Value.Should().BeOfType<DecisionTableModel>().Subject;
        importedDmn.Id.Should().Be("dec-1");
        importedDmn.Name.Should().Be("FullDecision");
        importedDmn.Description.Should().Be("Full DMN description");
        importedDmn.HitPolicy.Should().Be(HitPolicy.Unique);
        importedDmn.TenantId.Should().Be("t-dmn");

        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(fullDmnBytes, "model.xml"), format: null))
            .Should().BeOfType<CreatedAtActionResult>();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(fullDmnBytes, "model.bin"), format: "dmn"))
            .Should().BeOfType<CreatedAtActionResult>();
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(fullDmnBytes, "model.bin"), format: "xml"))
            .Should().BeOfType<CreatedAtActionResult>();

        // DMN minimal XML: missing optional attributes, invalid hitPolicy, missing text/entries to exercise all null-coalescing fallbacks
        const string minimalDmn = """
            <?xml version="1.0" encoding="UTF-8"?>
            <definitions>
              <decision>
                <decisionTable hitPolicy="UnknownPolicy">
                  <input><inputExpression /></input>
                  <input><inputExpression id="in-2"><text>Tier</text></inputExpression></input>
                  <outputClause />
                  <outputClause id="out-2" name="Score" />
                  <rule>
                    <inputEntry />
                    <outputEntry />
                  </rule>
                </decisionTable>
              </decision>
            </definitions>
            """;
        byte[] minimalDmnBytes = Encoding.UTF8.GetBytes(minimalDmn);
        // Output expressions are empty so validation returns BadRequest, after exercising all ParseDmnAsync fallback branches!
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(minimalDmnBytes, "min.dmn"), format: "dmn"))
            .Should().BeOfType<BadRequestObjectResult>();

        // DMN without <decision> or <decisionTable> -> exercises null decision & null table branches
        const string emptyDmn = "<definitions />";
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(Encoding.UTF8.GetBytes(emptyDmn), "empty.dmn"), format: "dmn"))
            .Should().BeOfType<BadRequestObjectResult>();

        // DMN with <decisionTable> lacking hitPolicy attribute -> exercises null Attribute("hitPolicy") branch
        const string noHitPolicyDmn = "<definitions><decision><decisionTable /></decision></definitions>";
        (await controller.Import(DecisionTableTestFixtures.CreateFormFile(Encoding.UTF8.GetBytes(noHitPolicyDmn), "no-hp.dmn"), format: "dmn"))
            .Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task ReorderRows_ShouldHandleEmptyNotFoundAndSuccess()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableModel table = DecisionTableTestFixtures.CreateValidTable("dt-1");
        DecisionTableController controller = CreateController(store);

        (await controller.ReorderRows("dt-1", new DecisionTableRowReorderRequest { RowIds = [] }))
            .Should().BeOfType<BadRequestObjectResult>();

        store.ReorderRowsAsync("dt-1", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        (await controller.ReorderRows("dt-1", new DecisionTableRowReorderRequest { RowIds = ["r1"] }))
            .Should().BeOfType<NotFoundObjectResult>();

        store.ReorderRowsAsync("dt-1", Arg.Any<IReadOnlyList<string>>(), "actor1", "sort", Arg.Any<CancellationToken>())
            .Returns(true);
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(table);
        OkObjectResult ok = (await controller.ReorderRows("dt-1", new DecisionTableRowReorderRequest
        {
            RowIds = ["row-1", "row-2"],
            Actor = "actor1",
            Reason = "sort"
        })).Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(table);
    }

    [Fact]
    public async Task Execute_ShouldHandleNotFoundConflictNullRequestAndAllJsonElementTypes()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        IDecisionTableExecutor executor = Substitute.For<IDecisionTableExecutor>();
        DecisionTableModel table = DecisionTableTestFixtures.CreateValidTable("dt-1");

        store.GetByIdAsync("missing", Arg.Any<CancellationToken>()).Returns((DecisionTableModel?)null);
        store.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(table);

        DecisionTableController controller = CreateController(store, executor);

        // NotFound
        (await controller.Execute("missing", null)).Should().BeOfType<NotFoundResult>();

        // Conflict when executor throws InvalidOperationException
        executor.ExecuteAsync(table, Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Multiple rows matched for Unique policy"));
        (await controller.Execute("dt-1", null)).Should().BeOfType<ConflictObjectResult>();

        // Success with every JsonValueKind + plain CLR value
        IReadOnlyDictionary<string, object?>? capturedInputs = null;
        executor.ExecuteAsync(
                table,
                Arg.Do<IReadOnlyDictionary<string, object?>>(d => capturedInputs = d),
                Arg.Any<CancellationToken>())
            .Returns(new DecisionTableExecutionResult
            {
                Matched = true,
                HitPolicy = HitPolicy.First,
                EvaluationTime = TimeSpan.FromMilliseconds(3.5),
                MatchedRowIds = ["row-1"],
                Outputs =
                [
                    new DecisionTableOutputRow
                    {
                        RowId = "row-1",
                        Outputs = new Dictionary<string, object?> { ["Discount"] = 5 }
                    }
                ]
            });

        using JsonDocument doc = JsonDocument.Parse("""
            {
              "nullVal": null,
              "trueVal": true,
              "falseVal": false,
              "intVal": 42,
              "longVal": 3000000000,
              "doubleVal": 12.75,
              "strVal": "hello",
              "arrVal": [1, "two", true],
              "objVal": { "nested": 99 }
            }
            """);

        Dictionary<string, object?> inputs = new(StringComparer.OrdinalIgnoreCase)
        {
            ["plainClr"] = "raw-clr-string"
        };
        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
        {
            inputs[prop.Name] = prop.Value;
        }

        OkObjectResult ok = (await controller.Execute("dt-1", new DecisionTableExecuteRequest { Inputs = inputs }))
            .Should().BeOfType<OkObjectResult>().Subject;
        DecisionTableExecuteResponse resp = ok.Value.Should().BeOfType<DecisionTableExecuteResponse>().Subject;
        resp.Matched.Should().BeTrue();
        resp.HitPolicy.Should().Be("First");
        resp.EvaluationTimeMs.Should().Be(3.5);
        resp.MatchedRowIds.Should().Equal("row-1");
        resp.Outputs.Should().ContainSingle();
        resp.Outputs[0].RowId.Should().Be("row-1");
        resp.Outputs[0].Outputs["Discount"].Should().Be(5);

        capturedInputs.Should().NotBeNull();
        capturedInputs!["plainClr"].Should().Be("raw-clr-string");
        capturedInputs["nullVal"].Should().BeNull();
        capturedInputs["trueVal"].Should().Be(true);
        capturedInputs["falseVal"].Should().Be(false);
        capturedInputs["intVal"].Should().Be(42);
        capturedInputs["longVal"].Should().Be(3000000000L);
        capturedInputs["doubleVal"].Should().Be(12.75);
        capturedInputs["strVal"].Should().Be("hello");
        capturedInputs["arrVal"].Should().BeOfType<List<object?>>().Which.Should().Equal(1, "two", true);
        capturedInputs["objVal"].Should().BeOfType<Dictionary<string, object?>>()
            .Which["nested"].Should().Be(99);
    }

    [Fact]
    public async Task VersionsAuditAndDelete_ShouldReturnExpectedResults()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        DecisionTableVersionSnapshot snapshot = new() { TableId = "dt-1", Version = 2, Table = DecisionTableTestFixtures.CreateValidTable("dt-1") };
        IReadOnlyList<DecisionTableVersionSnapshot> versions = [snapshot];
        IReadOnlyList<DecisionTableAuditEntry> audits = [new DecisionTableAuditEntry { TableId = "dt-1", Action = "create" }];

        store.GetVersionHistoryAsync("dt-1", 1, 20, Arg.Any<CancellationToken>()).Returns(versions);
        store.GetVersionAsync("dt-1", 2, Arg.Any<CancellationToken>()).Returns(snapshot);
        store.GetVersionAsync("dt-1", 99, Arg.Any<CancellationToken>()).Returns((DecisionTableVersionSnapshot?)null);
        store.GetAuditTrailAsync("dt-1", 1, 50, Arg.Any<CancellationToken>()).Returns(audits);
        store.GetAuditTrailAsync(null, 1, 50, Arg.Any<CancellationToken>()).Returns(audits);

        DecisionTableController controller = CreateController(store);

        (await controller.GetVersionHistory("dt-1")).Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(versions);
        (await controller.GetVersion("dt-1", 2)).Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(snapshot);
        (await controller.GetVersion("dt-1", 99)).Should().BeOfType<NotFoundResult>();
        (await controller.GetAuditTrail("dt-1")).Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(audits);
        (await controller.GetAuditTrailGlobal()).Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(audits);

        (await controller.Delete("dt-1")).Should().BeOfType<NoContentResult>();
        await store.Received(1).BulkDeleteAsync(
            Arg.Is<IReadOnlyList<string>>(ids => ids.Count == 1 && ids[0] == "dt-1"),
            null,
            "single-delete",
            Arg.Any<CancellationToken>());
    }
}
