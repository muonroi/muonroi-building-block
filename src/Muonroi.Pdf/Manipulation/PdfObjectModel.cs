// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Abstractions.Manipulation;

namespace Muonroi.Pdf.Manipulation;

// Minimal PDF object model for existing-PDF manipulation. Values are kept
// close to the file representation so untouched objects (especially streams)
// can be copied byte-for-byte into output documents.
internal abstract record PdfValue;
internal sealed record PdfNull : PdfValue;
internal sealed record PdfBool(bool Value) : PdfValue;
internal sealed record PdfNumber(double Value, string Raw) : PdfValue;
internal sealed record PdfName(string Value) : PdfValue;
internal sealed record PdfString(byte[] Bytes, bool Hex) : PdfValue;
internal sealed record PdfArray(List<PdfValue> Items) : PdfValue;
internal sealed record PdfRef(int Number, int Generation) : PdfValue;
internal sealed record PdfDict(Dictionary<string, PdfValue> Entries) : PdfValue
{
    public PdfValue? Get(string key) => Entries.TryGetValue(key, out var v) ? v : null;
    public string? GetName(string key) => (Get(key) as PdfName)?.Value;
}
internal sealed record PdfStream(PdfDict Dict, byte[] RawData) : PdfValue;

internal sealed class PdfParseContext
{
    public required PdfManipulationLimits Limits { get; init; }
    public int Depth;
    public void Enter()
    {
        if (++Depth > Limits.MaxRecursionDepth)
            throw new PdfFormatException("manipulation.depth", "PDF object nesting exceeds recursion limit.");
    }
    public void Exit() => Depth--;
}

