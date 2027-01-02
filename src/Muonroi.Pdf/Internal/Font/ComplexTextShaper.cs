namespace Muonroi.Pdf.Internal.Font;

/// <summary>A shaped run: glyphs in logical order with visual draw positions.</summary>
internal sealed record ShapedRun(
    IReadOnlyList<ShapedGlyphItem> Glyphs,
    int TotalAdvanceFUnits,
    ushort UnitsPerEm);

/// <summary>
/// Complex-text shaping orchestration on top of <see cref="OpenTypeShaper"/>:
/// script detection, Arabic joining-form assignment (isol/init/medi/fina),
/// Indic orthographic-syllable reordering (pre-base matra, reph), feature-ordered
/// GSUB/GPOS application, default-ignorable hiding, and BiDi visual positioning
/// (glyphs stay in logical order for extraction; each carries its visual X).
/// </summary>
internal static class ComplexTextShaper
{
    /// <summary>
    /// True when text needs glyph-level shaping: complex scripts (Arabic, Hebrew,
    /// Indic, Thai/Lao, Tibetan, Myanmar, Khmer), Hangul jamo sequences, emoji
    /// sequences (ZWJ/VS16/keycap/skin-tone/regional indicators/astral emoji), or
    /// combining marks that need GPOS mark attachment. Plain Latin/CJK/kana/hangul
    /// syllable text keeps the existing codepoint path byte-for-byte.
    /// </summary>
    internal static bool NeedsShaping(string text) => NeedsShaping(text.AsSpan());

