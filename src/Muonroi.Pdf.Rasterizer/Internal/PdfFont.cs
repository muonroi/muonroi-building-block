// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Rasterizer.Internal;

/// <summary>One decoded glyph: outline source font + glyph id, advance (1000-upem), unicode.</summary>
internal readonly record struct GlyphInfo(TrueTypeFont? Font, int Gid, double Width1000, string Unicode);

/// <summary>
/// Resolves a PDF font dictionary to glyph outlines:
/// embedded TrueType (simple + Type0/CIDFontType2 with CIDToGIDMap) renders
/// with its own outlines; non-embedded standard-14 and CFF/Type1 fonts fall
/// back to bundled Liberation outlines mapped through ToUnicode/encoding.
/// Type3 fonts are executed by the content interpreter via CharProcs.
/// </summary>
internal sealed class PdfFont
{
    private readonly PdfDoc _doc;
    private readonly Dictionary<int, string> _toUnicode = new();
    private readonly Dictionary<int, double> _widths = new();
    private readonly Dictionary<int, string> _differences = new();
    private readonly TrueTypeFont? _embedded;
    private readonly TrueTypeFont? _fallback;
    private readonly byte[]? _cidToGid;
    private readonly bool _cidIdentity;
    private readonly double _defaultWidth;
    private readonly string? _baseEncoding;

    public string Subtype { get; }
    public string BaseFont { get; }
    public bool TwoByte { get; }
    public PdfDictVal Dict { get; }
    public bool IsType3 => Subtype == "Type3";
    /// <summary>True when outlines come from the bundled Liberation fallback.</summary>
    public bool UsesFallback => _fallback is not null;
    public bool Italic { get; }

    private PdfFont(PdfDoc doc, PdfDictVal dict)
    {
        _doc = doc;
        Dict = dict;
        Subtype = dict.GetName("Subtype") ?? "";
        BaseFont = dict.GetName("BaseFont") ?? "";
        TwoByte = Subtype == "Type0";
        Italic = BaseFont.Contains("Italic", StringComparison.OrdinalIgnoreCase)
            || BaseFont.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
        _defaultWidth = doc.Num(dict.Get("DW"), 1000);

        PdfDictVal? descendant = null;
        if (TwoByte
            && doc.Resolve(dict.Get("DescendantFonts") ?? new PdfNull()) is PdfArr descendants
            && descendants.Items.Count > 0)
        {
            descendant = doc.ResolveDict(descendants.Items[0]);
        }
        PdfDictVal widthSource = descendant ?? dict;
        _defaultWidth = doc.Num(widthSource.Get("DW"), _defaultWidth);
        ParseWidths(widthSource);
        ParseToUnicode(dict);

        // Encoding (simple fonts).
        switch (doc.Resolve(dict.Get("Encoding") ?? new PdfNull()))
        {
            case PdfNameVal name:
                _baseEncoding = name.Value;
                break;
            case PdfDictVal encoding:
                _baseEncoding = encoding.GetName("BaseEncoding");
                if (doc.Resolve(encoding.Get("Differences") ?? new PdfNull()) is PdfArr diffs)
                {
                    int code = 0;
                    foreach (PdfVal item in diffs.Items)
                    {
                        switch (doc.Resolve(item))
                        {
                            case PdfNum n: code = (int)n.Value; break;
                            case PdfNameVal glyphName:
                                _differences[code++] = glyphName.Value;
                                break;
                        }
                    }
                }
                break;
        }

        // Embedded font program.
        PdfDictVal? descriptor = doc.ResolveDict(widthSource.Get("FontDescriptor"))
            ?? doc.ResolveDict(dict.Get("FontDescriptor"));
        byte[]? fontBytes = null;
        if (descriptor is not null)
        {
            foreach (string key in new[] { "FontFile2", "FontFile3", "FontFile" })
            {
                if (doc.Resolve(descriptor.Get(key) ?? new PdfNull()) is PdfStreamVal stream)
                {
                    fontBytes = doc.DecodeStream(stream);
                    break;
                }
            }
        }
        _embedded = fontBytes is null ? null : TrueTypeFont.TryParse(fontBytes);
        _fallback = _embedded is null && !IsType3 ? FallbackFonts.For(BaseFont) : null;

        // CIDToGIDMap.
        _cidIdentity = true;
        if (descendant?.Get("CIDToGIDMap") is { } mapValue)
        {
            if (doc.Resolve(mapValue) is PdfStreamVal mapStream)
            {
                _cidToGid = doc.DecodeStream(mapStream);
                _cidIdentity = false;
            }
        }
    }

    public static PdfFont Load(PdfDoc doc, PdfDictVal dict) => new(doc, dict);

