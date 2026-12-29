namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Pure-managed Unicode Bidirectional Algorithm (UAX #9 practical subset) and basic Arabic
/// contextual presentation-form shaper for visual left-to-right PDF text display.
/// Zero third-party dependencies.
/// </summary>
internal static class BidiReorderer
{
    private enum BidiType : byte
    {
        L,
        R,
        AL,
        EN,
        ES,
        ET,
        AN,
        CS,
        NSM,
        WS,
        ON
    }

    private readonly record struct ArabicForms(char Isolated, char Final, char Initial, char Medial);

    // U+0621..U+064A Arabic Presentation Forms-B mapping (Isolated, Final, Initial, Medial).
    // 0 indicates the form does not exist (non-joining or right-joining letter).
    private static readonly ArabicForms[] ArabicTable =
    [
        new('\uFE80', '\0',     '\0',     '\0'),     // U+0621 HAMZA
        new('\uFE81', '\uFE82', '\0',     '\0'),     // U+0622 ALEF WITH MADDA ABOVE
        new('\uFE83', '\uFE84', '\0',     '\0'),     // U+0623 ALEF WITH HAMZA ABOVE
        new('\uFE85', '\uFE86', '\0',     '\0'),     // U+0624 WAW WITH HAMZA ABOVE
        new('\uFE87', '\uFE88', '\0',     '\0'),     // U+0625 ALEF WITH HAMZA BELOW
        new('\uFE89', '\uFE8A', '\uFE8B', '\uFE8C'), // U+0626 YEH WITH HAMZA ABOVE
        new('\uFE8D', '\uFE8E', '\0',     '\0'),     // U+0627 ALEF
        new('\uFE8F', '\uFE90', '\uFE91', '\uFE92'), // U+0628 BEH
        new('\uFE93', '\uFE94', '\0',     '\0'),     // U+0629 TEH MARBUTA
        new('\uFE95', '\uFE96', '\uFE97', '\uFE98'), // U+062A TEH
        new('\uFE99', '\uFE9A', '\uFE9B', '\uFE9C'), // U+062B THEH
        new('\uFE9D', '\uFE9E', '\uFE9F', '\uFEA0'), // U+062C JEEM
        new('\uFEA1', '\uFEA2', '\uFEA3', '\uFEA4'), // U+062D HAH
        new('\uFEA5', '\uFEA6', '\uFEA7', '\uFEA8'), // U+062E KHAH
        new('\uFEA9', '\uFEAA', '\0',     '\0'),     // U+062F DAL
        new('\uFEAB', '\uFEAC', '\0',     '\0'),     // U+0630 THAL
        new('\uFEAD', '\uFEAE', '\0',     '\0'),     // U+0631 REH
        new('\uFEAF', '\uFEB0', '\0',     '\0'),     // U+0632 ZAIN
        new('\uFEB1', '\uFEB2', '\uFEB3', '\uFEB4'), // U+0633 SEEN
        new('\uFEB5', '\uFEB6', '\uFEB7', '\uFEB8'), // U+0634 SHEEN
        new('\uFEB9', '\uFEBA', '\uFEBB', '\uFEBC'), // U+0635 SAD
        new('\uFEBD', '\uFEBE', '\uFEBF', '\uFEC0'), // U+0636 DAD
        new('\uFEC1', '\uFEC2', '\uFEC3', '\uFEC4'), // U+0637 TAH
        new('\uFEC5', '\uFEC6', '\uFEC7', '\uFEC8'), // U+0638 ZAH
        new('\uFEC9', '\uFECA', '\uFECB', '\uFECC'), // U+0639 AIN
        new('\uFECD', '\uFECE', '\uFECF', '\uFED0'), // U+063A GHAIN
        default,                                      // U+063B
        default,                                      // U+063C
        default,                                      // U+063D
        default,                                      // U+063E
        default,                                      // U+063F
        default,                                      // U+0640 TATWEEL (join-causing, kept verbatim)
        new('\uFED1', '\uFED2', '\uFED3', '\uFED4'), // U+0641 FEH
        new('\uFED5', '\uFED6', '\uFED7', '\uFED8'), // U+0642 QAF
        new('\uFED9', '\uFEDA', '\uFEDB', '\uFEDC'), // U+0643 KAF
        new('\uFEDD', '\uFEDE', '\uFEDF', '\uFEE0'), // U+0644 LAM
        new('\uFEE1', '\uFEE2', '\uFEE3', '\uFEE4'), // U+0645 MEEM
        new('\uFEE5', '\uFEE6', '\uFEE7', '\uFEE8'), // U+0646 NOON
        new('\uFEE9', '\uFEEA', '\uFEEB', '\uFEEC'), // U+0647 HEH
        new('\uFEED', '\uFEEE', '\0',     '\0'),     // U+0648 WAW
        new('\uFEEF', '\uFEF0', '\0',     '\0'),     // U+0649 ALEF MAKSURA
        new('\uFEF1', '\uFEF2', '\uFEF3', '\uFEF4'), // U+064A YEH
    ];

    // Reverse of the shaping above: presentation-form codepoint -> logical codepoint(s).
    // ToUnicode must map a shaped glyph back to the logical text the author wrote, so PDF
    // text extraction/search sees U+0645 etc., not U+FEEx presentation forms. Lam-alef
    // ligatures expand to their two logical codepoints.
    private static readonly IReadOnlyDictionary<int, int[]> PresentationToLogical = BuildPresentationToLogical();

    private static IReadOnlyDictionary<int, int[]> BuildPresentationToLogical()
    {
        var map = new Dictionary<int, int[]>();
        for (int i = 0; i < ArabicTable.Length; i++)
        {
            ArabicForms forms = ArabicTable[i];
            int logical = 0x0621 + i;
            foreach (char form in new[] { forms.Isolated, forms.Final, forms.Initial, forms.Medial })
            {
                if (form != '\0')
                    map.TryAdd(form, [logical]);
            }
        }

        map['\uFEF5'] = [0x0644, 0x0622]; // LAM + ALEF MADDA (isolated)
        map['\uFEF6'] = [0x0644, 0x0622]; // LAM + ALEF MADDA (final)
        map['\uFEF7'] = [0x0644, 0x0623]; // LAM + ALEF HAMZA ABOVE (isolated)
        map['\uFEF8'] = [0x0644, 0x0623]; // LAM + ALEF HAMZA ABOVE (final)
        map['\uFEF9'] = [0x0644, 0x0625]; // LAM + ALEF HAMZA BELOW (isolated)
        map['\uFEFA'] = [0x0644, 0x0625]; // LAM + ALEF HAMZA BELOW (final)
        map['\uFEFB'] = [0x0644, 0x0627]; // LAM + ALEF (isolated)
        map['\uFEFC'] = [0x0644, 0x0627]; // LAM + ALEF (final)
        return map;
    }

    /// <summary>
    /// If <paramref name="codepoint"/> is an Arabic presentation form produced by
    /// <see cref="ReorderForVisualDisplay"/>, returns the logical codepoint(s) it stands for
    /// (two for lam-alef ligatures). Used for ToUnicode so extraction yields logical text.
    /// </summary>
    internal static bool TryGetLogicalCodepoints(int codepoint, out IReadOnlyList<int> logical)
    {
        if (PresentationToLogical.TryGetValue(codepoint, out int[]? value))
        {
            logical = value;
            return true;
        }

        logical = Array.Empty<int>();
        return false;
    }

    /// <summary>
    /// The contextual presentation forms (isolated/final/initial/medial, U+FE70..U+FEFC) that
    /// shaping can turn an Arabic logical codepoint into, or empty for non-Arabic codepoints.
    /// Font coverage checks must accept a face that has any of these forms even when it lacks
    /// the logical codepoint, and vice versa.
    /// </summary>
    internal static IEnumerable<int> PresentationForms(int codepoint)
    {
        if (codepoint is < 0x0621 or > 0x064A)
            yield break;
        ArabicForms forms = ArabicTable[codepoint - 0x0621];
        if (forms.Isolated != '\0') yield return forms.Isolated;
        if (forms.Final != '\0') yield return forms.Final;
        if (forms.Initial != '\0') yield return forms.Initial;
        if (forms.Medial != '\0') yield return forms.Medial;
        // Lam-alef ligatures: a face with only the ligature still renders ل/ا in context.
        if (codepoint == 0x0644)
        {
            yield return 0xFEFB;
            yield return 0xFEFC;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="text"/> contains any right-to-left
    /// character (Hebrew, Arabic, Syriac, Thaana, Arabic Presentation Forms, or RLM).
    /// </summary>
    internal static bool ContainsRtl(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (IsRtlChar(text[i]))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Converts logical-order Unicode text into visual left-to-right display order according to
    /// the Unicode Bidirectional Algorithm (UAX #9 practical subset) and applies basic Arabic
    /// contextual joining (Presentation Forms-B <c>U+FE70..U+FEFC</c>).
    /// Fast-paths pure LTR input with zero allocation when <paramref name="baseRtl"/> is false.
    /// </summary>
    internal static string ReorderForVisualDisplay(string text, bool baseRtl = false)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        if (!baseRtl && !ContainsRtl(text.AsSpan()))
            return text;

        // 1. Shape standard Arabic letters (U+0621..U+064A) into contextual presentation forms
        //    while text is still in logical order.
        string shaped = ShapeArabic(text);
        int len = shaped.Length;
        if (len == 0)
            return shaped;

        char[] chars = shaped.ToCharArray();
        var types = new BidiType[len];
        var isNsm = new bool[len];
        bool hasNsm = false;

        for (int i = 0; i < len; i++)
        {
            BidiType t = Classify(chars[i]);
            types[i] = t;
            if (t == BidiType.NSM)
            {
                isNsm[i] = true;
                hasNsm = true;
            }
        }

        byte baseLevel = baseRtl ? (byte)1 : (byte)0;
        BidiType baseDir = baseRtl ? BidiType.R : BidiType.L;

        // 2. Weak types resolution (UAX #9 W1-W7).
        ResolveWeakTypes(types, baseDir);

        // 3. Neutral types resolution (UAX #9 N0 paired brackets, N1-N2).
        ResolvePairedBrackets(chars, types, baseDir);
        ResolveNeutrals(types, baseDir);

        // 4. Implicit embedding levels (UAX #9 I1-I2).
        var levels = new byte[len];
        byte maxLevel = baseLevel;
        for (int i = 0; i < len; i++)
        {
            byte lvl = ResolveLevel(types[i], baseLevel);
            levels[i] = lvl;
            if (lvl > maxLevel)
                maxLevel = lvl;
        }

        // 5. Mirror paired brackets at odd embedding levels (UAX #9 L4).
        for (int i = 0; i < len; i++)
        {
            if ((levels[i] & 1) == 1)
                chars[i] = MirrorBracket(chars[i]);
        }

        // 6. Reverse contiguous runs from maxLevel down to 1 (UAX #9 L2).
        for (int level = maxLevel; level >= 1; level--)
        {
            int i = 0;
            while (i < len)
            {
                if (levels[i] < level)
                {
                    i++;
                    continue;
                }

                int start = i;
                while (i < len && levels[i] >= level)
                    i++;

                ReverseRange(chars, levels, isNsm, start, i - 1);
            }
        }

        // 7. Keep combining marks (NSM) after their base character inside reversed (odd-level) runs.
        if (hasNsm)
            RestoreCombiningMarksOrder(chars, levels, isNsm);

        return new string(chars);
    }

    /// <summary>
    /// UAX #9 embedding levels per UTF-16 code unit (weak/neutral resolution and
    /// implicit levels, without Arabic presentation-form shaping or reordering).
    /// Glyph-level shaping assigns each glyph the level of its first cluster
    /// codepoint and reorders glyph groups visually itself.
    /// </summary>
    internal static byte[] ComputeLevels(string text, bool baseRtl)
    {
        int len = text.Length;
        var types = new BidiType[len];
        for (int i = 0; i < len; i++)
            types[i] = Classify(text[i]);

        byte baseLevel = baseRtl ? (byte)1 : (byte)0;
        BidiType baseDir = baseRtl ? BidiType.R : BidiType.L;
        ResolveWeakTypes(types, baseDir);
        ResolvePairedBrackets(text.ToCharArray(), types, baseDir);
        ResolveNeutrals(types, baseDir);

        var levels = new byte[len];
        for (int i = 0; i < len; i++)
            levels[i] = ResolveLevel(types[i], baseLevel);
        return levels;
    }

    /// <summary>Mirrored bracket codepoint for odd embedding levels (UAX #9 L4).</summary>
    internal static int MirrorBracketCodepoint(int codepoint) =>
        codepoint <= 0xFFFF ? MirrorBracket((char)codepoint) : codepoint;

    private static bool IsRtlChar(char c) =>
        c is (>= '\u0590' and <= '\u05FF') // Hebrew
          or (>= '\u0600' and <= '\u06FF') // Arabic
          or (>= '\u0700' and <= '\u074F') // Syriac
          or (>= '\u0750' and <= '\u077F') // Arabic Supplement
          or (>= '\u0780' and <= '\u07BF') // Thaana
          or (>= '\u08A0' and <= '\u08FF') // Arabic Extended-A
          or (>= '\uFB50' and <= '\uFDFF') // Arabic Presentation Forms-A
          or (>= '\uFE70' and <= '\uFEFE') // Arabic Presentation Forms-B (excluding U+FEFF BOM)
          or '\u200F';                     // Right-to-Left Mark (RLM)

    private static BidiType Classify(char c)
    {
        if (c is >= '0' and <= '9' or >= '\u06F0' and <= '\u06F9')
            return BidiType.EN;

        if (c is >= '\u0660' and <= '\u0669')
            return BidiType.AN;

        if (c is '+' or '-')
            return BidiType.ES;

        if (c is ',' or '.' or ':' or '/' or '\u00A0')
            return BidiType.CS;

        if (c is '#' or '$' or '%' or '\u20AC' or '\u00A3' or '\u00A5')
            return BidiType.ET;

        if (c is ' ' or '\t')
            return BidiType.WS;

        if (c == '\u200E') // LRM
            return BidiType.L;

        if (c == '\u200F') // RLM
            return BidiType.R;

        // Hebrew combining marks (cantillation & niqqud).
        if (c is (>= '\u0591' and <= '\u05BD') or '\u05BF' or '\u05C1' or '\u05C2' or '\u05C4' or '\u05C5' or '\u05C7')
            return BidiType.NSM;

        // Arabic combining marks (harakat & Quranic annotation marks).
        if (c is (>= '\u064B' and <= '\u065F') or '\u0670' or (>= '\u06D6' and <= '\u06ED'))
            return BidiType.NSM;

        // Hebrew letters & punctuation.
        if (c is >= '\u0590' and <= '\u05FF')
            return BidiType.R;

        // Arabic / Syriac / Thaana / Presentation Forms.
        if (c is (>= '\u0600' and <= '\u06FF')
              or (>= '\u0700' and <= '\u07BF')
              or (>= '\u08A0' and <= '\u08FF')
              or (>= '\uFB50' and <= '\uFDFF')
              or (>= '\uFE70' and <= '\uFEFE'))
            return BidiType.AL;

        if (char.IsLetter(c))
            return BidiType.L;

        if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            return BidiType.NSM;

        return BidiType.ON;
    }

    private static void ResolveWeakTypes(BidiType[] types, BidiType baseDir)
    {
        int len = types.Length;

        // W1: NSM takes the type of the preceding character (or baseDir at index 0).
        for (int i = 0; i < len; i++)
        {
            if (types[i] == BidiType.NSM)
                types[i] = i == 0 ? baseDir : types[i - 1];
        }

        // W2: EN preceded by strong AL becomes AN.
        BidiType lastStrong = baseDir;
        for (int i = 0; i < len; i++)
        {
            BidiType t = types[i];
            if (t is BidiType.L or BidiType.R or BidiType.AL)
                lastStrong = t;
            else if (t == BidiType.EN && lastStrong == BidiType.AL)
                types[i] = BidiType.AN;
        }

        // W3: AL -> R.
        for (int i = 0; i < len; i++)
        {
            if (types[i] == BidiType.AL)
                types[i] = BidiType.R;
        }

        // W4: Single ES between two EN -> EN; single CS between two EN or two AN -> EN/AN.
        for (int i = 1; i < len - 1; i++)
        {
            if (types[i] == BidiType.ES && types[i - 1] == BidiType.EN && types[i + 1] == BidiType.EN)
            {
                types[i] = BidiType.EN;
            }
            else if (types[i] == BidiType.CS)
            {
                if (types[i - 1] == BidiType.EN && types[i + 1] == BidiType.EN)
                    types[i] = BidiType.EN;
                else if (types[i - 1] == BidiType.AN && types[i + 1] == BidiType.AN)
                    types[i] = BidiType.AN;
            }
        }

        // W5: Sequence of ET adjacent to EN -> EN.
        for (int i = 0; i < len; i++)
        {
            if (types[i] != BidiType.ET)
                continue;

            int start = i;
            while (i < len && types[i] == BidiType.ET)
                i++;

            bool adjacentToEn = (start > 0 && types[start - 1] == BidiType.EN)
                             || (i < len && types[i] == BidiType.EN);
            if (adjacentToEn)
            {
                for (int k = start; k < i; k++)
                    types[k] = BidiType.EN;
            }
        }

        // W6: Remaining ES, ET, CS -> ON.
        for (int i = 0; i < len; i++)
        {
            if (types[i] is BidiType.ES or BidiType.ET or BidiType.CS)
                types[i] = BidiType.ON;
        }

        // W7: EN preceded by strong L -> L.
        lastStrong = baseDir;
        for (int i = 0; i < len; i++)
        {
            BidiType t = types[i];
            if (t is BidiType.L or BidiType.R)
                lastStrong = t;
            else if (t == BidiType.EN && lastStrong == BidiType.L)
                types[i] = BidiType.L;
        }
    }

    private static void ResolvePairedBrackets(char[] chars, BidiType[] types, BidiType baseDir)
    {
        // UAX #9 BD16 / N0 paired bracket matching (max nesting stack depth 63).
        Span<int> stackIdx = stackalloc int[63];
        Span<char> stackExpectedClose = stackalloc char[63];
        int stackTop = 0;

        var pairs = new List<(int Open, int Close)>();

        for (int i = 0; i < chars.Length; i++)
        {
            if (types[i] != BidiType.ON)
                continue;

            char c = chars[i];
            if (TryGetClosingBracket(c, out char expectedClose))
            {
                if (stackTop >= stackIdx.Length)
                    break;

                stackIdx[stackTop] = i;
                stackExpectedClose[stackTop] = expectedClose;
                stackTop++;
            }
            else if (IsClosingBracket(c))
            {
                for (int s = stackTop - 1; s >= 0; s--)
                {
                    if (stackExpectedClose[s] == c)
                    {
                        pairs.Add((stackIdx[s], i));
                        stackTop = s;
                        break;
                    }
                }
            }
        }

        if (pairs.Count == 0)
            return;

        pairs.Sort((a, b) => a.Open.CompareTo(b.Open));

        BidiType oppositeDir = baseDir == BidiType.L ? BidiType.R : BidiType.L;

        foreach (var (open, close) in pairs)
        {
            bool foundBase = false;
            bool foundOpposite = false;

            for (int k = open + 1; k < close; k++)
            {
                BidiType strong = ToStrongForNeutral(types[k]);
                if (strong == baseDir)
                {
                    foundBase = true;
                    break;
                }
                if (strong == oppositeDir)
                {
                    foundOpposite = true;
                }
            }

            if (foundBase)
            {
                types[open] = baseDir;
                types[close] = baseDir;
            }
            else if (foundOpposite)
            {
                BidiType contextDir = baseDir;
                for (int k = open - 1; k >= 0; k--)
                {
                    BidiType strong = ToStrongForNeutral(types[k]);
                    if (strong is BidiType.L or BidiType.R)
                    {
                        contextDir = strong;
                        break;
                    }
                }

                BidiType resolved = contextDir == oppositeDir ? oppositeDir : baseDir;
                types[open] = resolved;
                types[close] = resolved;
            }
        }
    }

    private static void ResolveNeutrals(BidiType[] types, BidiType baseDir)
    {
        int len = types.Length;
        int i = 0;

        while (i < len)
        {
            if (types[i] is not (BidiType.WS or BidiType.ON))
            {
                i++;
                continue;
            }

            int start = i;
            while (i < len && types[i] is BidiType.WS or BidiType.ON)
                i++;

            BidiType prevStrong = start > 0 ? ToStrongForNeutral(types[start - 1]) : baseDir;
            if (prevStrong is not (BidiType.L or BidiType.R))
                prevStrong = baseDir;

            BidiType nextStrong = i < len ? ToStrongForNeutral(types[i]) : baseDir;
            if (nextStrong is not (BidiType.L or BidiType.R))
                nextStrong = baseDir;

            // N1: identical surrounding strong types -> take that strong type; N2: otherwise baseDir.
            BidiType resolved = prevStrong == nextStrong ? prevStrong : baseDir;
            for (int k = start; k < i; k++)
                types[k] = resolved;
        }
    }

    private static BidiType ToStrongForNeutral(BidiType t) => t switch
    {
        BidiType.L => BidiType.L,
        BidiType.R or BidiType.EN or BidiType.AN => BidiType.R,
        _ => BidiType.ON
    };

    private static byte ResolveLevel(BidiType t, byte baseLevel)
    {
        if ((baseLevel & 1) == 0)
        {
            return t switch
            {
                BidiType.R => (byte)(baseLevel + 1),
                BidiType.EN or BidiType.AN => (byte)(baseLevel + 2),
                _ => baseLevel
            };
        }

        return t switch
        {
            BidiType.L or BidiType.EN or BidiType.AN => (byte)(baseLevel + 1),
            _ => baseLevel
        };
    }

    private static bool TryGetClosingBracket(char c, out char close)
    {
        switch (c)
        {
            case '(': close = ')'; return true;
            case '[': close = ']'; return true;
            case '{': close = '}'; return true;
            case '<': close = '>'; return true;
            case '\u00AB': close = '\u00BB'; return true; // « »
            case '\u2039': close = '\u203A'; return true; // ‹ ›
            default: close = '\0'; return false;
        }
    }

    private static bool IsClosingBracket(char c) =>
        c is ')' or ']' or '}' or '>' or '\u00BB' or '\u203A';

    private static char MirrorBracket(char c) => c switch
    {
        '(' => ')',
        ')' => '(',
        '[' => ']',
        ']' => '[',
        '{' => '}',
        '}' => '{',
        '<' => '>',
        '>' => '<',
        '\u00AB' => '\u00BB',
        '\u00BB' => '\u00AB',
        '\u2039' => '\u203A',
        '\u203A' => '\u2039',
        _ => c
    };

    private static void ReverseRange(char[] chars, byte[] levels, bool[] isNsm, int left, int right)
    {
        while (left < right)
        {
            (chars[left], chars[right]) = (chars[right], chars[left]);
            (levels[left], levels[right]) = (levels[right], levels[left]);
            (isNsm[left], isNsm[right]) = (isNsm[right], isNsm[left]);
            left++;
            right--;
        }
    }

    private static void RestoreCombiningMarksOrder(char[] chars, byte[] levels, bool[] isNsm)
    {
        int len = chars.Length;
        int i = 0;
        while (i < len)
        {
            if ((levels[i] & 1) == 0 || !isNsm[i])
            {
                i++;
                continue;
            }

            int nsmStart = i;
            while (i < len && (levels[i] & 1) == 1 && isNsm[i])
                i++;

            if (i < len && (levels[i] & 1) == 1)
            {
                // Move the base character at index i ahead of its reversed combining marks [nsmStart..i-1],
                // and reverse the marks back to their logical stacking order.
                char baseChar = chars[i];
                byte baseLvl = levels[i];
                int nsmCount = i - nsmStart;
                for (int k = i; k > nsmStart; k--)
                {
                    chars[k] = chars[k - 1];
                    levels[k] = levels[k - 1];
                    isNsm[k] = true;
                }
                chars[nsmStart] = baseChar;
                levels[nsmStart] = baseLvl;
                isNsm[nsmStart] = false;

                if (nsmCount > 1)
                    Array.Reverse(chars, nsmStart + 1, nsmCount);
            }

            i++;
        }
    }

    // ── Arabic contextual presentation-form shaping ───────────────────────────

    private static string ShapeArabic(string text)
    {
        bool hasArabic = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is >= '\u0621' and <= '\u064A')
            {
                hasArabic = true;
                break;
            }
        }

        if (!hasArabic)
            return text;

        var sb = new StringBuilder(text.Length);
        int len = text.Length;

        for (int i = 0; i < len; i++)
        {
            char c = text[i];
            if (c is < '\u0621' or > '\u064A' || c == '\u0640')
            {
                sb.Append(c);
                continue;
            }

            // Mandatory Lam-Alef ligatures (U+FEF5..U+FEFC).
            if (c == '\u0644' && i + 1 < len && TryGetLamAlefLigature(text[i + 1], out char ligIso, out char ligFin))
            {
                bool prevConnects = PreviousNonTransparentJoinsNext(text, i);
                sb.Append(prevConnects ? ligFin : ligIso);
                i++; // consume Alef
                continue;
            }

            ArabicForms forms = ArabicTable[c - '\u0621'];
            if (forms.Isolated == '\0')
            {
                sb.Append(c);
                continue;
            }

            bool joinPrev = forms.Final != '\0' && PreviousNonTransparentJoinsNext(text, i);
            bool joinNext = forms.Initial != '\0' && NextNonTransparentJoinsPrev(text, i);

            char shapedChar = (joinPrev, joinNext) switch
            {
                (true, true) => forms.Medial,
                (true, false) => forms.Final,
                (false, true) => forms.Initial,
                (false, false) => forms.Isolated
            };

            sb.Append(shapedChar);
        }

        return sb.ToString();
    }

    private static bool TryGetLamAlefLigature(char next, out char isolated, out char final)
    {
        switch (next)
        {
            case '\u0622': isolated = '\uFEF5'; final = '\uFEF6'; return true; // LAM + ALEF MADDA
            case '\u0623': isolated = '\uFEF7'; final = '\uFEF8'; return true; // LAM + ALEF HAMZA ABOVE
            case '\u0625': isolated = '\uFEF9'; final = '\uFEFA'; return true; // LAM + ALEF HAMZA BELOW
            case '\u0627': isolated = '\uFEFB'; final = '\uFEFC'; return true; // LAM + ALEF
            default: isolated = '\0'; final = '\0'; return false;
        }
    }

    private static bool IsArabicTransparent(char c) =>
        c is (>= '\u064B' and <= '\u065F') or '\u0670' or (>= '\u06D6' and <= '\u06ED');

    private static bool PreviousNonTransparentJoinsNext(string text, int index)
    {
        for (int k = index - 1; k >= 0; k--)
        {
            char p = text[k];
            if (IsArabicTransparent(p))
                continue;

            if (p == '\u0640')
                return true;

            if (p is >= '\u0621' and <= '\u064A')
                return ArabicTable[p - '\u0621'].Initial != '\0';

            return false;
        }
        return false;
    }

    private static bool NextNonTransparentJoinsPrev(string text, int index)
    {
        for (int k = index + 1; k < text.Length; k++)
        {
            char n = text[k];
            if (IsArabicTransparent(n))
                continue;

            if (n == '\u0640')
                return true;

            if (n is >= '\u0621' and <= '\u064A')
                return ArabicTable[n - '\u0621'].Final != '\0';

            return false;
        }
        return false;
    }
}
