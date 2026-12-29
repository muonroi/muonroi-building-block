namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// One glyph in a shaped run, in logical order. <see cref="Cluster"/> holds the logical
/// codepoints this glyph stands for (several for a ligature, empty for a decomposition
/// component such as an Arabic dot or a Thai sara-am part, so extraction yields the
/// author's text exactly once). Positions are font units; <see cref="VisualDrawX"/> is
/// the glyph origin relative to the run start after BiDi visual reordering.
/// </summary>
internal sealed class ShapedGlyphItem
{
    internal required ushort Gid { get; set; }
    internal required int[] Cluster { get; set; }
    internal int Advance { get; set; }
    internal int XOffset { get; set; }
    internal int YOffset { get; set; }
    internal int VisualDrawX { get; set; }

    /// <summary>Arabic joining form feature (isol/init/medi/fina) assigned before GSUB.</summary>
    internal string? ArabicForm { get; set; }

    /// <summary>Default-ignorable (ZWJ/ZWNJ/VS/tag) not consumed by a ligature: zero
    /// advance, drawn as space so extraction keeps the codepoint in the cluster map.</summary>
    internal bool Hidden { get; set; }

    /// <summary>Indic: this consonant may take a half form (cluster-internal or
    /// ZWJ-requested). Word-final consonant+virama must not half-form.</summary>
    internal bool AllowHalfForm { get; set; }

    /// <summary>Indic: this virama is syllable-final and takes the explicit halant
    /// form (haln feature) instead of forming a conjunct/half.</summary>
    internal bool AllowHalant { get; set; }
}

/// <summary>
/// Pure-managed OpenType shaping engine subset: GSUB lookup types 1 (single),
/// 2 (multiple), 3 (alternate), 4 (ligature), 5 (contextual), 6 (chaining contextual),
/// 7 (extension), 8 (reverse chaining single); GPOS lookup types 1 (single adjustment),
/// 2 (pair adjustment / kerning), 4 (mark-to-base), 5 (mark-to-ligature),
/// 6 (mark-to-mark), 7/8 (contextual/chaining), 9 (extension). Lookup flags
/// (ignore base/ligature/mark, mark attachment class, mark filtering set via GDEF)
/// are honored during sequence matching. Cursive attachment (GPOS 3) is not applied.
/// Malformed tables degrade to no-ops (see <see cref="SfntRead"/>).
/// </summary>
internal sealed class OpenTypeShaper
{
    private readonly TrueTypeFontFace _face;
    private readonly OpenTypeLayoutTable? _gsub;
    private readonly OpenTypeLayoutTable? _gpos;
    private readonly OpenTypeGdef? _gdef;
    private readonly Dictionary<int, OpenTypeCoverage?> _coverageCache = [];
    private readonly Dictionary<int, OpenTypeClassDef?> _classDefCache = [];

    internal OpenTypeShaper(TrueTypeFontFace face)
    {
        _face = face;
        ReadOnlySpan<byte> font = face.Bytes.Span;
        _gsub = face.TryGetTable("GSUB", out int gsubOff, out _)
            ? OpenTypeLayoutTable.TryParse(font, gsubOff) : null;
        _gpos = face.TryGetTable("GPOS", out int gposOff, out _)
            ? OpenTypeLayoutTable.TryParse(font, gposOff) : null;
        _gdef = face.TryGetTable("GDEF", out int gdefOff, out _)
            ? OpenTypeGdef.TryParse(font, gdefOff) : null;
    }

    internal bool HasGsub => _gsub is not null;
    internal bool HasGpos => _gpos is not null;

    internal bool HasGsubFeature(IReadOnlyList<string> scripts, string feature) =>
        _gsub?.HasFeature(scripts, feature) ?? false;