    /// <summary>Split a show-string into character codes.</summary>
    public IEnumerable<int> Codes(byte[] bytes)
    {
        if (TwoByte)
        {
            for (int i = 0; i + 1 < bytes.Length; i += 2)
                yield return (bytes[i] << 8) | bytes[i + 1];
        }
        else
        {
            foreach (byte b in bytes) yield return b;
        }
    }

    public GlyphInfo Glyph(int code)
    {
        double width = WidthFor(code);
        if (_embedded is not null && TwoByte)
        {
            // CID -> GID directly; Unicode is not needed to paint and
            // resolving it per glyph was pure overhead on text-heavy pages.
            int gid = _cidIdentity || _cidToGid is null
                ? code
                : code * 2 + 1 < _cidToGid.Length
                    ? (_cidToGid[code * 2] << 8) | _cidToGid[code * 2 + 1] : 0;
            if (width <= 0) width = _embedded.AdvanceWidth1000(gid);
            return new GlyphInfo(_embedded, gid, width, "");
        }
        string unicode = UnicodeFor(code);
        if (_embedded is not null)
        {
            int gid;
            if (TwoByte)
            {
                gid = _cidIdentity || _cidToGid is null
                    ? code
                    : code * 2 + 1 < _cidToGid.Length
                        ? (_cidToGid[code * 2] << 8) | _cidToGid[code * 2 + 1] : 0;
            }
            else
            {
                gid = unicode.Length > 0 ? _embedded.GlyphForCodepoint(unicode[0]) : 0;
                if (gid == 0) gid = _embedded.GlyphForCodepoint(code);
                if (gid == 0 && code < _embedded.NumGlyphs) gid = code;
            }
            if (width <= 0) width = _embedded.AdvanceWidth1000(gid);
            return new GlyphInfo(_embedded, gid, width, unicode);
        }
        if (_fallback is not null)
        {
            int gid = 0;
            if (unicode.Length > 0)
            {
                // First codepoint (surrogate pairs collapse to .notdef in v1).
                int cp = char.ConvertToUtf32(unicode, 0);
                gid = _fallback.GlyphForCodepoint(cp);
            }
            if (width <= 0) width = _fallback.AdvanceWidth1000(gid);
            return new GlyphInfo(_fallback, gid, width, unicode);
        }
        return new GlyphInfo(null, 0, width <= 0 ? 500 : width, unicode);
    }

    public string UnicodeFor(int code)
    {
        if (_toUnicode.TryGetValue(code, out string? mapped)) return mapped;
        if (TwoByte) return "";
        if (_differences.TryGetValue(code, out string? glyphName))
            return GlyphNames.ToUnicode(glyphName);
        return Encodings.Decode(_baseEncoding, code);
    }

    private double WidthFor(int code)
    {
        if (_widths.TryGetValue(code, out double w)) return w;
        return TwoByte ? _defaultWidth : 0;
    }

    private void ParseWidths(PdfDictVal source)
    {
        // Simple font /Widths + /FirstChar.
        if (_doc.Resolve(source.Get("Widths") ?? new PdfNull()) is PdfArr widths)
        {
            int first = (int)_doc.Num(source.Get("FirstChar"));
            for (int i = 0; i < widths.Items.Count; i++)
                _widths[first + i] = _doc.Num(widths.Items[i]);
        }
        // CIDFont /W array: c [w...] and cfirst clast w forms.
        if (_doc.Resolve(source.Get("W") ?? new PdfNull()) is PdfArr wArray)
        {
            for (int i = 0; i < wArray.Items.Count; i++)
            {
                if (_doc.Resolve(wArray.Items[i]) is not PdfNum first) continue;
                if (i + 1 < wArray.Items.Count
                    && _doc.Resolve(wArray.Items[i + 1]) is PdfArr list)
                {
                    for (int j = 0; j < list.Items.Count; j++)
                        _widths[(int)first.Value + j] = _doc.Num(list.Items[j]);
                    i++;
                }
                else if (i + 2 < wArray.Items.Count)
                {
                    int last = (int)_doc.Num(wArray.Items[i + 1]);
                    double w = _doc.Num(wArray.Items[i + 2]);
                    for (int code = (int)first.Value; code <= last && code - first.Value < 65536; code++)
                        _widths[code] = w;
                    i += 2;
                }
            }
        }
    }

