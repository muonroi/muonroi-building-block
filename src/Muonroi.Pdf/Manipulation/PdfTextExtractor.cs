// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using Muonroi.Pdf.Abstractions.Manipulation;

namespace Muonroi.Pdf.Manipulation;

internal sealed record ContentOp(string Operator, List<PdfValue> Operands, int Start, int End);

internal static class ContentStreamParser
{
    public static List<ContentOp> Parse(byte[] content)
    {
        var ops = new List<ContentOp>();
        var ctx = new PdfParseContext { Limits = new PdfManipulationLimits() };
        var lexer = new PdfLexer(content, 0, ctx);
        var operands = new List<PdfValue>();
        int operandStart = 0;
        while (true)
        {
            lexer.SkipWhitespaceAndComments();
            if (lexer.Eof) break;
            int pos = lexer.Pos;
            byte b = content[pos];
            bool isValueStart = b is (byte)'(' or (byte)'<' or (byte)'[' or (byte)'/'
                || char.IsDigit((char)b) || b is (byte)'-' or (byte)'+' or (byte)'.';
            if (isValueStart)
            {
                if (operands.Count == 0) operandStart = pos;
                try { operands.Add(lexer.ParseValue()); }
                catch { break; }
            }
            else
            {
                string op = lexer.ReadKeyword();
                if (op.Length == 0) { lexer.Pos++; continue; }
                if (op == "BI")
                {
                    // Inline image: skip dictionary + ID data + EI, keeping
                    // the full span so redaction can remove the image data.
                    // EI is a whitespace-delimited token: producers emit
                    // "\nEI" as often as " EI", and searching only for
                    // " EI" swallows the rest of the content stream
                    // (including a following OCR text-layer form Do).
                    lexer.Pos = InlineImageEnd(content, lexer.Pos);
                    operands.Clear();
                    ops.Add(new ContentOp("BI", [], pos, lexer.Pos));
                    continue;
                }
                ops.Add(new ContentOp(op, operands, operands.Count > 0 ? operandStart : pos, lexer.Pos));
                operands = [];
            }
        }
        return ops;
    }

    /// <summary>
    /// End offset (just past EI) of an inline image whose BI operator ends
    /// at <paramref name="pos"/>. The image dictionary is parsed so that
    /// unfiltered image data is skipped by exact length (its bytes may
    /// contain an EI-like sequence); filtered data falls back to searching
    /// for EI as a whitespace-delimited token.
    /// </summary>
    internal static int InlineImageEnd(byte[] content, int pos)
    {
        var ctx = new PdfParseContext { Limits = new PdfManipulationLimits() };
        var lexer = new PdfLexer(content, pos, ctx);
        var dict = new Dictionary<string, PdfValue>();
        while (true)
        {
            lexer.SkipWhitespaceAndComments();
            if (lexer.Eof) return content.Length;
            string key = lexer.ReadKeyword();
            if (key == "ID")
            {
                // Single whitespace byte after ID is part of the delimiter.
                if (lexer.Pos < content.Length
                    && content[lexer.Pos] is 0 or 9 or 10 or 12 or 13 or 32)
                    lexer.Pos++;
                break;
            }
            if (key.StartsWith('/'))
            {
                try { dict[key[1..]] = lexer.ParseValue(); }
                catch { break; }
            }
            else if (key.Length == 0) lexer.Pos++;
        }
        int dataStart = lexer.Pos;
        long expected = InlineImageDataLength(dict);
        if (expected >= 0 && dataStart + expected <= content.Length)
        {
            int end = (int)(dataStart + expected);
            // Skip whitespace + EI token if present where expected.
            int probe = end;
            while (probe < content.Length
                   && content[probe] is 0 or 9 or 10 or 12 or 13 or 32) probe++;
            if (probe + 1 < content.Length
                && content[probe] == (byte)'E' && content[probe + 1] == (byte)'I'
                && (probe + 2 >= content.Length || IsDelimiter(content[probe + 2])))
                return probe + 2;
            // Length disagreed with the stream; fall through to token search
            // starting at the expected end so embedded EI bytes in the data
            // are not mistaken for the terminator.
            return FindEiToken(content, end);
        }
        return FindEiToken(content, dataStart);
    }