    /// <summary>GDEF glyph class (1 base, 2 ligature, 3 mark), with a Unicode-category
    /// fallback for fonts without GDEF.</summary>
    internal ushort GlyphClass(ShapedGlyphItem item)
    {
        ushort cls = _gdef?.GlyphClass(item.Gid) ?? 0;
        if (cls != 0)
            return cls;
        if (item.Cluster.Length > 0 &&
            CharUnicodeInfo.GetUnicodeCategory(item.Cluster[0]) is
                UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            return 3;
        return 1;
    }

    internal bool IsMark(ShapedGlyphItem item) => GlyphClass(item) == 3;

    private OpenTypeCoverage? Coverage(int offset)
    {
        if (!_coverageCache.TryGetValue(offset, out OpenTypeCoverage? cov))
            _coverageCache[offset] = cov =
                OpenTypeCoverage.TryParse(_face.Bytes.Span, offset);
        return cov;
    }

    private OpenTypeClassDef? ClassDef(int offset)
    {
        if (!_classDefCache.TryGetValue(offset, out OpenTypeClassDef? def))
            _classDefCache[offset] = def =
                OpenTypeClassDef.TryParse(_face.Bytes.Span, offset);
        return def;
    }

    private bool IsIgnored(OpenTypeLookup lookup, ShapedGlyphItem item)
    {
        if (item.Hidden)
            return true;
        ushort cls = GlyphClass(item);
        if (cls == 3)
        {
            if (lookup.IgnoreMarks)
                return true;
            ushort attachClass = lookup.MarkAttachmentClass;
            if (attachClass != 0 && _gdef is not null &&
                _gdef.MarkAttachClass(item.Gid) != attachClass)
                return true;
            if (lookup.MarkFilteringSet != 0xFFFF && _gdef is not null &&
                !_gdef.InMarkGlyphSet(lookup.MarkFilteringSet, item.Gid))
                return true;
            return false;
        }
        if (cls == 1 && lookup.IgnoreBaseGlyphs)
            return true;
        if (cls == 2 && lookup.IgnoreLigatures)
            return true;
        return false;
    }

    // ── Feature application ──────────────────────────────────────────────────

    internal void ApplyGsubFeature(IReadOnlyList<string> scripts, string feature,
        List<ShapedGlyphItem> glyphs, string? onlyArabicForm = null,
        Func<ShapedGlyphItem, bool>? positionPredicate = null)
    {
        if (_gsub is null)
            return;
        foreach (int lookupIndex in _gsub.GetFeatureLookups(scripts, feature))
            ApplyGsubLookup(lookupIndex, glyphs, onlyArabicForm, depth: 0, positionPredicate);
    }

    internal void ApplyGposFeature(IReadOnlyList<string> scripts, string feature,
        List<ShapedGlyphItem> glyphs)
    {
        if (_gpos is null)
            return;
        foreach (int lookupIndex in _gpos.GetFeatureLookups(scripts, feature))
            ApplyGposLookup(lookupIndex, glyphs, depth: 0);
    }

    private void ApplyGsubLookup(int lookupIndex, List<ShapedGlyphItem> glyphs,
        string? onlyArabicForm, int depth, Func<ShapedGlyphItem, bool>? positionPredicate = null)
    {
        if (_gsub is null || lookupIndex < 0 || lookupIndex >= _gsub.Lookups.Count || depth > 6)
            return;
        OpenTypeLookup lookup = _gsub.Lookups[lookupIndex];
        if (lookup.Type == 8)
        {
            // Reverse chaining single substitution applies right-to-left.
            for (int i = glyphs.Count - 1; i >= 0; i--)
            {
                if ((onlyArabicForm is null || glyphs[i].ArabicForm == onlyArabicForm) &&
                    (positionPredicate is null || positionPredicate(glyphs[i])))
                    TryApplyGsubAt(lookup, glyphs, i, depth, out _);
            }
            return;
        }

        int guard = glyphs.Count * 4 + 32;
        int i2 = 0;
        while (i2 < glyphs.Count && guard-- > 0)
        {
            if ((onlyArabicForm is not null && glyphs[i2].ArabicForm != onlyArabicForm) ||
                (positionPredicate is not null && !positionPredicate(glyphs[i2])))
            {
                i2++;
                continue;
            }
            if (TryApplyGsubAt(lookup, glyphs, i2, depth, out int next))
                i2 = Math.Max(next, i2 + 1);
            else
                i2++;
        }
    }

    private void ApplyGposLookup(int lookupIndex, List<ShapedGlyphItem> glyphs, int depth)
    {
        if (_gpos is null || lookupIndex < 0 || lookupIndex >= _gpos.Lookups.Count || depth > 6)
            return;
        OpenTypeLookup lookup = _gpos.Lookups[lookupIndex];
        int guard = glyphs.Count * 4 + 32;
        int i = 0;
        while (i < glyphs.Count && guard-- > 0)
        {
            if (TryApplyGposAt(lookup, glyphs, i, depth, out int next))
                i = Math.Max(next, i + 1);
            else
                i++;
        }
    }

    // ── GSUB ─────────────────────────────────────────────────────────────────

    private bool TryApplyGsubAt(OpenTypeLookup lookup, List<ShapedGlyphItem> glyphs,
        int index, int depth, out int nextIndex)
    {
        nextIndex = index + 1;
        if (depth > 6)
            return false;
        ReadOnlySpan<byte> font = _face.Bytes.Span;
        foreach (int subOffset in lookup.SubtableOffsets)
        {
            if (subOffset < 0)
                continue;
            ushort type = lookup.Type;
            int offset = subOffset;
            if (type == 7)
            {
                // Extension: format(2) extensionLookupType(2) extensionOffset(4)
                type = SfntRead.U16(font, subOffset + 2);
                offset = SfntRead.Offset32(font, subOffset, subOffset + 4);
                if (offset < 0)
                    continue;
            }

            bool applied = type switch
            {
                1 => TrySingleSubst(font, offset, glyphs, index),
                2 => TryMultipleSubst(font, offset, glyphs, index, out nextIndex),
                3 => TryAlternateSubst(font, offset, glyphs, index),
                4 => TryLigatureSubst(font, offset, lookup, glyphs, index, out nextIndex),
                5 => TryContext(font, offset, lookup, glyphs, index, chaining: false,
                        isGpos: false, depth, out nextIndex),
                6 => TryContext(font, offset, lookup, glyphs, index, chaining: true,
                        isGpos: false, depth, out nextIndex),
                8 => TryReverseChaining(font, offset, lookup, glyphs, index),
                _ => false,
            };
            if (applied)
                return true;
            nextIndex = index + 1;
        }
        return false;
    }

    private void SetGlyph(ShapedGlyphItem item, ushort gid)
    {
        item.Gid = gid;
        item.Advance = _face.AdvanceFUnits(gid);
    }

    private bool TrySingleSubst(ReadOnlySpan<byte> font, int offset,
        List<ShapedGlyphItem> glyphs, int index)
    {
        ushort format = SfntRead.U16(font, offset);
        OpenTypeCoverage? coverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        if (coverage is null)
            return false;
        int coverageIndex = coverage.IndexOf(glyphs[index].Gid);
        if (coverageIndex < 0)
            return false;
        if (format == 1)
        {
            short delta = SfntRead.I16(font, offset + 4);
            SetGlyph(glyphs[index], (ushort)((glyphs[index].Gid + delta) & 0xFFFF));
            return true;
        }
        if (format == 2)
        {
            int count = SfntRead.U16(font, offset + 4);
            if (coverageIndex >= count)
                return false;
            SetGlyph(glyphs[index], SfntRead.U16(font, offset + 6 + coverageIndex * 2));
            return true;
        }
        return false;
    }

    private bool TryMultipleSubst(ReadOnlySpan<byte> font, int offset,
        List<ShapedGlyphItem> glyphs, int index, out int nextIndex)
    {
        nextIndex = index + 1;
        OpenTypeCoverage? coverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        if (coverage is null)
            return false;
        int coverageIndex = coverage.IndexOf(glyphs[index].Gid);
        int sequenceCount = SfntRead.U16(font, offset + 4);
        if (coverageIndex < 0 || coverageIndex >= sequenceCount)
            return false;
        int sequenceOff = SfntRead.Offset16(font, offset, offset + 6 + coverageIndex * 2);
        if (sequenceOff < 0)
            return false;
        int glyphCount = SfntRead.U16(font, sequenceOff);
        if (glyphCount == 0)
            return false;

        ShapedGlyphItem original = glyphs[index];
        var replacement = new List<ShapedGlyphItem>(glyphCount);
        for (int k = 0; k < glyphCount; k++)
        {
            ushort gid = SfntRead.U16(font, sequenceOff + 2 + k * 2);
            replacement.Add(new ShapedGlyphItem
            {
                Gid = gid,
                // First component carries the logical cluster; the rest extract as
                // nothing, so decomposition never duplicates the author's text.
                Cluster = k == 0 ? original.Cluster : [],
                Advance = _face.AdvanceFUnits(gid),
                ArabicForm = original.ArabicForm,
            });
        }
        glyphs.RemoveAt(index);
        glyphs.InsertRange(index, replacement);
        nextIndex = index + glyphCount;
        return true;
    }

    private bool TryAlternateSubst(ReadOnlySpan<byte> font, int offset,
        List<ShapedGlyphItem> glyphs, int index)
    {
        OpenTypeCoverage? coverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        if (coverage is null)
            return false;
        int coverageIndex = coverage.IndexOf(glyphs[index].Gid);
        int setCount = SfntRead.U16(font, offset + 4);
        if (coverageIndex < 0 || coverageIndex >= setCount)
            return false;
        int setOff = SfntRead.Offset16(font, offset, offset + 6 + coverageIndex * 2);
        if (setOff < 0 || SfntRead.U16(font, setOff) == 0)
            return false;
        // No user alternate selection in print layout: first alternate wins.
        SetGlyph(glyphs[index], SfntRead.U16(font, setOff + 2));
        return true;
    }

    private bool TryLigatureSubst(ReadOnlySpan<byte> font, int offset, OpenTypeLookup lookup,
        List<ShapedGlyphItem> glyphs, int index, out int nextIndex)
    {
        nextIndex = index + 1;
        OpenTypeCoverage? coverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        if (coverage is null)
            return false;
        int coverageIndex = coverage.IndexOf(glyphs[index].Gid);
        int setCount = SfntRead.U16(font, offset + 4);
        if (coverageIndex < 0 || coverageIndex >= setCount)
            return false;
        int setOff = SfntRead.Offset16(font, offset, offset + 6 + coverageIndex * 2);
        if (setOff < 0)
            return false;
        int ligatureCount = SfntRead.U16(font, setOff);

        // Longest match wins; font order breaks ties (ligature sets are usually
        // already longest-first, but do not rely on it for ZWJ emoji sequences).
        int bestLigatureOff = -1;
        int bestComponentCount = 0;
        List<int>? bestMatched = null;
        for (int l = 0; l < ligatureCount; l++)
        {
            int ligOff = SfntRead.Offset16(font, setOff, setOff + 2 + l * 2);
            if (ligOff < 0)
                continue;
            int componentCount = SfntRead.U16(font, ligOff + 2);
            if (componentCount < 2 || componentCount <= bestComponentCount)
                continue;
            var matched = new List<int> { index };
            int cursor = index;
            bool ok = true;
            for (int c = 1; c < componentCount; c++)
            {
                ushort wanted = SfntRead.U16(font, ligOff + 2 + c * 2);
                cursor = NextNonIgnored(lookup, glyphs, cursor + 1);
                if (cursor < 0 || glyphs[cursor].Gid != wanted)
                {
                    ok = false;
                    break;
                }
                matched.Add(cursor);
            }
            if (ok)
            {
                bestLigatureOff = ligOff;
                bestComponentCount = componentCount;
                bestMatched = matched;
            }
        }
        if (bestMatched is null)
            return false;

        ushort ligatureGid = SfntRead.U16(font, bestLigatureOff);
        var cluster = new List<int>();
        for (int m = index; m <= bestMatched[^1]; m++)
            cluster.AddRange(glyphs[m].Cluster);

        ShapedGlyphItem first = glyphs[index];
        first.Cluster = cluster.ToArray();
        SetGlyph(first, ligatureGid);
        // Remove consumed components; ignored glyphs (marks) between components stay,
        // now following the ligature glyph.
        for (int m = bestMatched.Count - 1; m >= 1; m--)
            glyphs.RemoveAt(bestMatched[m]);
        nextIndex = bestMatched[^1] - (bestMatched.Count - 2);
        return true;
    }

    private bool TryReverseChaining(ReadOnlySpan<byte> font, int offset, OpenTypeLookup lookup,
        List<ShapedGlyphItem> glyphs, int index)
    {
        OpenTypeCoverage? coverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        if (coverage is null)
            return false;
        int coverageIndex = coverage.IndexOf(glyphs[index].Gid);
        if (coverageIndex < 0)
            return false;
        int pos = offset + 4;
        int backtrackCount = SfntRead.U16(font, pos);
        pos += 2;
        var backtrack = new OpenTypeCoverage?[backtrackCount];
        for (int k = 0; k < backtrackCount; k++)
            backtrack[k] = Coverage(SfntRead.Offset16(font, offset, pos + k * 2));
        pos += backtrackCount * 2;
        int lookaheadCount = SfntRead.U16(font, pos);
        pos += 2;
        var lookahead = new OpenTypeCoverage?[lookaheadCount];
        for (int k = 0; k < lookaheadCount; k++)
            lookahead[k] = Coverage(SfntRead.Offset16(font, offset, pos + k * 2));
        pos += lookaheadCount * 2;
        int glyphCount = SfntRead.U16(font, pos);
        if (coverageIndex >= glyphCount)
            return false;
        ushort substitute = SfntRead.U16(font, pos + 2 + coverageIndex * 2);

        if (!MatchBacktrack(lookup, glyphs, index,
                backtrack.Select(c => (Func<ushort, bool>)(gid => c?.Covers(gid) ?? false)).ToArray()))
            return false;
        if (!MatchLookahead(lookup, glyphs, index + 1,
                lookahead.Select(c => (Func<ushort, bool>)(gid => c?.Covers(gid) ?? false)).ToArray()))
            return false;
        SetGlyph(glyphs[index], substitute);
        return true;
    }

    // ── Contextual / chaining contextual (shared GSUB + GPOS) ────────────────

    private sealed record ContextRule(
        Func<ushort, bool>[] Backtrack,
        Func<ushort, bool>[] Input,
        Func<ushort, bool>[] Lookahead,
        (int SequenceIndex, int LookupIndex)[] Records);

    private bool TryContext(ReadOnlySpan<byte> font, int offset, OpenTypeLookup lookup,
        List<ShapedGlyphItem> glyphs, int index, bool chaining, bool isGpos, int depth,
        out int nextIndex)
    {
        nextIndex = index + 1;
        foreach (ContextRule rule in ParseContextRules(font, offset, chaining, glyphs[index].Gid))
        {
            if (rule.Input.Length == 0 || !rule.Input[0](glyphs[index].Gid))
                continue;
            if (!MatchBacktrack(lookup, glyphs, index, rule.Backtrack))
                continue;

            var matched = new List<int> { index };
            int cursor = index;
            bool ok = true;
            for (int k = 1; k < rule.Input.Length; k++)
            {
                cursor = NextNonIgnored(lookup, glyphs, cursor + 1);
                if (cursor < 0 || !rule.Input[k](glyphs[cursor].Gid))
                {
                    ok = false;
                    break;
                }
                matched.Add(cursor);
            }
            if (!ok)
                continue;
            if (!MatchLookahead(lookup, glyphs, matched[^1] + 1, rule.Lookahead))
                continue;

            // Rule matches: apply nested lookups at their input positions. A rule with
            // no records is a blocking rule — it consumes the input and stops here.
            int delta = 0;
            foreach ((int sequenceIndex, int lookupIndex) in
                     rule.Records.OrderBy(r => r.SequenceIndex))
            {
                if (sequenceIndex < 0 || sequenceIndex >= matched.Count)
                    continue;
                int position = matched[sequenceIndex] + delta;
                if (position < 0 || position >= glyphs.Count)
                    continue;
                int before = glyphs.Count;
                if (isGpos)
                {
                    if (_gpos is not null && lookupIndex < _gpos.Lookups.Count)
                        TryApplyGposAt(_gpos.Lookups[lookupIndex], glyphs, position,
                            depth + 1, out _);
                }
                else
                {
                    if (_gsub is not null && lookupIndex < _gsub.Lookups.Count)
                        TryApplyGsubAt(_gsub.Lookups[lookupIndex], glyphs, position,
                            depth + 1, out _);
                }
                delta += glyphs.Count - before;
            }
            nextIndex = matched[^1] + 1 + delta;
            return true;
        }
        return false;
    }

    private List<ContextRule> ParseContextRules(ReadOnlySpan<byte> font, int offset,
        bool chaining, ushort firstGid)
    {
        ushort format = SfntRead.U16(font, offset);
        if (format == 3)
        {
            int pos = offset + 2;
            Func<ushort, bool>[] backtrack = [];
            if (chaining)
            {
                int count = SfntRead.U16(font, pos);
                pos += 2;
                backtrack = new Func<ushort, bool>[count];
                for (int k = 0; k < count; k++)
                {
                    OpenTypeCoverage? cov = Coverage(SfntRead.Offset16(font, offset, pos + k * 2));
                    backtrack[k] = gid => cov?.Covers(gid) ?? false;
                }
                pos += count * 2;
            }
            int inputCount = SfntRead.U16(font, pos);
            pos += 2;
            // Context format 3 stores lookupCount before the input coverages;
            // chaining format 3 stores it after the lookahead coverages.
            int contextLookupCount = chaining ? 0 : SfntRead.U16(font, pos);
            if (!chaining)
                pos += 2;
            var input = new Func<ushort, bool>[inputCount];
            for (int k = 0; k < inputCount; k++)
            {
                OpenTypeCoverage? cov = Coverage(SfntRead.Offset16(font, offset, pos + k * 2));
                input[k] = gid => cov?.Covers(gid) ?? false;
            }
            pos += inputCount * 2;
            Func<ushort, bool>[] lookahead = [];
            if (chaining)
            {
                int count = SfntRead.U16(font, pos);
                pos += 2;
                lookahead = new Func<ushort, bool>[count];
                for (int k = 0; k < count; k++)
                {
                    OpenTypeCoverage? cov = Coverage(SfntRead.Offset16(font, offset, pos + k * 2));
                    lookahead[k] = gid => cov?.Covers(gid) ?? false;
                }
                pos += count * 2;
            }
            int lookupCount = chaining ? SfntRead.U16(font, pos) : contextLookupCount;
            (int, int)[] records = ParseLookupRecords(
                font, chaining ? pos + 2 : pos, lookupCount);
            return [new ContextRule(backtrack, input, lookahead, records)];
        }

        if (format is not (1 or 2))
            return [];

        OpenTypeCoverage? coverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        if (coverage is null || !coverage.Covers(firstGid))
            return [];

        OpenTypeClassDef? backtrackClass = null, inputClass = null, lookaheadClass = null;
        int ruleSetCountPos;
        if (format == 2)
        {
            if (chaining)
            {
                backtrackClass = ClassDef(SfntRead.Offset16(font, offset, offset + 4));
                inputClass = ClassDef(SfntRead.Offset16(font, offset, offset + 6));
                lookaheadClass = ClassDef(SfntRead.Offset16(font, offset, offset + 8));
                ruleSetCountPos = offset + 10;
            }
            else
            {
                inputClass = ClassDef(SfntRead.Offset16(font, offset, offset + 4));
                ruleSetCountPos = offset + 6;
            }
        }
        else
        {
            ruleSetCountPos = offset + 4;
        }

        int ruleSetCount = SfntRead.U16(font, ruleSetCountPos);
        int ruleSetIndex = format == 1
            ? coverage.IndexOf(firstGid)
            : inputClass?.ClassOf(firstGid) ?? 0;
        if (ruleSetIndex < 0 || ruleSetIndex >= ruleSetCount)
            return [];
        int ruleSetOff = SfntRead.Offset16(font, offset, ruleSetCountPos + 2 + ruleSetIndex * 2);
        if (ruleSetOff < 0)
            return [];
        var rules = new List<ContextRule>();
        int ruleCount = SfntRead.U16(font, ruleSetOff);
        for (int r = 0; r < ruleCount; r++)
        {
            int ruleOff = SfntRead.Offset16(font, ruleSetOff, ruleSetOff + 2 + r * 2);
            if (ruleOff < 0)
                continue;
            ContextRule? rule = ParseContextRule(font, ruleOff, format, chaining,
                backtrackClass, inputClass, lookaheadClass);
            if (rule is not null)
                rules.Add(rule);
        }
        return rules;
    }

    private ContextRule? ParseContextRule(ReadOnlySpan<byte> font, int offset, ushort format,
        bool chaining, OpenTypeClassDef? backtrackClass, OpenTypeClassDef? inputClass,
        OpenTypeClassDef? lookaheadClass)
    {
        int pos = offset;
        Func<ushort, bool>[] backtrack = [];
        if (chaining)
        {
            int count = SfntRead.U16(font, pos);
            pos += 2;
            backtrack = new Func<ushort, bool>[count];
            for (int k = 0; k < count; k++)
            {
                ushort value = SfntRead.U16(font, pos + k * 2);
                backtrack[k] = format == 1
                    ? gid => gid == value
                    : gid => (backtrackClass?.ClassOf(gid) ?? 0) == value;
            }
            pos += count * 2;
        }

        int glyphCount = SfntRead.U16(font, pos);
        int lookupCount = SfntRead.U16(font, pos + 2);
        pos += 4;
        if (glyphCount == 0)
            return null;
        var input = new Func<ushort, bool>[glyphCount];
        input[0] = _ => true; // first glyph already coverage/class matched
        if (format == 2 && inputClass is not null)
        {
            ushort firstClass = (ushort)0; // placeholder, replaced below by caller check
            _ = firstClass;
        }
        for (int k = 1; k < glyphCount; k++)
        {
            ushort value = SfntRead.U16(font, pos + (k - 1) * 2);
            input[k] = format == 1
                ? gid => gid == value
                : gid => (inputClass?.ClassOf(gid) ?? 0) == value;
        }
        pos += (glyphCount - 1) * 2;

        Func<ushort, bool>[] lookahead = [];
        if (chaining)
        {
            int count = SfntRead.U16(font, pos);
            pos += 2;
            lookahead = new Func<ushort, bool>[count];
            for (int k = 0; k < count; k++)
            {
                ushort value = SfntRead.U16(font, pos + k * 2);
                lookahead[k] = format == 1
                    ? gid => gid == value
                    : gid => (lookaheadClass?.ClassOf(gid) ?? 0) == value;
            }
            pos += count * 2;
        }

        (int, int)[] records = ParseLookupRecords(font, pos, lookupCount);
        return new ContextRule(backtrack, input, lookahead, records);
    }

    private static (int, int)[] ParseLookupRecords(ReadOnlySpan<byte> font, int pos, int count)
    {
        var records = new (int, int)[count];
        for (int k = 0; k < count; k++)
        {
            records[k] = (SfntRead.U16(font, pos + k * 4),
                SfntRead.U16(font, pos + 2 + k * 4));
        }
        return records;
    }

    private int NextNonIgnored(OpenTypeLookup lookup, List<ShapedGlyphItem> glyphs, int from)
    {
        for (int i = from; i < glyphs.Count; i++)
        {
            if (!IsIgnored(lookup, glyphs[i]))
                return i;
        }
        return -1;
    }

    private bool MatchBacktrack(OpenTypeLookup lookup, List<ShapedGlyphItem> glyphs,
        int index, Func<ushort, bool>[] backtrack)
    {
        // backtrack[0] is the glyph closest to the input sequence.
        int cursor = index;
        for (int k = 0; k < backtrack.Length; k++)
        {
            int found = -1;
            for (int i = cursor - 1; i >= 0; i--)
            {
                if (!IsIgnored(lookup, glyphs[i]))
                {
                    found = i;
                    break;
                }
            }
            if (found < 0 || !backtrack[k](glyphs[found].Gid))
                return false;
            cursor = found;
        }
        return true;
    }

    private bool MatchLookahead(OpenTypeLookup lookup, List<ShapedGlyphItem> glyphs,
        int from, Func<ushort, bool>[] lookahead)
    {
        int cursor = from;
        for (int k = 0; k < lookahead.Length; k++)
        {
            int found = NextNonIgnored(lookup, glyphs, cursor);
            if (found < 0 || !lookahead[k](glyphs[found].Gid))
                return false;
            cursor = found + 1;
        }
        return true;
    }

    // ── GPOS ─────────────────────────────────────────────────────────────────

    private bool TryApplyGposAt(OpenTypeLookup lookup, List<ShapedGlyphItem> glyphs,
        int index, int depth, out int nextIndex)
    {
        nextIndex = index + 1;
        if (depth > 6)
            return false;
        ReadOnlySpan<byte> font = _face.Bytes.Span;
        foreach (int subOffset in lookup.SubtableOffsets)
        {
            if (subOffset < 0)
                continue;
            ushort type = lookup.Type;
            int offset = subOffset;
            if (type == 9)
            {
                type = SfntRead.U16(font, subOffset + 2);
                offset = SfntRead.Offset32(font, subOffset, subOffset + 4);
                if (offset < 0)
                    continue;
            }

            bool applied = type switch
            {
                1 => TrySingleAdjust(font, offset, glyphs, index),
                2 => TryPairAdjust(font, offset, lookup, glyphs, index, out nextIndex),
                4 => TryMarkAttach(font, offset, lookup, glyphs, index, MarkKind.Base),
                5 => TryMarkAttach(font, offset, lookup, glyphs, index, MarkKind.Ligature),
                6 => TryMarkAttach(font, offset, lookup, glyphs, index, MarkKind.Mark),
                7 => TryContext(font, offset, lookup, glyphs, index, chaining: false,
                        isGpos: true, depth, out nextIndex),
                8 => TryContext(font, offset, lookup, glyphs, index, chaining: true,
                        isGpos: true, depth, out nextIndex),
                _ => false,
            };
            if (applied)
                return true;
            nextIndex = index + 1;
        }
        return false;
    }

    private static int ValueRecordSize(ushort valueFormat)
    {
        int fields = 0;
        for (int bit = 0; bit < 8; bit++)
        {
            if ((valueFormat & (1 << bit)) != 0)
                fields++;
        }
        return fields * 2;
    }

    private readonly record struct ValueRecord(int XPlacement, int YPlacement, int XAdvance,
        int YAdvance);

    private static ValueRecord ReadValueRecord(ReadOnlySpan<byte> font, int offset,
        ushort valueFormat)
    {
        int pos = offset;
        int xPlacement = 0, yPlacement = 0, xAdvance = 0, yAdvance = 0;
        if ((valueFormat & 0x0001) != 0) { xPlacement = SfntRead.I16(font, pos); pos += 2; }
        if ((valueFormat & 0x0002) != 0) { yPlacement = SfntRead.I16(font, pos); pos += 2; }
        if ((valueFormat & 0x0004) != 0) { xAdvance = SfntRead.I16(font, pos); pos += 2; }
        if ((valueFormat & 0x0008) != 0) { yAdvance = SfntRead.I16(font, pos); pos += 2; }
        return new ValueRecord(xPlacement, yPlacement, xAdvance, yAdvance);
    }

    private static void ApplyValue(ShapedGlyphItem item, ValueRecord value)
    {
        item.XOffset += value.XPlacement;
        item.YOffset += value.YPlacement;
        item.Advance += value.XAdvance;
        // YAdvance matters only for vertical text, which the layout engine does not do.
    }

    private bool TrySingleAdjust(ReadOnlySpan<byte> font, int offset,
        List<ShapedGlyphItem> glyphs, int index)
    {
        ushort format = SfntRead.U16(font, offset);
        OpenTypeCoverage? coverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        if (coverage is null)
            return false;
        int coverageIndex = coverage.IndexOf(glyphs[index].Gid);
        if (coverageIndex < 0)
            return false;
        ushort valueFormat = SfntRead.U16(font, offset + 4);
        int recordSize = ValueRecordSize(valueFormat);
        int recordOff = format == 1
            ? offset + 6
            : offset + 8 + coverageIndex * recordSize;
        if (format == 2 && coverageIndex >= SfntRead.U16(font, offset + 6))
            return false;
        ApplyValue(glyphs[index], ReadValueRecord(font, recordOff, valueFormat));
        return true;
    }

    private bool TryPairAdjust(ReadOnlySpan<byte> font, int offset, OpenTypeLookup lookup,
        List<ShapedGlyphItem> glyphs, int index, out int nextIndex)
    {
        nextIndex = index + 1;
        ushort format = SfntRead.U16(font, offset);
        OpenTypeCoverage? coverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        if (coverage is null)
            return false;
        int coverageIndex = coverage.IndexOf(glyphs[index].Gid);
        if (coverageIndex < 0)
            return false;
        ushort valueFormat1 = SfntRead.U16(font, offset + 4);
        ushort valueFormat2 = SfntRead.U16(font, offset + 6);
        int recordSize = ValueRecordSize(valueFormat1) + ValueRecordSize(valueFormat2);

        int second = NextNonIgnored(lookup, glyphs, index + 1);
        if (second < 0)
            return false;

        if (format == 1)
        {
            int pairSetCount = SfntRead.U16(font, offset + 8);
            if (coverageIndex >= pairSetCount)
                return false;
            int pairSetOff = SfntRead.Offset16(font, offset, offset + 10 + coverageIndex * 2);
            if (pairSetOff < 0)
                return false;
            int pairCount = SfntRead.U16(font, pairSetOff);
            // Pair value records are sorted by second glyph; binary search.
            int lo = 0, hi = pairCount - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int recOff = pairSetOff + 2 + mid * (2 + recordSize);
                ushort secondGid = SfntRead.U16(font, recOff);
                if (glyphs[second].Gid < secondGid) hi = mid - 1;
                else if (glyphs[second].Gid > secondGid) lo = mid + 1;
                else
                {
                    ApplyValue(glyphs[index],
                        ReadValueRecord(font, recOff + 2, valueFormat1));
                    ApplyValue(glyphs[second],
                        ReadValueRecord(font, recOff + 2 + ValueRecordSize(valueFormat1),
                            valueFormat2));
                    nextIndex = second;
                    return true;
                }
            }
            return false;
        }

        if (format == 2)
        {
            OpenTypeClassDef? classDef1 = ClassDef(SfntRead.Offset16(font, offset, offset + 8));
            OpenTypeClassDef? classDef2 = ClassDef(SfntRead.Offset16(font, offset, offset + 10));
            int class1Count = SfntRead.U16(font, offset + 12);
            int class2Count = SfntRead.U16(font, offset + 14);
            int class1 = classDef1?.ClassOf(glyphs[index].Gid) ?? 0;
            int class2 = classDef2?.ClassOf(glyphs[second].Gid) ?? 0;
            if (class1 >= class1Count || class2 >= class2Count)
                return false;
            int recOff = offset + 16 + (class1 * class2Count + class2) * recordSize;
            ValueRecord value1 = ReadValueRecord(font, recOff, valueFormat1);
            ValueRecord value2 = ReadValueRecord(
                font, recOff + ValueRecordSize(valueFormat1), valueFormat2);
            if (value1 == default && value2 == default)
                return false;
            ApplyValue(glyphs[index], value1);
            ApplyValue(glyphs[second], value2);
            nextIndex = second;
            return true;
        }
        return false;
    }

