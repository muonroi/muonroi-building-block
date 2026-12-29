// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Abstractions.Manipulation;

namespace Muonroi.Pdf.Manipulation;

internal sealed record PdfPageNode(
    PdfRef Ref,
    PdfDict Dict,
    PdfValue? InheritedResources,
    double[]? InheritedMediaBox,
    double[]? InheritedCropBox,
    int InheritedRotate);

internal sealed class PdfDocumentReader
{
    private readonly byte[] _data;
    private readonly PdfManipulationLimits _limits;
    private readonly Dictionary<int, (long Offset, int Generation)> _xref = new();
    private readonly Dictionary<int, (int ObjStmNumber, int Index)> _compressed = new();
    // Object numbers already claimed by a newer revision. Without this, an
    // object revised into an object stream would be shadowed by its older
    // plain entry later in the /Prev chain (GetObject checks _xref first).
    private readonly HashSet<int> _seenObjects = new();
    private readonly Dictionary<int, PdfValue> _cache = new();
    private PdfDict _trailer = new(new Dictionary<string, PdfValue>());
    private PdfDecryptor? _decryptor;
    private int _encryptObjectNumber = -1;

    public bool IsEncrypted { get; private set; }
    public IReadOnlyList<PdfPageNode> Pages { get; private set; } = [];

    // Incremental-update support (signing): trailer/catalog/startxref of the
    // latest revision, so callers can append a new revision without rewriting
    // earlier bytes (preserving prior signatures).
    internal PdfDict Trailer => _trailer;
    internal PdfRef? RootRef => _trailer.Get("Root") as PdfRef;
    internal long StartXref { get; private set; } = -1;

    /// <summary>Header version as a number (1.7, 2.0); 0 when unparseable.</summary>
    internal double HeaderVersion { get; private set; }
    internal int TrailerSize =>
        (int)((_trailer.Get("Size") as PdfNumber)?.Value ?? 0);
    internal int MaxObjectNumber =>
        Math.Max(TrailerSize - 1,
            Math.Max(_xref.Count == 0 ? 0 : _xref.Keys.Max(),
                     _compressed.Count == 0 ? 0 : _compressed.Keys.Max()));
    internal int GenerationOf(int objectNumber) =>
        _xref.TryGetValue(objectNumber, out var e) ? e.Generation : 0;

    private PdfDocumentReader(byte[] data, PdfManipulationLimits limits)
    {
        _data = data;
        _limits = limits;
    }

    public static PdfDocumentReader Open(byte[] data, PdfManipulationLimits limits,
        PdfOpenOptions? openOptions = null)
    {
        if (data.LongLength > limits.MaxFileBytes)
            throw new PdfInputLimitException("manipulation.file-size", "MaxFileBytes", data.LongLength, limits.MaxFileBytes);
        if (data.Length < 8 || data.AsSpan(0, Math.Min(1024, data.Length)).IndexOf("%PDF-"u8) < 0)
            throw new PdfFormatException("manipulation.header", "Input does not start with a %PDF- header.");
        var reader = new PdfDocumentReader(data, limits);
        reader.HeaderVersion = ParseHeaderVersion(data);
        reader.ParseXrefChain();
        if (reader.IsEncrypted)
            reader.Authenticate(openOptions);
        reader.LoadPages();
        return reader;
    }

    /// <summary>
    /// Inspect-only open: reports encryption instead of throwing when no
    /// usable password was supplied. A supplied-but-wrong password still
    /// throws <see cref="PdfSecurityException"/> (rule
    /// <c>manipulation.wrong-password</c>).
    /// </summary>
    public static (bool Encrypted, PdfDocumentReader? Reader) TryOpenForInspect(
        byte[] data, PdfManipulationLimits limits, PdfOpenOptions? openOptions = null)
    {
        try
        {
            var reader = Open(data, limits, openOptions);
            return (reader.IsEncrypted, reader);
        }
        catch (PdfSecurityException ex) when (
            ex.RuleId is "manipulation.encrypted" or "manipulation.unsupported-security-handler")
        {
            return (true, null);
        }
    }

