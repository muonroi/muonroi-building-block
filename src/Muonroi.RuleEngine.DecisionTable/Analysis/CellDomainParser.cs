namespace Muonroi.RuleEngine.DecisionTable.Analysis;

/// <summary>
/// Parses a decision-table input cell into a <see cref="CellDomain"/>.
/// Supported: wildcard, numeric comparisons, <c>[a..b]</c> ranges,
/// <c>between a and b</c>, value lists, equality/inequality and plain
/// literals. Everything else (arbitrary FEEL) is opaque.
/// </summary>
internal static partial class CellDomainParser
{
    [GeneratedRegex(@"^(?<open>[\[\(])\s*(?<min>-?\d+(?:\.\d+)?)\s*\.\.\s*(?<max>-?\d+(?:\.\d+)?)\s*(?<close>[\]\)])$",
        RegexOptions.CultureInvariant)]
    private static partial Regex RangeRegex();

    [GeneratedRegex(@"^between\s+(?<min>-?\d+(?:\.\d+)?)\s+and\s+(?<max>-?\d+(?:\.\d+)?)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BetweenRegex();

    [GeneratedRegex(@"^(?<op>>=|<=|!=|<>|=|>|<)\s*(?<value>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex OperatorRegex();

    public static CellDomain Parse(string? expression)
    {
        string raw = (expression ?? string.Empty).Trim();
        if (raw.Length == 0 || raw is "-" or "*" ||
            string.Equals(raw, "any", StringComparison.OrdinalIgnoreCase))
            return CellDomain.Any();

        Match range = RangeRegex().Match(raw);
        if (range.Success)
        {
            return CellDomain.FromIntervals([new CellDomain.Interval(
                ParseNumber(range.Groups["min"].Value), range.Groups["open"].Value == "[",
                ParseNumber(range.Groups["max"].Value), range.Groups["close"].Value == "]")]);
        }

        Match between = BetweenRegex().Match(raw);
        if (between.Success)
        {
            return CellDomain.FromIntervals([new CellDomain.Interval(
                ParseNumber(between.Groups["min"].Value), true,
                ParseNumber(between.Groups["max"].Value), true)]);
        }

        if (TryParseList(raw, out IReadOnlyList<string> listValues))
            return ValuesOrPoints(listValues);

        Match op = OperatorRegex().Match(raw);
        if (op.Success)
            return FromComparison(op.Groups["op"].Value, op.Groups["value"].Value.Trim());

        // A bare literal: number, quoted string, boolean or identifier-like
        // token. Anything with operators/spaces is a FEEL expression we do
        // not try to prove things about.
        return IsPlainLiteral(raw)
            ? ValuesOrPoints([raw])
            : CellDomain.FromOpaque(raw);
    }

    private static CellDomain FromComparison(string op, string value)
    {
        if (!IsPlainLiteral(value))
            return CellDomain.FromOpaque($"{op} {value}");

        if (!CellDomain.TryNumber(value, out double n))
        {
            return op switch
            {
                "=" => CellDomain.FromValues([value]),
                "!=" or "<>" => CellDomain.FromNotValues([value]),
                _ => CellDomain.FromOpaque($"{op} {value}")
            };
        }

        return op switch
        {
            ">" => CellDomain.FromIntervals([new CellDomain.Interval(n, false, null, true)]),
            ">=" => CellDomain.FromIntervals([new CellDomain.Interval(n, true, null, true)]),
            "<" => CellDomain.FromIntervals([new CellDomain.Interval(null, true, n, false)]),
            "<=" => CellDomain.FromIntervals([new CellDomain.Interval(null, true, n, true)]),
            "=" => CellDomain.FromIntervals([new CellDomain.Interval(n, true, n, true)]),
            // != splits the number line in two; both halves stay analyzable.
            "!=" or "<>" => CellDomain.FromIntervals(
            [
                new CellDomain.Interval(null, true, n, false),
                new CellDomain.Interval(n, false, null, true)
            ]),
            _ => CellDomain.FromOpaque($"{op} {value}")
        };
    }

    private static bool TryParseList(string raw, out IReadOnlyList<string> values)
    {
        values = [];
        string normalized = raw;
        if (normalized.StartsWith("in ", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[3..].Trim();
        if (!normalized.StartsWith('(') || !normalized.EndsWith(')'))
            return false;

        string content = normalized[1..^1].Trim();
        if (content.Length == 0)
        {
            values = [];
            return true; // "()" matches nothing: unsatisfiable, not opaque.
        }

        string[] parts = content.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Any(p => !IsPlainLiteral(p)))
            return false;
        values = parts;
        return true;
    }

    private static bool IsPlainLiteral(string raw)
    {
        string value = raw.Trim();
        if (value.Length == 0) return false;
        if (value.Length >= 2 &&
            ((value.StartsWith('\'') && value.EndsWith('\'')) ||
             (value.StartsWith('"') && value.EndsWith('"'))))
            return true;
        if (CellDomain.TryNumber(value, out _)) return true;
        if (bool.TryParse(value, out _)) return true;
        // Identifier-like tokens (tier names, country codes, ...). A token
        // containing spaces or operator characters is an expression.
        return value.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.');
    }

    /// <summary>
    /// All-numeric value sets become point intervals so that <c>5</c>,
    /// <c>= 5</c> and <c>[5..5]</c> are the same condition everywhere
    /// (duplicates, overlaps and gaps alike).
    /// </summary>
    private static CellDomain ValuesOrPoints(IReadOnlyList<string> values)
    {
        List<CellDomain.Interval> points = [];
        foreach (string value in values)
        {
            if (!CellDomain.TryNumber(value, out double n))
                return CellDomain.FromValues(values);
            points.Add(new CellDomain.Interval(n, true, n, true));
        }

        return CellDomain.FromIntervals(points);
    }

    private static double ParseNumber(string raw) =>
        double.Parse(raw, CultureInfo.InvariantCulture);
}