    private static bool IsDelimiter(byte b) =>
        b is 0 or 9 or 10 or 12 or 13 or 32
            or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>'
            or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}'
            or (byte)'/' or (byte)'%';

    private static int FindEiToken(byte[] content, int from)
    {
        for (int i = Math.Max(0, from); i + 1 < content.Length; i++)
        {
            if (content[i] == (byte)'E' && content[i + 1] == (byte)'I'
                && i > 0 && IsDelimiter(content[i - 1])
                && (i + 2 >= content.Length || IsDelimiter(content[i + 2])))
                return i + 2;
        }
        return content.Length;
    }

    /// <summary>Exact unfiltered inline-image data length, or -1 when unknown/filtered.</summary>
    private static long InlineImageDataLength(Dictionary<string, PdfValue> dict)
    {
        PdfValue? Get(params string[] keys)
        {
            foreach (string key in keys)
                if (dict.TryGetValue(key, out PdfValue? value)) return value;
            return null;
        }
        if (Get("F", "Filter") is not null) return -1;
        long Num(PdfValue? value, long fallback) =>
            value is PdfNumber n ? (long)n.Value : fallback;
        long width = Num(Get("W", "Width"), -1);
        long height = Num(Get("H", "Height"), -1);
        if (width <= 0 || height <= 0) return -1;
        bool mask = Get("IM", "ImageMask") is PdfBool { Value: true };
        long bpc = mask ? 1 : Num(Get("BPC", "BitsPerComponent"), 1);
        long components = mask ? 1 : (Get("CS", "ColorSpace") as PdfName)?.Value switch
        {
            "G" or "DeviceGray" or "I" or "Indexed" => 1,
            "RGB" or "DeviceRGB" => 3,
            "CMYK" or "DeviceCMYK" => 4,
            _ => -1,
        };
        if (components < 0 || bpc <= 0) return -1;
        long rowBytes = (width * components * bpc + 7) / 8;
        return rowBytes * height;
    }

    public static byte[] PageContent(PdfDocumentReader doc, PdfPageNode page)
    {
        var parts = new List<byte[]>();
        void Add(PdfValue v)
        {
            switch (doc.Resolve(v))
            {
                case PdfStream s: parts.Add(doc.DecodeStream(s)); break;
                case PdfArray a: foreach (var i in a.Items) Add(i); break;
            }
        }
        if (page.Dict.Get("Contents") is { } contents) Add(contents);
        return parts.SelectMany(p => p.Concat("\n"u8.ToArray())).ToArray();
    }
}

internal sealed class FontDecoder
{
    public Dictionary<int, string> ToUnicode { get; } = new();
    public bool TwoByte { get; set; }
    /// <summary>Identity-H/V encoding with no ToUnicode: codes are Unicode code units.</summary>
    public bool IdentityFallback { get; set; }
    public double[] Widths { get; set; } = [];
    public Dictionary<int, double> CidWidths { get; } = new();
    public int FirstChar { get; set; }
    public double DefaultWidth { get; set; } = 500;

    public string Decode(byte[] bytes)
    {
        var sb = new StringBuilder();
        if (TwoByte)
        {
            for (int i = 0; i + 1 < bytes.Length; i += 2)
            {
                int code = (bytes[i] << 8) | bytes[i + 1];
                sb.Append(ToUnicode.TryGetValue(code, out var s) ? s
                    : IdentityFallback && code is >= 0x20 and not (>= 0xD800 and <= 0xDFFF)
                        ? ((char)code).ToString() : "�");
            }
            if (bytes.Length % 2 == 1) sb.Append('�');
        }
        else
        {
            foreach (byte b in bytes)
                sb.Append(ToUnicode.TryGetValue(b, out var s) ? s : WinAnsi(b));
        }
        return sb.ToString();
    }

    public double Advance(byte[] bytes, double fontSize)
    {
        double units = 0;
        if (TwoByte)
        {
            for (int i = 0; i + 1 < bytes.Length; i += 2)
                units += WidthFor((bytes[i] << 8) | bytes[i + 1]);
        }
        else foreach (byte b in bytes) units += WidthFor(b);
        return units / 1000.0 * fontSize;
    }

    private double WidthFor(int code)
    {
        if (CidWidths.TryGetValue(code, out double w)) return w;
        int idx = code - FirstChar;
        return idx >= 0 && idx < Widths.Length && Widths[idx] > 0 ? Widths[idx] : DefaultWidth;
    }

