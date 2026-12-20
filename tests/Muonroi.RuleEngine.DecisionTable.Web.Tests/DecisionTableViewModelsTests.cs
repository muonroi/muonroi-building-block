using Muonroi.RuleEngine.DecisionTable.Models;
using Muonroi.RuleEngine.DecisionTable.Validators;
using Muonroi.RuleEngine.DecisionTable.Web.ViewModels;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Web.Tests;

public sealed class DecisionTableViewModelsTests
{
    [Fact]
    public void BulkRequests_ShouldHaveExpectedDefaultsAndInitializedValues()
    {
        DecisionTableBulkUpsertRequest defaultUpsert = new();
        defaultUpsert.Tables.Should().BeEmpty();
        defaultUpsert.Actor.Should().BeNull();
        defaultUpsert.Reason.Should().BeNull();

        DecisionTableModel table = DecisionTableTestFixtures.CreateValidTable();
        DecisionTableBulkUpsertRequest upsert = new()
        {
            Tables = [table],
            Actor = "alice",
            Reason = "seed"
        };
        upsert.Tables.Should().ContainSingle().Which.Should().BeSameAs(table);
        upsert.Actor.Should().Be("alice");
        upsert.Reason.Should().Be("seed");

        DecisionTableBulkDeleteRequest defaultDelete = new();
        defaultDelete.Ids.Should().BeEmpty();
        defaultDelete.Actor.Should().BeNull();
        defaultDelete.Reason.Should().BeNull();

        DecisionTableBulkDeleteRequest delete = new()
        {
            Ids = ["id-1", "id-2"],
            Actor = "bob",
            Reason = "cleanup"
        };
        delete.Ids.Should().Equal("id-1", "id-2");
        delete.Actor.Should().Be("bob");
        delete.Reason.Should().Be("cleanup");

        DecisionTableRowReorderRequest defaultReorder = new();
        defaultReorder.RowIds.Should().BeEmpty();
        defaultReorder.Actor.Should().BeNull();
        defaultReorder.Reason.Should().BeNull();

        DecisionTableRowReorderRequest reorder = new()
        {
            RowIds = ["r2", "r1"],
            Actor = "carol",
            Reason = "priority"
        };
        reorder.RowIds.Should().Equal("r2", "r1");
        reorder.Actor.Should().Be("carol");
        reorder.Reason.Should().Be("priority");
    }

    [Fact]
    public void ExecutionRequestsAndResponses_ShouldHaveExpectedDefaultsAndInitializedValues()
    {
        DecisionTableExecuteRequest defaultReq = new();
        defaultReq.Inputs.Should().BeEmpty();
        defaultReq.Inputs["Age"] = 42;
        defaultReq.Inputs["age"].Should().Be(42);

        DecisionTableExecuteResponse defaultResp = new();
        defaultResp.Matched.Should().BeFalse();
        defaultResp.HitPolicy.Should().BeEmpty();
        defaultResp.EvaluationTimeMs.Should().Be(0);
        defaultResp.MatchedRowIds.Should().BeEmpty();
        defaultResp.Outputs.Should().BeEmpty();

        DecisionTableOutputItem defaultItem = new();
        defaultItem.RowId.Should().BeEmpty();
        defaultItem.Outputs.Should().BeEmpty();

        DecisionTableOutputItem item = new()
        {
            RowId = "row-1",
            Outputs = new Dictionary<string, object?> { ["Discount"] = 10 }
        };
        DecisionTableExecuteResponse resp = new()
        {
            Matched = true,
            HitPolicy = "First",
            EvaluationTimeMs = 1.25,
            MatchedRowIds = ["row-1"],
            Outputs = [item]
        };

        resp.Matched.Should().BeTrue();
        resp.HitPolicy.Should().Be("First");
        resp.EvaluationTimeMs.Should().Be(1.25);
        resp.MatchedRowIds.Should().Equal("row-1");
        resp.Outputs.Should().ContainSingle();
        resp.Outputs[0].RowId.Should().Be("row-1");
        resp.Outputs[0].Outputs["Discount"].Should().Be(10);
    }

    [Fact]
    public void FeelRequestsAndResponses_ShouldHaveExpectedDefaultsAndInitializedValues()
    {
        FeelValidateRequest defaultReq = new();
        defaultReq.Expression.Should().BeEmpty();
        defaultReq.ColumnDataType.Should().BeNull();

        FeelValidateRequest req = new() { Expression = ">= 10", ColumnDataType = "number" };
        req.Expression.Should().Be(">= 10");
        req.ColumnDataType.Should().Be("number");

        FeelValidateResponse defaultResp = new();
        defaultResp.IsValid.Should().BeFalse();
        defaultResp.Error.Should().BeNull();

        FeelValidateResponse resp = new() { IsValid = true, Error = "none" };
        resp.IsValid.Should().BeTrue();
        resp.Error.Should().Be("none");
    }

    [Fact]
    public void DecisionTableViewModel_ShouldCountEnabledAndDisabledRows()
    {
        DecisionTableModel table = DecisionTableTestFixtures.CreateValidTable();
        table.Rows[0].IsEnabled = true;
        table.Rows[1].IsEnabled = false;

        DecisionTableViewModel vm = new() { Table = table };

        vm.Table.Should().BeSameAs(table);
        vm.EnabledRowCount.Should().Be(1);
        vm.DisabledRowCount.Should().Be(1);
    }

    [Fact]
    public void ValidationResultViewModel_ShouldCountErrorsAndWarningsIncludingNullWarnings()
    {
        ValidationResult withNullWarnings = new(false, ["err1", "err2"], null);
        ValidationResultViewModel vmNull = new() { Result = withNullWarnings };
        vmNull.Result.Should().BeSameAs(withNullWarnings);
        vmNull.ErrorCount.Should().Be(2);
        vmNull.WarningCount.Should().Be(0);

        ValidationResult withWarnings = new(true, [], ["warn1"]);
        ValidationResultViewModel vmWarn = new() { Result = withWarnings };
        vmWarn.ErrorCount.Should().Be(0);
        vmWarn.WarningCount.Should().Be(1);
    }

    [Fact]
    public void DecisionTableWebOptions_DefaultShouldBeFalseAndMutable()
    {
        DecisionTableWebOptions options = new();
        options.AllowAnonymousRuleStudioInDevelopment.Should().BeFalse();
        options.AllowAnonymousRuleStudioInDevelopment = true;
        options.AllowAnonymousRuleStudioInDevelopment.Should().BeTrue();
    }
}