    internal static bool NeedsShaping(ReadOnlySpan<char> text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            if (cp is 0x200C or 0x200D or 0xFE0F or 0x20E3
                || cp is >= 0x0590 and <= 0x08FF       // Hebrew, Arabic, Syriac, Thaana, Arabic Ext
                || cp is >= 0x0900 and <= 0x0DFF       // Indic, Thai, Lao, Tibetan
                || cp is >= 0x0F00 and <= 0x109F       // Tibetan, Myanmar
                || cp is >= 0x1100 and <= 0x11FF       // Hangul jamo
                || cp is >= 0x1780 and <= 0x17FF       // Khmer
                || cp is >= 0x1F1E6 and <= 0x1F1FF     // regional indicators
                || cp is >= 0x1F3FB and <= 0x1F3FF     // emoji skin-tone modifiers
                || cp >= 0x1F000                        // astral emoji blocks
                || cp is >= 0xA960 and <= 0xA97F       // Hangul jamo Extended-A
                || cp is >= 0xD7B0 and <= 0xD7FF       // Hangul jamo Extended-B
                || cp is >= 0xE0020 and <= 0xE007F     // tag characters (subdivision flags)
                || cp is >= 0xFB50 and <= 0xFDFF       // Arabic Presentation Forms-A
                || cp is >= 0xFE70 and <= 0xFEFC)      // Arabic Presentation Forms-B
                return true;
            if (CharUnicodeInfo.GetUnicodeCategory(cp) is
                UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the glyph-level path should handle this text in this face. Arabic text
    /// in a font without GSUB joining forms but with presentation-form glyphs keeps
    /// the legacy presentation-form path, which joins correctly there.
    /// </summary>
    internal static bool ShouldShapeGlyphs(string text, TrueTypeFontFace face)
    {
        if (face.IsColorBitmapFont)
            return true;
        if (!NeedsShaping(text))
            return false;
        if (ContainsArabicLetter(text) && !face.Shaper.HasGsubFeature(["arab", "DFLT"], "medi")
            && !face.Shaper.HasGsubFeature(["arab", "DFLT"], "init"))
        {
            foreach (Rune rune in text.EnumerateRunes())
            {
                foreach (int form in BidiReorderer.PresentationForms(rune.Value))
                {
                    if (face.HasGlyph(form))
                        return false;
                }
            }
        }
        return true;
    }

    private static bool ContainsArabicLetter(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (rune.Value is >= 0x0620 and <= 0x064A or >= 0x066E and <= 0x06D3
                or >= 0x0750 and <= 0x077F or >= 0x08A0 and <= 0x08FF)
                return true;
        }
        return false;
    }

    internal static ShapedRun Shape(TrueTypeFontFace face, string text, bool baseRtl)
    {
        OpenTypeShaper shaper = face.Shaper;
        byte[] levels = BidiReorderer.ComputeLevels(text, baseRtl);

        var glyphs = new List<ShapedGlyphItem>(text.Length);
        int charIndex = 0;
        var runes = new List<Rune>();
        foreach (Rune rune in text.EnumerateRunes())
            runes.Add(rune);
        for (int r = 0; r < runes.Count; r++)
        {
            int cp = runes[r].Value;
            byte level = charIndex < levels.Length ? levels[charIndex] : (byte)0;

            // Latin/Greek/Cyrillic combining sequences compose to the precomposed
            // glyph when the font has one (HarfBuzz normalization behavior); the
            // cluster keeps the author's decomposed codepoints for extraction.
            if (cp is < 0x0500 or >= 0x1E00 and <= 0x1EFF)
            {
                int markCount = 0;
                while (r + 1 + markCount < runes.Count &&
                       CharUnicodeInfo.GetUnicodeCategory(runes[r + 1 + markCount].Value) is
                           UnicodeCategory.NonSpacingMark)
                    markCount++;
                if (markCount > 0)
                {
                    string segment = string.Concat(
                        runes.Skip(r).Take(markCount + 1).Select(x => x.ToString()));
                    string composed = segment.Normalize(NormalizationForm.FormC);
                    var composedRunes = composed.EnumerateRunes().ToList();
                    if (composedRunes.Count == 1 && composedRunes[0].Value != cp &&
                        face.HasGlyph(composedRunes[0].Value))
                    {
                        ushort composedGid = face.MapCodepointToGid(composedRunes[0].Value);
                        glyphs.Add(new ShapedGlyphItem
                        {
                            Gid = composedGid,
                            Cluster = runes.Skip(r).Take(markCount + 1)
                                .Select(x => x.Value).ToArray(),
                            Advance = face.AdvanceFUnits(composedGid),
                        });
                        for (int k = 0; k <= markCount; k++)
                            charIndex += runes[r + k].Utf16SequenceLength;
                        r += markCount;
                        continue;
                    }
                }
            }

            int glyphCp = cp;
            if ((level & 1) == 1)
                glyphCp = BidiReorderer.MirrorBracketCodepoint(cp);
            ushort gid = face.MapCodepointToGid(glyphCp);
            glyphs.Add(new ShapedGlyphItem
            {
                Gid = gid,
                Cluster = [cp],
                Advance = face.AdvanceFUnits(gid),
            });
            charIndex += runes[r].Utf16SequenceLength;
        }

        string[] scripts = ScriptTagsFor(text);
        ReorderIndicSyllables(glyphs);
        AssignIndicFeatureMasks(glyphs);
        ReorderThaiSaraAm(face, glyphs);
        AssignArabicForms(glyphs);
        HideVariationSelectors(face, glyphs);

        // GSUB in OpenType feature order for the scripts involved. Indic features run
        // in the Indic shaping order; Arabic joining forms before required ligatures;
        // emoji ZWJ/flag/keycap sequences are ccmp ligatures in Noto fonts.
        shaper.ApplyGsubFeature(scripts, "ccmp", glyphs);
        shaper.ApplyGsubFeature(scripts, "locl", glyphs);
        foreach (string feature in IndicFeatures)
        {
            Func<ShapedGlyphItem, bool>? predicate = feature switch
            {
                "half" => item => item.AllowHalfForm,
                "haln" => item => item.AllowHalant,
                _ => null,
            };
            shaper.ApplyGsubFeature(scripts, feature, glyphs, positionPredicate: predicate);
        }
        shaper.ApplyGsubFeature(scripts, "ljmo", glyphs);
        shaper.ApplyGsubFeature(scripts, "vjmo", glyphs);
        shaper.ApplyGsubFeature(scripts, "tjmo", glyphs);
        foreach (string form in ArabicFormFeatures)
            shaper.ApplyGsubFeature(scripts, form, glyphs, onlyArabicForm: form);
        shaper.ApplyGsubFeature(scripts, "rlig", glyphs);
        shaper.ApplyGsubFeature(scripts, "calt", glyphs);
        shaper.ApplyGsubFeature(scripts, "liga", glyphs);
        shaper.ApplyGsubFeature(scripts, "clig", glyphs);

        HideDefaultIgnorables(face, glyphs);

        // GPOS: distance/kerning adjustments first, then mark attachment so anchor
        // math sees final advances.
        shaper.ApplyGposFeature(scripts, "dist", glyphs);
        shaper.ApplyGposFeature(scripts, "kern", glyphs);
        shaper.ApplyGposFeature(scripts, "mark", glyphs);
        shaper.ApplyGposFeature(scripts, "mkmk", glyphs);
        shaper.ApplyGposFeature(scripts, "abvm", glyphs);
        shaper.ApplyGposFeature(scripts, "blwm", glyphs);

        int totalAdvance = AssignVisualPositions(shaper, glyphs, text, baseRtl);
        return new ShapedRun(glyphs, totalAdvance, face.UnitsPerEm);
    }

    private static readonly string[] IndicFeatures =
    [
        "nukt", "akhn", "rphf", "rkrf", "pref", "blwf", "half", "pstf", "vatu",
        "cjct", "pres", "abvs", "blws", "psts", "haln",
    ];

    private static readonly string[] ArabicFormFeatures = ["isol", "fina", "medi", "init"];

    private static string[] ScriptTagsFor(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            string? script = cp switch
            {
                >= 0x0600 and <= 0x06FF or >= 0x0750 and <= 0x077F
                    or >= 0x08A0 and <= 0x08FF or >= 0xFB50 and <= 0xFDFF => "arab",
                >= 0x0590 and <= 0x05FF => "hebr",
                >= 0x0900 and <= 0x097F => "dev2",
                >= 0x0980 and <= 0x09FF => "bng2",
                >= 0x0A00 and <= 0x0A7F => "gur2",
                >= 0x0A80 and <= 0x0AFF => "gjr2",
                >= 0x0B00 and <= 0x0B7F => "ory2",
                >= 0x0B80 and <= 0x0BFF => "tml2",
                >= 0x0C00 and <= 0x0C7F => "tel2",
                >= 0x0C80 and <= 0x0CFF => "knd2",
                >= 0x0D00 and <= 0x0D7F => "mlm2",
                >= 0x0E00 and <= 0x0E7F => "thai",
                >= 0x0E80 and <= 0x0EFF => "lao ",
                >= 0x1100 and <= 0x11FF or >= 0xAC00 and <= 0xD7FF => "hang",
                >= 0x3040 and <= 0x30FF => "kana",
                _ => null,
            };
            if (script is not null)
            {
                // dev2 fonts also register deva; try the v2 tag first, then v1.
                return script == "dev2"
                    ? ["dev2", "deva", "DFLT", "latn"]
                    : [script, "DFLT", "latn"];
            }
        }
        return ["latn", "DFLT"];
    }

