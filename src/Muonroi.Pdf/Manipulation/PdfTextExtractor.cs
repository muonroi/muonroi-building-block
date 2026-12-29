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
                    // Inline image: skip to EI, keeping the full span so
                    // redaction can remove the image data.
                    int ei = content.AsSpan(lexer.Pos).IndexOf(" EI"u8);
                    lexer.Pos = ei < 0 ? content.Length : lexer.Pos + ei + 3;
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
                sb.Append(ToUnicode.TryGetValue(code, out var s) ? s : "�");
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
            var decoder = new FontDecoder
            {
                TwoByte = font.GetName("Subtype") == "Type0",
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
                if (cmap.Contains("<0000> <FFFF>")) decoder.TwoByte = true;
            }
            result[name] = decoder;
        }
        return result;
    }

    private static void ParseCMap(string cmap, FontDecoder decoder)
    {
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
                     System.Text.RegularExpressions.Regex.Matches(body, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>"))
                decoder.ToUnicode[Convert.ToInt32(m.Groups[1].Value, 16)] = HexToUnicode(m.Groups[2].Value);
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
            page.Dict.Get("Resources") ?? page.InheritedResources, depth: 0);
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

        public string Text => _sb.ToString();

        private static double Num(PdfValue v) => (v as PdfNumber)?.Value ?? 0;

        private double DeviceX => _offsetX + _x * _scaleX;
        private double DeviceY => _offsetY + _y * _scaleY;
        private double DeviceFontSize => Math.Abs(_fontSize * _scaleY);

        private void Show(byte[] bytes)
        {
            _font ??= new FontDecoder();
            string text = _font.Decode(bytes);
            double dx = DeviceX, dy = DeviceY;
            if (!double.IsNaN(_lastY) && Math.Abs(dy - _lastY) > DeviceFontSize * 0.5
                && dx < _lastEndX)
                _sb.Append('\n');
            else if (!double.IsNaN(_lastEndX) && dx - _lastEndX > DeviceFontSize * 0.08
                     && _sb.Length > 0 && _sb[^1] != ' ' && _sb[^1] != '\n')
                _sb.Append(' ');
            _sb.Append(text);
            _x += _font.Advance(bytes, _fontSize);
            _lastEndX = DeviceX;
            _lastY = dy;
        }

        public void Process(byte[] content, PdfValue? resources, int depth)
        {
            var fonts = FontDecoderFactory.ForResources(doc, resources);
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
                        ProcessForm(xobjectName.Value, resources, depth);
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

        private void ProcessForm(string name, PdfValue? resources, int depth)
        {
            if (resources is null
                || doc.Resolve(resources) is not PdfDict res
                || res.Get("XObject") is not { } xobjectsValue
                || doc.Resolve(xobjectsValue) is not PdfDict xobjects
                || xobjects.Get(name) is not { } formValue
                || doc.Resolve(formValue) is not PdfStream form
                || form.Dict.GetName("Subtype") != "Form")
                return;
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
            Process(doc.DecodeStream(form),
                form.Dict.Get("Resources") ?? resources, depth + 1);
            (_offsetX, _offsetY, _scaleX, _scaleY, _font, _fontSize,
                _x, _y, _lineX, _leading) = saved;
        }
    }
}