/// <summary>Recursive-descent parser for PDF indirect-object syntax over a byte span.</summary>
internal ref struct PdfLexer
{
    private readonly ReadOnlySpan<byte> _data;
    public int Pos;
    private readonly PdfParseContext _ctx;

    public PdfLexer(ReadOnlySpan<byte> data, int pos, PdfParseContext ctx)
    {
        _data = data; Pos = pos; _ctx = ctx;
    }

    public bool Eof => Pos >= _data.Length;

    public void SkipWhitespaceAndComments()
    {
        while (Pos < _data.Length)
        {
            byte b = _data[Pos];
            if (b is 0 or 9 or 10 or 12 or 13 or 32) { Pos++; continue; }
            if (b == (byte)'%')
            {
                while (Pos < _data.Length && _data[Pos] is not ((byte)'\n' or (byte)'\r')) Pos++;
                continue;
            }
            break;
        }
    }

    public bool ConsumeKeyword(string kw)
    {
        SkipWhitespaceAndComments();
        if (Pos + kw.Length <= _data.Length &&
            _data.Slice(Pos, kw.Length).SequenceEqual(Encoding.ASCII.GetBytes(kw)))
        {
            int after = Pos + kw.Length;
            if (after >= _data.Length || IsDelimiterOrWhitespace(_data[after]))
            {
                Pos = after;
                return true;
            }
        }
        return false;
    }

    public string ReadKeyword()
    {
        SkipWhitespaceAndComments();
        int start = Pos;
        while (Pos < _data.Length && !IsDelimiterOrWhitespace(_data[Pos])) Pos++;
        return Encoding.ASCII.GetString(_data[start..Pos]);
    }

    public string PeekKeyword()
    {
        int save = Pos;
        string kw = ReadKeyword();
        Pos = save;
        return kw;
    }

    private static bool IsDelimiterOrWhitespace(byte b) =>
        b is 0 or 9 or 10 or 12 or 13 or 32 or (byte)'(' or (byte)')' or (byte)'<'
            or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}'
            or (byte)'/' or (byte)'%';

    public PdfValue ParseValue()
    {
        SkipWhitespaceAndComments();
        if (Eof) throw Error("unexpected end of data");
        _ctx.Enter();
        try
        {
            byte b = _data[Pos];
            return b switch
            {
                (byte)'<' when Pos + 1 < _data.Length && _data[Pos + 1] == (byte)'<' => ParseDictOrStream(),
                (byte)'<' => ParseHexString(),
                (byte)'(' => ParseLiteralString(),
                (byte)'[' => ParseArray(),
                (byte)'/' => ParseName(),
                _ => ParseAtomOrRef(),
            };
        }
        finally { _ctx.Exit(); }
    }

    private PdfFormatException Error(string msg) =>
        new("manipulation.parse", $"Malformed PDF at offset {Pos}: {msg}.");

    private PdfName ParseName()
    {
        Pos++; // '/'
        var sb = new StringBuilder();
        while (Pos < _data.Length && !IsDelimiterOrWhitespace(_data[Pos]))
        {
            if (_data[Pos] == (byte)'#' && Pos + 2 < _data.Length &&
                int.TryParse(Encoding.ASCII.GetString(_data.Slice(Pos + 1, 2)),
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
            {
                sb.Append((char)code);
                Pos += 3;
            }
            else sb.Append((char)_data[Pos++]);
        }
        return new PdfName(sb.ToString());
    }

    private PdfString ParseHexString()
    {
        Pos++; // '<'
        var hex = new StringBuilder();
        while (Pos < _data.Length && _data[Pos] != (byte)'>')
        {
            byte b = _data[Pos++];
            if (!char.IsWhiteSpace((char)b)) hex.Append((char)b);
        }
        if (Eof) throw Error("unterminated hex string");
        Pos++; // '>'
        string h = hex.ToString();
        if (h.Length % 2 == 1) h += "0";
        var bytes = new byte[h.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = byte.Parse(h.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new PdfString(bytes, Hex: true);
    }

    private PdfString ParseLiteralString()
    {
        Pos++; // '('
        var bytes = new List<byte>();
        int depth = 1;
        while (Pos < _data.Length)
        {
            byte b = _data[Pos++];
            if (b == (byte)'\\')
            {
                if (Pos >= _data.Length) break;
                byte e = _data[Pos++];
                switch (e)
                {
                    case (byte)'n': bytes.Add((byte)'\n'); break;
                    case (byte)'r': bytes.Add((byte)'\r'); break;
                    case (byte)'t': bytes.Add((byte)'\t'); break;
                    case (byte)'b': bytes.Add(8); break;
                    case (byte)'f': bytes.Add(12); break;
                    case (byte)'(' or (byte)')' or (byte)'\\': bytes.Add(e); break;
                    case (byte)'\r':
                        if (Pos < _data.Length && _data[Pos] == (byte)'\n') Pos++;
                        break;
                    case (byte)'\n': break;
                    default:
                        if (e is >= (byte)'0' and <= (byte)'7')
                        {
                            int val = e - '0';
                            for (int i = 0; i < 2 && Pos < _data.Length &&
                                 _data[Pos] is >= (byte)'0' and <= (byte)'7'; i++)
                                val = val * 8 + (_data[Pos++] - '0');
                            bytes.Add((byte)val);
                        }
                        else bytes.Add(e);
                        break;
                }
            }
            else if (b == (byte)'(') { depth++; bytes.Add(b); }
            else if (b == (byte)')')
            {
                if (--depth == 0) return new PdfString(bytes.ToArray(), Hex: false);
                bytes.Add(b);
            }
            else bytes.Add(b);
        }
        throw Error("unterminated literal string");
    }

    private PdfArray ParseArray()
    {
        Pos++; // '['
        var items = new List<PdfValue>();
        while (true)
        {
            SkipWhitespaceAndComments();
            if (Eof) throw Error("unterminated array");
            if (_data[Pos] == (byte)']') { Pos++; break; }
            items.Add(ParseValue());
            if (items.Count > _ctx.Limits.MaxObjects)
                throw new PdfInputLimitException("manipulation.objects", "MaxObjects", items.Count, _ctx.Limits.MaxObjects);
        }
        return new PdfArray(items);
    }

    private PdfValue ParseDictOrStream()
    {
        Pos += 2; // '<<'
        var entries = new Dictionary<string, PdfValue>(StringComparer.Ordinal);
        while (true)
        {
            SkipWhitespaceAndComments();
            if (Eof) throw Error("unterminated dictionary");
            if (Pos + 1 < _data.Length && _data[Pos] == (byte)'>' && _data[Pos + 1] == (byte)'>')
            {
                Pos += 2;
                break;
            }
            if (_data[Pos] != (byte)'/') throw Error("dictionary key must be a name");
            string key = ParseName().Value;
            entries[key] = ParseValue();
        }
        var dict = new PdfDict(entries);
        int save = Pos;
        SkipWhitespaceAndComments();
        if (ConsumeKeyword("stream"))
        {
            // Single EOL after 'stream' is not part of data.
            if (Pos < _data.Length && _data[Pos] == (byte)'\r') Pos++;
            if (Pos < _data.Length && _data[Pos] == (byte)'\n') Pos++;
            int start = Pos;
            int length = -1;
            if (dict.Get("Length") is PdfNumber n) length = (int)n.Value;
            int end;
            if (length >= 0 && start + length <= _data.Length)
            {
                end = start + length;
                // Verify endstream follows (allowing EOL); else fall back to search.
                int probe = end;
                while (probe < _data.Length && _data[probe] is (byte)'\r' or (byte)'\n') probe++;
                if (!(probe + 9 <= _data.Length &&
                      _data.Slice(probe, 9).SequenceEqual("endstream"u8)))
                    end = FindEndStream(start);
            }
            else end = FindEndStream(start);
            byte[] raw = _data[start..end].ToArray();
            Pos = end;
            ConsumeKeyword("endstream");
            return new PdfStream(dict, raw);
        }
        Pos = save;
        return dict;
    }

    private int FindEndStream(int start)
    {
        int idx = _data[start..].IndexOf("endstream"u8);
        if (idx < 0) throw Error("unterminated stream");
        int end = start + idx;
        while (end > start && _data[end - 1] is (byte)'\r' or (byte)'\n') end--;
        return end;
    }

    private PdfValue ParseAtomOrRef()
    {
        int start = Pos;
        string first = ReadKeyword();
        if (first.Length == 0) throw Error($"unexpected byte 0x{_data[Pos]:X2}");
        switch (first)
        {
            case "true": return new PdfBool(true);
            case "false": return new PdfBool(false);
            case "null": return new PdfNull();
        }
        if (long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out long intVal))
        {
            int save = Pos;
            string second = ReadKeyword();
            if (int.TryParse(second, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gen))
            {
                SkipWhitespaceAndComments();
                if (Pos < _data.Length && _data[Pos] == (byte)'R')
                {
                    Pos++;
                    return new PdfRef((int)intVal, gen);
                }
            }
            Pos = save;
            return new PdfNumber(intVal, first);
        }
        if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out double dbl))
            return new PdfNumber(dbl, first);
        throw Error($"unexpected keyword '{first}' at {start}");
    }
}