    private static string WinAnsi(byte b) => b switch
    {
        0x80 => "€", 0x82 => "‚", 0x83 => "ƒ", 0x84 => "„", 0x85 => "…",
        0x86 => "†", 0x87 => "‡", 0x88 => "ˆ", 0x89 => "‰", 0x8A => "Š",
        0x8B => "‹", 0x8C => "Œ", 0x8E => "Ž", 0x91 => "‘", 0x92 => "’",
        0x93 => "“", 0x94 => "”", 0x95 => "•", 0x96 => "–", 0x97 => "—",
        0x98 => "˜", 0x99 => "™", 0x9A => "š", 0x9B => "›", 0x9C => "œ",
        0x9E => "ž", 0x9F => "Ÿ",
        _ => ((char)b).ToString(),
    };
}

internal static class FontDecoderFactory
{
    public static Dictionary<string, FontDecoder> ForPage(PdfDocumentReader doc, PdfPageNode page) =>
        ForResources(doc, page.Dict.Get("Resources") ?? page.InheritedResources);

    /// <summary>
    /// Fonts from a resource chain (nearest first). Form XObjects in the
    /// wild often carry partial /Resources and rely on fonts defined at
    /// page level, so inherited fonts are kept as a fallback and nearer
    /// definitions win on name collisions.
    /// </summary>
    public static Dictionary<string, FontDecoder> ForResourceChain(
        PdfDocumentReader doc, IReadOnlyList<PdfValue?> chain)
    {
        var result = new Dictionary<string, FontDecoder>();
        for (int i = chain.Count - 1; i >= 0; i--)
            foreach (var (name, decoder) in ForResources(doc, chain[i]))
                result[name] = decoder;
        return result;
    }

    public static Dictionary<string, FontDecoder> ForResources(
        PdfDocumentReader doc, PdfValue? resources)
    {
        var result = new Dictionary<string, FontDecoder>();
        if (resources is null || doc.Resolve(resources) is not PdfDict res) return result;
        if (res.Get("Font") is not { } fontValue || doc.Resolve(fontValue) is not PdfDict fonts)
            return result;
        foreach (var (name, fontRef) in fonts.Entries)
        {
            if (doc.Resolve(fontRef) is not PdfDict font) continue;
            string? subtype = font.GetName("Subtype");
            string? encodingName = (doc.Resolve(font.Get("Encoding") ?? new PdfNull())
                as PdfName)?.Value;
            var decoder = new FontDecoder
            {
                TwoByte = subtype is "Type0" or "CIDFontType0" or "CIDFontType2"
                    || encodingName is "Identity-H" or "Identity-V"
                    || font.Get("DescendantFonts") is not null,
                IdentityFallback = encodingName is "Identity-H" or "Identity-V",
                FirstChar = (int)((doc.Resolve(font.Get("FirstChar") ?? new PdfNull()) as PdfNumber)?.Value ?? 0),
            };
            if (doc.Resolve(font.Get("Widths") ?? new PdfNull()) is PdfArray widths)
                decoder.Widths = widths.Items
                    .Select(v => (doc.Resolve(v) as PdfNumber)?.Value ?? 0).ToArray();
            if (font.Get("DescendantFonts") is { } df &&
                doc.Resolve(df) is PdfArray descendants && descendants.Items.Count > 0 &&
                doc.Resolve(descendants.Items[0]) is PdfDict descendant &&
                doc.Resolve(descendant.Get("DW") ?? new PdfNull()) is PdfNumber dw)
                decoder.DefaultWidth = dw.Value;
            if (font.Get("DescendantFonts") is { } df2 &&
                doc.Resolve(df2) is PdfArray desc2 && desc2.Items.Count > 0 &&
                doc.Resolve(desc2.Items[0]) is PdfDict descendant2 &&
                doc.Resolve(descendant2.Get("W") ?? new PdfNull()) is PdfArray wArray)
            {
                for (int i = 0; i < wArray.Items.Count; i++)
                {
                    if (doc.Resolve(wArray.Items[i]) is not PdfNumber first) continue;
                    if (i + 1 < wArray.Items.Count && doc.Resolve(wArray.Items[i + 1]) is PdfArray list)
                    {
                        for (int j = 0; j < list.Items.Count; j++)
                            if (doc.Resolve(list.Items[j]) is PdfNumber wv)
                                decoder.CidWidths[(int)first.Value + j] = wv.Value;
                        i++;
                    }
                    else if (i + 2 < wArray.Items.Count &&
                             doc.Resolve(wArray.Items[i + 1]) is PdfNumber last &&
                             doc.Resolve(wArray.Items[i + 2]) is PdfNumber wv2)
                    {
                        for (int code = (int)first.Value; code <= (int)last.Value; code++)
                            decoder.CidWidths[code] = wv2.Value;
                        i += 2;
                    }
                }
            }
            if (font.Get("ToUnicode") is { } tu && doc.Resolve(tu) is PdfStream cmapStream)
            {
                string cmap = Encoding.Latin1.GetString(doc.DecodeStream(cmapStream));
                ParseCMap(cmap, decoder);
                // A ToUnicode map is authoritative; identity fallback only
                // applies when the font carries no usable map at all.
                if (decoder.ToUnicode.Count > 0) decoder.IdentityFallback = false;
            }
            result[name] = decoder;
        }
        return result;
    }

