// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Rasterizer.Internal;

// Minimal read-only PDF object model for rasterization. Muonroi.Pdf's parser
// internals are not shared across packages (MUON1004 forbids library-to-library
// InternalsVisibleTo), so the rasterizer carries its own parser: xref tables
// and streams, object streams, trailer chains, damaged-xref scan recovery.
// Encrypted input is rejected with guidance to decrypt first via
// PdfManipulator (which outputs unencrypted documents).

internal abstract record PdfVal;
internal sealed record PdfNull : PdfVal;
internal sealed record PdfBool(bool Value) : PdfVal;
internal sealed record PdfNum(double Value) : PdfVal;
internal sealed record PdfNameVal(string Value) : PdfVal;
internal sealed record PdfStr(byte[] Bytes) : PdfVal;
internal sealed record PdfArr(List<PdfVal> Items) : PdfVal;
internal sealed record PdfRefVal(int Number) : PdfVal;
internal sealed record PdfDictVal(Dictionary<string, PdfVal> Entries) : PdfVal
{
    public PdfVal? Get(string key) => Entries.TryGetValue(key, out PdfVal? v) ? v : null;
    public string? GetName(string key) => (Get(key) as PdfNameVal)?.Value;
}
internal sealed record PdfStreamVal(PdfDictVal Dict, byte[] Raw) : PdfVal;

internal sealed class PdfLexer(byte[] data, int pos)
{
    public int Pos { get; set; } = pos;
    public bool Eof => Pos >= data.Length;

    public void SkipWs()
    {
        while (Pos < data.Length)
        {
            byte b = data[Pos];
            if (b is 0 or 9 or 10 or 12 or 13 or 32) { Pos++; continue; }
            if (b == (byte)'%')
            {
                while (Pos < data.Length && data[Pos] is not (10 or 13)) Pos++;
                continue;
            }
            break;
        }
    }

    public string ReadKeyword()
    {
        SkipWs();
        int start = Pos;
        while (Pos < data.Length && !IsDelimiter(data[Pos])) Pos++;
        return Encoding.Latin1.GetString(data, start, Pos - start);
    }

    public string PeekKeyword()
    {
        int save = Pos;
        string kw = ReadKeyword();
        Pos = save;
        return kw;
    }

    public bool Consume(string keyword)
    {
        int save = Pos;
        if (ReadKeyword() == keyword) return true;
        Pos = save;
        return false;
    }