internal static class PdfStreamDecoder
{
    public static byte[] Decode(PdfStream stream, Func<PdfValue, PdfValue> resolve, PdfManipulationLimits limits)
    {
        byte[] data = stream.RawData;
        var filters = new List<string>();
        switch (resolve(stream.Dict.Get("Filter") ?? new PdfNull()))
        {
            case PdfName n: filters.Add(n.Value); break;
            case PdfArray a:
                foreach (var item in a.Items)
                    if (resolve(item) is PdfName fn) filters.Add(fn.Value);
                break;
        }
        var parms = new List<PdfDict?>();
        switch (resolve(stream.Dict.Get("DecodeParms") ?? stream.Dict.Get("DP") ?? new PdfNull()))
        {
            case PdfDict d: parms.Add(d); break;
            case PdfArray a:
                foreach (var item in a.Items)
                    parms.Add(resolve(item) as PdfDict);
                break;
        }
        for (int i = 0; i < filters.Count; i++)
        {
          try
          {
            data = filters[i] switch
            {
                "FlateDecode" or "Fl" => Inflate(data, limits),
                "ASCIIHexDecode" or "AHx" => AsciiHex(data),
                "ASCII85Decode" or "A85" => Ascii85(data),
                "RunLengthDecode" or "RL" => RunLength(data, limits),
                "LZWDecode" or "LZW" => Lzw(data, limits),
                var other => throw new PdfFormatException("manipulation.filter",
                    $"Unsupported stream filter '{other}'."),
            };
            if (i < parms.Count && parms[i] is { } p)
                data = ApplyPredictor(data, p, resolve);
          }
          catch (Exception ex) when (ex is InvalidDataException or FormatException)
          {
            throw new PdfFormatException("manipulation.stream-decode",
                $"Stream data is corrupt or truncated (filter '{filters[i]}').", ex);
          }
        }
        return data;
    }