    private void Authenticate(PdfOpenOptions? openOptions)
    {
        // The /Encrypt dictionary itself is never encrypted. Resolve it (and
        // any indirect entries such as /CF) without decryption, then drop
        // anything cached during xref parsing so no ciphertext is served later.
        PdfValue encryptValue = _trailer.Get("Encrypt") ?? new PdfNull();
        if (encryptValue is PdfRef encryptRef) _encryptObjectNumber = encryptRef.Number;
        if (ResolveRaw(encryptValue) is not PdfDict encrypt)
            throw new PdfFormatException("manipulation.encrypt-dict",
                "Trailer /Encrypt is not a dictionary.");
        encrypt = (PdfDict)ResolveRawDeep(encrypt, depth: 0);
        byte[]? fileId = (_trailer.Get("ID") as PdfArray)?.Items.FirstOrDefault() is PdfString id
            ? id.Bytes : null;
        _cache.Clear();
        _decryptor = PdfDecryptor.Authenticate(encrypt, fileId,
            (openOptions ?? new PdfOpenOptions()).Candidates(),
            anySupplied: openOptions?.HasPassword == true);
    }

    private PdfValue ResolveRaw(PdfValue value)
    {
        int guard = 0;
        while (value is PdfRef r)
        {
            if (++guard > _limits.MaxRecursionDepth)
                throw new PdfFormatException("manipulation.ref-cycle", "Indirect reference chain too deep.");
            value = GetObjectRaw(r.Number);
        }
        return value;
    }

    private PdfValue ResolveRawDeep(PdfValue value, int depth)
    {
        if (depth > 8) return value;
        return value switch
        {
            PdfRef => ResolveRawDeep(ResolveRaw(value), depth + 1),
            PdfDict d => new PdfDict(d.Entries.ToDictionary(
                kv => kv.Key, kv => ResolveRawDeep(kv.Value, depth + 1))),
            PdfArray a => new PdfArray(a.Items.Select(i => ResolveRawDeep(i, depth + 1)).ToList()),
            _ => value,
        };
    }

    private PdfParseContext Ctx => new() { Limits = _limits };

    private static double ParseHeaderVersion(byte[] data)
    {
        int idx = data.AsSpan(0, Math.Min(1024, data.Length)).IndexOf("%PDF-"u8);
        if (idx < 0) return 0;
        string text = Encoding.ASCII.GetString(data, idx + 5, Math.Min(3, data.Length - idx - 5));
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            ? v : 0;
    }

    private void ParseXrefChain()
    {
        int startxref = FindStartXref();
        StartXref = startxref;
        var visited = new HashSet<long>();
        long offset = startxref;
        while (offset >= 0 && offset < _data.Length && visited.Add(offset))
        {
            PdfDict trailer = ParseXrefAt(offset);
            foreach (var (k, v) in trailer.Entries)
                _trailer.Entries.TryAdd(k, v);
            if (trailer.Get("Encrypt") is not null) IsEncrypted = true;
            if (_xref.Count + _compressed.Count > _limits.MaxObjects)
                throw new PdfInputLimitException("manipulation.objects", "MaxObjects",
                    _xref.Count + _compressed.Count, _limits.MaxObjects);
            offset = (trailer.Get("Prev") as PdfNumber)?.Value is { } prev ? (long)prev : -1;
            // Hybrid files: XRefStm points at an xref stream supplementing the table.
            if (trailer.Get("XRefStm") is PdfNumber xrs && visited.Add((long)xrs.Value))
                ParseXrefAt((long)xrs.Value);
        }
        if (_trailer.Get("Root") is null)
        {
            // Last resort: scan for objects (damaged xref). Find catalog by /Type /Catalog.
            ScanObjects();
        }
        if (_trailer.Get("Root") is null)
            throw new PdfFormatException("manipulation.trailer", "PDF trailer has no /Root catalog reference.");
    }

    private int FindStartXref()
    {
        int tail = Math.Max(0, _data.Length - 4096);
        int idx = _data.AsSpan(tail).LastIndexOf("startxref"u8);
        if (idx < 0) return -1;
        var lexer = new PdfLexer(_data, tail + idx + "startxref".Length, Ctx);
        string num = lexer.ReadKeyword();
        return int.TryParse(num, out int v) ? v : -1;
    }

