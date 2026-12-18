using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.DecisionTable.Feel;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

public sealed class DecisionTableExecutionAndDiffTests
{
    private static DecisionTableModel CreateSampleTable(HitPolicy hitPolicy = HitPolicy.First)
    {
        DecisionTableColumn colAge = new() { Id = "c_age", Name = "Age", Label = "Age", DataType = "number" };
        DecisionTableColumn colTier = new() { Id = "c_tier", Name = "Tier", Label = "Tier", DataType = "string" };
        DecisionTableColumn colDisc = new() { Id = "c_disc", Name = "Discount", Label = "Discount", DataType = "number" };
        DecisionTableColumn colFlag = new() { Id = "c_flag", Name = "Approved", Label = "Approved", DataType = "boolean" };
        DecisionTableColumn colNote = new() { Id = "c_note", Name = "Note", Label = "Note", DataType = "string" };

        return new DecisionTableModel
        {
            Id = "dt-1",
            Name = "DiscountRules",
            HitPolicy = hitPolicy,
            InputColumns = [colAge, colTier],
            OutputColumns = [colDisc, colFlag, colNote],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 2,
                    IsEnabled = true,
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = colAge.Id, Expression = ">= 18" },
                        new DecisionTableCell { ColumnId = colTier.Id, Expression = "-" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = colDisc.Id, Expression = "'10'" },
                        new DecisionTableCell { ColumnId = colFlag.Id, Expression = "'true'" },
                        new DecisionTableCell { ColumnId = colNote.Id, Expression = "''" }
                    ]
                },
                new DecisionTableRow
                {
                    Id = "r2",
                    Order = 1,
                    IsEnabled = true,
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = colAge.Id, Expression = ">= 21" },
                        new DecisionTableCell { ColumnId = colTier.Id, Expression = "'VIP'" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = colDisc.Id, Expression = "Age * 0.5" },
                        new DecisionTableCell { ColumnId = colFlag.Id, Expression = "true" },
                        new DecisionTableCell { ColumnId = colNote.Id, Expression = "'vip-ok'" }
                    ]
                },
                new DecisionTableRow
                {
                    Id = "r3",
                    Order = 3,
                    IsEnabled = false,
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = colAge.Id, Expression = "-" },
                        new DecisionTableCell { ColumnId = colTier.Id, Expression = "-" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = colDisc.Id, Expression = "0" },
                        new DecisionTableCell { ColumnId = colFlag.Id, Expression = "false" },
                        new DecisionTableCell { ColumnId = colNote.Id, Expression = "'disabled'" }
                    ]
                }
            ]
        };
    }

    [Fact]
    public async Task ExecuteAsync_NullArgumentsOrCancelled_Throws()
    {
        DecisionTableExecutor executor = new();
        DecisionTableModel table = CreateSampleTable();

        await Assert.ThrowsAsync<MArgumentException>(() =>
            executor.ExecuteAsync(null!, new Dictionary<string, object?>()));
        await Assert.ThrowsAsync<MArgumentException>(() =>
            executor.ExecuteAsync(table, null!));

        using CancellationTokenSource cts = new();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            executor.ExecuteAsync(table, new Dictionary<string, object?>(), cts.Token));
    }

    [Theory]
    [InlineData(HitPolicy.First, 1, "r2")]
    [InlineData(HitPolicy.Collect, 2, "r2")]
    [InlineData(HitPolicy.Priority, 1, "r2")]
    [InlineData(HitPolicy.OutputOrder, 1, "r2")]
    public async Task ExecuteAsync_HitPolicies_SelectExpectedRowsAndOutputs(
        HitPolicy hitPolicy, int expectedCount, string expectedFirstRowId)
    {
        DecisionTableExecutor executor = new();
        DecisionTableModel table = CreateSampleTable(hitPolicy);
        Dictionary<string, object?> facts = new()
        {
            ["Age"] = 30,
            ["Tier"] = "VIP",
            ["OptionalNull"] = null
        };

        DecisionTableExecutionResult result = await executor.ExecuteAsync(table, facts);

        result.Matched.Should().BeTrue();
        result.HitPolicy.Should().Be(hitPolicy);
        result.EvaluationTime.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
        result.MatchedRowIds.Should().HaveCount(expectedCount);
        result.MatchedRowIds[0].Should().Be(expectedFirstRowId);
        result.Outputs.Should().HaveCount(expectedCount);
        result.Outputs[0].RowId.Should().Be(expectedFirstRowId);
        result.Outputs[0].Outputs["Discount"].Should().Be(15d);
        result.Outputs[0].Outputs["Approved"].Should().Be(true);
        result.Outputs[0].Outputs["Note"].Should().Be("vip-ok");
    }

    [Fact]
    public async Task ExecuteAsync_UniquePolicy_SingleMatchSucceeds_MultipleMatchesThrows()
    {
        DecisionTableExecutor executor = new();
        DecisionTableModel table = CreateSampleTable(HitPolicy.Unique);

        // Single match (Age=19, Tier=BASIC -> only r1 matches)
        DecisionTableExecutionResult single = await executor.ExecuteAsync(table, new Dictionary<string, object?>
        {
            ["Age"] = 19,
            ["Tier"] = "BASIC"
        });
        single.Matched.Should().BeTrue();
        single.MatchedRowIds.Should().Equal("r1");
        single.Outputs[0].Outputs["Discount"].Should().Be(10d);
        single.Outputs[0].Outputs["Approved"].Should().Be(true);

        // Multiple matches (Age=30, Tier=VIP -> both r2 and r1 match)
        await Assert.ThrowsAnyAsync<Exception>(() =>
            executor.ExecuteAsync(table, new Dictionary<string, object?>
            {
                ["Age"] = 30,
                ["Tier"] = "VIP"
            }));
    }

    [Fact]
    public async Task ExecuteAsync_NoMatch_And_OutputCoercionEdgeCases()
    {
        DecisionTableExecutor executor = new();
        DecisionTableModel table = CreateSampleTable(HitPolicy.First);

        DecisionTableExecutionResult noMatch = await executor.ExecuteAsync(table, new Dictionary<string, object?>
        {
            ["Age"] = 10,
            ["Tier"] = "BASIC"
        });
        noMatch.Matched.Should().BeFalse();
        noMatch.MatchedRowIds.Should().BeEmpty();
        noMatch.Outputs.Should().BeEmpty();

        // Test output evaluation edge cases: empty output, non-coercible number/bool, fallback raw literal, null datatype
        DecisionTableModel coerceTable = new()
        {
            Name = "CoerceTest",
            HitPolicy = HitPolicy.First,
            InputColumns = [new DecisionTableColumn { Name = "X", DataType = "string" }],
            OutputColumns =
            [
                new DecisionTableColumn { Name = "Empty", DataType = "string" },
                new DecisionTableColumn { Name = "BadNum", DataType = "numeric" },
                new DecisionTableColumn { Name = "BadBool", DataType = "bool" },
                new DecisionTableColumn { Name = "Fallback", DataType = "" },
                new DecisionTableColumn { Name = "RawNull", DataType = "string" }
            ],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = "-" }],
                    OutputCells =
                    [
                        new DecisionTableCell { Expression = "   " },
                        new DecisionTableCell { Expression = "'not-a-num'" },
                        new DecisionTableCell { Expression = "'not-a-bool'" },
                        new DecisionTableCell { Expression = "@raw" },
                        new DecisionTableCell { Expression = "null" }
                    ]
                }
            ]
        };

        DecisionTableExecutionResult res = await executor.ExecuteAsync(coerceTable, new Dictionary<string, object?> { ["X"] = "a" });
        res.Matched.Should().BeTrue();
        res.Outputs[0].Outputs["Empty"].Should().BeNull();
        res.Outputs[0].Outputs["BadNum"].Should().Be("not-a-num");
        res.Outputs[0].Outputs["BadBool"].Should().Be("not-a-bool");
        res.Outputs[0].Outputs["Fallback"].Should().Be("@raw");
    }

    [Fact]
    public void Differ_Compute_DetectsColumnAndRowChangesAndUnchangedTables()
    {
        DecisionTableDiffer differ = new();

        Assert.Throws<MArgumentException>(() => differ.Compute(null!, new DecisionTableModel()));
        Assert.Throws<MArgumentException>(() => differ.Compute(new DecisionTableModel(), null!));

        DecisionTableModel from = new()
        {
            Version = 1,
            InputColumns =
            [
                new DecisionTableColumn { Name = "Age", Label = "Age", DataType = "number" },
                new DecisionTableColumn { Name = "RemovedCol", Label = "Old", DataType = "string" }
            ],
            OutputColumns =
            [
                new DecisionTableColumn { Name = "Grade", Label = "Grade", DataType = "string" }
            ],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r-same",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = ">= 18" }, new DecisionTableCell { Expression = "A" }],
                    OutputCells = [new DecisionTableCell { Expression = "Pass" }]
                },
                new DecisionTableRow
                {
                    Id = "r-removed",
                    Order = 2,
                    InputCells = [new DecisionTableCell { Expression = "< 18" }, new DecisionTableCell { Expression = "B" }],
                    OutputCells = [new DecisionTableCell { Expression = "Fail" }]
                },
                new DecisionTableRow
                {
                    Id = "r-mod",
                    Order = 3,
                    InputCells = [new DecisionTableCell { Expression = ">= 60" }, new DecisionTableCell { Expression = "C" }],
                    OutputCells = [new DecisionTableCell { Expression = "Senior" }]
                }
            ]
        };

        // Unchanged diff
        DecisionTableDiff noDiff = differ.Compute(from, from);
        noDiff.HasChanges.Should().BeFalse();
        noDiff.FromVersion.Should().Be(1);
        noDiff.ToVersion.Should().Be(1);
        noDiff.ColumnChanges.Should().BeEmpty();
        noDiff.RowDiffs.Should().BeEmpty();

        DecisionTableModel to = new()
        {
            Version = 2,
            InputColumns =
            [
                new DecisionTableColumn { Name = "Age", Label = "Customer Age", DataType = "number" },
                new DecisionTableColumn { Name = "AddedCol", Label = "New", DataType = "boolean" }
            ],
            OutputColumns =
            [
                new DecisionTableColumn { Name = "Grade", Label = "Grade", DataType = "number" }
            ],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r-same",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = ">= 18" }, new DecisionTableCell { Expression = "true" }],
                    OutputCells = [new DecisionTableCell { Expression = "Pass" }]
                },
                new DecisionTableRow
                {
                    Id = "r-mod",
                    Order = 3,
                    InputCells = [new DecisionTableCell { Expression = ">= 65" }, new DecisionTableCell { Expression = "false" }],
                    OutputCells = [new DecisionTableCell { Expression = "Elder" }]
                },
                new DecisionTableRow
                {
                    Id = "r-added",
                    Order = 4,
                    InputCells = [new DecisionTableCell { Expression = "< 10" }, new DecisionTableCell { Expression = "false" }],
                    OutputCells = [new DecisionTableCell { Expression = "Child" }]
                }
            ]
        };

        DecisionTableDiff diff = differ.Compute(from, to);

        diff.HasChanges.Should().BeTrue();
        diff.FromVersion.Should().Be(1);
        diff.ToVersion.Should().Be(2);

        diff.ColumnChanges.Should().ContainSingle(c => c.Kind == DiffKind.Added && c.ColumnName == "AddedCol" && c.NewLabel == "New");
        diff.ColumnChanges.Should().ContainSingle(c => c.Kind == DiffKind.Removed && c.ColumnName == "RemovedCol" && c.OldLabel == "Old");
        diff.ColumnChanges.Should().ContainSingle(c => c.Kind == DiffKind.Modified && c.ColumnName == "Age" && c.OldLabel == "Age" && c.NewLabel == "Customer Age");
        diff.ColumnChanges.Should().ContainSingle(c => c.Kind == DiffKind.Modified && c.ColumnName == "Grade");

        diff.RowDiffs.Should().ContainSingle(r => r.Kind == DiffKind.Removed && r.RowId == "r-removed" && r.RowOrder == 2);
        diff.RowDiffs.Should().ContainSingle(r => r.Kind == DiffKind.Added && r.RowId == "r-added" && r.RowOrder == 4);
        RowDiff modRow = diff.RowDiffs.Single(r => r.Kind == DiffKind.Modified && r.RowId == "r-mod");
        modRow.CellDiffs.Should().Contain(c => c.ColumnName == "Age" && c.OldValue == ">= 60" && c.NewValue == ">= 65");
        modRow.CellDiffs.Should().Contain(c => c.ColumnName == "Grade" && c.OldValue == "Senior" && c.NewValue == "Elder");
    }

    [Fact]
    public void ServiceCollectionExtensions_RegistersInMemoryPostgresAndSqlServerConfigurations()
    {
        // Default (InMemory)
        ServiceCollection inMemServices = new();
        inMemServices.AddDecisionTableEngine();
        using ServiceProvider inMemSp = inMemServices.BuildServiceProvider();

        inMemSp.GetRequiredService<IDecisionTableStore>().Should().BeOfType<InMemoryDecisionTableStore>();
        inMemSp.GetRequiredService<IDecisionTableExecutor>().Should().BeOfType<DecisionTableExecutor>();
        inMemSp.GetRequiredService<IFeelCellEvaluator>().Should().NotBeNull();
        inMemSp.GetRequiredService<DecisionTableValidator>().Should().NotBeNull();
        inMemSp.GetRequiredService<DecisionTableDiffer>().Should().NotBeNull();
        inMemSp.GetRequiredService<IDecisionTableConverter>().Should().BeOfType<DecisionTableToJsonConverter>();
        inMemSp.GetRequiredService<IOptions<DecisionTableEngineOptions>>().Value.Schema.Should().Be("dbo");
        inMemSp.GetRequiredService<IOptions<DecisionTableEngineOptions>>().Value.AutoMigrateDatabase.Should().BeTrue();

        // Postgres registration branch
        ServiceCollection pgServices = new();
        pgServices.AddDecisionTableEngine(opt =>
        {
            opt.PostgresConnectionString = "Host=localhost;Database=test";
            opt.Schema = "rules";
            opt.AutoMigrateDatabase = false;
        });
        pgServices.Should().Contain(d => d.ServiceType == typeof(IHostedService));
        pgServices.Should().Contain(d => d.ServiceType == typeof(IDecisionTableStore) && d.Lifetime == ServiceLifetime.Scoped);

        // SqlServer registration branch
        ServiceCollection sqlServices = new();
        sqlServices.AddDecisionTableEngine(opt =>
        {
            opt.SqlServerConnectionString = "Server=localhost;Database=test";
        });
        sqlServices.Should().Contain(d => d.ServiceType == typeof(IHostedService));
        sqlServices.Should().Contain(d => d.ServiceType == typeof(IDecisionTableStore) && d.Lifetime == ServiceLifetime.Scoped);
    }
}