    private static byte[] Inflate(byte[] data, PdfManipulationLimits limits)
    {
        using var input = new MemoryStream(data);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        return ReadCapped(zlib, data.Length, limits);
    }

    private static byte[] ReadCapped(Stream stream, long compressedLength, PdfManipulationLimits limits)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, read);
            if (output.Length > limits.MaxDecompressedStreamBytes)
                throw new PdfInputLimitException("manipulation.stream-size",
                    "MaxDecompressedStreamBytes", output.Length, limits.MaxDecompressedStreamBytes);
            if (compressedLength > 0 && output.Length > compressedLength * limits.MaxDecompressionRatio + 65536)
                throw new PdfInputLimitException("manipulation.stream-ratio",
                    "MaxDecompressionRatio", output.Length / Math.Max(1, compressedLength),
                    (long)limits.MaxDecompressionRatio);
        }
        return output.ToArray();
    }

    private static byte[] AsciiHex(byte[] data)
    {
        var hex = new StringBuilder();
        foreach (byte b in data)
        {
            if (b == (byte)'>') break;
            if (!char.IsWhiteSpace((char)b)) hex.Append((char)b);
        }
        string h = hex.ToString();
        if (h.Length % 2 == 1) h += "0";
        var result = new byte[h.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = byte.Parse(h.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return result;
    }

    private static byte[] Ascii85(byte[] data)
    {
        var result = new List<byte>();
        var group = new List<byte>(5);
        int i = 0;
        if (data.Length >= 2 && data[0] == (byte)'<' && data[1] == (byte)'~') i = 2;
        for (; i < data.Length; i++)
        {
            byte b = data[i];
            if (char.IsWhiteSpace((char)b)) continue;
            if (b == (byte)'~') break;
            if (b == (byte)'z' && group.Count == 0) { result.AddRange(new byte[4]); continue; }
            group.Add(b);
            if (group.Count == 5)
            {
                uint val = 0;
                foreach (byte g in group) val = val * 85 + (uint)(g - 33);
                result.Add((byte)(val >> 24)); result.Add((byte)(val >> 16));
                result.Add((byte)(val >> 8)); result.Add((byte)val);
                group.Clear();
            }
        }
        if (group.Count > 1)
        {
            int count = group.Count;
            while (group.Count < 5) group.Add((byte)'u');
            uint val = 0;
            foreach (byte g in group) val = val * 85 + (uint)(g - 33);
            byte[] tail = [(byte)(val >> 24), (byte)(val >> 16), (byte)(val >> 8), (byte)val];
            result.AddRange(tail[..(count - 1)]);
        }
        return result.ToArray();
    }

    private static byte[] RunLength(byte[] data, PdfManipulationLimits limits)
    {
        var result = new List<byte>();
        int i = 0;
        while (i < data.Length)
        {
            int len = data[i++];
            if (len == 128) break;
            if (len < 128)
            {
                int count = Math.Min(len + 1, data.Length - i);
                result.AddRange(data[i..(i + count)]);
                i += count;
            }
            else
            {
                if (i >= data.Length) break;
                result.AddRange(Enumerable.Repeat(data[i++], 257 - len));
            }
            if (result.Count > limits.MaxDecompressedStreamBytes)
                throw new PdfInputLimitException("manipulation.stream-size",
                    "MaxDecompressedStreamBytes", result.Count, limits.MaxDecompressedStreamBytes);
        }
        return result.ToArray();
    }

    private static byte[] Lzw(byte[] data, PdfManipulationLimits limits)
    {
        // TIFF/PDF LZW with EarlyChange=1.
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
        int bitPos = 0;
        int ReadCode(int width)
        {
            int val = 0;
            for (int i = 0; i < width; i++)
            {
                int byteIdx = bitPos / 8;
                if (byteIdx >= data.Length) return -1;
                int bit = (data[byteIdx] >> (7 - bitPos % 8)) & 1;
                val = (val << 1) | bit;
                bitPos++;
            }
            return val;
        }
        byte[]? prev = null;
        while (true)
        {
            int width = table.Count < 512 ? 9 : table.Count < 1024 ? 10 : table.Count < 2048 ? 11 : 12;
            int code = ReadCode(width);
            if (code < 0 || code == 257) break;
            if (code == 256) { Reset(); prev = null; continue; }
            byte[] entry;
            if (code < table.Count && table[code].Length > 0) entry = table[code];
            else if (prev is not null) entry = [.. prev, prev[0]];
            else break;
            result.AddRange(entry);
            if (result.Count > limits.MaxDecompressedStreamBytes)
                throw new PdfInputLimitException("manipulation.stream-size",
                    "MaxDecompressedStreamBytes", result.Count, limits.MaxDecompressedStreamBytes);
            if (prev is not null && table.Count < 4096)
                table.Add([.. prev, entry[0]]);
            prev = entry;
        }
        return result.ToArray();
    }

    private static byte[] ApplyPredictor(byte[] data, PdfDict parms, Func<PdfValue, PdfValue> resolve)
    {
        int predictor = (int)((resolve(parms.Get("Predictor") ?? new PdfNumber(1, "1")) as PdfNumber)?.Value ?? 1);
        if (predictor <= 1) return data;
        int columns = (int)((resolve(parms.Get("Columns") ?? new PdfNumber(1, "1")) as PdfNumber)?.Value ?? 1);
        int colors = (int)((resolve(parms.Get("Colors") ?? new PdfNumber(1, "1")) as PdfNumber)?.Value ?? 1);
        int bpc = (int)((resolve(parms.Get("BitsPerComponent") ?? new PdfNumber(8, "8")) as PdfNumber)?.Value ?? 8);
        int rowSize = (colors * columns * bpc + 7) / 8;
        int bpp = Math.Max(1, (colors * bpc + 7) / 8);
        if (predictor == 2)
        {
            for (int row = 0; row + rowSize <= data.Length; row += rowSize)
                for (int i = bpp; i < rowSize; i++)
                    data[row + i] = (byte)(data[row + i] + data[row + i - bpp]);
            return data;
        }
        // PNG predictors: each row prefixed with filter byte.
        var result = new List<byte>(data.Length);
        byte[] prevRow = new byte[rowSize];
        int pos = 0;
        while (pos + 1 + rowSize <= data.Length)
        {
            int filter = data[pos++];
            byte[] row = data[pos..(pos + rowSize)];
            pos += rowSize;
            for (int i = 0; i < rowSize; i++)
            {
                int left = i >= bpp ? row[i - bpp] : 0;
                int up = prevRow[i];
                int upLeft = i >= bpp ? prevRow[i - bpp] : 0;
                row[i] = filter switch
                {
                    0 => row[i],
                    1 => (byte)(row[i] + left),
                    2 => (byte)(row[i] + up),
                    3 => (byte)(row[i] + (left + up) / 2),
                    4 => (byte)(row[i] + Paeth(left, up, upLeft)),
                    _ => row[i],
                };
            }
            result.AddRange(row);
            prevRow = row;
        }
        return result.ToArray();
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