    // Variation selectors and tag characters are hidden before GSUB so ligatures
    // that do not list them as components (keycap digit+U+20E3, heart) still match
    // across them; the ligature cluster keeps their codepoints for extraction.
    private static void HideVariationSelectors(TrueTypeFontFace face,
        List<ShapedGlyphItem> glyphs)
    {
        ushort spaceGid = face.MapCodepointToGid(' ');
        foreach (ShapedGlyphItem item in glyphs)
        {
            if (item.Cluster.Length != 1)
                continue;
            int cp = item.Cluster[0];
            if (cp is >= 0xFE00 and <= 0xFE0F or >= 0xE0020 and <= 0xE007F
                or >= 0xE0100 and <= 0xE01EF)
            {
                item.Hidden = true;
                item.Advance = 0;
                item.Gid = spaceGid;
            }
        }
    }

    private static void HideDefaultIgnorables(TrueTypeFontFace face,
        List<ShapedGlyphItem> glyphs)
    {
        ushort spaceGid = face.MapCodepointToGid(' ');
        ShapedGlyphItem? previousVisible = null;
        foreach (ShapedGlyphItem item in glyphs)
        {
            if (item.Cluster.Length == 1)
            {
                int cp = item.Cluster[0];
                if (cp is 0x200C or 0x200D or 0x2060 or 0xFEFF or 0x00AD
                    or >= 0xFE00 and <= 0xFE0F or >= 0xE0020 and <= 0xE007F
                    or >= 0xE0100 and <= 0xE01EF)
                {
                    item.Hidden = true;
                    item.Advance = 0;
                    item.XOffset = 0;
                    item.YOffset = 0;
                    item.Gid = spaceGid;
                    // Keep the codepoint in extraction via the preceding glyph's
                    // cluster (e.g. heart+VS16, half-form+ZWJ) instead of relying
                    // on a ToUnicode entry for the space glyph.
                    if (previousVisible is not null)
                    {
                        if (!previousVisible.Cluster.Contains(cp))
                            previousVisible.Cluster = [.. previousVisible.Cluster, cp];
                        item.Cluster = [];
                    }
                    continue;
                }
            }
            if (!item.Hidden)
                previousVisible = item;
        }
    }

