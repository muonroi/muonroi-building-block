namespace Muonroi.RuleEngine.DecisionTable.Analysis;

/// <summary>
/// The set of values one input cell can match, in a form that supports
/// intersection and containment checks. Anything the parser does not
/// understand (arbitrary FEEL) becomes <see cref="Kind.Opaque"/> and is
/// only ever compared by normalized text, so analysis stays conservative:
/// it never claims an overlap/shadowing it cannot prove.
/// </summary>
internal sealed class CellDomain
{
    internal enum Kind
    {
        Any,
        Empty,
        Intervals,
        Values,
        NotValues,
        Opaque
    }

    internal readonly record struct Interval(
        double? Min, bool IncludeMin, double? Max, bool IncludeMax)
    {
        public bool IsEmpty =>
            Min is { } lo && Max is { } hi &&
            (lo > hi || (lo == hi && !(IncludeMin && IncludeMax)));

        public bool Contains(double value) =>
            (Min is null || (IncludeMin ? value >= Min : value > Min)) &&
            (Max is null || (IncludeMax ? value <= Max : value < Max));

        public Interval? Intersect(Interval other)
        {
            (double? min, bool includeMin) = MaxLowerBound(this, other);
            (double? max, bool includeMax) = MinUpperBound(this, other);
            Interval result = new(min, includeMin, max, includeMax);
            return result.IsEmpty ? null : result;
        }

        private static (double?, bool) MaxLowerBound(Interval a, Interval b)
        {
            if (a.Min is null) return (b.Min, b.IncludeMin);
            if (b.Min is null) return (a.Min, a.IncludeMin);
            if (a.Min > b.Min) return (a.Min, a.IncludeMin);
            if (b.Min > a.Min) return (b.Min, b.IncludeMin);
            return (a.Min, a.IncludeMin && b.IncludeMin);
        }

        private static (double?, bool) MinUpperBound(Interval a, Interval b)
        {
            if (a.Max is null) return (b.Max, b.IncludeMax);
            if (b.Max is null) return (a.Max, a.IncludeMax);
            if (a.Max < b.Max) return (a.Max, a.IncludeMax);
            if (b.Max < a.Max) return (b.Max, b.IncludeMax);
            return (a.Max, a.IncludeMax && b.IncludeMax);
        }

        public string Describe() =>
            $"{(IncludeMin ? "[" : "(")}{Format(Min)}, {Format(Max)}{(IncludeMax ? "]" : ")")}";

        private static string Format(double? value) => value is { } v
            ? v.ToString("0.##########", CultureInfo.InvariantCulture)
            : "∞";
    }

    private CellDomain(
        Kind kind,
        IReadOnlyList<Interval>? intervals = null,
        IReadOnlySet<string>? values = null,
        string? opaque = null)
    {
        DomainKind = kind;
        Intervals = intervals ?? [];
        Values = values ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Opaque = opaque;
    }

    public Kind DomainKind { get; }
    public IReadOnlyList<Interval> Intervals { get; }
    public IReadOnlySet<string> Values { get; }
    public string? Opaque { get; }

    public static CellDomain Any() => new(Kind.Any);
    public static CellDomain Empty() => new(Kind.Empty);

    public static CellDomain FromIntervals(IEnumerable<Interval> intervals)
    {
        List<Interval> live = [.. intervals.Where(i => !i.IsEmpty)];
        return live.Count == 0 ? Empty() : new CellDomain(Kind.Intervals, live);
    }

    public static CellDomain FromValues(IEnumerable<string> values)
    {
        HashSet<string> set = new(values.Select(NormalizeValue), StringComparer.OrdinalIgnoreCase);
        set.Remove("");
        return set.Count == 0 ? Empty() : new CellDomain(Kind.Values, values: set);
    }

    public static CellDomain FromNotValues(IEnumerable<string> values) =>
        new(Kind.NotValues,
            values: new HashSet<string>(values.Select(NormalizeValue), StringComparer.OrdinalIgnoreCase));

    public static CellDomain FromOpaque(string raw) =>
        new(Kind.Opaque, opaque: NormalizeOpaque(raw));

    public bool IsEmpty => DomainKind == Kind.Empty;