    private PdfDict ParseXrefAt(long offset)
    {
        var lexer = new PdfLexer(_data, (int)offset, Ctx);
        lexer.SkipWhitespaceAndComments();
        if (lexer.ConsumeKeyword("xref"))
        {
            while (true)
            {
                lexer.SkipWhitespaceAndComments();
                if (lexer.PeekKeyword() == "trailer") { lexer.ReadKeyword(); break; }
                string first = lexer.ReadKeyword();
                string count = lexer.ReadKeyword();
                if (!int.TryParse(first, out int start) || !int.TryParse(count, out int n))
                    throw new PdfFormatException("manipulation.xref", $"Bad xref subsection header at {offset}.");
                for (int i = 0; i < n; i++)
                {
                    lexer.SkipWhitespaceAndComments();
                    string off = lexer.ReadKeyword();
                    string gen = lexer.ReadKeyword();
                    string type = lexer.ReadKeyword();
                    if (_seenObjects.Add(start + i)
                        && type == "n" && long.TryParse(off, out long o) && o > 0)
                        _xref[start + i] = (o, int.TryParse(gen, out int g) ? g : 0);
                }
            }
            return lexer.ParseValue() as PdfDict
                ?? throw new PdfFormatException("manipulation.trailer", "Trailer is not a dictionary.");
        }
        // Xref stream: an indirect object whose dict has /Type /XRef.
        string objNum = lexer.ReadKeyword();
        lexer.ReadKeyword(); // generation
        if (!lexer.ConsumeKeyword("obj"))
            throw new PdfFormatException("manipulation.xref", $"Expected xref table or stream at offset {offset}.");
        if (lexer.ParseValue() is not PdfStream stream)
            throw new PdfFormatException("manipulation.xref", "Xref stream object is not a stream.");
        ParseXrefStream(stream);
        return stream.Dict;
    }

    private void ParseXrefStream(PdfStream stream)
    {
        byte[] decoded = PdfStreamDecoder.Decode(stream, Resolve, _limits);
        var w = (Resolve(stream.Dict.Get("W") ?? new PdfNull()) as PdfArray)?.Items
            .Select(v => (int)((v as PdfNumber)?.Value ?? 0)).ToArray() ?? [1, 2, 1];
        int entrySize = w.Sum();
        if (entrySize <= 0) return;
        var index = new List<(int Start, int Count)>();
        if (Resolve(stream.Dict.Get("Index") ?? new PdfNull()) is PdfArray idx)
        {
            for (int i = 0; i + 1 < idx.Items.Count; i += 2)
                index.Add(((int)((idx.Items[i] as PdfNumber)?.Value ?? 0),
                           (int)((idx.Items[i + 1] as PdfNumber)?.Value ?? 0)));
        }
        else
        {
            int size = (int)((stream.Dict.Get("Size") as PdfNumber)?.Value ?? 0);
            index.Add((0, size));
        }
        int pos = 0;
        foreach (var (start, count) in index)
        {
            for (int i = 0; i < count && pos + entrySize <= decoded.Length; i++, pos += entrySize)
            {
                long Field(int f)
                {
                    long val = f == 0 && w[0] == 0 ? 1 : 0;
                    int p = pos + w.Take(f).Sum();
                    for (int b = 0; b < w[f]; b++) val = (val << 8) | decoded[p + b];
                    return val;
                }
                long type = Field(0), f2 = Field(1), f3 = Field(2);
                int num = start + i;
                if (!_seenObjects.Add(num)) continue;
                if (type == 1 && f2 > 0) _xref[num] = (f2, (int)f3);
                else if (type == 2) _compressed[num] = ((int)f2, (int)f3);
            }
        }
    }

    private void ScanObjects()
    {
        // Damaged-xref recovery: locate "n g obj" headers.
        for (int i = 0; i < _data.Length - 4; i++)
        {
            if (_data[i] is >= (byte)'0' and <= (byte)'9' &&
                (i == 0 || _data[i - 1] is (byte)'\n' or (byte)'\r'))
            {
                var lexer = new PdfLexer(_data, i, Ctx);
                string num = lexer.ReadKeyword();
                string gen = lexer.ReadKeyword();
                if (int.TryParse(num, out int n) && int.TryParse(gen, out int g) &&
                    lexer.ConsumeKeyword("obj"))
                {
                    _xref.TryAdd(n, (i, g));
                    try
                    {
                        if (lexer.ParseValue() is PdfDict d && d.GetName("Type") == "Catalog")
                            _trailer.Entries.TryAdd("Root", new PdfRef(n, g));
                    }
                    catch (PdfFormatException) { /* keep scanning */ }
                }
            }
        }
    }