    private static void ParseCMap(string cmap, FontDecoder decoder)
    {
        // Two-byte codes are declared by the codespace range (spacing and
        // exact bounds vary by producer: "<0000><FFFF>", "<0000> <FFFE>"),
        // or implied by 4-hex-digit bfchar/bfrange source codes.
        foreach (var section in cmap.Split("begincodespacerange"))
        {
            if (!section.Contains("endcodespacerange")) continue;
            string body = section[..section.IndexOf("endcodespacerange", StringComparison.Ordinal)];
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(body, @"<([0-9A-Fa-f]+)>"))
                if (m.Groups[1].Value.Length > 2) decoder.TwoByte = true;
        }
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(cmap,
                     @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*(?:\n|$)",
                     System.Text.RegularExpressions.RegexOptions.Multiline))
        {
            // bfchar pairs are handled below with section awareness; this
            // generic pass is replaced by section parsing.
            _ = m;
            break;
        }
        foreach (var section in cmap.Split("beginbfchar"))
        {
            if (!section.Contains("endbfchar")) continue;
            string body = section[..section.IndexOf("endbfchar", StringComparison.Ordinal)];
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(body, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]*)>"))
            {
                if (m.Groups[1].Value.Length > 2) decoder.TwoByte = true;
                // Empty destination: decomposition-component glyphs (Arabic dot
                // marks) extract as nothing.
                decoder.ToUnicode[Convert.ToInt32(m.Groups[1].Value, 16)] =
                    m.Groups[2].Value.Length == 0 ? "" : HexToUnicode(m.Groups[2].Value);
            }
        }
        foreach (var section in cmap.Split("beginbfrange"))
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
                    decoder.ToUnicode[code] = char.ConvertFromUtf32(dst + (code - from));
            }
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(body,
                         @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*\[([^\]]+)\]"))
            {
                int from = Convert.ToInt32(m.Groups[1].Value, 16);
                var targets = System.Text.RegularExpressions.Regex.Matches(m.Groups[3].Value, @"<([0-9A-Fa-f]+)>");
                for (int i = 0; i < targets.Count; i++)
                    decoder.ToUnicode[from + i] = HexToUnicode(targets[i].Groups[1].Value);
            }
        }
    }

    private static string HexToUnicode(string hex)
    {
        var bytes = Convert.FromHexString(hex.Length % 2 == 1 ? "0" + hex : hex);
        return bytes.Length >= 2
            ? Encoding.BigEndianUnicode.GetString(bytes)
            : ((char)bytes[0]).ToString();
    }
}

internal static class PdfTextExtractor
{
    public static string Extract(PdfDocumentReader doc, PdfPageNode page)
    {
        var state = new State(doc);
        state.Process(ContentStreamParser.PageContent(doc, page),
            [page.Dict.Get("Resources") ?? page.InheritedResources], depth: 0);
        return state.Text.Trim();
    }

