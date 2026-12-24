namespace Muonroi.RuleEngine.DecisionTable.Analysis;

/// <summary>
/// Static analysis for decision tables and rulesets: conflicting or
/// overlapping rules, rows that can never run (shadowed under FIRST /
/// PRIORITY, or with an unsatisfiable condition), numeric threshold gaps
/// and exact duplicate rows. Pure and side-effect free; it never executes
/// the rules, so it is safe to run on every save/publish.
/// </summary>
/// <remarks>
/// Conservative by design: cell expressions outside the supported syntax
/// (arbitrary FEEL) are treated as opaque and only compared by normalized
/// text, and multi-column gaps are only reported when coverage is
/// provable. The analyzer may miss a problem in exotic expressions, but
/// it does not invent one.
/// </remarks>
public sealed class DecisionTableStaticAnalyzer : IRuleStaticAnalyzer
{
    private sealed record AnalyzedRow(
        string Id,
        int Position,
        IReadOnlyList<CellDomain> Conditions,
        string OutputsKey,
        string ConditionsKey)
    {
        public bool IsUnsatisfiable => Conditions.Any(c => c.IsEmpty);
    }

    /// <inheritdoc/>
    public RuleStaticAnalysisReport Analyze(
        DecisionTableModel table, RuleStaticAnalysisOptions? options = null)
    {
        MGuard.NotNull(table);
        options ??= new RuleStaticAnalysisOptions();

        List<string> columns = [.. table.InputColumns.Select(c => c.Name)];
        List<AnalyzedRow> rows = [];
        List<DecisionTableRow> ordered = [.. table.Rows
            .Select((row, index) => (row, index))
            .Where(x => options.IncludeDisabledRows || x.row.IsEnabled)
            .OrderBy(x => x.row.Order)
            .ThenBy(x => x.index)
            .Select(x => x.row)];

        for (int i = 0; i < ordered.Count; i++)
        {
            DecisionTableRow row = ordered[i];
            List<CellDomain> conditions = [];
            for (int c = 0; c < columns.Count; c++)
            {
                string expression = c < row.InputCells.Count
                    ? row.InputCells[c].Expression
                    : "-";
                conditions.Add(CellDomainParser.Parse(expression));
            }

            string outputsKey = string.Join(";", table.OutputColumns.Select((col, c) =>
                $"{col.Name}={NormalizeOutput(c < row.OutputCells.Count ? row.OutputCells[c].Expression : "")}"));
            rows.Add(new AnalyzedRow(
                row.Id, i + 1, conditions, outputsKey, ConditionsKey(conditions)));
        }

        return AnalyzeRows(rows, columns, table.HitPolicy, options);
    }

    /// <inheritdoc/>
    public RuleStaticAnalysisReport AnalyzeRuleset(
        IReadOnlyList<StaticRule> rules,
        HitPolicy hitPolicy = HitPolicy.First,
        RuleStaticAnalysisOptions? options = null)
    {
        MGuard.NotNull(rules);
        options ??= new RuleStaticAnalysisOptions();

        List<string> columns = [];
        foreach (StaticRule rule in rules)
        foreach (StaticRuleCondition condition in rule.Conditions)
            if (!columns.Contains(condition.Field, StringComparer.OrdinalIgnoreCase))
                columns.Add(condition.Field);

        List<AnalyzedRow> rows = [];
        List<StaticRule> ordered = [.. rules
            .Select((rule, index) => (rule, index))
            .Where(x => options.IncludeDisabledRows || x.rule.IsEnabled)
            .OrderBy(x => x.rule.Order)
            .ThenBy(x => x.index)
            .Select(x => x.rule)];

        for (int i = 0; i < ordered.Count; i++)
        {
            StaticRule rule = ordered[i];
            List<CellDomain> conditions = [];
            foreach (string column in columns)
            {
                // Several conditions on one field intersect: ">= 500" plus
                // "< 100" on the same field can never hold together.
                CellDomain domain = CellDomain.Any();
                foreach (StaticRuleCondition condition in rule.Conditions
                             .Where(c => string.Equals(c.Field, column, StringComparison.OrdinalIgnoreCase)))
                {
                    domain = domain.Intersect(CellDomainParser.Parse(condition.Expression))
                             ?? CellDomain.Empty();
                }

                conditions.Add(domain);
            }

            string outputsKey = string.Join(";", rule.Outputs
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}={NormalizeOutput(kv.Value)}"));
            rows.Add(new AnalyzedRow(
                rule.Id, i + 1, conditions, outputsKey, ConditionsKey(conditions)));
        }

        return AnalyzeRows(rows, columns, hitPolicy, options);
    }

