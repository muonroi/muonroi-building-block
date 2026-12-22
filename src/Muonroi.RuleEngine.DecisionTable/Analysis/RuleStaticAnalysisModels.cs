namespace Muonroi.RuleEngine.DecisionTable.Analysis;

/// <summary>
/// Severity of a static-analysis finding. <see cref="Error"/> is the only
/// blocking level: it means the ruleset can produce two different results
/// for the same input (or no result is well-defined), so a host should
/// refuse to publish until it is fixed. Warnings and infos never block.
/// </summary>
public enum RuleStaticAnalysisSeverity
{
    /// <summary>Informational, e.g. intentional stacking under COLLECT.</summary>
    Info,

    /// <summary>Probably a mistake, but publishing is still allowed.</summary>
    Warning,

    /// <summary>Severe conflict; publishing should be blocked.</summary>
    Error
}

/// <summary>Stable machine-readable codes for static-analysis findings.</summary>
public static class RuleStaticAnalysisCodes
{
    /// <summary>Same conditions, different outputs.</summary>
    public const string ConflictingOutputs = "CONFLICTING_OUTPUTS";

    /// <summary>Rows can match the same input with different outputs.</summary>
    public const string OverlappingRules = "OVERLAPPING_RULES";

    /// <summary>Overlap that violates UNIQUE/ANY hit-policy semantics.</summary>
    public const string OverlapViolatesHitPolicy = "OVERLAP_VIOLATES_HIT_POLICY";

    /// <summary>Overlap that is expected because matches stack (COLLECT).</summary>
    public const string OverlappingStacking = "OVERLAPPING_STACKING";

    /// <summary>A row can never win because an earlier row covers it.</summary>
    public const string UnreachableRule = "UNREACHABLE_RULE";

    /// <summary>A condition can never be satisfied.</summary>
    public const string UnsatisfiableCondition = "UNSATISFIABLE_CONDITION";

    /// <summary>A numeric interval no row covers.</summary>
    public const string NumericGap = "NUMERIC_GAP";

    /// <summary>Two rows are exact duplicates (conditions and outputs).</summary>
    public const string DuplicateRow = "DUPLICATE_ROW";
}

/// <summary>
/// One structured static-analysis finding: what is wrong, where, and how
/// to fix it. Messages are English (core library surface); hosts localize
/// by <see cref="Code"/> for end users.
/// </summary>
/// <param name="Code">Stable code from <see cref="RuleStaticAnalysisCodes"/>.</param>
/// <param name="Severity">Blocking only when Error.</param>
/// <param name="Message">Human-readable description of the problem.</param>
/// <param name="Suggestion">Concrete fix the author can apply.</param>
/// <param name="RowIds">Ids of the rows/rules involved (may be empty for gaps).</param>
/// <param name="RowPositions">1-based positions in evaluation order.</param>
/// <param name="ColumnName">Input column/field involved, when applicable.</param>
/// <param name="Detail">Machine-friendly detail, e.g. the overlapping interval.</param>
public sealed record RuleStaticAnalysisFinding(
    string Code,
    RuleStaticAnalysisSeverity Severity,
    string Message,
    string Suggestion,
    IReadOnlyList<string> RowIds,
    IReadOnlyList<int> RowPositions,
    string? ColumnName = null,
    string? Detail = null)
{
    /// <summary>True when this finding should block publishing.</summary>
    public bool IsBlocking => Severity == RuleStaticAnalysisSeverity.Error;

    /// <summary>Short location text, e.g. "rows 2, 5 (column 'subtotal')".</summary>
    public string Location => RowPositions.Count > 0
        ? $"row{(RowPositions.Count > 1 ? "s" : "")} {string.Join(", ", RowPositions)}" +
          (ColumnName is null ? "" : $" (column '{ColumnName}')")
        : ColumnName is null ? "table" : $"column '{ColumnName}'";
}

