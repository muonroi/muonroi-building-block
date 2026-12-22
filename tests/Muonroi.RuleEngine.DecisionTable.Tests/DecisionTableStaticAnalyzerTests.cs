using FluentAssertions;
using Muonroi.RuleEngine.DecisionTable.Analysis;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

public sealed class DecisionTableStaticAnalyzerTests
{
    private readonly DecisionTableStaticAnalyzer _analyzer = new();

    private static DecisionTableModel Table(
        HitPolicy policy,
        (string Input, string Output)[] rows,
        string inputName = "subtotal",
        string inputType = "number") => new()
    {
        Name = "test",
        HitPolicy = policy,
        InputColumns = [new DecisionTableColumn { Id = "in1", Name = inputName, DataType = inputType }],
        OutputColumns = [new DecisionTableColumn { Id = "out1", Name = "discount", DataType = "number" }],
        Rows = rows.Select((r, i) => new DecisionTableRow
        {
            Id = $"r{i + 1}",
            Order = i + 1,
            InputCells = [new DecisionTableCell { ColumnId = "in1", Expression = r.Input }],
            OutputCells = [new DecisionTableCell { ColumnId = "out1", Expression = r.Output }]
        }).ToList()
    };

    [Fact]
    public void SameConditionDifferentOutput_IsBlockingConflict()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [(">= 500000", "10"), (">= 500000", "15")]));

        report.HasBlockingConflicts.Should().BeTrue();
        RuleStaticAnalysisFinding finding = report.Findings.Should()
            .ContainSingle(f => f.Code == RuleStaticAnalysisCodes.ConflictingOutputs).Subject;
        finding.Severity.Should().Be(RuleStaticAnalysisSeverity.Error);
        finding.RowPositions.Should().Equal(1, 2);
        finding.RowIds.Should().Equal("r1", "r2");
        finding.Suggestion.Should().NotBeNullOrWhiteSpace();
        finding.Location.Should().Contain("1");
    }

    [Fact]
    public void OverlappingThresholds_FirstPolicy_WarnsLaterRowLosesOverlap()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [("[0..1000000]", "5"), ("[500000..2000000]", "10")]));

        report.HasBlockingConflicts.Should().BeFalse();
        RuleStaticAnalysisFinding finding = report.Findings.Should()
            .ContainSingle(f => f.Code == RuleStaticAnalysisCodes.OverlappingRules).Subject;
        finding.Severity.Should().Be(RuleStaticAnalysisSeverity.Warning);
        finding.Detail.Should().Contain("[500000, 1000000]");
    }

    [Fact]
    public void OverlappingThresholds_UniquePolicy_IsBlocking()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.Unique,
            [("[0..100]", "5"), ("[50..150]", "5")]));

        report.Findings.Should().ContainSingle(f =>
            f.Code == RuleStaticAnalysisCodes.OverlapViolatesHitPolicy &&
            f.Severity == RuleStaticAnalysisSeverity.Error);
    }

    [Fact]
    public void OverlappingThresholds_AnyPolicy_SameOutputIsFine_DifferentOutputBlocks()
    {
        _analyzer.Analyze(Table(HitPolicy.Any, [("[0..100]", "5"), ("[50..150]", "5")]))
            .Findings.Should().NotContain(f => f.Severity == RuleStaticAnalysisSeverity.Error);

        _analyzer.Analyze(Table(HitPolicy.Any, [("[0..100]", "5"), ("[50..150]", "9")]))
            .HasBlockingConflicts.Should().BeTrue();
    }

    [Fact]
    public void OverlappingThresholds_CollectPolicy_IsInfoStackingNotBlocking()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.Collect,
            [(">= 500000", "5"), (">= 1000000", "10")]));

        report.HasBlockingConflicts.Should().BeFalse();
        report.Findings.Should().ContainSingle(f =>
            f.Code == RuleStaticAnalysisCodes.OverlappingStacking &&
            f.Severity == RuleStaticAnalysisSeverity.Info);
    }

    [Fact]
    public void ShadowedRow_FirstPolicy_IsUnreachable()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [(">= 100000", "5"), (">= 500000", "10")]));

        RuleStaticAnalysisFinding finding = report.Findings.Should()
            .ContainSingle(f => f.Code == RuleStaticAnalysisCodes.UnreachableRule).Subject;
        finding.RowPositions.Should().Contain(2);
        // The shadowed pair is not also reported as a plain overlap.
        report.Findings.Should().NotContain(f => f.Code == RuleStaticAnalysisCodes.OverlappingRules);
    }

    [Fact]
    public void ShadowedByUnionOfEarlierRows_IsUnreachable()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [("[0..500]", "5"), ("(500..1000]", "7"), ("[0..1000]", "10")]));

        report.Findings.Should().ContainSingle(f =>
            f.Code == RuleStaticAnalysisCodes.UnreachableRule &&
            f.RowPositions.Contains(3));
    }

    [Fact]
    public void WildcardFirstRow_ShadowsEverythingAfterIt()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [("-", "5"), ("'vip'", "10")], inputName: "tier", inputType: "string"));

        report.Findings.Should().Contain(f => f.Code == RuleStaticAnalysisCodes.UnreachableRule);
    }

    [Fact]
    public void UnsatisfiableRange_IsReported()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [("[1000..100]", "5"), ("[0..100]", "3")]));

        RuleStaticAnalysisFinding finding = report.Findings.Should()
            .ContainSingle(f => f.Code == RuleStaticAnalysisCodes.UnsatisfiableCondition).Subject;
        finding.RowPositions.Should().Equal(1);
        finding.ColumnName.Should().Be("subtotal");
    }

    [Fact]
    public void UnsatisfiableCombinedConditions_Ruleset_IsReported()
    {
        RuleStaticAnalysisReport report = _analyzer.AnalyzeRuleset(
        [
            new StaticRule("a", 1,
                [new StaticRuleCondition("subtotal", ">= 500000"),
                 new StaticRuleCondition("subtotal", "< 100000")],
                new Dictionary<string, string> { ["discount"] = "10" })
        ]);

        report.Findings.Should().ContainSingle(f =>
            f.Code == RuleStaticAnalysisCodes.UnsatisfiableCondition);
    }

    [Fact]
    public void NumericGap_BetweenThresholds_IsReportedWithInterval()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [("[0..500000)", "5"), ("[1000000..2000000]", "10")]));

        RuleStaticAnalysisFinding finding = report.Findings.Should()
            .ContainSingle(f => f.Code == RuleStaticAnalysisCodes.NumericGap).Subject;
        finding.ColumnName.Should().Be("subtotal");
        finding.Detail.Should().Be("[500000, 1000000)");
        finding.Severity.Should().Be(RuleStaticAnalysisSeverity.Warning);
    }

    [Fact]
    public void NumericGap_PointGapFromExclusiveBounds_IsReported()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [("[0..100)", "5"), ("(100..200]", "10")]));

        report.Findings.Should().ContainSingle(f =>
            f.Code == RuleStaticAnalysisCodes.NumericGap && f.Detail == "[100, 100]");
    }

    [Fact]
    public void NumericGap_WithExpectedDomain_ReportsLeadingAndTrailingGaps()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(
            Table(HitPolicy.First, [("[100..200]", "5")]),
            new RuleStaticAnalysisOptions
            {
                NumericDomains = new Dictionary<string, NumericDomain>
                {
                    ["subtotal"] = new(0, 1000)
                }
            });

        report.Findings.Where(f => f.Code == RuleStaticAnalysisCodes.NumericGap)
            .Select(f => f.Detail).Should().Equal("[0, 100)", "(200, 1000]");
    }

    [Fact]
    public void ContiguousThresholds_HaveNoGapAndNoOverlap()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [("[0..500000)", "5"), ("[500000..1000000)", "10"), (">= 1000000", "15")]));

        report.IsClean.Should().BeTrue();
    }

    [Fact]
    public void DuplicateRows_AreReportedOnce()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.First,
            [(">= 500000", "10"), (">= 500000.0", "10"), ("< 500000", "0")]));

        RuleStaticAnalysisFinding finding = report.Findings.Should()
            .ContainSingle(f => f.Code == RuleStaticAnalysisCodes.DuplicateRow).Subject;
        finding.RowPositions.Should().Equal(1, 2);
        report.HasBlockingConflicts.Should().BeFalse();
    }

    [Fact]
    public void DisabledRows_AreIgnoredByDefault()
    {
        DecisionTableModel table = Table(HitPolicy.First,
            [(">= 500000", "10"), (">= 500000", "15")]);
        table.Rows[1].IsEnabled = false;

        _analyzer.Analyze(table).IsClean.Should().BeTrue();
        _analyzer.Analyze(table, new RuleStaticAnalysisOptions { IncludeDisabledRows = true })
            .HasBlockingConflicts.Should().BeTrue();
    }

    [Fact]
    public void MultiColumnOverlap_RequiresEveryColumnToOverlap()
    {
        DecisionTableModel table = new()
        {
            Name = "multi",
            HitPolicy = HitPolicy.Unique,
            InputColumns =
            [
                new DecisionTableColumn { Id = "in1", Name = "subtotal", DataType = "number" },
                new DecisionTableColumn { Id = "in2", Name = "tier", DataType = "string" }
            ],
            OutputColumns = [new DecisionTableColumn { Id = "out1", Name = "discount" }],
            Rows =
            [
                Row("r1", 1, ">= 500000", "'vip'", "10"),
                Row("r2", 2, ">= 1000000", "'gold'", "15"),
                Row("r3", 3, ">= 1000000", "('vip', 'gold')", "20")
            ]
        };

        RuleStaticAnalysisReport report = _analyzer.Analyze(table);

        // r1×r3 overlap (vip + subtotal), r2×r3 overlap (gold + subtotal),
        // r1×r2 do not (different tiers).
        report.Findings.Where(f => f.Code == RuleStaticAnalysisCodes.OverlapViolatesHitPolicy)
            .Select(f => string.Join(",", f.RowPositions))
            .Should().BeEquivalentTo(["1,3", "2,3"]);
    }

    private static DecisionTableRow Row(
        string id, int order, string subtotal, string tier, string output) => new()
    {
        Id = id,
        Order = order,
        InputCells =
        [
            new DecisionTableCell { ColumnId = "in1", Expression = subtotal },
            new DecisionTableCell { ColumnId = "in2", Expression = tier }
        ],
        OutputCells = [new DecisionTableCell { ColumnId = "out1", Expression = output }]
    };

    [Fact]
    public void Ruleset_PromotionsStackingAndDuplicate()
    {
        StaticRule Promo(string id, int order, string min, string discount) => new(
            id, order,
            [new StaticRuleCondition("subtotal", $">= {min}")],
            new Dictionary<string, string> { ["discount"] = discount });

        RuleStaticAnalysisReport report = _analyzer.AnalyzeRuleset(
            [Promo("a", 1, "500000", "10"), Promo("b", 2, "500000", "10"),
             Promo("c", 3, "1000000", "5")],
            HitPolicy.Collect);

        report.Findings.Should().Contain(f => f.Code == RuleStaticAnalysisCodes.DuplicateRow);
        report.Findings.Should().Contain(f => f.Code == RuleStaticAnalysisCodes.OverlappingStacking);
        report.HasBlockingConflicts.Should().BeFalse();
    }

    [Fact]
    public void OpaqueFeelExpressions_AreNotInventedAsOverlaps()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.Unique,
            [("subtotal * 2 > 100", "5"), ("subtotal + tax > 100", "9")]));

        report.IsClean.Should().BeTrue();
    }

    [Fact]
    public void NotEqualCondition_OverlapsEverythingExceptThatValue()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.Unique,
            [("!= 100", "5"), ("= 200", "9"), ("= 100", "1")]));

        // != 100 overlaps = 200 but not = 100.
        report.Findings.Where(f => f.Code == RuleStaticAnalysisCodes.OverlapViolatesHitPolicy)
            .Should().ContainSingle()
            .Which.RowPositions.Should().Equal(1, 2);
    }

    [Fact]
    public void SameConditionDifferentOutput_CollectPolicy_StacksInsteadOfBlocking()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.CollectSum,
            [(">= 500000", "10"), (">= 500000", "5")]));

        report.HasBlockingConflicts.Should().BeFalse();
        report.Findings.Should().ContainSingle(f =>
            f.Code == RuleStaticAnalysisCodes.OverlappingStacking);
    }

    [Fact]
    public void DuplicateRows_UniquePolicy_Block()
    {
        RuleStaticAnalysisReport report = _analyzer.Analyze(Table(HitPolicy.Unique,
            [("'vip'", "10"), ("'vip'", "10")], inputName: "tier", inputType: "string"));

        report.HasBlockingConflicts.Should().BeTrue();
        report.Findings.Should().ContainSingle(f =>
            f.Code == RuleStaticAnalysisCodes.DuplicateRow &&
            f.Severity == RuleStaticAnalysisSeverity.Error);
    }

    [Fact]
    public void EmptyTable_IsClean()
    {
        _analyzer.Analyze(Table(HitPolicy.First, [])).IsClean.Should().BeTrue();
    }
}
