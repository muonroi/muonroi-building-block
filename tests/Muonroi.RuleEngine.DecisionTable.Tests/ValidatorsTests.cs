using FluentAssertions;
using Muonroi.RuleEngine.Abstractions.Models;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

public sealed class ValidatorsTests
{
    [Fact]
    public void DecisionTableValidator_ReportsAllStructuralExpressionOverlapRedundancyAndGapIssues()
    {
        DecisionTableValidator validator = new();

        // Structural errors: empty name, no input/output columns, duplicate columns, cell count mismatch, invalid input, empty output
        DecisionTableModel invalid = new()
        {
            Name = "",
            HitPolicy = HitPolicy.First,
            InputColumns = [],
            OutputColumns = [],
            Rows =
            [
                new DecisionTableRow
                {
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = "@@@" }],
                    OutputCells = [new DecisionTableCell { Expression = "  " }]
                }
            ]
        };

        ValidationResult r1 = validator.Validate(invalid);
        r1.IsValid.Should().BeFalse();
        r1.Errors.Should().Contain(e => e.Contains("name is required"));
        r1.Errors.Should().Contain(e => e.Contains("At least one input column"));
        r1.Errors.Should().Contain(e => e.Contains("At least one output column"));
        r1.Errors.Should().Contain(e => e.Contains("Input cell count mismatch"));
        r1.Errors.Should().Contain(e => e.Contains("Output cell count mismatch"));
        r1.Errors.Should().Contain(e => e.Contains("Invalid input expression"));
        r1.Errors.Should().Contain(e => e.Contains("Empty output expression"));

        // Duplicate column names + First hit policy redundancy + gap warnings
        DecisionTableModel firstTable = new()
        {
            Name = "FirstPolicyTable",
            HitPolicy = HitPolicy.First,
            InputColumns = [new DecisionTableColumn { Name = "Score", DataType = "number" }],
            OutputColumns = [new DecisionTableColumn { Name = "Score", DataType = "string" }],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = "[1..10]" }],
                    OutputCells = [new DecisionTableCell { Expression = "A" }]
                },
                new DecisionTableRow
                {
                    Id = "r2",
                    Order = 2,
                    InputCells = [new DecisionTableCell { Expression = "[2..5]" }],
                    OutputCells = [new DecisionTableCell { Expression = "B" }]
                },
                new DecisionTableRow
                {
                    Id = "r3",
                    Order = 3,
                    InputCells = [new DecisionTableCell { Expression = "[20..30]" }],
                    OutputCells = [new DecisionTableCell { Expression = "C" }]
                }
            ]
        };

        ValidationResult r2 = validator.Validate(firstTable);
        r2.IsValid.Should().BeFalse();
        r2.Errors.Should().Contain(e => e.Contains("Duplicate column name 'Score'"));
        r2.Warnings.Should().Contain(w => w.Contains("Unreachable row"));
        r2.Warnings.Should().Contain(w => w.Contains("Gap detected"));
    }

    [Fact]
    public void GapDetector_CoversMultiColumnLessThanTwoRangesContiguousAndGappedRanges()
    {
        GapDetector detector = new();

        // Multi-column returns empty
        DecisionTableModel multiCol = new()
        {
            InputColumns = [new DecisionTableColumn { Name = "A" }, new DecisionTableColumn { Name = "B" }]
        };
        detector.Detect(multiCol).Should().BeEmpty();

        // Single range returns empty
        DecisionTableModel oneRange = new()
        {
            InputColumns = [new DecisionTableColumn { Name = "A" }],
            Rows = [new DecisionTableRow { InputCells = [new DecisionTableCell { Expression = "[1..10]" }] }]
        };
        detector.Detect(oneRange).Should().BeEmpty();

        // Contiguous + gapped ranges
        DecisionTableModel gapped = new()
        {
            InputColumns = [new DecisionTableColumn { Name = "A" }],
            Rows =
            [
                new DecisionTableRow { InputCells = [new DecisionTableCell { Expression = "[1..10]" }] },
                new DecisionTableRow { InputCells = [new DecisionTableCell { Expression = "between 10 and 20" }] },
                new DecisionTableRow { InputCells = [new DecisionTableCell { Expression = "[25..30]" }] }
            ]
        };
        IReadOnlyList<string> gaps = detector.Detect(gapped);
        gaps.Should().ContainSingle(g => g.Contains("between 10 and 20") && g.Contains("[25..30]"));
    }

    [Fact]
    public void OverlapAndMultiColumnOverlapDetectors_CoverAllExpressionCombinations()
    {
        OverlapDetector overlapDetector = new();
        MultiColumnOverlapDetector multiDetector = new();

        // Non-unique policy returns empty for MultiColumnOverlapDetector
        DecisionTableModel nonUnique = new() { HitPolicy = HitPolicy.First };
        multiDetector.Detect(nonUnique).Should().BeEmpty();

        // Comprehensive combinations: wildcard, ranges (open/closed/half-bounded), value lists, range vs values (both orders),
        // non-numeric value vs range, out-of-range min/max (inclusive & exclusive), disjoint values, raw equality
        DecisionTableModel table = new()
        {
            HitPolicy = HitPolicy.Unique,
            InputColumns = [new DecisionTableColumn { Name = "X", DataType = "number" }],
            Rows =
            [
                new DecisionTableRow { Id = "w", Order = 1, InputCells = [new DecisionTableCell { Expression = "-" }] },
                new DecisionTableRow { Id = "r1", Order = 2, InputCells = [new DecisionTableCell { Expression = "(10..20)" }] },
                new DecisionTableRow { Id = "v1", Order = 3, InputCells = [new DecisionTableCell { Expression = "= 15" }] },
                new DecisionTableRow { Id = "v2", Order = 4, InputCells = [new DecisionTableCell { Expression = "in (10, 20, abc)" }] },
                new DecisionTableRow { Id = "r2", Order = 5, InputCells = [new DecisionTableCell { Expression = ">= 15" }] },
                new DecisionTableRow { Id = "r3", Order = 6, InputCells = [new DecisionTableCell { Expression = "<= 5" }] },
                new DecisionTableRow { Id = "v3", Order = 7, InputCells = [new DecisionTableCell { Expression = "in (15, 30)" }] },
                new DecisionTableRow { Id = "ne", Order = 8, InputCells = [new DecisionTableCell { Expression = "!= 1" }] },
                new DecisionTableRow { Id = "lt", Order = 9, InputCells = [new DecisionTableCell { Expression = "< 10" }] },
                new DecisionTableRow { Id = "gt", Order = 10, InputCells = [new DecisionTableCell { Expression = "> 20" }] }
            ]
        };

        IReadOnlyList<string> overlaps = overlapDetector.Detect(table);
        overlaps.Should().NotBeEmpty();

        IReadOnlyList<ConflictReport> conflicts = multiDetector.Detect(table);
        conflicts.Should().NotBeEmpty();
        conflicts.Should().Contain(c => c.Row1Index == 1 && c.Description.Contains("overlap on X"));

        // Table with zero input columns hits "all input columns" branch
        DecisionTableModel zeroCols = new()
        {
            HitPolicy = HitPolicy.Unique,
            InputColumns = [],
            Rows =
            [
                new DecisionTableRow { Id = "a", Order = 1 },
                new DecisionTableRow { Id = "b", Order = 2 }
            ]
        };
        multiDetector.Detect(zeroCols).Should().ContainSingle(c => c.Description.Contains("all input columns"));

        // Disjoint rows should produce zero overlaps
        DecisionTableModel disjoint = new()
        {
            HitPolicy = HitPolicy.Unique,
            InputColumns =
            [
                new DecisionTableColumn { Name = "A" },
                new DecisionTableColumn { Name = "B" }
            ],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "d1", Order = 1,
                    InputCells = [new DecisionTableCell { Expression = "in (X, Y)" }, new DecisionTableCell { Expression = "[1..5]" }]
                },
                new DecisionTableRow
                {
                    Id = "d2", Order = 2,
                    InputCells = [new DecisionTableCell { Expression = "in (Z)" }, new DecisionTableCell { Expression = "[10..20]" }]
                }
            ]
        };
        overlapDetector.Detect(disjoint).Should().BeEmpty();
        multiDetector.Detect(disjoint).Should().BeEmpty();
    }

    [Fact]
    public void RedundancyDetector_CoversAllContainmentBranches()
    {
        RedundancyDetector detector = new();

        // Non-First policy returns empty
        detector.Detect(new DecisionTableModel { HitPolicy = HitPolicy.Unique }).Should().BeEmpty();

        DecisionTableModel table = new()
        {
            HitPolicy = HitPolicy.First,
            InputColumns = [new DecisionTableColumn { Name = "X" }],
            Rows =
            [
                // Range covering subrange and value
                new DecisionTableRow { Id = "r_range", Order = 1, InputCells = [new DecisionTableCell { Expression = "[10..20]" }] },
                new DecisionTableRow { Id = "r_subrange", Order = 2, InputCells = [new DecisionTableCell { Expression = "[12..18]" }] },
                new DecisionTableRow { Id = "r_val_in", Order = 3, InputCells = [new DecisionTableCell { Expression = "= 15" }] },
                new DecisionTableRow { Id = "r_val_out", Order = 4, InputCells = [new DecisionTableCell { Expression = "= 5" }] },
                new DecisionTableRow { Id = "r_val_nonnum", Order = 5, InputCells = [new DecisionTableCell { Expression = "abc" }] },
                new DecisionTableRow { Id = "r_open", Order = 6, InputCells = [new DecisionTableCell { Expression = "(0..10)" }] },
                new DecisionTableRow { Id = "r_open_edge", Order = 7, InputCells = [new DecisionTableCell { Expression = "= 0" }] },
                new DecisionTableRow { Id = "r_open_hi", Order = 8, InputCells = [new DecisionTableCell { Expression = "= 10" }] },
                new DecisionTableRow { Id = "r_ge", Order = 9, InputCells = [new DecisionTableCell { Expression = ">= 100" }] },
                new DecisionTableRow { Id = "r_ge_val", Order = 10, InputCells = [new DecisionTableCell { Expression = "= 150" }] },
                new DecisionTableRow { Id = "r_list", Order = 11, InputCells = [new DecisionTableCell { Expression = "in (A, B, C)" }] },
                new DecisionTableRow { Id = "r_sublist", Order = 12, InputCells = [new DecisionTableCell { Expression = "in (A, B)" }] },
                new DecisionTableRow { Id = "r_wild", Order = 13, InputCells = [new DecisionTableCell { Expression = "-" }] },
                new DecisionTableRow { Id = "r_after_wild", Order = 14, InputCells = [new DecisionTableCell { Expression = "Z" }] }
            ]
        };

        IReadOnlyList<RedundancyReport> reports = detector.Detect(table);
        reports.Should().Contain(r => r.RowIndex == 2 && r.Description.Contains("r_subrange"));
        reports.Should().Contain(r => r.RowIndex == 3 && r.Description.Contains("r_val_in"));
        reports.Should().Contain(r => r.RowIndex == 10 && r.Description.Contains("r_ge_val"));
        reports.Should().Contain(r => r.RowIndex == 12 && r.Description.Contains("r_sublist"));
        reports.Should().Contain(r => r.RowIndex == 14 && r.Description.Contains("r_after_wild"));
    }

    [Fact]
    public void RuleLinter_CoversAllErrorWarningAndFileBranches()
    {
        // Invalid JSON
        RuleLinter.Lint("{bad json").Should().ContainSingle(m => m.Code == "LINT_INVALID_JSON" && m.Severity == LintSeverity.Error);

        // Non-object root
        RuleLinter.Lint("[]").Should().ContainSingle(m => m.Code == "LINT_INVALID_TYPE");

        // Missing rules array
        RuleLinter.Lint("{}").Should().ContainSingle(m => m.Code == "LINT_MISSING_FIELD" && m.Message == "rules");

        // Comprehensive rule issues + overlap warning (FIRST and UNIQUE)
        string json = """
            {
              "hitPolicy": "UNIQUE",
              "rules": [
                123,
                { "outputs": {} },
                { "id": "r1", "outputs": { "x": 1 }, "range": { "min": 1, "max": 10 } },
                { "id": "r1", "outputs": { "x": 2 }, "range": { "min": 5, "max": 15 } },
                { "id": "r2", "outputs": { "x": 3 }, "range": { "min": 1 } },
                { "id": "r3", "outputs": { "x": 4 }, "range": { "min": 20, "max": 30 } }
              ]
            }
            """;

        List<LintMessage> messages = [.. RuleLinter.Lint(json)];
        messages.Should().Contain(m => m.Code == "LINT_INVALID_TYPE" && m.Message == "rule must be object");
        messages.Should().Contain(m => m.Code == "LINT_MISSING_FIELD" && m.Message == "id");
        messages.Should().Contain(m => m.Code == "LINT_MISSING_OUTPUT" && m.Message == "<unknown>");
        messages.Should().Contain(m => m.Code == "LINT_DUPLICATE_ID" && m.Message == "r1");
        messages.Should().Contain(m => m.Code == "LINT_INVALID_TYPE" && m.Message == "range.min/max");
        messages.Should().Contain(m => m.Code == "LINT_OVERLAP_RANGE" && m.Severity == LintSeverity.Warning);

        // Also test FIRST hitPolicy overlap and COLLECT (no overlap warning)
        RuleLinter.Lint("""{"hitPolicy":"FIRST","rules":[{"id":"a","outputs":{"x":1},"range":{"min":1,"max":5}},{"id":"b","outputs":{"x":2},"range":{"min":5,"max":10}}]}""")
            .Should().ContainSingle(m => m.Code == "LINT_OVERLAP_RANGE");
        RuleLinter.Lint("""{"hitPolicy":"COLLECT","rules":[{"id":"a","outputs":{"x":1},"range":{"min":1,"max":5}},{"id":"b","outputs":{"x":2},"range":{"min":5,"max":10}}]}""")
            .Should().BeEmpty();

        // LintFile overload
        string tempFile = Path.Combine(Path.GetTempPath(), $"lint-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempFile, """{"hitPolicy":"FIRST","rules":[{"id":"a","outputs":{"ok":true}}]}""");
            RuleLinter.LintFile(tempFile).Should().BeEmpty();
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
