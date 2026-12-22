using FluentAssertions;
using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.Abstractions.Exceptions;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

/// <summary>
/// Integration seams between the DecisionTrace explanation tree and the
/// full DMN hit policies / resource limits: traced execution must apply
/// the same hit policy and limits as plain execution.
/// </summary>
public sealed class TraceHitPolicyLimitsIntegrationTests
{
    private static DecisionTableModel CreateFeeTable(HitPolicy hitPolicy)
    {
        DecisionTableColumn amount = new() { Id = "c_amt", Name = "Amount", Label = "Amount", DataType = "number" };
        DecisionTableColumn fee = new() { Id = "c_fee", Name = "Fee", Label = "Fee", DataType = "number" };

        DecisionTableRow Row(string id, int order, string condition, string output, bool enabled = true) => new()
        {
            Id = id,
            Order = order,
            IsEnabled = enabled,
            InputCells = [new DecisionTableCell { ColumnId = amount.Id, Expression = condition }],
            OutputCells = [new DecisionTableCell { ColumnId = fee.Id, Expression = output }]
        };

        return new DecisionTableModel
        {
            Id = "fees",
            Name = "Fees",
            HitPolicy = hitPolicy,
            InputColumns = [amount],
            OutputColumns = [fee],
            Rows =
            [
                Row("base-fee", 1, ">= 100", "10"),
                Row("large-fee", 2, ">= 1000", "25"),
                Row("disabled-fee", 3, "-", "999", enabled: false)
            ]
        };
    }

    private static readonly Dictionary<string, object?> Inputs = new() { ["Amount"] = 1500d, ["Fee"] = 0d };

    [Fact]
    public async Task ExecuteWithTraceAsync_CollectSum_AggregatesAndMarksContributorsApplied()
    {
        DecisionTableExecutor executor = new();

        DecisionTableExecutionResult result =
            await executor.ExecuteWithTraceAsync(CreateFeeTable(HitPolicy.CollectSum), Inputs);

        result.MatchedRowIds.Should().Equal("base-fee", "large-fee");
        result.Outputs.Should().ContainSingle();
        Convert.ToDecimal(result.Outputs[0].Outputs["Fee"]).Should().Be(35m);

        DecisionTrace trace = result.Trace!;
        trace.Root.Outcome.Should().Be(TraceOutcome.Applied);
        trace.FindByCode("base-fee")!.Outcome.Should().Be(TraceOutcome.Applied);
        trace.FindByCode("large-fee")!.Outcome.Should().Be(TraceOutcome.Applied);
        trace.FindByCode("disabled-fee")!.Outcome.Should().Be(TraceOutcome.Skipped);
        // Root changes reflect the aggregated output, not a single row's.
        TraceValueChange feeChange = trace.Root.Changes.Single(x => x.Key == "Fee");
        Convert.ToDecimal(feeChange.After).Should().Be(35m);
    }

    [Fact]
    public async Task ExecuteAsync_Collect_DisabledRowNeverMatches()
    {
        DecisionTableExecutor executor = new();

        DecisionTableExecutionResult result =
            await executor.ExecuteAsync(CreateFeeTable(HitPolicy.Collect), Inputs);

        result.MatchedRowIds.Should().Equal("base-fee", "large-fee");
        result.Outputs.Select(x => x.RowId).Should().Equal("base-fee", "large-fee");
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_StepLimitExceeded_ThrowsLikePlainExecution()
    {
        DecisionTableExecutor executor = new(limits: new RuleExecutionLimits { MaxSteps = 1 });

        Func<Task> traced = () => executor.ExecuteWithTraceAsync(CreateFeeTable(HitPolicy.First), Inputs);
        Func<Task> plain = () => executor.ExecuteAsync(CreateFeeTable(HitPolicy.First), Inputs);

        await traced.Should().ThrowAsync<RuleExecutionLimitExceededException>();
        await plain.Should().ThrowAsync<RuleExecutionLimitExceededException>();
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_FactLimitExceeded_Throws()
    {
        DecisionTableExecutor executor = new(limits: new RuleExecutionLimits { MaxFacts = 1 });

        Func<Task> act = () => executor.ExecuteWithTraceAsync(CreateFeeTable(HitPolicy.First), Inputs);

        await act.Should().ThrowAsync<RuleExecutionLimitExceededException>();
    }
}