    // Thai sara am (U+0E33) decomposes to nikhahit + sara aa; a preceding tone mark
    // stacks above the nikhahit (small tone variant), so it must sit between the
    // two components before GSUB/GPOS run.
    private static void ReorderThaiSaraAm(TrueTypeFontFace face, List<ShapedGlyphItem> glyphs)
    {
        ushort nikhahitGid = face.MapCodepointToGid(0x0E4D);
        ushort saraAaGid = face.MapCodepointToGid(0x0E32);
        if (nikhahitGid == 0 || saraAaGid == 0)
            return;
        for (int i = 1; i < glyphs.Count; i++)
        {
            if (SingleCp(glyphs[i]) != 0x0E33 ||
                SingleCp(glyphs[i - 1]) is not (>= 0x0E48 and <= 0x0E4B))
                continue;
            ShapedGlyphItem tone = glyphs[i - 1];
            glyphs[i - 1] = new ShapedGlyphItem
            {
                Gid = nikhahitGid,
                Cluster = [0x0E33],
                Advance = face.AdvanceFUnits(nikhahitGid),
            };
            glyphs[i] = tone;
            glyphs.Insert(i + 1, new ShapedGlyphItem
            {
                Gid = saraAaGid,
                Cluster = [],
                Advance = face.AdvanceFUnits(saraAaGid),
            });
            i++;
        }
    }

    private static void AssignIndicFeatureMasks(List<ShapedGlyphItem> glyphs)
    {
        for (int i = 0; i < glyphs.Count; i++)
        {
            int cp = SingleCp(glyphs[i]);
            int block = cp >= 0 ? IndicBlockStart(cp) : -1;
            if (block < 0)
                continue;
            int virama = block + 0x4D;
            if (IsIndicConsonant(cp) && i + 1 < glyphs.Count &&
                SingleCp(glyphs[i + 1]) == virama)
            {
                int after = i + 2 < glyphs.Count ? SingleCp(glyphs[i + 2]) : -1;
                glyphs[i].AllowHalfForm = IsIndicConsonant(after) || after == 0x200D;
            }
            if (cp == virama)
            {
                int after = i + 1 < glyphs.Count ? SingleCp(glyphs[i + 1]) : -1;
                glyphs[i].AllowHalant = !IsIndicConsonant(after) && after != 0x200D;
            }
        }
    }

    // ── BiDi visual positioning ──────────────────────────────────────────────

