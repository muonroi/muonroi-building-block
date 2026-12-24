using FluentAssertions;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

public sealed class DecisionTraceDecisionTableTests
{
    private static DecisionTableModel CreatePricingTable(HitPolicy hitPolicy = HitPolicy.First)
    {
        DecisionTableColumn tier = new() { Id = "c_tier", Name = "Tier", Label = "Tier", DataType = "string" };
        DecisionTableColumn subtotal = new() { Id = "c_sub", Name = "Subtotal", Label = "Subtotal", DataType = "number" };
        DecisionTableColumn discount = new() { Id = "c_disc", Name = "DiscountPercent", Label = "Discount %", DataType = "number" };
        DecisionTableColumn finalPrice = new() { Id = "c_final", Name = "FinalPrice", Label = "Final price", DataType = "number" };

        return new DecisionTableModel
        {
            Id = "pricing",
            Name = "Pricing",
            HitPolicy = hitPolicy,
            InputColumns = [tier, subtotal],
            OutputColumns = [discount, finalPrice],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "vip-tier",
                    Order = 1,
                    Description = "VIP discount",
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = tier.Id, Expression = "'VIP'" },
                        new DecisionTableCell { ColumnId = subtotal.Id, Expression = ">= 500" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = discount.Id, Expression = "10" },
                        new DecisionTableCell { ColumnId = finalPrice.Id, Expression = "Subtotal * 0.9" }
                    ]
                },
                new DecisionTableRow
                {
                    Id = "standard-tier",
                    Order = 2,
                    Description = "Standard price",
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = tier.Id, Expression = "-" },
                        new DecisionTableCell { ColumnId = subtotal.Id, Expression = "-" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = discount.Id, Expression = "0" },
                        new DecisionTableCell { ColumnId = finalPrice.Id, Expression = "Subtotal" }
                    ]
                },
                new DecisionTableRow
                {
                    Id = "disabled-row",
                    Order = 3,
                    IsEnabled = false,
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = tier.Id, Expression = "-" },
                        new DecisionTableCell { ColumnId = subtotal.Id, Expression = "-" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = discount.Id, Expression = "99" },
                        new DecisionTableCell { ColumnId = finalPrice.Id, Expression = "1" }
                    ]
                }
            ]
        };
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_Vip_AppliedRowConditionChildrenAndNotSelectedRow()
    {
        DecisionTableExecutor executor = new();
        Dictionary<string, object?> inputs = new() { ["Tier"] = "VIP", ["Subtotal"] = 1000d, ["FinalPrice"] = 1000d };

        DecisionTableExecutionResult result = await executor.ExecuteWithTraceAsync(CreatePricingTable(), inputs);

        result.Matched.Should().BeTrue();
        result.MatchedRowIds.Should().Equal("vip-tier");
        result.Outputs.Single().Outputs["FinalPrice"].Should().Be(900d);

        DecisionTrace trace = result.Trace!;
        trace.Source.Should().Be("Muonroi.RuleEngine.DecisionTable.DecisionTableExecutor");
        trace.Root.Kind.Should().Be(TraceNodeKind.DecisionTable);
        trace.Root.Code.Should().Be("pricing");
        trace.Root.Outcome.Should().Be(TraceOutcome.Applied);
        trace.Root.Metadata["hitPolicy"].Should().Be(nameof(HitPolicy.First));
        trace.Root.Children.Select(x => x.Code).Should().Equal("vip-tier", "standard-tier", "disabled-row");

        TraceNode vip = trace.FindByCode("vip-tier")!;
        vip.Outcome.Should().Be(TraceOutcome.Applied);
        vip.ParentNodeId.Should().Be(trace.Root.NodeId);
        vip.Children.Select(x => x.Code).Should().Equal("Tier", "Subtotal");
        vip.Children.Should().OnlyContain(x => x.Kind == TraceNodeKind.Condition && x.Outcome == TraceOutcome.Applied);
        TraceValueChange finalChange = vip.Changes.Single(x => x.Key == "FinalPrice");
        finalChange.Before.Should().Be(1000d);
        finalChange.After.Should().Be(900d);
        TraceValueChange discountChange = vip.Changes.Single(x => x.Key == "DiscountPercent");
        discountChange.BeforeExists.Should().BeFalse();
        discountChange.After.Should().Be(10d);

        TraceNode standard = trace.FindByCode("standard-tier")!;
        standard.Outcome.Should().Be(TraceOutcome.Skipped);
        standard.Reason.Should().Contain("hit policy");

        TraceNode disabled = trace.FindByCode("disabled-row")!;
        disabled.Outcome.Should().Be(TraceOutcome.Skipped);
        disabled.Reason.Should().Contain("disabled");
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_Standard_VipRowNotAppliedWithFailingConditionReason()
    {
        DecisionTableExecutor executor = new();
        Dictionary<string, object?> inputs = new() { ["Tier"] = "Standard", ["Subtotal"] = 200d };

        DecisionTableExecutionResult result = await executor.ExecuteWithTraceAsync(CreatePricingTable(), inputs);

        result.MatchedRowIds.Should().Equal("standard-tier");
        result.Outputs.Single().Outputs["FinalPrice"].Should().Be(200d);

        TraceNode vip = result.Trace!.FindByCode("vip-tier")!;
        vip.Outcome.Should().Be(TraceOutcome.NotApplied);
        vip.Reason.Should().Contain("'Tier'");
        vip.Reason.Should().Contain("Standard");
        // Short-circuit: only the failing first cell was evaluated.
        vip.Children.Single().Code.Should().Be("Tier");
        vip.Children.Single().Outcome.Should().Be(TraceOutcome.NotApplied);
        vip.Children.Single().Metadata["expression"].Should().Be("'VIP'");

        result.Trace.FindByCode("standard-tier")!.Outcome.Should().Be(TraceOutcome.Applied);
    }

    [Fact]
    public async Task ExecuteAsync_PlainPath_SameOutputsAndNoTrace()
    {
        DecisionTableExecutor executor = new();
        Dictionary<string, object?> inputs = new() { ["Tier"] = "VIP", ["Subtotal"] = 1000d };

        DecisionTableExecutionResult plain = await executor.ExecuteAsync(CreatePricingTable(), inputs);
        DecisionTableExecutionResult traced = await executor.ExecuteWithTraceAsync(CreatePricingTable(), inputs);

        plain.Trace.Should().BeNull();
        plain.MatchedRowIds.Should().Equal(traced.MatchedRowIds);
        plain.Outputs.Single().Outputs["FinalPrice"].Should().Be(traced.Outputs.Single().Outputs["FinalPrice"]);
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_NoMatch_RootNotApplied()
    {
        DecisionTableModel table = CreatePricingTable();
        table.Rows.RemoveAll(x => x.Id != "vip-tier");
        DecisionTableExecutor executor = new();

        DecisionTableExecutionResult result = await executor.ExecuteWithTraceAsync(
            table, new Dictionary<string, object?> { ["Tier"] = "Standard", ["Subtotal"] = 200d });

        result.Matched.Should().BeFalse();
        result.Trace!.Root.Outcome.Should().Be(TraceOutcome.NotApplied);
        result.Trace.Root.Reason.Should().Be("No row matched.");
    }

    [Fact]
    public async Task DecisionExecutorInterface_ReturnsUnifiedFactsAndTrace()
    {
        IDecisionExecutor<DecisionTableExecutionRequest> executor = new DecisionTableExecutor();

        DecisionExecutionResult result = await executor.ExecuteWithTraceAsync(
            new DecisionTableExecutionRequest(
                CreatePricingTable(),
                new Dictionary<string, object?> { ["Tier"] = "VIP", ["Subtotal"] = 1000d }));

        result.IsSuccess.Should().BeTrue();
        result.Facts.Get<double>("FinalPrice").Should().Be(900d);
        result.Trace.FindByCode("vip-tier")!.Outcome.Should().Be(TraceOutcome.Applied);
    }
}
