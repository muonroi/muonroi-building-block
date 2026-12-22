using FluentAssertions;
using Xunit;
using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions.Models;
using Muonroi.RuleEngine.DecisionTable.Import;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

/// <summary>
/// Full DMN hit-policy semantics (Any / RuleOrder / OutputOrder / Collect
/// aggregation) plus decision-table resource limits.
/// </summary>
public sealed class HitPolicyAndLimitsTests
{
    private static DecisionTableModel Table(
        HitPolicy policy,
        (string Id, int Order, string Amount, string Label)[] rows,
        bool amountOnly = false)
    {
        DecisionTableColumn input = new() { Id = "c_x", Name = "X", DataType = "number" };
        DecisionTableColumn amount = new() { Id = "c_amt", Name = "Amount", DataType = "number" };
        DecisionTableColumn label = new() { Id = "c_lbl", Name = "Label", DataType = "string" };

        return new DecisionTableModel
        {
            Id = "dt-hit",
            Name = "HitPolicies",
            HitPolicy = policy,
            InputColumns = [input],
            OutputColumns = amountOnly ? [amount] : [amount, label],
            Rows = [.. rows.Select(r => new DecisionTableRow
            {
                Id = r.Id,
                Order = r.Order,
                InputCells = [new DecisionTableCell { ColumnId = input.Id, Expression = "-" }],
                OutputCells = amountOnly
                    ? [new DecisionTableCell { ColumnId = amount.Id, Expression = r.Amount }]
                    :
                    [
                        new DecisionTableCell { ColumnId = amount.Id, Expression = r.Amount },
                        new DecisionTableCell { ColumnId = label.Id, Expression = $"'{r.Label}'" }
                    ]
            })]
        };
    }

    private static readonly (string, int, string, string)[] ThreeRows =
    [
        ("r1", 2, "30", "b"),
        ("r2", 1, "10", "a"),
        ("r3", 3, "20", "c")
    ];

    private static readonly Dictionary<string, object?> Facts = new() { ["X"] = 1 };

    [Fact]
    public async Task RuleOrder_ReturnsAllMatchesInRowOrder()
    {
        DecisionTableExecutionResult result = await new DecisionTableExecutor()
            .ExecuteAsync(Table(HitPolicy.RuleOrder, ThreeRows), Facts);

        result.MatchedRowIds.Should().Equal("r2", "r1", "r3");
        result.Outputs.Select(o => o.Outputs["Amount"]).Should().Equal(10d, 30d, 20d);
    }

    [Fact]
    public async Task OutputOrder_ReturnsAllMatchesOrderedByOutputValues()
    {
        DecisionTableExecutionResult result = await new DecisionTableExecutor()
            .ExecuteAsync(Table(HitPolicy.OutputOrder, ThreeRows), Facts);

        result.MatchedRowIds.Should().Equal("r2", "r3", "r1");
        result.Outputs.Select(o => o.Outputs["Amount"]).Should().Equal(10d, 20d, 30d);
    }

    [Fact]
    public async Task Any_IdenticalOutputs_SucceedsWithSingleRow()
    {
        DecisionTableModel table = Table(HitPolicy.Any,
            [("r1", 1, "10", "a"), ("r2", 2, "10.0", "a")]);

        DecisionTableExecutionResult result = await new DecisionTableExecutor().ExecuteAsync(table, Facts);

        result.Matched.Should().BeTrue();
        result.MatchedRowIds.Should().Equal("r1");
        result.Outputs.Should().HaveCount(1);
    }