    /// <summary>Canonical text used for exact-duplicate detection.</summary>
    public string CanonicalKey() => DomainKind switch
    {
        Kind.Any => "*",
        Kind.Empty => "∅",
        Kind.Intervals => string.Join("∪", Intervals
            .OrderBy(i => i.Min ?? double.NegativeInfinity)
            .Select(i => i.Describe())),
        Kind.Values => "in(" + string.Join(",", Values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase)) + ")",
        Kind.NotValues => "not(" + string.Join(",", Values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase)) + ")",
        _ => "expr:" + Opaque
    };

    /// <summary>Intersection, or null when the two domains cannot both match.</summary>
    public CellDomain? Intersect(CellDomain other)
    {
        if (IsEmpty || other.IsEmpty) return null;
        if (DomainKind == Kind.Any) return other;
        if (other.DomainKind == Kind.Any) return this;

        if (DomainKind == Kind.Opaque || other.DomainKind == Kind.Opaque)
        {
            return DomainKind == Kind.Opaque && other.DomainKind == Kind.Opaque &&
                   string.Equals(Opaque, other.Opaque, StringComparison.OrdinalIgnoreCase)
                ? this
                : null;
        }

        if (DomainKind == Kind.Intervals && other.DomainKind == Kind.Intervals)
        {
            List<Interval> hits = [];
            foreach (Interval a in Intervals)
            foreach (Interval b in other.Intervals)
                if (a.Intersect(b) is { } hit) hits.Add(hit);
            return hits.Count == 0 ? null : FromIntervals(hits);
        }

        if (DomainKind == Kind.Values && other.DomainKind == Kind.Values)
        {
            HashSet<string> hits = new(Values, StringComparer.OrdinalIgnoreCase);
            hits.IntersectWith(other.Values);
            return hits.Count == 0 ? null : FromValues(hits);
        }

        if (DomainKind == Kind.NotValues && other.DomainKind == Kind.NotValues)
        {
            HashSet<string> excluded = new(Values, StringComparer.OrdinalIgnoreCase);
            excluded.UnionWith(other.Values);
            return FromNotValues(excluded);
        }

        if (DomainKind == Kind.Values && other.DomainKind == Kind.NotValues)
            return ValuesMinus(Values, other.Values);
        if (DomainKind == Kind.NotValues && other.DomainKind == Kind.Values)
            return ValuesMinus(other.Values, Values);

        // Intervals × finite values: keep the points inside the intervals.
        (CellDomain intervalSide, CellDomain valueSide) = DomainKind == Kind.Intervals
            ? (this, other)
            : (other, this);
        if (valueSide.DomainKind == Kind.Values)
        {
            List<string> hits = [.. valueSide.Values.Where(v =>
                TryNumber(v, out double n) && intervalSide.Intervals.Any(i => i.Contains(n)))];
            return hits.Count == 0 ? null : FromValues(hits);
        }

        // Intervals × NotValues (numeric exclusion was parsed as intervals,
        // so this is a text exclusion against a numeric range): unprovable.
        return null;
    }

    private static CellDomain? ValuesMinus(IReadOnlySet<string> values, IReadOnlySet<string> excluded)
    {
        List<string> hits = [.. values.Where(v => !excluded.Contains(v))];
        return hits.Count == 0 ? null : FromValues(hits);
    }

    /// <summary>True when every value matching <paramref name="target"/> also matches this domain.</summary>
    public bool Contains(CellDomain target)
    {
        if (target.IsEmpty) return true;
        if (DomainKind == Kind.Any) return true;
        if (IsEmpty || target.DomainKind == Kind.Any) return false;

        if (DomainKind == Kind.Opaque || target.DomainKind == Kind.Opaque)
        {
            return DomainKind == Kind.Opaque && target.DomainKind == Kind.Opaque &&
                   string.Equals(Opaque, target.Opaque, StringComparison.OrdinalIgnoreCase);
        }

        if (DomainKind == Kind.Intervals && target.DomainKind == Kind.Intervals)
            return target.Intervals.All(t => IntervalCoveredByUnion(t, Intervals));

        if (DomainKind == Kind.Values && target.DomainKind == Kind.Values)
            return target.Values.All(Values.Contains);

        if (DomainKind == Kind.NotValues && target.DomainKind == Kind.Values)
            return target.Values.All(v => !Values.Contains(v));

        if (DomainKind == Kind.NotValues && target.DomainKind == Kind.NotValues)
            return Values.All(target.Values.Contains);

        if (DomainKind == Kind.Intervals && target.DomainKind == Kind.Values)
        {
            return target.Values.All(v =>
                TryNumber(v, out double n) && Intervals.Any(i => i.Contains(n)));
        }

        return false;
    }

    private static bool IntervalCoveredByUnion(Interval target, IReadOnlyList<Interval> cover)
    {
        // Walk the covering intervals left to right, tracking how far the
        // target is provably covered. A point gap (exclusive touching
        // bounds) breaks coverage.
        double? coveredUpTo = null;
        bool coveredInclusive = false;
        bool started = false;

        foreach (Interval c in cover.OrderBy(i => i.Min ?? double.NegativeInfinity))
        {
            if (!started)
            {
                bool startsAtOrBefore = c.Min is null ||
                    (target.Min is { } tMin &&
                     (c.Min < tMin || (c.Min == tMin && (c.IncludeMin || !target.IncludeMin))));
                if (!startsAtOrBefore) return false;
                started = true;
                coveredUpTo = c.Max;
                coveredInclusive = c.IncludeMax;
            }
            else
            {
                if (coveredUpTo is null) return true; // covered to +∞
                bool touches = c.Min is null || c.Min < coveredUpTo ||
                    (c.Min == coveredUpTo && (coveredInclusive || c.IncludeMin));
                if (!touches) return false;
                if (c.Max is null) return true;
                if (c.Max > coveredUpTo || (c.Max == coveredUpTo && c.IncludeMax))
                {
                    coveredUpTo = c.Max;
                    coveredInclusive = c.IncludeMax;
                }
            }

            if (coveredUpTo is null) return true;
            if (target.Max is { } tMax &&
                (coveredUpTo > tMax ||
                 (coveredUpTo == tMax && (coveredInclusive || !target.IncludeMax))))
                return true;
        }

        return started && target.Max is null && coveredUpTo is null;
    }

    internal static bool TryNumber(string raw, out double value) =>
        double.TryParse(raw.Trim().Trim('\'', '"'), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value);

    internal static string NormalizeValue(string raw)
    {
        string value = raw.Trim().Trim('\'', '"').Trim();
        // 500000, 500000.0 and 5e5 are the same condition value.
        return TryNumber(value, out double n)
            ? n.ToString("0.##########", CultureInfo.InvariantCulture)
            : value;
    }

    private static string NormalizeOpaque(string raw) =>
        Regex.Replace(raw.Trim().ToLowerInvariant(), @"\s+", " ");
}