    private void ParseToUnicode(PdfDictVal dict)
    {
        if (_doc.Resolve(dict.Get("ToUnicode") ?? new PdfNull()) is not PdfStreamVal stream)
            return;
        string cmap = Encoding.Latin1.GetString(_doc.DecodeStream(stream));
        foreach (string section in cmap.Split("beginbfchar"))
        {
            if (!section.Contains("endbfchar")) continue;
            string body = section[..section.IndexOf("endbfchar", StringComparison.Ordinal)];
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(body, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>"))
                _toUnicode[Convert.ToInt32(m.Groups[1].Value, 16)] = HexToUnicode(m.Groups[2].Value);
        }
        foreach (string section in cmap.Split("beginbfrange"))
        {
            if (!section.Contains("endbfrange")) continue;
            string body = section[..section.IndexOf("endbfrange", StringComparison.Ordinal)];
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(body,
                         @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>"))
            {
                int from = Convert.ToInt32(m.Groups[1].Value, 16);
                int to = Convert.ToInt32(m.Groups[2].Value, 16);
                int dst = Convert.ToInt32(m.Groups[3].Value, 16);
                for (int code = from; code <= to && code - from < 65536; code++)
                    _toUnicode[code] = char.ConvertFromUtf32(dst + (code - from));
            }
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(body,
                         @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*\[([^\]]+)\]"))
            {
                int from = Convert.ToInt32(m.Groups[1].Value, 16);
                var targets = System.Text.RegularExpressions.Regex.Matches(
                    m.Groups[3].Value, @"<([0-9A-Fa-f]+)>");
                for (int i = 0; i < targets.Count; i++)
                    _toUnicode[from + i] = HexToUnicode(targets[i].Groups[1].Value);
            }
        }
    }

    private static string HexToUnicode(string hex)
    {
        byte[] bytes = Convert.FromHexString(hex.Length % 2 == 1 ? "0" + hex : hex);
        return bytes.Length >= 2
            ? Encoding.BigEndianUnicode.GetString(bytes)
            : ((char)bytes[0]).ToString();
    }
}

/// <summary>Bundled Liberation fallback outlines for non-embedded fonts (OFL-1.1).</summary>
internal static class FallbackFonts
{
    private static readonly Lazy<TrueTypeFont?> Sans = new(() => Load("LiberationSans-Regular"));
    private static readonly Lazy<TrueTypeFont?> SansBold = new(() => Load("LiberationSans-Bold"));
    private static readonly Lazy<TrueTypeFont?> Serif = new(() => Load("LiberationSerif-Regular"));
    private static readonly Lazy<TrueTypeFont?> Mono = new(() => Load("LiberationMono-Regular"));

    public static TrueTypeFont? For(string baseFont)
    {
        string name = baseFont.ToLowerInvariant();
        bool bold = name.Contains("bold");
        if (name.Contains("courier") || name.Contains("mono")) return Mono.Value;
        if (name.Contains("times") || name.Contains("serif") || name.Contains("roman")
            || name.Contains("georgia") || name.Contains("garamond"))
            return Serif.Value;
        return bold ? SansBold.Value : Sans.Value;
    }

    private static TrueTypeFont? Load(string name)
    {
        using Stream? stream = typeof(FallbackFonts).Assembly
            .GetManifestResourceStream($"Muonroi.Pdf.Rasterizer.Fonts.{name}.ttf");
        if (stream is null) return null;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return TrueTypeFont.TryParse(memory.ToArray());
    }
}

/// <summary>Single-byte PDF encodings (WinAnsi exact; MacRoman/Standard approximated).</summary>
internal static class Encodings
{
    private static readonly string WinAnsiHigh =
        "€\u0081‚ƒ„…†‡ˆ‰Š‹Œ\u008dŽ\u008f\u0090‘’“”•–—˜™š›œ\u009džŸ";

    public static string Decode(string? encoding, int code)
    {
        if (code is >= 0x20 and < 0x7F) return ((char)code).ToString();
        // WinAnsiEncoding / PDFDocEncoding common range; MacRoman and
        // StandardEncoding share the Latin-1 block for 0xA0..0xFF in practice.
        if (code is >= 0x80 and < 0xA0) return WinAnsiHigh[code - 0x80].ToString();
        if (code is >= 0xA0 and <= 0xFF) return ((char)code).ToString();
        _ = encoding;
        return code is >= 0 and < 0x20 ? "" : ((char)code).ToString();
    }
}

/// <summary>Adobe Glyph List subset: uniXXXX/uXXXXX forms plus common Latin names.</summary>
internal static class GlyphNames
{
    private static readonly Dictionary<string, string> Names = Build();

    public static string ToUnicode(string name)
    {
        // Strip suffixes like "a.swash" / "f_f_i" ligature components.
        string baseName = name.Split('.')[0];
        if (baseName.StartsWith("uni", StringComparison.Ordinal) && baseName.Length >= 7)
        {
            var sb = new StringBuilder();
            for (int i = 3; i + 4 <= baseName.Length; i += 4)
                if (int.TryParse(baseName.AsSpan(i, 4), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out int cp))
                    sb.Append(char.ConvertFromUtf32(cp));
            if (sb.Length > 0) return sb.ToString();
        }
        if (baseName.StartsWith('u') && baseName.Length is >= 5 and <= 7
            && int.TryParse(baseName.AsSpan(1), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out int single))
            return char.ConvertFromUtf32(single);
        if (baseName.Contains('_'))
            return string.Concat(baseName.Split('_').Select(ToUnicode));
        if (Names.TryGetValue(baseName, out string? value)) return value;
        if (baseName.Length == 1) return baseName;
        return "";
    }

    private static Dictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>
        {
            ["space"] = " ", ["exclam"] = "!", ["quotedbl"] = "\"", ["numbersign"] = "#",
            ["dollar"] = "$", ["percent"] = "%", ["ampersand"] = "&", ["quotesingle"] = "'",
            ["parenleft"] = "(", ["parenright"] = ")", ["asterisk"] = "*", ["plus"] = "+",
            ["comma"] = ",", ["hyphen"] = "-", ["minus"] = "-", ["period"] = ".",
            ["slash"] = "/", ["colon"] = ":", ["semicolon"] = ";", ["less"] = "<",
            ["equal"] = "=", ["greater"] = ">", ["question"] = "?", ["at"] = "@",
            ["bracketleft"] = "[", ["backslash"] = "\\", ["bracketright"] = "]",
            ["asciicircum"] = "^", ["underscore"] = "_", ["grave"] = "`",
            ["braceleft"] = "{", ["bar"] = "|", ["braceright"] = "}", ["asciitilde"] = "~",
            ["bullet"] = "•", ["ellipsis"] = "…", ["endash"] = "–", ["emdash"] = "—",
            ["quoteleft"] = "‘", ["quoteright"] = "’", ["quotedblleft"] = "“",
            ["quotedblright"] = "”", ["guilsinglleft"] = "‹", ["guilsinglright"] = "›",
            ["guillemotleft"] = "«", ["guillemotright"] = "»", ["Euro"] = "€",
            ["sterling"] = "£", ["yen"] = "¥", ["cent"] = "¢", ["currency"] = "¤",
            ["degree"] = "°", ["plusminus"] = "±", ["multiply"] = "×", ["divide"] = "÷",
            ["copyright"] = "©", ["registered"] = "®", ["trademark"] = "™",
            ["nbspace"] = "\u00a0", ["softhyphen"] = "\u00ad",
            ["fi"] = "fi", ["fl"] = "fl", ["ffi"] = "ffi", ["ffl"] = "ffl", ["ff"] = "ff",
        };
        for (int i = 0; i <= 9; i++) map[((char)('0' + i)).ToString()] = i.ToString(CultureInfo.InvariantCulture);
        string[] digitNames = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];
        for (int i = 0; i < digitNames.Length; i++) map[digitNames[i]] = i.ToString(CultureInfo.InvariantCulture);
        // Latin-1 accented letters: Aacute..yuml pattern.
        (string Suffix, string Marks)[] accents =
        [
            ("grave", "\u0300"), ("acute", "\u0301"), ("circumflex", "\u0302"),
            ("tilde", "\u0303"), ("dieresis", "\u0308"), ("ring", "\u030a"),
            ("cedilla", "\u0327"), ("ogonek", "\u0328"), ("caron", "\u030c"),
            ("breve", "\u0306"), ("macron", "\u0304"), ("dotaccent", "\u0307"),
            ("hungarumlaut", "\u030b"),
        ];
        foreach (char letter in "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz")
        {
            foreach ((string suffix, string mark) in accents)
            {
                string composed = (letter + mark).Normalize(NormalizationForm.FormC);
                if (composed.Length == 1)
                    map[letter + suffix] = composed;
            }
        }
        foreach ((string name, string value) in new[]
        {
            ("AE", "Æ"), ("ae", "æ"), ("OE", "Œ"), ("oe", "œ"), ("Oslash", "Ø"),
            ("oslash", "ø"), ("Eth", "Ð"), ("eth", "ð"), ("Thorn", "Þ"), ("thorn", "þ"),
            ("germandbls", "ß"), ("Sarrow", "ß"), ("Lslash", "Ł"), ("lslash", "ł"),
            ("Dcaron", "Ď"), ("dcaron", "ď"), ("Lcaron", "Ľ"), ("lcaron", "ľ"),
            ("Tcaron", "Ť"), ("tcaron", "ť"), ("Dcroat", "Đ"), ("dcroat", "đ"),
            ("Idotaccent", "İ"), ("dotlessi", "ı"), ("Eng", "Ŋ"), ("eng", "ŋ"),
            ("Schwa", "Ə"), ("schwa", "ə"),
        })
            map[name] = value;
        return map;
    }
}