    private static bool IsDelimiter(byte b) =>
        b is 0 or 9 or 10 or 12 or 13 or 32
        or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>'
        or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}'
        or (byte)'/' or (byte)'%';

    public PdfVal ParseValue(int depth = 0)
    {
        if (depth > 64) throw Error("nesting too deep");
        SkipWs();
        if (Eof) return new PdfNull();
        byte b = data[Pos];
        switch (b)
        {
            case (byte)'<':
                if (Pos + 1 < data.Length && data[Pos + 1] == (byte)'<') return ParseDict(depth);
                return ParseHexString();
            case (byte)'(':
                return ParseLiteralString();
            case (byte)'[':
            {
                Pos++;
                var items = new List<PdfVal>();
                while (true)
                {
                    SkipWs();
                    if (Eof) break;
                    if (data[Pos] == (byte)']') { Pos++; break; }
                    items.Add(ParseValue(depth + 1));
                    if (items.Count > 100_000) throw Error("array too large");
                }
                return new PdfArr(items);
            }
            case (byte)'/':
            {
                Pos++;
                int start = Pos;
                while (Pos < data.Length && !IsDelimiter(data[Pos])) Pos++;
                string raw = Encoding.Latin1.GetString(data, start, Pos - start);
                return new PdfNameVal(DecodeName(raw));
            }
            default:
            {
                string token = ReadKeyword();
                if (token.Length == 0) { Pos++; return new PdfNull(); }
                if (token == "true") return new PdfBool(true);
                if (token == "false") return new PdfBool(false);
                if (token == "null") return new PdfNull();
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                {
                    // Indirect reference: "n g R"
                    if (num == Math.Floor(num) && num >= 0)
                    {
                        int save = Pos;
                        string second = ReadKeyword();
                        if (int.TryParse(second, out _) && Consume("R"))
                            return new PdfRefVal((int)num);
                        Pos = save;
                    }
                    return new PdfNum(num);
                }
                return new PdfNameVal(token);
            }
        }
    }

    private PdfDictVal ParseDict(int depth)
    {
        Pos += 2;
        var entries = new Dictionary<string, PdfVal>();
        while (true)
        {
            SkipWs();
            if (Eof) break;
            if (data[Pos] == (byte)'>' && Pos + 1 < data.Length && data[Pos + 1] == (byte)'>')
            {
                Pos += 2;
                break;
            }
            if (data[Pos] != (byte)'/') { Pos++; continue; }
            string key = ((PdfNameVal)ParseValue(depth + 1)).Value;
            entries[key] = ParseValue(depth + 1);
            if (entries.Count > 10_000) throw Error("dictionary too large");
        }
        return new PdfDictVal(entries);
    }

    private PdfStr ParseHexString()
    {
        Pos++;
        var sb = new StringBuilder();
        while (Pos < data.Length && data[Pos] != (byte)'>')
        {
            if (!char.IsWhiteSpace((char)data[Pos])) sb.Append((char)data[Pos]);
            Pos++;
        }
        if (Pos < data.Length) Pos++;
        string hex = sb.ToString();
        if (hex.Length % 2 == 1) hex += "0";
        try { return new PdfStr(Convert.FromHexString(hex)); }
        catch (FormatException) { return new PdfStr([]); }
    }

    private PdfStr ParseLiteralString()
    {
        Pos++;
        var bytes = new List<byte>();
        int depth = 1;
        while (Pos < data.Length && depth > 0)
        {
            byte b = data[Pos++];
            if (b == (byte)'\\' && Pos < data.Length)
            {
                byte e = data[Pos++];
                switch (e)
                {
                    case (byte)'n': bytes.Add((byte)'\n'); break;
                    case (byte)'r': bytes.Add((byte)'\r'); break;
                    case (byte)'t': bytes.Add((byte)'\t'); break;
                    case (byte)'b': bytes.Add(8); break;
                    case (byte)'f': bytes.Add(12); break;
                    case (byte)'(': bytes.Add((byte)'('); break;
                    case (byte)')': bytes.Add((byte)')'); break;
                    case (byte)'\\': bytes.Add((byte)'\\'); break;
                    case 10: break;
                    case 13:
                        if (Pos < data.Length && data[Pos] == 10) Pos++;
                        break;
                    default:
                        if (e is >= (byte)'0' and <= (byte)'7')
                        {
                            int value = e - (byte)'0';
                            for (int i = 0; i < 2 && Pos < data.Length
                                 && data[Pos] is >= (byte)'0' and <= (byte)'7'; i++)
                                value = value * 8 + (data[Pos++] - (byte)'0');
                            bytes.Add((byte)value);
                        }
                        else bytes.Add(e);
                        break;
                }
            }
            else if (b == (byte)'(') { depth++; bytes.Add(b); }
            else if (b == (byte)')')
            {
                depth--;
                if (depth > 0) bytes.Add(b);
            }
            else bytes.Add(b);
            if (bytes.Count > 16 * 1024 * 1024) throw Error("string too large");
        }
        return new PdfStr(bytes.ToArray());
    }

    private static string DecodeName(string raw)
    {
        if (!raw.Contains('#')) return raw;
        var sb = new StringBuilder();
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '#' && i + 2 < raw.Length
                && int.TryParse(raw.AsSpan(i + 1, 2), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out int code))
            {
                sb.Append((char)code);
                i += 2;
            }
            else sb.Append(raw[i]);
        }
        return sb.ToString();
    }

    internal static PdfFormatException Error(string message) =>
        new("rasterizer.parse", $"PDF parse error: {message}.");
}

internal sealed record PdfPageInfo(
    PdfDictVal Dict, PdfVal? Resources, double[] MediaBox, double[]? CropBox,
    int Rotate, double UserUnit);

internal sealed class PdfDoc
{
    private readonly byte[] _data;
    private readonly Dictionary<int, long> _xref = new();
    private readonly Dictionary<int, (int ObjStm, int Index)> _compressed = new();
    private readonly Dictionary<int, PdfVal> _cache = new();
    private PdfDictVal _trailer = new(new Dictionary<string, PdfVal>());