    /// <summary>
    /// Extraction state. Form XObjects (Do) are recursed into with their own
    /// resources so stamped/overlay text - including OCR invisible text
    /// layers - is extracted; cm/form Matrix translation+scale are tracked
    /// approximately for word/line spacing heuristics.
    /// </summary>
    private sealed class State(PdfDocumentReader doc)
    {
        private readonly StringBuilder _sb = new();
        private FontDecoder? _font;
        private double _fontSize = 12, _x, _y, _lineX, _leading;
        private double _lastEndX = double.NaN, _lastY = double.NaN;
        private double _offsetX, _offsetY, _scaleX = 1, _scaleY = 1;
        private readonly Stack<(double, double, double, double)> _ctmStack = new();
        private readonly HashSet<int> _formStack = [];
        private int _actualTextDepth;

        public string Text => _sb.ToString();

        private static double Num(PdfValue v) => (v as PdfNumber)?.Value ?? 0;

        private double DeviceX => _offsetX + _x * _scaleX;
        private double DeviceY => _offsetY + _y * _scaleY;
        private double DeviceFontSize => Math.Abs(_fontSize * _scaleY);

        private void Show(byte[] bytes)
        {
            if (_actualTextDepth > 0)
                return; // /ActualText replaces the enclosed glyphs
            _font ??= new FontDecoder();
            string text = _font.Decode(bytes);
            AppendWithSpacing(text);
            _x += _font.Advance(bytes, _fontSize);
            _lastEndX = DeviceX;
            _lastY = DeviceY;
        }

        private void AppendWithSpacing(string text)
        {
            double dx = DeviceX, dy = DeviceY;
            if (!double.IsNaN(_lastY) && Math.Abs(dy - _lastY) > DeviceFontSize * 0.5
                && dx < _lastEndX)
                _sb.Append('\n');
            else if (!double.IsNaN(_lastEndX) && dx - _lastEndX > DeviceFontSize * 0.08
                     && _sb.Length > 0 && _sb[^1] != ' ' && _sb[^1] != '\n')
                _sb.Append(' ');
            _sb.Append(text);
        }

        private void ShowActualText(byte[] bytes)
        {
            string text = bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF
                ? System.Text.Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2)
                : System.Text.Encoding.Latin1.GetString(bytes);
            if (text.Length == 0)
                return;
            AppendWithSpacing(text);
            _x += _fontSize;
            _lastEndX = DeviceX;
            _lastY = DeviceY;
        }

        public void Process(byte[] content, IReadOnlyList<PdfValue?> resourceChain, int depth)
        {
            var fonts = FontDecoderFactory.ForResourceChain(doc, resourceChain);
            foreach (var op in ContentStreamParser.Parse(content))
            {
                switch (op.Operator)
                {
                    case "q":
                        _ctmStack.Push((_offsetX, _offsetY, _scaleX, _scaleY));
                        break;
                    case "Q":
                        if (_ctmStack.Count > 0)
                            (_offsetX, _offsetY, _scaleX, _scaleY) = _ctmStack.Pop();
                        break;
                    case "cm" when op.Operands.Count >= 6:
                        ApplyMatrix(Num(op.Operands[0]), Num(op.Operands[3]),
                            Num(op.Operands[4]), Num(op.Operands[5]));
                        break;
                    case "Do" when depth < 12 && op.Operands.Count >= 1
                        && op.Operands[0] is PdfName xobjectName:
                        ProcessForm(xobjectName.Value, resourceChain, depth);
                        break;
                    case "BDC" when op.Operands.Count >= 2:
                        if (_actualTextDepth > 0)
                            _actualTextDepth++;
                        else if (doc.Resolve(op.Operands[1]) is PdfDict props &&
                                 doc.Resolve(props.Get("ActualText") ?? new PdfNull())
                                     is PdfString actualText)
                        {
                            ShowActualText(actualText.Bytes);
                            _actualTextDepth = 1;
                        }
                        break;
                    case "BMC":
                        if (_actualTextDepth > 0)
                            _actualTextDepth++;
                        break;
                    case "EMC":
                        if (_actualTextDepth > 0)
                            _actualTextDepth--;
                        break;
                    case "Tf" when op.Operands.Count >= 2:
                        _font = fonts.TryGetValue(
                            (op.Operands[0] as PdfName)?.Value ?? "", out var f)
                            ? f : new FontDecoder();
                        _fontSize = Num(op.Operands[1]);
                        break;
                    case "Tm" when op.Operands.Count >= 6:
                        _x = _lineX = Num(op.Operands[4]);
                        _y = Num(op.Operands[5]);
                        break;
                    case "Td" or "TD" when op.Operands.Count >= 2:
                        _lineX += Num(op.Operands[0]);
                        _y += Num(op.Operands[1]);
                        _x = _lineX;
                        if (op.Operator == "TD") _leading = -Num(op.Operands[1]);
                        break;
                    case "TL" when op.Operands.Count >= 1:
                        _leading = Num(op.Operands[0]);
                        break;
                    case "T*":
                        _y -= _leading; _x = _lineX;
                        break;
                    case "Tj" when op.Operands.Count >= 1 && op.Operands[0] is PdfString s:
                        Show(s.Bytes);
                        break;
                    case "TJ" when op.Operands.Count >= 1 && op.Operands[0] is PdfArray arr:
                        foreach (var item in arr.Items)
                        {
                            if (item is PdfString part) Show(part.Bytes);
                            else if (item is PdfNumber adj)
                            {
                                double shift = -adj.Value / 1000.0 * _fontSize;
                                _x += shift;
                                if (shift * Math.Abs(_scaleX) > DeviceFontSize * 0.08
                                    && _sb.Length > 0 && _sb[^1] != ' ')
                                    _sb.Append(' ');
                                _lastEndX = DeviceX;
                            }
                        }
                        break;
                    case "'" or "\"" when op.Operands.LastOrDefault() is PdfString str:
                        _y -= _leading; _x = _lineX;
                        Show(str.Bytes);
                        break;
                }
            }
        }