/// <summary>Result of statically analyzing a decision table or ruleset.</summary>
/// <param name="Findings">All findings, most severe first.</param>
public sealed record RuleStaticAnalysisReport(
    IReadOnlyList<RuleStaticAnalysisFinding> Findings)
{
    /// <summary>True when no finding was produced.</summary>
    public bool IsClean => Findings.Count == 0;

    /// <summary>True when at least one severe (Error) conflict exists.</summary>
    public bool HasBlockingConflicts => Findings.Any(f => f.IsBlocking);

    /// <summary>Number of Error findings.</summary>
    public int ErrorCount => Findings.Count(f => f.Severity == RuleStaticAnalysisSeverity.Error);

    /// <summary>Number of Warning findings.</summary>
    public int WarningCount => Findings.Count(f => f.Severity == RuleStaticAnalysisSeverity.Warning);

    /// <summary>Number of Info findings.</summary>
    public int InfoCount => Findings.Count(f => f.Severity == RuleStaticAnalysisSeverity.Info);
}

/// <summary>A numeric domain a column is expected to cover fully.</summary>
/// <param name="Min">Inclusive lower bound of the expected domain.</param>
/// <param name="Max">Inclusive upper bound of the expected domain.</param>
public sealed record NumericDomain(double Min, double Max);

/// <summary>Options for <see cref="DecisionTableStaticAnalyzer"/>.</summary>
public sealed class RuleStaticAnalysisOptions
{
    /// <summary>
    /// Expected numeric domain per input column/field name. When set, gaps
    /// are also reported below the first and above the last covered value;
    /// without it only interior gaps between covered intervals are reported.
    /// </summary>
    public IReadOnlyDictionary<string, NumericDomain> NumericDomains { get; init; } =
        new Dictionary<string, NumericDomain>();

    /// <summary>Analyze disabled rows too. Default false: they never run.</summary>
    public bool IncludeDisabledRows { get; init; }
}

/// <summary>One condition of a <see cref="StaticRule"/>.</summary>
/// <param name="Field">Fact/field name the condition tests.</param>
/// <param name="Expression">
/// Cell expression in the decision-table syntax: wildcard (<c>-</c>/<c>*</c>),
/// comparison (<c>&gt;= 500000</c>), range (<c>[100..200]</c>,
/// <c>between 100 and 200</c>), value list (<c>("vip", "gold")</c>) or a
/// plain literal. Several conditions on the same field are intersected,
/// so contradictory bounds are reported as unsatisfiable.
/// </param>
public sealed record StaticRuleCondition(string Field, string Expression);

/// <summary>
/// A ruleset rule in analyzable form, for callers that do not keep their
/// rules as a decision table (promotions, threshold ladders, ...).
/// </summary>
/// <param name="Id">Stable rule id.</param>
/// <param name="Order">Evaluation order (lower runs first).</param>
/// <param name="Conditions">Conditions that must all hold for the rule to match.</param>
/// <param name="Outputs">Output name to literal value produced when it matches.</param>
/// <param name="IsEnabled">Disabled rules are skipped unless opted in.</param>
public sealed record StaticRule(
    string Id,
    int Order,
    IReadOnlyList<StaticRuleCondition> Conditions,
    IReadOnlyDictionary<string, string> Outputs,
    bool IsEnabled = true);

/// <summary>Static analysis of decision tables and rulesets.</summary>
public interface IRuleStaticAnalyzer
{
    /// <summary>Analyze a decision table.</summary>
    RuleStaticAnalysisReport Analyze(
        DecisionTableModel table, RuleStaticAnalysisOptions? options = null);

    /// <summary>Analyze a ruleset under the given hit policy.</summary>
    RuleStaticAnalysisReport AnalyzeRuleset(
        IReadOnlyList<StaticRule> rules,
        HitPolicy hitPolicy = HitPolicy.First,
        RuleStaticAnalysisOptions? options = null);
}