    private static RuleStaticAnalysisReport AnalyzeRows(
        List<AnalyzedRow> rows,
        List<string> columns,
        HitPolicy hitPolicy,
        RuleStaticAnalysisOptions options)
    {
        List<RuleStaticAnalysisFinding> findings = [];
        AddUnsatisfiableFindings(rows, columns, findings);
        HashSet<string> duplicatePairs = AddDuplicateFindings(rows, hitPolicy, findings);
        Dictionary<int, List<AnalyzedRow>> unreachable = FindUnreachable(rows, columns, hitPolicy);
        AddPairwiseFindings(rows, columns, hitPolicy, duplicatePairs, unreachable, findings);
        AddUnreachableFindings(unreachable, findings);
        AddGapFindings(rows, columns, options, findings);

        List<RuleStaticAnalysisFinding> sorted = [.. findings
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Code, StringComparer.Ordinal)
            .ThenBy(f => f.RowPositions.FirstOrDefault())];
        return new RuleStaticAnalysisReport(sorted);
    }

    private static void AddUnsatisfiableFindings(
        List<AnalyzedRow> rows, List<string> columns, List<RuleStaticAnalysisFinding> findings)
    {
        foreach (AnalyzedRow row in rows)
        {
            for (int c = 0; c < columns.Count; c++)
            {
                if (!row.Conditions[c].IsEmpty) continue;
                findings.Add(new RuleStaticAnalysisFinding(
                    RuleStaticAnalysisCodes.UnsatisfiableCondition,
                    RuleStaticAnalysisSeverity.Warning,
                    $"Row {row.Position} can never match: its condition on " +
                    $"'{columns[c]}' is impossible to satisfy.",
                    "Fix the bounds on this condition (for example a lower bound " +
                    "above the upper bound), or delete the row.",
                    [row.Id], [row.Position], columns[c]));
            }
        }
    }

    private static HashSet<string> AddDuplicateFindings(
        List<AnalyzedRow> rows, HitPolicy hitPolicy, List<RuleStaticAnalysisFinding> findings)
    {
        HashSet<string> duplicatePairs = new(StringComparer.Ordinal);
        foreach (IGrouping<string, AnalyzedRow> group in rows
                     .Where(r => !r.IsUnsatisfiable)
                     .GroupBy(r => r.ConditionsKey + "|" + r.OutputsKey)
                     .Where(g => g.Count() > 1))
        {
            List<AnalyzedRow> dupes = [.. group];
            for (int i = 0; i < dupes.Count; i++)
            for (int j = i + 1; j < dupes.Count; j++)
                duplicatePairs.Add(PairKey(dupes[i], dupes[j]));

            findings.Add(new RuleStaticAnalysisFinding(
                RuleStaticAnalysisCodes.DuplicateRow,
                // Under UNIQUE an exact duplicate still matches twice,
                // which the policy forbids: that one blocks.
                hitPolicy == HitPolicy.Unique
                    ? RuleStaticAnalysisSeverity.Error
                    : RuleStaticAnalysisSeverity.Warning,
                $"Rows {string.Join(", ", dupes.Select(r => r.Position))} are exact " +
                "duplicates: same conditions and same outputs.",
                "Delete the extra row(s); keeping them only makes the table " +
                "harder to maintain (and double-counts under COLLECT SUM/COUNT).",
                [.. dupes.Select(r => r.Id)],
                [.. dupes.Select(r => r.Position)]));
        }

        return duplicatePairs;
    }

    /// <summary>
    /// Rows that can never win under FIRST/PRIORITY: fully covered by one
    /// earlier row (any column count), or — for single-column tables — by
    /// the union of earlier rows.
    /// </summary>
    private static Dictionary<int, List<AnalyzedRow>> FindUnreachable(
        List<AnalyzedRow> rows, List<string> columns, HitPolicy hitPolicy)
    {
        Dictionary<int, List<AnalyzedRow>> unreachable = [];
        if (hitPolicy is not (HitPolicy.First or HitPolicy.Priority))
            return unreachable;

        for (int i = 1; i < rows.Count; i++)
        {
            AnalyzedRow current = rows[i];
            if (current.IsUnsatisfiable) continue;
            List<AnalyzedRow> earlier = [.. rows.Take(i).Where(r => !r.IsUnsatisfiable)];

            AnalyzedRow? singleCover = earlier.FirstOrDefault(e =>
                e.Conditions.Zip(current.Conditions).All(pair => pair.First.Contains(pair.Second)));
            if (singleCover is not null)
            {
                unreachable[current.Position] = [singleCover];
                continue;
            }

            if (columns.Count == 1 && earlier.Count > 1 &&
                CoveredByUnion(current.Conditions[0], [.. earlier.Select(e => e.Conditions[0])]))
            {
                unreachable[current.Position] = earlier;
            }
        }

        return unreachable;
    }

    private static bool CoveredByUnion(CellDomain target, List<CellDomain> cover)
    {
        if (cover.Any(c => c.DomainKind == CellDomain.Kind.Any)) return true;
        if (target.DomainKind == CellDomain.Kind.Intervals &&
            cover.All(c => c.DomainKind == CellDomain.Kind.Intervals))
        {
            List<CellDomain.Interval> all = [.. cover.SelectMany(c => c.Intervals)];
            CellDomain union = CellDomain.FromIntervals(all);
            return union.Contains(target);
        }

        if (target.DomainKind == CellDomain.Kind.Values &&
            cover.All(c => c.DomainKind == CellDomain.Kind.Values))
        {
            HashSet<string> all = new(StringComparer.OrdinalIgnoreCase);
            foreach (CellDomain c in cover) all.UnionWith(c.Values);
            return target.Values.All(all.Contains);
        }

        return false;
    }

    private static void AddUnreachableFindings(
        Dictionary<int, List<AnalyzedRow>> unreachable,
        List<RuleStaticAnalysisFinding> findings)
    {
        foreach ((int position, List<AnalyzedRow> covering) in unreachable.OrderBy(kv => kv.Key))
        {
            string coverText = covering.Count == 1
                ? $"row {covering[0].Position} above it already matches everything it would match"
                : $"rows {string.Join(", ", covering.Select(r => r.Position))} above it " +
                  "together already match everything it would match";
            findings.Add(new RuleStaticAnalysisFinding(
                RuleStaticAnalysisCodes.UnreachableRule,
                RuleStaticAnalysisSeverity.Warning,
                $"Row {position} will never run: {coverText}, and the hit " +
                "policy takes the first matching row.",
                "Move this row above the row(s) covering it, narrow the " +
                "covering row(s), or delete this row.",
                [.. covering.Select(r => r.Id)],
                [position, .. covering.Select(r => r.Position)]));
        }
    }

    private static void AddPairwiseFindings(
        List<AnalyzedRow> rows,
        List<string> columns,
        HitPolicy hitPolicy,
        HashSet<string> duplicatePairs,
        Dictionary<int, List<AnalyzedRow>> unreachable,
        List<RuleStaticAnalysisFinding> findings)
    {
        for (int i = 0; i < rows.Count; i++)
        for (int j = i + 1; j < rows.Count; j++)
        {
            AnalyzedRow a = rows[i];
            AnalyzedRow b = rows[j];
            if (a.IsUnsatisfiable || b.IsUnsatisfiable) continue;
            if (duplicatePairs.Contains(PairKey(a, b))) continue;

            List<CellDomain> intersection = [];
            bool overlaps = true;
            for (int c = 0; c < columns.Count; c++)
            {
                CellDomain? hit = a.Conditions[c].Intersect(b.Conditions[c]);
                if (hit is null) { overlaps = false; break; }
                intersection.Add(hit);
            }

            if (!overlaps) continue;

            bool sameConditions = a.ConditionsKey == b.ConditionsKey;
            bool sameOutputs = a.OutputsKey == b.OutputsKey;
            string detail = string.Join("; ", columns.Select((name, c) =>
                $"{name} in {intersection[c].CanonicalKey()}"));

            if (sameConditions && !sameOutputs && IsCollecting(hitPolicy))
            {
                // Identical conditions with different outputs stack under
                // COLLECT-family policies (two promotions on the same
                // threshold): intended, not a conflict.
                findings.Add(PairFinding(
                    RuleStaticAnalysisCodes.OverlappingStacking,
                    RuleStaticAnalysisSeverity.Info, a, b, detail,
                    $"Rows {a.Position} and {b.Position} have identical conditions " +
                    "and both apply under this hit policy (their outputs stack).",
                    "No change needed if stacking is intended; check the " +
                    "combined effect stays within business limits."));
                continue;
            }

            if (sameConditions && !sameOutputs)
            {
                findings.Add(PairFinding(
                    RuleStaticAnalysisCodes.ConflictingOutputs,
                    RuleStaticAnalysisSeverity.Error, a, b, detail,
                    $"Rows {a.Position} and {b.Position} have identical conditions " +
                    "but produce different outputs, so the result depends on " +
                    "row order instead of the data.",
                    "Keep one of the two rows, or change the conditions so " +
                    "each input matches exactly the row you intend."));
                continue;
            }

            switch (hitPolicy)
            {
                case HitPolicy.Unique:
                    findings.Add(PairFinding(
                        RuleStaticAnalysisCodes.OverlapViolatesHitPolicy,
                        RuleStaticAnalysisSeverity.Error, a, b, detail,
                        $"Rows {a.Position} and {b.Position} can both match the " +
                        "same input, which the UNIQUE hit policy forbids.",
                        "Narrow one row's conditions so the rows no longer " +
                        "overlap, or switch the hit policy if stacking is intended."));
                    break;

                case HitPolicy.Any when !sameOutputs:
                    findings.Add(PairFinding(
                        RuleStaticAnalysisCodes.OverlapViolatesHitPolicy,
                        RuleStaticAnalysisSeverity.Error, a, b, detail,
                        $"Rows {a.Position} and {b.Position} can both match the " +
                        "same input but produce different outputs, which the " +
                        "ANY hit policy forbids.",
                        "Make the overlapping rows produce the same output, or " +
                        "narrow their conditions so they cannot both match."));
                    break;

                case HitPolicy.First or HitPolicy.Priority:
                    // A fully shadowed row is reported once as unreachable;
                    // a partial overlap with different outputs is a warning
                    // because the later row silently loses the overlap.
                    if (!sameOutputs && !unreachable.ContainsKey(b.Position))
                    {
                        findings.Add(PairFinding(
                            RuleStaticAnalysisCodes.OverlappingRules,
                            RuleStaticAnalysisSeverity.Warning, a, b, detail,
                            $"Rows {a.Position} and {b.Position} overlap: for " +
                            "inputs matching both, row " + a.Position + " wins " +
                            "and row " + b.Position + "'s output never applies there.",
                            "If that is intended, keep it; otherwise narrow " +
                            "row " + a.Position + " or move row " + b.Position + " above it."));
                    }

                    break;

                case HitPolicy.CollectSum or HitPolicy.CollectCount when sameOutputs:
                    findings.Add(PairFinding(
                        RuleStaticAnalysisCodes.OverlappingRules,
                        RuleStaticAnalysisSeverity.Warning, a, b, detail,
                        $"Rows {a.Position} and {b.Position} overlap and produce " +
                        "the same output, so matching inputs are counted twice.",
                        "Narrow one row's conditions, or merge the two rows."));
                    break;

                case HitPolicy.Collect or HitPolicy.CollectSum or HitPolicy.CollectMin
                    or HitPolicy.CollectMax or HitPolicy.CollectCount
                    or HitPolicy.RuleOrder or HitPolicy.OutputOrder:
                    if (!sameOutputs)
                    {
                        findings.Add(PairFinding(
                            RuleStaticAnalysisCodes.OverlappingStacking,
                            RuleStaticAnalysisSeverity.Info, a, b, detail,
                            $"Rows {a.Position} and {b.Position} can both match " +
                            "the same input; under this hit policy both results " +
                            "apply (they stack).",
                            "No change needed if stacking is intended; check " +
                            "the combined effect stays within business limits."));
                    }

                    break;
            }
        }
    }

    private static bool IsCollecting(HitPolicy hitPolicy) => hitPolicy is
        HitPolicy.Collect or HitPolicy.CollectSum or HitPolicy.CollectMin
        or HitPolicy.CollectMax or HitPolicy.CollectCount
        or HitPolicy.RuleOrder or HitPolicy.OutputOrder;

    private static RuleStaticAnalysisFinding PairFinding(
        string code, RuleStaticAnalysisSeverity severity,
        AnalyzedRow a, AnalyzedRow b, string detail, string message, string suggestion) =>
        new(code, severity, message, suggestion,
            [a.Id, b.Id], [a.Position, b.Position], Detail: detail);

    private static void AddGapFindings(
        List<AnalyzedRow> rows,
        List<string> columns,
        RuleStaticAnalysisOptions options,
        List<RuleStaticAnalysisFinding> findings)
    {
        for (int c = 0; c < columns.Count; c++)
        {
            // Coverage is only provable from rows that match regardless of
            // the other columns; a row restricted elsewhere cannot fill a
            // gap for every input.
            List<AnalyzedRow> eligible = [.. rows.Where(r =>
                !r.IsUnsatisfiable &&
                r.Conditions.Where((_, idx) => idx != c)
                    .All(d => d.DomainKind == CellDomain.Kind.Any))];
            if (eligible.Any(r => r.Conditions[c].DomainKind == CellDomain.Kind.Any))
                continue;

            List<CellDomain.Interval> intervals = [.. eligible
                .Where(r => r.Conditions[c].DomainKind == CellDomain.Kind.Intervals)
                .SelectMany(r => r.Conditions[c].Intervals)
                .OrderBy(i => i.Min ?? double.NegativeInfinity)
                .ThenByDescending(i => i.IncludeMin)];
            bool hasNonNumeric = eligible.Any(r =>
                r.Conditions[c].DomainKind is CellDomain.Kind.Values
                    or CellDomain.Kind.NotValues or CellDomain.Kind.Opaque);
            if (hasNonNumeric) continue;

            NumericDomain? domain = options.NumericDomains
                .FirstOrDefault(kv => string.Equals(
                    kv.Key, columns[c], StringComparison.OrdinalIgnoreCase)).Value;
            if (intervals.Count == 0 && domain is null) continue;

            foreach (CellDomain.Interval gap in FindGaps(intervals, domain))
            {
                findings.Add(new RuleStaticAnalysisFinding(
                    RuleStaticAnalysisCodes.NumericGap,
                    RuleStaticAnalysisSeverity.Warning,
                    $"No row covers {columns[c]} in {gap.Describe()}: inputs in " +
                    "that range match nothing and get no result from this table.",
                    "Add a row for that range, or widen a neighbouring row's " +
                    "threshold so the ranges meet.",
                    [], [], columns[c], gap.Describe()));
            }
        }
    }

    private static IEnumerable<CellDomain.Interval> FindGaps(
        List<CellDomain.Interval> sorted, NumericDomain? domain)
    {
        List<CellDomain.Interval> merged = Merge(sorted);

        if (domain is not null)
        {
            if (merged.Count == 0)
            {
                yield return new CellDomain.Interval(domain.Min, true, domain.Max, true);
                yield break;
            }

            CellDomain.Interval first = merged[0];
            if (first.Min is { } firstMin &&
                (firstMin > domain.Min || (firstMin == domain.Min && !first.IncludeMin)))
            {
                yield return new CellDomain.Interval(
                    domain.Min, true, firstMin, !first.IncludeMin);
            }
        }

        for (int i = 0; i + 1 < merged.Count; i++)
        {
            CellDomain.Interval current = merged[i];
            CellDomain.Interval next = merged[i + 1];
            if (current.Max is not { } currentMax || next.Min is not { } nextMin)
                continue;
            if (currentMax < nextMin)
            {
                yield return new CellDomain.Interval(
                    currentMax, !current.IncludeMax, nextMin, !next.IncludeMin);
            }
            else if (currentMax == nextMin && !current.IncludeMax && !next.IncludeMin)
            {
                // [0,100) and (100,200] leave exactly 100 uncovered.
                yield return new CellDomain.Interval(currentMax, true, currentMax, true);
            }
        }

        if (domain is not null && merged.Count > 0)
        {
            CellDomain.Interval last = merged[^1];
            if (last.Max is { } lastMax &&
                (lastMax < domain.Max || (lastMax == domain.Max && !last.IncludeMax)))
            {
                yield return new CellDomain.Interval(
                    lastMax, !last.IncludeMax, domain.Max, true);
            }
        }
    }

    private static List<CellDomain.Interval> Merge(List<CellDomain.Interval> sorted)
    {
        List<CellDomain.Interval> merged = [];
        foreach (CellDomain.Interval interval in sorted)
        {
            if (merged.Count == 0) { merged.Add(interval); continue; }
            CellDomain.Interval last = merged[^1];
            bool touches = last.Max is null || interval.Min is null ||
                interval.Min < last.Max ||
                (interval.Min == last.Max && (last.IncludeMax || interval.IncludeMin));
            if (!touches) { merged.Add(interval); continue; }

            double? max;
            bool includeMax;
            if (last.Max is null || interval.Max is null) { max = null; includeMax = true; }
            else if (interval.Max > last.Max) { max = interval.Max; includeMax = interval.IncludeMax; }
            else if (interval.Max < last.Max) { max = last.Max; includeMax = last.IncludeMax; }
            else { max = last.Max; includeMax = last.IncludeMax || interval.IncludeMax; }
            merged[^1] = new CellDomain.Interval(last.Min, last.IncludeMin, max, includeMax);
        }

        return merged;
    }

    private static string ConditionsKey(IReadOnlyList<CellDomain> conditions) =>
        string.Join(";", conditions.Select(c => c.CanonicalKey()));

    private static string PairKey(AnalyzedRow a, AnalyzedRow b) => $"{a.Position}:{b.Position}";

    private static string NormalizeOutput(string raw) =>
        CellDomain.NormalizeValue(raw.Trim());
}