    private static int AssignVisualPositions(OpenTypeShaper shaper,
        List<ShapedGlyphItem> glyphs, string text, bool baseRtl)
    {
        // Logical pen positions.
        var logicalPen = new int[glyphs.Count];
        int pen = 0;
        for (int i = 0; i < glyphs.Count; i++)
        {
            logicalPen[i] = pen;
            pen += glyphs[i].Advance;
        }
        int totalAdvance = pen;

        byte[] textLevels = BidiReorderer.ComputeLevels(text, baseRtl);
        bool anyOddLevel = false;
        foreach (byte level in textLevels)
        {
            if ((level & 1) == 1)
                anyOddLevel = true;
        }
        if (!anyOddLevel)
        {
            for (int i = 0; i < glyphs.Count; i++)
                glyphs[i].VisualDrawX = logicalPen[i] + glyphs[i].XOffset;
            return totalAdvance;
        }

        // Group each base glyph with its following marks/hidden glyphs so mark
        // offsets (computed against the base) survive visual reordering. A glyph
        // produced by decomposition/ligature keeps the level of its first cluster
        // codepoint; glyphs with an empty cluster inherit the previous level.
        var groupStart = new List<int>();
        var groupLevel = new List<byte>();
        var levelByCodepoint = new Dictionary<int, byte>();
        {
            int charIndex = 0;
            byte[] levels = textLevels;
            foreach (Rune rune in text.EnumerateRunes())
            {
                if (charIndex < levels.Length)
                    levelByCodepoint.TryAdd(rune.Value, levels[charIndex]);
                charIndex += rune.Utf16SequenceLength;
            }
        }
        byte lastLevel = 0;
        for (int i = 0; i < glyphs.Count; i++)
        {
            ShapedGlyphItem item = glyphs[i];
            if (item.Cluster.Length > 0 &&
                levelByCodepoint.TryGetValue(item.Cluster[0], out byte lvl))
                lastLevel = lvl;
            bool attaches = i > 0 && (item.Hidden || shaper.IsMark(item));
            if (!attaches)
            {
                groupStart.Add(i);
                groupLevel.Add(lastLevel);
            }
        }
        groupStart.Add(glyphs.Count);

        int groupCount = groupLevel.Count;
        var groupAdvance = new int[groupCount];
        var groupLogicalPen = new int[groupCount];
        for (int g = 0; g < groupCount; g++)
        {
            groupLogicalPen[g] = logicalPen[groupStart[g]];
            int advance = 0;
            for (int i = groupStart[g]; i < groupStart[g + 1]; i++)
                advance += glyphs[i].Advance;
            groupAdvance[g] = advance;
        }

        // UAX #9 L2: reverse contiguous group runs from the highest level down to 1.
        var visualOrder = new List<int>(groupCount);
        for (int g = 0; g < groupCount; g++)
            visualOrder.Add(g);
        byte maxLevel = 0;
        foreach (byte level in groupLevel)
            maxLevel = Math.Max(maxLevel, level);
        for (int level = maxLevel; level >= 1; level--)
        {
            int i = 0;
            while (i < visualOrder.Count)
            {
                if (groupLevel[visualOrder[i]] < level)
                {
                    i++;
                    continue;
                }
                int start = i;
                while (i < visualOrder.Count && groupLevel[visualOrder[i]] >= level)
                    i++;
                visualOrder.Reverse(start, i - start);
            }
        }

        var groupVisualPen = new int[groupCount];
        int visualPen = 0;
        foreach (int g in visualOrder)
        {
            groupVisualPen[g] = visualPen;
            visualPen += groupAdvance[g];
        }

        for (int g = 0; g < groupCount; g++)
        {
            for (int i = groupStart[g]; i < groupStart[g + 1]; i++)
            {
                int logicalDraw = logicalPen[i] + glyphs[i].XOffset;
                glyphs[i].VisualDrawX =
                    groupVisualPen[g] + (logicalDraw - groupLogicalPen[g]);
            }
        }
        return totalAdvance;
    }

    // ── Arabic joining ───────────────────────────────────────────────────────

    private enum JoiningType { NonJoining, RightJoining, DualJoining, Transparent, JoinCausing }

    private static JoiningType ArabicJoiningType(int cp)
    {
        if (cp == 0x0640 || cp == 0x200D)
            return JoiningType.JoinCausing;
        if (cp is >= 0x0610 and <= 0x061A or >= 0x064B and <= 0x065F or 0x0670
            or >= 0x06D6 and <= 0x06DC or >= 0x06DF and <= 0x06E4 or 0x06E7 or 0x06E8
            or >= 0x06EA and <= 0x06ED or >= 0x08D3 and <= 0x08E1 or >= 0x08E3 and <= 0x08FF)
            return JoiningType.Transparent;
        if (cp is >= 0x0622 and <= 0x0625 or 0x0627 or 0x0629
            or >= 0x062F and <= 0x0632 or 0x0648 or 0x0649
            or >= 0x0671 and <= 0x0677 or >= 0x0688 and <= 0x0699
            or >= 0x06C0 and <= 0x06CB or 0x06CD or 0x06CF
            or 0x06D2 or 0x06D3 or 0x06D5 or 0x06EE or 0x06EF
            or 0x06FA or 0x06FC or 0x06FF)
            return JoiningType.RightJoining;
        if (cp is 0x0626 or 0x0628 or >= 0x062A and <= 0x062E
            or >= 0x0633 and <= 0x063A or >= 0x0641 and <= 0x0647 or 0x064A
            or 0x066E or 0x066F or >= 0x0678 and <= 0x0687
            or >= 0x069A and <= 0x06BF or 0x06CC or 0x06CE or 0x06D0 or 0x06FB
            or >= 0x0750 and <= 0x077F or >= 0x0870 and <= 0x089F
            or >= 0x08A0 and <= 0x08C9)
            return JoiningType.DualJoining;
        return JoiningType.NonJoining;
    }

