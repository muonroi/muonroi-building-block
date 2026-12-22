using FluentAssertions;
using Muonroi.RuleEngine.Abstractions.Execution;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

/// <summary>
/// Unified idempotency + trace API on the decision-table executor: replay
/// returns the same trace without re-evaluating, concurrent duplicates share
/// one execution, copies are isolated, and limit/hit-policy errors return an
/// error trace and are not cached.
/// </summary>
public sealed class UnifiedIdempotentTraceTests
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
                }
            ]
        };
    }

    private static Dictionary<string, object?> VipInputs() =>
        new() { ["Tier"] = "VIP", ["Subtotal"] = 1000d, ["FinalPrice"] = 1000d };

    [Fact]
    public async Task Unified_SameKey_ReplaysSameTrace_AndIsolatesCopies()
    {
        DecisionTableExecutor executor = new();
        DecisionExecutionOptions options = new() { IdempotencyKey = "quote-1" };

        DecisionTableExecutionResult first =
            await executor.ExecuteWithTraceAsync(CreatePricingTable(), VipInputs(), options);
        first.WasReplayed.Should().BeFalse();
        first.Matched.Should().BeTrue();
        first.Trace!.FindByCode("vip-tier")!.Outcome.Should().Be(TraceOutcome.Applied);

        // Mutating the first copy must not leak into the stored snapshot.
        ((Dictionary<string, object?>)first.Outputs[0].Outputs)["FinalPrice"] = 1d;
        ((Dictionary<string, string>)first.Trace.Root.Metadata)["injected"] = "x";

        DecisionTableExecutionResult replay =
            await executor.ExecuteWithTraceAsync(CreatePricingTable(), VipInputs(), options);
        replay.WasReplayed.Should().BeTrue();
        replay.Trace!.TraceId.Should().Be(first.Trace.TraceId);
        replay.Outputs[0].Outputs["FinalPrice"].Should().Be(900d);
        replay.Trace.Root.Children.Should().HaveCount(2);
        replay.Trace.Root.Metadata.Should().NotContainKey("injected");
    }

    [Fact]
    public async Task Unified_ConcurrentSameKey_SharesOneExecution()
    {
        DecisionTableExecutor executor = new();
        DecisionExecutionOptions options = new() { IdempotencyKey = "burst" };
        DecisionTableModel table = CreatePricingTable();

        DecisionTableExecutionResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => executor.ExecuteWithTraceAsync(table, VipInputs(), options)));

        results.Count(r => !r.WasReplayed).Should().Be(1);
        results.Select(r => r.Trace!.TraceId).Distinct().Should().ContainSingle();
        results.Should().OnlyContain(r => r.Matched);
    }

    [Fact]
    public async Task Unified_StepLimit_ReturnsErrorTrace_AndRetryReruns()
    {
        DecisionTableExecutor executor = new();

        DecisionTableExecutionResult limited = await executor.ExecuteWithTraceAsync(
            CreatePricingTable(), VipInputs(),
            new DecisionExecutionOptions
            {
                IdempotencyKey = "limited-1",
                Limits = new RuleExecutionLimits { MaxSteps = 1 }
            });

        limited.Matched.Should().BeFalse();
        limited.WasReplayed.Should().BeFalse();
        limited.Trace!.Root.Outcome.Should().Be(TraceOutcome.Error);
        limited.Trace.Root.Metadata[IdempotentDecisionExecution.ErrorKindMetadataKey]
            .Should().Be(IdempotentDecisionExecution.LimitExceededErrorKind);
        limited.Trace.Root.Reason.Should().Contain("MaxSteps");
        limited.Trace.FindByCode("standard-tier")!.Outcome.Should().Be(TraceOutcome.Skipped);
        TraceNode partial = limited.Trace.FindByCode("vip-tier")!;
        partial.Outcome.Should().Be(TraceOutcome.Skipped);
        partial.Reason.Should().Contain("aborted while evaluating");
        partial.Children.Should().ContainSingle()
            .Which.Outcome.Should().Be(TraceOutcome.Applied);

        DecisionTableExecutionResult retry = await executor.ExecuteWithTraceAsync(
            CreatePricingTable(), VipInputs(),
            new DecisionExecutionOptions { IdempotencyKey = "limited-1" });
        retry.Matched.Should().BeTrue();
        retry.WasReplayed.Should().BeFalse();
    }

    [Fact]
    public async Task Unified_HitPolicyViolation_ReturnsErrorTrace_AndIsNotCached()
    {
        DecisionTableExecutor executor = new();
        // UNIQUE with both rows matching (VIP inputs match vip + standard).
        DecisionTableModel table = CreatePricingTable(HitPolicy.Unique);
        DecisionExecutionOptions options = new() { IdempotencyKey = "unique-1" };

        DecisionTableExecutionResult violated =
            await executor.ExecuteWithTraceAsync(table, VipInputs(), options);
        violated.Matched.Should().BeFalse();
        violated.Trace!.Root.Outcome.Should().Be(TraceOutcome.Error);
        violated.Trace.Root.Metadata[IdempotentDecisionExecution.ErrorKindMetadataKey]
            .Should().Be(IdempotentDecisionExecution.ExecutionErrorKind);
        violated.Trace.Root.Reason.Should().Contain("Unique");

        // Same key, inputs that match one row: re-runs instead of replaying.
        DecisionTableExecutionResult retry = await executor.ExecuteWithTraceAsync(
            table,
            new Dictionary<string, object?> { ["Tier"] = "Standard", ["Subtotal"] = 100d },
            options);
        retry.WasReplayed.Should().BeFalse();
        retry.Matched.Should().BeTrue();
        retry.MatchedRowIds.Should().Equal("standard-tier");
    }

    [Fact]
    public async Task Unified_DecisionExecutorApi_ReplaysWithSameTrace()
    {
        IDecisionExecutor<DecisionTableExecutionRequest> executor = new DecisionTableExecutor();
        DecisionExecutionOptions options = new() { IdempotencyKey = "decision-1" };
        DecisionTableExecutionRequest request = new(CreatePricingTable(), VipInputs());

        DecisionExecutionResult first = await executor.ExecuteAsync(request, options);
        DecisionExecutionResult replay = await executor.ExecuteAsync(request, options);

        first.WasReplayed.Should().BeFalse();
        first.IsSuccess.Should().BeTrue();
        first.Facts.Get<double>("FinalPrice").Should().Be(900d);
        replay.WasReplayed.Should().BeTrue();
        replay.Trace.TraceId.Should().Be(first.Trace.TraceId);
    }

    [Fact]
    public async Task Unified_DecisionExecutorApi_LimitError_IsFailureResultNotCached()
    {
        IDecisionExecutor<DecisionTableExecutionRequest> executor = new DecisionTableExecutor();
        DecisionTableExecutionRequest request = new(CreatePricingTable(), VipInputs());

        DecisionExecutionResult limited = await executor.ExecuteAsync(
            request,
            new DecisionExecutionOptions
            {
                IdempotencyKey = "decision-limited",
                Limits = new RuleExecutionLimits { MaxFacts = 1 }
            });
        limited.IsSuccess.Should().BeFalse();
        limited.Trace.Root.Outcome.Should().Be(TraceOutcome.Error);
        limited.Errors.Should().ContainSingle().Which.Should().Contain("MaxFacts");

        DecisionExecutionResult retry = await executor.ExecuteAsync(
            request, new DecisionExecutionOptions { IdempotencyKey = "decision-limited" });
        retry.IsSuccess.Should().BeTrue();
        retry.WasReplayed.Should().BeFalse();
    }
}