    public PdfValue Resolve(PdfValue value)
    {
        int guard = 0;
        while (value is PdfRef r)
        {
            if (++guard > _limits.MaxRecursionDepth)
                throw new PdfFormatException("manipulation.ref-cycle", "Indirect reference chain too deep.");
            value = GetObject(r.Number);
        }
        return value;
    }

    public PdfValue GetObject(int number) => GetObject(number, decrypt: true);

    private PdfValue GetObjectRaw(int number) => GetObject(number, decrypt: false);

    private PdfValue GetObject(int number, bool decrypt)
    {
        if (decrypt && _cache.TryGetValue(number, out var cached)) return cached;
        PdfValue result;
        int generation = 0;
        bool compressed = false;
        if (_xref.TryGetValue(number, out var entry))
        {
            generation = entry.Generation;
            var lexer = new PdfLexer(_data, (int)entry.Offset, Ctx);
            lexer.ReadKeyword(); // number
            lexer.ReadKeyword(); // generation
            if (!lexer.ConsumeKeyword("obj"))
                throw new PdfFormatException("manipulation.object",
                    $"Object {number} not found at xref offset {entry.Offset}.");
            result = lexer.ParseValue();
        }
        else if (_compressed.TryGetValue(number, out var comp))
        {
            // Objects inside an object stream are not individually encrypted;
            // the object stream itself is decrypted as a stream.
            compressed = true;
            result = GetCompressedObject(number, comp.ObjStmNumber, comp.Index);
        }
        else
        {
            result = new PdfNull();
        }
        if (decrypt && _decryptor is not null && !compressed && number != _encryptObjectNumber)
            result = DecryptValue(result, number, generation);
        if (decrypt) _cache[number] = result;
        return result;
    }

    /// <summary>
    /// Decrypts every string in an indirect object and, for streams, the raw
    /// stream data. Exceptions per ISO 32000-1 §7.6.2: the /Encrypt
    /// dictionary (excluded by caller), xref streams, signature /Contents,
    /// and the metadata stream when /EncryptMetadata is false.
    /// </summary>
    private PdfValue DecryptValue(PdfValue value, int number, int generation)
    {
        switch (value)
        {
            case PdfString s:
                return new PdfString(_decryptor!.DecryptString(s.Bytes, number, generation), s.Hex);
            case PdfArray a:
                return new PdfArray(a.Items.Select(i => DecryptValue(i, number, generation)).ToList());
            case PdfDict d:
            {
                bool isSignature = d.GetName("Type") == "Sig";
                return new PdfDict(d.Entries.ToDictionary(kv => kv.Key, kv =>
                    isSignature && kv.Key == "Contents"
                        ? kv.Value
                        : DecryptValue(kv.Value, number, generation)));
            }
            case PdfStream stream:
            {
                var dict = (PdfDict)DecryptValue(stream.Dict, number, generation);
                string? type = dict.GetName("Type");
                if (type == "XRef" || (type == "Metadata" && !_decryptor!.EncryptMetadata))
                {
                    StripCryptFilter(dict);
                    return new PdfStream(dict, stream.RawData);
                }
                byte[] plain = _decryptor!.DecryptStream(stream.RawData, number, generation, dict);
                StripCryptFilter(dict);
                return new PdfStream(dict, plain);
            }
            default:
                return value;
        }
    }

    /// <summary>Removes a now-applied /Crypt filter from a decrypted stream dictionary.</summary>
    private static void StripCryptFilter(PdfDict dict)
    {
        switch (dict.Get("Filter"))
        {
            case PdfName { Value: "Crypt" }:
                dict.Entries.Remove("Filter");
                dict.Entries.Remove("DecodeParms");
                dict.Entries.Remove("DP");
                break;
            case PdfArray filters:
            {
                int idx = filters.Items.FindIndex(i => i is PdfName { Value: "Crypt" });
                if (idx < 0) break;
                filters.Items.RemoveAt(idx);
                if (filters.Items.Count == 0) dict.Entries.Remove("Filter");
                if ((dict.Get("DecodeParms") ?? dict.Get("DP")) is PdfArray parms &&
                    idx < parms.Items.Count)
                    parms.Items.RemoveAt(idx);
                break;
            }
        }
    }