    private static void AssignArabicForms(List<ShapedGlyphItem> glyphs)
    {
        for (int i = 0; i < glyphs.Count; i++)
        {
            if (glyphs[i].Cluster.Length != 1)
                continue;
            int cp = glyphs[i].Cluster[0];
            JoiningType type = ArabicJoiningType(cp);
            if (type is not (JoiningType.DualJoining or JoiningType.RightJoining))
                continue;

            bool joinPrev = false;
            for (int k = i - 1; k >= 0; k--)
            {
                if (glyphs[k].Cluster.Length != 1)
                    break;
                int prevCp = glyphs[k].Cluster[0];
                JoiningType prevType = ArabicJoiningType(prevCp);
                if (prevType == JoiningType.Transparent)
                    continue;
                joinPrev = prevType is JoiningType.DualJoining or JoiningType.JoinCausing;
                break;
            }

            bool joinNext = false;
            if (type == JoiningType.DualJoining)
            {
                for (int k = i + 1; k < glyphs.Count; k++)
                {
                    if (glyphs[k].Cluster.Length != 1)
                        break;
                    int nextCp = glyphs[k].Cluster[0];
                    JoiningType nextType = ArabicJoiningType(nextCp);
                    if (nextType == JoiningType.Transparent)
                        continue;
                    joinNext = nextType is JoiningType.DualJoining
                        or JoiningType.RightJoining or JoiningType.JoinCausing;
                    break;
                }
            }

            glyphs[i].ArabicForm = (joinPrev, joinNext) switch
            {
                (true, true) => "medi",
                (true, false) => "fina",
                (false, true) => "init",
                (false, false) => "isol",
            };
        }
    }

    // ── Indic syllable reordering ────────────────────────────────────────────

    private static int IndicBlockStart(int cp) => cp switch
    {
        >= 0x0900 and <= 0x097F => 0x0900, // Devanagari
        >= 0x0980 and <= 0x09FF => 0x0980, // Bengali
        >= 0x0A00 and <= 0x0A7F => 0x0A00, // Gurmukhi
        >= 0x0A80 and <= 0x0AFF => 0x0A80, // Gujarati
        >= 0x0B00 and <= 0x0B7F => 0x0B00, // Oriya
        >= 0x0B80 and <= 0x0BFF => 0x0B80, // Tamil
        >= 0x0C00 and <= 0x0C7F => 0x0C00, // Telugu
        >= 0x0C80 and <= 0x0CFF => 0x0C80, // Kannada
        >= 0x0D00 and <= 0x0D7F => 0x0D00, // Malayalam
        _ => -1,
    };

    private static bool IsIndicConsonant(int cp)
    {
        int block = IndicBlockStart(cp);
        if (block < 0)
            return false;
        int offset = cp - block;
        return offset is >= 0x15 and <= 0x39 or >= 0x58 and <= 0x5F or >= 0x78 and <= 0x7F;
    }