        private void ApplyMatrix(double a, double d, double e, double f)
        {
            _offsetX += e * _scaleX;
            _offsetY += f * _scaleY;
            _scaleX *= a == 0 ? 1 : a;
            _scaleY *= d == 0 ? 1 : d;
        }

        private void ProcessForm(string name, IReadOnlyList<PdfValue?> resourceChain, int depth)
        {
            // Look the XObject up through the whole resource chain: nested
            // forms in producer output frequently reference XObjects (and
            // fonts, see ForResourceChain) defined only at page level.
            PdfValue? formValue = null;
            foreach (PdfValue? resources in resourceChain)
            {
                if (resources is not null
                    && doc.Resolve(resources) is PdfDict res
                    && res.Get("XObject") is { } xobjectsValue
                    && doc.Resolve(xobjectsValue) is PdfDict xobjects
                    && xobjects.Get(name) is { } candidate)
                {
                    formValue = candidate;
                    break;
                }
            }
            if (formValue is null
                || doc.Resolve(formValue) is not PdfStream form)
                return;
            // Some producers omit /Subtype on form XObjects (OCR grafts in
            // particular); a Do-referenced stream that is not an image or
            // PostScript XObject is a form. Requiring /Subtype /Form made
            // extraction return empty on such layers while pdftotext works.
            string? subtype = form.Dict.GetName("Subtype");
            if (subtype is not (null or "" or "Form"))
                return;
            int formNumber = formValue is PdfRef formRef ? formRef.Number : -1;
            if (formNumber >= 0 && !_formStack.Add(formNumber))
                return; // self-referencing form: do not recurse forever
            try
            {
                ProcessFormCore(form, resourceChain, depth);
            }
            finally
            {
                if (formNumber >= 0) _formStack.Remove(formNumber);
            }
        }

        private void ProcessFormCore(PdfStream form,
            IReadOnlyList<PdfValue?> resourceChain, int depth)
        {
            var saved = (_offsetX, _offsetY, _scaleX, _scaleY, _font, _fontSize,
                _x, _y, _lineX, _leading);
            if (doc.Resolve(form.Dict.Get("Matrix") ?? new PdfNull()) is PdfArray matrix
                && matrix.Items.Count >= 6)
            {
                ApplyMatrix(Num(doc.Resolve(matrix.Items[0])),
                    Num(doc.Resolve(matrix.Items[3])),
                    Num(doc.Resolve(matrix.Items[4])),
                    Num(doc.Resolve(matrix.Items[5])));
            }
            _x = _y = _lineX = 0;
            var chain = new List<PdfValue?>(resourceChain.Count + 1)
                { form.Dict.Get("Resources") };
            chain.AddRange(resourceChain);
            Process(doc.DecodeStream(form), chain, depth + 1);
            (_offsetX, _offsetY, _scaleX, _scaleY, _font, _fontSize,
                _x, _y, _lineX, _leading) = saved;
        }
    }
}