    private PdfValue GetCompressedObject(int number, int objStmNumber, int index)
    {
        if (GetObject(objStmNumber) is not PdfStream stm ||
            stm.Dict.GetName("Type") != "ObjStm")
            throw new PdfFormatException("manipulation.objstm",
                $"Object {number} references missing object stream {objStmNumber}.");
        byte[] decoded = PdfStreamDecoder.Decode(stm, Resolve, _limits);
        int n = (int)((stm.Dict.Get("N") as PdfNumber)?.Value ?? 0);
        int first = (int)((stm.Dict.Get("First") as PdfNumber)?.Value ?? 0);
        var header = new PdfLexer(decoded, 0, Ctx);
        int targetOffset = -1;
        for (int i = 0; i < n; i++)
        {
            string num = header.ReadKeyword();
            string off = header.ReadKeyword();
            if (int.TryParse(num, out int on) && on == number && int.TryParse(off, out int oo))
                targetOffset = first + oo;
        }
        if (targetOffset < 0 || index >= n)
            throw new PdfFormatException("manipulation.objstm",
                $"Object {number} not present in object stream {objStmNumber}.");
        var lexer = new PdfLexer(decoded, targetOffset, Ctx);
        return lexer.ParseValue();
    }

    public PdfDict Catalog =>
        Resolve(_trailer.Get("Root") ?? new PdfNull()) as PdfDict
        ?? throw new PdfFormatException("manipulation.catalog", "Catalog is not a dictionary.");

    public PdfDict? Info =>
        _trailer.Get("Info") is { } info ? Resolve(info) as PdfDict : null;

    private void LoadPages()
    {
        var pages = new List<PdfPageNode>();
        var visited = new HashSet<int>();
        void Walk(PdfValue nodeValue, PdfValue? resources, double[]? media, double[]? crop, int rotate)
        {
            if (pages.Count > _limits.MaxPages)
                throw new PdfInputLimitException("manipulation.pages", "MaxPages", pages.Count, _limits.MaxPages);
            if (nodeValue is PdfRef r && !visited.Add(r.Number))
                throw new PdfFormatException("manipulation.page-tree", "Cycle in page tree.");
            if (Resolve(nodeValue) is not PdfDict dict) return;
            resources = dict.Get("Resources") ?? resources;
            media = ReadBox(dict.Get("MediaBox")) ?? media;
            crop = ReadBox(dict.Get("CropBox")) ?? crop;
            rotate = (int)((Resolve(dict.Get("Rotate") ?? new PdfNull()) as PdfNumber)?.Value ?? rotate);
            string? type = dict.GetName("Type");
            if (type == "Page" || (type is null && dict.Get("Contents") is not null))
            {
                var pageRef = nodeValue as PdfRef ?? new PdfRef(-pages.Count - 1, 0);
                pages.Add(new PdfPageNode(pageRef, dict, resources, media, crop, rotate));
                return;
            }
            if (Resolve(dict.Get("Kids") ?? new PdfNull()) is PdfArray kids)
                foreach (var kid in kids.Items)
                    Walk(kid, resources, media, crop, rotate);
        }
        Walk(Catalog.Get("Pages") ?? new PdfNull(), null, null, null, 0);
        Pages = pages;
    }

    public double[]? ReadBox(PdfValue? value)
    {
        if (value is null || Resolve(value) is not PdfArray a || a.Items.Count < 4) return null;
        var nums = a.Items.Take(4)
            .Select(v => (Resolve(v) as PdfNumber)?.Value ?? 0).ToArray();
        return nums;
    }

    public (double Width, double Height) PageSize(PdfPageNode page)
    {
        double[] box = ReadBox(page.Dict.Get("CropBox")) ?? page.InheritedCropBox
            ?? ReadBox(page.Dict.Get("MediaBox")) ?? page.InheritedMediaBox
            ?? [0, 0, 612, 792];
        return (Math.Abs(box[2] - box[0]), Math.Abs(box[3] - box[1]));
    }

    public byte[] DecodeStream(PdfStream stream) => PdfStreamDecoder.Decode(stream, Resolve, _limits);

    public static string DecodePdfTextString(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        // PDFDocEncoding ≈ Latin-1 for the common range.
        return Encoding.Latin1.GetString(bytes);
    }
}