    private static bool IsPreBaseMatra(int cp)
    {
        int block = IndicBlockStart(cp);
        if (block < 0)
            return false;
        int offset = cp - block;
        return block switch
        {
            0x0900 => offset == 0x3F,                          // Devanagari i
            0x0980 => offset is 0x3F or 0x47 or 0x48,          // Bengali i, e, ai
            0x0A00 => offset == 0x3F,                          // Gurmukhi i
            0x0A80 => offset is 0x3F or 0x47 or 0x48,          // Gujarati i, e, ai
            0x0B00 => offset is 0x3F or 0x47 or 0x48,          // Oriya i, e, ai
            0x0B80 => offset is 0x46 or 0x47 or 0x48,          // Tamil e, ee, ai
            0x0C80 => offset is 0x46 or 0x47 or 0x48,          // Kannada e, ee, ai
            0x0D00 => offset is 0x46 or 0x47 or 0x48,          // Malayalam e, ee, ai
            _ => false,
        };
    }

    private static int SingleCp(ShapedGlyphItem item) =>
        item.Cluster.Length == 1 ? item.Cluster[0] : -1;

    /// <summary>
    /// Reorders each Indic orthographic syllable before GSUB: a syllable-initial
    /// Ra+virama (reph) moves to the syllable end, and a pre-base matra (Devanagari
    /// i-matra and equivalents) moves before the consonant cluster. Conjunct/half
    /// forms themselves are GSUB ligatures applied afterwards.
    /// </summary>
    private static void ReorderIndicSyllables(List<ShapedGlyphItem> glyphs)
    {
        int i = 0;
        while (i < glyphs.Count)
        {
            int cp = SingleCp(glyphs[i]);
            int block = cp >= 0 ? IndicBlockStart(cp) : -1;
            if (block < 0 || !IsIndicConsonant(cp))
            {
                i++;
                continue;
            }
            int virama = block + 0x4D;
            int nukta = block + 0x3C;
            int ra = block + 0x30;

            // Consonant cluster: C (nukta)? (virama (ZWJ|ZWNJ)? C (nukta)?)*
            // with an optional trailing virama (+ joiner).
            int clusterEnd = i + 1;
            while (true)
            {
                if (clusterEnd < glyphs.Count && SingleCp(glyphs[clusterEnd]) == nukta)
                    clusterEnd++;
                if (clusterEnd < glyphs.Count && SingleCp(glyphs[clusterEnd]) == virama)
                {
                    int afterVirama = clusterEnd + 1;
                    if (afterVirama < glyphs.Count &&
                        SingleCp(glyphs[afterVirama]) is 0x200C or 0x200D)
                        afterVirama++;
                    if (afterVirama < glyphs.Count &&
                        IsIndicConsonant(SingleCp(glyphs[afterVirama])))
                    {
                        clusterEnd = afterVirama + 1;
                        continue;
                    }
                    clusterEnd = afterVirama; // trailing halant (+ joiner) ends cluster
                }
                break;
            }

            // Syllable tail: matras and marks belonging to this syllable.
            int syllableEnd = clusterEnd;
            while (syllableEnd < glyphs.Count)
            {
                int tailCp = SingleCp(glyphs[syllableEnd]);
                if (tailCp < 0 || IndicBlockStart(tailCp) != block)
                    break;
                int offset = tailCp - block;
                if (offset is <= 0x03 or >= 0x3A and <= 0x4F or >= 0x51 and <= 0x57
                    or 0x62 or 0x63)
                    syllableEnd++;
                else
                    break;
            }

            // Reph: syllable-initial Ra+virama followed by a consonant moves to the
            // syllable end (after matras), where the rphf feature forms the reph glyph.
            if (cp == ra && i + 2 < syllableEnd &&
                SingleCp(glyphs[i + 1]) == virama &&
                IsIndicConsonant(SingleCp(glyphs[i + 2])))
            {
                ShapedGlyphItem raItem = glyphs[i];
                ShapedGlyphItem viramaItem = glyphs[i + 1];
                glyphs.RemoveRange(i, 2);
                glyphs.Insert(syllableEnd - 2, raItem);
                glyphs.Insert(syllableEnd - 1, viramaItem);
                clusterEnd -= 2;
            }

            // Pre-base matra moves before the cluster.
            for (int k = i + 1; k < syllableEnd; k++)
            {
                if (IsPreBaseMatra(SingleCp(glyphs[k])))
                {
                    ShapedGlyphItem matra = glyphs[k];
                    glyphs.RemoveAt(k);
                    glyphs.Insert(i, matra);
                    break;
                }
            }

            i = syllableEnd;
        }
    }
}