    [Fact]
    public async Task Any_DifferingOutputs_Throws()
    {
        DecisionTableModel table = Table(HitPolicy.Any, ThreeRows);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            new DecisionTableExecutor().ExecuteAsync(table, Facts));
    }

    [Theory]
    [InlineData(HitPolicy.CollectSum, 60)]
    [InlineData(HitPolicy.CollectMin, 10)]
    [InlineData(HitPolicy.CollectMax, 30)]
    public async Task CollectAggregation_AggregatesAmountAsDecimal(HitPolicy policy, int expected)
    {
        DecisionTableExecutionResult result = await new DecisionTableExecutor()
            .ExecuteAsync(Table(policy, ThreeRows, amountOnly: true), Facts);

        result.MatchedRowIds.Should().Equal("r2", "r1", "r3");
        result.Outputs.Should().HaveCount(1);
        result.Outputs[0].RowId.Should().BeEmpty();
        result.Outputs[0].Outputs["Amount"].Should().Be((decimal)expected);
    }

    [Fact]
    public async Task CollectSum_IsDecimalExactForMoney()
    {
        DecisionTableModel table = Table(HitPolicy.CollectSum,
            [("r1", 1, "0.1", "a"), ("r2", 2, "0.2", "b")], amountOnly: true);

        DecisionTableExecutionResult result = await new DecisionTableExecutor().ExecuteAsync(table, Facts);

        result.Outputs[0].Outputs["Amount"].Should().Be(0.3m);
    }

    [Fact]
    public async Task CollectCount_CountsMatchesPerColumn()
    {
        DecisionTableExecutionResult result = await new DecisionTableExecutor()
            .ExecuteAsync(Table(HitPolicy.CollectCount, ThreeRows), Facts);

        result.Outputs.Should().HaveCount(1);
        result.Outputs[0].Outputs["Amount"].Should().Be(3);
        result.Outputs[0].Outputs["Label"].Should().Be(3);
    }

    [Fact]
    public async Task CollectSum_NonNumericOutput_Throws()
    {
        // Label column is text: aggregating it by sum is a modelling error.
        await Assert.ThrowsAnyAsync<Exception>(() => new DecisionTableExecutor()
            .ExecuteAsync(Table(HitPolicy.CollectSum, ThreeRows), Facts));
    }

    [Fact]
    public async Task CollectAggregation_NoMatch_ReturnsUnmatched()
    {
        DecisionTableModel table = Table(HitPolicy.CollectCount, ThreeRows);
        table.Rows.ForEach(r => r.InputCells[0].Expression = "> 100");

        DecisionTableExecutionResult result = await new DecisionTableExecutor().ExecuteAsync(table, Facts);

        result.Matched.Should().BeFalse();
        result.Outputs.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownHitPolicy_ThrowsInsteadOfFallingBackToFirst()
    {
        DecisionTableModel table = Table((HitPolicy)999, ThreeRows);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            new DecisionTableExecutor().ExecuteAsync(table, Facts));
    }

    [Theory]
    [InlineData(HitPolicy.Any, "ANY")]
    [InlineData(HitPolicy.RuleOrder, "RULE ORDER")]
    [InlineData(HitPolicy.OutputOrder, "OUTPUT ORDER")]
    public void DmnMapper_RoundTripsNewPolicies(HitPolicy policy, string dmn)
    {
        (string hitPolicy, string? aggregation) = DmnHitPolicyMapper.ToDmnString(policy);

        hitPolicy.Should().Be(dmn);
        aggregation.Should().BeNull();
        DmnHitPolicyMapper.FromDmnString(hitPolicy, aggregation).Should().Be(policy);
    }

    [Theory]
    [InlineData("Any", RawHitPolicy.Any)]
    [InlineData("RuleOrder", RawHitPolicy.RuleOrder)]
    [InlineData("CollectSum", RawHitPolicy.CollectSum)]
    [InlineData("CollectCount", RawHitPolicy.CollectCount)]
    public void CsvImport_ParsesFullRawHitPolicySet(string declared, RawHitPolicy expected)
    {
        RawDecisionTable imported = DecisionTableImporter.ImportCsv(
            $"HitPolicy,{declared}\nAge,Discount\n>= 18,10");

        imported.HitPolicy.Should().Be(expected);
    }

    [Fact]
    public async Task Limits_MaxFactsExceeded_Throws()
    {
        DecisionTableExecutor executor = new(limits: new RuleExecutionLimits { MaxFacts = 1 });
        Dictionary<string, object?> facts = new() { ["X"] = 1, ["Y"] = 2 };

        RuleExecutionLimitExceededException ex = await Assert.ThrowsAsync<RuleExecutionLimitExceededException>(
            () => executor.ExecuteAsync(Table(HitPolicy.First, ThreeRows), facts));
        ex.Kind.Should().Be(RuleExecutionLimitKind.MaxFacts);
    }

    [Fact]
    public async Task Limits_MaxStepsExceeded_Throws()
    {
        DecisionTableExecutor executor = new(limits: new RuleExecutionLimits { MaxSteps = 2 });

        RuleExecutionLimitExceededException ex = await Assert.ThrowsAsync<RuleExecutionLimitExceededException>(
            () => executor.ExecuteAsync(Table(HitPolicy.Collect, ThreeRows), Facts));
        ex.Kind.Should().Be(RuleExecutionLimitKind.MaxSteps);
    }

    [Fact]
    public async Task Limits_MaxExpressionLengthExceeded_Throws()
    {
        DecisionTableExecutor executor = new(limits: new RuleExecutionLimits { MaxExpressionLength = 3 });
        DecisionTableModel table = Table(HitPolicy.First, [("r1", 1, "1000 + 2000", "a")], amountOnly: true);

        RuleExecutionLimitExceededException ex = await Assert.ThrowsAsync<RuleExecutionLimitExceededException>(
            () => executor.ExecuteAsync(table, Facts));
        ex.Kind.Should().Be(RuleExecutionLimitKind.MaxExpressionLength);
    }

    [Fact]
    public async Task Limits_TimeoutExceeded_Throws()
    {
        DecisionTableExecutor executor = new(
            limits: new RuleExecutionLimits { Timeout = TimeSpan.FromTicks(1) });

        RuleExecutionLimitExceededException ex = await Assert.ThrowsAsync<RuleExecutionLimitExceededException>(
            () => executor.ExecuteAsync(Table(HitPolicy.Collect, ThreeRows), Facts));
        ex.Kind.Should().Be(RuleExecutionLimitKind.Timeout);
    }

    [Fact]
    public async Task Limits_Unlimited_DisablesGuards()
    {
        DecisionTableExecutor executor = new(limits: RuleExecutionLimits.Unlimited);

        DecisionTableExecutionResult result = await executor
            .ExecuteAsync(Table(HitPolicy.Collect, ThreeRows), Facts);

        result.MatchedRowIds.Should().HaveCount(3);
    }
}