    public IReadOnlyList<PdfPageInfo> Pages { get; private set; } = [];

    private PdfDoc(byte[] data) => _data = data;

    public static PdfDoc Open(byte[] data, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.LongLength > maxBytes)
            throw new PdfInputLimitException("rasterizer.file-size", "MaxFileBytes", data.LongLength, maxBytes);
        if (data.Length < 8 || data.AsSpan(0, Math.Min(1024, data.Length)).IndexOf("%PDF-"u8) < 0)
            throw new PdfFormatException("rasterizer.header", "Input does not start with a %PDF- header.");
        var doc = new PdfDoc(data);
        doc.ParseXrefChain();
        if (doc._trailer.Get("Encrypt") is not null)
            throw new PdfFormatException("rasterizer.encrypted",
                "Encrypted PDFs cannot be rasterized directly. Decrypt first with " +
                "PdfManipulator (Muonroi.Pdf) using PdfOpenOptions; its output is unencrypted.");
        doc.LoadPages();
        if (doc.Pages.Count == 0)
            throw new PdfFormatException("rasterizer.no-pages", "PDF contains no pages.");
        return doc;
    }

    public PdfVal Resolve(PdfVal value)
    {
        int guard = 0;
        while (value is PdfRefVal r)
        {
            if (++guard > 64) throw PdfLexer.Error("reference chain too deep");
            value = GetObject(r.Number);
        }
        return value;
    }

    public PdfDictVal? ResolveDict(PdfVal? value) =>
        value is null ? null : Resolve(value) as PdfDictVal
            ?? (Resolve(value) as PdfStreamVal)?.Dict;

    public double Num(PdfVal? value, double fallback = 0) =>
        value is not null && Resolve(value) is PdfNum n ? n.Value : fallback;

    public double[]? Box(PdfVal? value)
    {
        if (value is null || Resolve(value) is not PdfArr a || a.Items.Count < 4) return null;
        return a.Items.Take(4).Select(v => Num(v)).ToArray();
    }

    private PdfVal GetObject(int number)
    {
        if (_cache.TryGetValue(number, out PdfVal? cached)) return cached;
        PdfVal result = new PdfNull();
        if (_xref.TryGetValue(number, out long offset) && offset >= 0 && offset < _data.Length)
        {
            var lexer = new PdfLexer(_data, (int)offset);
            lexer.ReadKeyword();
            lexer.ReadKeyword();
            if (lexer.Consume("obj"))
            {
                PdfVal value = lexer.ParseValue();
                if (value is PdfDictVal dict)
                {
                    int save = lexer.Pos;
                    lexer.SkipWs();
                    if (lexer.PeekKeyword() == "stream")
                    {
                        lexer.ReadKeyword();
                        // EOL after 'stream': CRLF or LF (a lone CR is data per spec leniency)
                        if (lexer.Pos < _data.Length && _data[lexer.Pos] == 13
                            && lexer.Pos + 1 < _data.Length && _data[lexer.Pos + 1] == 10)
                            lexer.Pos += 2;
                        else if (lexer.Pos < _data.Length && _data[lexer.Pos] == 10)
                            lexer.Pos++;
                        long length = (long)Num(dict.Get("Length"), -1);
                        byte[] raw;
                        if (length >= 0 && lexer.Pos + length <= _data.Length)
                        {
                            raw = _data.AsSpan(lexer.Pos, (int)length).ToArray();
                        }
                        else
                        {
                            int end = _data.AsSpan(lexer.Pos).IndexOf("endstream"u8);
                            int len = end < 0 ? _data.Length - lexer.Pos : end;
                            while (len > 0 && _data[lexer.Pos + len - 1] is 10 or 13) len--;
                            raw = _data.AsSpan(lexer.Pos, len).ToArray();
                        }
                        value = new PdfStreamVal(dict, raw);
                    }
                    else lexer.Pos = save;
                }
                result = value;
            }
        }
        else if (_compressed.TryGetValue(number, out (int ObjStm, int Index) comp))
        {
            result = GetCompressedObject(number, comp.ObjStm);
        }
        _cache[number] = result;
        return result;
    }

    private PdfVal GetCompressedObject(int number, int objStmNumber)
    {
        if (GetObject(objStmNumber) is not PdfStreamVal stm) return new PdfNull();
        byte[] decoded = DecodeStream(stm);
        int n = (int)Num(stm.Dict.Get("N"));
        int first = (int)Num(stm.Dict.Get("First"));
        var header = new PdfLexer(decoded, 0);
        int target = -1;
        for (int i = 0; i < n; i++)
        {
            string num = header.ReadKeyword();
            string off = header.ReadKeyword();
            if (int.TryParse(num, out int on) && on == number
                && int.TryParse(off, out int oo))
                target = first + oo;
        }
        if (target < 0 || target >= decoded.Length) return new PdfNull();
        return new PdfLexer(decoded, target).ParseValue();
    }

    /// <summary>Decode a stream's filters. DCTDecode/JPX/CCITT/JBIG2 return raw bytes (caller handles).</summary>
    public byte[] DecodeStream(PdfStreamVal stream)
    {
        byte[] data = stream.Raw;
        List<string> filters = FilterNames(stream.Dict);
        List<PdfDictVal?> parms = DecodeParms(stream.Dict);
        for (int i = 0; i < filters.Count; i++)
        {
            PdfDictVal? p = i < parms.Count ? parms[i] : null;
            data = filters[i] switch
            {
                "FlateDecode" or "Fl" => ApplyPredictor(Inflate(data), p),
                "ASCII85Decode" or "A85" => Ascii85Decode(data),
                "ASCIIHexDecode" or "AHx" => AsciiHexDecode(data),
                "RunLengthDecode" or "RL" => RunLengthDecode(data),
                "LZWDecode" or "LZW" => ApplyPredictor(LzwDecode(data), p),
                // Image codecs are returned untouched for the image decoder.
                "DCTDecode" or "DCT" or "JPXDecode" or "CCITTFaxDecode" or "CCF"
                    or "JBIG2Decode" => data,
                string other => throw new PdfFormatException("rasterizer.filter",
                    $"Unsupported stream filter '{other}'."),
            };
        }
        return data;
    }

    public List<string> FilterNames(PdfDictVal dict)
    {
        return Resolve(dict.Get("Filter") ?? new PdfNull()) switch
        {
            PdfNameVal n => [n.Value],
            PdfArr a => a.Items.Select(i => (Resolve(i) as PdfNameVal)?.Value ?? "").ToList(),
            _ => [],
        };
    }

    private List<PdfDictVal?> DecodeParms(PdfDictVal dict)
    {
        PdfVal? value = dict.Get("DecodeParms") ?? dict.Get("DP");
        if (value is null) return [];
        return Resolve(value) switch
        {
            PdfDictVal d => [d],
            PdfArr a => a.Items.Select(i => ResolveDict(i)).ToList(),
            _ => [],
        };
    }

    private static byte[] Inflate(byte[] data)
    {
        // zlib (RFC 1950) first, raw deflate fallback.
        try
        {
            using var input = new MemoryStream(data);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            using var input = new MemoryStream(data);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            deflate.CopyTo(output);
            return output.ToArray();
        }
    }

    private byte[] ApplyPredictor(byte[] data, PdfDictVal? parms)
    {
        if (parms is null) return data;
        int predictor = (int)Num(parms.Get("Predictor"), 1);
        if (predictor <= 1) return data;
        int columns = Math.Max(1, (int)Num(parms.Get("Columns"), 1));
        int colors = Math.Max(1, (int)Num(parms.Get("Colors"), 1));
        int bpc = Math.Max(1, (int)Num(parms.Get("BitsPerComponent"), 8));
        int rowBytes = (colors * columns * bpc + 7) / 8;
        int bpp = Math.Max(1, (colors * bpc + 7) / 8);
        if (predictor == 2)
        {
            // TIFF horizontal differencing (8-bit components only in practice).
            if (bpc != 8) return data;
            for (int row = 0; row + rowBytes <= data.Length; row += rowBytes)
                for (int i = row + bpp; i < row + rowBytes; i++)
                    data[i] = (byte)(data[i] + data[i - bpp]);
            return data;
        }
        // PNG predictors 10..15: each row prefixed with filter type byte.
        int stride = rowBytes + 1;
        int rows = data.Length / stride;
        var result = new byte[rows * rowBytes];
        for (int row = 0; row < rows; row++)
        {
            int filter = data[row * stride];
            ReadOnlySpan<byte> src = data.AsSpan(row * stride + 1, rowBytes);
            Span<byte> dst = result.AsSpan(row * rowBytes, rowBytes);
            ReadOnlySpan<byte> prior = row > 0
                ? result.AsSpan((row - 1) * rowBytes, rowBytes) : default;
            for (int i = 0; i < rowBytes; i++)
            {
                int left = i >= bpp ? dst[i - bpp] : 0;
                int up = row > 0 ? prior[i] : 0;
                int upLeft = row > 0 && i >= bpp ? prior[i - bpp] : 0;
                int value = filter switch
                {
                    0 => src[i],
                    1 => src[i] + left,
                    2 => src[i] + up,
                    3 => src[i] + (left + up) / 2,
                    4 => src[i] + Paeth(left, up, upLeft),
                    _ => src[i],
                };
                dst[i] = (byte)value;
            }
        }
        return result;
    }

    internal static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte[] Ascii85Decode(byte[] data)
    {
        var result = new List<byte>();
        var group = new List<byte>();
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            if (b == (byte)'~') break;
            if (char.IsWhiteSpace((char)b)) continue;
            if (b == (byte)'z' && group.Count == 0) { result.AddRange([0, 0, 0, 0]); continue; }
            if (b is < (byte)'!' or > (byte)'u') continue;
            group.Add(b);
            if (group.Count == 5)
            {
                uint value = 0;
                foreach (byte g in group) value = value * 85 + (uint)(g - (byte)'!');
                result.Add((byte)(value >> 24));
                result.Add((byte)(value >> 16));
                result.Add((byte)(value >> 8));
                result.Add((byte)value);
                group.Clear();
            }
        }
        if (group.Count > 1)
        {
            int count = group.Count;
            while (group.Count < 5) group.Add((byte)'u');
            uint value = 0;
            foreach (byte g in group) value = value * 85 + (uint)(g - (byte)'!');
            byte[] bytes = [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
            result.AddRange(bytes.Take(count - 1));
        }
        return result.ToArray();
    }

    private static byte[] AsciiHexDecode(byte[] data)
    {
        var sb = new StringBuilder();
        foreach (byte b in data)
        {
            if (b == (byte)'>') break;
            if (!char.IsWhiteSpace((char)b)) sb.Append((char)b);
        }
        string hex = sb.ToString();
        if (hex.Length % 2 == 1) hex += "0";
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { return []; }
    }

    private static byte[] RunLengthDecode(byte[] data)
    {
        var result = new List<byte>();
        int i = 0;
        while (i < data.Length)
        {
            int length = data[i++];
            if (length == 128) break;
            if (length < 128)
            {
                int count = Math.Min(length + 1, data.Length - i);
                result.AddRange(data.AsSpan(i, count).ToArray());
                i += count;
            }
            else if (i < data.Length)
            {
                result.AddRange(Enumerable.Repeat(data[i++], 257 - length));
            }
        }
        return result.ToArray();
    }

    private static byte[] LzwDecode(byte[] data)
    {
        var result = new List<byte>();
        var table = new List<byte[]>();
        void Reset()
        {
            table.Clear();
            for (int i = 0; i < 256; i++) table.Add([(byte)i]);
            table.Add([]); // 256 clear
            table.Add([]); // 257 EOD
        }
        Reset();
        int codeWidth = 9, bitPos = 0;
        byte[]? previous = null;
        int ReadCode()
        {
            int value = 0;
            for (int i = 0; i < codeWidth; i++)
            {
                int byteIndex = (bitPos + i) / 8;
                if (byteIndex >= data.Length) return -1;
                int bit = (data[byteIndex] >> (7 - (bitPos + i) % 8)) & 1;
                value = (value << 1) | bit;
            }
            bitPos += codeWidth;
            return value;
        }
        while (true)
        {
            int code = ReadCode();
            if (code < 0 || code == 257) break;
            if (code == 256) { Reset(); codeWidth = 9; previous = null; continue; }
            byte[] entry;
            if (code < table.Count) entry = table[code];
            else if (previous is not null) entry = [.. previous, previous[0]];
            else break;
            result.AddRange(entry);
            if (previous is not null)
            {
                table.Add([.. previous, entry[0]]);
                if (table.Count + 1 >= (1 << codeWidth) && codeWidth < 12) codeWidth++;
            }
            previous = entry;
            if (result.Count > 256 * 1024 * 1024) break;
        }
        return result.ToArray();
    }

    private void ParseXrefChain()
    {
        long startXref = FindStartXref();
        var visited = new HashSet<long>();
        while (startXref >= 0 && visited.Add(startXref) && startXref < _data.Length)
        {
            startXref = ParseXrefAt(startXref);
        }
        if (_xref.Count == 0 && _compressed.Count == 0) ScanForObjects();
        if (_trailer.Get("Root") is null) ScanForCatalog();
    }

    private long FindStartXref()
    {
        int tailStart = Math.Max(0, _data.Length - 4096);
        int idx = _data.AsSpan(tailStart).LastIndexOf("startxref"u8);
        if (idx < 0) return -1;
        var lexer = new PdfLexer(_data, tailStart + idx + "startxref".Length);
        string token = lexer.ReadKeyword();
        return long.TryParse(token, out long value) ? value : -1;
    }

    private long ParseXrefAt(long offset)
    {
        long prevResult = -1;
        var lexer = new PdfLexer(_data, (int)offset);
        lexer.SkipWs();
        if (lexer.PeekKeyword() == "xref")
        {
            lexer.ReadKeyword();
            while (true)
            {
                lexer.SkipWs();
                if (lexer.PeekKeyword() == "trailer")
                {
                    lexer.ReadKeyword();
                    if (lexer.ParseValue() is PdfDictVal trailer)
                    {
                        long prev = (long)Num(trailer.Get("Prev"), -1);
                        MergeTrailer(trailer);
                        return prev;
                    }
                    break;
                }
                string first = lexer.ReadKeyword();
                string count = lexer.ReadKeyword();
                if (!int.TryParse(first, out int firstNum) || !int.TryParse(count, out int numCount))
                    break;
                for (int i = 0; i < numCount; i++)
                {
                    lexer.SkipWs();
                    int lineStart = lexer.Pos;
                    while (lexer.Pos < _data.Length && _data[lexer.Pos] is not (10 or 13)) lexer.Pos++;
                    string line = Encoding.Latin1.GetString(_data, lineStart, lexer.Pos - lineStart);
                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && parts[2] == "n"
                        && long.TryParse(parts[0], out long objOffset))
                        _xref.TryAdd(firstNum + i, objOffset);
                }
            }
        }
        else
        {
            // Xref stream object.
            lexer.ReadKeyword();
            lexer.ReadKeyword();
            if (!lexer.Consume("obj")) { ScanForObjects(); return -1; }
            if (lexer.ParseValue() is not PdfDictVal dict) return -1;
            long prev = (long)Num(dict.Get("Prev"), -1);
            prevResult = prev;
            MergeTrailer(dict);
            lexer.SkipWs();
            if (lexer.PeekKeyword() != "stream") return prev;
            lexer.ReadKeyword();
            if (lexer.Pos < _data.Length && _data[lexer.Pos] == 13
                && lexer.Pos + 1 < _data.Length && _data[lexer.Pos + 1] == 10) lexer.Pos += 2;
            else if (lexer.Pos < _data.Length && _data[lexer.Pos] == 10) lexer.Pos++;
            long length = (long)Num(dict.Get("Length"), 0);
            byte[] raw = length > 0 && lexer.Pos + length <= _data.Length
                ? _data.AsSpan(lexer.Pos, (int)length).ToArray()
                : [];
            byte[] decoded = DecodeStream(new PdfStreamVal(dict, raw));
            int[] w = Resolve(dict.Get("W") ?? new PdfNull()) is PdfArr wArr
                ? wArr.Items.Select(v => (int)Num(v)).ToArray() : [1, 2, 1];
            List<(int First, int Count)> index = [];
            if (Resolve(dict.Get("Index") ?? new PdfNull()) is PdfArr indexArr)
            {
                for (int i = 0; i + 1 < indexArr.Items.Count; i += 2)
                    index.Add(((int)Num(indexArr.Items[i]), (int)Num(indexArr.Items[i + 1])));
            }
            else index.Add((0, (int)Num(dict.Get("Size"))));
            int entrySize = w.Sum();
            int pos = 0;
            foreach ((int first, int count) in index)
            {
                for (int i = 0; i < count && pos + entrySize <= decoded.Length; i++, pos += entrySize)
                {
                    long Field(int fieldIndex)
                    {
                        long value = 0;
                        int start = pos + w.Take(fieldIndex).Sum();
                        for (int b = 0; b < w[fieldIndex]; b++)
                            value = (value << 8) | decoded[start + b];
                        return value;
                    }
                    long type = w[0] == 0 ? 1 : Field(0);
                    long f2 = Field(1), f3 = Field(2);
                    if (type == 1) _xref.TryAdd(first + i, f2);
                    else if (type == 2) _compressed.TryAdd(first + i, ((int)f2, (int)f3));
                }
            }
        }
        return prevResult;
    }

    private void MergeTrailer(PdfDictVal trailer)
    {
        foreach ((string key, PdfVal value) in trailer.Entries)
            _trailer.Entries.TryAdd(key, value);
        // Prev must follow the newest trailer only; keep first seen.
    }

    private void ScanForObjects()
    {
        // Damaged xref recovery: scan for "n g obj" at line starts.
        for (int i = 0; i < _data.Length - 4; i++)
        {
            if (i > 0 && _data[i - 1] is not (10 or 13)) continue;
            if (!char.IsDigit((char)_data[i])) continue;
            var lexer = new PdfLexer(_data, i);
            string num = lexer.ReadKeyword();
            string gen = lexer.ReadKeyword();
            if (int.TryParse(num, out int n) && int.TryParse(gen, out _)
                && lexer.Consume("obj"))
                _xref.TryAdd(n, i);
        }
    }

    private void ScanForCatalog()
    {
        foreach ((int number, long _) in _xref)
        {
            if (GetObject(number) is PdfDictVal dict && dict.GetName("Type") == "Catalog")
            {
                _trailer.Entries["Root"] = new PdfRefVal(number);
                return;
            }
        }
    }

    private void LoadPages()
    {
        var pages = new List<PdfPageInfo>();
        PdfDictVal? catalog = ResolveDict(_trailer.Get("Root"));
        if (catalog?.Get("Pages") is not { } pagesRoot) { Pages = pages; return; }
        var visited = new HashSet<int>();
        void Walk(PdfVal node, PdfVal? resources, double[]? media, double[]? crop,
            int rotate, double userUnit)
        {
            if (pages.Count > 100_000) return;
            if (node is PdfRefVal r && !visited.Add(r.Number)) return;
            if (ResolveDict(node) is not { } dict) return;
            resources = dict.Get("Resources") ?? resources;
            media = Box(dict.Get("MediaBox")) ?? media;
            crop = Box(dict.Get("CropBox")) ?? crop;
            rotate = (int)Num(dict.Get("Rotate"), rotate);
            userUnit = Num(dict.Get("UserUnit"), userUnit);
            string? type = dict.GetName("Type");
            if (type == "Page" || (type is null && dict.Get("Contents") is not null))
            {
                pages.Add(new PdfPageInfo(dict, resources,
                    media ?? [0, 0, 612, 792], crop, rotate, userUnit <= 0 ? 1 : userUnit));
                return;
            }
            if (Resolve(dict.Get("Kids") ?? new PdfNull()) is PdfArr kids)
                foreach (PdfVal kid in kids.Items)
                    Walk(kid, resources, media, crop, rotate, userUnit);
        }
        Walk(pagesRoot, null, null, null, 0, 1);
        Pages = pages;
    }

    /// <summary>Decoded concatenated content stream bytes for a page/form.</summary>
    public byte[] ContentBytes(PdfVal? contents)
    {
        var parts = new List<byte[]>();
        void Add(PdfVal value)
        {
            switch (Resolve(value))
            {
                case PdfStreamVal s: parts.Add(DecodeStream(s)); break;
                case PdfArr a: foreach (PdfVal item in a.Items) Add(item); break;
            }
        }
        if (contents is not null) Add(contents);
        return parts.SelectMany(p => p.Concat("\n"u8.ToArray())).ToArray();
    }
}
