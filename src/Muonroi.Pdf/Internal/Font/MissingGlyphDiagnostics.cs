namespace Muonroi.Pdf.Internal.Font;

/// <summary>One shaped codepoint with no glyph in its resolved font, and how often it renders.</summary>
internal sealed record MissingGlyph(string Family, int Codepoint, int Count);

/// <summary>
/// Authoritative missing-glyph detection: after subsetting, diff the shaped collected
/// codepoints against each family's subset <c>CpToNewGid</c> map. Anything collected but not
/// mapped is emitted as <c>.notdef</c> by the writer, so this is exactly the set of visible
/// defects — deduped by (family, codepoint), always reported as warnings (not gated on print
/// diagnostics), and never containing template text.
/// </summary>
internal static class MissingGlyphDiagnostics
{
    internal const string RuleId = "font.missing-glyph";
    internal const int MaxListed = 50;

    internal static IReadOnlyList<MissingGlyph> Find(
        IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>> collectedCounts,
        IReadOnlyList<EmbeddedFontInfo> embeddedFonts)
    {
        // Union the mapped codepoints per family (normally one subset per family; native-style
        // binding keys each variant separately, so a family should not repeat).
        var mappedByFamily = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (EmbeddedFontInfo font in embeddedFonts)
        {
            if (!mappedByFamily.TryGetValue(font.Family, out HashSet<int>? mapped))
                mappedByFamily[font.Family] = mapped = new HashSet<int>();
            foreach ((int cp, ushort gid) in font.CpToNewGid)
            {
                if (gid != 0)
                    mapped.Add(cp);
            }
        }

        var misses = new List<MissingGlyph>();
        foreach ((string family, IReadOnlyDictionary<int, int> counts) in collectedCounts)
        {
            mappedByFamily.TryGetValue(family, out HashSet<int>? mapped);
            foreach ((int codepoint, int count) in counts)
            {
                if (FontTextShaping.IsIgnorableForMissingGlyph(codepoint))
                    continue;
                if (mapped is null || !mapped.Contains(codepoint))
                    misses.Add(new MissingGlyph(family, codepoint, count));
            }
        }

        misses.Sort(static (a, b) =>
        {
            int byFamily = string.CompareOrdinal(a.Family, b.Family);
            return byFamily != 0 ? byFamily : a.Codepoint.CompareTo(b.Codepoint);
        });
        return misses;
    }

    /// <summary>Merge per-fragment misses (multi-page render), summing occurrence counts.</summary>
    internal static IReadOnlyList<MissingGlyph> Merge(IEnumerable<IReadOnlyList<MissingGlyph>> fragments)
    {
        var byKey = new Dictionary<(string Family, int Codepoint), int>();
        foreach (IReadOnlyList<MissingGlyph> fragment in fragments)
        {
            foreach (MissingGlyph miss in fragment)
            {
                var key = (miss.Family, miss.Codepoint);
                byKey[key] = byKey.TryGetValue(key, out int n) ? n + miss.Count : miss.Count;
            }
        }

        var merged = byKey
            .Select(kvp => new MissingGlyph(kvp.Key.Family, kvp.Key.Codepoint, kvp.Value))
            .ToList();
        merged.Sort(static (a, b) =>
        {
            int byFamily = string.CompareOrdinal(a.Family, b.Family);
            return byFamily != 0 ? byFamily : a.Codepoint.CompareTo(b.Codepoint);
        });
        return merged;
    }

    internal static IReadOnlyList<PolicyViolation> ToViolations(IReadOnlyList<MissingGlyph> misses)
    {
        if (misses.Count == 0)
            return Array.Empty<PolicyViolation>();

        var violations = new List<PolicyViolation>(Math.Min(misses.Count, MaxListed) + 1);
        foreach (MissingGlyph miss in misses.Take(MaxListed))
        {
            violations.Add(new PolicyViolation(
                RuleId,
                $"Font '{miss.Family}' has no glyph for U+{miss.Codepoint:X4} " +
                $"({miss.Count} occurrence{(miss.Count == 1 ? string.Empty : "s")}); rendered as .notdef.",
                PolicySeverity.Warning));
        }

        if (misses.Count > MaxListed)
        {
            int remaining = misses.Count - MaxListed;
            violations.Add(new PolicyViolation(
                RuleId,
                $"And {remaining} more missing glyph{(remaining == 1 ? string.Empty : "s")} " +
                $"across {misses.Skip(MaxListed).Select(m => m.Family).Distinct(StringComparer.Ordinal).Count()} " +
                "font(s) not listed; rendered as .notdef.",
                PolicySeverity.Warning));
        }

        return violations;
    }

    /// <summary>Compact listing for the <c>ThrowOnMissingGlyphs</c> exception message.</summary>
    internal static string Describe(IReadOnlyList<MissingGlyph> misses, int maxListed = 10)
    {
        string listed = string.Join(", ", misses.Take(maxListed)
            .Select(m => $"'{m.Family}' U+{m.Codepoint:X4} (x{m.Count})"));
        return misses.Count > maxListed
            ? $"{listed}, and {misses.Count - maxListed} more"
            : listed;
    }
}