    private enum MarkKind { Base, Ligature, Mark }

    private bool TryMarkAttach(ReadOnlySpan<byte> font, int offset, OpenTypeLookup lookup,
        List<ShapedGlyphItem> glyphs, int index, MarkKind kind)
    {
        // MarkBase/MarkLig/MarkMark share the header shape:
        // format(2) markCoverage(2) baseCoverage(2) classCount(2) markArray(2) baseArray(2)
        OpenTypeCoverage? markCoverage = Coverage(SfntRead.Offset16(font, offset, offset + 2));
        OpenTypeCoverage? baseCoverage = Coverage(SfntRead.Offset16(font, offset, offset + 4));
        if (markCoverage is null || baseCoverage is null)
            return false;
        int markCoverageIndex = markCoverage.IndexOf(glyphs[index].Gid);
        if (markCoverageIndex < 0)
            return false;
        int classCount = SfntRead.U16(font, offset + 6);
        int markArrayOff = SfntRead.Offset16(font, offset, offset + 8);
        int baseArrayOff = SfntRead.Offset16(font, offset, offset + 10);
        if (markArrayOff < 0 || baseArrayOff < 0 || classCount == 0)
            return false;

        int markCount = SfntRead.U16(font, markArrayOff);
        if (markCoverageIndex >= markCount)
            return false;
        int markRecordOff = markArrayOff + 2 + markCoverageIndex * 4;
        int markClass = SfntRead.U16(font, markRecordOff);
        if (markClass >= classCount)
            return false;
        int markAnchorOff = SfntRead.Offset16(font, markArrayOff, markRecordOff + 2);
        if (markAnchorOff < 0)
            return false;
        (int markAnchorX, int markAnchorY) = ReadAnchor(font, markAnchorOff);

        // Find the attachment base: scan backwards over marks/ignored glyphs.
        int baseIndex = -1;
        for (int i = index - 1; i >= 0; i--)
        {
            ShapedGlyphItem candidate = glyphs[i];
            if (candidate.Hidden || IsIgnored(lookup, candidate))
                continue;
            if (kind == MarkKind.Mark)
            {
                if (IsMark(candidate))
                {
                    if (baseCoverage.Covers(candidate.Gid))
                        baseIndex = i;
                    break;
                }
                break; // a base glyph intervenes: no mark-to-mark attachment
            }
            if (IsMark(candidate))
                continue;
            if (baseCoverage.Covers(candidate.Gid))
                baseIndex = i;
            break;
        }
        if (baseIndex < 0)
            return false;

        int baseCoverageIndex = baseCoverage.IndexOf(glyphs[baseIndex].Gid);
        int baseAnchorOff;
        if (kind == MarkKind.Ligature)
        {
            int ligCount = SfntRead.U16(font, baseArrayOff);
            if (baseCoverageIndex < 0 || baseCoverageIndex >= ligCount)
                return false;
            int ligAttachOff = SfntRead.Offset16(font, baseArrayOff, baseArrayOff + 2 + baseCoverageIndex * 2);
            if (ligAttachOff < 0)
                return false;
            int componentCount = SfntRead.U16(font, ligAttachOff);
            if (componentCount == 0)
                return false;
            // Attach to the last ligature component (the common case for a mark
            // following the whole ligature cluster).
            int component = componentCount - 1;
            baseAnchorOff = SfntRead.Offset16(font, ligAttachOff,
                ligAttachOff + 2 + (component * classCount + markClass) * 2);
        }
        else
        {
            int baseCount = SfntRead.U16(font, baseArrayOff);
            if (baseCoverageIndex < 0 || baseCoverageIndex >= baseCount)
                return false;
            baseAnchorOff = SfntRead.Offset16(font, baseArrayOff,
                baseArrayOff + 2 + (baseCoverageIndex * classCount + markClass) * 2);
        }
        if (baseAnchorOff < 0)
            return false;
        (int baseAnchorX, int baseAnchorY) = ReadAnchor(font, baseAnchorOff);

        // Pen positions in logical order with current advances.
        int penMark = 0, penBase = 0;
        for (int i = 0; i < index; i++)
        {
            if (i == baseIndex)
                penBase = penMark;
            penMark += glyphs[i].Advance;
        }
        ShapedGlyphItem mark = glyphs[index];
        ShapedGlyphItem baseGlyph = glyphs[baseIndex];
        mark.XOffset = penBase + baseGlyph.XOffset + baseAnchorX - markAnchorX - penMark;
        mark.YOffset = baseGlyph.YOffset + baseAnchorY - markAnchorY;
        return true;
    }

    private static (int X, int Y) ReadAnchor(ReadOnlySpan<byte> font, int offset) =>
        (SfntRead.I16(font, offset + 2), SfntRead.I16(font, offset + 4));
}
